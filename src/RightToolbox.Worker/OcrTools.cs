using System.Globalization;
using System.Text;
using RightToolbox.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

namespace RightToolbox.Worker;

/// <summary>
/// OCR 走 Windows 自带引擎（Windows.Media.Ocr）：不下载模型、不联网，
/// 但要求系统装了对应的 OCR 语言包（中文 / 英文通常随系统提供）。
/// </summary>
public static class OcrTools
{
    public static async Task<WorkerEvent> RecognizeAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var language = request.Parameters.GetValueOrDefault("language", "自动");
        var merge = request.Parameters.GetValueOrDefault("outputMode", "每张图一个 txt") == "合并为一个 txt";
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");

        var engine = CreateEngine(language);
        var rows = new List<ResultRow>();
        var outputs = new List<string>();
        var combined = new StringBuilder();

        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var source = request.Paths[index];

            using var bitmap = await LoadBitmapAsync(source);
            if (bitmap.PixelWidth > OcrEngine.MaxImageDimension || bitmap.PixelHeight > OcrEngine.MaxImageDimension)
                throw new InvalidDataException($"{Path.GetFileName(source)} 超过 OCR 引擎上限（{OcrEngine.MaxImageDimension}px），请先缩小。");

            var result = await engine.RecognizeAsync(bitmap);
            var text = result.Text?.Trim() ?? "";
            var lineCount = result.Lines.Count;

            if (merge)
            {
                combined.AppendLine("=== " + Path.GetFileName(source) + " ===");
                combined.AppendLine(text);
                combined.AppendLine();
                rows.Add(new ResultRow(Path.GetFileName(source), "", "已识别", $"{lineCount} 行 · {text.Length} 字符"));
            }
            else
            {
                if (text.Length == 0)
                {
                    rows.Add(new ResultRow(Path.GetFileName(source), "", "无文字", "未识别到文本"));
                    progress(new WorkerEvent { Message = Path.GetFileName(source), Current = index + 1, Total = request.Paths.Length });
                    continue;
                }

                var output = PathRules.UniqueOutput(source, "_ocr", ".txt", outputFolder);
                await File.WriteAllTextAsync(output, text, new UTF8Encoding(true), cancellation);
                outputs.Add(output);
                rows.Add(new ResultRow(Path.GetFileName(source), output, "已识别", $"{lineCount} 行 · {text.Length} 字符"));
            }

            progress(new WorkerEvent { Message = Path.GetFileName(source), Current = index + 1, Total = request.Paths.Length });
        }

        if (merge)
        {
            if (combined.Length == 0) return new WorkerEvent { Type = "result", Message = "没有识别到任何文字。", Rows = rows.ToArray() };
            var directory = string.IsNullOrWhiteSpace(outputFolder)
                ? Path.GetDirectoryName(request.Paths[0]) ?? Environment.CurrentDirectory
                : Path.GetFullPath(outputFolder);
            Directory.CreateDirectory(directory);
            var output = PathRules.UniqueOutput(Path.Combine(directory, "ocr.txt"), "", ".txt", directory);
            await File.WriteAllTextAsync(output, combined.ToString(), new UTF8Encoding(true), cancellation);
            outputs.Add(output);
            rows.Add(new ResultRow($"{request.Paths.Length} 张图片", output, "已合并", "含文件名分隔线"));
        }

        var languageName = engine.RecognizerLanguage.DisplayName;
        var message = outputs.Count == 0
            ? "没有识别到任何文字。"
            : $"已识别 {rows.Count} 张图片（{languageName}），输出 {outputs.Count} 个文本文件。";
        return new WorkerEvent { Type = "result", Message = message, Rows = rows.ToArray(), Outputs = outputs.ToArray() };
    }

    private static OcrEngine CreateEngine(string choice)
    {
        if (choice == "自动")
        {
            var automatic = OcrEngine.TryCreateFromUserProfileLanguages();
            if (automatic != null) return automatic;
            choice = "中文（简体）";
        }

        var tag = choice switch
        {
            "中文（简体）" => "zh-Hans-CN",
            "中文（繁体）" => "zh-Hant-TW",
            "英文" => "en-US",
            _ => throw new InvalidDataException("OCR 语言选项无效。")
        };

        var engine = OcrEngine.TryCreateFromLanguage(new Language(tag));
        if (engine != null) return engine;

        var available = string.Join("、", OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag));
        throw new InvalidDataException(
            $"系统没有安装 {tag} 的 OCR 语言包。已安装：{(available.Length == 0 ? "无" : available)}。" +
            "可在 设置 → 时间和语言 → 语言 中添加对应语言的「光学字符识别」可选功能。");
    }

    private static async Task<SoftwareBitmap> LoadBitmapAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        using var stream = await file.OpenAsync(FileAccessMode.Read);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var bitmap = await decoder.GetSoftwareBitmapAsync();
        // OCR 只接受 Bgra8 / Gray8 等少数像素格式，统一转换一次。
        if (bitmap.BitmapPixelFormat is BitmapPixelFormat.Bgra8 or BitmapPixelFormat.Gray8) return bitmap;
        var converted = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        bitmap.Dispose();
        return converted;
    }

    public static string DescribeAvailableLanguages()
    {
        var languages = OcrEngine.AvailableRecognizerLanguages.Select(l => $"{l.LanguageTag}（{l.DisplayName}）").ToArray();
        return languages.Length == 0 ? "系统未安装任何 OCR 语言包。" : "可用 OCR 语言：" + string.Join("、", languages);
    }
}
