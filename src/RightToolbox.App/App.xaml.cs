using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RightToolbox.Core;

namespace RightToolbox.App;

public partial class App : Application
{
    private Mutex? instance;
    private readonly CancellationTokenSource stopping = new();
    private Task? listener;
    private MainWindow? mainWindow;
    private QuickWindow? quickWindow;

    private static readonly (string Key, string Light, string Dark)[] ThemePalette =
    [
        ("CanvasBg", "#F3F5F8", "#111318"),
        ("RailBg", "#EAECEF", "#161920"),
        ("CardBg", "#FFFFFF", "#1B1F27"),
        ("SurfaceSubtle", "#F7F8FA", "#222732"),
        ("SurfaceHover", "#EEF2F6", "#282E3B"),
        ("SurfacePressed", "#E2E8F0", "#313847"),
        ("SurfaceSelected", "#EFF6FF", "#1D2B42"),
        ("SurfaceSelectedBorder", "#BFDBFE", "#2E4A78"),
        ("BorderHairline", "#E2E6EE", "#292F3B"),
        ("BorderControl", "#CFD6E2", "#363E4E"),
        ("BorderStrong", "#94A3B8", "#4E5970"),
        ("TextPrimary", "#0F172A", "#F1F5F9"),
        ("TextSecondary", "#475569", "#B0BAC9"),
        ("TextMuted", "#5B6678", "#8B97AA"),
        ("TextDisabled", "#94A3B8", "#5A6578"),
        ("Accent", "#2563EB", "#2563EB"),
        ("AccentHover", "#1D4ED8", "#3B82F6"),
        ("AccentPressed", "#1E40AF", "#1D4ED8"),
        ("AccentSoft", "#DBEAFE", "#1E3A5F"),
        ("AccentText", "#1D4ED8", "#93C5FD"),
        ("AccentForeground", "#FFFFFF", "#FFFFFF"),
        ("Success", "#059669", "#10B981"),
        ("SuccessSoft", "#D1FAE5", "#064E3B"),
        ("SuccessText", "#047857", "#6EE7B7"),
        ("Warning", "#D97706", "#F59E0B"),
        ("WarningSoft", "#FEF3C7", "#451A03"),
        ("WarningText", "#B45309", "#FCD34D"),
        ("Danger", "#DC2626", "#EF4444"),
        ("DangerSoft", "#FEE2E2", "#450A0A"),
        ("DangerText", "#B91C1C", "#FCA5A5"),
        ("CatFileBg", "#EFF6FF", "#172554"),
        ("CatFileFg", "#2563EB", "#93C5FD"),
        ("CatSecurityBg", "#FEF2F2", "#450A0A"),
        ("CatSecurityFg", "#DC2626", "#FCA5A5"),
        ("CatImageBg", "#F5F3FF", "#2E1065"),
        ("CatImageFg", "#7C3AED", "#C4B5FD"),
        ("CatArchiveBg", "#EEF2FF", "#1E1B4B"),
        ("CatArchiveFg", "#4F46E5", "#A5B4FC"),
        ("CatVideoBg", "#FFF1F2", "#4C0519"),
        ("CatVideoFg", "#E11D48", "#FDA4AF"),
        ("CatDocBg", "#FFFBEB", "#451A03"),
        ("CatDocFg", "#D97706", "#FCD34D"),
        ("CatTextBg", "#ECFEFF", "#083344"),
        ("CatTextFg", "#0891B2", "#67E8F9"),
        ("CatTransferBg", "#ECFDF5", "#064E3B"),
        ("CatTransferFg", "#059669", "#6EE7B7"),
        ("CatDefaultBg", "#F0FDFA", "#134E4A"),
        ("CatDefaultFg", "#0D9488", "#5EEAD4")
    ];

    public static void ApplyTheme(string? theme)
    {
        var dark = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase);
        var resources = Current.Resources;

        static SolidColorBrush Freeze(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        foreach (var (key, light, darkHex) in ThemePalette) resources[key] = Freeze(dark ? darkHex : light);
        resources[SystemColors.HighlightBrushKey] = Freeze(dark ? "#1D2B42" : "#DBEAFE");
        resources[SystemColors.HighlightTextBrushKey] = Freeze(dark ? "#F1F5F9" : "#0F172A");
        resources[SystemColors.InactiveSelectionHighlightBrushKey] = Freeze(dark ? "#282E3B" : "#E2E8F0");
        resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = Freeze(dark ? "#F1F5F9" : "#0F172A");
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            Directory.CreateDirectory(AppPaths.State);
            Directory.CreateDirectory(AppPaths.Requests);
            Directory.CreateDirectory(AppPaths.Plugins);

            string? Argument(string name)
            {
                var index = Array.IndexOf(e.Args, name);
                return index >= 0 && index + 1 < e.Args.Length ? e.Args[index + 1] : null;
            }

            var settings = UserSettings.Load();
            ApplyTheme(Argument("--capture-theme") ?? settings.Theme);
            var catalog = PluginCatalog.Load(AppPaths.BuiltinPlugins, AppPaths.Plugins, settings.DisabledPlugins);

            if (e.Args.Contains("--register") || e.Args.Contains("--unregister"))
            {
                if (e.Args.Contains("--register"))
                    ShellRegistration.Register(catalog, Environment.ProcessPath!, AppPaths.ShellDll, AppPaths.Requests);
                else
                    ShellRegistration.Unregister();
                Shutdown(0);
                return;
            }

            if (Argument("--cli") is { } cli)
            {
                var request = Wire.Deserialize<Invocation>(File.ReadAllText(cli));
                var command = catalog.Commands.Single(c => c.Command.Id == request.CommandId);
                using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                var runner = new WorkerRunner(AppPaths.Worker, AppPaths.BuiltinPlugins, AppPaths.State);
                await runner.RunAsync(command, request, value => output.WriteLine(Wire.Serialize(value)));
                Shutdown(0);
                return;
            }

            Invocation? invocation = Argument("--shell-request") is { } shellRequest ? AppPaths.ReadShellRequest(shellRequest) : null;
            var delimiter = Array.IndexOf(e.Args, "--");
            if (invocation == null && delimiter >= 0)
            {
                invocation = new Invocation
                {
                    CommandId = Argument("--invoke") ?? "open",
                    Phase = "open",
                    Paths = e.Args[(delimiter + 1)..].Select(Path.GetFullPath).Distinct(PathRules.Comparer).ToArray()
                };
            }

            var forceMain = e.Args.Contains("--main");
            var forceQuick = e.Args.Contains("--quick") || e.Args.Contains("--capture-quick");
            if (Argument("--capture-files") is { } capFiles)
            {
                var parsedFiles = capFiles.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(Path.GetFullPath)
                    .Distinct(PathRules.Comparer)
                    .ToArray();
                invocation = new Invocation
                {
                    CommandId = Argument("--capture-command") ?? (forceQuick ? "open-quick" : "open-main"),
                    Phase = "open",
                    Paths = parsedFiles
                };
            }
            else if (Argument("--capture-command") is { } capCmd)
            {
                invocation = new Invocation { CommandId = capCmd, Phase = "open", Paths = invocation?.Paths ?? [] };
            }

            instance = new Mutex(true, @"Local\" + AppPaths.PipeName, out var first);
            var channel = new InstanceChannel(AppPaths.PipeName);
            if (!first)
            {
                var forwarded = invocation ?? new Invocation { CommandId = forceQuick ? "open-quick" : "open-main", Phase = "open" };
                await channel.SendAsync(forwarded);
                Shutdown(0);
                return;
            }

            if (Argument("--headless-receive") is { } receipt)
            {
                listener = channel.ListenAsync(request => { PathRules.AtomicJson(receipt, request); return Task.CompletedTask; }, stopping.Token);
                File.WriteAllText(receipt + ".ready", AppPaths.PipeName);
                _ = Task.Run(async () =>
                {
                    while (!File.Exists(receipt)) await Task.Delay(50, stopping.Token);
                    await Dispatcher.InvokeAsync(() => Shutdown(0));
                });
                return;
            }

            var isCapture = Argument("--capture") != null;
            listener = channel.ListenAsync(async request => await Dispatcher.InvokeAsync(() => HandleInvocation(request)), stopping.Token);
            HandleInvocation(invocation, forceMain, forceQuick, isCapture);

            if (Argument("--capture") is { } image)
            {
                var targetWindow = (Window?)quickWindow ?? mainWindow!;
                if (targetWindow == mainWindow && mainWindow != null)
                {
                    if (Argument("--capture-tab") is { } tab && int.TryParse(tab, out var page))
                        mainWindow.Pages.SelectedIndex = Math.Clamp(page, 0, mainWindow.Pages.Items.Count - 1);
                    if (Argument("--width") is { } width)
                        mainWindow.Width = double.Parse(width, System.Globalization.CultureInfo.InvariantCulture);
                    if (Argument("--height") is { } height)
                        mainWindow.Height = double.Parse(height, System.Globalization.CultureInfo.InvariantCulture);
                    if (Argument("--capture-theme") is { } captureTheme)
                        mainWindow.SyncThemeControls(captureTheme);
                }
                else if (quickWindow != null)
                {
                    quickWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    quickWindow.Left = 200;
                    quickWindow.Top = 120;
                }

                await Task.Delay(180);
                await Dispatcher.InvokeAsync(() =>
                {
                    targetWindow.UpdateLayout();
                    var content = (FrameworkElement)targetWindow.Content;
                    var w = Math.Max(1, (int)Math.Ceiling(content.ActualWidth));
                    var h = Math.Max(1, (int)Math.Ceiling(content.ActualHeight));
                    var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(content);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(image))!);
                    using var output = File.Create(image);
                    encoder.Save(output);
                }, DispatcherPriority.ApplicationIdle);

                if (e.Args.Contains("--capture-exit")) Shutdown(0);
            }
        }
        catch (Exception ex)
        {
            var log = Path.Combine(AppPaths.State, "last-error.txt");
            File.WriteAllText(log, ex.ToString());
            if (!e.Args.Contains("--cli"))
                MessageBox.Show(ex.Message + "\n\n详情：" + log, "RightToolbox", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void HandleInvocation(Invocation? invocation, bool forceMain = false, bool forceQuick = false, bool isCapture = false)
    {
        var currentSettings = UserSettings.Load();
        if (forceQuick || invocation?.CommandId == "open-quick")
        {
            ShowQuickWindow(invocation ?? new Invocation { CommandId = "open-quick", Phase = "open" }, isCapture);
            return;
        }
        if (forceMain || invocation?.CommandId == "open-main")
        {
            ShowMainWindow(invocation, allowAutoRun: !isCapture);
            return;
        }
        if (!isCapture && invocation != null && invocation.Paths.Length > 0 && currentSettings.PreferQuickWindow)
        {
            ShowQuickWindow(invocation, isCapture);
            return;
        }
        ShowMainWindow(invocation, allowAutoRun: !isCapture);
    }

    public void ShowMainWindow(Invocation? invocation = null, IReadOnlyDictionary<string, string>? initialParams = null, bool allowAutoRun = true)
    {
        if (mainWindow == null)
        {
            mainWindow = new MainWindow();
            mainWindow.Closed += (_, _) =>
            {
                mainWindow = null;
                CheckShutdown();
            };
        }
        MainWindow = mainWindow;
        if (invocation != null)
            mainWindow.Receive(invocation, initialParams, allowAutoRun);
        else
            mainWindow.ShowWindow();
    }

    public void ShowQuickWindow(Invocation invocation, bool isCapture = false)
    {
        var currentSettings = UserSettings.Load();
        var currentCatalog = PluginCatalog.Load(AppPaths.BuiltinPlugins, AppPaths.Plugins, currentSettings.DisabledPlugins);
        if (quickWindow == null)
        {
            quickWindow = new QuickWindow();
            quickWindow.Closed += (_, _) =>
            {
                quickWindow = null;
                CheckShutdown();
            };
        }
        quickWindow.LoadInvocation(invocation, currentCatalog, currentSettings, isCapture);
        quickWindow.Show();
        if (quickWindow.WindowState == WindowState.Minimized) quickWindow.WindowState = WindowState.Normal;
        quickWindow.Activate();
    }

    public void PromoteToMainWindow(string[] paths, string? commandId, IReadOnlyDictionary<string, string>? parameters)
    {
        var invocation = new Invocation
        {
            CommandId = commandId ?? "open-main",
            Phase = "open",
            Paths = paths
        };
        ShowMainWindow(invocation, parameters, allowAutoRun: false);
    }

    private void CheckShutdown()
    {
        if (mainWindow == null && quickWindow == null)
            Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        stopping.Cancel();
        if (listener?.IsFaulted == true)
            File.WriteAllText(Path.Combine(AppPaths.State, "ipc-error.txt"), listener.Exception!.ToString());
        instance?.Dispose();
        stopping.Dispose();
        base.OnExit(e);
    }
}
