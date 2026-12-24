using System.Collections.Concurrent;
using System.Net;
using System.Text;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Changelogs;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.Changelogs;

public sealed class GitHubChangelogAnalyzerTests
{
    [Theory]
    [InlineData("https://github.com/facebook/react", "facebook", "react")]
    [InlineData("https://github.com/facebook/react/", "facebook", "react")]
    [InlineData("https://github.com/facebook/react.git", "facebook", "react")]
    [InlineData("http://www.github.com/dotnet/runtime.git", "dotnet", "runtime")]
    [InlineData("git+https://github.com/expressjs/express.git", "expressjs", "express")]
    [InlineData("git+http://github.com/expressjs/express.git", "expressjs", "express")]
    [InlineData("git://github.com/lodash/lodash.git", "lodash", "lodash")]
    [InlineData("ssh://git@github.com/axios/axios.git", "axios", "axios")]
    [InlineData("git+ssh://git@github.com/serde-rs/serde.git", "serde-rs", "serde")]
    [InlineData("git@github.com:vercel/next.js.git", "vercel", "next.js")]
    [InlineData("git@github.com:vercel/next.js", "vercel", "next.js")]
    [InlineData("github:vitejs/vite", "vitejs", "vite")]
    [InlineData("https://github.com/babel/babel/tree/main/packages/babel-core#readme", "babel", "babel")]
    public void TryParseGitHubRepository_NormalizesValidGitHubUrls(string url, string expectedOwner, string expectedRepo)
    {
        var parsed = GitHubChangelogAnalyzer.TryParseGitHubRepository(url, out var repo);

        Assert.True(parsed);
        Assert.Equal(expectedOwner, repo.Owner);
        Assert.Equal(expectedRepo, repo.Repo);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://gitlab.com/owner/repo")]
    [InlineData("https://bitbucket.org/owner/repo.git")]
    [InlineData("https://github.com.evil.com/owner/repo")]
    [InlineData("https://evilgithub.com/owner/repo")]
    [InlineData("https://github.com/only-owner")]
    [InlineData("https://github.com/../repo")]
    [InlineData("git@gitlab.com:owner/repo.git")]
    public void TryParseGitHubRepository_RejectsNonGitHubAndInvalidUrls(string? url)
    {
        var parsed = GitHubChangelogAnalyzer.TryParseGitHubRepository(url, out _);

        Assert.False(parsed);
    }

    [Fact]
    public async Task AnalyzeAsync_EmptyInput_MakesNoHttpCalls()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No HTTP calls expected."));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(handler, cache);

        var result = await analyzer.AnalyzeAsync([]);

        Assert.Empty(result.ResultsByPackage);
        Assert.Empty(result.Warnings);
        Assert.Empty(handler.RequestUrls);
    }

    [Fact]
    public async Task AnalyzeAsync_SkipsNonePatchPrereleaseAndNonGitHubPackages()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No HTTP calls expected for skipped packages."));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(handler, cache);

        var packages = new[]
        {
            Query("npm:none@1.0.0", "none", "1.0.0", "1.0.0", SemVerJump.None, isDirect: true, "https://github.com/org/none"),
            Query("npm:patch@1.0.0", "patch", "1.0.0", "1.0.1", SemVerJump.Patch, isDirect: true, "https://github.com/org/patch"),
            Query("npm:pre@1.0.0", "pre", "1.0.0", "2.0.0-beta.1", SemVerJump.Prerelease, isDirect: true, "https://github.com/org/pre"),
            Query("npm:gitlab@1.0.0", "gitlab", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://gitlab.com/org/gitlab"),
            Query("npm:missing@1.0.0", "missing", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, repositoryUrl: null)
        };

        var result = await analyzer.AnalyzeAsync(packages);

        Assert.Empty(handler.RequestUrls);
        Assert.Empty(result.Warnings);
        Assert.Equal(5, result.ResultsByPackage.Count);
        Assert.All(result.ResultsByPackage.Values, r =>
        {
            Assert.Empty(r.BreakingChanges);
            Assert.Null(r.ReleaseNotesUrl);
        });
    }

    [Fact]
    public async Task AnalyzeAsync_FiltersReleasesByVersionRangeAndHandlesMonorepoTagPrefixes()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse("""
            [
              {
                "tag_name": "v1.0.0",
                "html_url": "https://github.com/org/my-pkg/releases/tag/v1.0.0",
                "body": "- BREAKING CHANGE: should be excluded because tag == current"
              },
              {
                "tag_name": "v1.5.0",
                "html_url": "https://github.com/org/my-pkg/releases/tag/v1.5.0",
                "body": "- Removed `oldHelper()` from exports"
              },
              {
                "tag_name": "my-pkg@2.0.0",
                "html_url": "https://github.com/org/my-pkg/releases/tag/my-pkg%402.0.0",
                "body": "### Breaking Changes\n- Dropped support for `Node16`."
              },
              {
                "tag_name": "other-pkg@1.8.0",
                "html_url": "https://github.com/org/my-pkg/releases/tag/other-pkg%401.8.0",
                "body": "- BREAKING CHANGE: belongs to a different monorepo package"
              },
              {
                "tag_name": "v2.0.0-rc.1",
                "prerelease": true,
                "html_url": "https://github.com/org/my-pkg/releases/tag/v2.0.0-rc.1",
                "body": "- BREAKING CHANGE: prerelease should be excluded"
              },
              {
                "tag_name": "v1.9.0",
                "draft": true,
                "html_url": "https://github.com/org/my-pkg/releases/tag/v1.9.0",
                "body": "- BREAKING CHANGE: draft should be excluded"
              },
              {
                "tag_name": "v2.1.0",
                "html_url": "https://github.com/org/my-pkg/releases/tag/v2.1.0",
                "body": "- BREAKING CHANGE: above latest version"
              }
            ]
            """)));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(handler, cache);

        var result = await analyzer.AnalyzeAsync(
        [
            Query("npm:my-pkg@1.0.0", "my-pkg", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/my-pkg")
        ]);

        var pkgResult = result.ResultsByPackage["npm:my-pkg@1.0.0"];
        Assert.Equal("https://github.com/org/my-pkg/releases/tag/my-pkg%402.0.0", pkgResult.ReleaseNotesUrl);
        Assert.Equal(2, pkgResult.BreakingChanges.Count);

        var v2 = pkgResult.BreakingChanges[0];
        Assert.Equal("2.0.0", v2.Version);
        Assert.Contains("Node16", v2.MatchedSymbols);
        Assert.Equal("https://github.com/org/my-pkg/releases/tag/my-pkg%402.0.0", v2.SourceUrl);

        var v15 = pkgResult.BreakingChanges[1];
        Assert.Equal("1.5.0", v15.Version);
        Assert.Contains("oldHelper()", v15.MatchedSymbols);
        Assert.Equal("https://github.com/org/my-pkg/releases/tag/v1.5.0", v15.SourceUrl);
    }

    [Fact]
    public void ExtractBreakingChanges_DetectsAllKeywordsSymbolsAndIgnoresCodeFences()
    {
        const string markdown = """
            ## New Features
            - Added `coolFeature()` helper
            ```js
            // BREAKING CHANGE: `notASymbol` inside fenced code block
            ```

            ## Breaking Changes
            - Renamed `createClient()` to `buildClient()`

            ## Notes
            - **BREAKING CHANGE**: Removed `legacyMiddleware` and `oldOption`
            - Dropped support for `net6.0`
            - Migration guide: replace `useOld()` with `useNew()`
            - Incompatible with `PluginV1`
            - Requires Node >= 20 (`engines.node`)
            - Requires .NET 8 (`net8.0`)

            ## Migration
            Update configuration keys `host` and `port` before upgrading.
            """;

        var items = GitHubChangelogAnalyzer.ExtractBreakingChanges(
            markdown,
            "3.0.0",
            "https://github.com/org/pkg/releases/tag/v3.0.0");

        Assert.Equal(8, items.Count);
        Assert.All(items, item =>
        {
            Assert.Equal("3.0.0", item.Version);
            Assert.Equal("https://github.com/org/pkg/releases/tag/v3.0.0", item.SourceUrl);
            Assert.False(string.IsNullOrWhiteSpace(item.Title));
            Assert.False(string.IsNullOrWhiteSpace(item.Description));
        });

        Assert.Contains(items, i => i.MatchedSymbols.Contains("createClient()") && i.MatchedSymbols.Contains("buildClient()"));
        Assert.Contains(items, i => i.MatchedSymbols.Contains("legacyMiddleware") && i.MatchedSymbols.Contains("oldOption"));
        Assert.Contains(items, i => i.MatchedSymbols.Contains("net6.0"));
        Assert.Contains(items, i => i.MatchedSymbols.Contains("useOld()") && i.MatchedSymbols.Contains("useNew()"));
        Assert.Contains(items, i => i.MatchedSymbols.Contains("PluginV1"));
        Assert.Contains(items, i => i.MatchedSymbols.Contains("engines.node"));
        Assert.Contains(items, i => i.MatchedSymbols.Contains("net8.0"));
        Assert.Contains(items, i => i.MatchedSymbols.Contains("host") && i.MatchedSymbols.Contains("port"));
        Assert.DoesNotContain(items, i => i.MatchedSymbols.Contains("notASymbol") || i.MatchedSymbols.Contains("coolFeature()"));
    }

    [Fact]
    public async Task AnalyzeAsync_PrioritizesDirectMinorAndMajorBeforeTransitiveMajor()
    {
        var requestOrder = new ConcurrentQueue<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            requestOrder.Enqueue(req.RequestUri!.AbsolutePath);
            return Task.FromResult(JsonResponse("[]"));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(handler, cache, token: "ghp_test_token", maxConcurrentRequests: 1);

        var packages = new[]
        {
            Query("npm:trans-major@1.0.0", "trans-major", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: false, "https://github.com/org/trans-major"),
            Query("npm:trans-minor@1.0.0", "trans-minor", "1.0.0", "1.2.0", SemVerJump.Minor, isDirect: false, "https://github.com/org/trans-minor"),
            Query("npm:direct-minor@1.0.0", "direct-minor", "1.0.0", "1.3.0", SemVerJump.Minor, isDirect: true, "https://github.com/org/direct-minor"),
            Query("npm:direct-major@1.0.0", "direct-major", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/direct-major")
        };

        var result = await analyzer.AnalyzeAsync(packages);

        Assert.Equal(
            [
                "/repos/org/direct-major/releases",
                "/repos/org/direct-minor/releases",
                "/repos/org/trans-major/releases"
            ],
            requestOrder.ToArray());
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task AnalyzeAsync_WithoutToken_SkipsTransitiveAndEmitsWarning()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            Assert.Null(req.Headers.Authorization);
            Assert.NotEmpty(req.Headers.UserAgent);
            return Task.FromResult(JsonResponse("[]"));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(handler, cache, token: null);

        var packages = new[]
        {
            Query("npm:direct@1.0.0", "direct", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/direct"),
            Query("npm:trans-1@1.0.0", "trans-1", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: false, "https://github.com/org/trans-1"),
            Query("npm:trans-2@1.0.0", "trans-2", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: false, "https://github.com/org/trans-2")
        };

        var result = await analyzer.AnalyzeAsync(packages);

        var url = Assert.Single(handler.RequestUrls);
        Assert.Equal("https://api.github.com/repos/org/direct/releases?per_page=30", url);

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.GitHubTransitiveSkipped, warning.Code);
        Assert.Equal(AnalysisStage.Changelogs, warning.Stage);
        Assert.Contains("2", warning.Message);
    }

    [Fact]
    public async Task AnalyzeAsync_WithToken_EnforcesTransitiveCapAndSendsBearerHeader()
    {
        const string secretToken = "ghp_super_secret_token_value_123";
        var authHeaders = new ConcurrentBag<string?>();
        var userAgents = new ConcurrentBag<string>();

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            authHeaders.Add(req.Headers.Authorization?.ToString());
            userAgents.Add(req.Headers.UserAgent.ToString());
            return Task.FromResult(JsonResponse("[]"));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(
            handler,
            cache,
            token: secretToken,
            maxTransitiveLookups: 2);

        var packages = new[]
        {
            Query("npm:trans-a@1.0.0", "trans-a", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: false, "https://github.com/org/trans-a"),
            Query("npm:trans-b@1.0.0", "trans-b", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: false, "https://github.com/org/trans-b"),
            Query("npm:trans-c@1.0.0", "trans-c", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: false, "https://github.com/org/trans-c"),
            Query("npm:trans-d@1.0.0", "trans-d", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: false, "https://github.com/org/trans-d")
        };

        var result = await analyzer.AnalyzeAsync(packages);

        Assert.Equal(2, handler.RequestUrls.Count);
        Assert.All(authHeaders, h => Assert.Equal($"Bearer {secretToken}", h));
        Assert.All(userAgents, ua => Assert.False(string.IsNullOrWhiteSpace(ua)));

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.GitHubTransitiveSkipped, warning.Code);
        Assert.Equal(AnalysisStage.Changelogs, warning.Stage);
        Assert.Contains("2", warning.Message);
        Assert.DoesNotContain(secretToken, warning.Message);
    }

    [Fact]
    public async Task AnalyzeAsync_UsesCacheAcrossCallsAndSharedMonorepoPackages()
    {
        var hitCount = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref hitCount);
            return Task.FromResult(JsonResponse("""
                [
                  {
                    "tag_name": "v2.0.0",
                    "html_url": "https://github.com/org/mono/releases/tag/v2.0.0",
                    "body": "- BREAKING CHANGE: removed `oldApi()`"
                  }
                ]
                """));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(handler, cache);

        var packages = new[]
        {
            Query("npm:pkg-a@1.0.0", "pkg-a", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/mono"),
            Query("npm:pkg-b@1.0.0", "pkg-b", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/mono.git")
        };

        var first = await analyzer.AnalyzeAsync(packages);
        var second = await analyzer.AnalyzeAsync(packages);

        Assert.Equal(1, hitCount);
        Assert.Single(first.ResultsByPackage["npm:pkg-a@1.0.0"].BreakingChanges);
        Assert.Single(first.ResultsByPackage["npm:pkg-b@1.0.0"].BreakingChanges);
        Assert.Single(second.ResultsByPackage["npm:pkg-a@1.0.0"].BreakingChanges);
    }

    [Fact]
    public async Task AnalyzeAsync_On403RateLimitExhausted_TripsCircuitBreakerAndDoesNotLeakToken()
    {
        const string secretToken = "ghp_rate_limit_secret_token";
        var callCount = 0;

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                ReasonPhrase = "rate limit exceeded"
            };
            response.Headers.Add("X-RateLimit-Remaining", "0");
            return Task.FromResult(response);
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(
            handler,
            cache,
            token: secretToken,
            maxConcurrentRequests: 1);

        var packages = new[]
        {
            Query("npm:a@1.0.0", "a", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/a"),
            Query("npm:b@1.0.0", "b", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/b"),
            Query("npm:c@1.0.0", "c", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: false, "https://github.com/org/c")
        };

        var result = await analyzer.AnalyzeAsync(packages);

        Assert.Equal(1, callCount);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.GitHubRateLimited, warning.Code);
        Assert.Equal(AnalysisStage.Changelogs, warning.Stage);
        Assert.DoesNotContain(secretToken, warning.Message);
    }

    [Fact]
    public async Task AnalyzeAsync_On429_TripsCircuitBreakerForScanOnly()
    {
        var callCount = 0;
        var shouldRateLimit = true;

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            if (shouldRateLimit)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            }

            return Task.FromResult(JsonResponse("[]"));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(handler, cache, maxConcurrentRequests: 1);

        var packages = new[]
        {
            Query("npm:a@1.0.0", "a", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/a"),
            Query("npm:b@1.0.0", "b", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/b")
        };

        var first = await analyzer.AnalyzeAsync(packages);
        Assert.Equal(1, callCount);
        Assert.Single(first.Warnings, w => w.Code == WarningCode.GitHubRateLimited);

        // Next scan gets a fresh circuit breaker and can recover.
        shouldRateLimit = false;
        var second = await analyzer.AnalyzeAsync(packages);
        Assert.Equal(3, callCount);
        Assert.Empty(second.Warnings);
    }

    [Fact]
    public async Task AnalyzeAsync_OnRegular403WithoutRateLimitHeader_DoesNotTripCircuitBreaker()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            Interlocked.Increment(ref callCount);
            if (req.RequestUri!.AbsolutePath.Contains("/org/private/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            return Task.FromResult(JsonResponse("""
                [
                  {
                    "tag_name": "v2.0.0",
                    "html_url": "https://github.com/org/public/releases/tag/v2.0.0",
                    "body": "- Breaking: changed `fn()`"
                  }
                ]
                """));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var analyzer = CreateAnalyzer(handler, cache, maxConcurrentRequests: 1);

        var result = await analyzer.AnalyzeAsync(
        [
            Query("npm:private@1.0.0", "private", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/private"),
            Query("npm:public@1.0.0", "public", "1.0.0", "2.0.0", SemVerJump.Major, isDirect: true, "https://github.com/org/public")
        ]);

        Assert.Equal(2, callCount);
        Assert.Empty(result.Warnings);
        Assert.Single(result.ResultsByPackage["npm:public@1.0.0"].BreakingChanges);
    }

    private static ChangelogQuery Query(
        string key,
        string name,
        string currentVersion,
        string latestVersion,
        SemVerJump jump,
        bool isDirect,
        string? repositoryUrl) =>
        new(
            PackageKey: key,
            Name: name,
            Ecosystem: Ecosystem.Npm,
            CurrentVersion: currentVersion,
            LatestVersion: latestVersion,
            SemVerJump: jump,
            IsDirect: isDirect,
            RepositoryUrl: repositoryUrl);

    private static GitHubChangelogAnalyzer CreateAnalyzer(
        HttpMessageHandler handler,
        IMemoryCache cache,
        string? token = null,
        int maxConcurrentRequests = 8,
        int maxTransitiveLookups = 25,
        int cacheTtlMinutes = 15)
    {
        var factory = new StubHttpClientFactory(handler);
        var options = Options.Create(new AnalyzerOptions
        {
            MaxConcurrentRequests = maxConcurrentRequests,
            MaxTransitiveChangelogLookups = maxTransitiveLookups,
            PackageCacheTtlMinutes = cacheTtlMinutes
        });

        return new GitHubChangelogAnalyzer(factory, cache, options, () => token);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public ConcurrentQueue<string> RequestUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUrls.Enqueue(request.RequestUri!.AbsoluteUri);
            return responder(request, cancellationToken);
        }
    }
}
