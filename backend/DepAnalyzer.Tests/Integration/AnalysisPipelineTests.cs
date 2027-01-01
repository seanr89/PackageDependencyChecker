using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Advisories;
using DepAnalyzer.Api.Services.Changelogs;
using DepAnalyzer.Api.Services.Health;
using DepAnalyzer.Api.Services.Parsers;
using DepAnalyzer.Api.Services.Registries;
using DepAnalyzer.Api.Services.RepoScanner;
using DepAnalyzer.Api.Services.Updates;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DepAnalyzer.Tests.Integration;

public sealed class AnalysisPipelineTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null
    };

    private const string SamplePackageJson = """
        {
          "name": "sample-web-app",
          "version": "1.0.0",
          "engines": {
            "node": ">=20"
          },
          "dependencies": {
            "lodash": "4.17.20"
          },
          "devDependencies": {
            "chalk": "5.3.0"
          }
        }
        """;

    private const string SamplePackageLockJson = """
        {
          "name": "sample-web-app",
          "version": "1.0.0",
          "lockfileVersion": 3,
          "requires": true,
          "packages": {
            "": {
              "name": "sample-web-app",
              "version": "1.0.0",
              "engines": {
                "node": ">=20"
              },
              "dependencies": {
                "lodash": "4.17.20"
              },
              "devDependencies": {
                "chalk": "5.3.0"
              }
            },
            "node_modules/lodash": {
              "version": "4.17.20"
            },
            "node_modules/chalk": {
              "version": "5.3.0",
              "dev": true
            }
          }
        }
        """;

    private const string SampleCsproj = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net8.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Newtonsoft.Json" Version="12.0.3" />
          </ItemGroup>
        </Project>
        """;

    private readonly WebApplicationFactory<Program> _baseFactory;

    public AnalysisPipelineTests(WebApplicationFactory<Program> baseFactory)
    {
        _baseFactory = baseFactory;
    }

    [Fact]
    public async Task Upload_StreamsOrderedSseStages_AndReturnsCompletedAnalysisResponse()
    {
        using var factory = CreateFactoryWithFakes(
            registryClient: new FakeRegistryClient(
                Ecosystem.Npm,
                queries => new RegistryBatchResult(
                    queries.ToDictionary(
                        q => q.PackageKey,
                        q => q.Name == "lodash"
                            ? new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: "5.0.0",
                                LatestCompatibleVersion: "5.0.0",
                                IsRuntimeCompatible: true,
                                RepositoryUrl: "https://github.com/lodash/lodash")
                            : new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: q.CurrentVersion,
                                LatestCompatibleVersion: q.CurrentVersion,
                                IsRuntimeCompatible: true)),
                    [])),
            advisoryClient: new FakeAdvisoryClient(queries =>
            {
                var lodash = queries.First(q => q.Name == "lodash");
                return new AdvisoryLookupResult(
                    new Dictionary<string, IReadOnlyList<SecurityAdvisory>>
                    {
                        [lodash.PackageKey] =
                        [
                            new SecurityAdvisory(
                                "GHSA-test-0001",
                                AdvisorySeverity.High,
                                "Prototype pollution",
                                FixedInVersion: "4.17.21")
                        ]
                    },
                    TotalCvesFixedByUpgrades: 1,
                    Warnings: []);
            }),
            changelogAnalyzer: new FakeChangelogAnalyzer(queries =>
            {
                var lodash = queries.First(q => q.Name == "lodash");
                return new ChangelogAnalysisResult(
                    new Dictionary<string, PackageChangelogResult>
                    {
                        [lodash.PackageKey] = new PackageChangelogResult(
                            lodash.PackageKey,
                            [
                                new BreakingChangeItem(
                                    "5.0.0",
                                    "Removed legacy helpers",
                                    "Removed `_.template`.",
                                    ["_.template"],
                                    "https://github.com/lodash/lodash/releases/tag/5.0.0")
                            ],
                            "https://github.com/lodash/lodash/releases")
                    },
                    [
                        new AnalysisWarning(
                            WarningCode.GitHubTransitiveSkipped,
                            AnalysisStage.Changelogs,
                            "Transitive changelog lookups skipped.")
                    ]);
            }));

        using var client = factory.CreateClient();
        using var form = CreateMultipartForm(
            ("package.json", SamplePackageJson),
            ("package-lock.json", SamplePackageLockJson));

        using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);

        var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);
        Assert.False(string.IsNullOrWhiteSpace(accepted.AnalysisId));
        Assert.Equal(AnalysisStage.Queued, accepted.Status);
        Assert.Equal($"/api/analysis/{accepted.AnalysisId}/events", accepted.EventsUrl);
        Assert.Equal($"/api/analysis/{accepted.AnalysisId}", accepted.ResultUrl);

        var events = await ReadSseEventsAsync(client, accepted.EventsUrl);
        var distinctOrderedStages = CollapseConsecutiveStages(events.Select(e => e.Stage));
        Assert.Equal(
            [
                AnalysisStage.Queued,
                AnalysisStage.Parsing,
                AnalysisStage.Registries,
                AnalysisStage.Advisories,
                AnalysisStage.Changelogs,
                AnalysisStage.Scoring,
                AnalysisStage.Completed
            ],
            distinctOrderedStages);

        Assert.Equal(100, events[^1].Percent);

        using var resultResponse = await client.GetAsync(accepted.ResultUrl);
        Assert.Equal(HttpStatusCode.OK, resultResponse.StatusCode);

        var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);
        Assert.Equal(accepted.AnalysisId, analysis.AnalysisId);
        Assert.Equal(Ecosystem.Npm, analysis.Ecosystem);
        Assert.Equal("sample-web-app", analysis.ProjectName);
        Assert.Equal(">=20", analysis.TargetRuntime);

        Assert.Equal(2, analysis.Summary.TotalPackages);
        Assert.Equal(1, analysis.Summary.UpgradeablePackages);
        Assert.Equal(1, analysis.Summary.TotalCvesFixedByUpgrades);
        Assert.True(analysis.Summary.RiskCounts.ContainsKey(RiskLevel.Critical));
        Assert.True(analysis.Summary.RiskCounts.ContainsKey(RiskLevel.High));
        Assert.True(analysis.Summary.RiskCounts.ContainsKey(RiskLevel.Medium));
        Assert.True(analysis.Summary.RiskCounts.ContainsKey(RiskLevel.Low));
        Assert.Equal(2, analysis.Summary.RiskCounts.Values.Sum());

        var lodashResult = Assert.Single(analysis.Packages, p => p.Name == "lodash");
        Assert.Equal(SemVerJump.Major, lodashResult.SemVerJump);
        Assert.Equal(RiskLevel.Critical, lodashResult.RiskLevel);
        Assert.Equal(80, lodashResult.RiskScore); // Major(45) + DirectRuntime(15) + Breaking(20)
        Assert.Single(lodashResult.SecurityAdvisories);
        Assert.Single(lodashResult.BreakingChanges);
        Assert.Equal("https://github.com/lodash/lodash/releases", lodashResult.ReleaseNotesUrl);

        var chalkResult = Assert.Single(analysis.Packages, p => p.Name == "chalk");
        Assert.Equal(SemVerJump.None, chalkResult.SemVerJump);
        Assert.Equal(RiskLevel.Low, chalkResult.RiskLevel);
        Assert.Equal(0, chalkResult.RiskScore);

        Assert.Contains(analysis.Warnings, w => w.Code == WarningCode.GitHubTransitiveSkipped);
    }

    [Fact]
    public async Task LateSseSubscriber_AfterCompletion_ReplaysFullHistoryAndClosesCleanly()
    {
        using var factory = CreateFactoryWithFakes(
            registryClient: new FakeRegistryClient(
                Ecosystem.Npm,
                queries => new RegistryBatchResult(
                    queries.ToDictionary(
                        q => q.PackageKey,
                        q => new RegistryLookupResult(
                            q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                            q.CurrentVersion, q.CurrentVersion, IsRuntimeCompatible: true)),
                    [])),
            advisoryClient: new FakeAdvisoryClient(_ => new AdvisoryLookupResult(
                new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(), 0, [])),
            changelogAnalyzer: new FakeChangelogAnalyzer(_ => new ChangelogAnalysisResult(
                new Dictionary<string, PackageChangelogResult>(), [])));

        using var client = factory.CreateClient();
        using var form = CreateMultipartForm(("package-lock.json", SamplePackageLockJson));

        using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
        var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

        // Wait for completion BEFORE connecting to SSE.
        await WaitForCompletionAsync(client, accepted.ResultUrl);

        var replayed = await ReadSseEventsAsync(client, accepted.EventsUrl);
        var stages = CollapseConsecutiveStages(replayed.Select(e => e.Stage));
        Assert.Equal(
            [
                AnalysisStage.Queued,
                AnalysisStage.Parsing,
                AnalysisStage.Registries,
                AnalysisStage.Advisories,
                AnalysisStage.Changelogs,
                AnalysisStage.Scoring,
                AnalysisStage.Completed
            ],
            stages);
    }

    [Fact]
    public async Task UnknownAnalysisId_Returns404OnResultAndEvents()
    {
        using var client = _baseFactory.CreateClient();

        using var resultResponse = await client.GetAsync("/api/analysis/nonexistent-id-123");
        Assert.Equal(HttpStatusCode.NotFound, resultResponse.StatusCode);
        await AssertProblemDetailsAsync(resultResponse);

        using var eventsResponse = await client.GetAsync("/api/analysis/nonexistent-id-123/events");
        Assert.Equal(HttpStatusCode.NotFound, eventsResponse.StatusCode);
        await AssertProblemDetailsAsync(eventsResponse);
    }

    [Fact]
    public async Task InvalidUploads_Return400ProblemDetails()
    {
        using var client = _baseFactory.CreateClient();

        // Non-multipart request
        using (var jsonContent = new StringContent("{}", Encoding.UTF8, "application/json"))
        using (var response = await client.PostAsync("/api/analyze/upload", jsonContent))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await AssertProblemDetailsAsync(response);
        }

        // Empty multipart form (no files, no manifestId)
        using (var emptyForm = new MultipartFormDataContent())
        {
            emptyForm.Add(new StringContent(string.Empty), "repoPath");
            using var response = await client.PostAsync("/api/analyze/upload", emptyForm);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await AssertProblemDetailsAsync(response);
        }

        // Unsupported file extension
        using (var badExtForm = CreateMultipartForm(("notes.txt", "hello")))
        using (var response = await client.PostAsync("/api/analyze/upload", badExtForm))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await AssertProblemDetailsAsync(response);
        }

        // Mixed npm and NuGet ecosystems
        using (var mixedForm = CreateMultipartForm(
                   ("package.json", SamplePackageJson),
                   ("App.csproj", SampleCsproj)))
        using (var response = await client.PostAsync("/api/analyze/upload", mixedForm))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await AssertProblemDetailsAsync(response);
        }

        // manifestId without repoPath
        using (var missingRepoForm = new MultipartFormDataContent())
        {
            missingRepoForm.Add(new StringContent("manifest-1"), "manifestId");
            using var response = await client.PostAsync("/api/analyze/upload", missingRepoForm);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await AssertProblemDetailsAsync(response);
        }

        // Non-existent repoPath
        var missingPath = Path.Combine(Path.GetTempPath(), $"dep-analyzer-missing-{Guid.NewGuid():N}");
        using (var missingPathForm = CreateMultipartForm(("package-lock.json", SamplePackageLockJson)))
        {
            missingPathForm.Add(new StringContent(missingPath), "repoPath");
            using var response = await client.PostAsync("/api/analyze/upload", missingPathForm);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await AssertProblemDetailsAsync(response);
        }
    }

    [Fact]
    public async Task ModeB_WithManifestIdAndUsageScanner_PopulatesUsageLocations()
    {
        var tempDir = Directory.CreateTempSubdirectory("dep-analyzer-modeb-");
        try
        {
            var fakeDiscovery = new FakeRepoDiscoveryService(
                new LoadedRepoManifest(
                    new DiscoveredManifest(
                        Id: "nuget-app-1",
                        Ecosystem: Ecosystem.NuGet,
                        DisplayName: "SampleApp",
                        PrimaryFile: "SampleApp.csproj",
                        SupportingFiles: [],
                        HasLockfile: false),
                    [new ManifestFileInput("SampleApp.csproj", SampleCsproj)],
                    []));

            var fakeUsageScanner = new FakeUsageScanner((_, targets) =>
            {
                var newtonsoft = targets.First(t => t.Name == "Newtonsoft.Json");
                return new UsageScanResult(
                    new Dictionary<string, IReadOnlyList<UsageLocation>>
                    {
                        [newtonsoft.PackageKey] =
                        [
                            new UsageLocation("src/Program.cs", 3, "using Newtonsoft.Json;")
                        ]
                    },
                    []);
            });

            using var factory = CreateFactoryWithFakes(
                registryClient: new FakeRegistryClient(
                    Ecosystem.NuGet,
                    queries => new RegistryBatchResult(
                        queries.ToDictionary(
                            q => q.PackageKey,
                            q => new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.NuGet, q.CurrentVersion,
                                LatestVersion: "13.0.3",
                                LatestCompatibleVersion: "13.0.3",
                                IsRuntimeCompatible: true,
                                RepositoryUrl: "https://github.com/JamesNK/Newtonsoft.Json")),
                        [])),
                advisoryClient: new FakeAdvisoryClient(_ => new AdvisoryLookupResult(
                    new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(), 0, [])),
                changelogAnalyzer: new FakeChangelogAnalyzer(_ => new ChangelogAnalysisResult(
                    new Dictionary<string, PackageChangelogResult>(), [])),
                repoDiscoveryService: fakeDiscovery,
                usageScanner: fakeUsageScanner);

            using var client = factory.CreateClient();
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(tempDir.FullName), "repoPath");
            form.Add(new StringContent("nuget-app-1"), "manifestId");

            using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
            Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
            var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

            var events = await ReadSseEventsAsync(client, accepted.EventsUrl);
            var stages = CollapseConsecutiveStages(events.Select(e => e.Stage));
            Assert.Equal(
                [
                    AnalysisStage.Queued,
                    AnalysisStage.Parsing,
                    AnalysisStage.Registries,
                    AnalysisStage.Advisories,
                    AnalysisStage.Changelogs,
                    AnalysisStage.Usage,
                    AnalysisStage.Scoring,
                    AnalysisStage.Completed
                ],
                stages);

            using var resultResponse = await client.GetAsync(accepted.ResultUrl);
            Assert.Equal(HttpStatusCode.OK, resultResponse.StatusCode);
            var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);

            Assert.Equal(Ecosystem.NuGet, analysis.Ecosystem);
            var pkg = Assert.Single(analysis.Packages);
            Assert.Equal("Newtonsoft.Json", pkg.Name);
            var usage = Assert.Single(pkg.UsageLocations);
            Assert.Equal("src/Program.cs", usage.FilePath);
            Assert.Equal(3, usage.LineNumber);
            // Major(45) + DirectRuntime(15) + ConfirmedUsage(25) = 85 -> Critical
            Assert.Equal(85, pkg.RiskScore);
            Assert.Equal(RiskLevel.Critical, pkg.RiskLevel);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ModeB_VulnerableDirectPatchPackage_TriggersUsageScannerWithoutAddingRiskPenalty()
    {
        var tempDir = Directory.CreateTempSubdirectory("dep-analyzer-modeb-cve-");
        try
        {
            IReadOnlyCollection<UsageScanTarget>? capturedTargets = null;
            var fakeUsageScanner = new FakeUsageScanner((_, targets) =>
            {
                capturedTargets = targets.ToList();
                var lodash = targets.First(t => t.Name == "lodash");
                return new UsageScanResult(
                    new Dictionary<string, IReadOnlyList<UsageLocation>>
                    {
                        [lodash.PackageKey] =
                        [
                            new UsageLocation("src/util.ts", 2, "import _ from 'lodash';")
                        ]
                    },
                    []);
            });

            using var factory = CreateFactoryWithFakes(
                registryClient: new FakeRegistryClient(
                    Ecosystem.Npm,
                    queries => new RegistryBatchResult(
                        queries.ToDictionary(
                            q => q.PackageKey,
                            q => new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: q.Name == "lodash" ? "4.17.21" : q.CurrentVersion,
                                LatestCompatibleVersion: q.Name == "lodash" ? "4.17.21" : q.CurrentVersion,
                                IsRuntimeCompatible: true)),
                        [])),
                advisoryClient: new FakeAdvisoryClient(queries =>
                {
                    var lodash = queries.First(q => q.Name == "lodash");
                    return new AdvisoryLookupResult(
                        new Dictionary<string, IReadOnlyList<SecurityAdvisory>>
                        {
                            [lodash.PackageKey] =
                            [
                                new SecurityAdvisory(
                                    "GHSA-patch-cve",
                                    AdvisorySeverity.Critical,
                                    "Prototype pollution",
                                    FixedInVersion: "4.17.21")
                            ]
                        },
                        TotalCvesFixedByUpgrades: 1,
                        Warnings: []);
                }),
                changelogAnalyzer: new FakeChangelogAnalyzer(_ => new ChangelogAnalysisResult(
                    new Dictionary<string, PackageChangelogResult>(), [])),
                usageScanner: fakeUsageScanner);

            using var client = factory.CreateClient();
            using var form = CreateMultipartForm(
                ("package.json", SamplePackageJson),
                ("package-lock.json", SamplePackageLockJson));
            form.Add(new StringContent(tempDir.FullName), "repoPath");

            using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
            Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
            var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

            await WaitForCompletionAsync(client, accepted.ResultUrl);
            using var resultResponse = await client.GetAsync(accepted.ResultUrl);
            Assert.Equal(HttpStatusCode.OK, resultResponse.StatusCode);
            var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);

            Assert.NotNull(capturedTargets);
            var scannedTarget = Assert.Single(capturedTargets);
            Assert.Equal("lodash", scannedTarget.Name);
            Assert.Equal(SemVerJump.Patch, scannedTarget.SemVerJump);
            Assert.True(scannedTarget.HasSecurityAdvisories);

            var lodashResult = Assert.Single(analysis.Packages, p => p.Name == "lodash");
            var usage = Assert.Single(lodashResult.UsageLocations);
            Assert.Equal("src/util.ts", usage.FilePath);
            // Patch(5) + DirectRuntime(15) = 20 -> Low (must NOT add +25 usage penalty)
            Assert.Equal(20, lodashResult.RiskScore);
            Assert.Equal(RiskLevel.Low, lodashResult.RiskLevel);
            Assert.DoesNotContain(lodashResult.RiskFactors, f => f.Contains("usage", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UploadWithRepoPath_WithoutUsageScanner_EmitsUsageScanSkippedWarningAndCompletes()
    {
        var tempDir = Directory.CreateTempSubdirectory("dep-analyzer-nousage-");
        try
        {
            using var factory = CreateFactoryWithFakes(
                registryClient: new FakeRegistryClient(
                    Ecosystem.Npm,
                    queries => new RegistryBatchResult(
                        queries.ToDictionary(
                            q => q.PackageKey,
                            q => new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: q.Name == "lodash" ? "5.0.0" : q.CurrentVersion,
                                LatestCompatibleVersion: q.Name == "lodash" ? "5.0.0" : q.CurrentVersion,
                                IsRuntimeCompatible: true)),
                        [])),
                advisoryClient: new FakeAdvisoryClient(_ => new AdvisoryLookupResult(
                    new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(), 0, [])),
                changelogAnalyzer: new FakeChangelogAnalyzer(_ => new ChangelogAnalysisResult(
                    new Dictionary<string, PackageChangelogResult>(), [])));

            using var client = factory.CreateClient();
            using var form = CreateMultipartForm(
                ("package.json", SamplePackageJson),
                ("package-lock.json", SamplePackageLockJson));
            form.Add(new StringContent(tempDir.FullName), "repoPath");

            using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
            Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
            var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

            var events = await ReadSseEventsAsync(client, accepted.EventsUrl);
            Assert.Contains(events, e => e.Stage == AnalysisStage.Usage);
            Assert.Equal(AnalysisStage.Completed, events[^1].Stage);

            using var resultResponse = await client.GetAsync(accepted.ResultUrl);
            Assert.Equal(HttpStatusCode.OK, resultResponse.StatusCode);
            var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);

            var warning = Assert.Single(analysis.Warnings, w => w.Code == WarningCode.UsageScanSkipped);
            Assert.Equal(AnalysisStage.Usage, warning.Stage);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Upload_Returns202WhileRunning_AndReturns500ProblemDetailsOnFailure()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var factory = CreateFactoryWithFakes(
            registryClient: new FakeRegistryClient(
                Ecosystem.Npm,
                async (_, ct) =>
                {
                    started.TrySetResult();
                    await gate.Task.WaitAsync(ct);
                    throw new InvalidOperationException("Simulated fatal registry failure.");
                }),
            advisoryClient: new FakeAdvisoryClient(_ => new AdvisoryLookupResult(
                new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(), 0, [])),
            changelogAnalyzer: new FakeChangelogAnalyzer(_ => new ChangelogAnalysisResult(
                new Dictionary<string, PackageChangelogResult>(), [])));

        using var client = factory.CreateClient();
        using var form = CreateMultipartForm(("package-lock.json", SamplePackageLockJson));

        using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
        var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var inProgressResponse = await client.GetAsync(accepted.ResultUrl);
        Assert.Equal(HttpStatusCode.Accepted, inProgressResponse.StatusCode);
        var latestProgress = await DeserializeAsync<AnalysisProgressEvent>(inProgressResponse.Content);
        Assert.Equal(AnalysisStage.Registries, latestProgress.Stage);

        gate.SetResult();

        var events = await ReadSseEventsAsync(client, accepted.EventsUrl);
        Assert.Equal(AnalysisStage.Failed, events[^1].Stage);
        Assert.Contains("Simulated fatal registry failure", events[^1].ErrorMessage);

        using var failedResponse = await client.GetAsync(accepted.ResultUrl);
        Assert.Equal(HttpStatusCode.InternalServerError, failedResponse.StatusCode);
        await AssertProblemDetailsAsync(failedResponse);
    }

    [Fact]
    public async Task ModeB_WithoutRepoDiscoveryService_FailsCleanlyWith500ProblemDetails()
    {
        var tempDir = Directory.CreateTempSubdirectory("dep-analyzer-nodiscovery-");
        try
        {
            using var factory = _baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.RemoveAll<IRepoDiscoveryService>()));
            using var client = factory.CreateClient();
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(tempDir.FullName), "repoPath");
            form.Add(new StringContent("manifest-xyz"), "manifestId");

            using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
            Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
            var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

            var events = await ReadSseEventsAsync(client, accepted.EventsUrl);
            Assert.Equal(AnalysisStage.Failed, events[^1].Stage);
            Assert.Contains("discovery", events[^1].ErrorMessage, StringComparison.OrdinalIgnoreCase);

            using var failedResponse = await client.GetAsync(accepted.ResultUrl);
            Assert.Equal(HttpStatusCode.InternalServerError, failedResponse.StatusCode);
            await AssertProblemDetailsAsync(failedResponse);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private WebApplicationFactory<Program> CreateFactoryWithFakes(
        IRegistryClient registryClient,
        IAdvisoryClient advisoryClient,
        IChangelogAnalyzer changelogAnalyzer,
        IRepoDiscoveryService? repoDiscoveryService = null,
        IUsageScanner? usageScanner = null,
        IPackageHealthAnalyzer? healthAnalyzer = null,
        IAdvisoryEnrichmentClient? advisoryEnrichmentClient = null)
    {
        return _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IRegistryClient>();
                services.RemoveAll<IAdvisoryClient>();
                services.RemoveAll<IAdvisoryEnrichmentClient>();
                services.RemoveAll<IChangelogAnalyzer>();
                services.RemoveAll<IPackageHealthAnalyzer>();
                services.RemoveAll<IRepoDiscoveryService>();
                services.RemoveAll<IUsageScanner>();

                services.AddSingleton(registryClient);
                services.AddSingleton(advisoryClient);
                services.AddSingleton<IAdvisoryEnrichmentClient>(
                    advisoryEnrichmentClient ?? new FakeAdvisoryEnrichmentClient());
                services.AddSingleton(changelogAnalyzer);
                services.AddSingleton<IPackageHealthAnalyzer>(
                    healthAnalyzer ?? new FakePackageHealthAnalyzer());

                if (repoDiscoveryService is not null)
                {
                    services.AddSingleton(repoDiscoveryService);
                }

                if (usageScanner is not null)
                {
                    services.AddSingleton(usageScanner);
                }
            });
        });
    }

    private static MultipartFormDataContent CreateMultipartForm(params (string FileName, string Content)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var (fileName, content) in files)
        {
            var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, "files", fileName);
        }

        return form;
    }

    private static async Task<List<AnalysisProgressEvent>> ReadSseEventsAsync(HttpClient client, string eventsUrl)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, eventsUrl);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var events = new List<AnalysisProgressEvent>();
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? currentEvent = null;
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                Assert.Equal("progress", currentEvent);
                var json = line["data:".Length..].Trim();
                var evt = JsonSerializer.Deserialize<AnalysisProgressEvent>(json, JsonOptions);
                Assert.NotNull(evt);
                events.Add(evt);
            }
        }

        return events;
    }

    private static async Task WaitForCompletionAsync(HttpClient client, string resultUrl)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await client.GetAsync(resultUrl);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return;
            }

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            await Task.Delay(25);
        }

        throw new TimeoutException($"Analysis at '{resultUrl}' did not complete in time.");
    }

    private static List<AnalysisStage> CollapseConsecutiveStages(IEnumerable<AnalysisStage> stages)
    {
        var collapsed = new List<AnalysisStage>();
        foreach (var stage in stages)
        {
            if (collapsed.Count == 0 || collapsed[^1] != stage)
            {
                collapsed.Add(stage);
            }
        }

        return collapsed;
    }

    private static async Task<T> DeserializeAsync<T>(HttpContent content)
    {
        var json = await content.ReadAsStringAsync();
        var value = JsonSerializer.Deserialize<T>(json, JsonOptions);
        Assert.NotNull(value);
        return value;
    }

    private static async Task AssertProblemDetailsAsync(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("status", out _));
        Assert.True(doc.RootElement.TryGetProperty("title", out _));
    }

    private sealed class FakeRegistryClient : IRegistryClient
    {
        private readonly Func<IReadOnlyCollection<RegistryLookupQuery>, CancellationToken, Task<RegistryBatchResult>> _handler;

        public FakeRegistryClient(
            Ecosystem ecosystem,
            Func<IReadOnlyCollection<RegistryLookupQuery>, RegistryBatchResult> handler)
            : this(ecosystem, (queries, _) => Task.FromResult(handler(queries)))
        {
        }

        public FakeRegistryClient(
            Ecosystem ecosystem,
            Func<IReadOnlyCollection<RegistryLookupQuery>, CancellationToken, Task<RegistryBatchResult>> handler)
        {
            Ecosystem = ecosystem;
            _handler = handler;
        }

        public Ecosystem Ecosystem { get; }

        public Task<RegistryBatchResult> LookupAsync(
            IReadOnlyCollection<RegistryLookupQuery> queries,
            CancellationToken cancellationToken = default) =>
            _handler(queries, cancellationToken);
    }

    private sealed class FakeAdvisoryClient(
        Func<IReadOnlyCollection<AdvisoryPackageQuery>, AdvisoryLookupResult> handler) : IAdvisoryClient
    {
        public Task<AdvisoryLookupResult> QueryAdvisoriesAsync(
            IReadOnlyCollection<AdvisoryPackageQuery> packages,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(packages));
    }

    private sealed class FakeChangelogAnalyzer(
        Func<IReadOnlyCollection<ChangelogQuery>, ChangelogAnalysisResult> handler) : IChangelogAnalyzer
    {
        public Task<ChangelogAnalysisResult> AnalyzeAsync(
            IReadOnlyCollection<ChangelogQuery> packages,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(packages));
    }

    private sealed class FakeRepoDiscoveryService(LoadedRepoManifest loaded) : IRepoDiscoveryService
    {
        public Task<RepoDiscoveryResponse> DiscoverAsync(
            string repoPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RepoDiscoveryResponse(repoPath, [loaded.Manifest], []));

        public Task<LoadedRepoManifest> LoadManifestAsync(
            string repoPath,
            string manifestId,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(manifestId, loaded.Manifest.Id, StringComparison.Ordinal))
            {
                throw new KeyNotFoundException($"Manifest '{manifestId}' not found.");
            }

            return Task.FromResult(loaded);
        }

        public Task<LoadedRepoManifestBatch> LoadManifestsAsync(
            string repoPath,
            IReadOnlyCollection<string> manifestIds,
            string? workspaceId = null,
            bool scanAll = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LoadedRepoManifestBatch(
                RepoPath: repoPath,
                WorkspaceName: null,
                Manifests: [loaded],
                Warnings: []));
    }

    [Fact]
    public async Task Upload_PopulatesPackageHealthSignals_InAnalysisResponse()
    {
        var published = new DateTimeOffset(2021, 1, 10, 0, 0, 0, TimeSpan.Zero);
        using var factory = CreateFactoryWithFakes(
            registryClient: new FakeRegistryClient(
                Ecosystem.Npm,
                queries => new RegistryBatchResult(
                    queries.ToDictionary(
                        q => q.PackageKey,
                        q => q.Name == "lodash"
                            ? new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: "4.17.21",
                                LatestCompatibleVersion: "4.17.21",
                                IsRuntimeCompatible: true,
                                RepositoryUrl: "https://github.com/lodash/lodash",
                                IsDeprecated: true,
                                DeprecationMessage: "Deprecated test notice",
                                PublishedAtUtc: published)
                            : new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: q.CurrentVersion,
                                LatestCompatibleVersion: q.CurrentVersion,
                                IsRuntimeCompatible: true)),
                    [])),
            advisoryClient: new FakeAdvisoryClient(_ => new AdvisoryLookupResult(
                new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(), 0, [])),
            changelogAnalyzer: new FakeChangelogAnalyzer(_ => new ChangelogAnalysisResult(
                new Dictionary<string, PackageChangelogResult>(), [])),
            healthAnalyzer: new FakePackageHealthAnalyzer(queries =>
                new PackageHealthAnalysisResult(
                    queries.ToDictionary(
                        q => q.PackageKey,
                        q => new PackageHealth(
                            IsDeprecated: q.IsDeprecated,
                            DeprecationMessage: q.DeprecationMessage,
                            PublishedAtUtc: q.PublishedAtUtc,
                            IsStale: q.Name == "lodash",
                            IsArchived: q.Name == "lodash",
                            OpenSsfScore: q.Name == "lodash" ? 5.2 : null,
                            OpenSsfScorecardUrl: q.Name == "lodash"
                                ? "https://scorecard.dev/viewer/?uri=github.com/lodash/lodash"
                                : null)),
                    [])));

        using var client = factory.CreateClient();
        using var form = CreateMultipartForm(
            ("package.json", SamplePackageJson),
            ("package-lock.json", SamplePackageLockJson));

        using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
        var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

        await WaitForCompletionAsync(client, accepted.ResultUrl);
        using var resultResponse = await client.GetAsync(accepted.ResultUrl);
        var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);

        var lodash = Assert.Single(analysis.Packages, p => p.Name == "lodash");
        Assert.NotNull(lodash.Health);
        Assert.True(lodash.Health.IsDeprecated);
        Assert.Equal("Deprecated test notice", lodash.Health.DeprecationMessage);
        Assert.True(lodash.Health.IsStale);
        Assert.True(lodash.Health.IsArchived);
        Assert.Equal(5.2, lodash.Health.OpenSsfScore);
        Assert.Equal(published, lodash.Health.PublishedAtUtc);
    }

    [Fact]
    public async Task Upload_EnrichesAdvisoriesWithKevAndEpss_WithoutChangingRiskScore()
    {
        using var factory = CreateFactoryWithFakes(
            registryClient: new FakeRegistryClient(
                Ecosystem.Npm,
                queries => new RegistryBatchResult(
                    queries.ToDictionary(
                        q => q.PackageKey,
                        q => q.Name == "lodash"
                            ? new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: "4.17.21",
                                LatestCompatibleVersion: "4.17.21",
                                IsRuntimeCompatible: true)
                            : new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: q.CurrentVersion,
                                LatestCompatibleVersion: q.CurrentVersion,
                                IsRuntimeCompatible: true)),
                    [])),
            advisoryClient: new FakeAdvisoryClient(queries =>
            {
                var lodash = queries.First(q => q.Name == "lodash");
                return new AdvisoryLookupResult(
                    new Dictionary<string, IReadOnlyList<SecurityAdvisory>>
                    {
                        [lodash.PackageKey] =
                        [
                            new SecurityAdvisory(
                                "GHSA-test-kev",
                                AdvisorySeverity.High,
                                "Prototype pollution",
                                FixedInVersion: "4.17.21")
                        ]
                    },
                    TotalCvesFixedByUpgrades: 1,
                    Warnings: [],
                    CveIdsByAdvisoryId: new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["GHSA-test-kev"] = ["CVE-2021-23337"]
                    });
            }),
            changelogAnalyzer: new FakeChangelogAnalyzer(_ => new ChangelogAnalysisResult(
                new Dictionary<string, PackageChangelogResult>(), [])),
            advisoryEnrichmentClient: new FakeAdvisoryEnrichmentClient((advisories, aliases) =>
            {
                Assert.NotNull(aliases);
                Assert.Equal(["CVE-2021-23337"], aliases["GHSA-test-kev"]);
                var updated = advisories.ToDictionary(
                    kvp => kvp.Key,
                    kvp => (IReadOnlyList<SecurityAdvisory>)kvp.Value.Select(a => a.Id == "GHSA-test-kev"
                        ? a with
                        {
                            IsKnownExploited = true,
                            EpssScore = 0.88,
                            EpssPercentile = 0.99,
                            KevDateAdded = "2024-05-10"
                        }
                        : a).ToList(),
                    StringComparer.Ordinal);
                return new AdvisoryEnrichmentResult(updated, []);
            }));

        using var client = factory.CreateClient();
        using var form = CreateMultipartForm(
            ("package.json", SamplePackageJson),
            ("package-lock.json", SamplePackageLockJson));

        using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
        var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

        await WaitForCompletionAsync(client, accepted.ResultUrl);
        using var resultResponse = await client.GetAsync(accepted.ResultUrl);
        var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);

        var lodash = Assert.Single(analysis.Packages, p => p.Name == "lodash");
        // Direct runtime patch jump = 5 + 15 = 20 (Low), unaffected by KEV/EPSS
        Assert.Equal(20, lodash.RiskScore);
        Assert.Equal(RiskLevel.Low, lodash.RiskLevel);
        var adv = Assert.Single(lodash.SecurityAdvisories);
        Assert.True(adv.IsKnownExploited);
        Assert.Equal(0.88, adv.EpssScore);
        Assert.Equal(0.99, adv.EpssPercentile);
        Assert.Equal("2024-05-10", adv.KevDateAdded);
    }

    [Fact]
    public async Task Upload_MultiProjectScanAll_DeduplicatesExternalLookupsAcrossProjects()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"depcheck-multi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRepo, "web"));
        Directory.CreateDirectory(Path.Combine(tempRepo, "admin"));
        Directory.CreateDirectory(Path.Combine(tempRepo, "api"));

        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempRepo, "web", "package.json"), """
                {"name":"web","dependencies":{"lodash":"4.17.20"}}
                """);
            await File.WriteAllTextAsync(Path.Combine(tempRepo, "admin", "package.json"), """
                {"name":"admin","dependencies":{"lodash":"4.17.20"}}
                """);
            await File.WriteAllTextAsync(Path.Combine(tempRepo, "api", "Api.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" Version="12.0.3" />
                  </ItemGroup>
                </Project>
                """);

            var npmLookupCount = 0;
            var nugetLookupCount = 0;
            var advisoryQueryCount = 0;
            var changelogQueryCount = 0;

            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IRegistryClient>();
                    services.RemoveAll<IAdvisoryClient>();
                    services.RemoveAll<IAdvisoryEnrichmentClient>();
                    services.RemoveAll<IChangelogAnalyzer>();
                    services.RemoveAll<IPackageHealthAnalyzer>();
                    services.RemoveAll<IUsageScanner>();

                    services.AddSingleton<IRegistryClient>(new FakeRegistryClient(
                        Ecosystem.Npm,
                        queries =>
                        {
                            npmLookupCount += queries.Count;
                            return new RegistryBatchResult(
                                queries.ToDictionary(
                                    q => q.PackageKey,
                                    q => new RegistryLookupResult(
                                        q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                        LatestVersion: "4.17.21",
                                        LatestCompatibleVersion: "4.17.21",
                                        IsRuntimeCompatible: true)),
                                []);
                        }));
                    services.AddSingleton<IRegistryClient>(new FakeRegistryClient(
                        Ecosystem.NuGet,
                        queries =>
                        {
                            nugetLookupCount += queries.Count;
                            return new RegistryBatchResult(
                                queries.ToDictionary(
                                    q => q.PackageKey,
                                    q => new RegistryLookupResult(
                                        q.PackageKey, q.Name, Ecosystem.NuGet, q.CurrentVersion,
                                        LatestVersion: "13.0.3",
                                        LatestCompatibleVersion: "13.0.3",
                                        IsRuntimeCompatible: true)),
                                []);
                        }));
                    services.AddSingleton<IAdvisoryClient>(new FakeAdvisoryClient(queries =>
                    {
                        advisoryQueryCount += queries.Count;
                        return new AdvisoryLookupResult(
                            new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(),
                            0,
                            []);
                    }));
                    services.AddSingleton<IChangelogAnalyzer>(new FakeChangelogAnalyzer(queries =>
                    {
                        changelogQueryCount += queries.Count;
                        return new ChangelogAnalysisResult(
                            new Dictionary<string, PackageChangelogResult>(),
                            []);
                    }));
                });
            });

            using var client = factory.CreateClient();
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(tempRepo), "repoPath");
            form.Add(new StringContent("true"), "scanAll");

            using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
            Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
            var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);

            await WaitForCompletionAsync(client, accepted.ResultUrl);
            using var resultResponse = await client.GetAsync(accepted.ResultUrl);
            var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);

            Assert.NotNull(analysis.Projects);
            Assert.Equal(3, analysis.Projects.Count);
            Assert.Equal(3, analysis.Packages.Count); // web/lodash, admin/lodash, api/Newtonsoft.Json
            Assert.All(analysis.Packages, p =>
            {
                Assert.False(string.IsNullOrWhiteSpace(p.ProjectName));
                Assert.False(string.IsNullOrWhiteSpace(p.ManifestId));
                Assert.False(string.IsNullOrWhiteSpace(p.ManifestFile));
                Assert.Contains("::", p.Id);
            });

            // Shared lodash@4.17.20 across web + admin must only be looked up ONCE!
            Assert.Equal(1, npmLookupCount);
            Assert.Equal(1, nugetLookupCount);
            Assert.Equal(2, advisoryQueryCount);   // 1 lodash + 1 Newtonsoft.Json
            Assert.Equal(2, changelogQueryCount);  // 1 lodash + 1 Newtonsoft.Json
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Upload_DiamondNpmLockfile_PopulatesMultipleChainsAndParentRecommendations()
    {
        const string diamondLockfile = """
            {
              "name": "diamond-web",
              "lockfileVersion": 3,
              "packages": {
                "": {
                  "name": "diamond-web",
                  "dependencies": {
                    "parent-a": "1.0.0",
                    "parent-b": "1.0.0"
                  }
                },
                "node_modules/parent-a": {
                  "version": "1.0.0",
                  "dependencies": { "shared-leaf": "1.0.0" }
                },
                "node_modules/parent-b": {
                  "version": "1.0.0",
                  "dependencies": { "shared-leaf": "1.0.0" }
                },
                "node_modules/shared-leaf": {
                  "version": "1.0.0"
                }
              }
            }
            """;

        using var factory = CreateFactoryWithFakes(
            registryClient: new FakeRegistryClient(
                Ecosystem.Npm,
                queries => new RegistryBatchResult(
                    queries.ToDictionary(
                        q => q.PackageKey,
                        q => q.Name switch
                        {
                            "parent-a" => new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: "2.0.0", LatestCompatibleVersion: "2.0.0",
                                IsRuntimeCompatible: true,
                                TargetVersionDependencies: new Dictionary<string, string>()),
                            "parent-b" => new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: "1.5.0", LatestCompatibleVersion: "1.5.0",
                                IsRuntimeCompatible: true,
                                TargetVersionDependencies: new Dictionary<string, string> { ["shared-leaf"] = "^1.2.0" }),
                            _ => new RegistryLookupResult(
                                q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                LatestVersion: "2.0.0", LatestCompatibleVersion: "2.0.0",
                                IsRuntimeCompatible: true)
                        }),
                    [])),
            advisoryClient: new FakeAdvisoryClient(queries =>
            {
                var leaf = queries.First(q => q.Name == "shared-leaf");
                return new AdvisoryLookupResult(
                    new Dictionary<string, IReadOnlyList<SecurityAdvisory>>
                    {
                        [leaf.PackageKey] =
                        [
                            new SecurityAdvisory("GHSA-diamond-1", AdvisorySeverity.High, "SSRF", FixedInVersion: "1.2.0")
                        ]
                    },
                    TotalCvesFixedByUpgrades: 1,
                    Warnings: []);
            }),
            changelogAnalyzer: new FakeChangelogAnalyzer(_ => new ChangelogAnalysisResult(
                new Dictionary<string, PackageChangelogResult>(), [])));

        using var client = factory.CreateClient();
        using var form = CreateMultipartForm(("package-lock.json", diamondLockfile));

        using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);

        var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);
        await WaitForCompletionAsync(client, accepted.ResultUrl);

        using var resultResponse = await client.GetAsync(accepted.ResultUrl);
        var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);

        var leafResult = Assert.Single(analysis.Packages, p => p.Name == "shared-leaf");
        Assert.Equal(2, leafResult.TotalDependencyChainCount);
        Assert.NotNull(leafResult.DependencyChains);
        Assert.Equal(2, leafResult.DependencyChains.Count);
        Assert.NotNull(leafResult.ParentRecommendations);
        Assert.Equal(2, leafResult.ParentRecommendations.Count);

        Assert.Equal("parent-a", leafResult.ParentRecommendations[0].ParentName);
        Assert.Equal(ParentResolutionLikelihood.Eliminates, leafResult.ParentRecommendations[0].ResolutionLikelihood);
        Assert.Equal("parent-b", leafResult.ParentRecommendations[1].ParentName);
        Assert.Equal(ParentResolutionLikelihood.BumpsVersion, leafResult.ParentRecommendations[1].ResolutionLikelihood);
    }

    [Fact]
    public async Task PostUpdateWorkflow_PreviewApplyVerifyAndRollback_WorksEndToEnd()
    {
        var tempRepo = Directory.CreateTempSubdirectory("depcheck-e2e-update-");
        try
        {
            var pkgJsonPath = Path.Combine(tempRepo.FullName, "package.json");
            var lockJsonPath = Path.Combine(tempRepo.FullName, "package-lock.json");
            const string initialPkgJson = """
                {
                  "name": "e2e-web",
                  "dependencies": {
                    "lodash": "^4.17.20"
                  }
                }
                """;
            const string initialLockJson = """
                {
                  "name": "e2e-web",
                  "lockfileVersion": 3,
                  "packages": {
                    "": {
                      "name": "e2e-web",
                      "dependencies": { "lodash": "^4.17.20" }
                    },
                    "node_modules/lodash": {
                      "version": "4.17.20"
                    }
                  }
                }
                """;
            await File.WriteAllTextAsync(pkgJsonPath, initialPkgJson);
            await File.WriteAllTextAsync(lockJsonPath, initialLockJson);

            var fakeRunner = new FakeCommandExecutionRunner(async spec =>
            {
                if (spec.Executable == "npm" && spec.Arguments.SequenceEqual(["install", "--package-lock-only"]))
                {
                    await File.WriteAllTextAsync(lockJsonPath, """
                        {
                          "name": "e2e-web",
                          "lockfileVersion": 3,
                          "packages": {
                            "": {
                              "name": "e2e-web",
                              "dependencies": { "lodash": "^4.17.21" }
                            },
                            "node_modules/lodash": {
                              "version": "4.17.21"
                            }
                          }
                        }
                        """);
                }

                return new CommandExecutionResult(0, "synced", string.Empty, false, false, 45);
            });

            using var factory = _baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IRegistryClient>();
                    services.RemoveAll<IAdvisoryClient>();
                    services.RemoveAll<IChangelogAnalyzer>();
                    services.RemoveAll<ICommandExecutionRunner>();

                    services.AddSingleton<IRegistryClient>(new FakeRegistryClient(
                        Ecosystem.Npm,
                        queries => new RegistryBatchResult(
                            queries.ToDictionary(
                                q => q.PackageKey,
                                q => new RegistryLookupResult(
                                    q.PackageKey, q.Name, Ecosystem.Npm, q.CurrentVersion,
                                    LatestVersion: "4.17.21",
                                    LatestCompatibleVersion: "4.17.21",
                                    IsRuntimeCompatible: true)),
                            [])));
                    services.AddSingleton<IAdvisoryClient>(new FakeAdvisoryClient(_ =>
                        new AdvisoryLookupResult(new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(), 0, [])));
                    services.AddSingleton<IChangelogAnalyzer>(new FakeChangelogAnalyzer(_ =>
                        new ChangelogAnalysisResult(new Dictionary<string, PackageChangelogResult>(), [])));
                    services.AddSingleton<ICommandExecutionRunner>(fakeRunner);
                });
            });

            using var client = factory.CreateClient();
            using var discoverContent = new StringContent(
                JsonSerializer.Serialize(new { repoPath = tempRepo.FullName }, JsonOptions),
                Encoding.UTF8,
                "application/json");
            using var discoverResponse = await client.PostAsync("/api/repo/discover", discoverContent);
            discoverResponse.EnsureSuccessStatusCode();
            var discovery = await DeserializeAsync<RepoDiscoveryResponse>(discoverResponse.Content);
            var manifestId = Assert.Single(discovery.Manifests).Id;

            using var form = new MultipartFormDataContent
            {
                { new StringContent(tempRepo.FullName), "repoPath" },
                { new StringContent(manifestId), "manifestId" }
            };
            using var uploadResponse = await client.PostAsync("/api/analyze/upload", form);
            Assert.Equal(HttpStatusCode.Accepted, uploadResponse.StatusCode);
            var accepted = await DeserializeAsync<AnalysisJobAccepted>(uploadResponse.Content);
            await WaitForCompletionAsync(client, accepted.ResultUrl);

            using var resultResponse = await client.GetAsync(accepted.ResultUrl);
            var analysis = await DeserializeAsync<AnalysisResponse>(resultResponse.Content);
            var pkg = Assert.Single(analysis.Packages, p => p.Name == "lodash");

            // 1. Preview (must not modify disk)
            using var previewContent = new StringContent(
                JsonSerializer.Serialize(new PackageUpdateRequest([new PackageUpdateTargetRequest(pkg.Id, "4.17.21")]), JsonOptions),
                Encoding.UTF8,
                "application/json");
            using var previewResponse = await client.PostAsync($"/api/analysis/{accepted.AnalysisId}/update/preview", previewContent);
            previewResponse.EnsureSuccessStatusCode();
            var preview = await DeserializeAsync<PackageUpdatePreviewResponse>(previewResponse.Content);
            Assert.True(preview.HasChanges);
            Assert.Single(preview.FileDiffs);
            Assert.Equal(initialPkgJson, await File.ReadAllTextAsync(pkgJsonPath));

            // 2. Apply update
            using var updateContent = new StringContent(
                JsonSerializer.Serialize(new PackageUpdateRequest([new PackageUpdateTargetRequest(pkg.Id, "4.17.21")]), JsonOptions),
                Encoding.UTF8,
                "application/json");
            using var updateResponse = await client.PostAsync($"/api/analysis/{accepted.AnalysisId}/update", updateContent);
            updateResponse.EnsureSuccessStatusCode();
            var updated = await DeserializeAsync<PackageUpdateResponse>(updateResponse.Content);
            Assert.False(string.IsNullOrWhiteSpace(updated.RollbackId));
            Assert.Contains("^4.17.21", await File.ReadAllTextAsync(pkgJsonPath));

            // 3. Verify & refresh lockfile
            using var verifyContent = new StringContent(
                JsonSerializer.Serialize(new PostUpdateVerifyRequest(
                    updated.RollbackId,
                    new PostUpdateVerificationOptions(SyncLockfile: true, NpmSyncMode: NpmSyncMode.PackageLockOnly)), JsonOptions),
                Encoding.UTF8,
                "application/json");
            using var verifyResponse = await client.PostAsync($"/api/analysis/{accepted.AnalysisId}/update/verify", verifyContent);
            verifyResponse.EnsureSuccessStatusCode();
            var verified = await DeserializeAsync<PostUpdateVerifyResponse>(verifyResponse.Content);
            Assert.True(verified.Verification.Succeeded);
            Assert.True(verified.Verification.LockfileRefreshed);
            Assert.Contains("4.17.21", await File.ReadAllTextAsync(lockJsonPath));

            // 4. Rollback restores both package.json and package-lock.json
            using var rollbackContent = new StringContent(
                JsonSerializer.Serialize(new PackageUpdateRollbackRequest(updated.RollbackId!), JsonOptions),
                Encoding.UTF8,
                "application/json");
            using var rollbackResponse = await client.PostAsync($"/api/analysis/{accepted.AnalysisId}/update/rollback", rollbackContent);
            rollbackResponse.EnsureSuccessStatusCode();
            var rolledBack = await DeserializeAsync<PackageUpdateRollbackResponse>(rollbackResponse.Content);
            Assert.Contains("package.json", rolledBack.RestoredFiles);
            Assert.Contains("package-lock.json", rolledBack.RestoredFiles);
            Assert.Equal(initialPkgJson, await File.ReadAllTextAsync(pkgJsonPath));
            Assert.Equal(initialLockJson, await File.ReadAllTextAsync(lockJsonPath));
            Assert.Equal("4.17.20", rolledBack.Analysis.Packages[0].CurrentVersion);
        }
        finally
        {
            if (tempRepo.Exists)
            {
                tempRepo.Delete(recursive: true);
            }
        }
    }

    private sealed class FakeCommandExecutionRunner(
        Func<CommandExecutionSpec, Task<CommandExecutionResult>> handler) : ICommandExecutionRunner
    {
        public Task<CommandExecutionResult> RunAsync(
            CommandExecutionSpec spec,
            CancellationToken cancellationToken = default) => handler(spec);
    }

    private sealed class FakeAdvisoryEnrichmentClient(
        Func<IReadOnlyDictionary<string, IReadOnlyList<SecurityAdvisory>>, IReadOnlyDictionary<string, IReadOnlyList<string>>?, AdvisoryEnrichmentResult>? handler = null)
        : IAdvisoryEnrichmentClient
    {
        public Task<AdvisoryEnrichmentResult> EnrichAsync(
            IReadOnlyDictionary<string, IReadOnlyList<SecurityAdvisory>> advisoriesByPackage,
            IReadOnlyDictionary<string, IReadOnlyList<string>>? cveIdsByAdvisoryId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler is not null
                ? handler(advisoriesByPackage, cveIdsByAdvisoryId)
                : new AdvisoryEnrichmentResult(advisoriesByPackage, []));
    }

    private sealed class FakePackageHealthAnalyzer(
        Func<IReadOnlyCollection<PackageHealthQuery>, PackageHealthAnalysisResult>? handler = null) : IPackageHealthAnalyzer
    {
        public Task<PackageHealthAnalysisResult> AnalyzeAsync(
            IReadOnlyCollection<PackageHealthQuery> packages,
            CancellationToken cancellationToken = default)
        {
            if (handler is not null)
            {
                return Task.FromResult(handler(packages));
            }

            var map = packages.ToDictionary(
                p => p.PackageKey,
                p => new PackageHealth(
                    IsDeprecated: p.IsDeprecated,
                    DeprecationMessage: p.DeprecationMessage,
                    AlternatePackage: p.AlternatePackage,
                    PublishedAtUtc: p.PublishedAtUtc),
                StringComparer.Ordinal);
            return Task.FromResult(new PackageHealthAnalysisResult(map, []));
        }
    }

    private sealed class FakeUsageScanner(
        Func<string, IReadOnlyCollection<UsageScanTarget>, UsageScanResult> handler) : IUsageScanner
    {
        public Task<UsageScanResult> ScanAsync(
            string repoPath,
            IReadOnlyCollection<UsageScanTarget> targets,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(repoPath, targets));
    }
}
