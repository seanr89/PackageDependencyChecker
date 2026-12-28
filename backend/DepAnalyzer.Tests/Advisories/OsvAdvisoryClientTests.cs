using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Advisories;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.Advisories;

public sealed class OsvAdvisoryClientTests
{
    [Fact]
    public async Task QueryAdvisoriesAsync_EmptyInput_MakesNoHttpCalls()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No HTTP calls expected for empty input."));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var result = await client.QueryAdvisoriesAsync([]);

        Assert.Empty(result.AdvisoriesByPackage);
        Assert.Equal(0, result.TotalCvesFixedByUpgrades);
        Assert.Empty(result.Warnings);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_SendsCorrectEcosystemsAndDeduplicatesHydration()
    {
        string? capturedBatchBody = null;
        var vulnCalls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsoluteUri == "https://api.osv.dev/v1/querybatch")
            {
                capturedBatchBody = await req.Content!.ReadAsStringAsync(ct);
                return JsonResponse("""
                    {
                      "results": [
                        { "vulns": [ { "id": "GHSA-shared-1" }, { "id": "GHSA-npm-only" } ] },
                        { "vulns": [ { "id": "GHSA-shared-1" } ] },
                        { "vulns": [ { "id": "GHSA-nuget-1" } ] }
                      ]
                    }
                    """);
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.StartsWith("/v1/vulns/", StringComparison.Ordinal))
            {
                var id = Uri.UnescapeDataString(req.RequestUri.AbsolutePath["/v1/vulns/".Length..]);
                vulnCalls.AddOrUpdate(id, 1, (_, count) => count + 1);

                return id switch
                {
                    "GHSA-shared-1" => JsonResponse("""
                        {
                          "id": "GHSA-shared-1",
                          "summary": "Shared advisory across multiple versions",
                          "database_specific": { "severity": "HIGH" },
                          "references": [
                            { "type": "WEB", "url": "https://example.com/blog" },
                            { "type": "ADVISORY", "url": "https://github.com/advisories/GHSA-shared-1" }
                          ],
                          "affected": [
                            {
                              "package": { "name": "semver", "ecosystem": "npm" },
                              "ranges": [
                                {
                                  "type": "SEMVER",
                                  "events": [
                                    { "introduced": "0" },
                                    { "fixed": "5.7.2" }
                                  ]
                                },
                                {
                                  "type": "SEMVER",
                                  "events": [
                                    { "introduced": "6.0.0" },
                                    { "fixed": "6.3.1" }
                                  ]
                                }
                              ]
                            }
                          ]
                        }
                        """),
                    "GHSA-npm-only" => JsonResponse("""
                        {
                          "id": "GHSA-npm-only",
                          "summary": "Low severity npm issue",
                          "database_specific": { "severity": "LOW" },
                          "references": [
                            { "type": "WEB", "url": "https://nvd.nist.gov/vuln/detail/CVE-2023-0001" }
                          ],
                          "affected": [
                            {
                              "package": { "name": "semver", "ecosystem": "npm" },
                              "ranges": [
                                {
                                  "type": "SEMVER",
                                  "events": [
                                    { "introduced": "0" },
                                    { "fixed": "9.0.0" }
                                  ]
                                }
                              ]
                            }
                          ]
                        }
                        """),
                    "GHSA-nuget-1" => JsonResponse("""
                        {
                          "id": "GHSA-nuget-1",
                          "summary": "NuGet serialization issue",
                          "database_specific": { "severity": "MODERATE" },
                          "affected": [
                            {
                              "package": { "name": "Newtonsoft.Json", "ecosystem": "NuGet" },
                              "ranges": [
                                {
                                  "type": "ECOSYSTEM",
                                  "events": [
                                    { "introduced": "0" },
                                    { "fixed": "13.0.1" }
                                  ]
                                }
                              ]
                            }
                          ]
                        }
                        """),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var packages = new[]
        {
            new AdvisoryPackageQuery("npm:semver@5.7.1", "semver", Ecosystem.Npm, "5.7.1", "7.6.0"),
            new AdvisoryPackageQuery("npm:semver@6.3.0", "semver", Ecosystem.Npm, "6.3.0", "7.6.0"),
            new AdvisoryPackageQuery("nuget:newtonsoft.json@12.0.3", "Newtonsoft.Json", Ecosystem.NuGet, "12.0.3", "13.0.3")
        };

        var result = await client.QueryAdvisoriesAsync(packages);

        // Verify querybatch request payload uses exact OSV ecosystem names.
        Assert.NotNull(capturedBatchBody);
        using var batchDoc = JsonDocument.Parse(capturedBatchBody);
        var queries = batchDoc.RootElement.GetProperty("queries");
        Assert.Equal(3, queries.GetArrayLength());
        Assert.Equal("npm", queries[0].GetProperty("package").GetProperty("ecosystem").GetString());
        Assert.Equal("semver", queries[0].GetProperty("package").GetProperty("name").GetString());
        Assert.Equal("5.7.1", queries[0].GetProperty("version").GetString());
        Assert.Equal("NuGet", queries[2].GetProperty("package").GetProperty("ecosystem").GetString());
        Assert.Equal("Newtonsoft.Json", queries[2].GetProperty("package").GetProperty("name").GetString());
        Assert.Equal("12.0.3", queries[2].GetProperty("version").GetString());

        // Each unique vuln ID hydrated exactly once.
        Assert.Equal(1, vulnCalls["GHSA-shared-1"]);
        Assert.Equal(1, vulnCalls["GHSA-npm-only"]);
        Assert.Equal(1, vulnCalls["GHSA-nuget-1"]);

        // Fixed version computed per package version despite shared cached vuln document.
        var semver5 = result.AdvisoriesByPackage["npm:semver@5.7.1"];
        Assert.Equal(2, semver5.Count);
        Assert.Equal("GHSA-shared-1", semver5[0].Id);
        Assert.Equal(AdvisorySeverity.High, semver5[0].Severity);
        Assert.Equal("5.7.2", semver5[0].FixedInVersion);
        Assert.Equal("https://github.com/advisories/GHSA-shared-1", semver5[0].ReferenceUrl);
        Assert.Equal("GHSA-npm-only", semver5[1].Id);
        Assert.Equal("https://nvd.nist.gov/vuln/detail/CVE-2023-0001", semver5[1].ReferenceUrl);
        Assert.Equal("9.0.0", semver5[1].FixedInVersion);

        var semver6 = result.AdvisoriesByPackage["npm:semver@6.3.0"];
        Assert.Single(semver6);
        Assert.Equal("6.3.1", semver6[0].FixedInVersion);

        var newtonsoft = result.AdvisoriesByPackage["nuget:newtonsoft.json@12.0.3"];
        Assert.Single(newtonsoft);
        Assert.Equal(AdvisorySeverity.Medium, newtonsoft[0].Severity);
        Assert.Equal("13.0.1", newtonsoft[0].FixedInVersion);
        Assert.Equal("https://osv.dev/vulnerability/GHSA-nuget-1", newtonsoft[0].ReferenceUrl);

        // GHSA-shared-1 counted ONCE even though it fixes two packages; GHSA-npm-only excluded (9.0.0 > 7.6.0).
        // Total = { GHSA-shared-1, GHSA-nuget-1 } = 2.
        Assert.Equal(2, result.TotalCvesFixedByUpgrades);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_UsesCacheForHydratedVulnerabilities()
    {
        var hydrationHits = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsoluteUri == "https://api.osv.dev/v1/querybatch")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "results": [
                        { "vulns": [ { "id": "GHSA-cache-1" } ] }
                      ]
                    }
                    """));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/vulns/GHSA-cache-1")
            {
                Interlocked.Increment(ref hydrationHits);
                return Task.FromResult(JsonResponse("""
                    {
                      "id": "GHSA-cache-1",
                      "summary": "Cached advisory",
                      "database_specific": { "severity": "HIGH" },
                      "affected": [
                        {
                          "package": { "name": "lodash", "ecosystem": "npm" },
                          "ranges": [
                            {
                              "type": "SEMVER",
                              "events": [ { "introduced": "0" }, { "fixed": "4.17.21" } ]
                            }
                          ]
                        }
                      ]
                    }
                    """));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);
        var query = new[] { new AdvisoryPackageQuery("npm:lodash@4.17.20", "lodash", Ecosystem.Npm, "4.17.20", "4.17.21") };

        var first = await client.QueryAdvisoriesAsync(query);
        var second = await client.QueryAdvisoriesAsync(query);

        Assert.Equal(1, hydrationHits);
        Assert.Equal("4.17.21", first.AdvisoriesByPackage["npm:lodash@4.17.20"][0].FixedInVersion);
        Assert.Equal("4.17.21", second.AdvisoriesByPackage["npm:lodash@4.17.20"][0].FixedInVersion);
        Assert.Equal(1, second.TotalCvesFixedByUpgrades);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_MapsCvssAndDatabaseSeveritiesCorrectly()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "results": [
                        {
                          "vulns": [
                            { "id": "V-CVSS-CRIT" },
                            { "id": "V-CVSS-HIGH" },
                            { "id": "V-CVSS-MED" },
                            { "id": "V-CVSS-LOW" },
                            { "id": "V-DB-MOD" },
                            { "id": "V-UNKNOWN" }
                          ]
                        }
                      ]
                    }
                    """));
            }

            var id = req.RequestUri!.AbsolutePath["/v1/vulns/".Length..];
            var json = id switch
            {
                // CVSS 3.1 base score = 9.8 (Critical)
                "V-CVSS-CRIT" => """
                    { "id": "V-CVSS-CRIT", "summary": "RCE", "severity": [ { "type": "CVSS_V3", "score": "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H" } ] }
                    """,
                // CVSS 3.1 base score = 7.5 (High)
                "V-CVSS-HIGH" => """
                    { "id": "V-CVSS-HIGH", "summary": "DoS", "severity": [ { "type": "CVSS_V3", "score": "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:N/I:N/A:H" } ] }
                    """,
                // CVSS 3.1 base score = 5.3 (Medium)
                "V-CVSS-MED" => """
                    { "id": "V-CVSS-MED", "summary": "Info leak", "severity": [ { "type": "CVSS_V3", "score": "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:L/I:N/A:N" } ] }
                    """,
                // Numeric low score
                "V-CVSS-LOW" => """
                    { "id": "V-CVSS-LOW", "summary": "Minor issue", "severity": [ { "type": "CVSS_V3", "score": "3.1" } ] }
                    """,
                // Database specific MODERATE fallback (with CVSS v4 vector that isn't parsed directly)
                "V-DB-MOD" => """
                    { "id": "V-DB-MOD", "details": "First line of details\nSecond line", "severity": [ { "type": "CVSS_V4", "score": "CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:L/VI:N/VA:N/SC:N/SI:N/SA:N" } ], "database_specific": { "severity": "MODERATE" } }
                    """,
                // No severity info at all
                "V-UNKNOWN" => """
                    { "id": "V-UNKNOWN" }
                    """,
                _ => throw new InvalidOperationException($"Unexpected id: {id}")
            };

            return Task.FromResult(JsonResponse(json));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var result = await client.QueryAdvisoriesAsync(
            [new AdvisoryPackageQuery("npm:pkg@1.0.0", "pkg", Ecosystem.Npm, "1.0.0", "2.0.0")]);

        var byId = result.AdvisoriesByPackage["npm:pkg@1.0.0"].ToDictionary(a => a.Id);
        Assert.Equal(AdvisorySeverity.Critical, byId["V-CVSS-CRIT"].Severity);
        Assert.Equal(AdvisorySeverity.High, byId["V-CVSS-HIGH"].Severity);
        Assert.Equal(AdvisorySeverity.Medium, byId["V-CVSS-MED"].Severity);
        Assert.Equal(AdvisorySeverity.Low, byId["V-CVSS-LOW"].Severity);
        Assert.Equal(AdvisorySeverity.Medium, byId["V-DB-MOD"].Severity);
        Assert.Equal("First line of details", byId["V-DB-MOD"].Summary);
        Assert.Equal(AdvisorySeverity.Unknown, byId["V-UNKNOWN"].Severity);
        Assert.Equal("Security advisory V-UNKNOWN", byId["V-UNKNOWN"].Summary);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_ExtractsLowestApplicableFixedVersionAndFiltersRange()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "results": [
                        {
                          "vulns": [
                            { "id": "GHSA-multi-range" },
                            { "id": "GHSA-unpatched" },
                            { "id": "GHSA-exact-latest" },
                            { "id": "GHSA-above-latest" }
                          ]
                        }
                      ]
                    }
                    """));
            }

            var id = req.RequestUri!.AbsolutePath["/v1/vulns/".Length..];
            var json = id switch
            {
                // Two matching ranges covering 1.5.0: lowest fixed is 1.6.2 (not 2.0.0).
                // Also includes a GIT range (should be ignored) and another package entry (should be ignored).
                "GHSA-multi-range" => """
                    {
                      "id": "GHSA-multi-range",
                      "summary": "Multiple fix ranges",
                      "affected": [
                        {
                          "package": { "name": "other-pkg", "ecosystem": "npm" },
                          "ranges": [
                            { "type": "SEMVER", "events": [ { "introduced": "0" }, { "fixed": "1.5.1" } ] }
                          ]
                        },
                        {
                          "package": { "name": "target", "ecosystem": "npm" },
                          "ranges": [
                            { "type": "GIT", "events": [ { "introduced": "abc123" }, { "fixed": "def456" } ] },
                            { "type": "SEMVER", "events": [ { "introduced": "0" }, { "fixed": "2.0.0" } ] },
                            { "type": "SEMVER", "events": [ { "introduced": "1.0.0" }, { "fixed": "1.6.2" } ] },
                            { "type": "SEMVER", "events": [ { "introduced": "3.0.0" }, { "fixed": "3.1.0" } ] }
                          ]
                        }
                      ]
                    }
                    """,
                // No fixed version (last_affected only) -> excluded from TotalCvesFixedByUpgrades.
                "GHSA-unpatched" => """
                    {
                      "id": "GHSA-unpatched",
                      "summary": "No patch available",
                      "affected": [
                        {
                          "package": { "name": "target", "ecosystem": "npm" },
                          "ranges": [
                            { "type": "SEMVER", "events": [ { "introduced": "0" }, { "last_affected": "2.5.0" } ] }
                          ]
                        }
                      ]
                    }
                    """,
                // fixedIn == latestVersion (2.5.0 <= 2.5.0) -> INCLUDED.
                "GHSA-exact-latest" => """
                    {
                      "id": "GHSA-exact-latest",
                      "summary": "Fixed right at latest",
                      "affected": [
                        {
                          "package": { "name": "target", "ecosystem": "npm" },
                          "ranges": [
                            { "type": "SEMVER", "events": [ { "introduced": "0" }, { "fixed": "2.5.0" } ] }
                          ]
                        }
                      ]
                    }
                    """,
                // fixedIn > latestVersion (2.5.1 > 2.5.0) -> EXCLUDED.
                "GHSA-above-latest" => """
                    {
                      "id": "GHSA-above-latest",
                      "summary": "Fixed only above latest",
                      "affected": [
                        {
                          "package": { "name": "target", "ecosystem": "npm" },
                          "ranges": [
                            { "type": "SEMVER", "events": [ { "introduced": "0" }, { "fixed": "2.5.1" } ] }
                          ]
                        }
                      ]
                    }
                    """,
                _ => throw new InvalidOperationException($"Unexpected id: {id}")
            };

            return Task.FromResult(JsonResponse(json));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var result = await client.QueryAdvisoriesAsync(
            [new AdvisoryPackageQuery("npm:target@1.5.0", "target", Ecosystem.Npm, "1.5.0", "2.5.0")]);

        var byId = result.AdvisoriesByPackage["npm:target@1.5.0"].ToDictionary(a => a.Id);
        Assert.Equal("1.6.2", byId["GHSA-multi-range"].FixedInVersion);
        Assert.Null(byId["GHSA-unpatched"].FixedInVersion);
        Assert.Equal("2.5.0", byId["GHSA-exact-latest"].FixedInVersion);
        Assert.Equal("2.5.1", byId["GHSA-above-latest"].FixedInVersion);

        // Only GHSA-multi-range (1.6.2) and GHSA-exact-latest (2.5.0) satisfy 1.5.0 < fixed <= 2.5.0.
        Assert.Equal(2, result.TotalCvesFixedByUpgrades);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_ChunksLargeBatches()
    {
        var batchSizes = new List<int>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsoluteUri == "https://api.osv.dev/v1/querybatch")
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var count = doc.RootElement.GetProperty("queries").GetArrayLength();
                batchSizes.Add(count);

                var emptyResults = string.Join(',', Enumerable.Repeat("{}", count));
                return JsonResponse($"{{\"results\":[{emptyResults}]}}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var packages = Enumerable.Range(0, OsvAdvisoryClient.MaxBatchSize + 5)
            .Select(i => new AdvisoryPackageQuery($"npm:pkg-{i}@1.0.0", $"pkg-{i}", Ecosystem.Npm, "1.0.0", "1.1.0"))
            .ToList();

        var result = await client.QueryAdvisoriesAsync(packages);

        Assert.Equal([OsvAdvisoryClient.MaxBatchSize, 5], batchSizes);
        Assert.Equal(packages.Count, result.AdvisoriesByPackage.Count);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_BatchHttp500_DegradesGracefullyWithWarning()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                ReasonPhrase = "Internal Server Error"
            }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var result = await client.QueryAdvisoriesAsync(
            [new AdvisoryPackageQuery("npm:express@4.17.1", "express", Ecosystem.Npm, "4.17.1", "4.19.2")]);

        Assert.Empty(result.AdvisoriesByPackage["npm:express@4.17.1"]);
        Assert.Equal(0, result.TotalCvesFixedByUpgrades);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.OsvLookupFailed, warning.Code);
        Assert.Equal(AnalysisStage.Advisories, warning.Stage);
        Assert.Contains("500", warning.Message);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_BatchTimeout_DegradesGracefullyWithWarning()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("The request timed out.", new TimeoutException("Simulated timeout")));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var result = await client.QueryAdvisoriesAsync(
            [new AdvisoryPackageQuery("nuget:serilog@2.10.0", "Serilog", Ecosystem.NuGet, "2.10.0", "3.1.1")]);

        Assert.Empty(result.AdvisoriesByPackage["nuget:serilog@2.10.0"]);
        Assert.Equal(0, result.TotalCvesFixedByUpgrades);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.OsvLookupFailed, warning.Code);
        Assert.Equal(AnalysisStage.Advisories, warning.Stage);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_PartialHydrationFailure_KeepsSucceededAndEmitsWarning()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "results": [
                        { "vulns": [ { "id": "GHSA-ok" }, { "id": "GHSA-fail" } ] }
                      ]
                    }
                    """));
            }

            if (req.RequestUri!.AbsolutePath == "/v1/vulns/GHSA-ok")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "id": "GHSA-ok",
                      "summary": "Valid advisory",
                      "database_specific": { "severity": "HIGH" },
                      "affected": [
                        {
                          "package": { "name": "axios", "ecosystem": "npm" },
                          "ranges": [
                            { "type": "SEMVER", "events": [ { "introduced": "0" }, { "fixed": "1.6.0" } ] }
                          ]
                        }
                      ]
                    }
                    """));
            }

            if (req.RequestUri.AbsolutePath == "/v1/vulns/GHSA-fail")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    ReasonPhrase = "Internal Server Error"
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var result = await client.QueryAdvisoriesAsync(
            [new AdvisoryPackageQuery("npm:axios@1.5.0", "axios", Ecosystem.Npm, "1.5.0", "1.6.8")]);

        var advisories = result.AdvisoriesByPackage["npm:axios@1.5.0"];
        var advisory = Assert.Single(advisories);
        Assert.Equal("GHSA-ok", advisory.Id);
        Assert.Equal(1, result.TotalCvesFixedByUpgrades);

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.OsvLookupFailed, warning.Code);
        Assert.Equal(AnalysisStage.Advisories, warning.Stage);
        Assert.Contains("GHSA-fail", warning.Message);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_RespectsMaxConcurrentRequestsLimit()
    {
        const int maxConcurrency = 2;
        var currentInFlight = 0;
        var maxObserved = 0;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return JsonResponse("""
                    {
                      "results": [
                        {
                          "vulns": [
                            { "id": "GHSA-1" },
                            { "id": "GHSA-2" },
                            { "id": "GHSA-3" },
                            { "id": "GHSA-4" },
                            { "id": "GHSA-5" },
                            { "id": "GHSA-6" }
                          ]
                        }
                      ]
                    }
                    """);
            }

            var inFlight = Interlocked.Increment(ref currentInFlight);
            UpdateMax(ref maxObserved, inFlight);
            try
            {
                await Task.Delay(25, ct);
                var id = req.RequestUri!.AbsolutePath["/v1/vulns/".Length..];
                return JsonResponse($"{{\"id\":\"{id}\",\"summary\":\"s\"}}");
            }
            finally
            {
                Interlocked.Decrement(ref currentInFlight);
            }
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache, maxConcurrentRequests: maxConcurrency);

        var result = await client.QueryAdvisoriesAsync(
            [new AdvisoryPackageQuery("npm:pkg@1.0.0", "pkg", Ecosystem.Npm, "1.0.0", "2.0.0")]);

        Assert.Equal(6, result.AdvisoriesByPackage["npm:pkg@1.0.0"].Count);
        Assert.InRange(maxObserved, 1, maxConcurrency);
    }

    [Fact]
    public async Task QueryAdvisoriesAsync_ExtractsCveIdsFromIdAndAliases()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsoluteUri == "https://api.osv.dev/v1/querybatch")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "results": [
                        { "vulns": [ { "id": "GHSA-alias-0001" }, { "id": "CVE-2024-99999" } ] }
                      ]
                    }
                    """));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/vulns/GHSA-alias-0001")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "id": "GHSA-alias-0001",
                      "aliases": ["cve-2023-12345", "PYSEC-2023-1", "CVE-2023-12345", "CVE-2024-0001"],
                      "summary": "Advisory with CVE aliases"
                    }
                    """));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/vulns/CVE-2024-99999")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "id": "CVE-2024-99999",
                      "summary": "Direct CVE advisory"
                    }
                    """));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = CreateClient(handler, cache);

        var result = await client.QueryAdvisoriesAsync(
            [new AdvisoryPackageQuery("npm:pkg@1.0.0", "pkg", Ecosystem.Npm, "1.0.0", "2.0.0")]);

        Assert.NotNull(result.CveIdsByAdvisoryId);
        Assert.Equal(["CVE-2023-12345", "CVE-2024-0001"], result.CveIdsByAdvisoryId["GHSA-alias-0001"]);
        Assert.Equal(["CVE-2024-99999"], result.CveIdsByAdvisoryId["CVE-2024-99999"]);
    }

    private static OsvAdvisoryClient CreateClient(
        HttpMessageHandler handler,
        IMemoryCache cache,
        int maxConcurrentRequests = 8,
        int cacheTtlMinutes = 15)
    {
        var factory = new StubHttpClientFactory(handler);
        var options = Options.Create(new AnalyzerOptions
        {
            MaxConcurrentRequests = maxConcurrentRequests,
            PackageCacheTtlMinutes = cacheTtlMinutes
        });

        return new OsvAdvisoryClient(factory, cache, options);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        while (candidate > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                return;
            }
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            return responder(request, cancellationToken);
        }
    }
}
