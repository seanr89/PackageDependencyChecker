using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Health;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.Health;

public sealed class PackageHealthAnalyzerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnalyzeAsync_ComputesStalenessAgainstConfigurableThreshold()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No HTTP calls expected when external lookups disabled."));

        var analyzer = CreateAnalyzer(
            handler,
            new AnalyzerOptions
            {
                StaleThresholdMonths = 24,
                EnableExternalHealthLookups = false
            });

        var result = await analyzer.AnalyzeAsync(
        [
            new PackageHealthQuery(
                "npm:stale@1.0.0", "stale", Ecosystem.Npm, true,
                false, null, null,
                PublishedAtUtc: FixedNow.AddMonths(-25),
                RepositoryUrl: "https://github.com/org/stale"),
            new PackageHealthQuery(
                "npm:fresh@1.0.0", "fresh", Ecosystem.Npm, true,
                false, null, null,
                PublishedAtUtc: FixedNow.AddMonths(-12),
                RepositoryUrl: "https://github.com/org/fresh"),
            new PackageHealthQuery(
                "npm:deprecated@1.0.0", "deprecated", Ecosystem.Npm, true,
                true, "Use new-pkg.", "new-pkg",
                PublishedAtUtc: null,
                RepositoryUrl: null)
        ]);

        Assert.Empty(result.Warnings);
        Assert.True(result.HealthByPackage["npm:stale@1.0.0"].IsStale);
        Assert.False(result.HealthByPackage["npm:fresh@1.0.0"].IsStale);
        Assert.True(result.HealthByPackage["npm:deprecated@1.0.0"].IsDeprecated);
        Assert.Equal("Use new-pkg.", result.HealthByPackage["npm:deprecated@1.0.0"].DeprecationMessage);
        Assert.Equal("new-pkg", result.HealthByPackage["npm:deprecated@1.0.0"].AlternatePackage);
        Assert.False(result.HealthByPackage["npm:deprecated@1.0.0"].IsStale);
    }

    [Fact]
    public async Task AnalyzeAsync_DisablesStalenessWhenThresholdIsZero()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No HTTP calls expected."));

        var analyzer = CreateAnalyzer(
            handler,
            new AnalyzerOptions
            {
                StaleThresholdMonths = 0,
                EnableExternalHealthLookups = false
            });

        var result = await analyzer.AnalyzeAsync(
        [
            new PackageHealthQuery(
                "npm:very-old@1.0.0", "very-old", Ecosystem.Npm, true,
                false, null, null,
                PublishedAtUtc: FixedNow.AddYears(-10),
                RepositoryUrl: null)
        ]);

        Assert.False(result.HealthByPackage["npm:very-old@1.0.0"].IsStale);
    }

    [Fact]
    public async Task AnalyzeAsync_FetchesArchivedAndScorecard_DeduplicatesAndCaches()
    {
        var gitHubCalls = 0;
        var scorecardCalls = 0;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://api.github.com/repos/org/mono", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref gitHubCalls);
                return Task.FromResult(CreateJsonResponse("""{ "archived": true }"""));
            }

            if (url.StartsWith("https://api.securityscorecards.dev/projects/github.com/org/mono", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref scorecardCalls);
                return Task.FromResult(CreateJsonResponse("""{ "score": 6.46 }"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var analyzer = CreateAnalyzer(
            handler,
            new AnalyzerOptions
            {
                EnableExternalHealthLookups = true,
                HealthCacheTtlMinutes = 60,
                MaxHealthLookups = 50
            },
            tokenProvider: () => "secret-token");

        var queries = new[]
        {
            new PackageHealthQuery("npm:@org/a@1.0.0", "@org/a", Ecosystem.Npm, true, false, null, null, null, "https://github.com/org/mono"),
            new PackageHealthQuery("npm:@org/b@1.0.0", "@org/b", Ecosystem.Npm, false, false, null, null, null, "https://github.com/org/mono")
        };

        var first = await analyzer.AnalyzeAsync(queries);
        var second = await analyzer.AnalyzeAsync(queries);

        Assert.Equal(1, gitHubCalls);
        Assert.Equal(1, scorecardCalls);
        Assert.Empty(first.Warnings);
        Assert.Empty(second.Warnings);

        foreach (var result in new[] { first, second })
        {
            var health = result.HealthByPackage["npm:@org/a@1.0.0"];
            Assert.True(health.IsArchived);
            Assert.Equal(6.5, health.OpenSsfScore);
            Assert.Equal("https://scorecard.dev/viewer/?uri=github.com/org/mono", health.OpenSsfScorecardUrl);

            var healthB = result.HealthByPackage["npm:@org/b@1.0.0"];
            Assert.True(healthB.IsArchived);
            Assert.Equal(6.5, healthB.OpenSsfScore);
        }
    }

    [Fact]
    public async Task AnalyzeAsync_Scorecard404DegradesSilentlyAndCachesMiss()
    {
        var scorecardCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(CreateJsonResponse("""{ "archived": false }"""));
            }

            Interlocked.Increment(ref scorecardCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var analyzer = CreateAnalyzer(handler, new AnalyzerOptions { HealthCacheTtlMinutes = 60 });
        var query = new PackageHealthQuery("npm:pkg@1.0.0", "pkg", Ecosystem.Npm, true, false, null, null, null, "https://github.com/org/missing");

        var first = await analyzer.AnalyzeAsync([query]);
        var second = await analyzer.AnalyzeAsync([query]);

        Assert.Equal(1, scorecardCalls);
        Assert.Empty(first.Warnings);
        Assert.Empty(second.Warnings);
        Assert.False(first.HealthByPackage[query.PackageKey].IsArchived);
        Assert.Null(first.HealthByPackage[query.PackageKey].OpenSsfScore);
        Assert.Null(first.HealthByPackage[query.PackageKey].OpenSsfScorecardUrl);
    }

    [Fact]
    public async Task AnalyzeAsync_ScorecardRateLimitAnd5xx_EmitWarningWithoutCrashingOrCaching()
    {
        var scorecardCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(CreateJsonResponse("""{ "archived": false }"""));
            }

            var call = Interlocked.Increment(ref scorecardCalls);
            return Task.FromResult(new HttpResponseMessage(call == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable));
        });

        var analyzer = CreateAnalyzer(handler, new AnalyzerOptions { HealthCacheTtlMinutes = 60 });
        var q1 = new PackageHealthQuery("npm:a@1.0.0", "a", Ecosystem.Npm, true, false, null, null, null, "https://github.com/org/a");
        var q2 = new PackageHealthQuery("npm:b@1.0.0", "b", Ecosystem.Npm, true, false, null, null, null, "https://github.com/org/b");

        var first = await analyzer.AnalyzeAsync([q1, q2]);
        Assert.Contains(first.Warnings, w => w.Code == WarningCode.ScorecardUnavailable);
        Assert.Null(first.HealthByPackage[q1.PackageKey].OpenSsfScore);

        // Not cached on failure, so a subsequent scan retries Scorecard.
        var second = await analyzer.AnalyzeAsync([q1]);
        Assert.True(scorecardCalls >= 2);
        Assert.Contains(second.Warnings, w => w.Code == WarningCode.ScorecardUnavailable);
    }

    [Fact]
    public async Task AnalyzeAsync_GitHubRateLimit403_TripsBreakerAndNeverLeaksToken()
    {
        const string secretToken = "ghp_superSecretTokenValue123";
        var gitHubCalls = 0;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref gitHubCalls);
                var resp = new HttpResponseMessage(HttpStatusCode.Forbidden);
                resp.Headers.Add("X-RateLimit-Remaining", "0");
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var analyzer = CreateAnalyzer(
            handler,
            new AnalyzerOptions { MaxConcurrentRequests = 1, HealthCacheTtlMinutes = 60 },
            tokenProvider: () => secretToken);

        var result = await analyzer.AnalyzeAsync(
        [
            new PackageHealthQuery("npm:a@1.0.0", "a", Ecosystem.Npm, true, false, null, null, null, "https://github.com/org/a"),
            new PackageHealthQuery("npm:b@1.0.0", "b", Ecosystem.Npm, true, false, null, null, null, "https://github.com/org/b")
        ]);

        Assert.Equal(1, gitHubCalls);
        var warning = Assert.Single(result.Warnings, w => w.Code == WarningCode.GitHubRateLimited);
        Assert.DoesNotContain(secretToken, warning.Message, StringComparison.Ordinal);
        Assert.Null(result.HealthByPackage["npm:a@1.0.0"].IsArchived);
    }

    private static PackageHealthAnalyzer CreateAnalyzer(
        HttpMessageHandler handler,
        AnalyzerOptions options,
        Func<string?>? tokenProvider = null)
    {
        return new PackageHealthAnalyzer(
            new StubHttpClientFactory(handler),
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(options),
            tokenProvider ?? (() => null),
            new FakeTimeProvider(FixedNow));
    }

    private static HttpResponseMessage CreateJsonResponse(string json)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8)
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return response;
    }

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sender) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            sender(request, cancellationToken);
    }
}
