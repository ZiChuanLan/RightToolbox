using System.Text;
using RightToolbox.Core;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
try
{
    var request = Wire.Deserialize<Invocation>(await Wire.ReadLineAsync(Console.In) ?? "");
    Wire.Validate(request);
    var rows = request.Paths.Select(path => new ResultRow(Path.GetFileName(path), path, "已读取",
        Directory.Exists(path) ? "文件夹" : $"{new FileInfo(path).Length:N0} bytes")).ToArray();
    Console.WriteLine(Wire.Serialize(new WorkerEvent { Type = "result", Message = $"示例插件接收 {rows.Length} 个完整路径", Rows = rows }));
    return 0;
}
catch (Exception ex)
{
    Console.WriteLine(Wire.Serialize(new WorkerEvent { Type = "error", Message = ex.Message }));
    return 1;
}
