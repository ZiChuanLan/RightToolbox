using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RightToolbox.Core;

public sealed record MarketRegistry
{
    public int Version { get; init; } = 1;
    public string Repository { get; init; } = "";
    public string? DistBaseUrl { get; init; }
    public MarketRegistryEntry[] Plugins { get; init; } = [];
}

public sealed record MarketRegistryEntry
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "";
    public string License { get; init; } = "MIT";
    public string Group { get; init; } = "扩展";
    public string Icon { get; init; } = "";
    public string Language { get; init; } = "";
    public string Package { get; init; } = "";
    public string[] Permissions { get; init; } = [];
    public string[] Tags { get; init; } = [];
    public Dictionary<string, string> Summary { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public string LocalizedSummary =>
        Summary.TryGetValue("zh", out var zh) && !string.IsNullOrWhiteSpace(zh) ? zh :
        Summary.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en) ? en : "";
}

public sealed record MarketDistIndex
{
    public int Version { get; init; } = 1;
    public Dictionary<string, MarketDistPackage> Packages { get; init; } = new(StringComparer.Ordinal);
}

public sealed record MarketDistPackage
{
    public string Latest { get; init; } = "";
    public string Readme { get; init; } = "";
    public Dictionary<string, MarketDistVersion> Versions { get; init; } = new(StringComparer.Ordinal);
}

public sealed record MarketDistVersion
{
    public string File { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }
    public string Time { get; init; } = "";
    public PluginManifest? Manifest { get; init; }
}

public enum MarketPluginStatus
{
    NotInstalled,
    Installed,
    UpdateAvailable,
    Unavailable
}

public sealed record MarketCatalogItem(
    MarketRegistryEntry Entry,
    string LatestVersion,
    string InstalledVersion,
    MarketPluginStatus Status,
    string ArchiveSource,
    string ExpectedSha256,
    long ArchiveSize,
    bool IsLocalSource,
    string Readme);

public sealed record MarketCatalog(
    string Source,
    string RepositoryUrl,
    bool IsLocal,
    MarketCatalogItem[] Items);

public sealed record MarketEndpoints(
    string NormalizedSource,
    bool IsLocal,
    string RegistryLocation,
    string DistIndexLocation,
    string DistBaseLocation);

public static class PluginMarketClient
{
    public const string DefaultRepositoryUrl = "https://github.com/ZiChuanLan/righttoolbox-plugins";

    private static readonly JsonSerializerOptions MarketJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        MaxDepth = 32
    };

    public static string ResolveDefaultSource(params string[] localCandidateDirectories)
    {
        var env = Environment.GetEnvironmentVariable("RIGHTTOOLBOX_PLUGIN_REPO");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        foreach (var candidate in localCandidateDirectories)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var full = Path.GetFullPath(candidate);
            if (File.Exists(Path.Combine(full, "registry.json")))
                return full;
        }

        return DefaultRepositoryUrl;
    }

    public static MarketEndpoints ResolveEndpoints(string rawSource)
    {
        var source = string.IsNullOrWhiteSpace(rawSource) ? DefaultRepositoryUrl : rawSource.Trim();

        // Support local directory or local registry.json path
        if (File.Exists(source))
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(source))!;
            var (distIndex, distBase) = ResolveLocalDist(root);
            return new MarketEndpoints(root, true, Path.GetFullPath(source), distIndex, distBase);
        }

        if (Directory.Exists(source))
        {
            var root = Path.GetFullPath(source);
            var registryPath = Path.Combine(root, "registry.json");
            var (distIndex, distBase) = ResolveLocalDist(root);
            return new MarketEndpoints(root, true, registryPath, distIndex, distBase);
        }

        // GitHub owner/repo shorthand
        if (!source.Contains("://", StringComparison.Ordinal) &&
            source.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var shortOwner, var shortRepo])
        {
            source = $"https://github.com/{shortOwner}/{shortRepo}";
        }

        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri))
            throw new InvalidDataException("无效的插件仓库地址或本地路径。");

        if (uri.Scheme == Uri.UriSchemeFile)
        {
            var localPath = uri.LocalPath;
            return ResolveEndpoints(localPath);
        }

        if (!IsAllowedHttpUri(uri))
            throw new InvalidDataException("远程插件仓库仅支持 HTTPS（本地回环调试除外）。");

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                var owner = segments[0];
                var repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? segments[1][..^4] : segments[1];
                var rawMain = $"https://raw.githubusercontent.com/{owner}/{repo}/main/registry.json";
                var rawDistBase = $"https://raw.githubusercontent.com/{owner}/{repo}/dist/";
                return new MarketEndpoints(source, false, rawMain, rawDistBase + "index.json", rawDistBase);
            }
        }

        if (uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                var owner = segments[0];
                var repo = segments[1];
                var regUrl = uri.AbsolutePath.EndsWith("registry.json", StringComparison.OrdinalIgnoreCase)
                    ? uri.ToString()
                    : $"https://raw.githubusercontent.com/{owner}/{repo}/main/registry.json";
                var rawDistBase = $"https://raw.githubusercontent.com/{owner}/{repo}/dist/";
                return new MarketEndpoints(source, false, regUrl, rawDistBase + "index.json", rawDistBase);
            }
        }

        // Generic HTTPS registry base or direct registry.json URL
        var registryUrl = uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? uri.ToString()
            : new Uri(EnsureTrailingSlash(uri), "registry.json").ToString();
        var baseUri = new Uri(registryUrl);
        var parentUri = new Uri(baseUri, ".");
        var distUri = new Uri(parentUri, "dist/index.json").ToString();
        var distRootUri = new Uri(parentUri, "dist/").ToString();
        return new MarketEndpoints(source, false, registryUrl, distUri, distRootUri);
    }

    public static async Task<MarketCatalog> FetchAsync(string source, IReadOnlyList<InstalledPlugin> installed, CancellationToken cancellation = default)
    {
        var endpoints = ResolveEndpoints(source);
        string registryJson;
        string? distJson = null;

        if (endpoints.IsLocal)
        {
            if (!File.Exists(endpoints.RegistryLocation))
                throw new FileNotFoundException("本地插件仓库缺少 registry.json。", endpoints.RegistryLocation);
            registryJson = await File.ReadAllTextAsync(endpoints.RegistryLocation, cancellation);
            if (File.Exists(endpoints.DistIndexLocation))
                distJson = await File.ReadAllTextAsync(endpoints.DistIndexLocation, cancellation);
        }
        else
        {
            using var client = CreateHttpClient(TimeSpan.FromSeconds(15));
            registryJson = await ReadLimitedStringAsync(client, endpoints.RegistryLocation, 4 * 1024 * 1024, cancellation);
            var parsedForBase = JsonSerializer.Deserialize<MarketRegistry>(registryJson, MarketJson) ?? new();
            Uri? customDistUri = null;
            if (!string.IsNullOrWhiteSpace(parsedForBase.DistBaseUrl))
            {
                if (!Uri.TryCreate(parsedForBase.DistBaseUrl, UriKind.Absolute, out customDistUri) || !IsAllowedHttpUri(customDistUri))
                    throw new InvalidDataException("registry.json 中的 distBaseUrl 必须为有效的 HTTPS 地址。");
                customDistUri = EnsureTrailingSlash(customDistUri);
            }
            var distIndexUrl = customDistUri == null
                ? endpoints.DistIndexLocation
                : new Uri(customDistUri, "index.json").ToString();
            try
            {
                distJson = await ReadLimitedStringAsync(client, distIndexUrl, 8 * 1024 * 1024, cancellation);
                if (customDistUri != null)
                {
                    endpoints = endpoints with
                    {
                        DistIndexLocation = distIndexUrl,
                        DistBaseLocation = customDistUri.ToString()
                    };
                }
            }
            catch (HttpRequestException)
            {
                distJson = null;
            }
        }

        var registry = JsonSerializer.Deserialize<MarketRegistry>(registryJson, MarketJson)
            ?? throw new InvalidDataException("registry.json 格式无效。");
        if (registry.Version != 1)
            throw new InvalidDataException($"不支持的插件市场格式版本：{registry.Version}。");

        var dist = string.IsNullOrWhiteSpace(distJson)
            ? new MarketDistIndex()
            : JsonSerializer.Deserialize<MarketDistIndex>(distJson, MarketJson) ?? new MarketDistIndex();

        var installedById = installed.ToDictionary(p => p.Manifest.Id, StringComparer.Ordinal);
        var items = new List<MarketCatalogItem>();

        foreach (var entry in registry.Plugins)
        {
            if (string.IsNullOrWhiteSpace(entry.Id) || entry.Id.StartsWith("core.", StringComparison.Ordinal))
                continue;

            installedById.TryGetValue(entry.Id, out var current);
            var installedVersion = current?.Manifest.Version ?? "";

            MarketDistPackage? distPkg = null;
            MarketDistVersion? latestInfo = null;
            if (dist.Packages.TryGetValue(entry.Id, out distPkg) &&
                !string.IsNullOrWhiteSpace(distPkg.Latest) &&
                distPkg.Versions.TryGetValue(distPkg.Latest, out latestInfo))
            {
                // resolved
            }

            var latestVersion = distPkg?.Latest ?? "";
            var status = latestInfo == null || string.IsNullOrWhiteSpace(latestInfo.File) || string.IsNullOrWhiteSpace(latestInfo.Sha256)
                ? (current != null ? MarketPluginStatus.Installed : MarketPluginStatus.Unavailable)
                : current == null
                    ? MarketPluginStatus.NotInstalled
                    : CompareVersions(installedVersion, latestVersion) < 0
                        ? MarketPluginStatus.UpdateAvailable
                        : MarketPluginStatus.Installed;

            var archiveSource = "";
            if (latestInfo != null && !string.IsNullOrWhiteSpace(latestInfo.File))
            {
                archiveSource = endpoints.IsLocal
                    ? PathRules.Inside(endpoints.DistBaseLocation, latestInfo.File.Replace('/', Path.DirectorySeparatorChar))
                    : new Uri(EnsureTrailingSlash(new Uri(endpoints.DistBaseLocation)), latestInfo.File).ToString();
            }

            items.Add(new MarketCatalogItem(
                Entry: entry,
                LatestVersion: latestVersion,
                InstalledVersion: installedVersion,
                Status: status,
                ArchiveSource: archiveSource,
                ExpectedSha256: latestInfo?.Sha256 ?? "",
                ArchiveSize: latestInfo?.Size ?? 0,
                IsLocalSource: endpoints.IsLocal,
                Readme: distPkg?.Readme ?? ""));
        }

        return new MarketCatalog(
            endpoints.NormalizedSource,
            string.IsNullOrWhiteSpace(registry.Repository) ? endpoints.NormalizedSource : registry.Repository,
            endpoints.IsLocal,
            items.ToArray());
    }

    public static async Task<StagedPluginPackage> DownloadAndStageAsync(
        MarketCatalogItem item,
        string stagingParentDirectory,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(item.ArchiveSource))
            throw new InvalidDataException("该插件尚未构建发布包（dist/index.json 中无可用版本）。");
        if (string.IsNullOrWhiteSpace(item.ExpectedSha256) || item.ExpectedSha256.Length != 64)
            throw new InvalidDataException("插件索引缺少有效的 SHA-256 校验值，已拒绝安装。");

        if (item.IsLocalSource)
            return PluginPackageInstaller.StageFromZip(item.ArchiveSource, stagingParentDirectory, item.ExpectedSha256);

        if (!Uri.TryCreate(item.ArchiveSource, UriKind.Absolute, out var uri) || !IsAllowedHttpUri(uri))
            throw new InvalidDataException("插件下载地址必须为 HTTPS。");

        Directory.CreateDirectory(stagingParentDirectory);
        var tempZip = Path.Combine(stagingParentDirectory, ".dl-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            using var client = CreateHttpClient(TimeSpan.FromMinutes(3));
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellation);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > PluginPackageInstaller.MaxPackageBytes)
                throw new IOException("插件包超过 200 MB 上限。");

            await using (var remote = await response.Content.ReadAsStreamAsync(cancellation))
            await using (var local = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[64 * 1024];
                long total = 0;
                int read;
                while ((read = await remote.ReadAsync(buffer, cancellation)) > 0)
                {
                    total += read;
                    if (total > PluginPackageInstaller.MaxPackageBytes)
                        throw new IOException("下载的插件包超过 200 MB 上限。");
                    await local.WriteAsync(buffer.AsMemory(0, read), cancellation);
                }
            }

            return PluginPackageInstaller.StageFromZip(tempZip, stagingParentDirectory, item.ExpectedSha256);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch (IOException) { }
            }
        }
    }

    public static int CompareVersions(string left, string right)
    {
        static (int[] Numbers, string Pre) Parse(string value)
        {
            var dash = value.IndexOf('-');
            var core = dash >= 0 ? value[..dash] : value;
            var pre = dash >= 0 ? value[(dash + 1)..] : "";
            var nums = core.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
            return (nums, pre);
        }

        var (aNums, aPre) = Parse(left);
        var (bNums, bPre) = Parse(right);
        var len = Math.Max(aNums.Length, bNums.Length);
        for (var i = 0; i < len; i++)
        {
            var av = i < aNums.Length ? aNums[i] : 0;
            var bv = i < bNums.Length ? bNums[i] : 0;
            if (av != bv) return av.CompareTo(bv);
        }

        if (string.IsNullOrEmpty(aPre) && string.IsNullOrEmpty(bPre)) return 0;
        if (string.IsNullOrEmpty(aPre)) return 1;
        if (string.IsNullOrEmpty(bPre)) return -1;
        return StringComparer.OrdinalIgnoreCase.Compare(aPre, bPre);
    }

    private static (string DistIndex, string DistBase) ResolveLocalDist(string root)
    {
        var candidates = new[]
        {
            Path.Combine(root, "dist"),
            Path.Combine(root, "artifacts", "dist"),
            root
        };
        foreach (var dir in candidates)
        {
            var index = Path.Combine(dir, "index.json");
            if (File.Exists(index)) return (index, dir);
        }
        return (Path.Combine(root, "dist", "index.json"), Path.Combine(root, "dist"));
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout) =>
        new(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 }) { Timeout = timeout };

    private static async Task<string> ReadLimitedStringAsync(HttpClient client, string url, int maxBytes, CancellationToken cancellation)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new IOException("插件市场索引文件过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellation)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new IOException("插件市场索引文件超过大小限制。");
            ms.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static Uri EnsureTrailingSlash(Uri uri) =>
        uri.ToString().EndsWith('/') ? uri : new Uri(uri.ToString() + "/");

    private static bool IsAllowedHttpUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
}
