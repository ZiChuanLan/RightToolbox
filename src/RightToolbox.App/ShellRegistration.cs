using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RightToolbox.Core;

namespace RightToolbox.App;

public static class ShellRegistration
{
    public const string Owner = "RightToolbox/v1";
    private const string PrimaryTarget = @"AllFilesystemObjects\shell\RightToolbox";
    private const string BackgroundTarget = @"Directory\Background\shell\RightToolbox";
    private static readonly string[] AllOwnedTargets =
    [
        @"*\shell\RightToolbox",
        @"AllFilesystemObjects\shell\RightToolbox",
        @"Directory\shell\RightToolbox",
        BackgroundTarget
    ];
    private const string Tracking = @"Software\RightToolbox\Shell";
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    public static Guid ClassId(string commandId) => new(SHA256.HashData(Encoding.UTF8.GetBytes(Owner + "/" + commandId)).AsSpan(0, 16));
    public static Guid RootClassId => ClassId("__root__");
    public static bool IsInstalled => Registry.CurrentUser.OpenSubKey(Tracking)?.GetValue("Owner") as string == Owner;

    public static int IconResourceId(ToolCommand command) => command.Id.Split('.').ElementAtOrDefault(1) switch
    {
        "files" => 103,
        "images" => 104,
        "media" => 105,
        "documents" => 106,
        "archive" => 107,
        "inspect" => 108,
        "text" => 109,
        "transfer" => 110,
        _ => command.Group switch
        {
            "文件" => 103,
            "图片" => 104,
            "音视频" or "视频" => 105,
            "文档" => 106,
            "归档" => 107,
            "安全" => 108,
            "文本" => 109,
            "传输" => 110,
            _ => 101
        }
    };

    public static void Register(PluginCatalog catalog, string executable, string dll, string requestDirectory)
    {
        if (!File.Exists(executable) || !File.Exists(dll)) throw new FileNotFoundException("请先构建完整应用与原生菜单桥。");
        Directory.CreateDirectory(requestDirectory);
        using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
        foreach (var target in AllOwnedTargets)
        {
            using var existing = classes.OpenSubKey(target);
            if (existing != null && existing.GetValue("RightToolboxOwner") as string != Owner)
                throw new InvalidOperationException("同名菜单归其他程序所有，安装已停止。");
        }
        foreach (var command in catalog.Commands)
        {
            var key = @"CLSID\" + ClassId(command.Command.Id).ToString("B");
            using var existing = classes.OpenSubKey(key);
            if (existing != null && existing.OpenSubKey("RightToolbox")?.GetValue("Owner") as string != Owner)
                throw new InvalidOperationException("命令 CLSID 发生冲突。");
        }

        Unregister();
        var registered = new List<string>();
        try
        {
            // 1. Register every catalog command leaf descriptor
            var cmdToClsid = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in catalog.Commands)
            {
                var clsid = ClassId(item.Command.Id).ToString("B");
                var iconSpec = $"{dll},-{IconResourceId(item.Command)}";
                RegisterDescriptor(clsid, item.Command, executable, dll, requestDirectory, iconSpec);
                registered.Add(clsid);
                cmdToClsid[item.Command.Id] = clsid;
            }

            // 2. Quick Window top shortcut & Main Workbench bottom shortcut
            var quickId = ClassId("__quick__").ToString("B");
            RegisterNode(quickId, "快捷工具箱浮窗…", "open-quick", executable, dll, requestDirectory,
                $"{dll},-102", "any", "", 1, 10000, flags: 0);
            registered.Add(quickId);

            var mainId = ClassId("__main__").ToString("B");
            RegisterNode(mainId, "打开完整工作台", "open-main", executable, dll, requestDirectory,
                $"{dll},-101", "any", "", 1, 10000, flags: 0);
            registered.Add(mainId);

            // 3. Build dynamic hierarchy:
            //    [QuickWindow] -> [Sep (auto-hidden if no specialized match)] -> [All specialized cmds]
            //    -> [Sep] -> [Pinned frequent generic cmds] -> [Security submenu] -> [More submenu] -> [Open Workbench]
            var specializedIds = catalog.Commands
                .Where(c => c.Command.Selection.IsSpecialized)
                .OrderBy(c => c.Command.Order)
                .ThenBy(c => c.Command.Title, StringComparer.Ordinal)
                .Select(c => cmdToClsid[c.Command.Id])
                .ToArray();

            var sepSpecId = ClassId("__sep_spec__").ToString("B");
            RegisterNode(sepSpecId, "", "", executable, dll, requestDirectory, "", "any", "", 1, 10000,
                flags: 2, requireSpecialized: true, subItems: specializedIds);
            registered.Add(sepSpecId);

            var sepTailId = ClassId("__sep_tail__").ToString("B");
            RegisterNode(sepTailId, "", "", executable, dll, requestDirectory, "", "any", "", 1, 10000, flags: 2);
            registered.Add(sepTailId);

            var pinnedIds = new[] { "core.files.rename", "core.archive.pack", "core.files.copy-paths", "core.transfer.localsend" };
            var securityIds = new[] { "core.inspect.lockers", "core.inspect.readonly", "core.inspect.encrypt" };
            var reservedGeneric = pinnedIds.Concat(securityIds).ToHashSet(StringComparer.Ordinal);

            var securityChildren = securityIds.Where(cmdToClsid.ContainsKey).Select(id => cmdToClsid[id]).ToArray();
            var securityGroupId = ClassId("__group_security__").ToString("B");
            if (securityChildren.Length > 0)
            {
                RegisterNode(securityGroupId, "安全锁与占用", "", executable, dll, requestDirectory,
                    $"{dll},-108", "any", "", 1, 10000, flags: 1, subItems: securityChildren);
                registered.Add(securityGroupId);
            }

            var moreChildren = catalog.Commands
                .Where(c => !c.Command.Selection.IsSpecialized && !reservedGeneric.Contains(c.Command.Id))
                .OrderBy(c => c.Command.Order)
                .ThenBy(c => c.Command.Title, StringComparer.Ordinal)
                .Select(c => cmdToClsid[c.Command.Id])
                .ToArray();
            var moreGroupId = ClassId("__group_more__").ToString("B");
            if (moreChildren.Length > 0)
            {
                RegisterNode(moreGroupId, "更多文件与扩展工具", "", executable, dll, requestDirectory,
                    $"{dll},-103", "any", "", 1, 10000, flags: 1, subItems: moreChildren);
                registered.Add(moreGroupId);
            }

            var rootChildren = new List<string> { quickId };
            if (specializedIds.Length > 0)
            {
                rootChildren.Add(sepSpecId);
                rootChildren.AddRange(specializedIds);
            }
            rootChildren.Add(sepTailId);
            foreach (var id in pinnedIds)
                if (cmdToClsid.TryGetValue(id, out var clsid)) rootChildren.Add(clsid);
            if (securityChildren.Length > 0) rootChildren.Add(securityGroupId);
            if (moreChildren.Length > 0) rootChildren.Add(moreGroupId);
            rootChildren.Add(mainId);

            var rootId = RootClassId.ToString("B");
            RegisterNode(rootId, "工具箱", "", executable, dll, requestDirectory,
                $"{dll},-101", "any", "", 1, 10000, flags: 1, isRoot: true, subItems: rootChildren.ToArray());
            registered.Add(rootId);

            // 4. Register ONLY AllFilesystemObjects (never both * and AllFilesystemObjects -> zero duplicate entries)
            using (var menu = classes.CreateSubKey(PrimaryTarget))
            {
                menu.SetValue("MUIVerb", "工具箱");
                menu.SetValue("Icon", $"{dll},-101");
                menu.SetValue("ExplorerCommandHandler", rootId);
                menu.SetValue("MultiSelectModel", "Player");
                menu.SetValue("RightToolboxOwner", Owner);
            }

            // 5. Folder background right-click entry
            using (var background = classes.CreateSubKey(BackgroundTarget))
            {
                background.SetValue("MUIVerb", "在工具箱中打开");
                background.SetValue("Icon", $"{dll},-101");
                background.SetValue("RightToolboxOwner", Owner);
                using var command = background.CreateSubKey("command");
                command.SetValue("", $"\"{executable}\" --open -- \"%V\"");
            }

            using var tracking = Registry.CurrentUser.CreateSubKey(Tracking);
            tracking.SetValue("Owner", Owner);
            tracking.SetValue("Classes", registered.ToArray(), RegistryValueKind.MultiString);
            tracking.SetValue("Executable", executable);
        }
        catch
        {
            foreach (var id in registered) RemoveDescriptor(id);
            foreach (var target in AllOwnedTargets) RemoveOwnedMenu(classes, target);
            throw;
        }
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    public static void RegisterDescriptor(string id, ToolCommand command, string executable, string dll, string requests, string? icon = null)
    {
        var extList = command.Selection.Extensions.Length == 0
            ? ""
            : ";" + string.Join(";;", command.Selection.Extensions.Select(e => e.ToLowerInvariant())) + ";";
        RegisterNode(id, command.Title, command.Id, executable, dll, requests,
            icon ?? $"{dll},-{IconResourceId(command)}", command.Selection.Kind, extList,
            command.Selection.Min, command.Selection.Max, flags: 0);
    }

    private static void RegisterNode(
        string id,
        string title,
        string commandId,
        string executable,
        string dll,
        string requests,
        string icon,
        string kind,
        string extensions,
        int minimum,
        int maximum,
        int flags,
        bool isRoot = false,
        bool requireSpecialized = false,
        string[]? subItems = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\" + id);
        key.SetValue("", string.IsNullOrEmpty(title) ? "RightToolbox · Node" : "RightToolbox · " + title);
        using (var server = key.CreateSubKey("InprocServer32"))
        {
            server.SetValue("", dll);
            server.SetValue("ThreadingModel", "Apartment");
        }
        using var info = key.CreateSubKey("RightToolbox");
        info.SetValue("Owner", Owner);
        info.SetValue("Title", title);
        info.SetValue("CommandId", commandId);
        info.SetValue("HostPath", executable);
        info.SetValue("RequestDirectory", requests);
        info.SetValue("Icon", icon);
        info.SetValue("SelectionKind", kind);
        info.SetValue("Extensions", extensions);
        info.SetValue("Minimum", minimum, RegistryValueKind.DWord);
        info.SetValue("Maximum", maximum, RegistryValueKind.DWord);
        info.SetValue("Flags", flags, RegistryValueKind.DWord);
        info.SetValue("IsRoot", isRoot ? 1 : 0, RegistryValueKind.DWord);
        info.SetValue("RequireSpecialized", requireSpecialized ? 1 : 0, RegistryValueKind.DWord);
        if (subItems is { Length: > 0 })
            info.SetValue("SubItems", subItems, RegistryValueKind.MultiString);
    }

    public static void RemoveDescriptor(string id)
    {
        using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes", true);
        using var info = classes?.OpenSubKey(@"CLSID\" + id + @"\RightToolbox");
        if (info?.GetValue("Owner") as string == Owner) classes!.DeleteSubKeyTree(@"CLSID\" + id, false);
    }

    public static void Unregister()
    {
        using var tracking = Registry.CurrentUser.OpenSubKey(Tracking);
        if (tracking?.GetValue("Owner") as string == Owner)
        {
            foreach (var id in tracking.GetValue("Classes") as string[] ?? []) RemoveDescriptor(id);
            Registry.CurrentUser.DeleteSubKeyTree(Tracking, false);
        }
        using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes", true);
        if (classes != null)
        {
            foreach (var target in AllOwnedTargets) RemoveOwnedMenu(classes, target);
        }
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    private static void RemoveOwnedMenu(RegistryKey classes, string target)
    {
        using var menu = classes.OpenSubKey(target);
        if (menu?.GetValue("RightToolboxOwner") as string == Owner) classes.DeleteSubKeyTree(target, false);
    }
}
