using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class TextTools
{
    static TextTools()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static WorkerEvent ConvertEncoding(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var targetChoice = request.Parameters.GetValueOrDefault("encoding", "UTF-8 (无 BOM)");
        var lineEnding = request.Parameters.GetValueOrDefault("lineEnding", "保持原样");
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");

        Encoding targetEncoding = targetChoice switch
        {
            "UTF-8 (含 BOM)" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            "GBK (简体中文)" => Encoding.GetEncoding(936),
            "UTF-16 LE" => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };

        var rows = new List<ResultRow>();
        var outputs = new List<string>();

        for (var i = 0; i < request.Paths.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var source = request.Paths[i];
            var raw = File.ReadAllBytes(source);
            var (text, detected) = DetectAndDecode(raw);

            var normalized = lineEnding switch
            {
                "Windows (CRLF)" => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal),
                "Unix (LF)" => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal),
                _ => text
            };

            var output = PathRules.UniqueOutput(source, "_converted", Path.GetExtension(source), outputFolder);
            var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source));
            try
            {
                var preamble = targetEncoding.GetPreamble();
                var body = targetEncoding.GetBytes(normalized);
                using (var fs = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (preamble.Length > 0) fs.Write(preamble);
                    fs.Write(body);
                }
                File.Move(temporary, output, false);
                outputs.Add(output);
                rows.Add(new ResultRow(Path.GetFileName(source), output, "已转换", $"{detected} → {targetChoice}"));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = i + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        return new WorkerEvent
        {
            Type = "result",
            Message = $"已转换 {rows.Count} 个文本文件的编码（原文件已保留）",
            Rows = rows.ToArray(),
            Outputs = outputs.ToArray()
        };
    }

    public static WorkerEvent FormatMarkup(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var mode = request.Parameters.GetValueOrDefault("mode", "美化缩进 (2空格)");
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");
        var rows = new List<ResultRow>();
        var outputs = new List<string>();

        for (var i = 0; i < request.Paths.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var source = request.Paths[i];
            var ext = Path.GetExtension(source).ToLowerInvariant();
            var raw = File.ReadAllBytes(source);
            var (text, _) = DetectAndDecode(raw);

            string formatted;
            if (ext == ".xml" || (ext != ".json" && text.TrimStart().StartsWith('<')))
            {
                var doc = XDocument.Parse(text, LoadOptions.None);
                var settings = new XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false),
                    OmitXmlDeclaration = doc.Declaration == null,
                    Indent = mode != "压缩为单行",
                    IndentChars = mode == "美化缩进 (4空格)" ? "    " : "  ",
                    NewLineHandling = mode == "压缩为单行" ? NewLineHandling.None : NewLineHandling.Replace
                };
                using var sw = new StringWriter();
                using (var xw = XmlWriter.Create(sw, settings)) doc.Save(xw);
                formatted = sw.ToString();
            }
            else
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                using var ms = new MemoryStream();
                var options = new JsonWriterOptions
                {
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    Indented = mode != "压缩为单行",
                    IndentSize = mode == "美化缩进 (4空格)" ? 4 : 2
                };
                using (var writer = new Utf8JsonWriter(ms, options))
                    doc.RootElement.WriteTo(writer);
                formatted = Encoding.UTF8.GetString(ms.ToArray());
            }

            var suffix = mode == "压缩为单行" ? "_min" : "_formatted";
            var output = PathRules.UniqueOutput(source, suffix, ext, outputFolder);
            var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ext);
            try
            {
                File.WriteAllText(temporary, formatted, new UTF8Encoding(false));
                File.Move(temporary, output, false);
                outputs.Add(output);
                rows.Add(new ResultRow(Path.GetFileName(source), output, "已格式化", mode));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = i + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        return new WorkerEvent
        {
            Type = "result",
            Message = $"已格式化 {rows.Count} 个结构化文本文件",
            Rows = rows.ToArray(),
            Outputs = outputs.ToArray()
        };
    }

    public static (string Text, string DetectedEncoding) DetectAndDecode(byte[] raw)
    {
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            return (new UTF8Encoding(false, true).GetString(raw, 3, raw.Length - 3), "UTF-8 BOM");
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
            return (Encoding.Unicode.GetString(raw, 2, raw.Length - 2), "UTF-16 LE");
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
            return (Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2), "UTF-16 BE");
        if (raw.AsSpan().IndexOf((byte)0) >= 0)
            throw new InvalidDataException("文件包含 NUL 字节，似乎不是纯文本文件。");
        try
        {
            return (new UTF8Encoding(false, true).GetString(raw), "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.GetEncoding(54936).GetString(raw), "GBK / GB18030");
        }
    }
}
