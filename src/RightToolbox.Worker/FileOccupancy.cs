using System.Diagnostics;
using System.Runtime.InteropServices;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class FileOccupancy
{
    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess { public uint ProcessId; public System.Runtime.InteropServices.ComTypes.FILETIME Started; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public UniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ApplicationName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
        public uint ApplicationType, Status, SessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern uint RmStartSession(out uint session, uint flags, string key);
    [DllImport("rstrtmgr.dll")] private static extern uint RmEndSession(uint session);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern uint RmRegisterResources(uint session, uint fileCount, string[] files, uint applicationCount, IntPtr applications, uint serviceCount, IntPtr services);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern uint RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? applications, ref uint reasons);

    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "csrss", "lsass", "smss", "wininit", "winlogon", "services", "svchost",
        "dwm", "System", "Registry", "Idle", "sihost", "ctfmon", "RightToolbox", "RightToolbox.Worker"
    };

    public static ResultRow[] Query(string path, bool terminate = false)
    {
        var sessionKey = Guid.NewGuid().ToString("N");
        var code = RmStartSession(out var session, 0, sessionKey);
        if (code != 0) return [Failure(path, code)];
        try
        {
            code = RmRegisterResources(session, 1, [path], 0, IntPtr.Zero, 0, IntPtr.Zero);
            if (code != 0) return [Failure(path, code)];
            uint count = 0, reasons = 0;
            code = RmGetList(session, out var needed, ref count, null, ref reasons);
            for (var retry = 0; code == 234 && retry < 5; retry++)
            {
                if (needed > 10000) return [new(Path.GetFileName(path), "", "未查全", "占用者数量超过上限。")];
                var applications = new ProcessInfo[needed];
                count = needed;
                code = RmGetList(session, out needed, ref count, applications, ref reasons);
                if (code == 0)
                {
                    return applications.Take((int)count).Select(p => HandleProcess(path, p, terminate)).ToArray();
                }
            }
            return code == 0
                ? [new(Path.GetFileName(path), "未发现占用者", "查询完成", "Restart Manager 返回空列表；文件当前未被应用锁定。")]
                : [Failure(path, code)];
        }
        finally { RmEndSession(session); }
    }

    private static ResultRow HandleProcess(string path, ProcessInfo info, bool terminate)
    {
        var pid = (int)info.Process.ProcessId;
        var baseDetail = $"PID {pid}" + (string.IsNullOrEmpty(info.ServiceName) ? "" : $" · 服务 {info.ServiceName}");
        if (!terminate) return new ResultRow(Path.GetFileName(path), info.ApplicationName, "占用中", baseDetail);

        var procName = "";
        try
        {
            using var proc = Process.GetProcessById(pid);
            procName = proc.ProcessName;
            if (pid <= 4 || ProtectedProcesses.Contains(procName) || !string.IsNullOrEmpty(info.ServiceName))
            {
                return new ResultRow(Path.GetFileName(path), info.ApplicationName, "受保护跳过", baseDetail + " · 系统或核心进程不自动结束");
            }
            proc.Kill(true);
            proc.WaitForExit(3000);
            return new ResultRow(Path.GetFileName(path), info.ApplicationName, "已释放占用", baseDetail + " · 进程已结束");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new ResultRow(Path.GetFileName(path), info.ApplicationName, "释放失败", baseDetail + " · " + ex.Message);
        }
    }

    private static ResultRow Failure(string path, uint code) => new(Path.GetFileName(path), "查询受限", "未查全", $"Windows 错误 {code}；没有将查询失败当作无占用。");
}
