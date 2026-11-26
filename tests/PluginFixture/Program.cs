using RightToolbox.Core;
var request = Wire.Deserialize<Invocation>(await Wire.ReadLineAsync(Console.In) ?? "");
if (request.CommandId.EndsWith("oversize")) { Console.WriteLine(new string('x', Wire.MaxMessageChars + 1)); return 0; }
if (request.CommandId.EndsWith("hang")) { await Task.Delay(30000); return 0; }
if (request.CommandId.EndsWith("cancel")) { while (await Wire.ReadLineAsync(Console.In) is { } line && line != "CANCEL") { } Console.WriteLine(Wire.Serialize(new WorkerEvent { Type = "error", Message = "cancelled" })); return 1; }
Console.WriteLine(Wire.Serialize(new WorkerEvent { Type = "result", Message = "fixture", Rows = [new("ok", "ok")] }));
return request.CommandId.EndsWith("fail") ? 3 : 0;
