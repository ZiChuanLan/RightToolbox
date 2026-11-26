using System.Buffers.Binary;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class ImageTools
{
    public static string Process(string source, IReadOnlyDictionary<string, string> parameters, bool compress, CancellationToken cancellation)
    {
        var quality = int.Parse(parameters.GetValueOrDefault("quality", "85"), CultureInfo.InvariantCulture);
        var maxEdge = int.Parse(parameters.GetValueOrDefault("maxEdge", "0"), CultureInfo.InvariantCulture);
        if (quality is < 10 or > 100 || maxEdge is < 0 or > 16384) throw new InvalidDataException("图片参数超出范围。");
        var format = compress ? "JPEG" : parameters.GetValueOrDefault("format", "PNG");
        var outputFolder = parameters.GetValueOrDefault("outputFolder", "");
        if (format == "ICO")
            return ConvertToIco(source, outputFolder, cancellation);

        var extension = format switch
        {
            "JPEG" => ".jpg",
            "PNG" => ".png",
            "BMP" => ".bmp",
            "TIFF" => ".tiff",
            "WEBP" => ".webp",
            _ => throw new InvalidDataException("目标格式不受支持。")
        };

        var output = PathRules.UniqueOutput(source, compress ? "_compressed" : "_converted", extension, outputFolder);
        var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + extension);
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            if (decoder.Frames.Count != 1) throw new InvalidDataException("多页图像需先拆分；此工具不会静默丢弃页面。");
            var bitmap = LoadAndOrient(decoder.Frames[0]);
            if (maxEdge > 0 && Math.Max(bitmap.PixelWidth, bitmap.PixelHeight) > maxEdge)
            {
                var scale = (double)maxEdge / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight);
                bitmap = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            }
            EncodeToTemporary(bitmap, format, quality, temporary, cancellation);
            File.Move(temporary, output, false);
            return output;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string Resize(string source, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellation)
    {
        var scaleMode = parameters.GetValueOrDefault("scaleMode", "按百分比");
        var value = double.Parse(parameters.GetValueOrDefault("value", "50"), CultureInfo.InvariantCulture);
        var formatChoice = parameters.GetValueOrDefault("format", "保持原格式");
        var outputFolder = parameters.GetValueOrDefault("outputFolder", "");

        var sourceExt = Path.GetExtension(source).ToLowerInvariant();
        var targetFormat = formatChoice switch
        {
            "PNG" => "PNG",
            "JPEG" => "JPEG",
            _ => sourceExt is ".jpg" or ".jpeg" ? "JPEG" : sourceExt == ".bmp" ? "BMP" : sourceExt is ".tif" or ".tiff" ? "TIFF" : "PNG"
        };
        var outExt = targetFormat switch { "JPEG" => ".jpg", "BMP" => ".bmp", "TIFF" => ".tiff", _ => ".png" };
        var output = PathRules.UniqueOutput(source, "_resized", outExt, outputFolder);
        var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + outExt);

        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            var bitmap = LoadAndOrient(decoder.Frames[0]);

            double scale = scaleMode switch
            {
                "按百分比" => Math.Clamp(value, 5, 400) / 100.0,
                "限制宽度(像素)" => value / bitmap.PixelWidth,
                "限制高度(像素)" => value / bitmap.PixelHeight,
                _ => value / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight)
            };
            if (scale <= 0 || !double.IsFinite(scale)) throw new InvalidDataException("缩放尺寸无效。");
            var resized = Math.Abs(scale - 1.0) < 1e-4 ? bitmap : new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            EncodeToTemporary(resized, targetFormat, 90, temporary, cancellation);
            File.Move(temporary, output, false);
            return output;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string StripExif(string source, string outputFolder, CancellationToken cancellation)
    {
        var ext = Path.GetExtension(source).ToLowerInvariant();
        var targetFormat = ext is ".jpg" or ".jpeg" ? "JPEG" : ext is ".tif" or ".tiff" ? "TIFF" : "PNG";
        var outExt = targetFormat switch { "JPEG" => ".jpg", "TIFF" => ".tiff", _ => ".png" };
        var output = PathRules.UniqueOutput(source, "_clean", outExt, outputFolder);
        var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + outExt);
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            var bitmap = LoadAndOrient(decoder.Frames[0]);
            EncodeToTemporary(bitmap, targetFormat, 95, temporary, cancellation);
            File.Move(temporary, output, false);
            return output;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string ConvertToIco(string source, string outputFolder, CancellationToken cancellation)
    {
        var output = PathRules.UniqueOutput(source, "_icon", ".ico", outputFolder);
        var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ".ico");
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            var bitmap = LoadAndOrient(decoder.Frames[0]);

            int[] sizes = [16, 32, 48, 256];
            var pngFrames = new List<(int Size, byte[] Data)>();
            foreach (var size in sizes)
            {
                cancellation.ThrowIfCancellationRequested();
                var square = RenderSquarePng(bitmap, size);
                pngFrames.Add((size, square));
            }

            using (var fs = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write((short)0);
                bw.Write((short)1);
                bw.Write((short)pngFrames.Count);
                var offset = 6 + 16 * pngFrames.Count;
                foreach (var (size, data) in pngFrames)
                {
                    var dim = size >= 256 ? (byte)0 : (byte)size;
                    bw.Write(dim);
                    bw.Write(dim);
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((short)1);
                    bw.Write((short)32);
                    bw.Write(data.Length);
                    bw.Write(offset);
                    offset += data.Length;
                }
                foreach (var (_, data) in pngFrames) bw.Write(data);
            }

            File.Move(temporary, output, false);
            return output;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static byte[] RenderSquarePng(BitmapSource source, int size)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var scale = Math.Min((double)size / source.PixelWidth, (double)size / source.PixelHeight);
            var w = source.PixelWidth * scale;
            var h = source.PixelHeight * scale;
            dc.DrawImage(source, new Rect((size - w) / 2.0, (size - h) / 2.0, w, h));
        }
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static BitmapSource LoadAndOrient(BitmapSource bitmap)
    {
        if ((long)bitmap.PixelWidth * bitmap.PixelHeight > 40_000_000) throw new InvalidDataException("图片超过 4000 万像素，请先缩小。");
        return Orient(bitmap);
    }

    private static void EncodeToTemporary(BitmapSource bitmap, string format, int quality, string temporary, CancellationToken cancellation)
    {
        if (format == "JPEG") bitmap = FlattenAlpha(bitmap);
        BitmapEncoder encoder;
        if (format == "WEBP")
        {
            var webpGuid = new Guid("e2568627-f02e-4f96-96eb-2381a15df2b1");
            try { encoder = BitmapEncoder.Create(webpGuid); }
            catch (Exception) { throw new InvalidOperationException("当前 Windows 系统未安装 WebP 编码扩展，请改选 PNG 或 JPEG。"); }
        }
        else
        {
            encoder = format switch
            {
                "JPEG" => new JpegBitmapEncoder { QualityLevel = quality },
                "PNG" => new PngBitmapEncoder(),
                "BMP" => new BmpBitmapEncoder(),
                "TIFF" => new TiffBitmapEncoder { Compression = TiffCompressOption.Zip },
                _ => throw new InvalidDataException("编码器不受支持。")
            };
        }
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        cancellation.ThrowIfCancellationRequested();
        using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) encoder.Save(target);
        cancellation.ThrowIfCancellationRequested();
    }

    public static BitmapSource Orient(BitmapSource bitmap)
    {
        var orientation = 1;
        try { if ((bitmap as BitmapFrame)?.Metadata is BitmapMetadata metadata && metadata.GetQuery("/app1/ifd/{ushort=274}") is { } value) orientation = Convert.ToInt32(value, CultureInfo.InvariantCulture); }
        catch (Exception ex) when (ex is NotSupportedException or System.Runtime.InteropServices.COMException or ArgumentException) { }
        Transform transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new TransformGroup { Children = new TransformCollection { new ScaleTransform(-1, 1), new RotateTransform(270) } },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = new TransformCollection { new ScaleTransform(-1, 1), new RotateTransform(90) } },
            8 => new RotateTransform(270),
            _ => Transform.Identity
        };
        return orientation == 1 ? bitmap : new TransformedBitmap(bitmap, transform);
    }

    public static BitmapSource FlattenAlpha(BitmapSource bitmap)
    {
        var bgra = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var stride = checked(bgra.PixelWidth * 4);
        var pixels = new byte[checked(stride * bgra.PixelHeight)];
        bgra.CopyPixels(pixels, stride, 0);
        for (var index = 0; index < pixels.Length; index += 4)
        {
            var alpha = pixels[index + 3];
            for (var component = 0; component < 3; component++) pixels[index + component] = (byte)((pixels[index + component] * alpha + 255 * (255 - alpha) + 127) / 255);
            pixels[index + 3] = 255;
        }
        var flattened = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        flattened.Freeze();
        return new FormatConvertedBitmap(flattened, PixelFormats.Bgr24, null, 0);
    }
}
