using Microsoft.Win32;
using RightToolbox.Core;

namespace RightToolbox.Worker;

/// <summary>
/// 右键菜单体检：扫 HKCU/HKLM 下所有 shellex 处理器与静态 shell 项，找出指向已卸载程序的残留，
/// 并可只用微软官方的 Blocked 清单（HKCU，免管理员、可撤销）把它们屏蔽掉。
/// 内存里不删除任何别人的注册表键。
/// </summary>
public static class MenuTools
{
    public const string CheckOnly = "只体检，不改动";
    public const string BlockBroken = "屏蔽无效项";
    public const string Unblock = "取消屏蔽（恢复）";

    private static readonly (string SubKey, string Scope)[] HandlerScopes =
    [
        (@"Software\Classes\*\shellex\ContextMenuHandlers", "文件"),
        (@"Software\Classes\Directory\shellex\ContextMenuHandlers", "文件夹"),
        (@"Software\Classes\Directory\Background\shellex\ContextMenuHandlers", "文件夹背景"),
        (@"Software\Classes\Folder\shellex\ContextMenuHandlers", "文件夹（Folder）"),
        (@"Software\Classes\Drive\shellex\ContextMenuHandlers", "驱动器")
    ];

    private static readonly (string SubKey, string Scope)[] ShellScopes =
    [
        (@"Software\Classes\*\shell", "文件"),
        (@"Software\Classes\Directory\shell", "文件夹"),
        (@"Software\Classes\Directory\Background\shell", "文件夹背景"),
        (@"Software\Classes\Drive\shell", "驱动器")
    ];

    private const string BlockedKey = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";

    public sealed record MenuEntry(
        string Name,
        string Scope,
        string Hive,
        string Clsid,
        string Target,
        string Status,
        bool Broken);

    public static WorkerEvent Inspect(Invocation request)
    {
        var mode = request.Parameters.GetValueOrDefault("mode", CheckOnly);
        if (mode is not (CheckOnly or BlockBroken or Unblock)) throw new InvalidDataException("操作方式无效。");

        var entries = Scan();

        if (mode == Unblock) return Restore(entries);
        if (mode == BlockBroken) return Apply(entries);

        var broken = entries.Count(entry => entry.Broken);
        var rows = entries
            .OrderByDescending(entry => entry.Broken)
            .ThenBy(entry => entry.Scope, StringComparer.Ordinal)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .Select(entry => new ResultRow(
                entry.Name,
                entry.Target,
                entry.Broken ? "无效（卸载残留）" : "正常",
                $"{entry.Scope} · {entry.Hive} · {entry.Status}"))
            .ToArray();

        var message = broken == 0
            ? $"共扫描 {entries.Count} 个右键菜单项，全部有效。"
            : $"共扫描 {entries.Count} 个右键菜单项，其中 {broken} 个指向已不存在的程序；选「屏蔽无效项」可安全隐藏它们（不删除注册表，随时可恢复）。";
        return new WorkerEvent { Type = "result", Message = message, Rows = rows };
    }

    private static WorkerEvent Apply(IReadOnlyList<MenuEntry> entries)
    {
        var targets = entries.Where(entry => entry.Broken && entry.Clsid.Length > 0).ToArray();
        if (targets.Length == 0)
            return new WorkerEvent { Type = "result", Message = "没有需要屏蔽的无效项（静态 shell 项不会被自动屏蔽）。", Rows = [] };

        using var blocked = Registry.CurrentUser.CreateSubKey(BlockedKey, true)
            ?? throw new IOException("无法写入 Blocked 键。");
        var rows = new List<ResultRow>();
        var added = 0;
        foreach (var entry in targets)
        {
            if (blocked.GetValue(entry.Clsid) != null)
            {
                rows.Add(new ResultRow(entry.Name, entry.Target, "已在屏蔽列表", entry.Scope));
                continue;
            }
            blocked.SetValue(entry.Clsid, entry.Name, RegistryValueKind.String);
            added++;
            rows.Add(new ResultRow(entry.Name, entry.Target, "已屏蔽", $"{entry.Scope} · {entry.Status}"));
        }

        var message = added == 0
            ? "这些无效项已经在屏蔽列表里了。重启资源管理器后生效。"
            : $"已屏蔽 {added} 个无效项。重启资源管理器（或注销）后生效；随时可用「取消屏蔽（恢复）」撤销。";
        return new WorkerEvent { Type = "result", Message = message, Rows = rows.ToArray() };
    }

    private static WorkerEvent Restore(IReadOnlyList<MenuEntry> entries)
    {
        using var blocked = Registry.CurrentUser.OpenSubKey(BlockedKey, true);
        if (blocked is null) return new WorkerEvent { Type = "result", Message = "屏蔽列表是空的，无需恢复。", Rows = [] };

        var names = blocked.GetValueNames();
        if (names.Length == 0) return new WorkerEvent { Type = "result", Message = "屏蔽列表是空的，无需恢复。", Rows = [] };

        // 多个菜单项可能指向同一个 CLSID，用 Add 而不是 ToDictionary，避免重复键抛异常。
        var known = new Dictionary<string, MenuEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in entries)
            if (candidate.Clsid.Length > 0) known.TryAdd(candidate.Clsid, candidate);
        var rows = new List<ResultRow>();
        foreach (var clsid in names)
        {
            var label = known.TryGetValue(clsid, out var entry) ? entry.Name : clsid;
            try
            {
                blocked.DeleteValue(clsid, false);
                rows.Add(new ResultRow(label, clsid, "已恢复", "重新出现在右键菜单中"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                rows.Add(new ResultRow(label, clsid, "失败", ex.Message));
            }
        }

        return new WorkerEvent
        {
            Type = "result",
            Message = $"已恢复 {rows.Count(row => row.Status == "已恢复")} 项。重启资源管理器后生效。",
            Rows = rows.ToArray()
        };
    }

    public static List<MenuEntry> Scan()
    {
        var entries = new List<MenuEntry>();
        foreach (var hive in new[] { (Registry.CurrentUser, "HKCU"), (Registry.LocalMachine, "HKLM") })
        {
            foreach (var (subKey, scope) in HandlerScopes) ScanHandlers(hive.Item1, hive.Item2, subKey, scope, entries);
            foreach (var (subKey, scope) in ShellScopes) ScanShell(hive.Item1, hive.Item2, subKey, scope, entries);
        }
        return entries
            .GroupBy(entry => entry.Hive + "|" + entry.Scope + "|" + entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static void ScanHandlers(RegistryKey hive, string hiveName, string subKey, string scope, List<MenuEntry> entries)
    {
        RegistryKey? handlers;
        try { handlers = hive.OpenSubKey(subKey); }
        catch (Exception ex) when (IsAccessError(ex)) { return; }
        if (handlers is null) return;

        using (handlers)
        {
            foreach (var name in SafeNames(handlers))
            {
                string clsid = "";
                try
                {
                    using var item = handlers.OpenSubKey(name);
                    clsid = item?.GetValue(null) as string ?? "";
                }
                catch (Exception ex) when (IsAccessError(ex)) { continue; }

                var (status, target, broken) = EvaluateClsid(hive, clsid);
                if (status.Length == 0) continue;
                entries.Add(new MenuEntry(name, scope, hiveName, NormalizeClsid(clsid), target, status, broken));
            }
        }
    }

    private static void ScanShell(RegistryKey hive, string hiveName, string subKey, string scope, List<MenuEntry> entries)
    {
        RegistryKey? shell;
        try { shell = hive.OpenSubKey(subKey); }
        catch (Exception ex) when (IsAccessError(ex)) { return; }
        if (shell is null) return;

        using (shell)
        {
            foreach (var name in SafeNames(shell))
            {
                string command = "";
                try
                {
                    using var item = shell.OpenSubKey(name);
                    using var cmd = item?.OpenSubKey("command");
                    command = cmd?.GetValue(null) as string ?? "";
                }
                catch (Exception ex) when (IsAccessError(ex)) { continue; }

                if (command.Length == 0)
                {
                    entries.Add(new MenuEntry(name, scope, hiveName, "", "", "没有命令行（通常是子菜单容器）", false));
                    continue;
                }

                var executable = ExtractExecutable(command);
                if (executable.Length == 0)
                {
                    entries.Add(new MenuEntry(name, scope, hiveName, "", command, "非文件命令（系统内置动作）", false));
                    continue;
                }

                var exists = SafeExists(executable);
                entries.Add(new MenuEntry(
                    name, scope, hiveName, "", executable,
                    exists ? "有效" : "目标程序已不存在",
                    !exists));
            }
        }
    }

    private static (string Status, string Target, bool Broken) EvaluateClsid(RegistryKey hive, string clsid)
    {
        if (string.IsNullOrWhiteSpace(clsid)) return ("", "", false);
        var key = NormalizeClsid(clsid);

        string? serverPath = null;
        foreach (var hiveRoot in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var suffix in new[] { @"\InprocServer32", @"\LocalServer32" })
            {
                try
                {
                    using var server = hiveRoot.OpenSubKey($@"Software\Classes\CLSID\{key}{suffix}");
                    if (server?.GetValue(null) is string value && value.Trim().Length > 0)
                    {
                        serverPath = value;
                        break;
                    }
                }
                catch (Exception ex) when (IsAccessError(ex)) { }
            }
            if (serverPath != null) break;
        }

        // 没有 InprocServer32/LocalServer32 不等于残留：Taskband Pin、Start Menu Pin 这类
        // 条目由 explorer 自己实现，注册表里本来就没有服务器路径。只有「注册了路径但文件不见了」才算卸载残留。
        if (serverPath is null) return ("由系统或宿主进程提供", key, false);

        var expanded = Environment.ExpandEnvironmentVariables(serverPath.Trim().Trim('"'));
        if (expanded.Contains(',', StringComparison.Ordinal)) expanded = expanded[..expanded.IndexOf(',', StringComparison.Ordinal)].Trim();
        if (!Path.IsPathRooted(expanded)) return ("服务器路径不是绝对路径", expanded, false);
        if (!expanded.Contains(".dll", StringComparison.OrdinalIgnoreCase) && !expanded.Contains(".exe", StringComparison.OrdinalIgnoreCase))
            return ("由系统组件提供", expanded, false);

        return SafeExists(expanded)
            ? ("有效", expanded, false)
            : ("目标 DLL 已不存在", expanded, true);
    }

    public static string ExtractExecutable(string command)
    {
        var text = command.Trim();
        if (text.Length == 0) return "";
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            text = end > 1 ? text[1..end] : text.Trim('"');
        }
        else
        {
            var space = text.IndexOf(' ');
            if (space > 0) text = text[..space];
        }
        var expanded = Environment.ExpandEnvironmentVariables(text);
        // 只有看起来像可执行文件路径的才判定，避免把 rundll32 之外的命令行误判成残留。
        var extension = Path.GetExtension(expanded);
        if (extension.Length == 0) return "";
        if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".cpl", StringComparison.OrdinalIgnoreCase)) return "";
        return Path.IsPathRooted(expanded) ? expanded : "";
    }

    private static bool SafeExists(string path)
    {
        try { return File.Exists(path); }
        catch (Exception ex) when (IsAccessError(ex)) { return true; } // 没权限就当作存在，避免误报残留
    }

    private static string NormalizeClsid(string clsid)
    {
        var trimmed = clsid.Trim();
        return trimmed.StartsWith('{') && trimmed.Contains('}') ? trimmed[..(trimmed.IndexOf('}') + 1)] : trimmed;
    }

    private static IEnumerable<string> SafeNames(RegistryKey key)
    {
        try { return key.GetSubKeyNames(); }
        catch (Exception ex) when (IsAccessError(ex)) { return []; }
    }

    private static bool IsAccessError(Exception ex) =>
        ex is System.Security.SecurityException or UnauthorizedAccessException or IOException;
}
