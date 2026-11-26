using System.Security.Cryptography;
using System.Text.Json;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class FileTools
{
    public static WorkerEvent CopyPaths(Invocation request)
    {
        var format = request.Parameters.GetValueOrDefault("format", "完整路径");
        if (format == "JSON 数组")
        {
            var json = JsonSerializer.Serialize(request.Paths, new JsonSerializerOptions { WriteIndented = true });
            return new WorkerEvent
            {
                Type = "result",
                Message = $"已复制 {request.Paths.Length} 项为 JSON 数组",
                ClipboardText = json,
                Rows = request.Paths.Select(p => new ResultRow(Path.GetFileName(p), p, "已复制")).ToArray()
            };
        }

        var lines = request.Paths.Select(path => format switch
        {
            "仅文件名" or "文件名" => Path.GetFileName(path),
            "不含扩展名" => Directory.Exists(path) ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path),
            "所在目录" => Path.GetDirectoryName(path) ?? path,
            "file URI" => new Uri(path).AbsoluteUri,
            "双反斜杠转义" => path.Replace("\\", "\\\\", StringComparison.Ordinal),
            "Markdown 链接" => $"[{Path.GetFileName(path).Replace("[", "\\[").Replace("]", "\\]")}]({new Uri(path).AbsoluteUri})",
            _ => path
        }).ToArray();

        return new WorkerEvent
        {
            Type = "result",
            Message = $"已复制 {lines.Length} 个路径（{format}）",
            ClipboardText = string.Join(Environment.NewLine, lines),
            Rows = request.Paths.Select((path, index) => new ResultRow(Path.GetFileName(path), lines[index], "已复制")).ToArray()
        };
    }

    public static async Task<WorkerEvent> HashAndVerifyAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var algorithm = request.Parameters.GetValueOrDefault("algorithm", "SHA-256");
        var expected = request.Parameters.GetValueOrDefault("expected", "").Trim().Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        var rows = new List<ResultRow>();
        var mismatchCount = 0;

        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var path = request.Paths[index];
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var digest = algorithm switch
            {
                "MD5" => await MD5.HashDataAsync(input, cancellation),
                "SHA-1" => await SHA1.HashDataAsync(input, cancellation),
                "SHA-512" => await SHA512.HashDataAsync(input, cancellation),
                _ => await SHA256.HashDataAsync(input, cancellation)
            };
            var hex = Convert.ToHexString(digest).ToLowerInvariant();
            var status = "已校验";
            var detail = $"{algorithm} · {FormatBytes(input.Length)}";
            if (!string.IsNullOrEmpty(expected))
            {
                var matched = string.Equals(hex, expected, StringComparison.OrdinalIgnoreCase);
                status = matched ? "校验一致" : "不一致";
                if (!matched) mismatchCount++;
                detail = matched ? $"{algorithm} 与预期值完全一致" : $"预期：{expected[..Math.Min(16, expected.Length)]}…";
            }
            rows.Add(new ResultRow(Path.GetFileName(path), hex, status, detail));
            progress(new WorkerEvent { Message = Path.GetFileName(path), Current = index + 1, Total = request.Paths.Length });
        }

        var summary = string.IsNullOrEmpty(expected)
            ? $"已计算 {rows.Count} 个文件的 {algorithm}"
            : mismatchCount == 0
                ? $"全部 {rows.Count} 个文件与预期 {algorithm} 一致"
                : $"共 {rows.Count} 个文件，其中 {mismatchCount} 项与预期校验值不匹配";

        return new WorkerEvent
        {
            Type = "result",
            Message = summary,
            Rows = rows.ToArray(),
            ClipboardText = string.Join(Environment.NewLine, rows.Select(r => r.Target + "  " + r.Source))
        };
    }

    public static async Task<WorkerEvent> FindDuplicatesAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var recursive = request.Parameters.GetValueOrDefault("recursive", "true") == "true";
        var candidates = CollectFiles(request.Paths, recursive, cancellation);
        if (candidates.Count == 0) return new WorkerEvent { Type = "result", Message = "选区内未找到可扫描的文件。" };

        var sizeBuckets = candidates
            .Select(p => new FileInfo(p))
            .Where(info => info.Exists)
            .GroupBy(info => info.Length)
            .Where(g => g.Count() > 1)
            .SelectMany(g => g)
            .ToArray();

        if (sizeBuckets.Length == 0)
            return new WorkerEvent { Type = "result", Message = $"已扫描 {candidates.Count} 个文件，未发现重复内容。" };

        var hashGroups = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
        for (var i = 0; i < sizeBuckets.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var info = sizeBuckets[i];
            await using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 512 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var key = $"{info.Length}:{Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation))}";
            if (!hashGroups.TryGetValue(key, out var list)) hashGroups[key] = list = [];
            list.Add(info);
            progress(new WorkerEvent { Message = info.Name, Current = i + 1, Total = sizeBuckets.Length });
        }

        var duplicates = hashGroups.Values.Where(g => g.Count > 1).OrderByDescending(g => g[0].Length * (g.Count - 1)).ToArray();
        if (duplicates.Length == 0)
            return new WorkerEvent { Type = "result", Message = $"已扫描 {candidates.Count} 个文件，未发现重复内容。" };

        var rows = new List<ResultRow>();
        long reclaimable = 0;
        var groupIndex = 1;
        foreach (var group in duplicates)
        {
            var ordered = group.OrderBy(f => f.CreationTimeUtc).ThenBy(f => f.FullName, PathRules.Comparer).ToArray();
            reclaimable += ordered[0].Length * (ordered.Length - 1);
            for (var i = 0; i < ordered.Length; i++)
            {
                var tag = i == 0 ? $"组 #{groupIndex} · 保留参考" : $"组 #{groupIndex} · 重复副本";
                rows.Add(new ResultRow(ordered[i].Name, ordered[i].FullName, tag, $"{FormatBytes(ordered[i].Length)} · {ordered[i].DirectoryName}"));
            }
            groupIndex++;
        }

        return new WorkerEvent
        {
            Type = "result",
            Message = $"发现 {duplicates.Length} 组重复文件（可释放 {FormatBytes(reclaimable)}，只读检测未删除）",
            Rows = rows.ToArray(),
            Outputs = rows.Select(r => r.Target).ToArray()
        };
    }

    public static WorkerEvent AnalyzeFolderSize(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var topCount = int.Parse(request.Parameters.GetValueOrDefault("topCount", "30"));
        var entries = new List<(string Name, string FullPath, long Bytes, int FileCount, string Kind)>();
        long grandTotal = 0;

        for (var i = 0; i < request.Paths.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var root = Path.GetFullPath(request.Paths[i]);
            if (!Directory.Exists(root)) continue;

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                cancellation.ThrowIfCancellationRequested();
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                var (bytes, count) = MeasureDirectory(dir, cancellation);
                grandTotal += bytes;
                entries.Add((Path.GetFileName(dir), dir, bytes, count, "文件夹"));
            }

            foreach (var file in Directory.EnumerateFiles(root))
            {
                cancellation.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                grandTotal += info.Length;
                entries.Add((info.Name, info.FullName, info.Length, 1, "文件"));
            }
            progress(new WorkerEvent { Message = Path.GetFileName(root), Current = i + 1, Total = request.Paths.Length });
        }

        var top = entries.OrderByDescending(e => e.Bytes).Take(topCount).ToArray();
        var rows = top.Select(e =>
        {
            var ratio = grandTotal > 0 ? 100.0 * e.Bytes / grandTotal : 0;
            return new ResultRow(e.Name, e.FullPath, FormatBytes(e.Bytes), $"{e.Kind} · 占比 {ratio:F1}% · {e.FileCount:N0} 项");
        }).ToArray();

        return new WorkerEvent
        {
            Type = "result",
            Message = $"分析完成：总体积 {FormatBytes(grandTotal)}，共 {entries.Count} 个顶层项",
            Rows = rows,
            Outputs = top.Select(e => e.FullPath).ToArray()
        };
    }

    private static (long Bytes, int Files) MeasureDirectory(string root, CancellationToken cancellation)
    {
        long bytes = 0;
        var count = 0;
        var stack = new Stack<string>();
        stack.Push(root);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };
        while (stack.TryPop(out var current))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*", options))
                {
                    try { bytes += new FileInfo(file).Length; count++; } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                foreach (var sub in Directory.EnumerateDirectories(current, "*", options))
                {
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) stack.Push(sub);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return (bytes, count);
    }

    private static List<string> CollectFiles(string[] roots, bool recursive, CancellationToken cancellation)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(PathRules.Comparer);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };

        foreach (var root in roots)
        {
            cancellation.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(root);
            if (File.Exists(full)) { if (seen.Add(full)) list.Add(full); continue; }
            if (!Directory.Exists(full)) continue;
            var stack = new Stack<string>();
            stack.Push(full);
            while (stack.TryPop(out var dir))
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*", options))
                        if (seen.Add(file)) list.Add(file);
                    if (recursive)
                        foreach (var sub in Directory.EnumerateDirectories(dir, "*", options))
                            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) stack.Push(sub);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (list.Count > 20000) break;
            }
        }
        return list;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:F2} {units[unit]}";
    }
}
