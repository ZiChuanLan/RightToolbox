using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using RightToolbox.Core;

namespace RightToolbox.App;

public static class AppPaths
{
    public static string Base => AppContext.BaseDirectory;
    public static string State => Environment.GetEnvironmentVariable("RIGHTTOOLBOX_DATA") is { Length: > 0 } custom
        ? Path.GetFullPath(custom) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RightToolbox");
    public static string Requests => Path.Combine(State, "requests");
    public static string Plugins => Path.Combine(State, "plugins");
    public static string Repository
    {
        get
        {
            for (var directory = new DirectoryInfo(Base); directory != null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")) && Directory.Exists(Path.Combine(directory.FullName, "plugins"))) return directory.FullName;
            return Base;
        }
    }
    public static string BuiltinPlugins => Directory.Exists(Path.Combine(Base, "plugins")) ? Path.Combine(Base, "plugins") : Path.Combine(Repository, "plugins");
    public static string Worker => File.Exists(Path.Combine(Base, "worker", "RightToolbox.Worker.exe")) ? Path.Combine(Base, "worker", "RightToolbox.Worker.exe")
        : Path.Combine(Repository, "src", "RightToolbox.Worker", "bin", "Release", "net10.0-windows", "RightToolbox.Worker.exe");
    public static string ShellDll => File.Exists(Path.Combine(Base, "RightToolbox.ShellBridge.dll")) ? Path.Combine(Base, "RightToolbox.ShellBridge.dll")
        : Path.Combine(Repository, "artifacts", "native", "RightToolbox.ShellBridge.dll");
    public static string PipeName => "RightToolbox-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        WindowsIdentity.GetCurrent().User?.Value + "|" + State.ToUpperInvariant())))[..24];
    public static string DefaultPluginMarketSource =>
        PluginMarketClient.ResolveDefaultSource(
            Path.Combine(Path.GetDirectoryName(Repository.TrimEnd(Path.DirectorySeparatorChar)) ?? Base, "righttoolbox-plugins"),
            Path.Combine(Base, "plugins-repo"));

    public static Invocation ReadShellRequest(string path)
    {
        var full = Path.GetFullPath(path);
        if (!PathRules.Comparer.Equals(Path.GetDirectoryName(full), Requests) || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(full), "N", out _) ||
            !full.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("菜单请求路径无效。");
        var info = new FileInfo(full);
        if (!info.Exists || info.Length > Wire.MaxMessageChars || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromMinutes(10)) throw new InvalidDataException("菜单请求已过期或内容无效。");
        var invocation = Wire.Deserialize<Invocation>(File.ReadAllText(full, new UTF8Encoding(false, true)));
        Wire.Validate(invocation);
        if (invocation.Phase != "open" || !StringComparer.OrdinalIgnoreCase.Equals(invocation.RequestId, Path.GetFileNameWithoutExtension(full)))
            throw new InvalidDataException("菜单请求标识或阶段无效。");
        File.Delete(full);
        return invocation;
    }
}

public sealed record UserSettings
{
    public HashSet<string> DisabledPlugins { get; init; } = [];
    public bool MinimizeToTray { get; init; }
    public string Theme { get; init; } = "light";
    public bool PreferQuickWindow { get; init; } = true;
    public bool QuickWindowTopmost { get; init; }
    public string PluginMarketSource { get; init; } = "";
    public static UserSettings Load()
    {
        var path = Path.Combine(AppPaths.State, "settings.json");
        return File.Exists(path) ? Wire.Deserialize<UserSettings>(File.ReadAllText(path)) : new();
    }
    public void Save() => PathRules.AtomicJson(Path.Combine(AppPaths.State, "settings.json"), this);
}
