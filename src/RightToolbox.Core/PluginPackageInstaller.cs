using System.IO.Compression;
using System.Security.Cryptography;

namespace RightToolbox.Core;

public sealed record StagedPluginPackage(PluginManifest Manifest, string SourceDirectory, string? TempRoot) : IDisposable
{
    public void Dispose()
    {
        if (!string.IsNullOrEmpty(TempRoot) && Directory.Exists(TempRoot))
        {
            try { Directory.Delete(TempRoot, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

public static class PluginPackageInstaller
{
    public const long MaxPackageBytes = 200L * 1024 * 1024;
    public const int MaxPackageFiles = 2048;

    public static string ComputeSha256Hex(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static StagedPluginPackage StageFromDirectory(string sourceDirectory)
    {
        var full = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("插件目录不存在。");
        PathRules.RejectReparseTree(full);
        var manifestPath = Path.Combine(full, "plugin.json");
        if (!File.Exists(manifestPath)) throw new InvalidDataException("所选目录缺少 plugin.json。");
        if (new FileInfo(manifestPath).Length > 256 * 1024) throw new InvalidDataException("plugin.json 超过 256 KB 上限。");

        var manifest = Wire.Deserialize<PluginManifest>(File.ReadAllText(manifestPath));
        PluginCatalog.Validate(manifest, false, full);

        long total = 0;
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
        {
            if (++count > MaxPackageFiles) throw new InvalidDataException("插件包超过 2048 个文件。");
            total += new FileInfo(file).Length;
            if (total > MaxPackageBytes) throw new IOException("插件包超过 200 MB 上限。");
        }

        return new StagedPluginPackage(manifest, full, null);
    }

    public static StagedPluginPackage StageFromZip(string zipPath, string stagingParentDirectory, string? expectedSha256 = null)
    {
        var fullZip = Path.GetFullPath(zipPath);
        if (!File.Exists(fullZip)) throw new FileNotFoundException("找不到插件压缩包。", fullZip);
        if (new FileInfo(fullZip).Length > MaxPackageBytes) throw new IOException("插件压缩包超过 200 MB 上限。");

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var actual = ComputeSha256Hex(fullZip);
            if (!StringComparer.OrdinalIgnoreCase.Equals(actual, expectedSha256.Trim()))
                throw new InvalidDataException("插件包 SHA-256 校验失败，文件可能已损坏或与索引不一致。");
        }

        Directory.CreateDirectory(stagingParentDirectory);
        var extractRoot = Path.Combine(stagingParentDirectory, ".zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractRoot);
        try
        {
            using (var archive = ZipFile.OpenRead(fullZip))
            {
                if (archive.Entries.Count > MaxPackageFiles * 2)
                    throw new InvalidDataException("插件压缩包条目过多。");

                long totalBytes = 0;
                var fileCount = 0;
                var buffer = new byte[64 * 1024];

                foreach (var entry in archive.Entries)
                {
                    var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                    if (unixMode == 0xA000 || (entry.ExternalAttributes & 0x400) != 0)
                        throw new InvalidDataException("插件压缩包禁止包含符号链接或重解析点。");

                    var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                    if (string.IsNullOrWhiteSpace(relative)) continue;
                    if (relative.Contains(':')) throw new InvalidDataException("压缩包内路径包含非法盘符。");

                    var isDir = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || string.IsNullOrEmpty(entry.Name);
                    var dest = PathRules.Inside(extractRoot, relative.TrimEnd(Path.DirectorySeparatorChar));
                    if (isDir)
                    {
                        Directory.CreateDirectory(dest);
                        continue;
                    }

                    if (++fileCount > MaxPackageFiles) throw new InvalidDataException("插件包超过 2048 个文件。");
                    if (entry.Length > MaxPackageBytes || totalBytes + entry.Length > MaxPackageBytes)
                        throw new IOException("插件包解压后超过 200 MB 上限。");

                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using var srcStream = entry.Open();
                    using var dstStream = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    int read;
                    while ((read = srcStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        totalBytes += read;
                        if (totalBytes > MaxPackageBytes)
                            throw new IOException("插件包实际解压体积超过 200 MB 上限。");
                        dstStream.Write(buffer, 0, read);
                    }
                }
            }

            var packageRoot = ResolveExtractedPackageRoot(extractRoot);
            PathRules.RejectReparseTree(packageRoot);
            var manifestPath = Path.Combine(packageRoot, "plugin.json");
            if (new FileInfo(manifestPath).Length > 256 * 1024) throw new InvalidDataException("plugin.json 超过 256 KB 上限。");
            var manifest = Wire.Deserialize<PluginManifest>(File.ReadAllText(manifestPath));
            PluginCatalog.Validate(manifest, false, packageRoot);
            return new StagedPluginPackage(manifest, packageRoot, extractRoot);
        }
        catch
        {
            if (Directory.Exists(extractRoot))
            {
                try { Directory.Delete(extractRoot, true); } catch (IOException) { }
            }
            throw;
        }
    }

    public static string CommitInstall(StagedPluginPackage staged, string pluginsRoot, bool allowOverwrite = false)
    {
        var fullPluginsRoot = Path.GetFullPath(pluginsRoot);
        Directory.CreateDirectory(fullPluginsRoot);
        var target = PathRules.Inside(fullPluginsRoot, staged.Manifest.Id);
        if (Directory.Exists(target) && !allowOverwrite)
            throw new IOException("同 ID 插件已存在，请先卸载旧版或选择更新。");

        // Keep staging on the same volume as pluginsRoot so Directory.Move is atomic.
        var copyStage = Path.Combine(fullPluginsRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        var backupDir = Path.Combine(fullPluginsRoot, ".backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(copyStage);
        var movedBackup = false;
        try
        {
            PathRules.RejectReparseTree(staged.SourceDirectory);
            long total = 0;
            var count = 0;
            foreach (var file in Directory.EnumerateFiles(staged.SourceDirectory, "*", SearchOption.AllDirectories))
            {
                if (++count > MaxPackageFiles) throw new InvalidDataException("插件包超过 2048 个文件。");
                total += new FileInfo(file).Length;
                if (total > MaxPackageBytes) throw new IOException("插件包超过 200 MB 上限。");
                var dest = PathRules.Inside(copyStage, Path.GetRelativePath(staged.SourceDirectory, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, false);
            }

            PluginCatalog.Validate(staged.Manifest, false, copyStage);

            if (Directory.Exists(target))
            {
                PathRules.RejectReparseTree(target);
                Directory.Move(target, backupDir);
                movedBackup = true;
            }

            Directory.Move(copyStage, target);
            if (movedBackup && Directory.Exists(backupDir))
                Directory.Delete(backupDir, true);

            return target;
        }
        catch
        {
            if (movedBackup && !Directory.Exists(target) && Directory.Exists(backupDir))
            {
                try { Directory.Move(backupDir, target); } catch (IOException) { }
            }
            throw;
        }
        finally
        {
            if (Directory.Exists(copyStage))
            {
                try { Directory.Delete(copyStage, true); } catch (IOException) { }
            }
        }
    }

    public static void Uninstall(string pluginId, string pluginsRoot)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || pluginId.StartsWith("core.", StringComparison.Ordinal))
            throw new InvalidDataException("仅支持卸载第三方插件。");
        var target = PathRules.Inside(Path.GetFullPath(pluginsRoot), pluginId);
        if (!Directory.Exists(target)) return;
        PathRules.RejectReparseTree(target);
        Directory.Delete(target, true);
    }

    private static string ResolveExtractedPackageRoot(string extractRoot)
    {
        if (File.Exists(Path.Combine(extractRoot, "plugin.json")))
            return extractRoot;

        if (Directory.GetFiles(extractRoot).Length == 0 && Directory.GetDirectories(extractRoot) is [var singleSubdir])
        {
            if (File.Exists(Path.Combine(singleSubdir, "plugin.json")))
                return singleSubdir;
        }

        throw new InvalidDataException("插件压缩包根目录未找到 plugin.json。");
    }
}
