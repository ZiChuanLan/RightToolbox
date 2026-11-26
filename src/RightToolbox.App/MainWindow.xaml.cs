using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using RightToolbox.Core;
using Forms = System.Windows.Forms;
using IOPath = System.IO.Path;

namespace RightToolbox.App;

public sealed record SelectedFile(string Path, string Name, string Kind);

public sealed class PluginState(InstalledPlugin plugin, bool enabled)
{
    public InstalledPlugin Plugin { get; } = plugin;
    public string Name => Plugin.Manifest.Name;
    public string Version => Plugin.Manifest.Version;
    public string Runtime => Plugin.Builtin ? "内置" : "独立进程";
    public string License => Plugin.Manifest.License;
    public string Description => Plugin.Manifest.Description;
    public bool Enabled { get; set; } = enabled;
}

public sealed class MarketItemView(MarketCatalogItem item)
{
    public MarketCatalogItem Item { get; } = item;
    public string Id => Item.Entry.Id;
    public string Name => Item.Entry.Name;
    public string Group => string.IsNullOrWhiteSpace(Item.Entry.Group) ? "扩展" : Item.Entry.Group;
    public string Language => Item.Entry.Language;
    public string License => Item.Entry.License;
    public string Summary => Item.Entry.LocalizedSummary;
    public Geometry? IconGeometry => Application.Current?.TryFindResource(ToolUiHelper.GroupVisualKeys(Group).IconKey) as Geometry;

    public string VersionBadge => Item.Status switch
    {
        MarketPluginStatus.UpdateAvailable => $"v{Item.InstalledVersion} → v{Item.LatestVersion}",
        _ when !string.IsNullOrEmpty(Item.LatestVersion) => $"v{Item.LatestVersion}",
        _ when !string.IsNullOrEmpty(Item.InstalledVersion) => $"v{Item.InstalledVersion}",
        _ => "未打包"
    };

    public string MetaLine
    {
        get
        {
            var perms = Item.Entry.Permissions.Length == 0 ? "无敏感权限" : string.Join(", ", Item.Entry.Permissions);
            var size = Item.ArchiveSize > 0 ? $" · {ToolUiHelper.FormatBytes(Item.ArchiveSize)}" : "";
            var author = string.IsNullOrWhiteSpace(Item.Entry.Author) ? "社区贡献" : Item.Entry.Author;
            return $"作者：{author} · 权限：{perms}{size}";
        }
    }

    public bool CanAct => Item.Status is MarketPluginStatus.NotInstalled or MarketPluginStatus.UpdateAvailable;
    public string ActionLabel => Item.Status switch
    {
        MarketPluginStatus.NotInstalled => "安装",
        MarketPluginStatus.UpdateAvailable => "更新",
        MarketPluginStatus.Installed => "已是最新",
        _ => "暂未发布"
    };

    public Visibility LanguageVisibility => string.IsNullOrWhiteSpace(Language) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InstalledBadgeVisibility => Item.Status == MarketPluginStatus.Installed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActionVisibility => Item.Status == MarketPluginStatus.Installed ? Visibility.Collapsed : Visibility.Visible;
    public Visibility UninstallVisibility => !string.IsNullOrEmpty(Item.InstalledVersion) ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class JobState(string title) : INotifyPropertyChanged
{
    private string state = "排队中", summary = "等待前一项完成";
    public string Title { get; } = title;
    public string Created { get; } = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public string State { get => state; set { state = value; Changed(); } }
    public string Summary { get => summary; set { summary = value; Changed(); } }
    public WorkerEvent? Result { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class MainWindow : Window
{
    private readonly ObservableCollection<SelectedFile> files = [];
    private readonly ObservableCollection<JobState> jobs = [];
    private readonly Queue<(RegisteredCommand Command, Invocation Request, JobState Job, string Snapshot)> queue = new();
    private readonly Dictionary<string, Func<string>> parameterGetters = new(StringComparer.Ordinal);
    private readonly DispatcherTimer previewDebounce;
    private PluginCatalog catalog = new();
    private UserSettings settings = UserSettings.Load();
    private bool ready, buildingParameters, loadingPlugins, syncingTheme, draining, allowClose, exitRequested;
    private JsonElement? preview;
    private string[] lastOutputs = [];
    private string? undoId;
    private string undoKind = "rename";
    private CancellationTokenSource? currentCancellation;
    private JobState? currentJob;
    private bool currentCanCancel;
    private string? builtCommandId;
    private string? pendingUndo;
    private string? pendingUndoKind;
    private readonly Forms.NotifyIcon tray;
    private MarketCatalog? marketCatalog;
    private bool marketBusy;

    private RegisteredCommand? Current => (ToolList.SelectedItem as CommandItemView)?.Registered;
    private string[] Paths => files.Select(f => f.Path).ToArray();

    public MainWindow()
    {
        InitializeComponent();
        Icon = ToolUiHelper.LoadAppIconImageSource();
        FileList.ItemsSource = files;
        JobList.ItemsSource = jobs;
        jobs.CollectionChanged += (_, _) => UpdateJobIndicators();
        DataLocation.Text = AppPaths.State;
        TraySetting.IsChecked = settings.MinimizeToTray;
        PreferQuickWindowSetting.IsChecked = settings.PreferQuickWindow;
        QuickWindowTopmostSetting.IsChecked = settings.QuickWindowTopmost;
        MarketSourceBox.Text = string.IsNullOrWhiteSpace(settings.PluginMarketSource) ? AppPaths.DefaultPluginMarketSource : settings.PluginMarketSource;

        previewDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        previewDebounce.Tick += (_, _) =>
        {
            previewDebounce.Stop();
            RunLivePreviewIfNeeded();
        };

        tray = new Forms.NotifyIcon
        {
            Text = "RightToolbox · 文件工具箱",
            Icon = ToolUiHelper.LoadTrayIcon(),
            Visible = false
        };
        var trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("打开工作台", null, (_, _) => Dispatcher.Invoke(ShowWindow));
        trayMenu.Items.Add("快捷浮窗", null, (_, _) => Dispatcher.Invoke(() => ((App)Application.Current).ShowQuickWindow(new Invocation { CommandId = "open-quick", Phase = "open", Paths = Paths })));
        trayMenu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(RequestExit));
        tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWindow);
        Closed += (_, _) => tray.Dispose();

        ready = true;
        SyncThemeControls(settings.Theme);
        ReloadCatalog();
        RefreshUndoState();
        UpdateJobIndicators();
        UpdateAction();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ToolUiHelper.ApplyRoundedCorners(this);
    }

    public void SyncThemeControls(string? theme)
    {
        var dark = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase);
        syncingTheme = true;
        ThemeLightRail.IsChecked = !dark;
        ThemeDarkRail.IsChecked = dark;
        ThemeLightSetting.IsChecked = !dark;
        ThemeDarkSetting.IsChecked = dark;
        syncingTheme = false;
    }

    public void Receive(Invocation request, IReadOnlyDictionary<string, string>? initialParams = null, bool allowAutoRun = true)
    {
        Wire.Validate(request);
        if (request.Paths.Length > 0) SetFiles(request.Paths, false);

        var items = ToolList.ItemsSource as IEnumerable<CommandItemView> ?? [];
        var selected = items.FirstOrDefault(c => c.Command.Id == request.CommandId);
        if (selected == null && !string.IsNullOrEmpty(request.CommandId) && request.CommandId is not ("open" or "open-main" or "open-quick"))
        {
            // Temporarily include all tools if a non-applicable tool was explicitly requested
            if (OnlyApplicable.IsChecked == true && catalog.Commands.Any(c => c.Command.Id == request.CommandId))
            {
                OnlyApplicable.IsChecked = false;
                RefreshCommands();
                items = ToolList.ItemsSource as IEnumerable<CommandItemView> ?? [];
                selected = items.FirstOrDefault(c => c.Command.Id == request.CommandId);
            }
        }

        if (selected != null)
        {
            if (initialParams != null)
            {
                builtCommandId = null;
                ToolList.SelectedItem = selected;
                RebuildParameterForm(selected.Command, initialParams);
            }
            else
            {
                ToolList.SelectedItem = selected;
            }
        }

        Pages.SelectedIndex = 0;
        ShowWindow();

        if (selected == null && request.CommandId is not ("open" or "open-main" or "open-quick"))
        {
            SetStatus("此插件已禁用或卸载，请从当前工具列表选择。", true);
            return;
        }

        if (allowAutoRun && selected != null && initialParams == null && selected.Command.AutoRun && Paths.Length > 0 && CanAutoRunNow(selected.Command))
        {
            Enqueue();
        }
    }

    public void ShowWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        tray.Visible = false;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e) =>
        SelectionHint.Visibility = ActualWidth >= 1020 ? Visibility.Visible : Visibility.Collapsed;

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        WindowFrame.Margin = maximized ? new Thickness(7) : new Thickness(0);
        WindowFrame.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
        MaximizeGlyph.Data = Geometry.Parse(maximized ? "M0,2 L7,2 L7,9 L0,9 Z M2,2 L2,0 L9,0 L9,7 L7,7" : "M0,0 L9,0 L9,9 L0,9 Z");
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (!ready || sender is not RadioButton radio) return;
        var index = radio == NavToolbox ? 0 : radio == NavPlugins ? 1 : radio == NavJobs ? 2 : 3;
        if (Pages.SelectedIndex != index) Pages.SelectedIndex = index;
    }

    private void OnPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || e.OriginalSource != Pages) return;
        var target = Pages.SelectedIndex switch { 1 => NavPlugins, 2 => NavJobs, 3 => NavSettings, _ => NavToolbox };
        if (target.IsChecked != true) target.IsChecked = true;
    }

    private void OnThemeChecked(object sender, RoutedEventArgs e)
    {
        if (!ready || syncingTheme || sender is not RadioButton radio || radio.Tag is not string theme) return;
        App.ApplyTheme(theme);
        SyncThemeControls(theme);
        settings = settings with { Theme = theme };
        settings.Save();
    }

    private void SetFiles(IEnumerable<string> paths, bool append)
    {
        var selection = (append ? files.Select(f => f.Path).Concat(paths) : paths)
            .Select(IOPath.GetFullPath)
            .Distinct(PathRules.Comparer)
            .ToArray();
        if (selection.Length > 10000) { SetStatus("每次最多选择 10000 项。", true); return; }
        files.Clear();
        foreach (var path in selection)
        {
            var isDir = Directory.Exists(path);
            var ext = IOPath.GetExtension(path);
            var kind = isDir ? "文件夹" : string.IsNullOrEmpty(ext) ? "文件" : ext.TrimStart('.').ToUpperInvariant();
            files.Add(new(path, IOPath.GetFileName(path), kind));
        }
        RefreshSelectionPresentation();
        InvalidatePreview();
        RefreshCommands();
        RunLivePreviewIfNeeded();
    }

    private void RefreshSelectionPresentation()
    {
        var hasFiles = files.Count > 0;
        var summary = ToolUiHelper.FormatSelectionSummary(Paths);
        SelectionLabel.Text = summary;
        SelectionHint.Text = hasFiles ? "可继续拖入追加，或点击行末 × 移除单项" : "支持拖放或从资源管理器右键进入";
        WindowContextSummary.Text = hasFiles ? summary : "右键菜单工具箱 · 准备就绪";
        DropHint.Visibility = hasFiles ? Visibility.Collapsed : Visibility.Visible;
        FileListFrame.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
        ClearFilesButton.IsEnabled = hasFiles;
    }

    private void ReloadCatalog()
    {
        settings = UserSettings.Load();
        catalog = PluginCatalog.Load(AppPaths.BuiltinPlugins, AppPaths.Plugins, settings.DisabledPlugins);
        loadingPlugins = true;
        PluginList.ItemsSource = catalog.Plugins.Select(p => new PluginState(p, !settings.DisabledPlugins.Contains(p.Manifest.Id))).ToList();
        loadingPlugins = false;
        PluginCountText.Text = catalog.Plugins.Count.ToString(CultureInfo.InvariantCulture);
        PluginNotice.Text = catalog.Errors.Count > 0
            ? string.Join(" | ", catalog.Errors)
            : "目录：" + AppPaths.Plugins + " · 修改清单后点刷新";
        builtCommandId = null;
        RefreshCommands();
        UpdateMenuStatus();
        RemovePluginButton.IsEnabled = false;
        if (marketCatalog != null) RefreshMarketList();
    }

    private void UpdateMenuStatus()
    {
        var installed = ShellRegistration.IsInstalled;
        MenuStatusText.Text = installed ? "已安装" : "未安装";
        MenuStatusBadge.SetResourceReference(Border.BackgroundProperty, installed ? "SuccessSoft" : "SurfaceSubtle");
        MenuStatusText.SetResourceReference(TextBlock.ForegroundProperty, installed ? "SuccessText" : "TextMuted");
        MenuState.Text = installed
            ? "当前用户已注册动态右键「工具箱」子菜单（自动按后缀过滤）。"
            : "尚未注册右键菜单；仍可直接打开工具箱或从下方一键安装。";
    }

    private void UpdateJobIndicators()
    {
        var count = jobs.Count;
        JobCountBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        JobCountText.Text = count.ToString(CultureInfo.InvariantCulture);
        JobsEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshCommands()
    {
        if (!ready) return;
        var id = Current?.Command.Id;
        var query = ToolSearch.Text.Trim();
        var selection = Paths;
        var applicable = OnlyApplicable.IsChecked == true && selection.Length > 0;
        var ranked = catalog.RankCommands(selection, query, applicable)
            .Select(r => new CommandItemView(r))
            .ToArray();
        ToolList.ItemsSource = ranked;
        ToolList.SelectedItem = ranked.FirstOrDefault(c => c.Command.Id == id) ?? ranked.FirstOrDefault();
        ToolCountBadge.Text = $"{ranked.Length} / {catalog.Commands.Count}";
        NoTools.Visibility = ranked.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAction();
    }

    private void ApplyCommandBadge(ToolCommand? command)
    {
        var (bgKey, fgKey, iconKey) = ToolUiHelper.VisualKeys(command);
        SelectedToolIconBadge.SetResourceReference(Border.BackgroundProperty, bgKey);
        SelectedToolIconGlyph.SetResourceReference(Shape.StrokeProperty, fgKey);
        SelectedToolIconGlyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty, iconKey);
        ToolGroupText.Text = command?.Group ?? "通用";
        ToolGroupBadge.Visibility = command == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnToolChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        var commandId = Current?.Command.Id;
        if (commandId == builtCommandId) return;
        builtCommandId = commandId;
        RebuildParameterForm(Current?.Command, initialValues: null);
    }

    private void RebuildParameterForm(ToolCommand? command, IReadOnlyDictionary<string, string>? initialValues)
    {
        InvalidatePreview();
        buildingParameters = true;
        ApplyCommandBadge(command);
        ToolTitle.Text = command?.Title ?? "没有匹配的工具";
        ToolDescription.Text = command?.Description ?? "清空搜索或取消“仅显示适用工具”，也可在插件页导入第三方工具。";
        NoParamsHint.Visibility = command != null && command.Parameters.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolSafetyNote.Text = ToolUiHelper.SafetyNote(command);

        ToolUiHelper.BuildParameterControls(
            this,
            ParameterPanel,
            command,
            parameterGetters,
            ParameterChanged,
            compact: false,
            initialValues: initialValues,
            statusNotifier: SetStatus);

        buildingParameters = false;
        UpdateAction();
        RunLivePreviewIfNeeded();
    }

    private void ParameterChanged()
    {
        if (buildingParameters) return;
        InvalidatePreview();
        if (Current?.Command.LivePreview == true)
        {
            previewDebounce.Stop();
            previewDebounce.Start();
        }
    }

    private void RunLivePreviewIfNeeded()
    {
        if (!ready || Current is not { } active || !active.Command.LivePreview || Paths.Length == 0) return;
        var outcome = ToolUiHelper.TryInstantPreview(active, Paths, Parameters());
        if (outcome.Ok)
        {
            preview = outcome.Plan;
            lastOutputs = [];
            ShowResults(outcome.Rows, []);
            ResultLabel.Text = "实时预览 · 确认后执行";
            SetStatus(outcome.Message);
        }
        else
        {
            preview = null;
            if (!string.IsNullOrEmpty(outcome.Message)) SetStatus(outcome.Message, true);
        }
        UpdateAction();
    }

    private void InvalidatePreview()
    {
        preview = null;
        if (ready)
        {
            ResultLabel.Text = "处理结果 / 预览";
            UpdateAction();
        }
    }

    private bool CanAutoRunNow(ToolCommand cmd)
    {
        var values = Parameters();
        return !cmd.Parameters.Any(p => p.Required && string.IsNullOrWhiteSpace(values.GetValueOrDefault(p.Key, "")));
    }

    private Dictionary<string, string> Parameters() =>
        parameterGetters.ToDictionary(p => p.Key, p => p.Value());

    private string Snapshot(RegisteredCommand command, Invocation request) =>
        command.Command.Id + "|" + Wire.Serialize(request.Paths) + "|" + Wire.Serialize(request.Parameters);

    private void UpdateAction()
    {
        if (!ready) return;
        var command = Current?.Command;
        ExecuteButton.IsEnabled = command != null && command.Selection.Matches(Paths);
        ExecuteButtonText.Text = command?.RequiresPreview == true
            ? preview.HasValue ? "确认执行" : "生成预览"
            : "执行工具";
        PreviewAgain.Visibility = command?.RequiresPreview == true && preview.HasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Enqueue(bool forcePreview = false)
    {
        if (Current is not { } command) return;
        try
        {
            var parameters = PluginCatalog.ValidateParameters(command.Command, Parameters());
            var phase = command.Command.RequiresPreview && (!preview.HasValue || forcePreview) ? "preview" : "execute";
            var request = new Invocation
            {
                CommandId = command.Command.Id,
                Paths = Paths,
                Parameters = parameters,
                Phase = phase,
                Plan = phase == "execute" ? preview : null
            };
            var job = new JobState(command.Command.Title + (phase == "preview" ? " · 预览" : ""));
            jobs.Insert(0, job);
            queue.Enqueue((command, request, job, Snapshot(command, request)));
            if (phase == "execute") InvalidatePreview();
            _ = DrainAsync();
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private async Task DrainAsync()
    {
        if (draining) return;
        draining = true;
        while (queue.TryDequeue(out var work))
        {
            if (work.Job.State == "已取消") continue;
            currentJob = work.Job;
            currentCanCancel = work.Command.Command.Cancellable || work.Request.Phase == "preview";
            using var cancellation = new CancellationTokenSource();
            currentCancellation = cancellation;
            work.Job.State = "运行中";
            SetStatus(work.Command.Command.Title + "…");
            TaskProgress.IsIndeterminate = true;
            try
            {
                var runner = new WorkerRunner(AppPaths.Worker, AppPaths.BuiltinPlugins, AppPaths.State);
                var result = await runner.RunAsync(work.Command, work.Request, value =>
                {
                    work.Job.Summary = value.Message;
                    SetStatus(value.Message);
                    if (value.Total > 0)
                    {
                        TaskProgress.IsIndeterminate = false;
                        TaskProgress.Value = Math.Clamp(100.0 * value.Current / value.Total, 0, 100);
                    }
                }, cancellation.Token);
                if (result.ClipboardText != null)
                {
                    try { Clipboard.SetText(result.ClipboardText); } catch (COMException) { }
                }
                work.Job.Result = result;
                work.Job.State = "已完成";
                work.Job.Summary = result.Message;
                if (result.Type == "preview" && Current is { } active &&
                    work.Snapshot == Snapshot(active, new Invocation { Paths = Paths, Parameters = Parameters() }))
                {
                    preview = result.Plan;
                    ResultLabel.Text = "请确认以下预览";
                }
                ShowResults(result.Rows, result.Type == "result" ? result.Outputs : []);
                SetStatus(result.Message);
                TaskProgress.Value = 100;
                if (result.UndoId != null)
                {
                    undoId = result.UndoId;
                    undoKind = work.Request.CommandId == "core.files.organize" ? "organize" : "rename";
                    UndoButton.IsEnabled = true;
                }
                else if (work.Request.Phase == "undo")
                {
                    pendingUndo = null;
                    pendingUndoKind = null;
                    RefreshUndoState();
                }
                if (result.Outputs.Length > 0 && work.Request.CommandId == "core.files.rename") SetFiles(result.Outputs, false);
            }
            catch (OperationCanceledException)
            {
                work.Job.State = "已取消";
                work.Job.Summary = "已停止；原件保留，已完成输出不删除。";
                SetStatus(work.Job.Summary);
            }
            catch (Exception ex)
            {
                work.Job.State = "失败";
                work.Job.Summary = ex.Message;
                SetStatus(ex.Message, true);
                if (work.Request.Phase == "undo" && pendingUndo != null)
                {
                    undoId = pendingUndo;
                    undoKind = pendingUndoKind ?? "rename";
                    pendingUndo = null;
                    pendingUndoKind = null;
                    UndoButton.IsEnabled = true;
                    SetStatus(ex.Message + " 撤销日志：" + IOPath.Combine(AppPaths.State, "undo"), true);
                }
            }
            finally
            {
                TaskProgress.IsIndeterminate = false;
                currentCancellation = null;
                currentJob = null;
                UpdateAction();
            }
        }
        draining = false;
        if (exitRequested) { allowClose = true; Close(); }
    }

    private void ShowResults(ResultRow[] rows, string[]? outputs = null)
    {
        if (outputs != null) lastOutputs = outputs;
        Results.ItemsSource = rows;
        var hasRows = rows.Length > 0;
        ResultsEmpty.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        ResultCountBadge.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        ResultCountText.Text = $"{rows.Length} 项";
        CopyResultsButton.IsEnabled = hasRows;

        var existingOutputs = lastOutputs.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
        var hasRowPaths = rows.Any(r => File.Exists(r.Target) || Directory.Exists(r.Target));
        var canLocate = hasRowPaths || existingOutputs.Length > 0;
        LocateOutputButton.IsEnabled = canLocate;
        OpenOutputButton.IsEnabled = canLocate;
        UseOutputsButton.IsEnabled = existingOutputs.Length > 0;
    }

    private void RefreshUndoState()
    {
        var last = ToolUiHelper.FindLastUndo();
        if (last.HasValue)
        {
            undoId = last.Value.UndoId;
            undoKind = last.Value.Kind;
            UndoButton.IsEnabled = true;
            UndoButton.ToolTip = last.Value.Label;
        }
        else
        {
            undoId = null;
            UndoButton.IsEnabled = false;
        }
    }

    private void SetStatus(string message, bool error = false)
    {
        Status.Text = message;
        Status.ToolTip = message;
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerText" : "TextSecondary");
        StatusDot.SetResourceReference(Border.BackgroundProperty, error ? "Danger" : "Success");
    }

    private void OnExecute(object sender, RoutedEventArgs e) => Enqueue();
    private void OnPreviewAgain(object sender, RoutedEventArgs e) => Enqueue(true);

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        ClearSearchButton.Visibility = string.IsNullOrEmpty(ToolSearch.Text) ? Visibility.Collapsed : Visibility.Visible;
        RefreshCommands();
    }

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        ToolSearch.Text = "";
        ToolSearch.Focus();
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e) => RefreshCommands();

    private void OnResetToolFilter(object sender, RoutedEventArgs e)
    {
        ToolSearch.Text = "";
        OnlyApplicable.IsChecked = false;
        RefreshCommands();
    }

    private void OnDropHintClick(object sender, MouseButtonEventArgs e) => OnAddFiles(sender, new RoutedEventArgs());

    private void OnDropZoneDragEnter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        DropHint.SetResourceReference(Border.BackgroundProperty, "SurfaceSelected");
        DropDashedRect.SetResourceReference(Shape.StrokeProperty, "Accent");
    }

    private void OnDropZoneDragLeave(object sender, DragEventArgs e) => ResetDropZoneStyle();
    private void OnWindowDragLeave(object sender, DragEventArgs e) => ResetDropZoneStyle();

    private void ResetDropZoneStyle()
    {
        DropHint.SetResourceReference(Border.BackgroundProperty, "SurfaceSubtle");
        DropDashedRect.SetResourceReference(Shape.StrokeProperty, "BorderControl");
    }

    private void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true };
        if (dialog.ShowDialog(this) == true) SetFiles(dialog.FileNames, true);
    }

    private void OnAddFolders(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = true };
        if (dialog.ShowDialog(this) == true) SetFiles(dialog.FolderNames, true);
    }

    private void OnClearFiles(object sender, RoutedEventArgs e) => SetFiles([], false);

    private void OnRemoveSingleFile(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SelectedFile item) return;
        files.Remove(item);
        RefreshSelectionPresentation();
        InvalidatePreview();
        RefreshCommands();
        RunLivePreviewIfNeeded();
    }

    private void OnDropFiles(object sender, DragEventArgs e)
    {
        ResetDropZoneStyle();
        if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped) SetFiles(dropped, true);
    }

    private void OnDragOverFiles(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnReloadPlugins(object sender, RoutedEventArgs e)
    {
        ReloadCatalog();
        SetStatus("插件清单已刷新；如需同步右键菜单请在设置页更新。");
    }

    private void OnOpenPluginsFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.Plugins);
        Process.Start(new ProcessStartInfo(AppPaths.Plugins) { UseShellExecute = true });
    }

    private void OnPluginSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RemovePluginButton.IsEnabled = PluginList.SelectedItem is PluginState selected && !selected.Plugin.Builtin;
    }

    private void OnCopyResults(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Results.ItemsSource is IEnumerable<ResultRow> rows)
            {
                Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(r => r.Source + "\t" + r.Target + "\t" + r.Detail)));
                SetStatus("已复制结果到剪贴板。");
            }
        }
        catch (COMException)
        {
            SetStatus("剪贴板被其他程序占用，请稍后重试。", true);
        }
    }

    private void OnLocateOutput(object sender, RoutedEventArgs e)
    {
        var target = ToolUiHelper.ResolveRowTargetPath(Results.SelectedItem as ResultRow, lastOutputs)
                     ?? (Results.ItemsSource as IEnumerable<ResultRow>)?.Select(r => r.Target).FirstOrDefault(p => File.Exists(p) || Directory.Exists(p));
        if (!ToolUiHelper.LocateInExplorer(target))
            SetStatus("当前结果中暂无可定位的本地文件。", false);
    }

    private void OnOpenOutput(object sender, RoutedEventArgs e)
    {
        var target = ToolUiHelper.ResolveRowTargetPath(Results.SelectedItem as ResultRow, lastOutputs)
                     ?? (Results.ItemsSource as IEnumerable<ResultRow>)?.Select(r => r.Target).FirstOrDefault(p => File.Exists(p) || Directory.Exists(p));
        if (!ToolUiHelper.OpenOutputPath(target))
            SetStatus("当前结果中暂无可打开的本地文件。", false);
    }

    private void OnUseOutputsAsSelection(object sender, RoutedEventArgs e)
    {
        var next = lastOutputs.Where(p => File.Exists(p) || Directory.Exists(p)).Distinct(PathRules.Comparer).ToArray();
        if (next.Length == 0) { SetStatus("没有可用作选区的输出文件。", false); return; }
        SetFiles(next, false);
        SetStatus($"已将 {next.Length} 个输出项设为当前选区，可继续选择下一步工具。");
    }

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var target = ToolUiHelper.ResolveRowTargetPath(Results.SelectedItem as ResultRow, lastOutputs);
        if (!string.IsNullOrEmpty(target)) ToolUiHelper.LocateInExplorer(target);
    }

    private void OnOpenQuickWindow(object sender, RoutedEventArgs e)
    {
        var inv = new Invocation
        {
            CommandId = Current?.Command.Id ?? "open-quick",
            Phase = "open",
            Paths = Paths
        };
        ((App)Application.Current).ShowQuickWindow(inv);
    }

    private void OnJobSelected(object sender, SelectionChangedEventArgs e)
    {
        var selected = JobList.SelectedItem as JobState;
        CancelJobButton.IsEnabled = selected != null && (selected == currentJob || selected.State == "排队中");
        if (selected?.Result != null) ShowResults(selected.Result.Rows, selected.Result.Outputs);
    }

    private void OnCancelJob(object sender, RoutedEventArgs e)
    {
        if (JobList.SelectedItem is not JobState job) return;
        if (job == currentJob)
        {
            if (currentCanCancel) { job.State = "正在取消"; currentCancellation?.Cancel(); }
            else SetStatus("正在提交磁盘变更；完成后可撤销。");
        }
        else if (job.State == "排队中")
        {
            job.State = "已取消";
            job.Summary = "尚未执行。";
        }
    }

    private void OnUndo(object sender, RoutedEventArgs e)
    {
        if (undoId == null) return;
        var targetCmdId = undoKind == "organize" ? "core.files.organize" : "core.files.rename";
        var command = catalog.Commands.FirstOrDefault(c => c.Command.Id == targetCmdId)
                      ?? catalog.Commands.FirstOrDefault(c => c.Command.Id is "core.files.rename" or "core.files.organize");
        if (command == null) return;

        var request = new Invocation
        {
            CommandId = command.Command.Id,
            Phase = "undo",
            Plan = JsonSerializer.SerializeToElement(new { undoId }, Wire.Json)
        };
        var job = new JobState(undoKind == "organize" ? "撤销最近的归档整理" : "撤销最近的重命名");
        jobs.Insert(0, job);
        queue.Enqueue((command, request, job, ""));
        pendingUndo = undoId;
        pendingUndoKind = undoKind;
        undoId = null;
        UndoButton.IsEnabled = false;
        _ = DrainAsync();
    }

    private void OnPluginEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || loadingPlugins || PluginList.ItemsSource is not IEnumerable<PluginState> plugins) return;
        var disabled = plugins.Where(p => !p.Enabled).Select(p => p.Plugin.Manifest.Id).ToHashSet();
        if (disabled.SetEquals(settings.DisabledPlugins)) return;
        settings = settings with { DisabledPlugins = disabled };
        settings.Save();
        ReloadCatalog();
    }

    private bool CommitStagedPackage(StagedPluginPackage staged, string dialogTitle)
    {
        var existing = catalog.Plugins.FirstOrDefault(p => p.Manifest.Id == staged.Manifest.Id);
        if (existing is { Builtin: true })
            throw new InvalidOperationException("内置插件不可被第三方包覆盖。");

        var perms = staged.Manifest.Permissions.Length == 0 ? "无" : string.Join(", ", staged.Manifest.Permissions);
        var header = existing == null
            ? $"安装 {staged.Manifest.Name} v{staged.Manifest.Version}（{staged.Manifest.License}）？"
            : $"将 {staged.Manifest.Name} 从 v{existing.Manifest.Version} 更新为 v{staged.Manifest.Version}（{staged.Manifest.License}）？";
        var prompt = $"{header}\n\n插件 ID：{staged.Manifest.Id}\n能力声明：{perms}\n\n独立进程不是权限沙箱：插件以当前用户身份执行，请仅安装信任的插件。";
        if (MessageBox.Show(this, prompt, dialogTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;

        PluginPackageInstaller.CommitInstall(staged, AppPaths.Plugins, allowOverwrite: existing != null);
        ReloadCatalog();
        var verb = existing == null ? "已安装" : "已更新";
        SetStatus($"{verb} {staged.Manifest.Name} v{staged.Manifest.Version}；如需同步右键菜单请在设置页更新。");
        return true;
    }

    private void OnImportPlugin(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择含 plugin.json 和入口程序的插件目录" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var staged = PluginPackageInstaller.StageFromDirectory(dialog.FolderName);
            CommitStagedPackage(staged, "导入插件目录");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private void OnImportPluginZip(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 RightToolbox 插件包 (.zip)",
            Filter = "插件压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var stagingRoot = IOPath.Combine(AppPaths.State, "imports");
            using var staged = PluginPackageInstaller.StageFromZip(dialog.FileName, stagingRoot);
            CommitStagedPackage(staged, "导入插件包 (.zip)");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private void OnRemovePlugin(object sender, RoutedEventArgs e)
    {
        if (PluginList.SelectedItem is not PluginState selected) return;
        if (selected.Plugin.Builtin) { SetStatus("内置插件可取消勾选停用；仅第三方插件支持卸载。"); return; }
        UninstallPluginById(selected.Plugin.Manifest.Id, selected.Name);
    }

    private bool UninstallPluginById(string pluginId, string displayName)
    {
        if (draining) { SetStatus("请在任务完成后卸载插件。"); return false; }
        if (MessageBox.Show(this, $"卸载 {displayName}？只移除其插件目录。", "卸载插件", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;
        try
        {
            PluginPackageInstaller.Uninstall(pluginId, AppPaths.Plugins);
            ReloadCatalog();
            SetStatus($"已卸载 {displayName}；如需同步右键菜单请在设置页更新。");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
            return false;
        }
    }

    private void OnPluginsSubTabChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        var showMarket = PluginsMarketTab.IsChecked == true;
        InstalledPluginsCard.Visibility = showMarket ? Visibility.Collapsed : Visibility.Visible;
        InstalledActionsPanel.Visibility = showMarket ? Visibility.Collapsed : Visibility.Visible;
        MarketPluginsCard.Visibility = showMarket ? Visibility.Visible : Visibility.Collapsed;
        if (showMarket && marketCatalog == null && !marketBusy)
            _ = SyncMarketAsync();
    }

    private void OnPickLocalMarketRepo(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择本地插件仓库目录（含 registry.json）" };
        if (dialog.ShowDialog(this) != true) return;
        MarketSourceBox.Text = dialog.FolderName;
        _ = SyncMarketAsync();
    }

    private void OnSyncMarket(object sender, RoutedEventArgs e) => _ = SyncMarketAsync();

    private void OnMarketSearchChanged(object sender, TextChangedEventArgs e) => RefreshMarketList();

    private async Task SyncMarketAsync()
    {
        if (marketBusy) return;
        marketBusy = true;
        SyncMarketButton.IsEnabled = false;
        var source = MarketSourceBox.Text.Trim();
        if (string.IsNullOrEmpty(source))
        {
            source = AppPaths.DefaultPluginMarketSource;
            MarketSourceBox.Text = source;
        }
        MarketStatusText.Text = "正在同步插件仓库索引…";
        try
        {
            marketCatalog = await PluginMarketClient.FetchAsync(source, catalog.Plugins);
            if (!string.Equals(settings.PluginMarketSource, source, StringComparison.Ordinal))
            {
                settings = settings with { PluginMarketSource = source };
                settings.Save();
            }
            RefreshMarketList();
            var mode = marketCatalog.IsLocal ? "本地仓库" : "GitHub / HTTPS";
            var readyCount = marketCatalog.Items.Count(i => i.Status != MarketPluginStatus.Unavailable);
            MarketStatusText.Text = $"{mode} · {marketCatalog.Source} · 共 {marketCatalog.Items.Length} 个插件（{readyCount} 个已构建可装 · SHA-256 校验）";
        }
        catch (Exception ex)
        {
            marketCatalog = null;
            MarketList.ItemsSource = null;
            MarketEmptyTitle.Text = "无法加载社区市场";
            MarketEmptyDesc.Text = ex.Message;
            MarketEmptyHint.Visibility = Visibility.Visible;
            MarketStatusText.Text = "同步失败：" + ex.Message;
            SetStatus("插件市场同步失败：" + ex.Message, true);
        }
        finally
        {
            marketBusy = false;
            SyncMarketButton.IsEnabled = true;
        }
    }

    private void RefreshMarketList()
    {
        if (marketCatalog == null)
        {
            MarketList.ItemsSource = null;
            MarketEmptyHint.Visibility = Visibility.Visible;
            return;
        }

        var installedById = catalog.Plugins.ToDictionary(p => p.Manifest.Id, StringComparer.Ordinal);
        var query = MarketSearchBox.Text.Trim();
        var views = marketCatalog.Items
            .Select(item =>
            {
                installedById.TryGetValue(item.Entry.Id, out var current);
                var installedVer = current?.Manifest.Version ?? "";
                var status = string.IsNullOrEmpty(item.ArchiveSource) || string.IsNullOrEmpty(item.ExpectedSha256)
                    ? (current != null ? MarketPluginStatus.Installed : MarketPluginStatus.Unavailable)
                    : current == null
                        ? MarketPluginStatus.NotInstalled
                        : PluginMarketClient.CompareVersions(installedVer, item.LatestVersion) < 0
                            ? MarketPluginStatus.UpdateAvailable
                            : MarketPluginStatus.Installed;
                return new MarketItemView(item with { InstalledVersion = installedVer, Status = status });
            })
            .Where(v => string.IsNullOrEmpty(query) ||
                        v.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        v.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        v.Summary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        v.Group.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        v.Item.Entry.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        MarketList.ItemsSource = views;
        MarketEmptyTitle.Text = views.Length == 0 ? "没有匹配的社区插件" : "";
        MarketEmptyDesc.Text = views.Length == 0 ? "尝试清空搜索关键字或切换其他插件仓库。" : "";
        MarketEmptyHint.Visibility = views.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnMarketItemAction(object sender, RoutedEventArgs e)
    {
        if (marketBusy || (sender as FrameworkElement)?.Tag is not MarketItemView view) return;
        if (!view.CanAct) return;
        marketBusy = true;
        SyncMarketButton.IsEnabled = false;
        MarketStatusText.Text = $"正在获取并校验 {view.Name} v{view.Item.LatestVersion}…";
        try
        {
            var stagingRoot = IOPath.Combine(AppPaths.State, "imports");
            using var staged = await PluginMarketClient.DownloadAndStageAsync(view.Item, stagingRoot);
            if (CommitStagedPackage(staged, view.Item.Status == MarketPluginStatus.UpdateAvailable ? "更新社区插件" : "安装社区插件"))
            {
                RefreshMarketList();
                MarketStatusText.Text = $"已就绪：{view.Name} v{staged.Manifest.Version}（SHA-256 校验通过）";
            }
            else
            {
                MarketStatusText.Text = "已取消安装。";
            }
        }
        catch (Exception ex)
        {
            MarketStatusText.Text = "安装失败：" + ex.Message;
            SetStatus(ex.Message, true);
        }
        finally
        {
            marketBusy = false;
            SyncMarketButton.IsEnabled = true;
        }
    }

    private void OnMarketItemUninstall(object sender, RoutedEventArgs e)
    {
        if (marketBusy || (sender as FrameworkElement)?.Tag is not MarketItemView view) return;
        if (UninstallPluginById(view.Id, view.Name))
        {
            RefreshMarketList();
            MarketStatusText.Text = $"已卸载 {view.Name}";
        }
    }

    private void OnInstallMenu(object sender, RoutedEventArgs e)
    {
        try
        {
            ShellRegistration.Register(catalog, Environment.ProcessPath!, AppPaths.ShellDll, AppPaths.Requests);
            ReloadCatalog();
            SetStatus("已安装当前用户的动态工具箱菜单（自动按文件后缀匹配）；Windows 11 可在「显示更多选项」使用。");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private void OnUninstallMenu(object sender, RoutedEventArgs e)
    {
        try
        {
            ShellRegistration.Unregister();
            ReloadCatalog();
            SetStatus("已移除工具箱菜单，系统原有菜单保持不变。");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private void OnOpenData(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(AppPaths.State) { UseShellExecute = true });

    private void OnTraySettingChanged(object sender, RoutedEventArgs e)
    {
        settings = settings with { MinimizeToTray = TraySetting.IsChecked == true };
        settings.Save();
    }

    private void OnQuickWindowSettingChanged(object sender, RoutedEventArgs e)
    {
        settings = settings with
        {
            PreferQuickWindow = PreferQuickWindowSetting.IsChecked == true,
            QuickWindowTopmost = QuickWindowTopmostSetting.IsChecked == true
        };
        settings.Save();
    }

    private void RequestExit()
    {
        if (draining)
        {
            exitRequested = true;
            if (currentCanCancel) currentCancellation?.Cancel();
            foreach (var work in queue) work.Job.State = "已取消";
            SetStatus("等待正在提交的操作结束后退出…");
        }
        else
        {
            allowClose = true;
            Close();
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;
        if (settings.MinimizeToTray) { e.Cancel = true; Hide(); tray.Visible = true; return; }
        if (draining) { e.Cancel = true; RequestExit(); }
    }
}
