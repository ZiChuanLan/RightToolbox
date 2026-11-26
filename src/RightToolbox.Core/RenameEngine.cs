using System.Globalization;
using System.Text.RegularExpressions;

namespace RightToolbox.Core;

public sealed record FileStamp(long Size, long ModifiedTicks, long CreatedTicks)
{
    public static FileStamp Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("文件已移动或删除。", path);
        if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
            throw new IOException("请先下载云占位文件；联接/符号链接文件不参与修改。");
        return new(file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks);
    }
}

public sealed record RenameItem(string Source, string Target, FileStamp Stamp);
public sealed record RenamePlan(RenameItem[] Items);
public sealed record RenameJournal(string Id, string Stage, RenameItem[] Items, string[] TemporaryPaths, bool Undone = false, string Kind = "rename");

public static class RenameEngine
{
    public static RenamePlan Preview(string[] paths, IReadOnlyDictionary<string, string> options)
    {
        var template = options.GetValueOrDefault("pattern", "{stem}");
        var search = options.GetValueOrDefault("search", "");
        var replace = options.GetValueOrDefault("replacement", "");
        var useRegex = options.GetValueOrDefault("regex", "false") == "true";
        var caseMode = options.GetValueOrDefault("caseMode", "保持原样");
        if (!int.TryParse(options.GetValueOrDefault("start", "1"), NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
            !int.TryParse(options.GetValueOrDefault("digits", "3"), NumberStyles.None, CultureInfo.InvariantCulture, out var digits))
            throw new InvalidDataException("起始序号和位数必须是整数。");
        if (digits is < 1 or > 9 || start > 999999) throw new InvalidDataException("序号参数超出范围。");
        var items = paths.Select((source, index) =>
        {
            var full = Path.GetFullPath(source);
            var info = new FileInfo(full);
            var stem = Path.GetFileNameWithoutExtension(full);
            if (search.Length > 0) stem = useRegex ? Regex.Replace(stem, search, replace, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))
                : stem.Replace(search, replace, StringComparison.Ordinal);
            var extension = Path.GetExtension(full);
            var parent = Path.GetFileName(Path.GetDirectoryName(full) ?? "") ?? "";
            var date = info.Exists ? info.LastWriteTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var name = template.Replace("{stem}", stem, StringComparison.Ordinal)
                .Replace("{n}", checked(start + index).ToString("D" + digits, CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{parent}", parent, StringComparison.Ordinal)
                .Replace("{date}", date, StringComparison.Ordinal)
                .Replace("{ext}", extension.TrimStart('.'), StringComparison.Ordinal);
            // The extension stays intact unless the template explicitly includes {ext}.
            if (!template.Contains("{ext}", StringComparison.Ordinal)) name += extension;
            name = ApplyCase(name, caseMode);
            PathRules.ValidateFileName(name);
            return new RenameItem(full, Path.Combine(Path.GetDirectoryName(full)!, name), FileStamp.Read(full));
        }).ToArray();
        var plan = new RenamePlan(items);
        Validate(plan);
        return plan;
    }

    private static string ApplyCase(string name, string caseMode)
    {
        if (caseMode == "保持原样" || string.IsNullOrEmpty(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        return caseMode switch
        {
            "文件名小写" => stem.ToLowerInvariant() + ext,
            "文件名大写" => stem.ToUpperInvariant() + ext,
            "扩展名小写" => stem + ext.ToLowerInvariant(),
            "全部小写" => name.ToLowerInvariant(),
            _ => name
        };
    }

    public static void Validate(RenamePlan plan)
    {
        if (plan.Items.Length is < 1 or > 10000) throw new InvalidDataException("重命名计划为空或过大。");
        var sources = plan.Items.Select(i => Path.GetFullPath(i.Source)).ToHashSet(PathRules.Comparer);
        if (sources.Count != plan.Items.Length || plan.Items.Select(i => Path.GetFullPath(i.Target)).Distinct(PathRules.Comparer).Count() != plan.Items.Length)
            throw new IOException("目标名称冲突或选区重复。");
        foreach (var item in plan.Items)
        {
            if (!Path.IsPathFullyQualified(item.Source) || !Path.IsPathFullyQualified(item.Target) ||
                !PathRules.Comparer.Equals(Path.GetDirectoryName(item.Source), Path.GetDirectoryName(item.Target)))
                throw new InvalidDataException("重命名只在原文件夹内执行。");
            PathRules.ValidateFileName(Path.GetFileName(item.Target));
            if (FileStamp.Read(item.Source) != item.Stamp) throw new IOException($"文件在预览后有变化：{Path.GetFileName(item.Source)}，请重新预览。");
            if (Directory.Exists(item.Target) || File.Exists(item.Target) && !sources.Contains(item.Target))
                throw new IOException($"目标已经存在：{Path.GetFileName(item.Target)}");
        }
    }

    public static string Execute(RenamePlan plan, string journalDirectory, Action<int>? beforeMove = null)
    {
        Validate(plan);
        var changes = plan.Items.Where(i => !StringComparer.Ordinal.Equals(i.Source, i.Target)).ToArray();
        if (changes.Length == 0) throw new InvalidOperationException("文件名没有变化，请调整规则后重新预览。");
        var id = Guid.NewGuid().ToString("N");
        var temporary = changes.Select(i => Path.Combine(Path.GetDirectoryName(i.Source)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ".tmp")).ToArray();
        var path = Path.Combine(journalDirectory, id + ".json");
        var journal = new RenameJournal(id, "prepared", changes, temporary);
        PathRules.AtomicJson(path, journal);
        var staged = 0;
        var committed = 0;
        try
        {
            for (; staged < changes.Length; staged++)
            {
                beforeMove?.Invoke(staged);
                File.Move(changes[staged].Source, temporary[staged], false);
            }
            PathRules.AtomicJson(path, journal with { Stage = "staged" });
            for (; committed < changes.Length; committed++)
            {
                beforeMove?.Invoke(changes.Length + committed);
                File.Move(temporary[committed], changes[committed].Target, false);
            }
            PathRules.AtomicJson(path, journal with { Stage = "completed" });
            return id;
        }
        catch (Exception original)
        {
            try
            {
                for (var i = committed - 1; i >= 0; i--) File.Move(changes[i].Target, temporary[i], false);
                for (var i = staged - 1; i >= 0; i--) File.Move(temporary[i], changes[i].Source, false);
                PathRules.AtomicJson(path, journal with { Stage = "rolled-back" });
            }
            catch (Exception rollback)
            {
                throw new AggregateException("回滚遇到文件占用，请保留临时文件并按日志恢复：" + path, original, rollback);
            }
            throw;
        }
    }

    public static void Undo(string id, string journalDirectory)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("撤销记录 ID 无效。");
        var path = Path.Combine(journalDirectory, id + ".json");
        var journal = Wire.Deserialize<RenameJournal>(File.ReadAllText(path));
        if (journal.Stage != "completed" || journal.Undone) throw new InvalidOperationException("此操作未完成或已经撤销。");
        foreach (var item in journal.Items)
            if (FileStamp.Read(item.Target) != item.Stamp) throw new IOException("文件在重命名后发生变化，撤销已停止以保留修改。");
        var reverse = new RenamePlan(journal.Items.Select(i => new RenameItem(i.Target, i.Source, i.Stamp)).ToArray());
        var reverseId = Execute(reverse, journalDirectory);
        var reversePath = Path.Combine(journalDirectory, reverseId + ".json");
        PathRules.AtomicJson(reversePath, Wire.Deserialize<RenameJournal>(File.ReadAllText(reversePath)) with { Undone = true });
        PathRules.AtomicJson(path, journal with { Undone = true });
    }
}
