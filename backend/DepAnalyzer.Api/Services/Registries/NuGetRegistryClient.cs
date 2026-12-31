using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Registries;

public sealed class NuGetRegistryClient : IRegistryClient
{
    private const string FlatContainerBaseUrl = "https://api.nuget.org/v3-flatcontainer/";
    private const string RegistrationBaseUrl = "https://api.nuget.org/v3/registration5-gz-semver2/";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly AnalyzerOptions _options;
    private readonly SemaphoreSlim _semaphore;

    public NuGetRegistryClient(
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

    public Ecosystem Ecosystem => Ecosystem.NuGet;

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
            NuGetCachedPackage? cached = null;
            string? flatContainerError = null;

            try
            {
                cached = await GetOrFetchPackageAsync(representative.Name, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
            {
                flatContainerError = $"Failed to look up NuGet package '{representative.Name}': {ex.Message}";
            }

            if (cached is null)
            {
                warnings.Add(new AnalysisWarning(
                    WarningCode.RegistryLookupFailed,
                    AnalysisStage.Registries,
                    flatContainerError ?? $"Failed to look up NuGet package '{representative.Name}'.",
                    representative.Name));

                foreach (var query in group)
                {
                    results[query.PackageKey] = CreateFallbackResult(query);
                }

                return;
            }

            if (!string.IsNullOrWhiteSpace(cached.RegistrationWarning))
            {
                warnings.Add(new AnalysisWarning(
                    WarningCode.RegistryLookupFailed,
                    AnalysisStage.Registries,
                    cached.RegistrationWarning,
                    representative.Name));
            }

            foreach (var query in group)
            {
                try
                {
                    results[query.PackageKey] = await EvaluateQueryAsync(query, cached, warnings, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
                {
                    warnings.Add(new AnalysisWarning(
                        WarningCode.RegistryLookupFailed,
                        AnalysisStage.Registries,
                        $"Failed to resolve NuGet registration metadata for '{query.Name}': {ex.Message}",
                        query.Name));

                    results[query.PackageKey] = CreateFallbackResult(query);
                }
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        return new RegistryBatchResult(
            new Dictionary<string, RegistryLookupResult>(results, StringComparer.Ordinal),
            warnings.ToList());
    }

    private async Task<NuGetCachedPackage> GetOrFetchPackageAsync(
        string packageName,
        CancellationToken cancellationToken)
    {
        var idLower = packageName.ToLowerInvariant();
        var cacheKey = $"registry:nuget:{idLower}";
        if (_cache.TryGetValue(cacheKey, out NuGetCachedPackage? existing) && existing is not null)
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

            var fetched = await FetchPackageMetadataAsync(packageName, idLower, cancellationToken)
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

    private async Task<NuGetCachedPackage> FetchPackageMetadataAsync(
        string packageName,
        string idLower,
        CancellationToken cancellationToken)
    {
        var encodedId = Uri.EscapeDataString(idLower);
        var client = _httpClientFactory.CreateClient(RegistryHttpClientNames.NuGet);

        var flatContainerUrl = $"{FlatContainerBaseUrl}{encodedId}/index.json";
        var flatJson = await SendGetStringAsync(client, flatContainerUrl, cancellationToken)
            .ConfigureAwait(false);
        var versions = ParseFlatContainerVersions(flatJson);

        List<NuGetCatalogPage> pages = [];
        string? registrationWarning = null;
        try
        {
            var registrationUrl = $"{RegistrationBaseUrl}{encodedId}/index.json";
            var regJson = await SendGetStringAsync(client, registrationUrl, cancellationToken)
                .ConfigureAwait(false);
            pages = ParseRegistrationPages(regJson);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            registrationWarning = $"Failed to fetch NuGet registration index for '{packageName}': {ex.Message}";
        }

        return new NuGetCachedPackage(versions, pages, registrationWarning);
    }

    private async Task<RegistryLookupResult> EvaluateQueryAsync(
        RegistryLookupQuery query,
        NuGetCachedPackage package,
        ConcurrentBag<AnalysisWarning> warnings,
        CancellationToken cancellationToken)
    {
        var currentIsPrerelease = RegistrySemVer.TryParse(query.CurrentVersion, out var currentSemVer)
            && currentSemVer.IsPrerelease;

        var candidates = package.Versions
            .Where(v => currentIsPrerelease || !v.IsPrerelease)
            .OrderBy(v => v)
            .ToList();

        if (candidates.Count == 0)
        {
            return new RegistryLookupResult(
                PackageKey: query.PackageKey,
                Name: query.Name,
                Ecosystem: Ecosystem.NuGet,
                CurrentVersion: query.CurrentVersion,
                LatestVersion: query.CurrentVersion,
                LatestCompatibleVersion: query.CurrentVersion,
                IsRuntimeCompatible: true);
        }

        var latestSemVer = candidates[^1];
        var latestVersion = latestSemVer.OriginalString;

        var client = _httpClientFactory.CreateClient(RegistryHttpClientNames.NuGet);
        var pageLookupFailed = false;

        async Task<NuGetVersionMetadata?> GetMetadataAsync(RegistrySemVer targetVersion)
        {
            var matchingPage = FindPageForVersion(package.Pages, targetVersion);
            if (matchingPage is null)
            {
                return null;
            }

            IReadOnlyDictionary<string, NuGetVersionMetadata>? entries;
            try
            {
                entries = await EnsurePageLoadedAsync(client, matchingPage, package, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
            {
                if (!pageLookupFailed)
                {
                    pageLookupFailed = true;
                    warnings.Add(new AnalysisWarning(
                        WarningCode.RegistryLookupFailed,
                        AnalysisStage.Registries,
                        $"Failed to fetch NuGet catalog page for '{query.Name}': {ex.Message}",
                        query.Name));
                }

                return null;
            }

            if (entries.TryGetValue(targetVersion.OriginalString, out var exact))
            {
                return exact;
            }

            return entries.Values.FirstOrDefault(e => e.Version.CompareTo(targetVersion) == 0);
        }

        var latestMeta = await GetMetadataAsync(latestSemVer).ConfigureAwait(false);
        var repositoryUrl = latestMeta?.RepositoryUrl;

        // If latest version lacked a repository URL, check if any already-loaded page entry provides one.
        if (string.IsNullOrWhiteSpace(repositoryUrl))
        {
            repositoryUrl = FindFallbackRepositoryUrl(package);
        }

        var deprecationSource = latestMeta?.IsDeprecated == true
            ? latestMeta
            : TryGetLoadedMetadata(package, currentSemVer);
        var isDeprecated = deprecationSource?.IsDeprecated == true;
        var deprecationMessage = isDeprecated ? deprecationSource?.DeprecationMessage : null;
        var alternatePackage = isDeprecated ? deprecationSource?.AlternatePackage : null;
        var publishedAtUtc = latestMeta?.PublishedAtUtc;

        var releaseNotesUrl = RegistryUrlNormalizer.DeriveReleaseNotesUrl(repositoryUrl);

        var lowestTargetTfm = NuGetTfm.ParseLowest(query.TargetRuntime);
        if (lowestTargetTfm is null || latestMeta is null)
        {
            return new RegistryLookupResult(
                PackageKey: query.PackageKey,
                Name: query.Name,
                Ecosystem: Ecosystem.NuGet,
                CurrentVersion: query.CurrentVersion,
                LatestVersion: latestVersion,
                LatestCompatibleVersion: latestVersion,
                IsRuntimeCompatible: true,
                RepositoryUrl: repositoryUrl,
                ReleaseNotesUrl: releaseNotesUrl,
                IsDeprecated: isDeprecated,
                DeprecationMessage: deprecationMessage,
                AlternatePackage: alternatePackage,
                PublishedAtUtc: publishedAtUtc,
                TargetVersionDependencies: SelectTargetDependencies(latestMeta, lowestTargetTfm));
        }

        if (IsVersionCompatibleWithTfm(latestMeta, lowestTargetTfm.Value))
        {
            return new RegistryLookupResult(
                PackageKey: query.PackageKey,
                Name: query.Name,
                Ecosystem: Ecosystem.NuGet,
                CurrentVersion: query.CurrentVersion,
                LatestVersion: latestVersion,
                LatestCompatibleVersion: latestVersion,
                IsRuntimeCompatible: true,
                RepositoryUrl: repositoryUrl,
                ReleaseNotesUrl: releaseNotesUrl,
                IsDeprecated: isDeprecated,
                DeprecationMessage: deprecationMessage,
                AlternatePackage: alternatePackage,
                PublishedAtUtc: publishedAtUtc,
                TargetVersionDependencies: SelectTargetDependencies(latestMeta, lowestTargetTfm));
        }

        string? latestCompatibleVersion = null;
        NuGetVersionMetadata? compatibleMeta = null;
        for (var i = candidates.Count - 2; i >= 0; i--)
        {
            var candidate = candidates[i];
            var meta = await GetMetadataAsync(candidate).ConfigureAwait(false);
            if (meta is null)
            {
                continue;
            }

            if (meta.Listed == false)
            {
                continue;
            }

            if (IsVersionCompatibleWithTfm(meta, lowestTargetTfm.Value))
            {
                latestCompatibleVersion = candidate.OriginalString;
                compatibleMeta = meta;
                break;
            }
        }

        return new RegistryLookupResult(
            PackageKey: query.PackageKey,
            Name: query.Name,
            Ecosystem: Ecosystem.NuGet,
            CurrentVersion: query.CurrentVersion,
            LatestVersion: latestVersion,
            LatestCompatibleVersion: latestCompatibleVersion,
            IsRuntimeCompatible: false,
            RepositoryUrl: repositoryUrl,
            ReleaseNotesUrl: releaseNotesUrl,
            IsDeprecated: isDeprecated,
            DeprecationMessage: deprecationMessage,
            AlternatePackage: alternatePackage,
            PublishedAtUtc: publishedAtUtc,
            TargetVersionDependencies: SelectTargetDependencies(compatibleMeta ?? latestMeta, lowestTargetTfm));
    }

    private static bool IsVersionCompatibleWithTfm(NuGetVersionMetadata metadata, NuGetTfm targetTfm)
    {
        if (metadata.TargetFrameworks.Count == 0)
        {
            return true;
        }

        return metadata.TargetFrameworks.Any(groupTfm => targetTfm.IsCompatibleWith(groupTfm));
    }

    private static NuGetCatalogPage? FindPageForVersion(
        IReadOnlyList<NuGetCatalogPage> pages,
        RegistrySemVer version)
    {
        for (var i = pages.Count - 1; i >= 0; i--)
        {
            var page = pages[i];
            var lowerOk = page.Lower is null || version.CompareTo(page.Lower.Value) >= 0;
            var upperOk = page.Upper is null || version.CompareTo(page.Upper.Value) <= 0;
            if (lowerOk && upperOk)
            {
                return page;
            }
        }

        return null;
    }

    private async Task<IReadOnlyDictionary<string, NuGetVersionMetadata>> EnsurePageLoadedAsync(
        HttpClient client,
        NuGetCatalogPage page,
        NuGetCachedPackage package,
        CancellationToken cancellationToken)
    {
        if (page.InlineEntries is not null)
        {
            return page.InlineEntries;
        }

        if (string.IsNullOrWhiteSpace(page.PageUrl))
        {
            return new Dictionary<string, NuGetVersionMetadata>(StringComparer.OrdinalIgnoreCase);
        }

        if (package.LoadedPages.TryGetValue(page.PageUrl, out var loaded))
        {
            return loaded;
        }

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (package.LoadedPages.TryGetValue(page.PageUrl, out loaded))
            {
                return loaded;
            }

            var pageJson = await SendGetStringAsync(client, page.PageUrl, cancellationToken)
                .ConfigureAwait(false);
            var parsed = ParseCatalogPageItems(pageJson);
            package.LoadedPages[page.PageUrl] = parsed;
            return parsed;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private static NuGetVersionMetadata? TryGetLoadedMetadata(
        NuGetCachedPackage package,
        RegistrySemVer targetVersion)
    {
        for (var i = package.Pages.Count - 1; i >= 0; i--)
        {
            var page = package.Pages[i];
            IReadOnlyDictionary<string, NuGetVersionMetadata>? entries = page.InlineEntries;
            if (entries is null && !string.IsNullOrWhiteSpace(page.PageUrl))
            {
                package.LoadedPages.TryGetValue(page.PageUrl, out entries);
            }

            if (entries is null)
            {
                continue;
            }

            if (entries.TryGetValue(targetVersion.OriginalString, out var exact))
            {
                return exact;
            }

            var match = entries.Values.FirstOrDefault(e => e.Version.CompareTo(targetVersion) == 0);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static string? FindFallbackRepositoryUrl(NuGetCachedPackage package)
    {
        for (var i = package.Pages.Count - 1; i >= 0; i--)
        {
            var page = package.Pages[i];
            IReadOnlyDictionary<string, NuGetVersionMetadata>? entries = page.InlineEntries;
            if (entries is null && !string.IsNullOrWhiteSpace(page.PageUrl))
            {
                package.LoadedPages.TryGetValue(page.PageUrl, out entries);
            }

            if (entries is null)
            {
                continue;
            }

            var repo = entries.Values
                .OrderByDescending(e => e.Version)
                .Select(e => e.RepositoryUrl)
                .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));

            if (!string.IsNullOrWhiteSpace(repo))
            {
                return repo;
            }
        }

        return null;
    }

    private static async Task<string> SendGetStringAsync(
        HttpClient client,
        string url,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var isGzip = response.Content.Headers.ContentEncoding
            .Any(e => e.Equals("gzip", StringComparison.OrdinalIgnoreCase));

        if (!isGzip)
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var rawStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var gzipStream = new GZipStream(rawStream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzipStream);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static List<RegistrySemVer> ParseFlatContainerVersions(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var versions = new List<RegistrySemVer>();

        if (doc.RootElement.TryGetProperty("versions", out var versionsEl) &&
            versionsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in versionsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    RegistrySemVer.TryParse(item.GetString(), out var semVer))
                {
                    versions.Add(semVer);
                }
            }
        }

        return versions;
    }

    private static List<NuGetCatalogPage> ParseRegistrationPages(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var pages = new List<NuGetCatalogPage>();

        if (!doc.RootElement.TryGetProperty("items", out var itemsEl) ||
            itemsEl.ValueKind != JsonValueKind.Array)
        {
            return pages;
        }

        foreach (var pageEl in itemsEl.EnumerateArray())
        {
            if (pageEl.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var pageUrl = pageEl.TryGetProperty("@id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()
                : null;

            RegistrySemVer? lower = pageEl.TryGetProperty("lower", out var lowerEl) &&
                                    lowerEl.ValueKind == JsonValueKind.String &&
                                    RegistrySemVer.TryParse(lowerEl.GetString(), out var parsedLower)
                ? parsedLower
                : null;

            RegistrySemVer? upper = pageEl.TryGetProperty("upper", out var upperEl) &&
                                    upperEl.ValueKind == JsonValueKind.String &&
                                    RegistrySemVer.TryParse(upperEl.GetString(), out var parsedUpper)
                ? parsedUpper
                : null;

            IReadOnlyDictionary<string, NuGetVersionMetadata>? inlineEntries = null;
            if (pageEl.TryGetProperty("items", out var leavesEl) &&
                leavesEl.ValueKind == JsonValueKind.Array)
            {
                inlineEntries = ParseLeavesArray(leavesEl);
            }

            pages.Add(new NuGetCatalogPage(pageUrl, lower, upper, inlineEntries));
        }

        return pages;
    }

    private static Dictionary<string, NuGetVersionMetadata> ParseCatalogPageItems(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("items", out var itemsEl) &&
            itemsEl.ValueKind == JsonValueKind.Array)
        {
            return ParseLeavesArray(itemsEl);
        }

        return new Dictionary<string, NuGetVersionMetadata>(StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, NuGetVersionMetadata> ParseLeavesArray(JsonElement leavesArray)
    {
        var entries = new Dictionary<string, NuGetVersionMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (var leaf in leavesArray.EnumerateArray())
        {
            if (leaf.ValueKind != JsonValueKind.Object ||
                !leaf.TryGetProperty("catalogEntry", out var entry) ||
                entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!entry.TryGetProperty("version", out var versionEl) ||
                versionEl.ValueKind != JsonValueKind.String ||
                !RegistrySemVer.TryParse(versionEl.GetString(), out var semVer))
            {
                continue;
            }

            bool? listed = entry.TryGetProperty("listed", out var listedEl) &&
                           (listedEl.ValueKind == JsonValueKind.True || listedEl.ValueKind == JsonValueKind.False)
                ? listedEl.GetBoolean()
                : null;

            string? rawRepoUrl = null;
            if (entry.TryGetProperty("projectUrl", out var projectUrlEl) &&
                projectUrlEl.ValueKind == JsonValueKind.String)
            {
                rawRepoUrl = projectUrlEl.GetString();
            }

            if (string.IsNullOrWhiteSpace(rawRepoUrl) &&
                entry.TryGetProperty("repository", out var repoEl))
            {
                rawRepoUrl = repoEl.ValueKind switch
                {
                    JsonValueKind.String => repoEl.GetString(),
                    JsonValueKind.Object when repoEl.TryGetProperty("url", out var urlEl) &&
                                              urlEl.ValueKind == JsonValueKind.String => urlEl.GetString(),
                    _ => null
                };
            }

            var normalizedRepo = RegistryUrlNormalizer.NormalizeRepositoryUrl(rawRepoUrl);

            var targetFrameworks = new List<NuGetTfm>();
            List<NuGetDependencyGroup>? dependencyGroups = null;
            if (entry.TryGetProperty("dependencyGroups", out var groupsEl) &&
                groupsEl.ValueKind == JsonValueKind.Array)
            {
                dependencyGroups = [];
                foreach (var group in groupsEl.EnumerateArray())
                {
                    if (group.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var rawTfm = group.TryGetProperty("targetFramework", out var tfmEl) &&
                                 tfmEl.ValueKind == JsonValueKind.String
                        ? tfmEl.GetString()
                        : null;

                    NuGetTfm parsedGroupTfm;
                    if (string.IsNullOrWhiteSpace(rawTfm) ||
                        rawTfm.Equals("any", StringComparison.OrdinalIgnoreCase))
                    {
                        parsedGroupTfm = NuGetTfm.Any;
                        targetFrameworks.Add(NuGetTfm.Any);
                    }
                    else if (NuGetTfm.TryParse(rawTfm, out var parsedTfm))
                    {
                        parsedGroupTfm = parsedTfm;
                        targetFrameworks.Add(parsedTfm);
                    }
                    else
                    {
                        continue;
                    }

                    var groupDeps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (group.TryGetProperty("dependencies", out var depsEl) &&
                        depsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var dep in depsEl.EnumerateArray())
                        {
                            if (dep.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }

                            var depId = dep.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                                ? idEl.GetString()?.Trim()
                                : null;
                            var depRange = dep.TryGetProperty("range", out var rangeEl) && rangeEl.ValueKind == JsonValueKind.String
                                ? rangeEl.GetString()?.Trim()
                                : null;

                            if (!string.IsNullOrWhiteSpace(depId) && !string.IsNullOrWhiteSpace(depRange))
                            {
                                groupDeps[depId] = depRange;
                            }
                        }
                    }

                    dependencyGroups.Add(new NuGetDependencyGroup(parsedGroupTfm, groupDeps));
                }
            }

            DateTimeOffset? publishedAtUtc = null;
            if (entry.TryGetProperty("published", out var publishedEl) &&
                publishedEl.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(
                    publishedEl.GetString()?.Trim(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedPublished) &&
                parsedPublished.Year > 1900)
            {
                publishedAtUtc = parsedPublished;
            }

            var isDeprecated = false;
            string? deprecationMessage = null;
            string? alternatePackage = null;
            if (entry.TryGetProperty("deprecation", out var deprecationEl) &&
                deprecationEl.ValueKind == JsonValueKind.Object)
            {
                isDeprecated = true;

                if (deprecationEl.TryGetProperty("message", out var msgEl) &&
                    msgEl.ValueKind == JsonValueKind.String)
                {
                    var trimmedMsg = msgEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(trimmedMsg))
                    {
                        deprecationMessage = trimmedMsg;
                    }
                }

                var reasons = new List<string>();
                if (deprecationEl.TryGetProperty("reasons", out var reasonsEl) &&
                    reasonsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var reasonItem in reasonsEl.EnumerateArray())
                    {
                        if (reasonItem.ValueKind == JsonValueKind.String)
                        {
                            var reasonText = reasonItem.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(reasonText))
                            {
                                reasons.Add(reasonText);
                            }
                        }
                    }
                }

                if (deprecationEl.TryGetProperty("alternatePackage", out var altEl) &&
                    altEl.ValueKind == JsonValueKind.Object &&
                    altEl.TryGetProperty("id", out var altIdEl) &&
                    altIdEl.ValueKind == JsonValueKind.String)
                {
                    var trimmedAlt = altIdEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(trimmedAlt))
                    {
                        alternatePackage = trimmedAlt;
                    }
                }

                if (string.IsNullOrEmpty(deprecationMessage))
                {
                    deprecationMessage = reasons.Count > 0
                        ? $"Deprecated ({string.Join(", ", reasons)})."
                        : "This package has been deprecated by its publisher.";
                }
            }

            entries[semVer.OriginalString] = new NuGetVersionMetadata(
                semVer,
                listed,
                normalizedRepo,
                targetFrameworks,
                isDeprecated,
                deprecationMessage,
                alternatePackage,
                publishedAtUtc,
                dependencyGroups);
        }

        return entries;
    }

    private static RegistryLookupResult CreateFallbackResult(RegistryLookupQuery query) =>
        new(
            PackageKey: query.PackageKey,
            Name: query.Name,
            Ecosystem: Ecosystem.NuGet,
            CurrentVersion: query.CurrentVersion,
            LatestVersion: query.CurrentVersion,
            LatestCompatibleVersion: query.CurrentVersion,
            IsRuntimeCompatible: true,
            LookupFailed: true);

    private static IReadOnlyDictionary<string, string>? SelectTargetDependencies(
        NuGetVersionMetadata? metadata,
        NuGetTfm? lowestTargetTfm)
    {
        if (metadata?.DependencyGroups is null)
        {
            return null;
        }

        if (metadata.DependencyGroups.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        NuGetDependencyGroup? best;
        if (lowestTargetTfm is not null)
        {
            var target = lowestTargetTfm.Value;
            best = metadata.DependencyGroups
                .Where(g => target.IsCompatibleWith(g.TargetFramework))
                .OrderByDescending(g => g.TargetFramework.Family == target.Family ? 2
                    : g.TargetFramework.Family == NuGetTfmFamily.NetStandard ? 1
                    : 0)
                .ThenByDescending(g => g.TargetFramework.Version)
                .FirstOrDefault();
        }
        else
        {
            best = metadata.DependencyGroups
                .OrderByDescending(g => g.TargetFramework.Family switch
                {
                    NuGetTfmFamily.NetCoreApp => 3,
                    NuGetTfmFamily.NetStandard => 2,
                    NuGetTfmFamily.NetFramework => 1,
                    _ => 0
                })
                .ThenByDescending(g => g.TargetFramework.Version)
                .FirstOrDefault();
        }

        return best?.Dependencies;
    }

    private sealed record NuGetDependencyGroup(
        NuGetTfm TargetFramework,
        IReadOnlyDictionary<string, string> Dependencies);

    private sealed record NuGetVersionMetadata(
        RegistrySemVer Version,
        bool? Listed,
        string? RepositoryUrl,
        IReadOnlyList<NuGetTfm> TargetFrameworks,
        bool IsDeprecated = false,
        string? DeprecationMessage = null,
        string? AlternatePackage = null,
        DateTimeOffset? PublishedAtUtc = null,
        IReadOnlyList<NuGetDependencyGroup>? DependencyGroups = null);

    private sealed record NuGetCatalogPage(
        string? PageUrl,
        RegistrySemVer? Lower,
        RegistrySemVer? Upper,
        IReadOnlyDictionary<string, NuGetVersionMetadata>? InlineEntries);

    private sealed class NuGetCachedPackage(
        IReadOnlyList<RegistrySemVer> versions,
        IReadOnlyList<NuGetCatalogPage> pages,
        string? registrationWarning)
    {
        public IReadOnlyList<RegistrySemVer> Versions { get; } = versions;
        public IReadOnlyList<NuGetCatalogPage> Pages { get; } = pages;
        public string? RegistrationWarning { get; } = registrationWarning;
        public ConcurrentDictionary<string, IReadOnlyDictionary<string, NuGetVersionMetadata>> LoadedPages { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }
}

internal enum NuGetTfmFamily
{
    Any = 0,
    NetStandard = 1,
    NetFramework = 2,
    NetCoreApp = 3
}

internal readonly record struct NuGetTfm(
    NuGetTfmFamily Family,
    Version Version,
    string? Platform = null,
    Version? PlatformVersion = null) : IComparable<NuGetTfm>
{
    public static readonly NuGetTfm Any = new(NuGetTfmFamily.Any, new Version(0, 0));

    private static readonly Regex LongFormRegex = new(
        @"^\.(?<name>NETStandard|NETCoreApp|NETFramework|NET)(?:,Version=v|\s*)(?<ver>\d+(?:\.\d+)*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NetCoreShortRegex = new(
        @"^net(?<ver>\d+\.\d+(?:\.\d+)?)(?:-(?<platform>[a-zA-Z]+)(?<platver>\d+(?:\.\d+)*)?)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NetCoreAppShortRegex = new(
        @"^netcoreapp(?<ver>\d+\.\d+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NetStandardShortRegex = new(
        @"^netstandard(?<ver>\d+\.\d+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NetFrameworkCompactRegex = new(
        @"^net(?<digits>\d{1,3})$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static NuGetTfm? ParseLowest(string? targetRuntime)
    {
        if (string.IsNullOrWhiteSpace(targetRuntime))
        {
            return null;
        }

        var parts = targetRuntime.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        NuGetTfm? lowest = null;

        foreach (var part in parts)
        {
            if (!TryParse(part, out var tfm) || tfm.Family == NuGetTfmFamily.Any)
            {
                continue;
            }

            if (lowest is null || tfm.CompareTo(lowest.Value) < 0)
            {
                lowest = tfm;
            }
        }

        return lowest;
    }

    public static bool TryParse(string? raw, out NuGetTfm tfm)
    {
        tfm = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var value = raw.Trim();
        if (value.Equals("any", StringComparison.OrdinalIgnoreCase))
        {
            tfm = Any;
            return true;
        }

        var match = LongFormRegex.Match(value);
        if (match.Success && TryNormalizeVersion(match.Groups["ver"].Value, out var longVer))
        {
            var family = match.Groups["name"].Value.ToLowerInvariant() switch
            {
                "netstandard" => NuGetTfmFamily.NetStandard,
                "netcoreapp" => NuGetTfmFamily.NetCoreApp,
                "netframework" => NuGetTfmFamily.NetFramework,
                "net" => longVer.Major >= 5 ? NuGetTfmFamily.NetCoreApp : NuGetTfmFamily.NetFramework,
                _ => NuGetTfmFamily.Any
            };

            if (family != NuGetTfmFamily.Any)
            {
                tfm = new NuGetTfm(family, longVer);
                return true;
            }
        }

        match = NetStandardShortRegex.Match(value);
        if (match.Success && TryNormalizeVersion(match.Groups["ver"].Value, out var nsVer))
        {
            tfm = new NuGetTfm(NuGetTfmFamily.NetStandard, nsVer);
            return true;
        }

        match = NetCoreAppShortRegex.Match(value);
        if (match.Success && TryNormalizeVersion(match.Groups["ver"].Value, out var ncaVer))
        {
            tfm = new NuGetTfm(NuGetTfmFamily.NetCoreApp, ncaVer);
            return true;
        }

        match = NetCoreShortRegex.Match(value);
        if (match.Success && TryNormalizeVersion(match.Groups["ver"].Value, out var shortVer))
        {
            var family = shortVer.Major >= 5 ? NuGetTfmFamily.NetCoreApp : NuGetTfmFamily.NetFramework;
            string? platform = match.Groups["platform"].Success
                ? match.Groups["platform"].Value.ToLowerInvariant()
                : null;
            Version? platformVersion = null;
            if (match.Groups["platver"].Success &&
                TryNormalizeVersion(match.Groups["platver"].Value, out var pv))
            {
                platformVersion = pv;
            }

            tfm = new NuGetTfm(family, shortVer, platform, platformVersion);
            return true;
        }

        match = NetFrameworkCompactRegex.Match(value);
        if (match.Success)
        {
            var digits = match.Groups["digits"].Value;
            if (digits.Length == 1 && int.TryParse(digits, out var singleMajor))
            {
                var family = singleMajor >= 5 ? NuGetTfmFamily.NetCoreApp : NuGetTfmFamily.NetFramework;
                tfm = new NuGetTfm(family, new Version(singleMajor, 0, 0));
                return true;
            }

            if (digits.Length == 2)
            {
                tfm = new NuGetTfm(
                    NuGetTfmFamily.NetFramework,
                    new Version(digits[0] - '0', digits[1] - '0', 0));
                return true;
            }

            if (digits.Length == 3)
            {
                tfm = new NuGetTfm(
                    NuGetTfmFamily.NetFramework,
                    new Version(digits[0] - '0', digits[1] - '0', digits[2] - '0'));
                return true;
            }
        }

        return false;
    }

    public bool IsCompatibleWith(NuGetTfm packageTfm)
    {
        if (packageTfm.Family == NuGetTfmFamily.Any)
        {
            return true;
        }

        if (packageTfm.Platform is not null)
        {
            if (Platform is null ||
                !string.Equals(Platform, packageTfm.Platform, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (packageTfm.PlatformVersion is not null &&
                PlatformVersion is not null &&
                PlatformVersion < packageTfm.PlatformVersion)
            {
                return false;
            }
        }

        if (Family == packageTfm.Family)
        {
            return Version >= packageTfm.Version;
        }

        if (packageTfm.Family == NuGetTfmFamily.NetStandard)
        {
            var maxNetStandard = GetMaxSupportedNetStandard(Family, Version);
            return maxNetStandard is not null && maxNetStandard >= packageTfm.Version;
        }

        return false;
    }

    public int CompareTo(NuGetTfm other)
    {
        var cmp = Family.CompareTo(other.Family);
        if (cmp != 0) return cmp;

        return Version.CompareTo(other.Version);
    }

    private static Version? GetMaxSupportedNetStandard(NuGetTfmFamily family, Version version)
    {
        if (family == NuGetTfmFamily.NetCoreApp)
        {
            if (version >= new Version(3, 0, 0)) return new Version(2, 1, 0);
            if (version >= new Version(2, 0, 0)) return new Version(2, 0, 0);
            if (version >= new Version(1, 0, 0)) return new Version(1, 6, 0);
            return null;
        }

        if (family == NuGetTfmFamily.NetFramework)
        {
            if (version >= new Version(4, 6, 1)) return new Version(2, 0, 0);
            if (version >= new Version(4, 6, 0)) return new Version(1, 3, 0);
            if (version >= new Version(4, 5, 1)) return new Version(1, 2, 0);
            if (version >= new Version(4, 5, 0)) return new Version(1, 1, 0);
            return null;
        }

        return null;
    }

    private static bool TryNormalizeVersion(string input, out Version version)
    {
        version = new Version(0, 0, 0);
        if (!Version.TryParse(input, out var parsed))
        {
            if (int.TryParse(input, out var majorOnly))
            {
                version = new Version(majorOnly, 0, 0);
                return true;
            }

            return false;
        }

        version = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build));
        return true;
    }
}
