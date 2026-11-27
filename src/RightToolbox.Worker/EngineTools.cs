using System.Diagnostics;
using System.Globalization;
using System.Text;
using RightToolbox.Core;
using Windows.Media.MediaProperties;

namespace RightToolbox.Worker;

public static class EngineTools
{
    public static string Find(string name, string configured) =>
        FindOptional(name, configured) ?? throw new FileNotFoundException($"未检测到 {name}。请安装引擎或在参数中填写路径；工具箱不会自动下载软件。");

    public static string? FindOptional(string name, string configured = "")
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathFullyQualified(configured) || !File.Exists(configured))
                throw new FileNotFoundException("请填写已安装引擎的完整可执行文件路径。");
            return configured;
        }
        var executable = name + ".exe";
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "..", "tools", name, "bin", executable),
            Path.Combine(AppContext.BaseDirectory, "tools", name, "bin", executable)
        };
        foreach (var directory in InstallRootCandidates(name))
            try { candidates.Add(Path.Combine(directory, executable)); } catch (ArgumentException) { }
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            try { candidates.Add(Path.Combine(directory.Trim('"'), executable)); } catch (ArgumentException) { }
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Common install roots for a known engine, so a locally installed engine is found without
    /// editing PATH first. Public so tests can assert coverage on machines without the engine.
    /// </summary>
    public static IReadOnlyList<string> InstallRootCandidates(string name)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>();
        void Add(string? path) { if (!string.IsNullOrWhiteSpace(path)) roots.Add(path!); }
        void AddNested(string basePath, params string[] segments)
        {
            var current = new List<string> { basePath };
            foreach (var segment in segments)
            {
                var next = new List<string>();
                foreach (var directory in current)
                {
                    if (segment.Contains('*')) next.AddRange(SafeEnumerateDirectories(Path.Combine(directory, segment)));
                    else next.Add(Path.Combine(directory, segment));
                }
                if (next.Count == 0) return;
                current = next;
            }
            foreach (var directory in current) Add(directory);
        }

        switch (name)
        {
            case "ffmpeg":
            case "ffprobe":
                // 官方压缩包、包管理器与手工解压的常见位置：都不要求在 PATH 里。
                Add(Path.Combine(programFiles, name, "bin"));
                Add(Path.Combine(programFilesX86, name, "bin"));
                Add(Path.Combine(programData, name, "bin"));
                Add(Path.Combine(@"C:\", name, "bin"));
                Add(Path.Combine(localAppData, name, "bin"));
                Add(Path.Combine(programData, "chocolatey", "bin"));
                Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links"));
                AddNested(localAppData, "Microsoft", "WinGet", "Packages", "Gyan.FFmpeg*", "ffmpeg*", "bin");
                Add(Path.Combine(userProfile, "scoop", "shims"));
                AddNested(userProfile, "scoop", "apps", name, "*", "bin");
                break;
        }
        return roots;
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string pattern)
    {
        string[] matches;
        try
        {
            var parent = Path.GetDirectoryName(pattern);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return [];
            matches = Directory.GetDirectories(parent, Path.GetFileName(pattern));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
        Array.Sort(matches, StringComparer.OrdinalIgnoreCase);
        return matches;
    }

    public static Task RunExternalAsync(string executable, string[] arguments, Action<string> output, CancellationToken cancellation) =>
        RunAsync(executable, arguments, output, cancellation);

    public static async Task<WorkerEvent> CompressVideosAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        // 默认走 Windows 自带的 Media Foundation：不下载、不安装、零外部进程。
        // 只有用户显式选择 FFmpeg 时才需要引擎（为了 CF/CRF 级别的精细控制）。
        var engineChoice = request.Parameters.GetValueOrDefault("engine", MediaFoundation.BuiltInEngine);
        var maxHeight = request.Parameters.GetValueOrDefault("maxHeight", "保持原分辨率");
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");
        var useFfmpeg = MediaFoundation.IsFfmpegChoice(engineChoice);

        var crf = int.Parse(request.Parameters.GetValueOrDefault("crf", "26"), CultureInfo.InvariantCulture);
        var preset = request.Parameters.GetValueOrDefault("preset", "medium");
        if (useFfmpeg && (crf is < 18 or > 40 || preset is not ("fast" or "medium" or "slow"))) throw new InvalidDataException("视频参数无效。");
        string? ffmpeg = useFfmpeg ? Find("ffmpeg", request.Parameters.GetValueOrDefault("ffmpegPath", "")) : null;
        int? limit = maxHeight switch { "1080p" => 1080, "720p" => 720, "480p" => 480, _ => null };

        var rows = new List<ResultRow>();
        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var input = request.Paths[index];
            var output = PathRules.UniqueOutput(input, "_compressed", ".mp4", outputFolder);
            var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                long after;
                if (useFfmpeg)
                {
                    var args = new List<string>
                    {
                        "-nostdin", "-hide_banner", "-n", "-loglevel", "error", "-progress", "pipe:1", "-nostats", "-i", input,
                        "-map", "0:v:0", "-map", "0:a?"
                    };
                    if (limit.HasValue)
                    {
                        args.Add("-vf");
                        args.Add($"scale=-2:min(ih\\,{limit.Value})");
                    }
                    args.AddRange([
                        "-c:v", "libx264", "-preset", preset, "-crf", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p",
                        "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", temporary
                    ]);
                    await RunAsync(ffmpeg!, args.ToArray(), line =>
                    {
                        if (line.StartsWith("out_time=", StringComparison.Ordinal))
                            progress(new WorkerEvent { Message = Path.GetFileName(input) + " · " + line[9..], Current = index, Total = request.Paths.Length });
                    }, cancellation);
                    if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0) throw new IOException("编码器未生成有效输出。");
                    after = new FileInfo(temporary).Length;
                    File.Move(temporary, output, false);
                }
                else
                {
                    after = (long)await MediaFoundation.TranscodeAsync(input, output, MediaFoundation.VideoProfile(maxHeight), ratio =>
                        progress(new WorkerEvent { Message = $"{Path.GetFileName(input)} · {ratio * 100:0}%", Current = index, Total = request.Paths.Length }), cancellation);
                }

                var before = new FileInfo(input).Length;
                rows.Add(new(Path.GetFileName(input), output, "已压缩", $"{FileTools.FormatBytes(before)} → {FileTools.FormatBytes(after)}" + (useFfmpeg ? " · FFmpeg" : " · 内置编码器")));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return new WorkerEvent { Type = "result", Message = $"已处理 {rows.Count} 个视频，原件已保留。", Rows = rows.ToArray(), Outputs = rows.Select(r => r.Target).ToArray() };
    }

    public static async Task<WorkerEvent> ConvertMediaAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var targetFormat = request.Parameters.GetValueOrDefault("targetFormat", "MP3 音频");
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");
        var engineChoice = request.Parameters.GetValueOrDefault("engine", MediaFoundation.BuiltInEngine);
        var ext = targetFormat switch
        {
            "MP3 音频" => ".mp3",
            "M4A 音频" => ".m4a",
            "WAV 无损音频" => ".wav",
            "MP4 视频" => ".mp4",
            "GIF 动图" => ".gif",
            "WebM 视频" => ".webm",
            _ => throw new InvalidDataException("不支持的音视频目标格式。")
        };

        // GIF / WebM 只能靠 FFmpeg；其余格式优先用内置编码器。
        var needsFfmpeg = targetFormat is "GIF 动图" or "WebM 视频";
        var useFfmpeg = needsFfmpeg || MediaFoundation.IsFfmpegChoice(engineChoice);
        string? ffmpeg = null;
        if (useFfmpeg)
        {
            try { ffmpeg = Find("ffmpeg", request.Parameters.GetValueOrDefault("ffmpegPath", "")); }
            catch (FileNotFoundException) when (needsFfmpeg)
            {
                throw new FileNotFoundException($"转 {targetFormat} 需要 FFmpeg（内置编码器只支持 MP3 / M4A / WAV / MP4）；也可以改用内置支持的格式。");
            }
        }

        var rows = new List<ResultRow>();
        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var input = request.Paths[index];
            var output = PathRules.UniqueOutput(input, "_converted", ext, outputFolder);
            var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ext);
            try
            {
                long outSize;
                if (useFfmpeg)
                {
                    var args = new List<string>
                    {
                        "-nostdin", "-hide_banner", "-n", "-loglevel", "error", "-progress", "pipe:1", "-nostats", "-i", input
                    };
                    switch (targetFormat)
                    {
                        case "MP3 音频":
                            args.AddRange(["-vn", "-c:a", "libmp3lame", "-q:a", "2"]);
                            break;
                        case "M4A 音频":
                            args.AddRange(["-vn", "-c:a", "aac", "-b:a", "192k"]);
                            break;
                        case "WAV 无损音频":
                            args.AddRange(["-vn", "-c:a", "pcm_s16le"]);
                            break;
                        case "GIF 动图":
                            args.AddRange(["-vf", "fps=12,scale=min(iw\\,720):-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse"]);
                            break;
                        case "WebM 视频":
                            args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0", "-c:a", "libopus"]);
                            break;
                        default:
                            args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-c:v", "libx264", "-preset", "medium", "-crf", "23", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart"]);
                            break;
                    }
                    args.Add(temporary);

                    await RunAsync(ffmpeg!, args.ToArray(), line =>
                    {
                        if (line.StartsWith("out_time=", StringComparison.Ordinal))
                            progress(new WorkerEvent { Message = Path.GetFileName(input) + " · " + line[9..], Current = index, Total = request.Paths.Length });
                    }, cancellation);
                    if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0) throw new IOException("转换未生成有效输出。");
                    outSize = new FileInfo(temporary).Length;
                    File.Move(temporary, output, false);
                }
                else
                {
                    var profile = targetFormat == "MP4 视频"
                        ? MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto)
                        : MediaFoundation.AudioProfile(targetFormat);
                    outSize = (long)await MediaFoundation.TranscodeAsync(input, output, profile, ratio =>
                        progress(new WorkerEvent { Message = $"{Path.GetFileName(input)} · {ratio * 100:0}%", Current = index, Total = request.Paths.Length }), cancellation);
                }

                rows.Add(new(Path.GetFileName(input), output, "已转换", $"{targetFormat} · {FileTools.FormatBytes(outSize)}" + (useFfmpeg ? " · FFmpeg" : " · 内置编码器")));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return new WorkerEvent { Type = "result", Message = $"已完成 {rows.Count} 个媒体文件转换，原件已保留。", Rows = rows.ToArray(), Outputs = rows.Select(r => r.Target).ToArray() };
    }

    public static Task<WorkerEvent> DocumentsToPdfAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        // MiniPdf（Apache-2.0）是纯托管实现：不需要 Office、LibreOffice 或任何外部进程。
        var rows = new List<ResultRow>();
        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var input = request.Paths[index];
            var extension = Path.GetExtension(input).ToLowerInvariant();
            if (extension is not (".docx" or ".xlsx" or ".pptx"))
                throw new NotSupportedException($"{Path.GetFileName(input)}：内置转换器支持 .docx / .xlsx / .pptx；旧版 .doc / .xls / .ppt 请先用 Office 或 WPS 另存为新格式。");

            var output = PathRules.UniqueOutput(input, "_converted", ".pdf", request.Parameters.GetValueOrDefault("outputFolder", ""));
            MiniSoftware.MiniPdf.ConvertToPdf(input, output);
            using (var header = File.OpenRead(output))
            {
                var signature = new byte[5];
                if (header.Read(signature) != 5 || Encoding.ASCII.GetString(signature) != "%PDF-") throw new IOException("输出不是有效 PDF。");
            }
            rows.Add(new ResultRow(Path.GetFileName(input), output, "已转换", FileTools.FormatBytes(new FileInfo(output).Length)));
            progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
        }
        return Task.FromResult(new WorkerEvent { Type = "result", Message = $"已转换 {rows.Count} 个文档，原件已保留。", Rows = rows.ToArray(), Outputs = rows.Select(r => r.Target).ToArray() });
    }
    private static async Task RunAsync(string executable, string[] arguments, Action<string> output, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("引擎启动失败。");
        using var kill = cancellation.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } });
        var diagnostic = new StringBuilder();
        var errorTask = Task.Run(async () => { while (await Wire.ReadLineAsync(process.StandardError) is { } line) if (diagnostic.Length < 8192) diagnostic.AppendLine(line[..Math.Min(line.Length, 8192 - diagnostic.Length)]); });
        try
        {
            while (await Wire.ReadLineAsync(process.StandardOutput, cancellation) is { } line) output(line);
            await process.WaitForExitAsync(cancellation);
            await errorTask;
            if (process.ExitCode != 0) throw new IOException($"引擎退出码 {process.ExitCode}：{diagnostic}");
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } await errorTask; }
    }
}
