using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Registries;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.Registries;

public sealed class NuGetRegistryClientTests
{
    [Fact]
    public async Task LookupAsync_ResolvesFlatContainerAndInlineRegistrationIndex_WithLowercaseId()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);

            if (url == "https://api.nuget.org/v3-flatcontainer/newtonsoft.json/index.json")
            {
                return Task.FromResult(CreateJsonResponse("""
                    { "versions": ["12.0.3", "13.0.1", "13.0.3"] }
                    """));
            }

            if (url == "https://api.nuget.org/v3/registration5-gz-semver2/newtonsoft.json/index.json")
            {
                return Task.FromResult(CreateJsonResponse("""
                    {
                      "items": [
                        {
                          "@id": "https://api.nuget.org/v3/registration5-gz-semver2/newtonsoft.json/page/12.0.3/13.0.3.json",
                          "lower": "12.0.3",
                          "upper": "13.0.3",
                          "items": [
                            {
                              "catalogEntry": {
                                "version": "13.0.3",
                                "listed": true,
                                "projectUrl": "https://github.com/JamesNK/Newtonsoft.Json",
                                "dependencyGroups": [
                                  { "targetFramework": ".NETStandard2.0" },
                                  { "targetFramework": ".NET6.0" }
                                ]
                              }
                            }
                          ]
                        }
                      ]
                    }
                    """));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery(
            "nuget:newtonsoft.json@12.0.3",
            "Newtonsoft.Json",
            Ecosystem.NuGet,
            "12.0.3",
            "net8.0");

        var batch = await client.LookupAsync([query]);

        Assert.Empty(batch.Warnings);
        Assert.Equal(2, requestedUrls.Count);
        Assert.Contains("https://api.nuget.org/v3-flatcontainer/newtonsoft.json/index.json", requestedUrls);
        Assert.Contains("https://api.nuget.org/v3/registration5-gz-semver2/newtonsoft.json/index.json", requestedUrls);

        var result = batch.Results[query.PackageKey];
        Assert.Equal("Newtonsoft.Json", result.Name);
        Assert.Equal("13.0.3", result.LatestVersion);
        Assert.Equal("13.0.3", result.LatestCompatibleVersion);
        Assert.True(result.IsRuntimeCompatible);
        Assert.Equal("https://github.com/JamesNK/Newtonsoft.Json", result.RepositoryUrl);
        Assert.Equal("https://github.com/JamesNK/Newtonsoft.Json/releases", result.ReleaseNotesUrl);
        Assert.False(result.LookupFailed);
    }

    [Fact]
    public async Task LookupAsync_FetchesPagedCatalogs_AndEvaluatesAgainstLowestTfm()
    {
        var page1Url = "https://api.nuget.org/v3/registration5-gz-semver2/serilog.extensions/page/1.0.0/2.0.0.json";
        var page2Url = "https://api.nuget.org/v3/registration5-gz-semver2/serilog.extensions/page/3.0.0/4.0.0.json";
        var fetchedPages = new List<string>();

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;

            if (url.EndsWith("/v3-flatcontainer/serilog.extensions/index.json", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    { "versions": ["1.0.0", "2.0.0", "3.0.0", "4.0.0"] }
                    """));
            }

            if (url.EndsWith("/registration5-gz-semver2/serilog.extensions/index.json", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse($$"""
                    {
                      "items": [
                        { "@id": "{{page1Url}}", "lower": "1.0.0", "upper": "2.0.0" },
                        { "@id": "{{page2Url}}", "lower": "3.0.0", "upper": "4.0.0" }
                      ]
                    }
                    """));
            }

            if (url == page1Url)
            {
                fetchedPages.Add(url);
                return Task.FromResult(CreateJsonResponse("""
                    {
                      "items": [
                        {
                          "catalogEntry": {
                            "version": "1.0.0",
                            "dependencyGroups": [{ "targetFramework": "netstandard2.0" }]
                          }
                        },
                        {
                          "catalogEntry": {
                            "version": "2.0.0",
                            "dependencyGroups": [{ "targetFramework": "net8.0" }]
                          }
                        }
                      ]
                    }
                    """));
            }

            if (url == page2Url)
            {
                fetchedPages.Add(url);
                return Task.FromResult(CreateJsonResponse("""
                    {
                      "items": [
                        {
                          "catalogEntry": {
                            "version": "3.0.0",
                            "listed": true,
                            "dependencyGroups": [{ "targetFramework": "net9.0" }]
                          }
                        },
                        {
                          "catalogEntry": {
                            "version": "4.0.0",
                            "listed": true,
                            "projectUrl": "https://github.com/example/serilog.extensions",
                            "dependencyGroups": [{ "targetFramework": "net10.0" }]
                          }
                        }
                      ]
                    }
                    """));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery(
            "nuget:serilog.extensions@1.0.0",
            "Serilog.Extensions",
            Ecosystem.NuGet,
            "1.0.0",
            "net10.0;net8.0");

        var batch = await client.LookupAsync([query]);

        Assert.Empty(batch.Warnings);
        Assert.Contains(page2Url, fetchedPages);
        Assert.Contains(page1Url, fetchedPages);

        var result = batch.Results[query.PackageKey];
        Assert.Equal("4.0.0", result.LatestVersion);
        Assert.Equal("2.0.0", result.LatestCompatibleVersion);
        Assert.False(result.IsRuntimeCompatible);
        Assert.Equal("https://github.com/example/serilog.extensions", result.RepositoryUrl);
    }

    [Fact]
    public async Task LookupAsync_SkipsUnlistedVersions_WhenSelectingLatestCompatibleVersion()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    { "versions": ["1.0.0", "2.0.0", "3.0.0"] }
                    """));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "3.0.0",
                      "items": [
                        {
                          "catalogEntry": {
                            "version": "1.0.0",
                            "listed": true,
                            "dependencyGroups": [{ "targetFramework": "net8.0" }]
                          }
                        },
                        {
                          "catalogEntry": {
                            "version": "2.0.0",
                            "listed": false,
                            "dependencyGroups": [{ "targetFramework": "net8.0" }]
                          }
                        },
                        {
                          "catalogEntry": {
                            "version": "3.0.0",
                            "listed": true,
                            "dependencyGroups": [{ "targetFramework": "net10.0" }]
                          }
                        }
                      ]
                    }
                  ]
                }
                """));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("nuget:sample@1.0.0", "Sample", Ecosystem.NuGet, "1.0.0", "net8.0");

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.Equal("3.0.0", result.LatestVersion);
        Assert.Equal("1.0.0", result.LatestCompatibleVersion);
        Assert.False(result.IsRuntimeCompatible);
    }

    [Fact]
    public async Task LookupAsync_HandlesPlatformSpecificAndLongFormTfms()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    { "versions": ["1.0.0", "2.0.0"] }
                    """));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "2.0.0",
                      "items": [
                        {
                          "catalogEntry": {
                            "version": "1.0.0",
                            "dependencyGroups": [{ "targetFramework": ".NETFramework,Version=v4.7.2" }]
                          }
                        },
                        {
                          "catalogEntry": {
                            "version": "2.0.0",
                            "dependencyGroups": [{ "targetFramework": "net8.0-windows" }]
                          }
                        }
                      ]
                    }
                  ]
                }
                """));
        });

        var client = CreateClient(handler);
        var plainNet8 = new RegistryLookupQuery("nuget:ui@1.0.0", "UI", Ecosystem.NuGet, "1.0.0", "net8.0");
        var net48 = new RegistryLookupQuery("nuget:ui@1.0.0-fw", "UI", Ecosystem.NuGet, "1.0.0", "net48");

        var batch = await client.LookupAsync([plainNet8, net48]);

        Assert.False(batch.Results[plainNet8.PackageKey].IsRuntimeCompatible);
        Assert.Null(batch.Results[plainNet8.PackageKey].LatestCompatibleVersion);
        Assert.False(batch.Results[net48.PackageKey].IsRuntimeCompatible);
        Assert.Equal("1.0.0", batch.Results[net48.PackageKey].LatestCompatibleVersion);
    }

    [Fact]
    public async Task LookupAsync_FiltersPrereleasesForStableCurrent_AndAllowsForPrereleaseCurrent()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    { "versions": ["1.0.0", "2.0.0", "2.1.0-preview.1", "2.1.0-rc.2"] }
                    """));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "2.1.0-rc.2",
                      "items": [
                        { "catalogEntry": { "version": "2.0.0", "dependencyGroups": [{ "targetFramework": "net8.0" }] } },
                        { "catalogEntry": { "version": "2.1.0-rc.2", "dependencyGroups": [{ "targetFramework": "net8.0" }] } }
                      ]
                    }
                  ]
                }
                """));
        });

        var client = CreateClient(handler);
        var stableQuery = new RegistryLookupQuery("nuget:pkg@1.0.0", "Pkg", Ecosystem.NuGet, "1.0.0", "net8.0");
        var preQuery = new RegistryLookupQuery("nuget:pkg@2.1.0-preview.1", "Pkg", Ecosystem.NuGet, "2.1.0-preview.1", "net8.0");

        var batch = await client.LookupAsync([stableQuery, preQuery]);

        Assert.Equal("2.0.0", batch.Results[stableQuery.PackageKey].LatestVersion);
        Assert.Equal("2.1.0-rc.2", batch.Results[preQuery.PackageKey].LatestVersion);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    public async Task LookupAsync_UnknownTargetRuntime_SkipsIncompatibility_AndSetsCompatibleToLatest(
        string? targetRuntime)
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    { "versions": ["1.0.0", "5.0.0"] }
                    """));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "5.0.0",
                      "items": [
                        { "catalogEntry": { "version": "1.0.0", "dependencyGroups": [{ "targetFramework": "net6.0" }] } },
                        { "catalogEntry": { "version": "5.0.0", "dependencyGroups": [{ "targetFramework": "net10.0" }] } }
                      ]
                    }
                  ]
                }
                """));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("nuget:my.lib@1.0.0", "My.Lib", Ecosystem.NuGet, "1.0.0", targetRuntime);

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.Equal("5.0.0", result.LatestVersion);
        Assert.Equal("5.0.0", result.LatestCompatibleVersion);
        Assert.True(result.IsRuntimeCompatible);
    }

    [Fact]
    public async Task LookupAsync_UsesMemoryCache_MakingNoAdditionalHttpCallsOnSecondLookup()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            Interlocked.Increment(ref callCount);
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    { "versions": ["1.0.0", "2.0.0"] }
                    """));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "2.0.0",
                      "items": [
                        { "catalogEntry": { "version": "1.0.0", "dependencyGroups": [{ "targetFramework": "net8.0" }] } },
                        { "catalogEntry": { "version": "2.0.0", "dependencyGroups": [{ "targetFramework": "net10.0" }] } }
                      ]
                    }
                  ]
                }
                """));
        });

        var client = CreateClient(handler);
        var q1 = new RegistryLookupQuery("nuget:cached.pkg@1.0.0", "Cached.Pkg", Ecosystem.NuGet, "1.0.0", "net10.0");
        var q2 = new RegistryLookupQuery("nuget:cached.pkg@1.0.0", "cached.pkg", Ecosystem.NuGet, "1.0.0", "net8.0");

        var b1 = await client.LookupAsync([q1]);
        var b2 = await client.LookupAsync([q2]);

        Assert.Equal(2, callCount); // 1 flat container + 1 registration index
        Assert.True(b1.Results[q1.PackageKey].IsRuntimeCompatible);
        Assert.False(b2.Results[q2.PackageKey].IsRuntimeCompatible);
        Assert.Equal("1.0.0", b2.Results[q2.PackageKey].LatestCompatibleVersion);
    }

    [Fact]
    public async Task LookupAsync_DecompressesGzipEncodedRegistrationIndex()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""{ "versions": ["1.0.0", "2.0.0"] }"""));
            }

            var json = """
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "2.0.0",
                      "items": [
                        {
                          "catalogEntry": {
                            "version": "2.0.0",
                            "projectUrl": "https://github.com/example/gzip-pkg",
                            "dependencyGroups": [{ "targetFramework": "net8.0" }]
                          }
                        }
                      ]
                    }
                  ]
                }
                """;
            return Task.FromResult(CreateGzipJsonResponse(json));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("nuget:gzip.pkg@1.0.0", "Gzip.Pkg", Ecosystem.NuGet, "1.0.0", "net8.0");

        var batch = await client.LookupAsync([query]);

        Assert.Empty(batch.Warnings);
        Assert.Equal("2.0.0", batch.Results[query.PackageKey].LatestVersion);
        Assert.Equal("https://github.com/example/gzip-pkg", batch.Results[query.PackageKey].RepositoryUrl);
    }

    [Fact]
    public async Task LookupAsync_DegradesGracefullyOnFlatContainerFailureAndRegistrationFailure()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/bad.pkg/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            if (url.Contains("/partial.pkg/", StringComparison.Ordinal))
            {
                if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
                {
                    return Task.FromResult(CreateJsonResponse("""{ "versions": ["1.0.0", "2.5.0"] }"""));
                }

                throw new TaskCanceledException("Timed out fetching registration index.");
            }

            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""{ "versions": ["1.0.0", "1.2.0"] }"""));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "1.2.0",
                      "items": [
                        { "catalogEntry": { "version": "1.2.0", "dependencyGroups": [{ "targetFramework": "net8.0" }] } }
                      ]
                    }
                  ]
                }
                """));
        });

        var client = CreateClient(handler);
        var good = new RegistryLookupQuery("nuget:good.pkg@1.0.0", "Good.Pkg", Ecosystem.NuGet, "1.0.0", "net8.0");
        var bad = new RegistryLookupQuery("nuget:bad.pkg@1.0.0", "Bad.Pkg", Ecosystem.NuGet, "1.0.0", "net8.0");
        var partial = new RegistryLookupQuery("nuget:partial.pkg@1.0.0", "Partial.Pkg", Ecosystem.NuGet, "1.0.0", "net8.0");

        var batch = await client.LookupAsync([good, bad, partial]);

        Assert.Equal("1.2.0", batch.Results[good.PackageKey].LatestVersion);
        Assert.False(batch.Results[good.PackageKey].LookupFailed);

        Assert.Equal("1.0.0", batch.Results[bad.PackageKey].LatestVersion);
        Assert.True(batch.Results[bad.PackageKey].LookupFailed);
        Assert.True(batch.Results[bad.PackageKey].IsRuntimeCompatible);

        Assert.Equal("2.5.0", batch.Results[partial.PackageKey].LatestVersion);
        Assert.Equal("2.5.0", batch.Results[partial.PackageKey].LatestCompatibleVersion);
        Assert.True(batch.Results[partial.PackageKey].IsRuntimeCompatible);

        Assert.Equal(2, batch.Warnings.Count);
        Assert.All(batch.Warnings, w =>
        {
            Assert.Equal(WarningCode.RegistryLookupFailed, w.Code);
            Assert.Equal(AnalysisStage.Registries, w.Stage);
        });
        Assert.Contains(batch.Warnings, w => w.PackageName == "Bad.Pkg");
        Assert.Contains(batch.Warnings, w => w.PackageName == "Partial.Pkg");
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
                await Task.Delay(25, ct);
                var url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
                {
                    return CreateJsonResponse("""{ "versions": ["1.0.0", "2.0.0"] }""");
                }

                return CreateJsonResponse("""
                    {
                      "items": [
                        {
                          "lower": "1.0.0",
                          "upper": "2.0.0",
                          "items": [
                            { "catalogEntry": { "version": "2.0.0", "dependencyGroups": [{ "targetFramework": "net8.0" }] } }
                          ]
                        }
                      ]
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
            .Select(i => new RegistryLookupQuery($"nuget:pkg.{i}@1.0.0", $"Pkg.{i}", Ecosystem.NuGet, "1.0.0", "net8.0"))
            .ToList();

        var batch = await client.LookupAsync(queries);

        Assert.Equal(6, batch.Results.Count);
        Assert.Empty(batch.Warnings);
        Assert.InRange(maxObserved, 1, 2);
    }

    [Fact]
    public async Task LookupAsync_ExtractsDeprecationMessageAlternatePackageAndPublishedDate()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""{ "versions": ["1.0.0", "2.0.0"] }"""));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "2.0.0",
                      "items": [
                        {
                          "catalogEntry": {
                            "version": "1.0.0",
                            "published": "1900-01-01T00:00:00+00:00"
                          }
                        },
                        {
                          "catalogEntry": {
                            "version": "2.0.0",
                            "published": "2022-05-20T08:15:00+00:00",
                            "deprecation": {
                              "reasons": ["Legacy"],
                              "message": "Package is retired.",
                              "alternatePackage": { "id": "Modern.Package" }
                            }
                          }
                        }
                      ]
                    }
                  ]
                }
                """));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("nuget:retired.pkg@1.0.0", "Retired.Pkg", Ecosystem.NuGet, "1.0.0");

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.True(result.IsDeprecated);
        Assert.Equal("Package is retired.", result.DeprecationMessage);
        Assert.Equal("Modern.Package", result.AlternatePackage);
        Assert.Equal(new DateTimeOffset(2022, 5, 20, 8, 15, 0, TimeSpan.Zero), result.PublishedAtUtc);
    }

    [Fact]
    public async Task LookupAsync_UsesReasonsFallbackWhenDeprecationMessageMissing_AndIgnoresSentinelPublishedDate()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("v3-flatcontainer", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""{ "versions": ["1.0.0"] }"""));
            }

            return Task.FromResult(CreateJsonResponse("""
                {
                  "items": [
                    {
                      "lower": "1.0.0",
                      "upper": "1.0.0",
                      "items": [
                        {
                          "catalogEntry": {
                            "version": "1.0.0",
                            "published": "1900-01-01T00:00:00+00:00",
                            "deprecation": {
                              "reasons": ["CriticalBugs", "Legacy"]
                            }
                          }
                        }
                      ]
                    }
                  ]
                }
                """));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("nuget:sentinel.pkg@1.0.0", "Sentinel.Pkg", Ecosystem.NuGet, "1.0.0");

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.True(result.IsDeprecated);
        Assert.Equal("Deprecated (CriticalBugs, Legacy).", result.DeprecationMessage);
        Assert.Null(result.AlternatePackage);
        Assert.Null(result.PublishedAtUtc);
    }

    [Fact]
    public async Task LookupAsync_ExtractsTargetVersionDependencies_ForMatchingTargetFramework()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/v3-flatcontainer/sample.parent/index.json", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    { "versions": ["1.0.0", "2.0.0"] }
                    """));
            }

            if (url.EndsWith("/registration5-gz-semver2/sample.parent/index.json", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                    {
                      "items": [
                        {
                          "lower": "1.0.0",
                          "upper": "2.0.0",
                          "items": [
                            {
                              "catalogEntry": {
                                "version": "2.0.0",
                                "listed": true,
                                "dependencyGroups": [
                                  {
                                    "targetFramework": ".NETStandard2.0",
                                    "dependencies": [
                                      { "id": "Shared.Leaf", "range": "[1.0.0, )" }
                                    ]
                                  },
                                  {
                                    "targetFramework": "net8.0",
                                    "dependencies": [
                                      { "id": "Shared.Leaf", "range": "[2.5.0, )" }
                                    ]
                                  }
                                ]
                              }
                            }
                          ]
                        }
                      ]
                    }
                    """));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var client = CreateClient(handler);
        var query = new RegistryLookupQuery("nuget:sample.parent@1.0.0", "Sample.Parent", Ecosystem.NuGet, "1.0.0", "net8.0");

        var batch = await client.LookupAsync([query]);
        var result = batch.Results[query.PackageKey];

        Assert.NotNull(result.TargetVersionDependencies);
        Assert.Equal("[2.5.0, )", result.TargetVersionDependencies["Shared.Leaf"]);
    }

    private static NuGetRegistryClient CreateClient(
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

        return new NuGetRegistryClient(factory, cache, options);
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

    private static HttpResponseMessage CreateGzipJsonResponse(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(bytes, 0, bytes.Length);
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(ms.ToArray())
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        response.Content.Headers.ContentEncoding.Add("gzip");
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
