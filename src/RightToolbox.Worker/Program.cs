using System.Text;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // PDF 渲染（Windows.Data.Pdf）会按进程 DPI 感知缩放输出尺寸；固定为 PerMonitorV2 后
        // DestinationWidth 就是真实像素，不受显示器缩放影响。
        try { NativeDpi.SetPerMonitorV2(); } catch (EntryPointNotFoundException) { } catch (DllNotFoundException) { }
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        try { return MainAsync(args).GetAwaiter().GetResult(); }
        catch (Exception ex) { Console.WriteLine(Wire.Serialize(new WorkerEvent { Type = "error", Message = ex.Message })); return 1; }
    }

    private static async Task<int> MainAsync(string[] args)
    {
        string Option(string key, string fallback) { var index = Array.IndexOf(args, key); return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback; }
        var catalogRoot = Option("--catalog", Path.Combine(AppContext.BaseDirectory, "plugins"));
        var state = Option("--state", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RightToolbox"));
        var invocation = Wire.Deserialize<Invocation>(await Wire.ReadLineAsync(Console.In) ?? "");
        Wire.Validate(invocation);
        var catalog = PluginCatalog.Load(catalogRoot, Path.Combine(state, "unused-external"));
        var command = catalog.Commands.SingleOrDefault(c => c.Command.Id == invocation.CommandId && c.Plugin.Builtin)
            ?? throw new InvalidDataException("内置命令未找到。" + string.Join("；", catalog.Errors));
        if (invocation.Phase != "undo" && !command.Command.Selection.Matches(invocation.Paths)) throw new InvalidDataException("选区不符合工具要求。");
        invocation = invocation with { Parameters = PluginCatalog.ValidateParameters(command.Command, invocation.Parameters) };
        using var cancelled = new CancellationTokenSource();
        // stdin remains open so the host can ask for a graceful stop before falling back to killing a stuck process.
        _ = Task.Run(async () =>
        {
            try { while (await Wire.ReadLineAsync(Console.In) is { } line) if (line == "CANCEL") cancelled.Cancel(); }
            catch (IOException) { }
        });
        void Emit(WorkerEvent value) { Console.WriteLine(Wire.Serialize(value)); Console.Out.Flush(); }
        var result = await Operations.RunAsync(invocation, state, Emit, cancelled.Token);
        Emit(result);
        return 0;
    }
}
