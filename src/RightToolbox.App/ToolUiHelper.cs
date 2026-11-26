using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using RightToolbox.Core;
using IOPath = System.IO.Path;

namespace RightToolbox.App;

public sealed class CommandItemView(RankedCommand ranked)
{
    public RankedCommand Ranked { get; } = ranked;
    public RegisteredCommand Registered => Ranked.Registered;
    public ToolCommand Command => Ranked.Command;
    public string Group => Command.Group;
    public bool Recommended => Ranked.Recommended;
    public bool Applicable => Ranked.Applicable;
    public double ItemOpacity => Ranked.Applicable ? 1.0 : 0.48;
    public Visibility RecommendedVisibility => Ranked.Recommended ? Visibility.Visible : Visibility.Collapsed;
    public Geometry? IconGeometry => Application.Current?.TryFindResource(ToolUiHelper.IconKey(Command)) as Geometry;
}

public sealed record InstantPreviewOutcome(bool Ok, JsonElement? Plan, ResultRow[] Rows, string Message);

public static class ToolUiHelper
{
    private const int DwmWindowCornerPreference = 33;
    private const int DwmCornerRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void ApplyRoundedCorners(Window window)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var round = DwmCornerRound;
        _ = DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref round, sizeof(int));
    }

    public static ImageSource? LoadAppIconImageSource()
    {
        try
        {
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/RightToolbox.ico"))?.Stream;
            if (stream == null) return null;
            return BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/RightToolbox.ico"))?.Stream;
            if (stream != null) return new System.Drawing.Icon(stream);
        }
        catch (Exception) { }
        return System.Drawing.SystemIcons.Application;
    }

    public static string IconKey(ToolCommand? command)
    {
        if (command == null) return "IconFile";
        var key = command.Icon switch
        {
            "copy-path" => "IconCopyPath",
            "rename" => "IconRename",
            "organize" => "IconOrganize",
            "dedupe" => "IconDedupe",
            "folder-size" => "IconFolderSize",
            "hash" => "IconHash",
            "lock-inspect" => "IconLockInspect",
            "lock-readonly" => "IconLockReadonly",
            "encrypt" => "IconEncrypt",
            "decrypt" => "IconDecrypt",
            "image-compress" => "IconImageCompress",
            "image-convert" => "IconImageConvert",
            "image-resize" => "IconImageResize",
            "image-exif" => "IconImageExif",
            "archive-pack" => "IconArchivePack",
            "archive-extract" => "IconArchiveExtract",
            "images-pdf" => "IconImagesPdf",
            "doc-pdf" => "IconDocPdf",
            "text-encoding" => "IconTextEncoding",
            "code-format" => "IconCodeFormat",
            "video-compress" => "IconVideoCompress",
            "media-convert" => "IconMediaConvert",
            "transfer" => "IconTransfer",
            _ => ""
        };
        if (key.Length > 0) return key;
        return GroupVisualKeys(command.Group).IconKey;
    }

    public static (string BgKey, string FgKey, string IconKey) GroupVisualKeys(string? group) => group switch
    {
        "文件" => ("CatFileBg", "CatFileFg", "IconFile"),
        "安全" => ("CatSecurityBg", "CatSecurityFg", "IconLockInspect"),
        "图片" => ("CatImageBg", "CatImageFg", "IconImage"),
        "归档" => ("CatArchiveBg", "CatArchiveFg", "IconArchivePack"),
        "音视频" or "视频" => ("CatVideoBg", "CatVideoFg", "IconVideo"),
        "文档" => ("CatDocBg", "CatDocFg", "IconDoc"),
        "文本" => ("CatTextBg", "CatTextFg", "IconCodeFormat"),
        "传输" => ("CatTransferBg", "CatTransferFg", "IconTransfer"),
        _ => ("CatDefaultBg", "CatDefaultFg", "IconSpark")
    };

    public static (string BgKey, string FgKey, string IconKey) VisualKeys(ToolCommand? command)
    {
        var (bgKey, fgKey, _) = GroupVisualKeys(command?.Group);
        return (bgKey, fgKey, IconKey(command));
    }

    public static string SafetyNote(ToolCommand? command) => command switch
    {
        null => "请先选择一个工具",
        { LivePreview: true } => "调整参数即实时预览结果，核对无误后确认提交；支持一键撤销",
        { Id: "core.transfer.localsend" } => "先连接校验设备名与证书指纹，再点对点局域网传输",
        { Id: "core.inspect.encrypt" } => "使用 PBKDF2 + AES-256-GCM 本地加密为 .rtlock，默认保留原件",
        { Id: "core.inspect.decrypt" } => "输入口令验证完整性并还原原始文件名",
        { Id: "core.inspect.lockers" } => "默认仅查询占用进程；开启释放开关后才会结束非系统外部进程",
        { Id: "core.files.copy-paths" } or { Id: "core.files.sha256" } or { Id: "core.files.dedupe" } or { Id: "core.files.folder-size" } => "只读分析或复制操作，不会改动源文件",
        _ => "非破坏性处理 · 默认保留源文件并生成新输出"
    };

    public static string FormatSelectionSummary(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return "尚未选择文件";
        if (paths.Count == 1)
        {
            var single = paths[0];
            var name = IOPath.GetFileName(single);
            if (string.IsNullOrEmpty(name)) name = single;
            if (Directory.Exists(single)) return $"已选文件夹：{name}";
            try
            {
                var info = new FileInfo(single);
                if (info.Exists) return $"{name} · {FormatBytes(info.Length)}";
            }
            catch (IOException) { }
            return name;
        }

        var fileCount = 0;
        var dirCount = 0;
        long totalBytes = 0;
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (Directory.Exists(path)) { dirCount++; continue; }
            fileCount++;
            var ext = IOPath.GetExtension(path);
            if (!string.IsNullOrEmpty(ext)) exts.Add(ext.ToLowerInvariant());
            try { totalBytes += new FileInfo(path).Length; } catch (IOException) { }
        }

        var kindPart = (fileCount, dirCount) switch
        {
            (> 0, > 0) => $"已选 {fileCount} 个文件 + {dirCount} 个文件夹",
            (0, > 0) => $"已选 {dirCount} 个文件夹",
            _ => $"已选 {fileCount} 个文件"
        };
        var extPart = exts.Count is > 0 and <= 3 ? " (" + string.Join(" · ", exts.Order()) + ")" : exts.Count > 3 ? $" ({exts.Count} 种格式)" : "";
        var sizePart = totalBytes > 0 ? $" · {FormatBytes(totalBytes)}" : "";
        return kindPart + extPart + sizePart;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:F1} {units[unit]}";
    }

    public static void BuildParameterControls(
        Window owner,
        Panel container,
        ToolCommand? command,
        Dictionary<string, Func<string>> getters,
        Action onChanged,
        bool compact = false,
        IReadOnlyDictionary<string, string>? initialValues = null,
        Action<string, bool>? statusNotifier = null)
    {
        container.Children.Clear();
        getters.Clear();
        if (command == null) return;

        var setters = new Dictionary<string, Action<string>>(StringComparer.Ordinal);

        // Special LAN discovery bar for LocalSend
        if (command.Id == "core.transfer.localsend")
        {
            container.Children.Add(BuildLocalSendDiscoveryBar(setters, statusNotifier));
        }

        var wrap = new WrapPanel();
        container.Children.Add(wrap);

        foreach (var field in command.Parameters)
        {
            var initial = initialValues != null && initialValues.TryGetValue(field.Key, out var supplied)
                ? supplied
                : field.Default;

            var useSlider = field.Type == "number" && field.Min.HasValue && field.Max.HasValue && (field.Max.Value - field.Min.Value) <= 200;
            var fullWidthCompact = compact && (field.Type == "folder" || useSlider || field.Type == "password" || field.Key == "pattern");
            var blockWidth = compact
                ? (fullWidthCompact ? 416 : 204)
                : (useSlider ? 248 : field.Type == "number" ? 146 : field.Type == "toggle" ? 140 : field.Type == "folder" ? 310 : field.Type == "password" ? 230 : 188);

            var block = new StackPanel
            {
                Width = blockWidth,
                Margin = new Thickness(0, 0, fullWidthCompact ? 0 : (compact ? 8 : 12), compact ? 8 : 8)
            };
            var labelText = new TextBlock
            {
                Text = field.Label,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Margin = new Thickness(0, 0, 0, 5)
            };
            labelText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            block.Children.Add(labelText);

            if (field.Type == "select")
            {
                var select = new ComboBox
                {
                    ItemsSource = field.Options,
                    SelectedItem = field.Options.Contains(initial) ? initial : field.Default
                };
                AutomationProperties.SetName(select, field.Label);
                select.SelectionChanged += (_, _) => onChanged();
                getters[field.Key] = () => select.SelectedItem as string ?? "";
                setters[field.Key] = v => { if (field.Options.Contains(v)) select.SelectedItem = v; };
                block.Children.Add(select);
            }
            else if (field.Type == "toggle")
            {
                var toggle = new CheckBox
                {
                    Content = "启用此项",
                    IsChecked = initial == "true",
                    Height = 34,
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetName(toggle, field.Label);
                toggle.Checked += (_, _) => onChanged();
                toggle.Unchecked += (_, _) => onChanged();
                getters[field.Key] = () => toggle.IsChecked == true ? "true" : "false";
                setters[field.Key] = v => toggle.IsChecked = v == "true";
                block.Children.Add(toggle);
            }
            else if (field.Type == "password")
            {
                var pwdRow = new Grid();
                pwdRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pwdRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var pwd = new PasswordBox { Password = initial, Padding = new Thickness(10, 0, 10, 0) };
                var plain = new TextBox { Text = initial, Tag = field.Hint, Visibility = Visibility.Collapsed };
                AutomationProperties.SetName(pwd, field.Label);
                AutomationProperties.SetName(plain, field.Label);

                var syncing = false;
                pwd.PasswordChanged += (_, _) =>
                {
                    if (syncing) return;
                    syncing = true;
                    plain.Text = pwd.Password;
                    syncing = false;
                    onChanged();
                };
                plain.TextChanged += (_, _) =>
                {
                    if (syncing) return;
                    syncing = true;
                    pwd.Password = plain.Text;
                    syncing = false;
                    onChanged();
                };

                var eyeBtn = new Button
                {
                    Height = 34,
                    Width = 36,
                    Padding = new Thickness(0),
                    Margin = new Thickness(6, 0, 0, 0),
                    ToolTip = "显示 / 隐藏口令"
                };
                var eyePath = new System.Windows.Shapes.Path
                {
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    StrokeThickness = 1.5,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                eyePath.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "IconEye");
                eyePath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextSecondary");
                eyeBtn.Content = eyePath;
                eyeBtn.Click += (_, _) =>
                {
                    var showPlain = plain.Visibility != Visibility.Visible;
                    plain.Visibility = showPlain ? Visibility.Visible : Visibility.Collapsed;
                    pwd.Visibility = showPlain ? Visibility.Collapsed : Visibility.Visible;
                    eyePath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, showPlain ? "Accent" : "TextSecondary");
                };

                Grid.SetColumn(pwd, 0);
                Grid.SetColumn(plain, 0);
                Grid.SetColumn(eyeBtn, 1);
                pwdRow.Children.Add(pwd);
                pwdRow.Children.Add(plain);
                pwdRow.Children.Add(eyeBtn);

                getters[field.Key] = () => pwd.Password;
                setters[field.Key] = v => { pwd.Password = v; plain.Text = v; };
                block.Children.Add(pwdRow);
            }
            else if (useSlider)
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });

                var parsed = double.TryParse(initial, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)
                    ? Math.Clamp(val, field.Min!.Value, field.Max!.Value)
                    : field.Min!.Value;

                var slider = new Slider
                {
                    Minimum = field.Min!.Value,
                    Maximum = field.Max!.Value,
                    Value = parsed,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                var numBox = new TextBox
                {
                    Text = ((int)Math.Round(parsed)).ToString(CultureInfo.InvariantCulture),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Padding = new Thickness(6, 0, 6, 0)
                };
                AutomationProperties.SetName(slider, field.Label);
                AutomationProperties.SetName(numBox, field.Label + "数值");

                var syncing = false;
                slider.ValueChanged += (_, _) =>
                {
                    if (syncing) return;
                    syncing = true;
                    numBox.Text = ((int)Math.Round(slider.Value)).ToString(CultureInfo.InvariantCulture);
                    syncing = false;
                    onChanged();
                };
                numBox.TextChanged += (_, _) =>
                {
                    if (syncing) return;
                    if (double.TryParse(numBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed))
                    {
                        syncing = true;
                        slider.Value = Math.Clamp(typed, field.Min.Value, field.Max.Value);
                        syncing = false;
                    }
                    onChanged();
                };

                Grid.SetColumn(slider, 0);
                Grid.SetColumn(numBox, 1);
                row.Children.Add(slider);
                row.Children.Add(numBox);
                getters[field.Key] = () => numBox.Text;
                setters[field.Key] = v => numBox.Text = v;
                block.Children.Add(row);
            }
            else if (field.Type == "folder")
            {
                var input = new TextBox { Text = initial, Tag = "留空默认保存到原文件夹" };
                AutomationProperties.SetName(input, field.Label);
                input.TextChanged += (_, _) => onChanged();

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(input, 0);
                var browse = new Button
                {
                    Content = "浏览…",
                    Height = 34,
                    Padding = new Thickness(12, 0, 12, 0),
                    Margin = new Thickness(8, 0, 0, 0)
                };
                browse.Click += (_, _) =>
                {
                    var dialog = new OpenFolderDialog();
                    if (dialog.ShowDialog(owner) == true) input.Text = dialog.FolderName;
                };
                Grid.SetColumn(browse, 1);
                row.Children.Add(input);
                row.Children.Add(browse);

                getters[field.Key] = () => input.Text;
                setters[field.Key] = v => input.Text = v;
                block.Children.Add(row);
            }
            else
            {
                var input = new TextBox { Text = initial };
                AutomationProperties.SetName(input, field.Label);
                if (!string.IsNullOrEmpty(field.Hint)) input.ToolTip = field.Hint;
                input.TextChanged += (_, _) => onChanged();
                getters[field.Key] = () => input.Text;
                setters[field.Key] = v => input.Text = v;
                block.Children.Add(input);
            }

            if (field.Hint.Length > 0)
            {
                var hint = new TextBlock
                {
                    Text = field.Hint,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 11,
                    Margin = new Thickness(0, 4, 0, 0)
                };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
                block.Children.Add(hint);
            }
            wrap.Children.Add(block);
        }
    }

    private static FrameworkElement BuildLocalSendDiscoveryBar(
        Dictionary<string, Action<string>> setters,
        Action<string, bool>? statusNotifier)
    {
        var box = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        box.SetResourceReference(Border.BackgroundProperty, "SurfaceSubtle");
        box.SetResourceReference(Border.BorderBrushProperty, "BorderHairline");

        var stack = new StackPanel();
        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var hintText = new TextBlock
        {
            Text = "点击扫描局域网内正在运行的 LocalSend 设备",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0)
        };
        hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

        var scanBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0)
        };
        var btnContent = new StackPanel { Orientation = Orientation.Horizontal };
        var radarPath = new System.Windows.Shapes.Path
        {
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Margin = new Thickness(0, 0, 5, 0)
        };
        radarPath.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "IconRadar");
        radarPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentText");
        btnContent.Children.Add(radarPath);
        btnContent.Children.Add(new TextBlock { Text = "扫描附近设备", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        scanBtn.Content = btnContent;

        var devicesPanel = new WrapPanel { Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };

        scanBtn.Click += async (_, _) =>
        {
            scanBtn.IsEnabled = false;
            hintText.Text = "正在广播探测局域网设备 (2.5 秒)…";
            devicesPanel.Children.Clear();
            devicesPanel.Visibility = Visibility.Collapsed;
            try
            {
                var found = await LocalSendDiscovery.DiscoverAsync(TimeSpan.FromSeconds(2.5));
                if (found.Length == 0)
                {
                    hintText.Text = "未探测到附近设备，请确认对方已打开 LocalSend 或手动输入 IP";
                    statusNotifier?.Invoke("未探测到附近 LocalSend 设备。", false);
                }
                else
                {
                    hintText.Text = $"发现 {found.Length} 台设备，点击即可填入接收地址：";
                    devicesPanel.Visibility = Visibility.Visible;
                    foreach (var dev in found)
                    {
                        var chip = new Button
                        {
                            Content = dev.DisplayLabel,
                            Height = 26,
                            Padding = new Thickness(9, 0, 9, 0),
                            Margin = new Thickness(0, 0, 6, 4),
                            FontSize = 11.5
                        };
                        chip.Click += (_, _) =>
                        {
                            if (setters.TryGetValue("address", out var setAddr)) setAddr(dev.Ip);
                            if (setters.TryGetValue("port", out var setPort)) setPort(dev.Port.ToString(CultureInfo.InvariantCulture));
                            statusNotifier?.Invoke($"已选择接收设备：{dev.DisplayLabel}", false);
                        };
                        devicesPanel.Children.Add(chip);
                    }
                    statusNotifier?.Invoke($"已发现 {found.Length} 台 LocalSend 设备。", false);
                }
            }
            catch (Exception ex)
            {
                hintText.Text = "扫描失败：" + ex.Message;
            }
            finally
            {
                scanBtn.IsEnabled = true;
            }
        };

        Grid.SetColumn(hintText, 0);
        Grid.SetColumn(scanBtn, 1);
        topRow.Children.Add(hintText);
        topRow.Children.Add(scanBtn);
        stack.Children.Add(topRow);
        stack.Children.Add(devicesPanel);
        box.Child = stack;
        return box;
    }

    public static InstantPreviewOutcome TryInstantPreview(
        RegisteredCommand command,
        string[] paths,
        Dictionary<string, string> parameters)
    {
        if (paths.Length == 0) return new(false, null, [], "请先选择文件或文件夹");
        if (!command.Command.Selection.Matches(paths))
            return new(false, null, [], "当前选区不适用于此工具");

        try
        {
            var valid = PluginCatalog.ValidateParameters(command.Command, parameters);
            if (command.Command.Id == "core.files.rename")
            {
                var plan = RenameEngine.Preview(paths, valid);
                var rows = plan.Items.Select(i => new ResultRow(IOPath.GetFileName(i.Source), IOPath.GetFileName(i.Target), "待确认")).ToArray();
                return new(true, JsonSerializer.SerializeToElement(plan, Wire.Json), rows, $"实时预览 · 共 {rows.Length} 项（核对后点击确认执行）");
            }
            if (command.Command.Id == "core.files.organize")
            {
                var mode = valid.GetValueOrDefault("mode", "按文件类型分组");
                var outputFolder = valid.GetValueOrDefault("outputFolder", "");
                var plan = OrganizeEngine.Preview(paths, mode, outputFolder);
                var rows = plan.Items.Select(i => new ResultRow(IOPath.GetFileName(i.Source), i.Target, "待归档", IOPath.GetFileName(IOPath.GetDirectoryName(i.Target)!))).ToArray();
                return new(true, JsonSerializer.SerializeToElement(plan, Wire.Json), rows, $"实时预览 · 将整理 {rows.Length} 个文件");
            }
            return new(false, null, [], "");
        }
        catch (Exception ex)
        {
            return new(false, null, [], "预览提示：" + ex.Message);
        }
    }

    public static (string UndoId, string Kind, string Label)? FindLastUndo()
    {
        var directory = IOPath.Combine(AppPaths.State, "undo");
        if (!Directory.Exists(directory)) return null;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(200))
        {
            try
            {
                var journal = Wire.Deserialize<RenameJournal>(File.ReadAllText(path));
                if (journal.Stage == "completed" && !journal.Undone)
                {
                    var label = string.Equals(journal.Kind, "organize", StringComparison.Ordinal) ? "撤销归档整理" : "撤销重命名";
                    return (journal.Id, journal.Kind, label);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }
        return null;
    }

    public static string? ResolveRowTargetPath(ResultRow? row, IEnumerable<string>? outputs = null)
    {
        if (row != null && !string.IsNullOrWhiteSpace(row.Target) && (File.Exists(row.Target) || Directory.Exists(row.Target)))
            return row.Target;
        return outputs?.FirstOrDefault(p => File.Exists(p) || Directory.Exists(p));
    }

    public static bool LocateInExplorer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path))) return false;
        var full = IOPath.GetFullPath(path);
        Process.Start(new ProcessStartInfo("explorer.exe")
        {
            Arguments = $"/select,\"{full}\"",
            UseShellExecute = true
        });
        return true;
    }

    public static bool OpenOutputPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path))) return false;
        Process.Start(new ProcessStartInfo(IOPath.GetFullPath(path)) { UseShellExecute = true });
        return true;
    }

    public static void PositionNearCursor(Window window)
    {
        var cursor = System.Windows.Forms.Control.MousePosition;
        var screen = System.Windows.Forms.Screen.FromPoint(cursor);
        var source = PresentationSource.FromVisual(window);
        var m = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

        var area = screen.WorkingArea;
        var topLeft = m.Transform(new Point(area.Left, area.Top));
        var bottomRight = m.Transform(new Point(area.Right, area.Bottom));
        var pt = m.Transform(new Point(cursor.X, cursor.Y));

        var width = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        var height = window.ActualHeight > 0 ? window.ActualHeight : Math.Min(window.MaxHeight, 540);
        const double margin = 14;

        var x = pt.X - width * 0.35;
        var y = pt.Y + 14;
        if (y + height > bottomRight.Y - margin) y = pt.Y - height - 14;
        x = Math.Clamp(x, topLeft.X + margin, Math.Max(topLeft.X + margin, bottomRight.X - width - margin));
        y = Math.Clamp(y, topLeft.Y + margin, Math.Max(topLeft.Y + margin, bottomRight.Y - height - margin));

        window.Left = x;
        window.Top = y;
    }
}
