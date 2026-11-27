using System.Globalization;
using System.Text;
using System.Windows.Media.Imaging;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class PdfTools
{
    public static WorkerEvent ImagesToPdf(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var pageSize = request.Parameters.GetValueOrDefault("pageSize", "A4 居中适配");
        var fileName = request.Parameters.GetValueOrDefault("fileName", "").Trim();
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");

        var first = Path.GetFullPath(request.Paths[0]);
        var firstDir = Path.GetDirectoryName(first)!;
        string output;
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            if (fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                fileName = fileName[..^4];
            PathRules.ValidateFileName(fileName + ".pdf");
            output = PathRules.UniqueOutput(Path.Combine(firstDir, fileName + ".tmp"), "", ".pdf", outputFolder);
        }
        else
        {
            output = PathRules.UniqueOutput(first, "_合并", ".pdf", outputFolder);
        }

        var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            var pages = new List<(int PixelWidth, int PixelHeight, double PageWidth, double PageHeight, double DrawX, double DrawY, double DrawWidth, double DrawHeight, byte[] Jpeg)>();

            for (var i = 0; i < request.Paths.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var source = request.Paths[i];
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
                var frame = decoder.Frames[0];
                if ((long)frame.PixelWidth * frame.PixelHeight > 40_000_000)
                    throw new InvalidDataException($"图片超过 4000 万像素：{Path.GetFileName(source)}");

                var oriented = ImageTools.Orient(frame);
                var rgb = ImageTools.FlattenAlpha(oriented);
                var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
                encoder.Frames.Add(BitmapFrame.Create(rgb));
                using var jpegStream = new MemoryStream();
                encoder.Save(jpegStream);
                var jpegBytes = jpegStream.ToArray();

                var pxW = rgb.PixelWidth;
                var pxH = rgb.PixelHeight;
                double pageW, pageH, drawX, drawY, drawW, drawH;

                if (pageSize == "按原图尺寸自适应")
                {
                    var dpiX = oriented.DpiX is >= 72 and <= 600 ? oriented.DpiX : 96.0;
                    var dpiY = oriented.DpiY is >= 72 and <= 600 ? oriented.DpiY : 96.0;
                    pageW = Math.Max(72.0, pxW * 72.0 / dpiX);
                    pageH = Math.Max(72.0, pxH * 72.0 / dpiY);
                    drawX = 0;
                    drawY = 0;
                    drawW = pageW;
                    drawH = pageH;
                }
                else
                {
                    // Auto-orient A4 (portrait or landscape) with 18pt margins
                    var landscape = pxW > pxH;
                    pageW = landscape ? 841.89 : 595.28;
                    pageH = landscape ? 595.28 : 841.89;
                    const double margin = 18.0;
                    var availW = pageW - margin * 2;
                    var availH = pageH - margin * 2;
                    var scale = Math.Min(availW / pxW, availH / pxH);
                    drawW = pxW * scale;
                    drawH = pxH * scale;
                    drawX = (pageW - drawW) / 2.0;
                    drawY = (pageH - drawH) / 2.0;
                }

                pages.Add((pxW, pxH, pageW, pageH, drawX, drawY, drawW, drawH, jpegBytes));
                progress(new WorkerEvent { Message = Path.GetFileName(source), Current = i + 1, Total = request.Paths.Length });
            }

            WritePdfDocument(temporary, pages);
            File.Move(temporary, output, false);
            var outSize = FileTools.FormatBytes(new FileInfo(output).Length);
            return new WorkerEvent
            {
                Type = "result",
                Message = $"已合并 {pages.Count} 张图片为 PDF（{outSize}）",
                Outputs = [output],
                Rows = [new ResultRow($"{pages.Count} 张图片", output, "已生成", $"{pageSize} · {outSize}")]
            };
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>
    /// PDF → 图片：用 Windows 自带的 Windows.Data.Pdf 渲染，不需要 PDFium 或 Ghostscript。
    /// </summary>
    public static async Task<WorkerEvent> PdfToImagesAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var format = request.Parameters.GetValueOrDefault("format", "PNG");
        if (format is not ("PNG" or "JPEG")) throw new InvalidDataException("输出格式无效。");
        var dpi = int.TryParse(request.Parameters.GetValueOrDefault("dpi", "200"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDpi)
            ? Math.Clamp(parsedDpi, 72, 600)
            : 200;
        var pageSpec = request.Parameters.GetValueOrDefault("pages", "").Trim();
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");
        var extension = format == "PNG" ? ".png" : ".jpg";

        var rows = new List<ResultRow>();
        var outputs = new List<string>();

        foreach (var source in request.Paths)
        {
            cancellation.ThrowIfCancellationRequested();
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(source));
            var document = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
            var pageCount = (int)document.PageCount;
            if (pageCount == 0) throw new InvalidDataException($"{Path.GetFileName(source)} 没有页面。");
            var selection = ParsePages(pageSpec, pageCount);

            // WinRT 渲染会按进程 DPI 感知缩放输出（150% 缩放显示器上像素翻 1.5 倍，且子进程会继承父进程的感知级别）。
            // 先用一页探测实际倍率，再按倍率反算 DestinationWidth，保证「150 DPI」就是真实 150 DPI。
            var scale = await ProbeRenderScaleAsync(document, cancellation);
            var probeCancellation = cancellation;

            foreach (var pageNumber in selection)
            {
                cancellation.ThrowIfCancellationRequested();
                using var page = document.GetPage((uint)(pageNumber - 1));
                // page.Size 是 96 DPI 下的 DIP，按目标 DPI 换算成真实像素。
                var targetWidth = (int)Math.Round(page.Size.Width / 96.0 * dpi);
                var targetHeight = (int)Math.Round(page.Size.Height / 96.0 * dpi);
                if (targetWidth <= 0 || targetHeight <= 0) throw new InvalidDataException($"第 {pageNumber} 页尺寸无效。");
                if ((long)targetWidth * targetHeight > 120_000_000) throw new InvalidDataException($"第 {pageNumber} 页在 {dpi} DPI 下超过 1.2 亿像素，请降低 DPI。");

                var options = new Windows.Data.Pdf.PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Max(1, Math.Round(targetWidth / scale)),
                    DestinationHeight = (uint)Math.Max(1, Math.Round(targetHeight / scale))
                };

                byte[] bytes;
                using (var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream())
                {
                    await page.RenderToStreamAsync(stream, options);
                    var buffer = new byte[stream.Size];
                    using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
                    await reader.LoadAsync((uint)stream.Size);
                    reader.ReadBytes(buffer);
                    bytes = buffer;
                }

                var frame = DecodeFrame(bytes);
                if (frame.PixelWidth != targetWidth || frame.PixelHeight != targetHeight)
                {
                    var corrected = new TransformedBitmap(frame,
                        new System.Windows.Media.ScaleTransform((double)targetWidth / frame.PixelWidth, (double)targetHeight / frame.PixelHeight));
                    corrected.Freeze();
                    frame = corrected;
                }

                if (format == "JPEG")
                {
                    var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
                    encoder.Frames.Add(BitmapFrame.Create(frame));
                    using var jpeg = new MemoryStream();
                    encoder.Save(jpeg);
                    bytes = jpeg.ToArray();
                }
                else
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(frame));
                    using var png = new MemoryStream();
                    encoder.Save(png);
                    bytes = png.ToArray();
                }

                var output = PathRules.UniqueOutput(source, $"_p{pageNumber:D2}", extension, outputFolder);
                var directory = Path.GetDirectoryName(output);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                await File.WriteAllBytesAsync(output, bytes, cancellation);
                outputs.Add(output);
                rows.Add(new ResultRow(
                    $"{Path.GetFileName(source)} 第 {pageNumber} 页",
                    output,
                    "已导出",
                    $"{frame.PixelWidth}×{frame.PixelHeight} · {dpi} DPI · {FileTools.FormatBytes(bytes.LongLength)}"));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = outputs.Count, Total = selection.Count });
            }
        }

        return new WorkerEvent
        {
            Type = "result",
            Message = $"已导出 {rows.Count} 张图片（{format}），原 PDF 保持不变。",
            Rows = rows.ToArray(),
            Outputs = outputs.ToArray()
        };
    }

    /// <summary>渲染一页并比较实际像素与期望像素，得到系统的 DPI 缩放倍率（无缩放时返回 1）。</summary>
    private static async Task<double> ProbeRenderScaleAsync(Windows.Data.Pdf.PdfDocument document, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var page = document.GetPage(0);
        var nominal = (int)Math.Round(page.Size.Width);
        if (nominal <= 0) return 1.0;
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new Windows.Data.Pdf.PdfPageRenderOptions
        {
            DestinationWidth = (uint)nominal,
            DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height))
        });
        var buffer = new byte[stream.Size];
        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(buffer);
        var width = DecodeFrame(buffer).PixelWidth;
        return width <= 0 ? 1.0 : (double)width / nominal;
    }

    private static BitmapSource DecodeFrame(byte[] bytes)
    {
        using var memory = new MemoryStream(bytes);
        var frame = BitmapDecoder.Create(memory, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        frame.Freeze();
        return frame;
    }

    /// <summary>解析 "1-3,5"，留空表示全部页；越界页码被裁掉，全部越界则报错。</summary>
    public static List<int> ParsePages(string spec, int pageCount)
    {
        if (pageCount <= 0) return [];
        if (string.IsNullOrWhiteSpace(spec)) return Enumerable.Range(1, pageCount).ToList();

        var pages = new SortedSet<int>();
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-', StringComparison.Ordinal);
            try
            {
                if (dash > 0)
                {
                    var from = int.Parse(part[..dash].Trim(), CultureInfo.InvariantCulture);
                    var to = int.Parse(part[(dash + 1)..].Trim(), CultureInfo.InvariantCulture);
                    if (from > to) (from, to) = (to, from);
                    for (var page = Math.Max(1, from); page <= Math.Min(pageCount, to); page++) pages.Add(page);
                }
                else
                {
                    var page = int.Parse(part, CultureInfo.InvariantCulture);
                    if (page >= 1 && page <= pageCount) pages.Add(page);
                }
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw new InvalidDataException($"页码「{part}」无法解析，示例：1-3,5");
            }
        }

        if (pages.Count == 0) throw new InvalidDataException($"指定页码超出了范围（该 PDF 共 {pageCount} 页）。");
        return pages.ToList();
    }

    private static void WritePdfDocument(
        string destination,
        List<(int PixelWidth, int PixelHeight, double PageWidth, double PageHeight, double DrawX, double DrawY, double DrawWidth, double DrawHeight, byte[] Jpeg)> pages)
    {
        using var fs = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var offsets = new List<long> { 0 }; // object 0 is always free

        void WriteAscii(string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            fs.Write(bytes);
        }

        WriteAscii("%PDF-1.4\n");
        fs.Write([0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A]); // Binary comment marker

        // Object numbering:
        // 1: Catalog
        // 2: Pages
        // For page i (0..N-1): pageObj = 3 + i*3, contentObj = 4 + i*3, imageObj = 5 + i*3
        var kidsRefs = string.Join(" ", Enumerable.Range(0, pages.Count).Select(i => $"{3 + i * 3} 0 R"));

        offsets.Add(fs.Position);
        WriteAscii("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        offsets.Add(fs.Position);
        WriteAscii($"2 0 obj\n<< /Type /Pages /Kids [ {kidsRefs} ] /Count {pages.Count} >>\nendobj\n");

        for (var i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            var pageObj = 3 + i * 3;
            var contentObj = pageObj + 1;
            var imageObj = pageObj + 2;

            offsets.Add(fs.Position);
            WriteAscii(string.Create(CultureInfo.InvariantCulture,
                $"{pageObj} 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {p.PageWidth:0.###} {p.PageHeight:0.###}] /Resources << /XObject << /Im0 {imageObj} 0 R >> >> /Contents {contentObj} 0 R >>\nendobj\n"));

            var contentStream = string.Create(CultureInfo.InvariantCulture,
                $"q\n{p.DrawWidth:0.###} 0 0 {p.DrawHeight:0.###} {p.DrawX:0.###} {p.DrawY:0.###} cm\n/Im0 Do\nQ\n");
            var contentBytes = Encoding.ASCII.GetBytes(contentStream);
            offsets.Add(fs.Position);
            WriteAscii($"{contentObj} 0 obj\n<< /Length {contentBytes.Length} >>\nstream\n");
            fs.Write(contentBytes);
            WriteAscii("\nendstream\nendobj\n");

            offsets.Add(fs.Position);
            WriteAscii($"{imageObj} 0 obj\n<< /Type /XObject /Subtype /Image /Width {p.PixelWidth} /Height {p.PixelHeight} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {p.Jpeg.Length} >>\nstream\n");
            fs.Write(p.Jpeg);
            WriteAscii("\nendstream\nendobj\n");
        }

        var xrefStart = fs.Position;
        WriteAscii($"xref\n0 {offsets.Count}\n");
        WriteAscii("0000000000 65535 f \n");
        for (var id = 1; id < offsets.Count; id++)
            WriteAscii($"{offsets[id]:D10} 00000 n \n");

        WriteAscii($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n");
    }
}
