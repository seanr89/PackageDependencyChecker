using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Changelogs;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Health;

public sealed class PackageHealthAnalyzer : IPackageHealthAnalyzer, IDisposable
{
    public const string ScorecardHttpClientName = "OpenSsfScorecard";
    public const string ScorecardApiBaseUrl = "https://api.securityscorecards.dev/projects/github.com";
    public const string ScorecardViewerBaseUrl = "https://scorecard.dev/viewer/?uri=github.com";

    private const string UserAgentHeaderValue = "PackageDependencyChecker/1.0";
    private const string GitHubAcceptHeader = "application/vnd.github+json";
    private const string GitHubApiVersionHeader = "X-GitHub-Api-Version";
    private const string GitHubApiVersionValue = "2022-11-28";
    private const string RateLimitRemainingHeader = "X-RateLimit-Remaining";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly AnalyzerOptions _options;
    private readonly Func<string?> _tokenProvider;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _throttle;

    [ActivatorUtilitiesConstructor]
    public PackageHealthAnalyzer(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<AnalyzerOptions> options)
        : this(
            httpClientFactory,
            cache,
            options,
            () => Environment.GetEnvironmentVariable(GitHubChangelogAnalyzer.GitHubTokenEnvironmentVariable),
            TimeProvider.System)
    {
    }

    public PackageHealthAnalyzer(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<AnalyzerOptions> options,
        Func<string?> tokenProvider,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tokenProvider);

        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _options = options.Value;
        _tokenProvider = tokenProvider;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _throttle = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRequests));
    }

    public async Task<PackageHealthAnalysisResult> AnalyzeAsync(
        IReadOnlyCollection<PackageHealthQuery> packages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packages);

        if (packages.Count == 0)
        {
            return new PackageHealthAnalysisResult(
                new Dictionary<string, PackageHealth>(StringComparer.Ordinal),
                []);
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var staleCutoffUtc = _options.StaleThresholdMonths > 0
            ? nowUtc.AddMonths(-_options.StaleThresholdMonths)
            : (DateTimeOffset?)null;

        var repoByPackageKey = new Dictionary<string, GitHubChangelogAnalyzer.GitHubRepository>(StringComparer.Ordinal);
        var repoHasDirect = new Dictionary<string, (GitHubChangelogAnalyzer.GitHubRepository Repo, bool HasDirect)>(
            StringComparer.OrdinalIgnoreCase);

        if (_options.EnableExternalHealthLookups && _options.MaxHealthLookups > 0)
        {
            foreach (var pkg in packages)
            {
                if (!GitHubChangelogAnalyzer.TryParseGitHubRepository(pkg.RepositoryUrl, out var repo))
                {
                    continue;
                }

                repoByPackageKey[pkg.PackageKey] = repo;
                var normalizedKey = $"{repo.Owner}/{repo.Repo}";
                if (repoHasDirect.TryGetValue(normalizedKey, out var existing))
                {
                    if (pkg.IsDirect && !existing.HasDirect)
                    {
                        repoHasDirect[normalizedKey] = (existing.Repo, true);
                    }
                }
                else
                {
                    repoHasDirect[normalizedKey] = (repo, pkg.IsDirect);
                }
            }
        }

        var scanState = new ScanState();
        var archivedByRepo = new ConcurrentDictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        var scorecardByRepo = new ConcurrentDictionary<string, CachedScorecardHealth>(StringComparer.OrdinalIgnoreCase);

        if (repoHasDirect.Count > 0)
        {
            var selectedRepos = repoHasDirect
                .OrderByDescending(kvp => kvp.Value.HasDirect)
                .ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Take(_options.MaxHealthLookups)
                .Select(kvp => kvp.Value.Repo)
                .ToList();

            var token = NormalizeToken(_tokenProvider());
            var gitHubClient = _httpClientFactory.CreateClient(GitHubChangelogAnalyzer.HttpClientName);
            var scorecardClient = _httpClientFactory.CreateClient(ScorecardHttpClientName);

            var tasks = selectedRepos.Select(async repo =>
            {
                var repoKey = $"{repo.Owner.ToLowerInvariant()}/{repo.Repo.ToLowerInvariant()}";
                var gitHubTask = GetGitHubRepoHealthAsync(gitHubClient, repo, repoKey, token, scanState, cancellationToken);
                var scorecardTask = GetScorecardHealthAsync(scorecardClient, repo, repoKey, scanState, cancellationToken);

                await Task.WhenAll(gitHubTask, scorecardTask).ConfigureAwait(false);

                archivedByRepo[repoKey] = (await gitHubTask.ConfigureAwait(false)).IsArchived;
                scorecardByRepo[repoKey] = await scorecardTask.ConfigureAwait(false);
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        var healthByPackage = new Dictionary<string, PackageHealth>(packages.Count, StringComparer.Ordinal);
        foreach (var pkg in packages)
        {
            var isStale = staleCutoffUtc.HasValue &&
                          pkg.PublishedAtUtc.HasValue &&
                          pkg.PublishedAtUtc.Value < staleCutoffUtc.Value;

            bool? isArchived = null;
            double? score = null;
            string? scorecardUrl = null;

            if (repoByPackageKey.TryGetValue(pkg.PackageKey, out var repo))
            {
                var repoKey = $"{repo.Owner.ToLowerInvariant()}/{repo.Repo.ToLowerInvariant()}";
                if (archivedByRepo.TryGetValue(repoKey, out var archived))
                {
                    isArchived = archived;
                }

                if (scorecardByRepo.TryGetValue(repoKey, out var scorecard))
                {
                    score = scorecard.Score;
                    scorecardUrl = scorecard.ScorecardUrl;
                }
            }

            healthByPackage[pkg.PackageKey] = new PackageHealth(
                IsDeprecated: pkg.IsDeprecated,
                DeprecationMessage: pkg.IsDeprecated ? pkg.DeprecationMessage : null,
                AlternatePackage: pkg.IsDeprecated ? pkg.AlternatePackage : null,
                PublishedAtUtc: pkg.PublishedAtUtc,
                IsStale: isStale,
                IsArchived: isArchived,
                OpenSsfScore: score,
                OpenSsfScorecardUrl: scorecardUrl);
        }

        return new PackageHealthAnalysisResult(healthByPackage, scanState.Warnings.ToList());
    }

    public void Dispose()
    {
        _throttle.Dispose();
    }

    private async Task<CachedGitHubRepoHealth> GetGitHubRepoHealthAsync(
        HttpClient httpClient,
        GitHubChangelogAnalyzer.GitHubRepository repo,
        string repoKey,
        string? token,
        ScanState scanState,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"health:github-repo:{repoKey}";
        if (_options.HealthCacheTtlMinutes > 0 &&
            _cache.TryGetValue(cacheKey, out CachedGitHubRepoHealth? cached) &&
            cached is not null)
        {
            return cached;
        }

        if (scanState.IsGitHubRateLimited)
        {
            return CachedGitHubRepoHealth.Unknown;
        }

        var lazy = scanState.InFlightGitHub.GetOrAdd(
            cacheKey,
            _ => new Lazy<Task<CachedGitHubRepoHealth>>(
                () => FetchGitHubRepoHealthAsync(httpClient, repo, cacheKey, token, scanState, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));

        return await lazy.Value.ConfigureAwait(false);
    }

    private async Task<CachedGitHubRepoHealth> FetchGitHubRepoHealthAsync(
        HttpClient httpClient,
        GitHubChangelogAnalyzer.GitHubRepository repo,
        string cacheKey,
        string? token,
        ScanState scanState,
        CancellationToken cancellationToken)
    {
        if (scanState.IsGitHubRateLimited)
        {
            return CachedGitHubRepoHealth.Unknown;
        }

        await _throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (scanState.IsGitHubRateLimited)
            {
                return CachedGitHubRepoHealth.Unknown;
            }

            if (_options.HealthCacheTtlMinutes > 0 &&
                _cache.TryGetValue(cacheKey, out CachedGitHubRepoHealth? cached) &&
                cached is not null)
            {
                return cached;
            }

            var url = $"{GitHubChangelogAnalyzer.DefaultApiBaseUrl}/repos/{Uri.EscapeDataString(repo.Owner)}/{Uri.EscapeDataString(repo.Repo)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(UserAgentHeaderValue);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(GitHubAcceptHeader));
            request.Headers.TryAddWithoutValidation(GitHubApiVersionHeader, GitHubApiVersionValue);

            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (IsGitHubRateLimitedResponse(response))
            {
                TripGitHubRateLimitBreaker(scanState, response);
                return CachedGitHubRepoHealth.Unknown;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                SetCacheIfEnabled(cacheKey, CachedGitHubRepoHealth.Unknown);
                return CachedGitHubRepoHealth.Unknown;
            }

            if (!response.IsSuccessStatusCode)
            {
                return CachedGitHubRepoHealth.Unknown;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            bool? isArchived = null;
            if (doc.RootElement.TryGetProperty("archived", out var archivedEl) &&
                (archivedEl.ValueKind == JsonValueKind.True || archivedEl.ValueKind == JsonValueKind.False))
            {
                isArchived = archivedEl.GetBoolean();
            }

            var result = new CachedGitHubRepoHealth(isArchived);
            SetCacheIfEnabled(cacheKey, result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException or FormatException)
        {
            // Degrade cleanly without leaking credentials or failing the scan.
            return CachedGitHubRepoHealth.Unknown;
        }
        finally
        {
            _throttle.Release();
        }
    }

    private async Task<CachedScorecardHealth> GetScorecardHealthAsync(
        HttpClient httpClient,
        GitHubChangelogAnalyzer.GitHubRepository repo,
        string repoKey,
        ScanState scanState,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"health:scorecard:{repoKey}";
        if (_options.HealthCacheTtlMinutes > 0 &&
            _cache.TryGetValue(cacheKey, out CachedScorecardHealth? cached) &&
            cached is not null)
        {
            return cached;
        }

        if (scanState.IsScorecardRateLimited)
        {
            return CachedScorecardHealth.Empty;
        }

        var lazy = scanState.InFlightScorecard.GetOrAdd(
            cacheKey,
            _ => new Lazy<Task<CachedScorecardHealth>>(
                () => FetchScorecardHealthAsync(httpClient, repo, cacheKey, scanState, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));

        return await lazy.Value.ConfigureAwait(false);
    }

    private async Task<CachedScorecardHealth> FetchScorecardHealthAsync(
        HttpClient httpClient,
        GitHubChangelogAnalyzer.GitHubRepository repo,
        string cacheKey,
        ScanState scanState,
        CancellationToken cancellationToken)
    {
        if (scanState.IsScorecardRateLimited)
        {
            return CachedScorecardHealth.Empty;
        }

        await _throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (scanState.IsScorecardRateLimited)
            {
                return CachedScorecardHealth.Empty;
            }

            if (_options.HealthCacheTtlMinutes > 0 &&
                _cache.TryGetValue(cacheKey, out CachedScorecardHealth? cached) &&
                cached is not null)
            {
                return cached;
            }

            var escapedOwner = Uri.EscapeDataString(repo.Owner);
            var escapedRepo = Uri.EscapeDataString(repo.Repo);
            var url = $"{ScorecardApiBaseUrl}/{escapedOwner}/{escapedRepo}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(UserAgentHeaderValue);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                SetCacheIfEnabled(cacheKey, CachedScorecardHealth.Empty);
                return CachedScorecardHealth.Empty;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TripScorecardRateLimitBreaker(scanState);
                return CachedScorecardHealth.Empty;
            }

            if (!response.IsSuccessStatusCode)
            {
                AddScorecardUnavailableWarning(scanState);
                return CachedScorecardHealth.Empty;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            double? score = null;
            string? viewerUrl = null;
            if (doc.RootElement.TryGetProperty("score", out var scoreEl) &&
                scoreEl.ValueKind == JsonValueKind.Number &&
                scoreEl.TryGetDouble(out var rawScore) &&
                double.IsFinite(rawScore) &&
                rawScore is >= 0 and <= 10)
            {
                score = Math.Round(rawScore, 1, MidpointRounding.AwayFromZero);
                viewerUrl = $"{ScorecardViewerBaseUrl}/{escapedOwner}/{escapedRepo}";
            }

            var result = new CachedScorecardHealth(score, viewerUrl);
            SetCacheIfEnabled(cacheKey, result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException or FormatException)
        {
            AddScorecardUnavailableWarning(scanState);
            return CachedScorecardHealth.Empty;
        }
        finally
        {
            _throttle.Release();
        }
    }

    private void SetCacheIfEnabled<T>(string cacheKey, T value)
    {
        if (_options.HealthCacheTtlMinutes > 0)
        {
            _cache.Set(
                cacheKey,
                value,
                TimeSpan.FromMinutes(_options.HealthCacheTtlMinutes));
        }
    }

    private static bool IsGitHubRateLimitedResponse(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        if (response.StatusCode == HttpStatusCode.Forbidden &&
            response.Headers.TryGetValues(RateLimitRemainingHeader, out var values))
        {
            return values.Any(static v => string.Equals(v.Trim(), "0", StringComparison.Ordinal));
        }

        return false;
    }

    private static void TripGitHubRateLimitBreaker(ScanState scanState, HttpResponseMessage response)
    {
        if (!scanState.TryTripGitHubRateLimit())
        {
            return;
        }

        var message = response.StatusCode == HttpStatusCode.TooManyRequests
            ? "GitHub API rate limit exceeded (HTTP 429). Remaining repository archive checks were skipped for this scan."
            : "GitHub API rate limit exhausted (HTTP 403, X-RateLimit-Remaining: 0). Remaining repository archive checks were skipped for this scan.";

        scanState.Warnings.Add(new AnalysisWarning(
            Code: WarningCode.GitHubRateLimited,
            Stage: AnalysisStage.Changelogs,
            Message: message));
    }

    private static void TripScorecardRateLimitBreaker(ScanState scanState)
    {
        if (!scanState.TryTripScorecardRateLimit())
        {
            return;
        }

        scanState.Warnings.Add(new AnalysisWarning(
            Code: WarningCode.ScorecardUnavailable,
            Stage: AnalysisStage.Changelogs,
            Message: "OpenSSF Scorecard API rate limit exceeded. Remaining Scorecard lookups were skipped."));
    }

    private static void AddScorecardUnavailableWarning(ScanState scanState)
    {
        if (!scanState.TryRecordScorecardUnavailableWarning())
        {
            return;
        }

        scanState.Warnings.Add(new AnalysisWarning(
            Code: WarningCode.ScorecardUnavailable,
            Stage: AnalysisStage.Changelogs,
            Message: "OpenSSF Scorecard API was unavailable for one or more repositories; health scores were partially omitted."));
    }

    private static string? NormalizeToken(string? rawToken) =>
        string.IsNullOrWhiteSpace(rawToken) ? null : rawToken.Trim();

    private sealed record CachedGitHubRepoHealth(bool? IsArchived)
    {
        public static readonly CachedGitHubRepoHealth Unknown = new((bool?)null);
    }

    private sealed record CachedScorecardHealth(double? Score, string? ScorecardUrl)
    {
        public static readonly CachedScorecardHealth Empty = new(null, null);
    }

    private sealed class ScanState
    {
        private int _gitHubRateLimited;
        private int _scorecardRateLimited;
        private int _scorecardUnavailableWarned;

        public bool IsGitHubRateLimited => Volatile.Read(ref _gitHubRateLimited) != 0;
        public bool IsScorecardRateLimited => Volatile.Read(ref _scorecardRateLimited) != 0;
        public ConcurrentBag<AnalysisWarning> Warnings { get; } = [];

        public ConcurrentDictionary<string, Lazy<Task<CachedGitHubRepoHealth>>> InFlightGitHub { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public ConcurrentDictionary<string, Lazy<Task<CachedScorecardHealth>>> InFlightScorecard { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public bool TryTripGitHubRateLimit() => Interlocked.CompareExchange(ref _gitHubRateLimited, 1, 0) == 0;
        public bool TryTripScorecardRateLimit() => Interlocked.CompareExchange(ref _scorecardRateLimited, 1, 0) == 0;
        public bool TryRecordScorecardUnavailableWarning() => Interlocked.CompareExchange(ref _scorecardUnavailableWarned, 1, 0) == 0;
    }
}
