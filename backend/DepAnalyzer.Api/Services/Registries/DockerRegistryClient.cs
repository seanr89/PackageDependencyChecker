using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Registries;

public sealed partial class DockerRegistryClient : IRegistryClient, IDisposable
{
    private const string DockerHubApiBaseUrl = "https://hub.docker.com/v2/repositories";
    private const string McrApiBaseUrl = "https://mcr.microsoft.com/v2";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly AnalyzerOptions _options;
    private readonly SemaphoreSlim _throttle;

    public DockerRegistryClient(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<AnalyzerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);

        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _options = options.Value ?? new AnalyzerOptions();
        _throttle = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRequests));
    }

    public Ecosystem Ecosystem => Ecosystem.Docker;

    public async Task<RegistryBatchResult> LookupAsync(
        IReadOnlyCollection<RegistryLookupQuery> queries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queries);

        if (queries.Count == 0)
        {
            return new RegistryBatchResult(
                new Dictionary<string, RegistryLookupResult>(StringComparer.Ordinal),
                []);
        }

        var results = new ConcurrentDictionary<string, RegistryLookupResult>(StringComparer.Ordinal);
        var warnings = new ConcurrentBag<AnalysisWarning>();

        var tasks = queries.Select(query => LookupSingleAsync(query, results, warnings, cancellationToken));
        await Task.WhenAll(tasks).ConfigureAwait(false);

        return new RegistryBatchResult(
            new Dictionary<string, RegistryLookupResult>(results, StringComparer.Ordinal),
            warnings.ToList());
    }

    public void Dispose() => _throttle.Dispose();

    private async Task LookupSingleAsync(
        RegistryLookupQuery query,
        ConcurrentDictionary<string, RegistryLookupResult> results,
        ConcurrentBag<AnalysisWarning> warnings,
        CancellationToken cancellationToken)
    {
        var currentTag = StripDigestSuffix(query.CurrentVersion);
        var repoUrl = BuildRegistryWebUrl(query.Name);

        // Skip tag lookups for OS packages extracted from RUN (they have no registry image format)
        // or when currentVersion is a raw digest without a tag.
        if (currentTag.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            results[query.PackageKey] = new RegistryLookupResult(
                PackageKey: query.PackageKey,
                Name: query.Name,
                Ecosystem: Ecosystem.Docker,
                CurrentVersion: query.CurrentVersion,
                LatestVersion: query.CurrentVersion,
                LatestCompatibleVersion: query.CurrentVersion,
                IsRuntimeCompatible: true,
                RepositoryUrl: repoUrl,
                LookupFailed: false);
            return;
        }

        try
        {
            var tags = await FetchTagsAsync(query.Name, cancellationToken).ConfigureAwait(false);
            if (tags is null)
            {
                // Unsupported third-party registry (e.g. private registry) — preserve current version cleanly.
                results[query.PackageKey] = new RegistryLookupResult(
                    PackageKey: query.PackageKey,
                    Name: query.Name,
                    Ecosystem: Ecosystem.Docker,
                    CurrentVersion: query.CurrentVersion,
                    LatestVersion: query.CurrentVersion,
                    LatestCompatibleVersion: query.CurrentVersion,
                    IsRuntimeCompatible: true,
                    RepositoryUrl: repoUrl,
                    LookupFailed: false);
                return;
            }

            var bestTag = SelectBestUpgradeTag(currentTag, tags);
            var resolvedLatest = bestTag ?? query.CurrentVersion;

            results[query.PackageKey] = new RegistryLookupResult(
                PackageKey: query.PackageKey,
                Name: query.Name,
                Ecosystem: Ecosystem.Docker,
                CurrentVersion: query.CurrentVersion,
                LatestVersion: resolvedLatest,
                LatestCompatibleVersion: resolvedLatest,
                IsRuntimeCompatible: true,
                RepositoryUrl: repoUrl,
                LookupFailed: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            warnings.Add(new AnalysisWarning(
                Code: WarningCode.RegistryLookupFailed,
                Stage: AnalysisStage.Registries,
                Message: $"Docker tag lookup failed for '{query.Name}': {ex.Message}",
                PackageName: query.Name));

            results[query.PackageKey] = new RegistryLookupResult(
                PackageKey: query.PackageKey,
                Name: query.Name,
                Ecosystem: Ecosystem.Docker,
                CurrentVersion: query.CurrentVersion,
                LatestVersion: query.CurrentVersion,
                LatestCompatibleVersion: query.CurrentVersion,
                IsRuntimeCompatible: true,
                RepositoryUrl: repoUrl,
                LookupFailed: true);
        }
    }

    private async Task<IReadOnlyList<string>?> FetchTagsAsync(
        string imageName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"docker-tags:{imageName.ToLowerInvariant()}";
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<string>? cached))
        {
            return cached;
        }

        var (registryKind, repositoryPath) = ParseImageCoordinates(imageName);
        if (registryKind == RegistryKind.Unsupported)
        {
            return null;
        }

        await _throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(cacheKey, out cached))
            {
                return cached;
            }

            var client = _httpClientFactory.CreateClient(RegistryHttpClientNames.Docker);
            var tags = registryKind switch
            {
                RegistryKind.DockerHub => await FetchDockerHubTagsAsync(client, repositoryPath, cancellationToken).ConfigureAwait(false),
                RegistryKind.Mcr => await FetchMcrTagsAsync(client, repositoryPath, cancellationToken).ConfigureAwait(false),
                _ => null
            };

            if (tags is not null)
            {
                var ttl = TimeSpan.FromMinutes(Math.Max(1, _options.PackageCacheTtlMinutes));
                _cache.Set(cacheKey, tags, ttl);
            }

            return tags;
        }
        finally
        {
            _throttle.Release();
        }
    }

    private static async Task<IReadOnlyList<string>> FetchDockerHubTagsAsync(
        HttpClient client,
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        var url = $"{DockerHubApiBaseUrl}/{repositoryPath}/tags?page_size=100&ordering=last_updated";
        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        var tags = new List<string>();
        if (doc.RootElement.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in resultsEl.EnumerateArray())
            {
                if (item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    var tagName = nameEl.GetString();
                    if (!string.IsNullOrWhiteSpace(tagName))
                    {
                        tags.Add(tagName);
                    }
                }
            }
        }

        return tags;
    }

    private static async Task<IReadOnlyList<string>> FetchMcrTagsAsync(
        HttpClient client,
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        var url = $"{McrApiBaseUrl}/{repositoryPath}/tags/list";
        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        var tags = new List<string>();
        if (doc.RootElement.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tagsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var tagName = item.GetString();
                    if (!string.IsNullOrWhiteSpace(tagName))
                    {
                        tags.Add(tagName);
                    }
                }
            }
        }

        return tags;
    }

    internal static string? SelectBestUpgradeTag(string currentTag, IReadOnlyList<string> availableTags)
    {
        if (availableTags.Count == 0)
        {
            return null;
        }

        var currentParsed = TryParseImageTag(currentTag, out var currentInfo);
        var desiredVariant = currentParsed ? currentInfo.Variant : string.Empty;

        ParsedImageTag? best = null;
        foreach (var candidate in availableTags)
        {
            if (!TryParseImageTag(candidate, out var info))
            {
                continue;
            }

            if (info.IsPrerelease)
            {
                continue;
            }

            if (currentParsed && !string.Equals(info.Variant, desiredVariant, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!currentParsed && !string.IsNullOrEmpty(info.Variant))
            {
                continue;
            }

            if (best is null || info.CompareVersionTo(best.Value) > 0)
            {
                best = info;
            }
        }

        if (best is null)
        {
            return null;
        }

        if (currentParsed && best.Value.CompareVersionTo(currentInfo) <= 0)
        {
            return currentTag;
        }

        return best.Value.OriginalTag;
    }

    internal static (RegistryKind Kind, string RepositoryPath) ParseImageCoordinates(string imageName)
    {
        var trimmed = imageName.Trim();
        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return (RegistryKind.Unsupported, string.Empty);
        }

        // Check if first segment is a registry hostname (contains '.' or ':' or is 'localhost')
        var first = segments[0];
        var hasRegistryHost = first.Contains('.') || first.Contains(':') ||
                              string.Equals(first, "localhost", StringComparison.OrdinalIgnoreCase);

        if (!hasRegistryHost)
        {
            if (segments.Length == 1)
            {
                return (RegistryKind.DockerHub, $"library/{segments[0]}");
            }

            return (RegistryKind.DockerHub, string.Join('/', segments));
        }

        var host = first.ToLowerInvariant();
        var rest = string.Join('/', segments.Skip(1));
        if (string.IsNullOrEmpty(rest))
        {
            return (RegistryKind.Unsupported, string.Empty);
        }

        if (host is "docker.io" or "registry-1.docker.io" or "index.docker.io")
        {
            return segments.Length == 2
                ? (RegistryKind.DockerHub, $"library/{rest}")
                : (RegistryKind.DockerHub, rest);
        }

        if (host == "mcr.microsoft.com")
        {
            return (RegistryKind.Mcr, rest);
        }

        return (RegistryKind.Unsupported, string.Empty);
    }

    internal static string? BuildRegistryWebUrl(string imageName)
    {
        var (kind, repoPath) = ParseImageCoordinates(imageName);
        if (kind == RegistryKind.DockerHub)
        {
            if (repoPath.StartsWith("library/", StringComparison.OrdinalIgnoreCase))
            {
                return $"https://hub.docker.com/_/{repoPath["library/".Length..]}";
            }

            return $"https://hub.docker.com/r/{repoPath}";
        }

        if (kind == RegistryKind.Mcr)
        {
            return $"https://mcr.microsoft.com/en-us/artifact/mar/{repoPath}/tags";
        }

        return null;
    }

    private static string StripDigestSuffix(string version)
    {
        var atIdx = version.IndexOf('@');
        return atIdx > 0 ? version[..atIdx] : version;
    }

    private static bool TryParseImageTag(string tag, out ParsedImageTag parsed)
    {
        parsed = default;
        var match = ImageTagRegex().Match(tag.Trim());
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["major"].Value, out var major))
        {
            return false;
        }

        var minor = match.Groups["minor"].Success && int.TryParse(match.Groups["minor"].Value, out var m) ? m : 0;
        var patch = match.Groups["patch"].Success && int.TryParse(match.Groups["patch"].Value, out var p) ? p : 0;
        var variant = match.Groups["variant"].Success ? match.Groups["variant"].Value : string.Empty;

        var isPrerelease = variant.Contains("alpha", StringComparison.OrdinalIgnoreCase)
                           || variant.Contains("beta", StringComparison.OrdinalIgnoreCase)
                           || variant.Contains("rc", StringComparison.OrdinalIgnoreCase)
                           || variant.Contains("preview", StringComparison.OrdinalIgnoreCase)
                           || variant.Contains("nightly", StringComparison.OrdinalIgnoreCase);

        parsed = new ParsedImageTag(tag.Trim(), major, minor, patch, variant, isPrerelease);
        return true;
    }

    [GeneratedRegex(@"^v?(?<major>\d+)(?:\.(?<minor>\d+))?(?:\.(?<patch>\d+))?(?:-(?<variant>[A-Za-z0-9._-]+))?$", RegexOptions.CultureInvariant)]
    private static partial Regex ImageTagRegex();

    internal enum RegistryKind
    {
        DockerHub,
        Mcr,
        Unsupported
    }

    private readonly record struct ParsedImageTag(
        string OriginalTag,
        int Major,
        int Minor,
        int Patch,
        string Variant,
        bool IsPrerelease)
    {
        public int CompareVersionTo(ParsedImageTag other)
        {
            var cmp = Major.CompareTo(other.Major);
            if (cmp != 0) return cmp;

            cmp = Minor.CompareTo(other.Minor);
            if (cmp != 0) return cmp;

            return Patch.CompareTo(other.Patch);
        }
    }
}
