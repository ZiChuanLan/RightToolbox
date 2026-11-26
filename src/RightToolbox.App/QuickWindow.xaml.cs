using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using RightToolbox.Core;
using IOPath = System.IO.Path;

namespace RightToolbox.App;

public partial class QuickWindow : Window
{
    private readonly Dictionary<string, Func<string>> parameterGetters = new(StringComparer.Ordinal);
    private readonly DispatcherTimer previewDebounce;
    private PluginCatalog catalog = new();
    private UserSettings settings = UserSettings.Load();
    private string[] paths = [];
    private RegisteredCommand? activeCommand;
    private JsonElement? previewPlan;
    private string[] lastOutputs = [];
    private string? undoId;
    private CancellationTokenSource? runCts;
    private bool running;
    private bool buildingParams;
    private bool pendingAutoRun;
    private bool captureMode;

    public QuickWindow()
    {
        InitializeComponent();
        Icon = ToolUiHelper.LoadAppIconImageSource();
        previewDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        previewDebounce.Tick += (_, _) =>
        {
            previewDebounce.Stop();
            RunLivePreviewIfNeeded();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ToolUiHelper.ApplyRoundedCorners(this);
    }

    public void LoadInvocation(Invocation invocation, PluginCatalog currentCatalog, UserSettings currentSettings, bool isCapture = false)
    {
        catalog = currentCatalog;
        settings = currentSettings;
        captureMode = isCapture;
        Topmost = !captureMode && settings.QuickWindowTopmost;
        SyncPinIcon();

        if (invocation.Paths.Length > 0)
            paths = invocation.Paths.Select(IOPath.GetFullPath).Distinct(PathRules.Comparer).ToArray();

        SelectionPill.Text = ToolUiHelper.FormatSelectionSummary(paths);
        SelectionPill.ToolTip = string.Join(Environment.NewLine, paths);

        var target = catalog.Commands.FirstOrDefault(c => c.Command.Id == invocation.CommandId);
        if (target != null)
        {
            ShowToolView(target, autoTrigger: true);
        }
        else
        {
            ShowPickerView();
            if (invocation.CommandId is not ("open" or "open-quick" or "open-main" or ""))
                SetStatus("此工具已停用或不存在，已显示当前适用工具。", true);
        }

        if (!captureMode)
        {
            UpdateLayout();
            ToolUiHelper.PositionNearCursor(this);
        }
    }

    private void SyncPinIcon()
    {
        PinGlyph.SetResourceReference(Shape.StrokeProperty, Topmost ? "Accent" : "TextSecondary");
        PinButton.ToolTip = Topmost ? "已置顶（点击取消置顶）" : "置顶快捷浮窗";
    }

    private void ShowPickerView()
    {
        activeCommand = null;
        previewPlan = null;
        PickerView.Visibility = Visibility.Visible;
        ToolView.Visibility = Visibility.Collapsed;
        RunBtn.Visibility = Visibility.Collapsed;
        CancelBtn.Visibility = Visibility.Collapsed;
        UndoBtn.Visibility = Visibility.Collapsed;
        RefreshPickerGrid();
        SetStatus(paths.Length == 0 ? "可拖放文件到此浮窗" : "请选择要执行的操作");
    }

    private void RefreshPickerGrid()
    {
        var query = QuickSearch.Text.Trim();
        var ranked = catalog.RankCommands(paths, query, onlyApplicable: true)
            .Select(r => new CommandItemView(r))
            .ToArray();
        QuickToolGrid.ItemsSource = ranked;
        QuickCountText.Text = $"{ranked.Length} 项适用";
        PickerEmptyHint.Visibility = ranked.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowToolView(RegisteredCommand command, bool autoTrigger, IReadOnlyDictionary<string, string>? initialValues = null)
    {
        activeCommand = command;
        previewPlan = null;
        lastOutputs = [];
        undoId = null;
        UndoBtn.Visibility = Visibility.Collapsed;
        ResultCard.Visibility = Visibility.Collapsed;
        Results.ItemsSource = null;
        LocateOutputBtn.Visibility = Visibility.Collapsed;
        OpenOutputBtn.Visibility = Visibility.Collapsed;

        PickerView.Visibility = Visibility.Collapsed;
        ToolView.Visibility = Visibility.Visible;
        RunBtn.Visibility = Visibility.Visible;

        var cmd = command.Command;
        var (bgKey, fgKey, iconKey) = ToolUiHelper.VisualKeys(cmd);
        ActiveBadge.SetResourceReference(Border.BackgroundProperty, bgKey);
        ActiveGlyph.SetResourceReference(Shape.StrokeProperty, fgKey);
        ActiveGlyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty, iconKey);
        ActiveTitle.Text = cmd.Title;
        ActiveDesc.Text = cmd.Description;
        ActiveGroup.Text = cmd.Group;
        ToolSafetyLabel.Text = ToolUiHelper.SafetyNote(cmd);

        buildingParams = true;
        ToolUiHelper.BuildParameterControls(
            this,
            ParameterPanel,
            cmd,
            parameterGetters,
            OnParameterEdited,
            compact: true,
            initialValues: initialValues,
            statusNotifier: SetStatus);
        buildingParams = false;
        NoParamsHint.Visibility = cmd.Parameters.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateRunButton();

        if (autoTrigger)
        {
            if (cmd.LivePreview && paths.Length > 0)
            {
                RunLivePreviewIfNeeded();
            }
            else if (cmd.AutoRun && paths.Length > 0 && CanAutoRunNow(cmd))
            {
                if (IsVisible) _ = ExecuteCurrentAsync();
                else pendingAutoRun = true;
            }
        }
        else if (cmd.LivePreview && paths.Length > 0)
        {
            RunLivePreviewIfNeeded();
        }
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (!captureMode) ToolUiHelper.PositionNearCursor(this);
        if (pendingAutoRun)
        {
            pendingAutoRun = false;
            _ = ExecuteCurrentAsync();
        }
    }

    private bool CanAutoRunNow(ToolCommand cmd)
    {
        var values = CollectParameters();
        return !cmd.Parameters.Any(p => p.Required && string.IsNullOrWhiteSpace(values.GetValueOrDefault(p.Key, "")));
    }

    private Dictionary<string, string> CollectParameters() =>
        parameterGetters.ToDictionary(kv => kv.Key, kv => kv.Value());

    private void OnParameterEdited()
    {
        if (buildingParams || activeCommand == null) return;
        previewPlan = null;
        UpdateRunButton();
        if (activeCommand.Command.LivePreview)
        {
            previewDebounce.Stop();
            previewDebounce.Start();
        }
    }

    private void RunLivePreviewIfNeeded()
    {
        if (activeCommand == null || !activeCommand.Command.LivePreview || paths.Length == 0) return;
        var outcome = ToolUiHelper.TryInstantPreview(activeCommand, paths, CollectParameters());
        if (outcome.Ok)
        {
            previewPlan = outcome.Plan;
            ShowResults(outcome.Rows, "实时预览");
            SetStatus(outcome.Message);
        }
        else
        {
            previewPlan = null;
            if (!string.IsNullOrEmpty(outcome.Message)) SetStatus(outcome.Message, true);
        }
        UpdateRunButton();
    }

    private void UpdateRunButton()
    {
        if (activeCommand == null)
        {
            RunBtn.IsEnabled = false;
            return;
        }
        var cmd = activeCommand.Command;
        RunBtn.IsEnabled = !running && cmd.Selection.Matches(paths);
        RunBtnText.Text = cmd.RequiresPreview
            ? (previewPlan.HasValue ? "确认执行" : "生成预览")
            : "立即执行";
    }

    private async Task ExecuteCurrentAsync()
    {
        if (activeCommand == null || running) return;
        var command = activeCommand;
        Dictionary<string, string> parameters;
        try
        {
            parameters = PluginCatalog.ValidateParameters(command.Command, CollectParameters());
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
            return;
        }

        var phase = command.Command.RequiresPreview && !previewPlan.HasValue ? "preview" : "execute";
        var request = new Invocation
        {
            CommandId = command.Command.Id,
            Paths = paths,
            Parameters = parameters,
            Phase = phase,
            Plan = phase == "execute" ? previewPlan : null
        };

        running = true;
        runCts = new CancellationTokenSource();
        CancelBtn.Visibility = command.Command.Cancellable || phase == "preview" ? Visibility.Visible : Visibility.Collapsed;
        TaskProgress.Visibility = Visibility.Visible;
        TaskProgress.IsIndeterminate = true;
        UpdateRunButton();
        SetStatus(command.Command.Title + (phase == "preview" ? " · 正在预览…" : " · 执行中…"));

        try
        {
            var runner = new WorkerRunner(AppPaths.Worker, AppPaths.BuiltinPlugins, AppPaths.State);
            var result = await runner.RunAsync(command, request, ev =>
            {
                Dispatcher.Invoke(() =>
                {
                    SetStatus(ev.Message);
                    if (ev.Total > 0)
                    {
                        TaskProgress.IsIndeterminate = false;
                        TaskProgress.Value = Math.Clamp(100.0 * ev.Current / ev.Total, 0, 100);
                    }
                });
            }, runCts.Token);

            if (result.ClipboardText != null)
            {
                try { Clipboard.SetText(result.ClipboardText); } catch (COMException) { }
            }

            if (result.Type == "preview")
            {
                previewPlan = result.Plan;
                ShowResults(result.Rows, "待确认预览");
            }
            else
            {
                previewPlan = null;
                lastOutputs = result.Outputs;
                ShowResults(result.Rows, "处理结果");
                if (result.Outputs.Length > 0 && command.Command.Id == "core.files.rename")
                {
                    paths = result.Outputs;
                    SelectionPill.Text = ToolUiHelper.FormatSelectionSummary(paths);
                }
                if (result.UndoId != null)
                {
                    undoId = result.UndoId;
                    UndoBtn.Visibility = Visibility.Visible;
                }
            }
            SetStatus(result.Message);
        }
        catch (OperationCanceledException)
        {
            SetStatus("已停止任务；原文件未受损。", false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            running = false;
            runCts?.Dispose();
            runCts = null;
            CancelBtn.Visibility = Visibility.Collapsed;
            TaskProgress.Visibility = Visibility.Collapsed;
            TaskProgress.IsIndeterminate = false;
            UpdateRunButton();
        }
    }

    private void ShowResults(ResultRow[] rows, string title)
    {
        Results.ItemsSource = rows;
        ResultHeader.Text = title;
        ResultCountText.Text = rows.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ResultCard.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var hasFileOutput = rows.Any(r => File.Exists(r.Target) || Directory.Exists(r.Target)) ||
                            lastOutputs.Any(p => File.Exists(p) || Directory.Exists(p));
        LocateOutputBtn.Visibility = hasFileOutput ? Visibility.Visible : Visibility.Collapsed;
        OpenOutputBtn.Visibility = hasFileOutput ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.Text = message;
        StatusText.ToolTip = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerText" : "TextSecondary");
        StatusDot.SetResourceReference(Border.BackgroundProperty, error ? "Danger" : "Success");
    }

    private void OnQuickToolCardClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CommandItemView item) return;
        ShowToolView(item.Registered, autoTrigger: true);
    }

    private void OnBackToPicker(object sender, RoutedEventArgs e)
    {
        if (running) return;
        ShowPickerView();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        ClearQuickSearch.Visibility = string.IsNullOrEmpty(QuickSearch.Text) ? Visibility.Collapsed : Visibility.Visible;
        RefreshPickerGrid();
    }

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        QuickSearch.Text = "";
        QuickSearch.Focus();
    }

    private void OnRun(object sender, RoutedEventArgs e) => _ = ExecuteCurrentAsync();
    private void OnCancel(object sender, RoutedEventArgs e) => runCts?.Cancel();

    private async void OnUndo(object sender, RoutedEventArgs e)
    {
        if (running || string.IsNullOrEmpty(undoId) || activeCommand == null) return;
        running = true;
        UpdateRunButton();
        SetStatus("正在撤销…");
        try
        {
            var runner = new WorkerRunner(AppPaths.Worker, AppPaths.BuiltinPlugins, AppPaths.State);
            var req = new Invocation
            {
                CommandId = activeCommand.Command.Id,
                Phase = "undo",
                Plan = JsonSerializer.SerializeToElement(new { undoId }, Wire.Json)
            };
            var result = await runner.RunAsync(activeCommand, req);
            undoId = null;
            UndoBtn.Visibility = Visibility.Collapsed;
            SetStatus(result.Message);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            running = false;
            UpdateRunButton();
        }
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
            SetStatus("剪贴板被占用，请稍后重试。", true);
        }
    }

    private void OnLocateOutput(object sender, RoutedEventArgs e)
    {
        var target = ToolUiHelper.ResolveRowTargetPath(Results.SelectedItem as ResultRow, lastOutputs)
                     ?? (Results.ItemsSource as IEnumerable<ResultRow>)?.Select(r => r.Target).FirstOrDefault(p => File.Exists(p) || Directory.Exists(p));
        if (!ToolUiHelper.LocateInExplorer(target))
            SetStatus("当前结果不含本地文件路径。", false);
    }

    private void OnOpenOutput(object sender, RoutedEventArgs e)
    {
        var target = ToolUiHelper.ResolveRowTargetPath(Results.SelectedItem as ResultRow, lastOutputs)
                     ?? (Results.ItemsSource as IEnumerable<ResultRow>)?.Select(r => r.Target).FirstOrDefault(p => File.Exists(p) || Directory.Exists(p));
        if (!ToolUiHelper.OpenOutputPath(target))
            SetStatus("当前结果不含可打开的本地文件。", false);
    }

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var target = ToolUiHelper.ResolveRowTargetPath(Results.SelectedItem as ResultRow, lastOutputs);
        if (!string.IsNullOrEmpty(target)) ToolUiHelper.LocateInExplorer(target);
    }

    private void OnTogglePin(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        settings = settings with { QuickWindowTopmost = Topmost };
        settings.Save();
        SyncPinIcon();
    }

    private void OnOpenMainWindow(object sender, RoutedEventArgs e)
    {
        var paramSnapshot = activeCommand != null ? CollectParameters() : null;
        var cmdId = activeCommand?.Command.Id;
        ((App)Application.Current).PromoteToMainWindow(paths, cmdId, paramSnapshot);
        Close();
    }

    private void OnDropFiles(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
        {
            paths = dropped.Select(IOPath.GetFullPath).Distinct(PathRules.Comparer).ToArray();
            SelectionPill.Text = ToolUiHelper.FormatSelectionSummary(paths);
            if (activeCommand != null)
            {
                if (!activeCommand.Command.Selection.Matches(paths)) ShowPickerView();
                else if (activeCommand.Command.LivePreview) RunLivePreviewIfNeeded();
                UpdateRunButton();
            }
            else
            {
                RefreshPickerGrid();
            }
        }
    }

    private void OnDragOverFiles(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (running) runCts?.Cancel();
    }
}
