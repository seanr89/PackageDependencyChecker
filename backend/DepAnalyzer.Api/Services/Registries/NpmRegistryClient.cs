using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Registries;

public sealed class NpmRegistryClient : IRegistryClient
{
    private const string RegistryBaseUrl = "https://registry.npmjs.org/";
    private const string AbbreviatedAcceptHeader = "application/vnd.npm.install-v1+json";
    private const string FullAcceptHeader = "application/json";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly AnalyzerOptions _options;
    private readonly SemaphoreSlim _semaphore;

    public NpmRegistryClient(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<AnalyzerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);

        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _options = options.Value;
        _semaphore = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRequests));
    }

    public Ecosystem Ecosystem => Ecosystem.Npm;

    public async Task<RegistryBatchResult> LookupAsync(
        IReadOnlyCollection<RegistryLookupQuery> queries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queries);

        if (queries.Count == 0)
        {
            return new RegistryBatchResult(
                new Dictionary<string, RegistryLookupResult>(),
                []);
        }

        var results = new ConcurrentDictionary<string, RegistryLookupResult>(StringComparer.Ordinal);
        var warnings = new ConcurrentBag<AnalysisWarning>();

        var groups = queries
            .GroupBy(q => q.Name.ToLowerInvariant(), StringComparer.Ordinal)
            .ToList();

        var tasks = groups.Select(async group =>
        {
            var representative = group.First();
            NpmCachedPackage? cached = null;
            string? failureMessage = null;

            try
            {
                cached = await GetOrFetchPackageAsync(representative.Name, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                failureMessage = $"Failed to look up npm package '{representative.Name}': {ex.Message}";
            }

            if (cached is null)
            {
                var message = failureMessage ?? $"Failed to look up npm package '{representative.Name}'.";
                warnings.Add(new AnalysisWarning(
                    WarningCode.RegistryLookupFailed,
                    AnalysisStage.Registries,
                    message,
                    representative.Name));

                foreach (var query in group)
                {
                    results[query.PackageKey] = CreateFallbackResult(query);
                }

                return;
            }

            foreach (var query in group)
            {
                results[query.PackageKey] = EvaluateQuery(query, cached);
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        return new RegistryBatchResult(
            new Dictionary<string, RegistryLookupResult>(results, StringComparer.Ordinal),
            warnings.ToList());
    }

    private async Task<NpmCachedPackage> GetOrFetchPackageAsync(
        string packageName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"registry:npm:{packageName.ToLowerInvariant()}";
        if (_cache.TryGetValue(cacheKey, out NpmCachedPackage? existing) && existing is not null)
        {
            return existing;
        }

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(cacheKey, out existing) && existing is not null)
            {
                return existing;
            }

            var fetched = await FetchPackageMetadataAsync(packageName, cancellationToken)
                .ConfigureAwait(false);

            if (_options.PackageCacheTtlMinutes > 0)
            {
                _cache.Set(
                    cacheKey,
                    fetched,
                    new MemoryCacheEntryOptions
                    {
                        AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(_options.PackageCacheTtlMinutes)
                    });
            }

            return fetched;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<NpmCachedPackage> FetchPackageMetadataAsync(
        string packageName,
        CancellationToken cancellationToken)
    {
        var encodedName = Uri.EscapeDataString(packageName);
        var url = $"{RegistryBaseUrl}{encodedName}";
        var client = _httpClientFactory.CreateClient(RegistryHttpClientNames.Npm);

        var abbreviatedJson = await SendGetAsync(client, url, AbbreviatedAcceptHeader, cancellationToken)
            .ConfigureAwait(false);

        var parsed = ParseNpmMetadata(abbreviatedJson);

        if (string.IsNullOrWhiteSpace(parsed.RepositoryUrl))
        {
            try
            {
                var fullJson = await SendGetAsync(client, url, FullAcceptHeader, cancellationToken)
                    .ConfigureAwait(false);

                var fullParsed = ParseNpmMetadata(fullJson);
                parsed = MergeMetadata(parsed, fullParsed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                // Preserve valid abbreviated metadata when the optional full-metadata fallback fails.
            }
        }

        return parsed;
    }

    private static async Task<string> SendGetAsync(
        HttpClient client,
        string url,
        string acceptHeader,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptHeader));

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NpmCachedPackage ParseNpmMetadata(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string? distTagLatest = null;
        if (root.TryGetProperty("dist-tags", out var distTags) &&
            distTags.ValueKind == JsonValueKind.Object &&
            distTags.TryGetProperty("latest", out var latestEl) &&
            latestEl.ValueKind == JsonValueKind.String)
        {
            distTagLatest = latestEl.GetString();
        }

        var versions = new List<NpmVersionMetadata>();
        if (root.TryGetProperty("versions", out var versionsEl) &&
            versionsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in versionsEl.EnumerateObject())
            {
                if (!RegistrySemVer.TryParse(prop.Name, out var semVer))
                {
                    continue;
                }

                string? enginesNode = null;
                string? deprecated = null;
                IReadOnlyDictionary<string, string>? dependencies = null;
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (prop.Value.TryGetProperty("engines", out var enginesEl) &&
                        enginesEl.ValueKind == JsonValueKind.Object &&
                        enginesEl.TryGetProperty("node", out var nodeEl) &&
                        nodeEl.ValueKind == JsonValueKind.String)
                    {
                        enginesNode = nodeEl.GetString();
                    }

                    if (prop.Value.TryGetProperty("deprecated", out var deprecatedEl) &&
                        deprecatedEl.ValueKind == JsonValueKind.String)
                    {
                        var depText = deprecatedEl.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(depText))
                        {
                            deprecated = depText;
                        }
                    }

                    dependencies = ExtractVersionDependencies(prop.Value);
                }

                versions.Add(new NpmVersionMetadata(semVer, enginesNode, deprecated, dependencies));
            }
        }

        DateTimeOffset? modifiedAtUtc = null;
        if (root.TryGetProperty("modified", out var modifiedEl) &&
            modifiedEl.ValueKind == JsonValueKind.String &&
            TryParseUtcTimestamp(modifiedEl.GetString(), out var parsedModified))
        {
            modifiedAtUtc = parsedModified;
        }

        Dictionary<string, DateTimeOffset>? versionPublishTimes = null;
        if (root.TryGetProperty("time", out var timeEl) &&
            timeEl.ValueKind == JsonValueKind.Object)
        {
            versionPublishTimes = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var timeProp in timeEl.EnumerateObject())
            {
                if (timeProp.Value.ValueKind != JsonValueKind.String ||
                    !TryParseUtcTimestamp(timeProp.Value.GetString(), out var parsedTime))
                {
                    continue;
                }

                if (string.Equals(timeProp.Name, "modified", StringComparison.OrdinalIgnoreCase))
                {
                    modifiedAtUtc ??= parsedTime;
                    continue;
                }

                if (string.Equals(timeProp.Name, "created", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                versionPublishTimes[timeProp.Name] = parsedTime;
            }
        }

        var repositoryUrl = ExtractRepositoryUrlFromRoot(root, distTagLatest);

        return new NpmCachedPackage(distTagLatest, versions, repositoryUrl, modifiedAtUtc, versionPublishTimes);
    }

    private static NpmCachedPackage MergeMetadata(NpmCachedPackage abbreviated, NpmCachedPackage full)
    {
        var repositoryUrl = !string.IsNullOrWhiteSpace(abbreviated.RepositoryUrl)
            ? abbreviated.RepositoryUrl
            : full.RepositoryUrl;

        var modifiedAtUtc = full.ModifiedAtUtc ?? abbreviated.ModifiedAtUtc;

        IReadOnlyDictionary<string, DateTimeOffset>? versionPublishTimes = full.VersionPublishTimes is { Count: > 0 }
            ? full.VersionPublishTimes
            : abbreviated.VersionPublishTimes;

        var fullDeprecatedByVersion = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fullDependenciesByVersion = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in full.Versions)
        {
            if (!string.IsNullOrWhiteSpace(v.Deprecated))
            {
                fullDeprecatedByVersion[v.Version.OriginalString] = v.Deprecated;
            }

            if (v.Dependencies is not null)
            {
                fullDependenciesByVersion[v.Version.OriginalString] = v.Dependencies;
            }
        }

        var mergedVersions = abbreviated.Versions;
        if (fullDeprecatedByVersion.Count > 0 || fullDependenciesByVersion.Count > 0)
        {
            mergedVersions = abbreviated.Versions
                .Select(v =>
                {
                    var nextDep = string.IsNullOrWhiteSpace(v.Deprecated) &&
                                  fullDeprecatedByVersion.TryGetValue(v.Version.OriginalString, out var fullDep)
                        ? fullDep
                        : v.Deprecated;
                    var nextDeps = v.Dependencies is null &&
                                   fullDependenciesByVersion.TryGetValue(v.Version.OriginalString, out var fullDeps)
                        ? fullDeps
                        : v.Dependencies;
                    return ReferenceEquals(nextDep, v.Deprecated) && ReferenceEquals(nextDeps, v.Dependencies)
                        ? v
                        : v with { Deprecated = nextDep, Dependencies = nextDeps };
                })
                .ToList();
        }

        return new NpmCachedPackage(
            abbreviated.DistTagLatest ?? full.DistTagLatest,
            mergedVersions,
            repositoryUrl,
            modifiedAtUtc,
            versionPublishTimes);
    }

    private static bool TryParseUtcTimestamp(string? raw, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return DateTimeOffset.TryParse(
            raw.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }

    private static string? ExtractRepositoryUrlFromRoot(JsonElement root, string? preferredVersion)
    {
        var topLevel = ReadRepositoryProperty(root);
        if (!string.IsNullOrWhiteSpace(topLevel))
        {
            return topLevel;
        }

        if (!string.IsNullOrWhiteSpace(preferredVersion) &&
            root.TryGetProperty("versions", out var versionsEl) &&
            versionsEl.ValueKind == JsonValueKind.Object &&
            versionsEl.TryGetProperty(preferredVersion, out var versionEl) &&
            versionEl.ValueKind == JsonValueKind.Object)
        {
            return ReadRepositoryProperty(versionEl);
        }

        return null;
    }

    private static string? ReadRepositoryProperty(JsonElement obj)
    {
        if (!obj.TryGetProperty("repository", out var repoEl))
        {
            return null;
        }

        string? rawUrl = repoEl.ValueKind switch
        {
            JsonValueKind.String => repoEl.GetString(),
            JsonValueKind.Object when repoEl.TryGetProperty("url", out var urlEl) &&
                                      urlEl.ValueKind == JsonValueKind.String => urlEl.GetString(),
            _ => null
        };

        return RegistryUrlNormalizer.NormalizeRepositoryUrl(rawUrl);
    }

    private static RegistryLookupResult EvaluateQuery(RegistryLookupQuery query, NpmCachedPackage package)
    {
        var hasCurrentSemVer = RegistrySemVer.TryParse(query.CurrentVersion, out var currentSemVer);
        var currentIsPrerelease = hasCurrentSemVer && currentSemVer.IsPrerelease;

        var candidates = package.Versions
            .Where(v => currentIsPrerelease || !v.Version.IsPrerelease)
            .OrderBy(v => v.Version)
            .ToList();

        var latestVersionMeta = SelectLatestVersion(package, candidates, currentIsPrerelease);
        var latestVersion = latestVersionMeta?.Version.OriginalString
            ?? package.DistTagLatest
            ?? query.CurrentVersion;

        var currentVersionMeta = package.Versions.FirstOrDefault(v =>
            string.Equals(v.Version.OriginalString, query.CurrentVersion, StringComparison.OrdinalIgnoreCase) ||
            (hasCurrentSemVer && v.Version.CompareTo(currentSemVer) == 0));

        var deprecationMessage = !string.IsNullOrWhiteSpace(latestVersionMeta?.Deprecated)
            ? latestVersionMeta.Deprecated
            : !string.IsNullOrWhiteSpace(currentVersionMeta?.Deprecated)
                ? currentVersionMeta.Deprecated
                : null;
        var isDeprecated = !string.IsNullOrWhiteSpace(deprecationMessage);

        DateTimeOffset? publishedAtUtc = null;
        if (package.VersionPublishTimes is not null &&
            package.VersionPublishTimes.TryGetValue(latestVersion, out var exactPublished))
        {
            publishedAtUtc = exactPublished;
        }
        else if (package.ModifiedAtUtc.HasValue)
        {
            publishedAtUtc = package.ModifiedAtUtc;
        }

        var releaseNotesUrl = RegistryUrlNormalizer.DeriveReleaseNotesUrl(package.RepositoryUrl);

        var targetNodeVersion = NodeVersionRangeEvaluator.ExtractTargetNodeVersion(query.TargetRuntime);
        if (targetNodeVersion is null)
        {
            return new RegistryLookupResult(
                PackageKey: query.PackageKey,
                Name: query.Name,
                Ecosystem: Ecosystem.Npm,
                CurrentVersion: query.CurrentVersion,
                LatestVersion: latestVersion,
                LatestCompatibleVersion: latestVersion,
                IsRuntimeCompatible: true,
                RepositoryUrl: package.RepositoryUrl,
                ReleaseNotesUrl: releaseNotesUrl,
                IsDeprecated: isDeprecated,
                DeprecationMessage: deprecationMessage,
                PublishedAtUtc: publishedAtUtc,
                TargetVersionDependencies: latestVersionMeta?.Dependencies);
        }

        var latestCompatible = latestVersionMeta is null
            || NodeVersionRangeEvaluator.IsSatisfiedBy(latestVersionMeta.EnginesNode, targetNodeVersion.Value);

        if (latestCompatible)
        {
            return new RegistryLookupResult(
                PackageKey: query.PackageKey,
                Name: query.Name,
                Ecosystem: Ecosystem.Npm,
                CurrentVersion: query.CurrentVersion,
                LatestVersion: latestVersion,
                LatestCompatibleVersion: latestVersion,
                IsRuntimeCompatible: true,
                RepositoryUrl: package.RepositoryUrl,
                ReleaseNotesUrl: releaseNotesUrl,
                IsDeprecated: isDeprecated,
                DeprecationMessage: deprecationMessage,
                PublishedAtUtc: publishedAtUtc,
                TargetVersionDependencies: latestVersionMeta?.Dependencies);
        }

        var latestParsed = latestVersionMeta?.Version;
        var highestCompatible = candidates
            .Where(v => latestParsed is null || v.Version.CompareTo(latestParsed.Value) <= 0)
            .LastOrDefault(v => NodeVersionRangeEvaluator.IsSatisfiedBy(v.EnginesNode, targetNodeVersion.Value));

        var targetMeta = highestCompatible ?? latestVersionMeta;

        return new RegistryLookupResult(
            PackageKey: query.PackageKey,
            Name: query.Name,
            Ecosystem: Ecosystem.Npm,
            CurrentVersion: query.CurrentVersion,
            LatestVersion: latestVersion,
            LatestCompatibleVersion: highestCompatible?.Version.OriginalString,
            IsRuntimeCompatible: false,
            RepositoryUrl: package.RepositoryUrl,
            ReleaseNotesUrl: releaseNotesUrl,
            IsDeprecated: isDeprecated,
            DeprecationMessage: deprecationMessage,
            PublishedAtUtc: publishedAtUtc,
            TargetVersionDependencies: targetMeta?.Dependencies);
    }

    private static NpmVersionMetadata? SelectLatestVersion(
        NpmCachedPackage package,
        IReadOnlyList<NpmVersionMetadata> candidates,
        bool currentIsPrerelease)
    {
        NpmVersionMetadata? distTagMeta = null;
        if (!string.IsNullOrWhiteSpace(package.DistTagLatest) &&
            RegistrySemVer.TryParse(package.DistTagLatest, out var distTagSemVer) &&
            (currentIsPrerelease || !distTagSemVer.IsPrerelease))
        {
            distTagMeta = package.Versions.FirstOrDefault(v => v.Version.CompareTo(distTagSemVer) == 0)
                ?? new NpmVersionMetadata(distTagSemVer, null);
        }

        var highestCandidate = candidates.Count > 0 ? candidates[^1] : null;

        if (!currentIsPrerelease)
        {
            return distTagMeta ?? highestCandidate;
        }

        if (distTagMeta is null)
        {
            return highestCandidate;
        }

        if (highestCandidate is null)
        {
            return distTagMeta;
        }

        return highestCandidate.Version.CompareTo(distTagMeta.Version) >= 0
            ? highestCandidate
            : distTagMeta;
    }

    private static RegistryLookupResult CreateFallbackResult(RegistryLookupQuery query) =>
        new(
            PackageKey: query.PackageKey,
            Name: query.Name,
            Ecosystem: Ecosystem.Npm,
            CurrentVersion: query.CurrentVersion,
            LatestVersion: query.CurrentVersion,
            LatestCompatibleVersion: query.CurrentVersion,
            IsRuntimeCompatible: true,
            LookupFailed: true);

    private static IReadOnlyDictionary<string, string>? ExtractVersionDependencies(JsonElement versionObj)
    {
        var hasDeps = versionObj.TryGetProperty("dependencies", out var depsEl) &&
                      depsEl.ValueKind == JsonValueKind.Object;
        var hasOptionalDeps = versionObj.TryGetProperty("optionalDependencies", out var optDepsEl) &&
                              optDepsEl.ValueKind == JsonValueKind.Object;

        if (!hasDeps && !hasOptionalDeps)
        {
            var isCompleteEntry = versionObj.TryGetProperty("name", out _) ||
                                  versionObj.TryGetProperty("version", out _) ||
                                  versionObj.TryGetProperty("dist", out _);
            return isCompleteEntry
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (hasOptionalDeps)
        {
            foreach (var dep in optDepsEl.EnumerateObject())
            {
                if (!string.IsNullOrWhiteSpace(dep.Name) && dep.Value.ValueKind == JsonValueKind.String)
                {
                    var range = dep.Value.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(range))
                    {
                        result[dep.Name.Trim()] = range;
                    }
                }
            }
        }

        if (hasDeps)
        {
            foreach (var dep in depsEl.EnumerateObject())
            {
                if (!string.IsNullOrWhiteSpace(dep.Name) && dep.Value.ValueKind == JsonValueKind.String)
                {
                    var range = dep.Value.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(range))
                    {
                        result[dep.Name.Trim()] = range;
                    }
                }
            }
        }

        return result;
    }

    private sealed record NpmVersionMetadata(
        RegistrySemVer Version,
        string? EnginesNode,
        string? Deprecated = null,
        IReadOnlyDictionary<string, string>? Dependencies = null);

    private sealed record NpmCachedPackage(
        string? DistTagLatest,
        IReadOnlyList<NpmVersionMetadata> Versions,
        string? RepositoryUrl,
        DateTimeOffset? ModifiedAtUtc = null,
        IReadOnlyDictionary<string, DateTimeOffset>? VersionPublishTimes = null);
}

internal readonly struct RegistrySemVer : IComparable<RegistrySemVer>
{
    private static readonly Regex SemVerRegex = new(
        @"^[vV]?(?<major>\d+)(?:\.(?<minor>\d+)(?:\.(?<patch>\d+)(?:\.(?<revision>\d+))?)?)?(?:-(?<pre>[0-9A-Za-z\.-]+))?(?:\+(?<build>[0-9A-Za-z\.-]+))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public RegistrySemVer(
        int major,
        int minor,
        int patch,
        int revision,
        string? prerelease,
        string originalString)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        Prerelease = prerelease;
        OriginalString = originalString;
    }

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public int Revision { get; }
    public string? Prerelease { get; }
    public string OriginalString { get; }
    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    public static bool TryParse(string? input, out RegistrySemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        var match = SemVerRegex.Match(trimmed);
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
        var revision = match.Groups["revision"].Success && int.TryParse(match.Groups["revision"].Value, out var r) ? r : 0;
        var pre = match.Groups["pre"].Success ? match.Groups["pre"].Value : null;

        version = new RegistrySemVer(major, minor, patch, revision, pre, trimmed);
        return true;
    }

    public int CompareTo(RegistrySemVer other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        cmp = Revision.CompareTo(other.Revision);
        if (cmp != 0) return cmp;

        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        var leftParts = Prerelease!.Split('.');
        var rightParts = other.Prerelease!.Split('.');
        var count = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < count; i++)
        {
            var left = leftParts[i];
            var right = rightParts[i];

            var leftIsNum = int.TryParse(left, out var leftNum);
            var rightIsNum = int.TryParse(right, out var rightNum);

            if (leftIsNum && rightIsNum)
            {
                cmp = leftNum.CompareTo(rightNum);
                if (cmp != 0) return cmp;
            }
            else if (leftIsNum != rightIsNum)
            {
                return leftIsNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(left, right);
                if (cmp != 0) return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public override string ToString() => OriginalString;
}

internal static class RegistryUrlNormalizer
{
    private static readonly Regex GitHubRepoRegex = new(
        @"^https://github\.com/(?<owner>[^/\s]+)/(?<repo>[^/\s#?]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? NormalizeRepositoryUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var url = rawUrl.Trim();

        if (url.StartsWith("github:", StringComparison.OrdinalIgnoreCase))
        {
            url = $"https://github.com/{url["github:".Length..].TrimStart('/')}";
        }
        else if (url.StartsWith("gitlab:", StringComparison.OrdinalIgnoreCase))
        {
            url = $"https://gitlab.com/{url["gitlab:".Length..].TrimStart('/')}";
        }
        else if (url.StartsWith("bitbucket:", StringComparison.OrdinalIgnoreCase))
        {
            url = $"https://bitbucket.org/{url["bitbucket:".Length..].TrimStart('/')}";
        }
        else if (url.StartsWith("git+https://", StringComparison.OrdinalIgnoreCase))
        {
            url = url["git+".Length..];
        }
        else if (url.StartsWith("git+http://", StringComparison.OrdinalIgnoreCase))
        {
            url = url["git+".Length..];
        }
        else if (url.StartsWith("git+ssh://git@", StringComparison.OrdinalIgnoreCase))
        {
            url = $"https://{url["git+ssh://git@".Length..]}";
        }
        else if (url.StartsWith("ssh://git@", StringComparison.OrdinalIgnoreCase))
        {
            url = $"https://{url["ssh://git@".Length..]}";
        }
        else if (url.StartsWith("git://", StringComparison.OrdinalIgnoreCase))
        {
            url = $"https://{url["git://".Length..]}";
        }

        if (url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^4];
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        return url.TrimEnd('/');
    }

    public static string? DeriveReleaseNotesUrl(string? normalizedRepositoryUrl)
    {
        if (string.IsNullOrWhiteSpace(normalizedRepositoryUrl))
        {
            return null;
        }

        var match = GitHubRepoRegex.Match(normalizedRepositoryUrl);
        if (!match.Success)
        {
            return null;
        }

        var owner = match.Groups["owner"].Value;
        var repo = match.Groups["repo"].Value;
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            repo = repo[..^4];
        }

        return $"https://github.com/{owner}/{repo}/releases";
    }
}

internal static class NodeVersionRangeEvaluator
{
    private static readonly Regex NodePrefixRegex = new(
        @"^node(?:\s*[:=]?\s+|\s+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex OperatorSpaceRegex = new(
        @"(>=|<=|>|<|=|\^|~)\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ValidRangeCharsRegex = new(
        @"^[0-9vVxX*\.\-\+\^~<>=|\s]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PartialVersionRegex = new(
        @"^[vV]?(?<major>\d+|[xX\*])(?:\.(?<minor>\d+|[xX\*])(?:\.(?<patch>\d+|[xX\*]))?)?(?:-(?<pre>[0-9A-Za-z\.-]+))?(?:\+[0-9A-Za-z\.-]+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static RegistrySemVer? ExtractTargetNodeVersion(string? targetRuntime)
    {
        if (string.IsNullOrWhiteSpace(targetRuntime))
        {
            return null;
        }

        var trimmed = targetRuntime.Trim();
        trimmed = NodePrefixRegex.Replace(trimmed, string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(trimmed) || !ValidRangeCharsRegex.IsMatch(trimmed))
        {
            return null;
        }

        RegistrySemVer? lowest = null;
        var alternatives = trimmed.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var alt in alternatives)
        {
            var normalized = OperatorSpaceRegex.Replace(alt, "$1");
            var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var token in tokens)
            {
                if (token == "-" || token == "*" || token.Equals("x", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var candidate = ExtractLowerBound(token);
                if (candidate is null)
                {
                    continue;
                }

                if (lowest is null || candidate.Value.CompareTo(lowest.Value) < 0)
                {
                    lowest = candidate;
                }
            }
        }

        return lowest;
    }

    public static bool IsSatisfiedBy(string? range, RegistrySemVer version)
    {
        if (string.IsNullOrWhiteSpace(range))
        {
            return true;
        }

        var trimmed = range.Trim();
        if (trimmed is "*" or "x" or "X")
        {
            return true;
        }

        var alternatives = trimmed.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (alternatives.Length == 0)
        {
            return true;
        }

        foreach (var alt in alternatives)
        {
            if (EvaluateComparatorSet(alt, version))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EvaluateComparatorSet(string clause, RegistrySemVer version)
    {
        var normalized = OperatorSpaceRegex.Replace(clause.Trim(), "$1");
        var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
        {
            return true;
        }

        // Hyphen range: A - B
        if (tokens.Length == 3 && tokens[1] == "-")
        {
            return EvaluateSingleComparator($">={tokens[0]}", version)
                && EvaluateSingleComparator($"<={tokens[2]}", version);
        }

        foreach (var token in tokens)
        {
            if (!EvaluateSingleComparator(token, version))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EvaluateSingleComparator(string token, RegistrySemVer version)
    {
        var trimmed = token.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed is "*" or "x" or "X")
        {
            return true;
        }

        string op;
        string rawVer;

        if (trimmed.StartsWith(">=", StringComparison.Ordinal))
        {
            op = ">=";
            rawVer = trimmed[2..];
        }
        else if (trimmed.StartsWith("<=", StringComparison.Ordinal))
        {
            op = "<=";
            rawVer = trimmed[2..];
        }
        else if (trimmed.StartsWith('>'))
        {
            op = ">";
            rawVer = trimmed[1..];
        }
        else if (trimmed.StartsWith('<'))
        {
            op = "<";
            rawVer = trimmed[1..];
        }
        else if (trimmed.StartsWith('='))
        {
            op = "=";
            rawVer = trimmed[1..];
        }
        else if (trimmed.StartsWith('^'))
        {
            op = "^";
            rawVer = trimmed[1..];
        }
        else if (trimmed.StartsWith('~'))
        {
            op = "~";
            rawVer = trimmed[1..];
        }
        else
        {
            op = "";
            rawVer = trimmed;
        }

        if (!TryParsePartialVersion(rawVer, out var parsed))
        {
            // Fail open for non-standard engine expressions.
            return true;
        }

        if (parsed.Major is null)
        {
            return true;
        }

        var major = parsed.Major.Value;
        var minor = parsed.Minor ?? 0;
        var patch = parsed.Patch ?? 0;
        var baseVer = new RegistrySemVer(major, minor, patch, 0, parsed.Prerelease, rawVer);

        return op switch
        {
            ">=" => version.CompareTo(baseVer) >= 0,
            ">" => parsed.Minor is null
                ? version.CompareTo(new RegistrySemVer(major + 1, 0, 0, 0, null, "")) >= 0
                : parsed.Patch is null
                    ? version.CompareTo(new RegistrySemVer(major, minor + 1, 0, 0, null, "")) >= 0
                    : version.CompareTo(baseVer) > 0,
            "<=" => parsed.Minor is null
                ? version.CompareTo(new RegistrySemVer(major + 1, 0, 0, 0, null, "")) < 0
                : parsed.Patch is null
                    ? version.CompareTo(new RegistrySemVer(major, minor + 1, 0, 0, null, "")) < 0
                    : version.CompareTo(baseVer) <= 0,
            "<" => version.CompareTo(baseVer) < 0,
            "=" or "" => EvaluateExactOrXRange(version, parsed, baseVer),
            "^" => EvaluateCaretRange(version, parsed, baseVer),
            "~" => EvaluateTildeRange(version, parsed, baseVer),
            _ => true
        };
    }

    private static bool EvaluateExactOrXRange(
        RegistrySemVer version,
        PartialVersion parsed,
        RegistrySemVer baseVer)
    {
        var major = parsed.Major!.Value;
        if (parsed.Minor is null)
        {
            return version.CompareTo(new RegistrySemVer(major, 0, 0, 0, null, "")) >= 0
                && version.CompareTo(new RegistrySemVer(major + 1, 0, 0, 0, null, "")) < 0;
        }

        if (parsed.Patch is null)
        {
            var minor = parsed.Minor.Value;
            return version.CompareTo(new RegistrySemVer(major, minor, 0, 0, null, "")) >= 0
                && version.CompareTo(new RegistrySemVer(major, minor + 1, 0, 0, null, "")) < 0;
        }

        return version.CompareTo(baseVer) == 0;
    }

    private static bool EvaluateCaretRange(
        RegistrySemVer version,
        PartialVersion parsed,
        RegistrySemVer baseVer)
    {
        if (version.CompareTo(baseVer) < 0)
        {
            return false;
        }

        var major = parsed.Major!.Value;
        RegistrySemVer upper;

        if (major > 0 || parsed.Minor is null)
        {
            upper = new RegistrySemVer(major + 1, 0, 0, 0, null, "");
        }
        else if (parsed.Minor.Value > 0 || parsed.Patch is null)
        {
            upper = new RegistrySemVer(0, parsed.Minor.Value + 1, 0, 0, null, "");
        }
        else
        {
            upper = new RegistrySemVer(0, 0, parsed.Patch.Value + 1, 0, null, "");
        }

        return version.CompareTo(upper) < 0;
    }

    private static bool EvaluateTildeRange(
        RegistrySemVer version,
        PartialVersion parsed,
        RegistrySemVer baseVer)
    {
        if (version.CompareTo(baseVer) < 0)
        {
            return false;
        }

        var major = parsed.Major!.Value;
        var upper = parsed.Minor is null
            ? new RegistrySemVer(major + 1, 0, 0, 0, null, "")
            : new RegistrySemVer(major, parsed.Minor.Value + 1, 0, 0, null, "");

        return version.CompareTo(upper) < 0;
    }

    private static RegistrySemVer? ExtractLowerBound(string token)
    {
        var raw = token;
        var isStrictGreater = false;

        if (raw.StartsWith(">=", StringComparison.Ordinal))
        {
            raw = raw[2..];
        }
        else if (raw.StartsWith('>'))
        {
            isStrictGreater = true;
            raw = raw[1..];
        }
        else if (raw.StartsWith("<=", StringComparison.Ordinal) || raw.StartsWith('<'))
        {
            return null;
        }
        else if (raw.StartsWith('=') || raw.StartsWith('^') || raw.StartsWith('~'))
        {
            raw = raw[1..];
        }

        if (!TryParsePartialVersion(raw, out var parsed) || parsed.Major is null)
        {
            return null;
        }

        var major = parsed.Major.Value;
        var minor = parsed.Minor ?? 0;
        var patch = parsed.Patch ?? 0;

        if (isStrictGreater)
        {
            if (parsed.Minor is null) return new RegistrySemVer(major + 1, 0, 0, 0, null, "");
            if (parsed.Patch is null) return new RegistrySemVer(major, minor + 1, 0, 0, null, "");
            return new RegistrySemVer(major, minor, patch + 1, 0, null, "");
        }

        return new RegistrySemVer(major, minor, patch, 0, parsed.Prerelease, raw);
    }

    private static bool TryParsePartialVersion(string input, out PartialVersion parsed)
    {
        parsed = default;
        var match = PartialVersionRegex.Match(input.Trim());
        if (!match.Success)
        {
            return false;
        }

        int? ParsePart(Group g)
        {
            if (!g.Success) return null;
            if (g.Value is "*" or "x" or "X") return null;
            return int.TryParse(g.Value, out var n) ? n : null;
        }

        parsed = new PartialVersion(
            ParsePart(match.Groups["major"]),
            ParsePart(match.Groups["minor"]),
            ParsePart(match.Groups["patch"]),
            match.Groups["pre"].Success ? match.Groups["pre"].Value : null);
        return true;
    }

    private readonly record struct PartialVersion(int? Major, int? Minor, int? Patch, string? Prerelease);
}
