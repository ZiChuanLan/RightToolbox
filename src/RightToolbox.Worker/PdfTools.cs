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
