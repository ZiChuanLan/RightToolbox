using System.IO.Pipes;
using System.Text;

namespace RightToolbox.Core;

public sealed class InstanceChannel(string pipeName)
{
    public async Task ListenAsync(Func<Invocation, Task> receive, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Extra instances: one abandoned or oversized client must not wedge the channel.
                await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                try
                {
                    var line = await Wire.ReadLineAsync(reader, deadline.Token) ?? throw new InvalidDataException("未收到请求。");
                    var invocation = Wire.Deserialize<Invocation>(line);
                    Wire.Validate(invocation);
                    await receive(invocation);
                    await writer.WriteLineAsync("OK");
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Log("拒绝了无效请求", ex);
                    if (pipe.IsConnected) try { await writer.WriteLineAsync("ERROR"); } catch (Exception ex2) when (ex2 is IOException or ObjectDisposedException) { }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Log("管道错误，继续监听", ex);
                try { await Task.Delay(200, token); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private static void Log(string message, Exception error)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "RightToolbox-ipc.log"), DateTime.UtcNow.ToString("O") + " " + message + ": " + error + Environment.NewLine); }
        catch (IOException) { }
    }

    public async Task SendAsync(Invocation invocation, CancellationToken token = default)
    {
        Wire.Validate(invocation);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000, token);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
        await writer.WriteLineAsync(Wire.Serialize(invocation).AsMemory(), token);
        if (await Wire.ReadLineAsync(reader, token) != "OK") throw new IOException("宿主未接收请求。");
    }
}
