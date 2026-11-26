using System.Formats.Tar;
using System.IO.Compression;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class ArchiveTools
{
    public static WorkerEvent Pack(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var format = request.Parameters.GetValueOrDefault("format", "ZIP");
        var levelChoice = request.Parameters.GetValueOrDefault("level", "标准压缩");
        var archiveName = request.Parameters.GetValueOrDefault("archiveName", "").Trim();
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");

        var compressionLevel = levelChoice switch
        {
            "极限压缩" => CompressionLevel.SmallestSize,
            "仅存储不压缩" => CompressionLevel.NoCompression,
            _ => CompressionLevel.Optimal
        };

        var ext = format == "TAR.GZ" ? ".tar.gz" : ".zip";
        var first = Path.GetFullPath(request.Paths[0]);
        if (!string.IsNullOrWhiteSpace(archiveName)) PathRules.ValidateFileName(archiveName + ext);

        var parentName = Path.GetFileName(Path.GetDirectoryName(first) ?? "");
        var bundleStem = string.IsNullOrWhiteSpace(parentName) ? "打包归档" : parentName;
        var defaultAnchor = request.Paths.Length == 1
            ? (Directory.Exists(first) ? first + ".tmp" : first)
            : Path.Combine(Path.GetDirectoryName(first)!, bundleStem + ".tmp");
        var output = string.IsNullOrWhiteSpace(archiveName)
            ? PathRules.UniqueOutput(defaultAnchor, "", ext, outputFolder)
            : PathRules.UniqueOutput(Path.Combine(Path.GetDirectoryName(first)!, archiveName + ".tmp"), "", ext, outputFolder);

        var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ext);
        var entries = CollectArchiveEntries(request.Paths, cancellation);
        if (entries.Count == 0) throw new InvalidDataException("选区内没有可打包的内容。");

        try
        {
            if (format == "TAR.GZ")
            {
                using var fs = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var gz = new GZipStream(fs, compressionLevel);
                using var tar = new TarWriter(gz, TarEntryFormat.Pax);
                for (var i = 0; i < entries.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var (fullPath, entryName, isDir) = entries[i];
                    if (isDir) tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, entryName.TrimEnd('/') + "/"));
                    else tar.WriteEntry(fullPath, entryName);
                    if (i % 10 == 0 || i == entries.Count - 1)
                        progress(new WorkerEvent { Message = entryName, Current = i + 1, Total = entries.Count });
                }
            }
            else
            {
                using var fs = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
                for (var i = 0; i < entries.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var (fullPath, entryName, isDir) = entries[i];
                    if (isDir) zip.CreateEntry(entryName.TrimEnd('/') + "/");
                    else zip.CreateEntryFromFile(fullPath, entryName, compressionLevel);
                    if (i % 10 == 0 || i == entries.Count - 1)
                        progress(new WorkerEvent { Message = entryName, Current = i + 1, Total = entries.Count });
                }
            }

            File.Move(temporary, output, false);
            var outSize = new FileInfo(output).Length;
            return new WorkerEvent
            {
                Type = "result",
                Message = $"已打包 {entries.Count} 个条目 → {Path.GetFileName(output)}",
                Outputs = [output],
                Rows = [new(request.Paths.Length == 1 ? Path.GetFileName(first) : $"{request.Paths.Length} 个项目", output, "已打包", FileTools.FormatBytes(outSize))]
            };
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static async Task<WorkerEvent> ExtractAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var folderMode = request.Parameters.GetValueOrDefault("folderMode", "智能独立文件夹");
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");
        var rows = new List<ResultRow>();
        var outputs = new List<string>();

        for (var i = 0; i < request.Paths.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var archivePath = Path.GetFullPath(request.Paths[i]);
            var baseDir = string.IsNullOrWhiteSpace(outputFolder) ? Path.GetDirectoryName(archivePath)! : Path.GetFullPath(outputFolder);
            if (!Directory.Exists(baseDir)) throw new DirectoryNotFoundException("目标文件夹不存在。");

            var ext = Path.GetExtension(archivePath).ToLowerInvariant();
            var stem = archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(archivePath)[..^7]
                : Path.GetFileNameWithoutExtension(archivePath);
            PathRules.ValidateFileName(stem);

            var staging = Path.Combine(baseDir, ".righttoolbox-extract-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                int extractedCount;
                if (ext == ".zip") extractedCount = ExtractZipSafe(archivePath, staging, cancellation);
                else if (ext is ".tar" or ".gz" or ".tgz") extractedCount = ExtractTarSafe(archivePath, staging, cancellation);
                else extractedCount = await ExtractWith7zAsync(archivePath, staging, cancellation);

                var targetPath = CommitExtractedStaging(staging, baseDir, stem, folderMode);
                outputs.Add(targetPath);
                rows.Add(new(Path.GetFileName(archivePath), targetPath, "已解压", $"共释放 {extractedCount} 项"));
                progress(new WorkerEvent { Message = Path.GetFileName(archivePath), Current = i + 1, Total = request.Paths.Length, Outputs = [targetPath] });
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }

        return new WorkerEvent
        {
            Type = "result",
            Message = $"已成功解压 {rows.Count} 个压缩包",
            Rows = rows.ToArray(),
            Outputs = outputs.ToArray()
        };
    }

    private static List<(string FullPath, string EntryName, bool IsDir)> CollectArchiveEntries(string[] paths, CancellationToken cancellation)
    {
        var list = new List<(string, string, bool)>();
        var usedTopNames = new HashSet<string>(PathRules.Comparer);

        foreach (var raw in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(raw);
            var topName = Path.GetFileName(full);
            if (!usedTopNames.Add(topName))
            {
                var idx = 1;
                var stem = Path.GetFileNameWithoutExtension(topName);
                var ext = Path.GetExtension(topName);
                while (!usedTopNames.Add($"{stem}_{idx}{ext}")) idx++;
                topName = $"{stem}_{idx}{ext}";
            }

            if (File.Exists(full))
            {
                list.Add((full, topName, false));
            }
            else if (Directory.Exists(full))
            {
                var stack = new Stack<(string Dir, string Rel)>();
                stack.Push((full, topName));
                while (stack.TryPop(out var item))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(item.Dir) & FileAttributes.ReparsePoint) != 0) continue;
                    var children = Directory.GetFileSystemEntries(item.Dir);
                    if (children.Length == 0)
                    {
                        list.Add((item.Dir, item.Rel.Replace('\\', '/'), true));
                        continue;
                    }
                    foreach (var child in children)
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                        var childRel = item.Rel + "/" + Path.GetFileName(child);
                        if (Directory.Exists(child)) stack.Push((child, childRel));
                        else list.Add((child, childRel.Replace('\\', '/'), false));
                    }
                }
            }
        }
        return list;
    }

    private static int ExtractZipSafe(string archivePath, string staging, CancellationToken cancellation)
    {
        var count = 0;
        using var zip = ZipFile.OpenRead(archivePath);
        foreach (var entry in zip.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            var rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (rel.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) rel = rel[2..];
            if (rel is "" or ".") continue;
            var destPath = PathRules.Inside(staging, rel);
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: false);
                count++;
            }
        }
        return count;
    }

    private static int ExtractTarSafe(string archivePath, string staging, CancellationToken cancellation)
    {
        var count = 0;
        using var fs = File.OpenRead(archivePath);
        Stream tarStream = archivePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(fs, CompressionMode.Decompress)
            : fs;
        using (tarStream)
        using (var reader = new TarReader(tarStream))
        {
            while (reader.GetNextEntry() is { } entry)
            {
                cancellation.ThrowIfCancellationRequested();
                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink) continue;
                var rel = entry.Name.Replace('/', Path.DirectorySeparatorChar);
                if (rel.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) rel = rel[2..];
                if (rel is "" or ".") continue;
                var destPath = PathRules.Inside(staging, rel);
                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(destPath);
                }
                else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    entry.ExtractToFile(destPath, overwrite: false);
                    count++;
                }
            }
        }
        return count;
    }

    private static async Task<int> ExtractWith7zAsync(string archivePath, string staging, CancellationToken cancellation)
    {
        var sevenZip = EngineTools.FindOptional("7z") ?? throw new FileNotFoundException("解压 .7z/.rar 需要本机安装 7-Zip（7z.exe）；.zip/.tar.gz 已内置支持。");
        await EngineTools.RunExternalAsync(sevenZip, ["x", archivePath, "-o" + staging, "-y"], _ => { }, cancellation);
        return Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Count();
    }

    private static string CommitExtractedStaging(string staging, string baseDir, string stem, string folderMode)
    {
        var topEntries = Directory.GetFileSystemEntries(staging);
        if (topEntries.Length == 0)
        {
            var emptyDir = UniqueDirectory(baseDir, stem);
            Directory.CreateDirectory(emptyDir);
            return emptyDir;
        }

        if (folderMode == "直接释放到当前目录")
        {
            foreach (var entry in topEntries) MoveEntryUnique(entry, baseDir);
            return baseDir;
        }

        // Smart mode: if archive already contains a single root folder, avoid double-nesting
        if (folderMode == "智能独立文件夹" && topEntries.Length == 1 && Directory.Exists(topEntries[0]))
        {
            var singleName = Path.GetFileName(topEntries[0]);
            var destFolder = UniqueDirectory(baseDir, singleName);
            Directory.Move(topEntries[0], destFolder);
            return destFolder;
        }

        var targetDir = UniqueDirectory(baseDir, stem);
        Directory.Move(staging, targetDir);
        return targetDir;
    }

    private static string UniqueDirectory(string parent, string name)
    {
        PathRules.ValidateFileName(name);
        var candidate = Path.Combine(parent, name);
        if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
        for (var i = 1; i < 10000; i++)
        {
            var next = Path.Combine(parent, $"{name} ({i})");
            if (!Directory.Exists(next) && !File.Exists(next)) return next;
        }
        throw new IOException("目标解压文件夹重名过多。");
    }

    private static void MoveEntryUnique(string sourceEntry, string destDir)
    {
        var name = Path.GetFileName(sourceEntry);
        var target = Path.Combine(destDir, name);
        if (Directory.Exists(sourceEntry))
        {
            var finalDir = UniqueDirectory(destDir, name);
            Directory.Move(sourceEntry, finalDir);
        }
        else
        {
            var ext = Path.GetExtension(name);
            var stem = Path.GetFileNameWithoutExtension(name);
            var i = 1;
            while (File.Exists(target) || Directory.Exists(target))
                target = Path.Combine(destDir, $"{stem} ({i++}){ext}");
            File.Move(sourceEntry, target, false);
        }
    }
}
