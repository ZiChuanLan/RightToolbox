using System.Diagnostics;
using System.Text;

namespace RightToolbox.Core;

public sealed class WorkerRunner(string builtinExecutable, string builtinCatalog, string stateDirectory)
{
    public async Task<WorkerEvent> RunAsync(RegisteredCommand command, Invocation invocation,
        Action<WorkerEvent>? progress = null, CancellationToken cancellation = default)
    {
        Wire.Validate(invocation);
        if (invocation.CommandId != command.Command.Id) throw new InvalidDataException("执行命令与清单不一致。");
        if (invocation.Phase != "undo" && !command.Command.Selection.Matches(invocation.Paths)) throw new InvalidDataException("此工具不适用于当前选区。");
        invocation = invocation with { Parameters = PluginCatalog.ValidateParameters(command.Command, invocation.Parameters) };
        var start = CreateProcessStartInfo(command, builtinExecutable, builtinCatalog, stateDirectory);
        using var process = Process.Start(start) ?? throw new IOException("插件进程启动失败。");
        // Cooperative cancellation gives built-in tools time to clean temporary outputs.
        var canStop = command.Command.Cancellable || invocation.Phase == "preview";
        Task stopping = Task.CompletedTask;
        using var completed = new CancellationTokenSource();
        using var stop = cancellation.Register(() => { if (canStop) stopping = StopAsync(process, completed.Token); });
        var stderr = ReadDiagnosticAsync(process.StandardError);
        WorkerEvent? terminal = null;
        var eventCount = 0;
        try
        {
            await process.StandardInput.WriteLineAsync(Wire.Serialize(invocation));
            await process.StandardInput.FlushAsync();
            while (await Wire.ReadLineAsync(process.StandardOutput) is { } line)
            {
                if (++eventCount > 100000) throw new InvalidDataException("插件输出事件过多。");
                var item = Wire.Deserialize<WorkerEvent>(line);
                if (item.Type is not ("progress" or "result" or "preview" or "error")) throw new InvalidDataException("插件输出事件类型无效。");
                if (terminal != null) throw new InvalidDataException("插件在终止事件之后继续输出。");
                if (item.Type != "progress") terminal = item;
                progress?.Invoke(item);
            }
            await process.WaitForExitAsync();
            if (canStop) cancellation.ThrowIfCancellationRequested();
            var diagnostic = await stderr;
            if (terminal == null || process.ExitCode != 0 && terminal.Type != "error")
                throw new IOException("插件未正常结束。" + diagnostic);
            if (terminal.Type == "error") throw new InvalidOperationException(terminal.Message);
            if (terminal.ClipboardText != null && !command.Plugin.Manifest.Permissions.Contains("clipboard.write"))
                throw new InvalidDataException("插件未声明剪贴板写入能力。");
            return terminal;
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await stderr;
            completed.Cancel();
            await stopping;
        }
    }

    private static async Task StopAsync(Process process, CancellationToken completed)
    {
        try
        {
            await process.StandardInput.WriteLineAsync("CANCEL");
            await process.StandardInput.FlushAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5), completed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            try { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
            catch (InvalidOperationException) { }
        }
    }
    private static async Task<string> ReadDiagnosticAsync(StreamReader reader)
    {
        var retained = new StringBuilder();
        var buffer = new char[2048];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            if (retained.Length < 8192) retained.Append(buffer, 0, Math.Min(read, 8192 - retained.Length));
        }
        return retained.ToString();
    }

    private static ProcessStartInfo CreateProcessStartInfo(RegisteredCommand command, string builtinExecutable, string builtinCatalog, string stateDirectory)
    {
        var builtin = command.Plugin.Manifest.Runtime == "builtin";
        var utf8 = new UTF8Encoding(false);
        if (builtin)
        {
            var builtinStart = new ProcessStartInfo(builtinExecutable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = command.Plugin.Directory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
            };
            builtinStart.ArgumentList.Add("--catalog"); builtinStart.ArgumentList.Add(builtinCatalog);
            builtinStart.ArgumentList.Add("--state"); builtinStart.ArgumentList.Add(stateDirectory);
            return builtinStart;
        }

        var entry = PathRules.Inside(command.Plugin.Directory, command.Plugin.Manifest.Entry ?? "");
        var ext = Path.GetExtension(entry).ToLowerInvariant();
        string launcher;
        var args = new List<string>();
        var extraEnv = new Dictionary<string, string>(StringComparer.Ordinal);

        switch (ext)
        {
            case ".exe" or ".com":
                launcher = entry;
                break;
            case ".ps1":
                var sysPs = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                launcher = File.Exists(sysPs) ? sysPs : "powershell.exe";
                args.AddRange(["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", entry]);
                break;
            case ".py":
                var py = FindOnPath("python.exe", "python3.exe", "py.exe")
                    ?? throw new InvalidOperationException("此插件需要 Python 3 运行环境，请先安装 Python 或将其加入 PATH。");
                launcher = py;
                if (Path.GetFileName(py).Equals("py.exe", StringComparison.OrdinalIgnoreCase)) args.Add("-3");
                args.Add("-u");
                args.Add(entry);
                extraEnv["PYTHONUTF8"] = "1";
                extraEnv["PYTHONIOENCODING"] = "utf-8";
                break;
            case ".mjs" or ".js":
                launcher = FindOnPath("node.exe", "bun.exe")
                    ?? throw new InvalidOperationException("此插件需要 Node.js 或 Bun 运行环境，请先安装后再试。");
                args.Add(entry);
                break;
            default:
                throw new InvalidDataException("不支持的插件入口文件类型，仅支持 .exe、.ps1、.py 或 .mjs/.js。");
        }

        var start = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = command.Plugin.Directory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var kv in extraEnv) start.Environment[kv.Key] = kv.Value;
        return start;
    }

    private static string? FindOnPath(params string[] candidates)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var folder in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in candidates)
            {
                try
                {
                    var full = Path.Combine(folder, name);
                    if (File.Exists(full)) return full;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }
}
