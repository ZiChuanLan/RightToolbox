using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RightToolbox.Core;

namespace RightToolbox.Worker;

/// <summary>
/// 扫描件增强：纯 WPF 像素处理，没有任何外部依赖。
/// 用局部自适应阈值把"手机拍的发票/证件"变成白底黑字的扫描件，
/// 能压掉阴影、纸张发黄和渐进不均匀的光照。
/// </summary>
public static class ScanTools
{
    public const string BlackWhite = "黑白扫描件";
    public const string GrayEnhanced = "灰度增强";
    public const string ColorEnhanced = "彩色增强";
    private const int TileSize = 32;

    public static WorkerEvent Enhance(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var mode = request.Parameters.GetValueOrDefault("mode", BlackWhite);
        if (mode is not (BlackWhite or GrayEnhanced or ColorEnhanced)) throw new InvalidDataException("扫描件模式无效。");
        var strength = int.TryParse(request.Parameters.GetValueOrDefault("strength", "60"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 0, 100)
            : 60;
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");

        var rows = new List<ResultRow>();
        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var source = request.Paths[index];

            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = ImageTools.Orient(decoder.Frames[0]);
            var flattened = ImageTools.FlattenAlpha(frame);

            BitmapSource enhanced = mode switch
            {
                BlackWhite => Binarize(flattened, strength, cancellation),
                GrayEnhanced => Stretch(Grayscale(flattened), strength, cancellation),
                _ => StretchColor(flattened, strength, cancellation)
            };

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(enhanced));
            var output = PathRules.UniqueOutput(source, "_scan", ".png", outputFolder);
            var directory = Path.GetDirectoryName(output);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using (var stream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None))
                encoder.Save(stream);

            rows.Add(new ResultRow(
                Path.GetFileName(source),
                output,
                "已增强",
                $"{mode} · 强度 {strength} · {enhanced.PixelWidth}×{enhanced.PixelHeight} · {FileTools.FormatBytes(new FileInfo(output).Length)}"));
            progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
        }

        return new WorkerEvent { Type = "result", Message = $"已生成 {rows.Count} 张扫描件，原件已保留。", Rows = rows.ToArray(), Outputs = rows.Select(r => r.Target).ToArray() };
    }

    public static BitmapSource Grayscale(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
        converted.Freeze();
        return converted;
    }

    /// <summary>局部均值阈值：每个 32×32 区块用邻域平均亮度当基准，能吃掉不均匀光照。</summary>
    public static BitmapSource Binarize(BitmapSource source, int strength, CancellationToken cancellation)
    {
        var gray = Grayscale(source);
        var width = gray.PixelWidth;
        var height = gray.PixelHeight;
        var pixels = new byte[width * height];
        gray.CopyPixels(pixels, width, 0);

        // 积分图，O(1) 求任意窗口均值。
        var integral = new long[(width + 1) * (height + 1)];
        for (var y = 0; y < height; y++)
        {
            long rowSum = 0;
            for (var x = 0; x < width; x++)
            {
                rowSum += pixels[y * width + x];
                integral[(y + 1) * (width + 1) + (x + 1)] = integral[y * (width + 1) + (x + 1)] + rowSum;
            }
        }

        // strength 越大，判定为黑的阈值越靠近局部均值 → 线条更粗、噪点更多。
        var offset = 8 + (100 - strength) * 0.12;
        var output = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            if ((y & 63) == 0) cancellation.ThrowIfCancellationRequested();
            var top = Math.Max(0, y - TileSize);
            var bottom = Math.Min(height - 1, y + TileSize);
            for (var x = 0; x < width; x++)
            {
                var left = Math.Max(0, x - TileSize);
                var right = Math.Min(width - 1, x + TileSize);
                var area = (long)(right - left + 1) * (bottom - top + 1);
                var sum = integral[(bottom + 1) * (width + 1) + (right + 1)]
                          - integral[top * (width + 1) + (right + 1)]
                          - integral[(bottom + 1) * (width + 1) + left]
                          + integral[top * (width + 1) + left];
                var mean = sum / (double)area;
                output[y * width + x] = pixels[y * width + x] < mean - offset ? (byte)0 : (byte)255;
            }
        }

        var bitmap = BitmapSource.Create(width, height, source.DpiX > 0 ? source.DpiX : 96, source.DpiY > 0 ? source.DpiY : 96,
            PixelFormats.Gray8, null, output, width);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>按分位数做对比拉伸，避免个别高光/阴影把整体压平。</summary>
    public static BitmapSource Stretch(BitmapSource source, int strength, CancellationToken cancellation)
    {
        var gray = Grayscale(source);
        var width = gray.PixelWidth;
        var height = gray.PixelHeight;
        var pixels = new byte[width * height];
        gray.CopyPixels(pixels, width, 0);

        var histogram = new int[256];
        foreach (var value in pixels) histogram[value]++;
        var total = pixels.Length;
        var clipPercent = 0.5 + (100 - strength) * 0.02;
        var lowTarget = total * clipPercent / 100.0;
        var highTarget = total * (1 - clipPercent / 100.0);

        int low = 0, high = 255;
        long running = 0;
        for (var i = 0; i < 256; i++)
        {
            running += histogram[i];
            if (running >= lowTarget) { low = i; break; }
        }
        running = 0;
        for (var i = 255; i >= 0; i--)
        {
            running += histogram[i];
            if (running >= total - highTarget) { high = i; break; }
        }
        if (high <= low) { low = 0; high = 255; }

        var scale = 255.0 / (high - low);
        var output = new byte[pixels.Length];
        for (var i = 0; i < pixels.Length; i++)
        {
            if ((i & 0xFFFF) == 0) cancellation.ThrowIfCancellationRequested();
            var value = (pixels[i] - low) * scale;
            output[i] = value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)value;
        }

        var bitmap = BitmapSource.Create(width, height, source.DpiX > 0 ? source.DpiX : 96, source.DpiY > 0 ? source.DpiY : 96,
            PixelFormats.Gray8, null, output, width);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>彩色增强：对每个通道各自拉伸，保留票据上的红章等颜色信息。</summary>
    public static BitmapSource StretchColor(BitmapSource source, int strength, CancellationToken cancellation)
    {
        var bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);

        var histogram = new int[256, 3];
        for (var i = 0; i < pixels.Length; i += 4)
            for (var channel = 0; channel < 3; channel++)
                histogram[pixels[i + channel], channel]++;

        var total = bgra.PixelWidth * bgra.PixelHeight;
        var clipPercent = 0.5 + (100 - strength) * 0.02;
        var lowTarget = total * clipPercent / 100.0;
        var highTarget = total * (1 - clipPercent / 100.0);
        var low = new int[3];
        var high = new int[3] { 255, 255, 255 };
        for (var channel = 0; channel < 3; channel++)
        {
            long running = 0;
            for (var value = 0; value < 256; value++)
            {
                running += histogram[value, channel];
                if (running >= lowTarget) { low[channel] = value; break; }
            }
            running = 0;
            for (var value = 255; value >= 0; value--)
            {
                running += histogram[value, channel];
                if (running >= total - highTarget) { high[channel] = value; break; }
            }
            if (high[channel] <= low[channel]) { low[channel] = 0; high[channel] = 255; }
        }

        for (var i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 0xFFFF) == 0) cancellation.ThrowIfCancellationRequested();
            for (var channel = 0; channel < 3; channel++)
            {
                var value = (pixels[i + channel] - low[channel]) * 255.0 / (high[channel] - low[channel]);
                pixels[i + channel] = value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)value;
            }
            pixels[i + 3] = 255;
        }

        var bitmap = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight,
            source.DpiX > 0 ? source.DpiX : 96, source.DpiY > 0 ? source.DpiY : 96,
            PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }
}
