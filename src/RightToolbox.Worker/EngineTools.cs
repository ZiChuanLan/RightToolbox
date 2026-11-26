using System.Diagnostics;
using System.Globalization;
using System.Text;
using RightToolbox.Core;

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
        if (name == "soffice")
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", executable));
        if (name == "7z")
        {
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", executable));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", executable));
        }
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            try { candidates.Add(Path.Combine(directory.Trim('"'), executable)); } catch (ArgumentException) { }
        return candidates.FirstOrDefault(File.Exists);
    }

    public static Task RunExternalAsync(string executable, string[] arguments, Action<string> output, CancellationToken cancellation) =>
        RunAsync(executable, arguments, output, cancellation);

    public static async Task<WorkerEvent> CompressVideosAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var engine = Find("ffmpeg", request.Parameters.GetValueOrDefault("engine", ""));
        var crf = int.Parse(request.Parameters.GetValueOrDefault("crf", "26"), CultureInfo.InvariantCulture);
        var preset = request.Parameters.GetValueOrDefault("preset", "medium");
        var maxHeightChoice = request.Parameters.GetValueOrDefault("maxHeight", "保持原分辨率");
        if (crf is < 18 or > 40 || preset is not ("fast" or "medium" or "slow")) throw new InvalidDataException("视频参数无效。");
        int? maxHeight = maxHeightChoice switch
        {
            "1080p" => 1080,
            "720p" => 720,
            "480p" => 480,
            _ => null
        };

        var rows = new List<ResultRow>();
        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var input = request.Paths[index];
            var output = PathRules.UniqueOutput(input, "_compressed", ".mp4", request.Parameters.GetValueOrDefault("outputFolder", ""));
            var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                var args = new List<string>
                {
                    "-nostdin", "-hide_banner", "-n", "-loglevel", "error", "-progress", "pipe:1", "-nostats", "-i", input,
                    "-map", "0:v:0", "-map", "0:a?"
                };
                if (maxHeight.HasValue)
                {
                    args.Add("-vf");
                    args.Add($"scale=-2:min(ih\\,{maxHeight.Value})");
                }
                args.AddRange([
                    "-c:v", "libx264", "-preset", preset, "-crf", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", temporary
                ]);

                await RunAsync(engine, args.ToArray(), line =>
                {
                    if (line.StartsWith("out_time=", StringComparison.Ordinal))
                        progress(new WorkerEvent { Message = Path.GetFileName(input) + " · " + line[9..], Current = index, Total = request.Paths.Length });
                }, cancellation);
                if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0) throw new IOException("编码器未生成有效输出。");
                var before = new FileInfo(input).Length;
                var after = new FileInfo(temporary).Length;
                File.Move(temporary, output, false);
                rows.Add(new(Path.GetFileName(input), output, "已压缩", $"{FileTools.FormatBytes(before)} → {FileTools.FormatBytes(after)}"));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return new WorkerEvent { Type = "result", Message = $"已处理 {rows.Count} 个视频，原件已保留。", Rows = rows.ToArray(), Outputs = rows.Select(r => r.Target).ToArray() };
    }

    public static async Task<WorkerEvent> ConvertMediaAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var engine = Find("ffmpeg", request.Parameters.GetValueOrDefault("engine", ""));
        var targetFormat = request.Parameters.GetValueOrDefault("targetFormat", "MP3 音频");
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");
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

        var rows = new List<ResultRow>();
        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var input = request.Paths[index];
            var output = PathRules.UniqueOutput(input, "_converted", ext, outputFolder);
            var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ext);
            try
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

                await RunAsync(engine, args.ToArray(), line =>
                {
                    if (line.StartsWith("out_time=", StringComparison.Ordinal))
                        progress(new WorkerEvent { Message = Path.GetFileName(input) + " · " + line[9..], Current = index, Total = request.Paths.Length });
                }, cancellation);
                if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0) throw new IOException("转换未生成有效输出。");
                var outSize = new FileInfo(temporary).Length;
                File.Move(temporary, output, false);
                rows.Add(new(Path.GetFileName(input), output, "已转换", $"{targetFormat} · {FileTools.FormatBytes(outSize)}"));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return new WorkerEvent { Type = "result", Message = $"已完成 {rows.Count} 个媒体文件转换，原件已保留。", Rows = rows.ToArray(), Outputs = rows.Select(r => r.Target).ToArray() };
    }

    public static async Task<WorkerEvent> DocumentsToPdfAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var engine = Find("soffice", request.Parameters.GetValueOrDefault("engine", ""));
        var rows = new List<ResultRow>();
        for (var index = 0; index < request.Paths.Length; index++)
        {
            var input = request.Paths[index];
            var output = PathRules.UniqueOutput(input, "_converted", ".pdf", request.Parameters.GetValueOrDefault("outputFolder", ""));
            var work = Path.Combine(Path.GetTempPath(), "RightToolbox", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var profile = new Uri(Path.Combine(work, "profile")).AbsoluteUri;
                await RunAsync(engine, ["-env:UserInstallation=" + profile, "--headless", "--convert-to", "pdf", "--outdir", work, input],
                    _ => { }, cancellation);
                var pdf = Path.Combine(work, Path.GetFileNameWithoutExtension(input) + ".pdf");
                if (!File.Exists(pdf)) throw new IOException("LibreOffice 未生成 PDF；请检查文档是否损坏及字体是否完整。");
                using (var header = File.OpenRead(pdf))
                {
                    var signature = new byte[5];
                    if (header.Read(signature) != 5 || Encoding.ASCII.GetString(signature) != "%PDF-") throw new IOException("输出不是有效 PDF。");
                }
                cancellation.ThrowIfCancellationRequested();
                File.Move(pdf, output, false);
                rows.Add(new(Path.GetFileName(input), output, "已转换", FileTools.FormatBytes(new FileInfo(output).Length)));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally { Directory.Delete(work, true); }
        }
        return new WorkerEvent { Type = "result", Message = $"已转换 {rows.Count} 个文档，原件已保留。", Rows = rows.ToArray(), Outputs = rows.Select(r => r.Target).ToArray() };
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
