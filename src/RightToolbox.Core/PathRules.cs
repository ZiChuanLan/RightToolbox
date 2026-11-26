using System.Text;

namespace RightToolbox.Core;

public static class PathRules
{
    public static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string Inside(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new InvalidDataException("入口须为包内相对路径。");
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(prefix, relative));
        if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("路径超出插件目录。");
        return full;
    }

    public static void RejectReparseTree(string root)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("插件目录含符号链接或联接。");
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false };
        var pending = new Stack<string>(); pending.Push(root);
        var count = 0;
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", options))
            {
                if (++count > 2048) throw new InvalidDataException("插件包超过 2048 个文件。");
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("插件包含符号链接或联接。");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
    }

    public static void ValidateFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c))) throw new InvalidDataException("目标名称含无效字符或长度超限。");
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9'))
            throw new InvalidDataException("目标名称为 Windows 保留名。");
    }

    public static string UniqueOutput(string source, string suffix, string extension, string? outputDirectory = null)
    {
        var directory = string.IsNullOrWhiteSpace(outputDirectory) ? Path.GetDirectoryName(source)! : Path.GetFullPath(outputDirectory);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("输出文件夹不存在。");
        var stem = Path.GetFileNameWithoutExtension(source) + suffix;
        for (var i = 0; i < 10000; i++)
        {
            var name = stem + (i == 0 ? "" : $" ({i})") + extension;
            ValidateFileName(name);
            var output = Path.Combine(directory, name);
            if (!File.Exists(output) && !Directory.Exists(output)) return output;
        }
        throw new IOException("同名输出过多，请选择其他文件夹。");
    }

    public static void AtomicJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(Wire.Serialize(value));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
