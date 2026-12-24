using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Changelogs;

public sealed class GitHubChangelogAnalyzer : IChangelogAnalyzer, IDisposable
{
    public const string HttpClientName = "GitHub";
    public const string DefaultApiBaseUrl = "https://api.github.com";
    public const string GitHubTokenEnvironmentVariable = "GITHUB_TOKEN";

    private const string UserAgentHeaderValue = "PackageDependencyChecker/1.0";
    private const string GitHubAcceptHeader = "application/vnd.github+json";
    private const string GitHubApiVersionHeader = "X-GitHub-Api-Version";
    private const string GitHubApiVersionValue = "2022-11-28";
    private const string RateLimitRemainingHeader = "X-RateLimit-Remaining";
    private const int ReleasesPerPage = 30;
    private const int MaxTitleLength = 120;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex BreakingKeywordRegex = new(
        @"\b(?:BREAKING\s+CHANGES?|Breaking|Removed|Dropped\s+support|Migration|Incompatible|Requires\s+Node|Requires\s+\.NET)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MarkdownHeadingRegex = new(
        @"^\s{0,3}#{1,6}\s+(.+?)\s*#*\s*$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownBulletRegex = new(
        @"^\s*(?:[-*+]|\d+\.)\s+(.+)$",
        RegexOptions.Compiled);

    private static readonly Regex CodeFenceRegex = new(
        @"^\s*(?:```|~~~)",
        RegexOptions.Compiled);

    private static readonly Regex BacktickSymbolRegex = new(
        @"`([^`\r\n]+)`",
        RegexOptions.Compiled);

    private static readonly Regex BoldAsteriskRegex = new(@"\*\*([^*]+)\*\*", RegexOptions.Compiled);
    private static readonly Regex BoldUnderscoreRegex = new(@"__([^_]+)__", RegexOptions.Compiled);
    private static readonly Regex MarkdownLinkRegex = new(@"\[([^\]]+)\]\([^)]+\)", RegexOptions.Compiled);
    private static readonly Regex WhitespaceCollapseRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly Regex ScpGitHubRegex = new(
        @"^(?:[^@\s]+@)?(?:www\.)?github\.com:(?<owner>[^/\s]+)/(?<repo>[^/\s?#]+?)(?:\.git)?/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex GitHubShorthandRegex = new(
        @"^github:(?<owner>[^/\s]+)/(?<repo>[^/\s?#]+?)(?:\.git)?/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RepoSegmentRegex = new(
        @"^[A-Za-z0-9_.-]+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] GenericTagPrefixes = ["release-", "release/", "version-", "ver-"];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly AnalyzerOptions _options;
    private readonly Func<string?> _tokenProvider;
    private readonly SemaphoreSlim _throttle;

    [ActivatorUtilitiesConstructor]
    public GitHubChangelogAnalyzer(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<AnalyzerOptions> options)
        : this(httpClientFactory, cache, options, () => Environment.GetEnvironmentVariable(GitHubTokenEnvironmentVariable))
    {
    }

    public GitHubChangelogAnalyzer(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<AnalyzerOptions> options,
        Func<string?> tokenProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tokenProvider);

        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _options = options.Value;
        _tokenProvider = tokenProvider;
        _throttle = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRequests));
    }

    public async Task<ChangelogAnalysisResult> AnalyzeAsync(
        IReadOnlyCollection<ChangelogQuery> packages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packages);

        var results = new ConcurrentDictionary<string, PackageChangelogResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in packages)
        {
            results[pkg.PackageKey] = new PackageChangelogResult(pkg.PackageKey, []);
        }

        if (packages.Count == 0)
        {
            return new ChangelogAnalysisResult(
                new Dictionary<string, PackageChangelogResult>(results, StringComparer.OrdinalIgnoreCase),
                []);
        }

        var token = NormalizeToken(_tokenProvider());
        var hasToken = token is not null;
        var scanState = new ScanState();

        var directCandidates = new List<(ChangelogQuery Query, GitHubRepository Repo)>();
        var transitiveMajorCandidates = new List<(ChangelogQuery Query, GitHubRepository Repo)>();

        foreach (var pkg in packages)
        {
            if (pkg.SemVerJump is SemVerJump.None or SemVerJump.Patch or SemVerJump.Prerelease)
            {
                continue;
            }

            if (!TryParseGitHubRepository(pkg.RepositoryUrl, out var repo))
            {
                continue;
            }

            if (pkg.IsDirect && pkg.SemVerJump is SemVerJump.Minor or SemVerJump.Major)
            {
                directCandidates.Add((pkg, repo));
            }
            else if (!pkg.IsDirect && pkg.SemVerJump == SemVerJump.Major)
            {
                transitiveMajorCandidates.Add((pkg, repo));
            }
        }

        // Prioritize direct Major jumps ahead of direct Minor jumps, then deterministic name order.
        directCandidates.Sort(static (a, b) =>
        {
            var jumpCmp = GetJumpPriority(b.Query.SemVerJump).CompareTo(GetJumpPriority(a.Query.SemVerJump));
            if (jumpCmp != 0)
            {
                return jumpCmp;
            }

            return string.Compare(a.Query.Name, b.Query.Name, StringComparison.OrdinalIgnoreCase);
        });

        transitiveMajorCandidates.Sort(static (a, b) =>
            string.Compare(a.Query.Name, b.Query.Name, StringComparison.OrdinalIgnoreCase));

        var httpClient = _httpClientFactory.CreateClient(HttpClientName);

        // Phase 1: Always complete direct Minor/Major lookups before starting any transitive lookups.
        if (directCandidates.Count > 0)
        {
            var directTasks = directCandidates.Select(candidate =>
                ProcessCandidateAsync(httpClient, candidate.Query, candidate.Repo, token, scanState, results, cancellationToken));

            await Task.WhenAll(directTasks).ConfigureAwait(false);
        }

        // Phase 2: Transitive Major-jump lookups only when GITHUB_TOKEN is configured, capped by options.
        if (transitiveMajorCandidates.Count > 0)
        {
            if (!hasToken)
            {
                scanState.Warnings.Add(new AnalysisWarning(
                    Code: WarningCode.GitHubTransitiveSkipped,
                    Stage: AnalysisStage.Changelogs,
                    Message: $"Skipped changelog lookups for {transitiveMajorCandidates.Count} transitive major-jump package(s) because {GitHubTokenEnvironmentVariable} is not configured."));
            }
            else
            {
                var maxTransitive = Math.Max(0, _options.MaxTransitiveChangelogLookups);
                var skippedCount = Math.Max(0, transitiveMajorCandidates.Count - maxTransitive);

                if (skippedCount > 0)
                {
                    scanState.Warnings.Add(new AnalysisWarning(
                        Code: WarningCode.GitHubTransitiveSkipped,
                        Stage: AnalysisStage.Changelogs,
                        Message: $"Skipped changelog lookups for {skippedCount} transitive major-jump package(s) due to MaxTransitiveChangelogLookups cap ({maxTransitive})."));
                }

                var selectedTransitive = transitiveMajorCandidates.Take(maxTransitive).ToList();
                if (selectedTransitive.Count > 0 && !scanState.IsRateLimited)
                {
                    var transitiveTasks = selectedTransitive.Select(candidate =>
                        ProcessCandidateAsync(httpClient, candidate.Query, candidate.Repo, token, scanState, results, cancellationToken));

                    await Task.WhenAll(transitiveTasks).ConfigureAwait(false);
                }
            }
        }

        return new ChangelogAnalysisResult(
            new Dictionary<string, PackageChangelogResult>(results, StringComparer.OrdinalIgnoreCase),
            scanState.Warnings.ToList());
    }

    public void Dispose()
    {
        _throttle.Dispose();
    }

    public static bool TryParseGitHubRepository(string? repositoryUrl, out GitHubRepository repository)
    {
        repository = default;
        if (string.IsNullOrWhiteSpace(repositoryUrl))
        {
            return false;
        }

        var trimmed = repositoryUrl.Trim();

        var scpMatch = ScpGitHubRegex.Match(trimmed);
        if (scpMatch.Success)
        {
            return TryCreateRepository(
                scpMatch.Groups["owner"].Value,
                scpMatch.Groups["repo"].Value,
                out repository);
        }

        var shorthandMatch = GitHubShorthandRegex.Match(trimmed);
        if (shorthandMatch.Success)
        {
            return TryCreateRepository(
                shorthandMatch.Groups["owner"].Value,
                shorthandMatch.Groups["repo"].Value,
                out repository);
        }

        // Normalize git+https://, git+http://, git+ssh://, git:// to a standard scheme Uri understands.
        var normalized = trimmed;
        if (normalized.StartsWith("git+", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[4..];
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme is not ("https" or "http" or "git" or "ssh"))
        {
            return false;
        }

        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (segments.Length < 2)
        {
            return false;
        }

        return TryCreateRepository(segments[0], segments[1], out repository);
    }

    private static bool TryCreateRepository(string rawOwner, string rawRepo, out GitHubRepository repository)
    {
        repository = default;
        var owner = rawOwner.Trim();
        var repo = rawRepo.Trim();

        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            repo = repo[..^4];
        }

        if (string.IsNullOrWhiteSpace(owner)
            || string.IsNullOrWhiteSpace(repo)
            || owner is "." or ".."
            || repo is "." or ".."
            || !RepoSegmentRegex.IsMatch(owner)
            || !RepoSegmentRegex.IsMatch(repo))
        {
            return false;
        }

        repository = new GitHubRepository(owner, repo);
        return true;
    }

    private async Task ProcessCandidateAsync(
        HttpClient httpClient,
        ChangelogQuery query,
        GitHubRepository repo,
        string? token,
        ScanState scanState,
        ConcurrentDictionary<string, PackageChangelogResult> results,
        CancellationToken cancellationToken)
    {
        var releases = await GetReleasesAsync(httpClient, repo, token, scanState, cancellationToken)
            .ConfigureAwait(false);

        if (releases is null || releases.Count == 0)
        {
            results[query.PackageKey] = new PackageChangelogResult(
                query.PackageKey,
                [],
                repo.ReleasesPageUrl);
            return;
        }

        var matchedReleases = FilterReleases(releases, query.Name, query.CurrentVersion, query.LatestVersion);
        if (matchedReleases.Count == 0)
        {
            results[query.PackageKey] = new PackageChangelogResult(
                query.PackageKey,
                [],
                repo.ReleasesPageUrl);
            return;
        }

        var breakingChanges = new List<BreakingChangeItem>();
        foreach (var (release, parsedVersion) in matchedReleases)
        {
            var sourceUrl = !string.IsNullOrWhiteSpace(release.HtmlUrl)
                ? release.HtmlUrl.Trim()
                : repo.ReleasesPageUrl;

            var items = ExtractBreakingChanges(release.Body, parsedVersion.NormalizedText, sourceUrl);
            breakingChanges.AddRange(items);
        }

        var releaseNotesUrl = matchedReleases
            .Select(static r => r.Release.HtmlUrl)
            .FirstOrDefault(static url => !string.IsNullOrWhiteSpace(url))
            ?.Trim()
            ?? repo.ReleasesPageUrl;

        results[query.PackageKey] = new PackageChangelogResult(
            query.PackageKey,
            breakingChanges,
            releaseNotesUrl);
    }

    private async Task<IReadOnlyList<GitHubRelease>?> GetReleasesAsync(
        HttpClient httpClient,
        GitHubRepository repo,
        string? token,
        ScanState scanState,
        CancellationToken cancellationToken)
    {
        var repoKey = repo.CacheKey;
        if (_options.PackageCacheTtlMinutes > 0
            && _cache.TryGetValue<IReadOnlyList<GitHubRelease>>(repoKey, out var cached)
            && cached is not null)
        {
            return cached;
        }

        if (scanState.IsRateLimited)
        {
            return null;
        }

        // Deduplicate concurrent in-flight fetches for the same GitHub repo within this scan.
        var lazyFetch = scanState.InFlightRepos.GetOrAdd(
            repoKey,
            _ => new Lazy<Task<IReadOnlyList<GitHubRelease>?>>(
                () => FetchReleasesFromApiAsync(httpClient, repo, token, scanState, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));

        return await lazyFetch.Value.ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<GitHubRelease>?> FetchReleasesFromApiAsync(
        HttpClient httpClient,
        GitHubRepository repo,
        string? token,
        ScanState scanState,
        CancellationToken cancellationToken)
    {
        if (scanState.IsRateLimited)
        {
            return null;
        }

        await _throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (scanState.IsRateLimited)
            {
                return null;
            }

            // Re-check cache after acquiring semaphore in case another scan populated it.
            if (_options.PackageCacheTtlMinutes > 0
                && _cache.TryGetValue<IReadOnlyList<GitHubRelease>>(repo.CacheKey, out var cached)
                && cached is not null)
            {
                return cached;
            }

            var url = $"{DefaultApiBaseUrl}/repos/{Uri.EscapeDataString(repo.Owner)}/{Uri.EscapeDataString(repo.Repo)}/releases?per_page={ReleasesPerPage}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(UserAgentHeaderValue);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(GitHubAcceptHeader));
            request.Headers.TryAddWithoutValidation(GitHubApiVersionHeader, GitHubApiVersionValue);

            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (IsRateLimitedResponse(response))
            {
                TripRateLimitBreaker(scanState, response);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var releases = await response.Content
                .ReadFromJsonAsync<List<GitHubRelease>>(JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<GitHubRelease> result = releases ?? [];
            if (_options.PackageCacheTtlMinutes > 0)
            {
                _cache.Set(
                    repo.CacheKey,
                    result,
                    TimeSpan.FromMinutes(_options.PackageCacheTtlMinutes));
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException or FormatException)
        {
            // Never include credentials or raw authorization header details.
            return null;
        }
        finally
        {
            _throttle.Release();
        }
    }

    private static bool IsRateLimitedResponse(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        if (response.StatusCode == HttpStatusCode.Forbidden
            && response.Headers.TryGetValues(RateLimitRemainingHeader, out var values))
        {
            return values.Any(static v => string.Equals(v.Trim(), "0", StringComparison.Ordinal));
        }

        return false;
    }

    private static void TripRateLimitBreaker(ScanState scanState, HttpResponseMessage response)
    {
        if (!scanState.TryTripRateLimit())
        {
            return;
        }

        var statusCode = (int)response.StatusCode;
        var message = statusCode == (int)HttpStatusCode.TooManyRequests
            ? "GitHub API rate limit exceeded (HTTP 429). Remaining changelog lookups were skipped for this scan."
            : "GitHub API rate limit exhausted (HTTP 403, X-RateLimit-Remaining: 0). Remaining changelog lookups were skipped for this scan.";

        scanState.Warnings.Add(new AnalysisWarning(
            Code: WarningCode.GitHubRateLimited,
            Stage: AnalysisStage.Changelogs,
            Message: message));
    }

    private static List<(GitHubRelease Release, ChangelogSemVer Version)> FilterReleases(
        IReadOnlyList<GitHubRelease> releases,
        string packageName,
        string currentVersionText,
        string latestVersionText)
    {
        if (!ChangelogSemVer.TryParse(currentVersionText, out var currentVersion)
            || !ChangelogSemVer.TryParse(latestVersionText, out var latestVersion))
        {
            return [];
        }

        if (currentVersion.CompareTo(latestVersion) >= 0)
        {
            return [];
        }

        var allowPrerelease = currentVersion.IsPrerelease || latestVersion.IsPrerelease;
        var matched = new List<(GitHubRelease Release, ChangelogSemVer Version)>();

        foreach (var release in releases)
        {
            if (release.Draft)
            {
                continue;
            }

            if (release.Prerelease && !allowPrerelease)
            {
                continue;
            }

            if (!TryExtractTagVersion(release.TagName, packageName, out var tagVersion))
            {
                continue;
            }

            if (tagVersion.IsPrerelease && !allowPrerelease)
            {
                continue;
            }

            if (tagVersion.CompareTo(currentVersion) > 0 && tagVersion.CompareTo(latestVersion) <= 0)
            {
                matched.Add((release, tagVersion));
            }
        }

        matched.Sort(static (a, b) => b.Version.CompareTo(a.Version));
        return matched;
    }

    private static bool TryExtractTagVersion(string? tagName, string packageName, out ChangelogSemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return false;
        }

        var tag = tagName.Trim();

        // Direct version tag: "1.2.3", "v1.2.3", "V1.2.3".
        if (ChangelogSemVer.TryParse(tag, out version))
        {
            return true;
        }

        // Package-scoped monorepo tags: "{pkg}@1.2.3", "{pkg}@v1.2.3", "{pkg}/v1.2.3", "{pkg}-1.2.3".
        if (!string.IsNullOrWhiteSpace(packageName))
        {
            var pkg = packageName.Trim();
            if (tag.StartsWith(pkg, StringComparison.OrdinalIgnoreCase) && tag.Length > pkg.Length)
            {
                var separator = tag[pkg.Length];
                if (separator is '@' or '/' or '-' or '_')
                {
                    var candidate = tag[(pkg.Length + 1)..];
                    if (ChangelogSemVer.TryParse(candidate, out version))
                    {
                        return true;
                    }
                }
            }
        }

        // Cautious generic release prefixes: "release-1.2.3", "release/v1.2.3", "version-1.2.3", "ver-1.2.3".
        foreach (var prefix in GenericTagPrefixes)
        {
            if (tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var candidate = tag[prefix.Length..];
                if (ChangelogSemVer.TryParse(candidate, out version))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static IReadOnlyList<BreakingChangeItem> ExtractBreakingChanges(
        string? markdownBody,
        string version,
        string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(markdownBody))
        {
            return [];
        }

        var items = new List<BreakingChangeItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var lines = markdownBody.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inCodeFence = false;
        var inBreakingSection = false;
        string? currentHeading = null;
        var emittedForBreakingHeading = false;
        var pendingSectionLines = new List<string>();

        void FlushEmptyBreakingHeading()
        {
            if (!inBreakingSection || emittedForBreakingHeading || string.IsNullOrWhiteSpace(currentHeading))
            {
                return;
            }

            var descriptionText = pendingSectionLines.Count > 0
                ? string.Join(' ', pendingSectionLines)
                : currentHeading;

            AddItem(
                items,
                seen,
                version,
                TruncateTitle(CleanMarkdownFormatting(currentHeading)),
                CleanMarkdownFormatting(descriptionText),
                ExtractBacktickedSymbols(pendingSectionLines.Count > 0
                    ? $"{currentHeading}\n{string.Join('\n', pendingSectionLines)}"
                    : currentHeading),
                sourceUrl);

            emittedForBreakingHeading = true;
            pendingSectionLines.Clear();
        }

        foreach (var rawLine in lines)
        {
            if (CodeFenceRegex.IsMatch(rawLine))
            {
                inCodeFence = !inCodeFence;
                continue;
            }

            if (inCodeFence)
            {
                continue;
            }

            var headingMatch = MarkdownHeadingRegex.Match(rawLine);
            if (headingMatch.Success)
            {
                FlushEmptyBreakingHeading();

                var headingText = headingMatch.Groups[1].Value.Trim();
                currentHeading = headingText;
                inBreakingSection = BreakingKeywordRegex.IsMatch(headingText);
                emittedForBreakingHeading = false;
                pendingSectionLines.Clear();
                continue;
            }

            var bulletMatch = MarkdownBulletRegex.Match(rawLine);
            if (bulletMatch.Success)
            {
                var bulletText = bulletMatch.Groups[1].Value.Trim();
                if (inBreakingSection || BreakingKeywordRegex.IsMatch(bulletText))
                {
                    var cleaned = CleanMarkdownFormatting(bulletText);
                    var symbols = ExtractBacktickedSymbols(bulletText);

                    AddItem(
                        items,
                        seen,
                        version,
                        TruncateTitle(cleaned),
                        cleaned,
                        symbols,
                        sourceUrl);

                    if (inBreakingSection)
                    {
                        emittedForBreakingHeading = true;
                        pendingSectionLines.Clear();
                    }
                }

                continue;
            }

            if (inBreakingSection && !emittedForBreakingHeading)
            {
                var trimmed = rawLine.Trim();
                if (trimmed.Length > 0)
                {
                    pendingSectionLines.Add(trimmed);
                }
            }
        }

        FlushEmptyBreakingHeading();
        return items;
    }

    private static void AddItem(
        List<BreakingChangeItem> items,
        HashSet<string> seen,
        string version,
        string title,
        string description,
        IReadOnlyList<string> symbols,
        string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(description))
        {
            return;
        }

        var dedupeKey = $"{version}|{description}";
        if (!seen.Add(dedupeKey))
        {
            return;
        }

        items.Add(new BreakingChangeItem(
            Version: version,
            Title: title,
            Description: description,
            MatchedSymbols: symbols,
            SourceUrl: sourceUrl));
    }

    private static IReadOnlyList<string> ExtractBacktickedSymbols(string text)
    {
        var matches = BacktickSymbolRegex.Matches(text);
        if (matches.Count == 0)
        {
            return [];
        }

        var symbols = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in matches)
        {
            var symbol = match.Groups[1].Value.Trim();
            if (symbol.Length > 0 && seen.Add(symbol))
            {
                symbols.Add(symbol);
            }
        }

        return symbols;
    }

    private static string CleanMarkdownFormatting(string text)
    {
        var cleaned = text.Trim();
        cleaned = BoldAsteriskRegex.Replace(cleaned, "$1");
        cleaned = BoldUnderscoreRegex.Replace(cleaned, "$1");
        cleaned = MarkdownLinkRegex.Replace(cleaned, "$1");
        cleaned = cleaned.Replace("`", string.Empty, StringComparison.Ordinal);
        cleaned = WhitespaceCollapseRegex.Replace(cleaned, " ").Trim();
        return cleaned;
    }

    private static string TruncateTitle(string text)
    {
        if (text.Length <= MaxTitleLength)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, MaxTitleLength - 3).TrimEnd(), "...");
    }

    private static int GetJumpPriority(SemVerJump jump) => jump switch
    {
        SemVerJump.Major => 2,
        SemVerJump.Minor => 1,
        _ => 0
    };

    private static string? NormalizeToken(string? rawToken) =>
        string.IsNullOrWhiteSpace(rawToken) ? null : rawToken.Trim();

    public readonly record struct GitHubRepository(string Owner, string Repo)
    {
        public string CacheKey => $"github:releases:{Owner.ToLowerInvariant()}/{Repo.ToLowerInvariant()}";
        public string ReleasesPageUrl => $"https://github.com/{Owner}/{Repo}/releases";
    }

    private sealed class ScanState
    {
        private int _rateLimited;

        public bool IsRateLimited => Volatile.Read(ref _rateLimited) != 0;
        public ConcurrentBag<AnalysisWarning> Warnings { get; } = [];
        public ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<GitHubRelease>?>>> InFlightRepos { get; } =
            new(StringComparer.Ordinal);

        public bool TryTripRateLimit() => Interlocked.CompareExchange(ref _rateLimited, 1, 0) == 0;
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease);

    private readonly struct ChangelogSemVer : IComparable<ChangelogSemVer>
    {
        private readonly int _major;
        private readonly int _minor;
        private readonly int _patch;
        private readonly int _revision;
        private readonly string[] _prerelease;

        public string NormalizedText { get; }
        public bool IsPrerelease => _prerelease.Length > 0;

        private ChangelogSemVer(int major, int minor, int patch, int revision, string[] prerelease, string normalizedText)
        {
            _major = major;
            _minor = minor;
            _patch = patch;
            _revision = revision;
            _prerelease = prerelease;
            NormalizedText = normalizedText;
        }

        public static bool TryParse(string? input, out ChangelogSemVer version)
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

            var normalizedText = text;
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
            if (numericParts.Length is < 2 or > 4)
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

            version = new ChangelogSemVer(parsed[0], parsed[1], parsed[2], parsed[3], prereleaseParts, normalizedText);
            return true;
        }

        public int CompareTo(ChangelogSemVer other)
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
