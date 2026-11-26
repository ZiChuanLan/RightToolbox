namespace RightToolbox.Core;

public static class OrganizeEngine
{
    public static string CategoryForExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico" or ".svg" or ".heic" or ".avif" => "图片",
        ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".m4v" or ".flv" or ".ts" or ".wmv" => "视频",
        ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".ogg" or ".wma" => "音频",
        ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".pdf" or ".odt" or ".ods" or ".odp" or ".rtf" or ".txt" or ".md" => "文档",
        ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".xz" => "压缩包",
        ".json" or ".xml" or ".yaml" or ".yml" or ".csv" or ".tsv" or ".ini" or ".log" or ".cs" or ".py" or ".js" or ".ts" or ".cpp" or ".h" or ".html" or ".css" or ".sql" => "代码与数据",
        ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" => "程序与脚本",
        ".rtlock" => "加密文件",
        _ => "其他文件"
    };

    public static RenamePlan Preview(string[] paths, string mode, string outputFolder)
    {
        var files = new List<string>();
        foreach (var path in paths)
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full)) files.Add(full);
            else if (Directory.Exists(full))
            {
                foreach (var child in Directory.EnumerateFiles(full, "*", SearchOption.TopDirectoryOnly))
                    if ((File.GetAttributes(child) & FileAttributes.Hidden) == 0) files.Add(Path.GetFullPath(child));
            }
        }
        var distinct = files.Distinct(PathRules.Comparer).ToArray();
        if (distinct.Length == 0) throw new InvalidDataException("没有可整理的顶层文件。");
        if (distinct.Length > 10000) throw new InvalidDataException("单次整理文件不能超过 10000 个。");

        var baseDirectory = string.IsNullOrWhiteSpace(outputFolder) ? null : Path.GetFullPath(outputFolder);
        if (baseDirectory != null && !Directory.Exists(baseDirectory)) throw new DirectoryNotFoundException("目标基础文件夹不存在。");

        var items = new List<RenameItem>();
        var plannedTargets = new HashSet<string>(PathRules.Comparer);
        foreach (var source in distinct)
        {
            var parentDir = baseDirectory ?? Path.GetDirectoryName(source)!;
            var info = new FileInfo(source);
            var ext = Path.GetExtension(source);
            var folderName = mode switch
            {
                "按扩展名分组" => string.IsNullOrEmpty(ext) ? "无扩展名" : ext.TrimStart('.').ToUpperInvariant(),
                "按修改年月分组" => info.LastWriteTime.ToString("yyyy-MM"),
                _ => CategoryForExtension(ext)
            };
            PathRules.ValidateFileName(folderName);
            var targetDir = Path.Combine(parentDir, folderName);
            var target = Path.Combine(targetDir, Path.GetFileName(source));
            var counter = 1;
            while (plannedTargets.Contains(target) || (File.Exists(target) && !PathRules.Comparer.Equals(source, target)))
            {
                var candidate = $"{Path.GetFileNameWithoutExtension(source)} ({counter++}){ext}";
                PathRules.ValidateFileName(candidate);
                target = Path.Combine(targetDir, candidate);
            }
            plannedTargets.Add(target);
            items.Add(new RenameItem(source, target, FileStamp.Read(source)));
        }
        return new RenamePlan(items.ToArray());
    }

    public static string Execute(RenamePlan plan, string journalDirectory)
    {
        if (plan.Items.Length is < 1 or > 10000) throw new InvalidDataException("整理计划为空或过大。");
        var sources = plan.Items.Select(i => Path.GetFullPath(i.Source)).ToHashSet(PathRules.Comparer);
        var changes = plan.Items.Where(i => !PathRules.Comparer.Equals(i.Source, i.Target)).ToArray();
        if (changes.Length == 0) throw new InvalidOperationException("所选文件均已在对应分类目录中。");
        foreach (var item in changes)
        {
            if (FileStamp.Read(item.Source) != item.Stamp) throw new IOException($"文件在预览后发生变化：{Path.GetFileName(item.Source)}");
            if (File.Exists(item.Target) && !sources.Contains(item.Target)) throw new IOException($"目标已存在：{item.Target}");
        }
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(journalDirectory, id + ".json");
        var journal = new RenameJournal(id, "prepared", changes, [], false, "organize");
        PathRules.AtomicJson(path, journal);
        var moved = 0;
        try
        {
            for (; moved < changes.Length; moved++)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(changes[moved].Target)!);
                File.Move(changes[moved].Source, changes[moved].Target, false);
            }
            PathRules.AtomicJson(path, journal with { Stage = "completed" });
            return id;
        }
        catch (Exception original)
        {
            try
            {
                for (var i = moved - 1; i >= 0; i--) File.Move(changes[i].Target, changes[i].Source, false);
                PathRules.AtomicJson(path, journal with { Stage = "rolled-back" });
            }
            catch (Exception rollback)
            {
                throw new AggregateException("整理回滚失败：" + path, original, rollback);
            }
            throw;
        }
    }

    public static void Undo(string id, string journalDirectory)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("撤销记录 ID 无效。");
        var path = Path.Combine(journalDirectory, id + ".json");
        var journal = Wire.Deserialize<RenameJournal>(File.ReadAllText(path));
        if (journal.Stage != "completed" || journal.Undone) throw new InvalidOperationException("此整理操作未完成或已经撤销。");
        foreach (var item in journal.Items)
            if (FileStamp.Read(item.Target) != item.Stamp) throw new IOException($"文件在整理后有改动，停止撤销：{Path.GetFileName(item.Target)}");
        for (var i = journal.Items.Length - 1; i >= 0; i--)
        {
            var item = journal.Items[i];
            if (File.Exists(item.Source)) throw new IOException($"原位置已存在同名文件：{item.Source}");
            Directory.CreateDirectory(Path.GetDirectoryName(item.Source)!);
            File.Move(item.Target, item.Source, false);
        }
        PathRules.AtomicJson(path, journal with { Undone = true });
    }
}
