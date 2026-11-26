using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RightToolbox.Core;

public static class Wire
{
    public const int Version = 1;
    public const int MaxMessageChars = 2 * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32,
        WriteIndented = false
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Json)
        ?? throw new InvalidDataException("JSON 消息为空。");

    public static async Task<string?> ReadLineAsync(TextReader reader, CancellationToken token = default)
    {
        var text = new StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), token) > 0)
        {
            if (buffer[0] == '\n') return text.ToString().TrimEnd('\r');
            if (text.Length >= MaxMessageChars) throw new InvalidDataException("消息超过 2 MB 上限。");
            text.Append(buffer[0]);
        }
        return text.Length == 0 ? null : text.ToString();
    }

    public static void Validate(Invocation request)
    {
        if (request.ProtocolVersion != Version) throw new InvalidDataException("插件协议版本不匹配。");
        if (string.IsNullOrWhiteSpace(request.CommandId)) throw new InvalidDataException("缺少命令 ID。");
        if (request.Paths is null || request.Paths.Length > 10000) throw new InvalidDataException("文件数量超过上限。");
        if (request.Paths.Any(p => string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p)))
            throw new InvalidDataException("文件路径须为绝对路径。");
        if (request.Paths.Distinct(PathRules.Comparer).Count() != request.Paths.Length)
            throw new InvalidDataException("选区包含重复路径。");
        if (request.Phase is not ("execute" or "preview" or "undo" or "open"))
            throw new InvalidDataException("未知执行阶段。");
    }
}

public sealed record Invocation
{
    public int ProtocolVersion { get; init; } = Wire.Version;
    public string RequestId { get; init; } = Guid.NewGuid().ToString("N");
    public string CommandId { get; init; } = "";
    public string Phase { get; init; } = "execute";
    public string[] Paths { get; init; } = [];
    public Dictionary<string, string> Parameters { get; init; } = [];
    public JsonElement? Plan { get; init; }
}

public sealed record WorkerEvent
{
    public string Type { get; init; } = "progress";
    public string Message { get; init; } = "";
    public int Current { get; init; }
    public int Total { get; init; }
    public string[] Outputs { get; init; } = [];
    public string? ClipboardText { get; init; }
    public string? UndoId { get; init; }
    public JsonElement? Plan { get; init; }
    public ResultRow[] Rows { get; init; } = [];
}

public sealed record ResultRow(string Source, string Target, string Status = "就绪", string Detail = "");
