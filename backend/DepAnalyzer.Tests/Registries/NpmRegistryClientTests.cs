using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Registries;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.Registries;

public sealed class NpmRegistryClientTests
{
    private const string AbbreviatedMediaType = "application/vnd.npm.install-v1+json";
    private const string FullMediaType = "application/json";

    [Fact]
    public async Task LookupAsync_UsesAbbreviatedHeader_AndSkipsFallbackWhenRepositoryUrlPresent()
    {
        var requests = new ConcurrentQueue<(Uri? Uri, string? Accept)>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            requests.Enqueue((req.RequestUri, req.Headers.Accept.ToString()));
            var json = """
                {
                  "name": "lodash",
                  "dist-tags": { "latest": "4.17.21" },
                  "repository": { "type": "git", "url": "git+https://github.com/lodash/lodash.git" },
                  "versions": {
                    "4.17.20": { "engines": { "node": ">=10" } },
                    "4.17.21": { "engines": { "node": ">=12" } }
                  }
                }
                """;
            return Task.FromResult(CreateJsonResponse(json));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:lodash@4.17.20", "lodash", Ecosystem.Npm, "4.17.20", "node >=18");

        var batch = await client.LookupAsync([query]);

        Assert.Empty(batch.Warnings);
        Assert.Single(requests);
        var req = requests.Single();
        Assert.Equal("https://registry.npmjs.org/lodash", req.Uri?.AbsoluteUri);
        Assert.Contains(AbbreviatedMediaType, req.Accept);

        var result = batch.Results[query.PackageKey];
        Assert.Equal("4.17.21", result.LatestVersion);
        Assert.Equal("4.17.21", result.LatestCompatibleVersion);
        Assert.True(result.IsRuntimeCompatible);
        Assert.Equal("https://github.com/lodash/lodash", result.RepositoryUrl);
        Assert.Equal("https://github.com/lodash/lodash/releases", result.ReleaseNotesUrl);
        Assert.False(result.LookupFailed);
    }

    [Fact]
    public async Task LookupAsync_FallsBackToFullMetadata_WhenRepositoryUrlMissingInAbbreviatedResponse()
    {
        var acceptHeaders = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var accept = req.Headers.Accept.ToString();
            acceptHeaders.Add(accept);

            if (accept.Contains(AbbreviatedMediaType, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(CreateJsonResponse("""
                    {
                      "name": "express",
                      "dist-tags": { "latest": "5.0.0" },
                      "versions": {
                        "4.18.2": { "engines": { "node": ">=0.10.0" } },
                        "5.0.0": { "engines": { "node": ">=18" } }
                      }
                    }
                    """));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "name": "express",
                  "repository": "github:expressjs/express"
                }
                """));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:express@4.18.2", "express", Ecosystem.Npm, "4.18.2", "node >=20");

        var batch = await client.LookupAsync([query]);

        Assert.Empty(batch.Warnings);
        Assert.Equal(2, acceptHeaders.Count);
        Assert.Contains(AbbreviatedMediaType, acceptHeaders[0]);
        Assert.Contains(FullMediaType, acceptHeaders[1]);

        var result = batch.Results[query.PackageKey];
        Assert.Equal("5.0.0", result.LatestVersion);
        Assert.Equal("https://github.com/expressjs/express", result.RepositoryUrl);
        Assert.Equal("https://github.com/expressjs/express/releases", result.ReleaseNotesUrl);
    }

    [Fact]
    public async Task LookupAsync_KeepsAbbreviatedMetadata_WhenFullMetadataFallbackFails()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Accept.ToString().Contains(AbbreviatedMediaType, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(CreateJsonResponse("""
                    {
                      "name": "chalk",
                      "dist-tags": { "latest": "5.3.0" },
                      "versions": {
                        "4.1.2": { "engines": { "node": ">=10" } },
                        "5.3.0": { "engines": { "node": ">=16" } }
                      }
                    }
                    """));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:chalk@4.1.2", "chalk", Ecosystem.Npm, "4.1.2", "node >=18");

        var batch = await client.LookupAsync([query]);

        Assert.Empty(batch.Warnings);
        var result = batch.Results[query.PackageKey];
        Assert.Equal("5.3.0", result.LatestVersion);
        Assert.Equal("5.3.0", result.LatestCompatibleVersion);
        Assert.True(result.IsRuntimeCompatible);
        Assert.Null(result.RepositoryUrl);
        Assert.False(result.LookupFailed);
    }

    [Fact]
    public async Task LookupAsync_EncodesScopedPackageName()
    {
        var requestedUris = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            requestedUris.Add(req.RequestUri!.OriginalString);
            return Task.FromResult(CreateJsonResponse("""
                {
                  "name": "@angular/core",
                  "dist-tags": { "latest": "18.0.0" },
                  "repository": { "url": "https://github.com/angular/angular.git" },
                  "versions": {
                    "17.3.0": { "engines": { "node": "^18.13.0 || >=20.9.0" } },
                    "18.0.0": { "engines": { "node": "^18.19.1 || >=20.11.1" } }
                  }
                }
                """));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:@angular/core@17.3.0", "@angular/core", Ecosystem.Npm, "17.3.0", "node >=20.11.1");

        var batch = await client.LookupAsync([query]);

        Assert.Single(requestedUris);
        Assert.Equal("https://registry.npmjs.org/%40angular%2Fcore", requestedUris[0]);
        Assert.Equal("18.0.0", batch.Results[query.PackageKey].LatestVersion);
        Assert.True(batch.Results[query.PackageKey].IsRuntimeCompatible);
    }

    [Fact]
    public async Task LookupAsync_ComputesLatestCompatibleVersion_WhenLatestIncompatibleWithEnginesNode()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateJsonResponse("""
                {
                  "name": "vite",
                  "dist-tags": { "latest": "6.0.0" },
                  "repository": { "url": "https://github.com/vitejs/vite" },
                  "versions": {
                    "4.5.0": { "engines": { "node": "^14.18.0 || >=16.0.0" } },
                    "5.4.0": { "engines": { "node": "^18.0.0 || >=20.0.0" } },
                    "6.0.0": { "engines": { "node": "^20.19.0 || >=22.12.0" } }
                  }
                }
                """)));

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:vite@4.5.0", "vite", Ecosystem.Npm, "4.5.0", "node >=18.17.0");

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.Equal("6.0.0", result.LatestVersion);
        Assert.Equal("5.4.0", result.LatestCompatibleVersion);
        Assert.False(result.IsRuntimeCompatible);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknown")]
    [InlineData("net8.0")]
    public async Task LookupAsync_UnknownTargetRuntime_SkipsIncompatibilityFlag_AndSetsCompatibleToLatest(
        string? targetRuntime)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateJsonResponse("""
                {
                  "name": "modern-pkg",
                  "dist-tags": { "latest": "3.0.0" },
                  "repository": { "url": "https://github.com/example/modern-pkg" },
                  "versions": {
                    "1.0.0": { "engines": { "node": ">=16" } },
                    "3.0.0": { "engines": { "node": ">=99" } }
                  }
                }
                """)));

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:modern-pkg@1.0.0", "modern-pkg", Ecosystem.Npm, "1.0.0", targetRuntime);

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.Equal("3.0.0", result.LatestVersion);
        Assert.Equal("3.0.0", result.LatestCompatibleVersion);
        Assert.True(result.IsRuntimeCompatible);
    }

    [Fact]
    public async Task LookupAsync_FiltersPrereleasesForStableCurrent_AndAllowsForPrereleaseCurrent()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateJsonResponse("""
                {
                  "name": "react",
                  "dist-tags": { "latest": "19.0.0-rc.1" },
                  "repository": { "url": "https://github.com/facebook/react" },
                  "versions": {
                    "18.2.0": { "engines": { "node": ">=14" } },
                    "18.3.1": { "engines": { "node": ">=14" } },
                    "19.0.0-beta.1": { "engines": { "node": ">=18" } },
                    "19.0.0-rc.1": { "engines": { "node": ">=18" } }
                  }
                }
                """)));

        var client = CreateClient(handler);
        var stableQuery = new RegistryLookupQuery("npm:react@18.2.0", "react", Ecosystem.Npm, "18.2.0", "node >=18");
        var preQuery = new RegistryLookupQuery("npm:react@19.0.0-beta.1", "react", Ecosystem.Npm, "19.0.0-beta.1", "node >=18");

        var batch = await client.LookupAsync([stableQuery, preQuery]);

        Assert.Equal("18.3.1", batch.Results[stableQuery.PackageKey].LatestVersion);
        Assert.Equal("19.0.0-rc.1", batch.Results[preQuery.PackageKey].LatestVersion);
    }

    [Fact]
    public async Task LookupAsync_UsesMemoryCache_MakingNoHttpCallOnSecondLookup()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(CreateJsonResponse("""
                {
                  "name": "semver",
                  "dist-tags": { "latest": "7.6.3" },
                  "repository": { "url": "https://github.com/npm/node-semver" },
                  "versions": {
                    "5.7.2": { "engines": { "node": "*" } },
                    "6.3.1": { "engines": { "node": ">=6" } },
                    "7.6.3": { "engines": { "node": ">=10" } }
                  }
                }
                """));
        });

        var client = CreateClient(handler);
        var first = new RegistryLookupQuery("npm:semver@5.7.2", "semver", Ecosystem.Npm, "5.7.2", "node >=18");
        var second = new RegistryLookupQuery("npm:semver@6.3.1", "semver", Ecosystem.Npm, "6.3.1", "node >=8");

        var batch1 = await client.LookupAsync([first]);
        var batch2 = await client.LookupAsync([second]);

        Assert.Equal(1, callCount);
        Assert.Equal("7.6.3", batch1.Results[first.PackageKey].LatestVersion);
        Assert.Equal("7.6.3", batch2.Results[second.PackageKey].LatestVersion);
        Assert.Equal("6.3.1", batch2.Results[second.PackageKey].LatestCompatibleVersion);
        Assert.False(batch2.Results[second.PackageKey].IsRuntimeCompatible);
    }

    [Fact]
    public async Task LookupAsync_HandlesPartialHttpFailureAndTimeout_WithWarningsWithoutAbortingBatch()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/good-pkg", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    {
                      "name": "good-pkg",
                      "dist-tags": { "latest": "2.0.0" },
                      "repository": { "url": "https://github.com/example/good-pkg" },
                      "versions": { "1.0.0": {}, "2.0.0": {} }
                    }
                    """));
            }

            if (path.EndsWith("/timeout-pkg", StringComparison.Ordinal))
            {
                throw new TaskCanceledException("Request timed out.");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var client = CreateClient(handler);
        var good = new RegistryLookupQuery("npm:good-pkg@1.0.0", "good-pkg", Ecosystem.Npm, "1.0.0");
        var failing = new RegistryLookupQuery("npm:failing-pkg@1.0.0", "failing-pkg", Ecosystem.Npm, "1.0.0");
        var timeout = new RegistryLookupQuery("npm:timeout-pkg@1.0.0", "timeout-pkg", Ecosystem.Npm, "1.0.0");

        var batch = await client.LookupAsync([good, failing, timeout]);

        Assert.Equal("2.0.0", batch.Results[good.PackageKey].LatestVersion);
        Assert.False(batch.Results[good.PackageKey].LookupFailed);

        Assert.Equal("1.0.0", batch.Results[failing.PackageKey].LatestVersion);
        Assert.True(batch.Results[failing.PackageKey].IsRuntimeCompatible);
        Assert.True(batch.Results[failing.PackageKey].LookupFailed);

        Assert.Equal("1.0.0", batch.Results[timeout.PackageKey].LatestVersion);
        Assert.True(batch.Results[timeout.PackageKey].LookupFailed);

        Assert.Equal(2, batch.Warnings.Count);
        Assert.All(batch.Warnings, w =>
        {
            Assert.Equal(WarningCode.RegistryLookupFailed, w.Code);
            Assert.Equal(AnalysisStage.Registries, w.Stage);
        });
        Assert.Contains(batch.Warnings, w => w.PackageName == "failing-pkg");
        Assert.Contains(batch.Warnings, w => w.PackageName == "timeout-pkg");
    }

    [Fact]
    public async Task LookupAsync_CapsConcurrencyUsingMaxConcurrentRequests()
    {
        var active = 0;
        var maxObserved = 0;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var current = Interlocked.Increment(ref active);
            int snapshot;
            do
            {
                snapshot = maxObserved;
                if (current <= snapshot) break;
            } while (Interlocked.CompareExchange(ref maxObserved, current, snapshot) != snapshot);

            try
            {
                await Task.Delay(30, ct);
                var name = req.RequestUri!.AbsolutePath.TrimStart('/');
                return CreateJsonResponse($$"""
                    {
                      "name": "{{name}}",
                      "dist-tags": { "latest": "1.1.0" },
                      "repository": { "url": "https://github.com/example/{{name}}" },
                      "versions": { "1.0.0": {}, "1.1.0": {} }
                    }
                    """);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });

        var client = CreateClient(handler, maxConcurrency: 2);
        var queries = Enumerable.Range(1, 6)
            .Select(i => new RegistryLookupQuery($"npm:pkg-{i}@1.0.0", $"pkg-{i}", Ecosystem.Npm, "1.0.0"))
            .ToList();

        var batch = await client.LookupAsync(queries);

        Assert.Equal(6, batch.Results.Count);
        Assert.Empty(batch.Warnings);
        Assert.InRange(maxObserved, 1, 2);
    }

    [Fact]
    public async Task LookupAsync_EvaluatesComplexNodeVersionRanges()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateJsonResponse("""
                {
                  "name": "range-pkg",
                  "dist-tags": { "latest": "4.0.0" },
                  "repository": { "url": "https://github.com/example/range-pkg" },
                  "versions": {
                    "1.0.0": { "engines": { "node": "16 - 20" } },
                    "2.0.0": { "engines": { "node": "~18.17.0" } },
                    "3.0.0": { "engines": { "node": ">=18 <20" } },
                    "4.0.0": { "engines": { "node": ">=20.10.0" } }
                  }
                }
                """)));

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:range-pkg@1.0.0", "range-pkg", Ecosystem.Npm, "1.0.0", "node >=18.17.5");

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.Equal("4.0.0", result.LatestVersion);
        Assert.Equal("3.0.0", result.LatestCompatibleVersion);
        Assert.False(result.IsRuntimeCompatible);
    }

    [Fact]
    public async Task LookupAsync_EmptyBatch_ReturnsEmptyWithoutHttpCalls()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(CreateJsonResponse("{}"));
        });

        var client = CreateClient(handler);
        var batch = await client.LookupAsync([]);

        Assert.Empty(batch.Results);
        Assert.Empty(batch.Warnings);
        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task LookupAsync_ExtractsDeprecatedNoticeAndModifiedDateFromAbbreviatedMetadata_WithoutExtraRequest()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(CreateJsonResponse("""
                {
                  "name": "request",
                  "modified": "2020-02-11T16:40:00.000Z",
                  "dist-tags": { "latest": "2.88.2" },
                  "repository": { "url": "https://github.com/request/request" },
                  "versions": {
                    "2.88.0": { "deprecated": "Use undici instead." },
                    "2.88.2": { "deprecated": "request has been deprecated, see https://github.com/request/request/issues/3142" }
                  }
                }
                """));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:request@2.88.0", "request", Ecosystem.Npm, "2.88.0");

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.Equal(1, callCount);
        Assert.True(result.IsDeprecated);
        Assert.Equal("request has been deprecated, see https://github.com/request/request/issues/3142", result.DeprecationMessage);
        Assert.Equal(new DateTimeOffset(2020, 2, 11, 16, 40, 0, TimeSpan.Zero), result.PublishedAtUtc);
    }

    [Fact]
    public async Task LookupAsync_FallsBackToCurrentVersionDeprecation_AndExtractsTimeFromFullMetadata()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Accept.ToString().Contains(AbbreviatedMediaType, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(CreateJsonResponse("""
                    {
                      "name": "old-lib",
                      "dist-tags": { "latest": "2.0.0" },
                      "versions": {
                        "1.0.0": { "deprecated": "1.x is deprecated" },
                        "2.0.0": {}
                      }
                    }
                    """));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "name": "old-lib",
                  "repository": "github:example/old-lib",
                  "time": {
                    "created": "2018-01-01T00:00:00.000Z",
                    "modified": "2025-01-01T00:00:00.000Z",
                    "2.0.0": "2024-06-15T10:30:00.000Z"
                  },
                  "versions": {
                    "1.0.0": { "deprecated": "1.x is deprecated" },
                    "2.0.0": {}
                  }
                }
                """));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("npm:old-lib@1.0.0", "old-lib", Ecosystem.Npm, "1.0.0");

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.True(result.IsDeprecated);
        Assert.Equal("1.x is deprecated", result.DeprecationMessage);
        Assert.Equal(new DateTimeOffset(2024, 6, 15, 10, 30, 0, TimeSpan.Zero), result.PublishedAtUtc);
    }

    [Fact]
    public async Task LookupAsync_ExtractsTargetVersionDependencies_IncludingOptionalAndEmptyCompleteEntries()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var json = req.RequestUri!.AbsoluteUri.EndsWith("/parent-pkg", StringComparison.Ordinal)
                ? """
                  {
                    "name": "parent-pkg",
                    "dist-tags": { "latest": "3.0.0" },
                    "repository": { "url": "https://github.com/org/parent-pkg" },
                    "versions": {
                      "1.0.0": { "dependencies": { "leaf": "^1.0.0" } },
                      "2.0.0": {
                        "engines": { "node": ">=18" },
                        "dependencies": { "leaf": "^2.0.0" },
                        "optionalDependencies": { "opt-dep": "^1.2.0", "leaf": "^0.9.0" }
                      },
                      "3.0.0": {
                        "engines": { "node": ">=22" },
                        "dependencies": { "leaf": "^3.0.0" }
                      }
                    }
                  }
                  """
                : """
                  {
                    "name": "zero-dep-pkg",
                    "dist-tags": { "latest": "2.0.0" },
                    "repository": { "url": "https://github.com/org/zero-dep-pkg" },
                    "versions": {
                      "1.0.0": { "version": "1.0.0", "dependencies": { "leaf": "^1.0.0" } },
                      "2.0.0": { "version": "2.0.0", "dist": { "shasum": "abc" } }
                    }
                  }
                  """;
            return Task.FromResult(CreateJsonResponse(json));
        });

        var client = CreateClient(handler);
        var parentQuery = new RegistryLookupQuery("npm:parent-pkg@1.0.0", "parent-pkg", Ecosystem.Npm, "1.0.0", "node >=18");
        var zeroQuery = new RegistryLookupQuery("npm:zero-dep-pkg@1.0.0", "zero-dep-pkg", Ecosystem.Npm, "1.0.0");

        var batch = await client.LookupAsync([parentQuery, zeroQuery]);

        var parentResult = batch.Results[parentQuery.PackageKey];
        Assert.Equal("2.0.0", parentResult.LatestCompatibleVersion);
        Assert.NotNull(parentResult.TargetVersionDependencies);
        Assert.Equal("^2.0.0", parentResult.TargetVersionDependencies["leaf"]);
        Assert.Equal("^1.2.0", parentResult.TargetVersionDependencies["opt-dep"]);

        var zeroResult = batch.Results[zeroQuery.PackageKey];
        Assert.NotNull(zeroResult.TargetVersionDependencies);
        Assert.Empty(zeroResult.TargetVersionDependencies);
    }

    private static NpmRegistryClient CreateClient(
        HttpMessageHandler handler,
        int maxConcurrency = 8,
        int cacheTtlMinutes = 15)
    {
        var factory = new StubHttpClientFactory(handler);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var options = Options.Create(new AnalyzerOptions
        {
            MaxConcurrentRequests = maxConcurrency,
            PackageCacheTtlMinutes = cacheTtlMinutes
        });

        return new NpmRegistryClient(factory, cache, options);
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
