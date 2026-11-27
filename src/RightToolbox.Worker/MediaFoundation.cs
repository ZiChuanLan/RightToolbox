using System.IO;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace RightToolbox.Worker;

/// <summary>
/// Windows 自带的 Media Foundation 转码封装：不下载、不安装、不起外部进程。
/// FFmpeg 仍是可选增强（GIF / WebM / 精确 CRF），缺失时这里完全够用。
/// </summary>
public static class MediaFoundation
{
    public const string BuiltInEngine = "内置（推荐）";
    public const string FfmpegEngine = "FFmpeg（需已安装）";

    public static bool IsFfmpegChoice(string? choice) =>
        string.Equals(choice, FfmpegEngine, StringComparison.Ordinal);

    /// <summary>分辨率档位 → Media Foundation 的编码质量配置；"保持原分辨率" 用 Auto。</summary>
    public static VideoEncodingQuality ParseQuality(string? choice) => choice switch
    {
        "1080p" => VideoEncodingQuality.HD1080p,
        "720p" => VideoEncodingQuality.HD720p,
        "480p" => VideoEncodingQuality.Wvga,
        _ => VideoEncodingQuality.Auto
    };

    public static string FailureText(TranscodeFailureReason? reason) => reason switch
    {
        TranscodeFailureReason.CodecNotFound => "系统缺少该格式的解码/编码器；请确认文件未损坏，或安装对应的 Microsoft 编解码器扩展（例如 HEVC 视频扩展）。",
        TranscodeFailureReason.InvalidProfile => "该输入无法匹配所选的编码配置。",
        TranscodeFailureReason.Unknown => "Media Foundation 拒绝转码该文件（格式或参数不受支持）。",
        _ => "无法转码该文件。"
    };

    /// <summary>把源文件转码到目标路径。目标文件会被覆盖创建，失败时清理半成品。</summary>
    public static async Task<double> TranscodeAsync(
        string input,
        string output,
        MediaEncodingProfile profile,
        Action<double> progress,
        CancellationToken cancellation)
    {
        if (!File.Exists(input)) throw new FileNotFoundException($"文件不存在：{Path.GetFileName(input)}");

        var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(output));
        if (string.IsNullOrEmpty(outputDirectory)) throw new IOException("输出目录无效。");
        Directory.CreateDirectory(outputDirectory);

        var folder = await StorageFolder.GetFolderFromPathAsync(outputDirectory);
        var destination = await folder.CreateFileAsync(Path.GetFileName(output), CreationCollisionOption.ReplaceExisting);
        var source = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(input));

        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
        var prepared = await transcoder.PrepareFileTranscodeAsync(source, destination, profile);
        if (!prepared.CanTranscode) throw new IOException(FailureText(prepared.FailureReason));

        try
        {
            var operation = prepared.TranscodeAsync();
            await operation.AsTask(cancellation, new Progress<double>(progress));
        }
        catch
        {
            // 失败不留半截文件，避免用户拿到 0 字节的「已压缩」视频。
            try { if (File.Exists(output)) File.Delete(output); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }

        if (!File.Exists(output) || new FileInfo(output).Length == 0) throw new IOException("编码器未生成有效输出。");
        return new FileInfo(output).Length;
    }

    public static MediaEncodingProfile VideoProfile(string maxHeight) =>
        MediaEncodingProfile.CreateMp4(ParseQuality(maxHeight));

    public static MediaEncodingProfile AudioProfile(string targetFormat) => targetFormat switch
    {
        "MP3 音频" => MediaEncodingProfile.CreateMp3(AudioEncodingQuality.High),
        "M4A 音频" => MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High),
        "WAV 无损音频" => MediaEncodingProfile.CreateWav(AudioEncodingQuality.High),
        _ => throw new InvalidDataException("内置编码器只支持 MP3 / M4A / WAV 音频与 MP4 视频。")
    };
}
