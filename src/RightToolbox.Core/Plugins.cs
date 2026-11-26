using System.Text.RegularExpressions;

namespace RightToolbox.Core;

public sealed record PluginManifest
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "0.1.0";
    public int ApiVersion { get; init; } = 1;
    public string License { get; init; } = "";
    public string Description { get; init; } = "";
    public string Runtime { get; init; } = "process";
    public string? Entry { get; init; }
    public string[] Permissions { get; init; } = [];
    public ToolCommand[] Commands { get; init; } = [];
}

public sealed record ToolCommand
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string Group { get; init; } = "通用";
    public string Icon { get; init; } = "";
    public int Order { get; init; }
    public bool RequiresPreview { get; init; }
    public bool LivePreview { get; init; }
    public bool AutoRun { get; init; }
    public bool Cancellable { get; init; } = true;
    public SelectionFilter Selection { get; init; } = new();
    public ParameterField[] Parameters { get; init; } = [];
}

public sealed record SelectionFilter
{
    public string Kind { get; init; } = "any";
    public int Min { get; init; } = 1;
    public int Max { get; init; } = 10000;
    public string[] Extensions { get; init; } = [];

    public bool IsSpecialized => Extensions.Length > 0 || Kind == "folders";

    public bool Matches(IReadOnlyList<string> paths) => paths.Count >= Min && paths.Count <= Max && paths.All(path =>
    {
        var isFile = File.Exists(path);
        var isDir = !isFile && Directory.Exists(path);
        if (!isFile && !isDir) return false;
        if (Kind == "files" && !isFile) return false;
        if (Kind == "folders" && !isDir) return false;
        if (Extensions.Length > 0 && (!isFile || !Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))) return false;
        return true;
    });

    /// <summary>
    /// Scores how specifically a command fits the current selection:
    /// 0 = inapplicable, 1 = generic ("any"), 2 = kind-specific ("files"), 3 = extension/folder-specialized.
    /// </summary>
    public int MatchScore(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return IsSpecialized ? 2 : 1;
        if (!Matches(paths)) return 0;
        if (Extensions.Length > 0) return 3;
        if (Kind == "folders") return 3;
        if (Kind == "files") return 2;
        return 1;
    }
}

public sealed record ParameterField
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Type { get; init; } = "text";
    public string Default { get; init; } = "";
    public string Hint { get; init; } = "";
    public bool Required { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public string[] Options { get; init; } = [];
}

public sealed record InstalledPlugin(PluginManifest Manifest, string Directory, bool Builtin);
public sealed record RegisteredCommand(InstalledPlugin Plugin, ToolCommand Command);
public sealed record RankedCommand(RegisteredCommand Registered, int Score, bool Applicable, bool Recommended)
{
    public ToolCommand Command => Registered.Command;
    public InstalledPlugin Plugin => Registered.Plugin;
}

public sealed class PluginCatalog
{
    public List<InstalledPlugin> Plugins { get; } = [];
    public List<RegisteredCommand> Commands { get; } = [];
    public List<string> Errors { get; } = [];

    public IReadOnlyList<RankedCommand> RankCommands(IReadOnlyList<string> paths, string query = "", bool onlyApplicable = true)
    {
        var trimmed = query.Trim();
        var hasSelection = paths.Count > 0;
        var ranked = new List<RankedCommand>();
        foreach (var item in Commands)
        {
            if (trimmed.Length > 0 &&
                !item.Command.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase) &&
                !item.Command.Description.Contains(trimmed, StringComparison.OrdinalIgnoreCase) &&
                !item.Command.Group.Contains(trimmed, StringComparison.OrdinalIgnoreCase) &&
                !item.Command.Selection.Extensions.Any(e => e.Contains(trimmed, StringComparison.OrdinalIgnoreCase)))
                continue;

            var applicable = !hasSelection || item.Command.Selection.Matches(paths);
            if (onlyApplicable && !applicable) continue;
            var score = !applicable ? 0 : hasSelection ? item.Command.Selection.MatchScore(paths) : (item.Command.Selection.IsSpecialized ? 1 : 2);
            var recommended = hasSelection && applicable && score >= 3;
            ranked.Add(new(item, score, applicable, recommended));
        }

        return ranked
            .OrderByDescending(r => r.Applicable)
            .ThenByDescending(r => r.Score)
            .ThenBy(r => r.Command.Order)
            .ThenBy(r => r.Command.Title, StringComparer.Ordinal)
            .ToArray();
    }

    public static PluginCatalog Load(string builtinRoot, string externalRoot, IReadOnlySet<string>? disabled = null)
    {
        var catalog = new PluginCatalog();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var commands = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (root, builtin) in new[] { (builtinRoot, true), (externalRoot, false) })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var directory in System.IO.Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
            {
                if (Path.GetFileName(directory).StartsWith('.')) continue;
                try
                {
                    PathRules.RejectReparseTree(directory);
                    var manifestPath = Path.Combine(directory, "plugin.json");
                    if (!File.Exists(manifestPath)) continue;
                    if (new FileInfo(manifestPath).Length > 256 * 1024) throw new InvalidDataException("清单超过 256 KB。");
                    var manifest = Wire.Deserialize<PluginManifest>(File.ReadAllText(manifestPath));
                    Validate(manifest, builtin, directory);
                    if (ids.Contains(manifest.Id) || manifest.Commands.Any(c => commands.Contains(c.Id)))
                        throw new InvalidDataException("插件或命令 ID 重复。");
                    ids.Add(manifest.Id);
                    foreach (var command in manifest.Commands) commands.Add(command.Id);
                    var plugin = new InstalledPlugin(manifest, directory, builtin);
                    catalog.Plugins.Add(plugin);
                    if (disabled?.Contains(manifest.Id) == true) continue;
                    catalog.Commands.AddRange(manifest.Commands.Select(c => new RegisteredCommand(plugin, c)));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
                {
                    catalog.Errors.Add($"{Path.GetFileName(directory)}：{ex.Message}");
                }
            }
        }
        return catalog;
    }

    private static bool IsId(string value) => Regex.IsMatch(value, @"^[a-z][a-z0-9_.-]{2,79}$", RegexOptions.CultureInvariant);

    public static void Validate(PluginManifest manifest, bool builtin, string directory)
    {
        if (!IsId(manifest.Id) || string.IsNullOrWhiteSpace(manifest.Name) || manifest.ApiVersion != 1)
            throw new InvalidDataException("插件 ID、名称或 API 版本无效。");
        if (string.IsNullOrWhiteSpace(manifest.License) || !Regex.IsMatch(manifest.Version, @"^\d+\.\d+\.\d+(?:-[a-zA-Z0-9.-]+)?$"))
            throw new InvalidDataException("请声明版本和许可证。");
        if (manifest.Runtime != "process" && !(builtin && manifest.Runtime == "builtin"))
            throw new InvalidDataException("第三方插件只支持独立进程。");
        if (!builtin && manifest.Id.StartsWith("core.", StringComparison.Ordinal)) throw new InvalidDataException("core. 为保留前缀。");
        if (manifest.Runtime == "process")
        {
            var entry = PathRules.Inside(directory, manifest.Entry ?? "");
            if (!File.Exists(entry)) throw new InvalidDataException("插件入口文件不存在。");
            var ext = Path.GetExtension(entry).ToLowerInvariant();
            if (ext is not (".exe" or ".com" or ".ps1" or ".py" or ".mjs" or ".js"))
                throw new InvalidDataException("插件入口仅支持 .exe、.ps1、.py 或 .mjs/.js。");
        }
        var permissions = new[] { "fs.read", "fs.write", "clipboard.write", "network", "process.inspect", "process.spawn" };
        if (manifest.Permissions.Any(p => !permissions.Contains(p, StringComparer.Ordinal))) throw new InvalidDataException("未知能力声明。");
        if (manifest.Commands.Length is < 1 or > 128 || manifest.Commands.Select(c => c.Id).Distinct().Count() != manifest.Commands.Length)
            throw new InvalidDataException("命令为空、过多或 ID 重复。");
        foreach (var command in manifest.Commands)
        {
            if (!IsId(command.Id) || string.IsNullOrWhiteSpace(command.Title) || command.Title.Length > 80 ||
                string.IsNullOrWhiteSpace(command.Group) || command.Group.Length > 40)
                throw new InvalidDataException("命令 ID、标题或分组无效。");
            if (!string.IsNullOrEmpty(command.Icon) && !Regex.IsMatch(command.Icon, @"^[a-z0-9-]{2,40}$", RegexOptions.CultureInvariant))
                throw new InvalidDataException("命令图标标识无效。");
            var selection = command.Selection;
            if (selection.Extensions is null || command.Parameters.Any(p => p is null || p.Options is null || p.Default is null || p.Hint is null))
                throw new InvalidDataException("参数和扩展名数组不得为 null。");
            if (!builtin && command.Id.StartsWith("core.", StringComparison.Ordinal)) throw new InvalidDataException("第三方命令不得使用 core. 前缀。");
            if (selection.Kind is not ("files" or "folders" or "any") || selection.Min < 0 || selection.Max > 10000 || selection.Min > selection.Max ||
                selection.Extensions.Any(e => !Regex.IsMatch(e, @"^\.[a-zA-Z0-9]+$")))
                throw new InvalidDataException("选区条件无效。");
            if (command.Parameters.Length > 32 || command.Parameters.Select(p => p.Key).Distinct().Count() != command.Parameters.Length)
                throw new InvalidDataException("参数过多或重复。");
            foreach (var parameter in command.Parameters)
            {
                if (!Regex.IsMatch(parameter.Key, @"^[a-z][a-zA-Z0-9_.-]{2,79}$", RegexOptions.CultureInvariant) || string.IsNullOrWhiteSpace(parameter.Label) ||
                    parameter.Type is not ("text" or "number" or "select" or "toggle" or "folder" or "password"))
                    throw new InvalidDataException("参数类型或标识无效。");
                if (parameter.Type == "select" && (parameter.Options.Length == 0 || !parameter.Options.Contains(parameter.Default)))
                    throw new InvalidDataException("下拉参数的默认值应属于选项。");
                if (parameter.Min > parameter.Max) throw new InvalidDataException("参数范围无效。");
            }
        }
    }

    public static Dictionary<string, string> ValidateParameters(ToolCommand command, IDictionary<string, string> values)
    {
        if (values.Keys.Any(k => !command.Parameters.Any(p => p.Key == k))) throw new InvalidDataException("包含未声明的参数。");
        var result = new Dictionary<string, string>();
        foreach (var field in command.Parameters)
        {
            var value = values.TryGetValue(field.Key, out var supplied) ? supplied : field.Default;
            if (value.Length > 4096 || (field.Required && string.IsNullOrWhiteSpace(value))) throw new InvalidDataException($"请填写{field.Label}。");
            if (field.Type == "select" && !field.Options.Contains(value)) throw new InvalidDataException($"{field.Label}选项无效。");
            if (field.Type == "toggle" && value is not ("true" or "false")) throw new InvalidDataException($"{field.Label}须为布尔值。");
            if (field.Type == "number" && (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number) || number < field.Min || number > field.Max))
                throw new InvalidDataException($"{field.Label}超出范围。");
            result[field.Key] = value;
        }
        return result;
    }
}
