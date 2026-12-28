using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Advisories;

public sealed class OsvAdvisoryClient : IAdvisoryClient, IDisposable
{
    public const string HttpClientName = "Osv";
    public const string DefaultBaseUrl = "https://api.osv.dev";
    public const int MaxBatchSize = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex CveIdRegex = new(
        @"^CVE-\d{4}-\d{4,}$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly AdvisorySeverity[] SeverityRankOrder =
    [
        AdvisorySeverity.Unknown,
        AdvisorySeverity.Low,
        AdvisorySeverity.Medium,
        AdvisorySeverity.High,
        AdvisorySeverity.Critical
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly AnalyzerOptions _options;
    private readonly SemaphoreSlim _throttle;
    private readonly string _baseUrl;

    public OsvAdvisoryClient(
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
        _throttle = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRequests));
        _baseUrl = DefaultBaseUrl;
    }

    public async Task<AdvisoryLookupResult> QueryAdvisoriesAsync(
        IReadOnlyCollection<AdvisoryPackageQuery> packages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packages);

        if (packages.Count == 0)
        {
            return new AdvisoryLookupResult(
                new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(StringComparer.OrdinalIgnoreCase),
                TotalCvesFixedByUpgrades: 0,
                Warnings: []);
        }

        var packageList = packages.ToList();
        var advisoriesByPackage = new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(StringComparer.OrdinalIgnoreCase);
        var warnings = new ConcurrentBag<AnalysisWarning>();
        var vulnIdsByPackageIndex = new List<string>[packageList.Count];
        for (var i = 0; i < packageList.Count; i++)
        {
            vulnIdsByPackageIndex[i] = [];
            advisoriesByPackage[packageList[i].PackageKey] = [];
        }

        // Filter to packages with a valid OSV ecosystem (npm, NuGet, or Docker OS packages with OsvEcosystemOverride).
        var queryableIndices = new List<int>(packageList.Count);
        for (var i = 0; i < packageList.Count; i++)
        {
            if (TryResolveOsvEcosystem(packageList[i], out _))
            {
                queryableIndices.Add(i);
            }
        }

        if (queryableIndices.Count == 0)
        {
            return new AdvisoryLookupResult(advisoriesByPackage, 0, []);
        }

        var httpClient = _httpClientFactory.CreateClient(HttpClientName);

        // 1. Send chunked POST /v1/querybatch requests.
        var uniqueVulnIds = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; offset < queryableIndices.Count; offset += MaxBatchSize)
        {
            var chunkCount = Math.Min(MaxBatchSize, queryableIndices.Count - offset);
            var chunkIndices = queryableIndices.GetRange(offset, chunkCount);

            var batchRequest = new OsvBatchRequest(
                chunkIndices.Select(idx =>
                {
                    var p = packageList[idx];
                    TryResolveOsvEcosystem(p, out var eco);
                    return new OsvBatchQuery(
                        Version: p.CurrentVersion.Trim(),
                        Package: new OsvPackageRef(
                            Name: p.Name.Trim(),
                            Ecosystem: eco));
                }).ToList());

            try
            {
                using var response = await SendThrottledAsync(
                    () => httpClient.PostAsJsonAsync(
                        $"{_baseUrl}/v1/querybatch",
                        batchRequest,
                        JsonOptions,
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    warnings.Add(new AnalysisWarning(
                        Code: WarningCode.OsvLookupFailed,
                        Stage: AnalysisStage.Advisories,
                        Message: $"OSV querybatch returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) for batch starting at index {offset}."));
                    continue;
                }

                var batchResponse = await response.Content
                    .ReadFromJsonAsync<OsvBatchResponse>(JsonOptions, cancellationToken)
                    .ConfigureAwait(false);

                if (batchResponse?.Results is null)
                {
                    warnings.Add(new AnalysisWarning(
                        Code: WarningCode.OsvLookupFailed,
                        Stage: AnalysisStage.Advisories,
                        Message: $"OSV querybatch returned an empty response body for batch starting at index {offset}."));
                    continue;
                }

                var resultCount = Math.Min(chunkIndices.Count, batchResponse.Results.Count);
                for (var i = 0; i < resultCount; i++)
                {
                    var vulns = batchResponse.Results[i]?.Vulns;
                    if (vulns is null || vulns.Count == 0)
                    {
                        continue;
                    }

                    var targetIndex = chunkIndices[i];
                    var seenForPackage = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var stub in vulns)
                    {
                        if (string.IsNullOrWhiteSpace(stub.Id))
                        {
                            continue;
                        }

                        var id = stub.Id.Trim();
                        if (seenForPackage.Add(id))
                        {
                            vulnIdsByPackageIndex[targetIndex].Add(id);
                            uniqueVulnIds.Add(id);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException)
            {
                warnings.Add(new AnalysisWarning(
                    Code: WarningCode.OsvLookupFailed,
                    Stage: AnalysisStage.Advisories,
                    Message: $"OSV querybatch failed for batch starting at index {offset}: {ex.Message}"));
            }
        }

        // 2. Deduplicate and hydrate each unique vulnerability via GET /v1/vulns/{id} (cached + throttled).
        var hydratedVulns = new ConcurrentDictionary<string, OsvVulnerability>(StringComparer.Ordinal);
        if (uniqueVulnIds.Count > 0)
        {
            var hydrateTasks = uniqueVulnIds.Select(async vulnId =>
            {
                var vuln = await GetVulnerabilityAsync(httpClient, vulnId, warnings, cancellationToken)
                    .ConfigureAwait(false);
                if (vuln is not null)
                {
                    hydratedVulns[vulnId] = vuln;
                }
            });

            await Task.WhenAll(hydrateTasks).ConfigureAwait(false);
        }

        // 3. Map hydrated vulnerabilities to per-package SecurityAdvisory records and compute deduplicated fix count.
        var cveIdsByAdvisoryId = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (vulnId, vuln) in hydratedVulns)
        {
            var cves = ExtractCveIds(vuln);
            if (cves.Count > 0)
            {
                cveIdsByAdvisoryId[vuln.Id] = cves;
                if (!string.Equals(vuln.Id, vulnId, StringComparison.OrdinalIgnoreCase))
                {
                    cveIdsByAdvisoryId[vulnId] = cves;
                }
            }
        }

        var fixedAdvisoryIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < packageList.Count; i++)
        {
            var pkg = packageList[i];
            var vulnIds = vulnIdsByPackageIndex[i];
            if (vulnIds.Count == 0)
            {
                continue;
            }

            var pkgAdvisories = new List<SecurityAdvisory>();
            var hasCurrent = OsvSemVer.TryParse(pkg.CurrentVersion, out var currentVer);
            OsvSemVer latestVer = default;
            var hasLatest = !string.IsNullOrWhiteSpace(pkg.LatestVersion)
                            && OsvSemVer.TryParse(pkg.LatestVersion, out latestVer);

            foreach (var vulnId in vulnIds)
            {
                if (!hydratedVulns.TryGetValue(vulnId, out var vuln))
                {
                    continue;
                }

                var fixedIn = ExtractLowestFixedVersion(vuln, pkg.Ecosystem, pkg.Name, pkg.CurrentVersion);
                var advisory = new SecurityAdvisory(
                    Id: vuln.Id,
                    Severity: MapSeverity(vuln),
                    Summary: ExtractSummary(vuln),
                    FixedInVersion: fixedIn,
                    ReferenceUrl: ExtractPreferredReferenceUrl(vuln));

                pkgAdvisories.Add(advisory);

                if (hasCurrent
                    && hasLatest
                    && !string.IsNullOrWhiteSpace(fixedIn)
                    && OsvSemVer.TryParse(fixedIn, out var fixedVer)
                    && currentVer.CompareTo(fixedVer) < 0
                    && fixedVer.CompareTo(latestVer) <= 0)
                {
                    fixedAdvisoryIds.Add(advisory.Id);
                }
            }

            pkgAdvisories.Sort(static (a, b) =>
            {
                var severityCompare = GetSeverityRank(b.Severity).CompareTo(GetSeverityRank(a.Severity));
                return severityCompare != 0
                    ? severityCompare
                    : string.Compare(a.Id, b.Id, StringComparison.Ordinal);
            });

            advisoriesByPackage[pkg.PackageKey] = pkgAdvisories;
        }

        return new AdvisoryLookupResult(
            AdvisoriesByPackage: advisoriesByPackage,
            TotalCvesFixedByUpgrades: fixedAdvisoryIds.Count,
            Warnings: warnings.ToList(),
            CveIdsByAdvisoryId: cveIdsByAdvisoryId);
    }

    public void Dispose()
    {
        _throttle.Dispose();
    }

    private async Task<OsvVulnerability?> GetVulnerabilityAsync(
        HttpClient httpClient,
        string vulnId,
        ConcurrentBag<AnalysisWarning> warnings,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"osv:vuln:{vulnId}";
        if (_options.PackageCacheTtlMinutes > 0
            && _cache.TryGetValue<OsvVulnerability>(cacheKey, out var cached)
            && cached is not null)
        {
            return cached;
        }

        try
        {
            using var response = await SendThrottledAsync(
                () => httpClient.GetAsync(
                    $"{_baseUrl}/v1/vulns/{Uri.EscapeDataString(vulnId)}",
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                warnings.Add(new AnalysisWarning(
                    Code: WarningCode.OsvLookupFailed,
                    Stage: AnalysisStage.Advisories,
                    Message: $"OSV vulnerability hydration for '{vulnId}' returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase})."));
                return null;
            }

            var vuln = await response.Content
                .ReadFromJsonAsync<OsvVulnerability>(JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (vuln is null)
            {
                warnings.Add(new AnalysisWarning(
                    Code: WarningCode.OsvLookupFailed,
                    Stage: AnalysisStage.Advisories,
                    Message: $"OSV vulnerability hydration for '{vulnId}' returned an empty response body."));
                return null;
            }

            var normalizedVuln = string.IsNullOrWhiteSpace(vuln.Id)
                ? vuln with { Id = vulnId }
                : vuln;

            if (_options.PackageCacheTtlMinutes > 0)
            {
                _cache.Set(
                    cacheKey,
                    normalizedVuln,
                    TimeSpan.FromMinutes(_options.PackageCacheTtlMinutes));
            }

            return normalizedVuln;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException)
        {
            warnings.Add(new AnalysisWarning(
                Code: WarningCode.OsvLookupFailed,
                Stage: AnalysisStage.Advisories,
                Message: $"OSV vulnerability hydration for '{vulnId}' failed: {ex.Message}"));
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendThrottledAsync(
        Func<Task<HttpResponseMessage>> sendAction,
        CancellationToken cancellationToken)
    {
        await _throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await sendAction().ConfigureAwait(false);
        }
        finally
        {
            _throttle.Release();
        }
    }

    internal static string ToOsvEcosystem(Ecosystem ecosystem) => ecosystem switch
    {
        Ecosystem.Npm => "npm",
        Ecosystem.NuGet => "NuGet",
        Ecosystem.Docker => "Docker",
        _ => throw new ArgumentOutOfRangeException(nameof(ecosystem), ecosystem, "Unsupported ecosystem.")
    };

    private static bool TryResolveOsvEcosystem(AdvisoryPackageQuery query, out string osvEcosystem)
    {
        if (!string.IsNullOrWhiteSpace(query.OsvEcosystemOverride))
        {
            osvEcosystem = query.OsvEcosystemOverride.Trim();
            return true;
        }

        if (query.Ecosystem == Ecosystem.Npm)
        {
            osvEcosystem = "npm";
            return true;
        }

        if (query.Ecosystem == Ecosystem.NuGet)
        {
            osvEcosystem = "NuGet";
            return true;
        }

        osvEcosystem = string.Empty;
        return false;
    }

    private static AdvisorySeverity MapSeverity(OsvVulnerability vuln)
    {
        var best = AdvisorySeverity.Unknown;

        if (vuln.Severity is not null)
        {
            foreach (var entry in vuln.Severity)
            {
                var mapped = MapCvssEntry(entry);
                if (GetSeverityRank(mapped) > GetSeverityRank(best))
                {
                    best = mapped;
                }
            }
        }

        if (best != AdvisorySeverity.Unknown)
        {
            return best;
        }

        var dbSeverity = vuln.DatabaseSpecific?.Severity;
        if (!string.IsNullOrWhiteSpace(dbSeverity))
        {
            return MapDatabaseSeverity(dbSeverity);
        }

        if (vuln.Affected is not null)
        {
            foreach (var affected in vuln.Affected)
            {
                if (affected.Severity is not null)
                {
                    foreach (var entry in affected.Severity)
                    {
                        var mapped = MapCvssEntry(entry);
                        if (GetSeverityRank(mapped) > GetSeverityRank(best))
                        {
                            best = mapped;
                        }
                    }
                }

                if (best == AdvisorySeverity.Unknown && !string.IsNullOrWhiteSpace(affected.DatabaseSpecific?.Severity))
                {
                    var mappedDb = MapDatabaseSeverity(affected.DatabaseSpecific.Severity);
                    if (GetSeverityRank(mappedDb) > GetSeverityRank(best))
                    {
                        best = mappedDb;
                    }
                }
            }
        }

        return best;
    }

    private static AdvisorySeverity MapCvssEntry(OsvSeverityEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Score))
        {
            return AdvisorySeverity.Unknown;
        }

        var raw = entry.Score.Trim();

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericScore))
        {
            return MapScoreToSeverity(numericScore, isCvssV2: string.Equals(entry.Type, "CVSS_V2", StringComparison.OrdinalIgnoreCase));
        }

        if (raw.StartsWith("CVSS:3.", StringComparison.OrdinalIgnoreCase)
            && TryCalculateCvssV3BaseScore(raw, out var cvssV3Score))
        {
            return MapScoreToSeverity(cvssV3Score, isCvssV2: false);
        }

        return AdvisorySeverity.Unknown;
    }

    private static AdvisorySeverity MapScoreToSeverity(double score, bool isCvssV2)
    {
        if (score <= 0.0 || double.IsNaN(score) || double.IsInfinity(score))
        {
            return AdvisorySeverity.Unknown;
        }

        if (isCvssV2)
        {
            return score switch
            {
                >= 7.0 => AdvisorySeverity.High,
                >= 4.0 => AdvisorySeverity.Medium,
                _ => AdvisorySeverity.Low
            };
        }

        return score switch
        {
            >= 9.0 => AdvisorySeverity.Critical,
            >= 7.0 => AdvisorySeverity.High,
            >= 4.0 => AdvisorySeverity.Medium,
            _ => AdvisorySeverity.Low
        };
    }

    private static AdvisorySeverity MapDatabaseSeverity(string severity) =>
        severity.Trim().ToUpperInvariant() switch
        {
            "CRITICAL" => AdvisorySeverity.Critical,
            "HIGH" => AdvisorySeverity.High,
            "MODERATE" or "MEDIUM" => AdvisorySeverity.Medium,
            "LOW" => AdvisorySeverity.Low,
            _ => AdvisorySeverity.Unknown
        };

    private static bool TryCalculateCvssV3BaseScore(string vector, out double baseScore)
    {
        baseScore = 0.0;
        var metrics = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in vector.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var sep = part.IndexOf(':');
            if (sep <= 0 || sep >= part.Length - 1)
            {
                continue;
            }

            metrics[part[..sep]] = part[(sep + 1)..];
        }

        if (!metrics.TryGetValue("AV", out var avStr)
            || !metrics.TryGetValue("AC", out var acStr)
            || !metrics.TryGetValue("PR", out var prStr)
            || !metrics.TryGetValue("UI", out var uiStr)
            || !metrics.TryGetValue("S", out var sStr)
            || !metrics.TryGetValue("C", out var cStr)
            || !metrics.TryGetValue("I", out var iStr)
            || !metrics.TryGetValue("A", out var aStr))
        {
            return false;
        }

        var scopeChanged = sStr.Equals("C", StringComparison.OrdinalIgnoreCase);
        if (!scopeChanged && !sStr.Equals("U", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var av = avStr.ToUpperInvariant() switch
        {
            "N" => 0.85,
            "A" => 0.62,
            "L" => 0.55,
            "P" => 0.2,
            _ => -1
        };
        var ac = acStr.ToUpperInvariant() switch
        {
            "L" => 0.77,
            "H" => 0.44,
            _ => -1
        };
        var pr = (prStr.ToUpperInvariant(), scopeChanged) switch
        {
            ("N", _) => 0.85,
            ("L", false) => 0.62,
            ("L", true) => 0.68,
            ("H", false) => 0.27,
            ("H", true) => 0.50,
            _ => -1
        };
        var ui = uiStr.ToUpperInvariant() switch
        {
            "N" => 0.85,
            "R" => 0.62,
            _ => -1
        };
        var c = ImpactMetric(cStr);
        var i = ImpactMetric(iStr);
        var a = ImpactMetric(aStr);

        if (av < 0 || ac < 0 || pr < 0 || ui < 0 || c < 0 || i < 0 || a < 0)
        {
            return false;
        }

        var iss = 1.0 - ((1.0 - c) * (1.0 - i) * (1.0 - a));
        var impact = scopeChanged
            ? (7.52 * (iss - 0.029)) - (3.25 * Math.Pow(iss - 0.02, 15))
            : 6.42 * iss;

        if (impact <= 0.0)
        {
            baseScore = 0.0;
            return true;
        }

        var exploitability = 8.22 * av * ac * pr * ui;
        var raw = scopeChanged
            ? Math.Min(1.08 * (impact + exploitability), 10.0)
            : Math.Min(impact + exploitability, 10.0);

        baseScore = CvssRoundUp(raw);
        return true;
    }

    private static double ImpactMetric(string value) => value.ToUpperInvariant() switch
    {
        "N" => 0.0,
        "L" => 0.22,
        "H" => 0.56,
        _ => -1
    };

    private static double CvssRoundUp(double input)
    {
        var intInput = (int)Math.Round(input * 100000.0, MidpointRounding.AwayFromZero);
        if (intInput % 10000 == 0)
        {
            return intInput / 100000.0;
        }

        return (Math.Floor(intInput / 10000.0) + 1.0) / 10.0;
    }

    private static int GetSeverityRank(AdvisorySeverity severity) =>
        Array.IndexOf(SeverityRankOrder, severity);

    private static IReadOnlyList<string> ExtractCveIds(OsvVulnerability vuln)
    {
        var cves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(vuln.Id))
        {
            var id = vuln.Id.Trim();
            if (CveIdRegex.IsMatch(id))
            {
                cves.Add(id.ToUpperInvariant());
            }
        }

        if (vuln.Aliases is not null)
        {
            foreach (var alias in vuln.Aliases)
            {
                if (string.IsNullOrWhiteSpace(alias))
                {
                    continue;
                }

                var trimmed = alias.Trim();
                if (CveIdRegex.IsMatch(trimmed))
                {
                    cves.Add(trimmed.ToUpperInvariant());
                }
            }
        }

        return cves.Count == 0 ? [] : cves.OrderBy(static c => c, StringComparer.Ordinal).ToList();
    }

    private static string ExtractSummary(OsvVulnerability vuln)
    {
        if (!string.IsNullOrWhiteSpace(vuln.Summary))
        {
            return vuln.Summary.Trim();
        }

        if (!string.IsNullOrWhiteSpace(vuln.Details))
        {
            var firstLine = vuln.Details
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(firstLine))
            {
                return firstLine.Length <= 240
                    ? firstLine
                    : string.Concat(firstLine.AsSpan(0, 237), "...");
            }
        }

        return $"Security advisory {vuln.Id}";
    }

    private static string ExtractPreferredReferenceUrl(OsvVulnerability vuln)
    {
        if (vuln.References is not null && vuln.References.Count > 0)
        {
            string? bestUrl = null;
            var bestPriority = int.MaxValue;

            foreach (var reference in vuln.References)
            {
                if (string.IsNullOrWhiteSpace(reference.Url))
                {
                    continue;
                }

                var url = reference.Url.Trim();
                if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
                    || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                {
                    continue;
                }

                var isAdvisory = string.Equals(reference.Type, "ADVISORY", StringComparison.OrdinalIgnoreCase);
                var isGhsa = url.Contains("github.com/advisories/", StringComparison.OrdinalIgnoreCase)
                             || url.Contains("ghsa-", StringComparison.OrdinalIgnoreCase);
                var isNvd = url.Contains("nvd.nist.gov", StringComparison.OrdinalIgnoreCase);
                var isOsv = url.Contains("osv.dev", StringComparison.OrdinalIgnoreCase);
                var isWebOrFix = string.Equals(reference.Type, "WEB", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(reference.Type, "FIX", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(reference.Type, "REPORT", StringComparison.OrdinalIgnoreCase);

                var priority = (isAdvisory, isGhsa, isNvd, isOsv, isWebOrFix) switch
                {
                    (true, true, _, _, _) => 0,
                    (true, _, true, _, _) => 1,
                    (true, _, _, _, _) => 2,
                    (false, true, _, _, _) => 3,
                    (false, _, true, _, _) => 4,
                    (false, _, _, true, _) => 5,
                    (false, _, _, _, true) => 6,
                    _ => 7
                };

                if (priority < bestPriority)
                {
                    bestPriority = priority;
                    bestUrl = url;
                    if (bestPriority == 0)
                    {
                        break;
                    }
                }
            }

            if (bestUrl is not null)
            {
                return bestUrl;
            }
        }

        return $"https://osv.dev/vulnerability/{Uri.EscapeDataString(vuln.Id)}";
    }

    private static string? ExtractLowestFixedVersion(
        OsvVulnerability vuln,
        Ecosystem ecosystem,
        string packageName,
        string currentVersion)
    {
        if (vuln.Affected is null || vuln.Affected.Count == 0)
        {
            return null;
        }

        if (!OsvSemVer.TryParse(currentVersion, out var current))
        {
            return null;
        }

        var expectedEcosystem = ToOsvEcosystem(ecosystem);
        var normalizedPackageName = packageName.Trim();

        OsvSemVer? lowestFixed = null;
        string? lowestFixedRaw = null;

        foreach (var affected in vuln.Affected)
        {
            if (affected.Package is null)
            {
                continue;
            }

            if (!string.Equals(affected.Package.Ecosystem?.Trim(), expectedEcosystem, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(affected.Package.Name?.Trim(), normalizedPackageName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (affected.Ranges is null)
            {
                continue;
            }

            foreach (var range in affected.Ranges)
            {
                if (!string.Equals(range.Type, "SEMVER", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(range.Type, "ECOSYSTEM", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (range.Events is null || range.Events.Count == 0)
                {
                    continue;
                }

                var hasIntroduced = false;
                var introducedIsZero = false;
                var introducedVersion = default(OsvSemVer);

                foreach (var ev in range.Events)
                {
                    if (!string.IsNullOrWhiteSpace(ev.Introduced))
                    {
                        var introRaw = ev.Introduced.Trim();
                        if (introRaw == "0")
                        {
                            hasIntroduced = true;
                            introducedIsZero = true;
                        }
                        else if (OsvSemVer.TryParse(introRaw, out var parsedIntro))
                        {
                            hasIntroduced = true;
                            introducedIsZero = false;
                            introducedVersion = parsedIntro;
                        }
                        else
                        {
                            hasIntroduced = false;
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(ev.Fixed))
                    {
                        if (!hasIntroduced)
                        {
                            continue;
                        }

                        var fixedRaw = ev.Fixed.Trim();
                        if (!OsvSemVer.TryParse(fixedRaw, out var parsedFixed))
                        {
                            hasIntroduced = false;
                            continue;
                        }

                        var afterIntroduced = introducedIsZero || current.CompareTo(introducedVersion) >= 0;
                        var beforeFixed = current.CompareTo(parsedFixed) < 0;

                        if (afterIntroduced && beforeFixed)
                        {
                            if (lowestFixed is null || parsedFixed.CompareTo(lowestFixed.Value) < 0)
                            {
                                lowestFixed = parsedFixed;
                                lowestFixedRaw = fixedRaw;
                            }
                        }

                        hasIntroduced = false;
                        introducedIsZero = false;
                    }
                    else if (!string.IsNullOrWhiteSpace(ev.LastAffected) || !string.IsNullOrWhiteSpace(ev.Limit))
                    {
                        hasIntroduced = false;
                        introducedIsZero = false;
                    }
                }
            }
        }

        return lowestFixedRaw;
    }

    private sealed record OsvBatchRequest(
        [property: JsonPropertyName("queries")] IReadOnlyList<OsvBatchQuery> Queries);

    private sealed record OsvBatchQuery(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("package")] OsvPackageRef Package);

    private sealed record OsvPackageRef(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("ecosystem")] string? Ecosystem);

    private sealed record OsvBatchResponse(
        [property: JsonPropertyName("results")] IReadOnlyList<OsvBatchResultItem?>? Results);

    private sealed record OsvBatchResultItem(
        [property: JsonPropertyName("vulns")] IReadOnlyList<OsvVulnStub>? Vulns);

    private sealed record OsvVulnStub(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("modified")] string? Modified);

    private sealed record OsvVulnerability(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("summary")] string? Summary,
        [property: JsonPropertyName("details")] string? Details,
        [property: JsonPropertyName("severity")] IReadOnlyList<OsvSeverityEntry>? Severity,
        [property: JsonPropertyName("database_specific")] OsvDatabaseSpecific? DatabaseSpecific,
        [property: JsonPropertyName("references")] IReadOnlyList<OsvReference>? References,
        [property: JsonPropertyName("affected")] IReadOnlyList<OsvAffected>? Affected,
        [property: JsonPropertyName("aliases")] IReadOnlyList<string>? Aliases = null);

    private sealed record OsvSeverityEntry(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("score")] string? Score);

    private sealed record OsvDatabaseSpecific(
        [property: JsonPropertyName("severity")] string? Severity);

    private sealed record OsvReference(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("url")] string? Url);

    private sealed record OsvAffected(
        [property: JsonPropertyName("package")] OsvPackageRef? Package,
        [property: JsonPropertyName("ranges")] IReadOnlyList<OsvRange>? Ranges,
        [property: JsonPropertyName("severity")] IReadOnlyList<OsvSeverityEntry>? Severity,
        [property: JsonPropertyName("database_specific")] OsvDatabaseSpecific? DatabaseSpecific);

    private sealed record OsvRange(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("events")] IReadOnlyList<OsvRangeEvent>? Events);

    private sealed record OsvRangeEvent(
        [property: JsonPropertyName("introduced")] string? Introduced,
        [property: JsonPropertyName("fixed")] string? Fixed,
        [property: JsonPropertyName("last_affected")] string? LastAffected,
        [property: JsonPropertyName("limit")] string? Limit);

    internal readonly struct OsvSemVer : IComparable<OsvSemVer>
    {
        private readonly int _major;
        private readonly int _minor;
        private readonly int _patch;
        private readonly int _revision;
        private readonly string[] _prerelease;

        private OsvSemVer(int major, int minor, int patch, int revision, string[] prerelease)
        {
            _major = major;
            _minor = minor;
            _patch = patch;
            _revision = revision;
            _prerelease = prerelease;
        }

        public static bool TryParse(string? input, out OsvSemVer version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(input))
            {
                return false;
            }

            var text = input.Trim();
            if (text.Length > 1 && (text[0] == 'v' || text[0] == 'V') && char.IsAsciiDigit(text[1]))
            {
                text = text[1..];
            }

            var buildIndex = text.IndexOf('+');
            if (buildIndex >= 0)
            {
                text = text[..buildIndex];
            }

            var prereleaseParts = Array.Empty<string>();
            var hyphenIndex = text.IndexOf('-');
            if (hyphenIndex >= 0)
            {
                var pre = text[(hyphenIndex + 1)..];
                if (pre.Length == 0)
                {
                    return false;
                }

                prereleaseParts = pre.Split('.');
                if (prereleaseParts.Any(static p => p.Length == 0))
                {
                    return false;
                }

                text = text[..hyphenIndex];
            }

            var numericParts = text.Split('.');
            if (numericParts.Length is < 1 or > 4)
            {
                return false;
            }

            Span<int> parsed = stackalloc int[4];
            for (var i = 0; i < numericParts.Length; i++)
            {
                if (!int.TryParse(numericParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                    || value < 0)
                {
                    return false;
                }

                parsed[i] = value;
            }

            version = new OsvSemVer(parsed[0], parsed[1], parsed[2], parsed[3], prereleaseParts);
            return true;
        }

        public int CompareTo(OsvSemVer other)
        {
            var cmp = _major.CompareTo(other._major);
            if (cmp != 0) return cmp;

            cmp = _minor.CompareTo(other._minor);
            if (cmp != 0) return cmp;

            cmp = _patch.CompareTo(other._patch);
            if (cmp != 0) return cmp;

            cmp = _revision.CompareTo(other._revision);
            if (cmp != 0) return cmp;

            var thisHasPre = _prerelease.Length > 0;
            var otherHasPre = other._prerelease.Length > 0;

            if (!thisHasPre && !otherHasPre) return 0;
            if (!thisHasPre) return 1;
            if (!otherHasPre) return -1;

            var minLen = Math.Min(_prerelease.Length, other._prerelease.Length);
            for (var i = 0; i < minLen; i++)
            {
                var a = _prerelease[i];
                var b = other._prerelease[i];
                if (string.Equals(a, b, StringComparison.Ordinal))
                {
                    continue;
                }

                var aIsNum = int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var aNum);
                var bIsNum = int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var bNum);

                if (aIsNum && bIsNum)
                {
                    return aNum.CompareTo(bNum);
                }

                if (aIsNum != bIsNum)
                {
                    return aIsNum ? -1 : 1;
                }

                return string.Compare(a, b, StringComparison.Ordinal);
            }

            return _prerelease.Length.CompareTo(other._prerelease.Length);
        }
    }
}
