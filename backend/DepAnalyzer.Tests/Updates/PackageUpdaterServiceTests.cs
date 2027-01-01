using System.Text.Json;
using System.Xml.Linq;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Scoring;
using DepAnalyzer.Api.Services.Updates;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.Updates;

public sealed class PackageUpdaterServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PackageUpdaterService _updater;

    public PackageUpdaterServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"depcheck-update-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _updater = new PackageUpdaterService(new RiskScoringEngine());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task UpdatePackagesAsync_Npm_UpdatesDirectAndTransitivePackagesAndRecomputesSummary()
    {
        var packageJsonPath = Path.Combine(_tempDir, "package.json");
        await File.WriteAllTextAsync(packageJsonPath, """
            {
              "name": "sample-web",
              "dependencies": {
                "lodash": "^4.17.20"
              },
              "devDependencies": {
                "vitest": "~2.0.0"
              }
            }
            """);

        var analysis = new AnalysisResponse(
            AnalysisId: "npm-1",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "sample-web",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(
                TotalPackages: 3,
                UpgradeablePackages: 3,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 0,
                    [RiskLevel.High] = 1,
                    [RiskLevel.Medium] = 1,
                    [RiskLevel.Low] = 1
                },
                TotalCvesFixedByUpgrades: 1),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:lodash@4.17.20",
                    Name: "lodash",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "4.17.20",
                    LatestVersion: "4.17.21",
                    LatestCompatibleVersion: "4.17.21",
                    SemVerJump: SemVerJump.Patch,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["sample-web", "lodash"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 15,
                    RiskFactors: ["Patch jump"],
                    SecurityAdvisories: [new SecurityAdvisory("GHSA-1", AdvisorySeverity.High, "CVE", "4.17.21")],
                    BreakingChanges: [],
                    UsageLocations: []),
                new PackageAnalysisResult(
                    Id: "npm:vitest@2.0.0",
                    Name: "vitest",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "2.0.0",
                    LatestVersion: "2.1.8",
                    LatestCompatibleVersion: "2.1.8",
                    SemVerJump: SemVerJump.Minor,
                    IsDirect: true,
                    Scope: DependencyScope.Dev,
                    DependencyChain: ["sample-web", "vitest"],
                    RiskLevel: RiskLevel.Medium,
                    RiskScore: 30,
                    RiskFactors: ["Minor jump"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: []),
                new PackageAnalysisResult(
                    Id: "npm:minimatch@3.0.4",
                    Name: "minimatch",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "3.0.4",
                    LatestVersion: "3.1.2",
                    LatestCompatibleVersion: "3.1.2",
                    SemVerJump: SemVerJump.Minor,
                    IsDirect: false,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["sample-web", "lodash", "minimatch"],
                    RiskLevel: RiskLevel.High,
                    RiskScore: 55,
                    RiskFactors: ["Transitive"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "package-lock.json");

        var response = await _updater.UpdatePackagesAsync(
            analysis,
            new PackageUpdateRequest(
            [
                new PackageUpdateTargetRequest("npm:lodash@4.17.20"),
                new PackageUpdateTargetRequest("npm:vitest@2.0.0"),
                new PackageUpdateTargetRequest("npm:minimatch@3.0.4")
            ]));

        Assert.All(response.Results, r => Assert.Equal(PackageUpdateStatus.Updated, r.Status));

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(packageJsonPath));
        Assert.Equal("^4.17.21", doc.RootElement.GetProperty("dependencies").GetProperty("lodash").GetString());
        Assert.Equal("~2.1.8", doc.RootElement.GetProperty("devDependencies").GetProperty("vitest").GetString());
        Assert.Equal("3.1.2", doc.RootElement.GetProperty("overrides").GetProperty("minimatch").GetString());

        Assert.Equal(0, response.Analysis.Summary.UpgradeablePackages);
        Assert.Equal(0, response.Analysis.Summary.TotalCvesFixedByUpgrades);
        Assert.All(response.Analysis.Packages, p =>
        {
            Assert.Equal(SemVerJump.None, p.SemVerJump);
            Assert.Equal(0, p.RiskScore);
            Assert.Equal(RiskLevel.Low, p.RiskLevel);
        });
    }

    [Fact]
    public async Task UpdatePackagesAsync_NuGet_UpdatesCsprojAndCentralPackageManagementProps()
    {
        var apiDir = Path.Combine(_tempDir, "src", "Api");
        Directory.CreateDirectory(apiDir);

        var propsPath = Path.Combine(_tempDir, "Directory.Packages.props");
        await File.WriteAllTextAsync(propsPath, """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Serilog" Version="3.1.0" />
              </ItemGroup>
            </Project>
            """);

        var csprojPath = Path.Combine(apiDir, "Api.csproj");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="12.0.3" />
                <PackageReference Include="Serilog" />
              </ItemGroup>
            </Project>
            """);

        var analysis = new AnalysisResponse(
            AnalysisId: "nuget-1",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.NuGet,
            ProjectName: "Api",
            TargetRuntime: "net8.0",
            Summary: new AnalysisSummary(
                TotalPackages: 2,
                UpgradeablePackages: 2,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 0,
                    [RiskLevel.High] = 1,
                    [RiskLevel.Medium] = 1,
                    [RiskLevel.Low] = 0
                },
                TotalCvesFixedByUpgrades: 0),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "nuget:newtonsoft.json@12.0.3",
                    Name: "Newtonsoft.Json",
                    Ecosystem: Ecosystem.NuGet,
                    CurrentVersion: "12.0.3",
                    LatestVersion: "13.0.3",
                    LatestCompatibleVersion: "13.0.3",
                    SemVerJump: SemVerJump.Major,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["Api", "Newtonsoft.Json"],
                    RiskLevel: RiskLevel.High,
                    RiskScore: 60,
                    RiskFactors: ["Major jump"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: []),
                new PackageAnalysisResult(
                    Id: "nuget:serilog@3.1.0",
                    Name: "Serilog",
                    Ecosystem: Ecosystem.NuGet,
                    CurrentVersion: "3.1.0",
                    LatestVersion: "4.0.0",
                    LatestCompatibleVersion: "3.1.1",
                    SemVerJump: SemVerJump.Major,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["Api", "Serilog"],
                    RiskLevel: RiskLevel.Medium,
                    RiskScore: 35,
                    RiskFactors: ["Major jump"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "src/Api/Api.csproj");

        var response = await _updater.UpdatePackagesAsync(
            analysis,
            new PackageUpdateRequest(
            [
                new PackageUpdateTargetRequest("nuget:newtonsoft.json@12.0.3"),
                new PackageUpdateTargetRequest("nuget:serilog@3.1.0")
            ]));

        Assert.Equal(2, response.Results.Count);
        Assert.All(response.Results, r => Assert.Equal(PackageUpdateStatus.Updated, r.Status));

        var updatedCsproj = XDocument.Parse(await File.ReadAllTextAsync(csprojPath));
        var newtonsoftVersion = updatedCsproj.Descendants("PackageReference")
            .Single(e => e.Attribute("Include")?.Value == "Newtonsoft.Json")
            .Attribute("Version")?.Value;
        Assert.Equal("13.0.3", newtonsoftVersion);

        var updatedProps = XDocument.Parse(await File.ReadAllTextAsync(propsPath));
        var serilogVersion = updatedProps.Descendants("PackageVersion")
            .Single(e => e.Attribute("Include")?.Value == "Serilog")
            .Attribute("Version")?.Value;
        // Defaults to LatestCompatibleVersion (3.1.1) when targetVersion is not explicitly overridden
        Assert.Equal("3.1.1", serilogVersion);

        var updatedNewtonsoft = response.Analysis.Packages.Single(p => p.Name == "Newtonsoft.Json");
        Assert.Equal("13.0.3", updatedNewtonsoft.CurrentVersion);
        Assert.Equal(SemVerJump.None, updatedNewtonsoft.SemVerJump);

        var updatedSerilog = response.Analysis.Packages.Single(p => p.Name == "Serilog");
        Assert.Equal("3.1.1", updatedSerilog.CurrentVersion);
        Assert.Equal(SemVerJump.Major, updatedSerilog.SemVerJump);
    }

    [Fact]
    public async Task UpdatePackagesAsync_Docker_UpdatesBaseImageTagInDockerfile()
    {
        var dockerFilePath = Path.Combine(_tempDir, "Dockerfile");
        await File.WriteAllTextAsync(dockerFilePath, """
            FROM node:18.19.0-alpine AS builder
            WORKDIR /app
            USER node
            """);

        var analysis = new AnalysisResponse(
            AnalysisId: "docker-1",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Docker,
            ProjectName: "Dockerfile",
            TargetRuntime: null,
            Summary: new AnalysisSummary(
                TotalPackages: 1,
                UpgradeablePackages: 1,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 0,
                    [RiskLevel.High] = 1,
                    [RiskLevel.Medium] = 0,
                    [RiskLevel.Low] = 0
                },
                TotalCvesFixedByUpgrades: 0),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "docker:node@18.19.0-alpine",
                    Name: "node",
                    Ecosystem: Ecosystem.Docker,
                    CurrentVersion: "18.19.0-alpine",
                    LatestVersion: "22.12.0-alpine",
                    LatestCompatibleVersion: "22.12.0-alpine",
                    SemVerJump: SemVerJump.Major,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["Dockerfile", "builder", "node"],
                    RiskLevel: RiskLevel.High,
                    RiskScore: 75,
                    RiskFactors: ["Major jump"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "Dockerfile");

        var response = await _updater.UpdatePackagesAsync(
            analysis,
            new PackageUpdateRequest([new PackageUpdateTargetRequest("docker:node@18.19.0-alpine")]));

        var item = Assert.Single(response.Results);
        Assert.Equal(PackageUpdateStatus.Updated, item.Status);
        Assert.Equal("22.12.0-alpine", item.UpdatedVersion);

        var updatedText = await File.ReadAllTextAsync(dockerFilePath);
        Assert.Contains("FROM node:22.12.0-alpine AS builder", updatedText);
        Assert.Equal(SemVerJump.None, response.Analysis.Packages[0].SemVerJump);
    }

    [Fact]
    public async Task UpdatePackagesAsync_ThrowsWhenRepoPathIsMissing()
    {
        var analysis = new AnalysisResponse(
            AnalysisId: "no-repo",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "demo",
            TargetRuntime: null,
            Summary: new AnalysisSummary(0, 0, new Dictionary<RiskLevel, int>(), 0),
            Packages: [],
            Warnings: [],
            RepoPath: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _updater.UpdatePackagesAsync(
                analysis,
                new PackageUpdateRequest([new PackageUpdateTargetRequest("npm:lodash@4.17.20")])));
    }

    [Fact]
    public async Task UpdatePackagesAsync_MultiProjectMixedEcosystem_UpdatesEachProjectManifestAndRecalculatesRollups()
    {
        var webDir = Path.Combine(_tempDir, "web");
        var apiDir = Path.Combine(_tempDir, "api");
        Directory.CreateDirectory(webDir);
        Directory.CreateDirectory(apiDir);

        await File.WriteAllTextAsync(Path.Combine(webDir, "package.json"), """
            {
              "name": "web",
              "dependencies": {
                "lodash": "^4.17.20"
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(apiDir, "Api.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.1" />
              </ItemGroup>
            </Project>
            """);

        var npmPkg = new PackageAnalysisResult(
            Id: "m-web::npm:lodash@4.17.20",
            Name: "lodash",
            Ecosystem: Ecosystem.Npm,
            CurrentVersion: "4.17.20",
            LatestVersion: "4.17.21",
            LatestCompatibleVersion: "4.17.21",
            SemVerJump: SemVerJump.Patch,
            IsDirect: true,
            Scope: DependencyScope.Runtime,
            DependencyChain: ["web", "lodash"],
            RiskLevel: RiskLevel.Low,
            RiskScore: 20,
            RiskFactors: [],
            SecurityAdvisories: [],
            BreakingChanges: [],
            UsageLocations: [],
            ProjectName: "web",
            ManifestId: "m-web",
            ManifestFile: "web/package.json");

        var nugetPkg = new PackageAnalysisResult(
            Id: "m-api::nuget:newtonsoft.json@13.0.1",
            Name: "Newtonsoft.Json",
            Ecosystem: Ecosystem.NuGet,
            CurrentVersion: "13.0.1",
            LatestVersion: "13.0.3",
            LatestCompatibleVersion: "13.0.3",
            SemVerJump: SemVerJump.Patch,
            IsDirect: true,
            Scope: DependencyScope.Runtime,
            DependencyChain: ["Api", "Newtonsoft.Json"],
            RiskLevel: RiskLevel.Low,
            RiskScore: 20,
            RiskFactors: [],
            SecurityAdvisories: [],
            BreakingChanges: [],
            UsageLocations: [],
            ProjectName: "Api",
            ManifestId: "m-api",
            ManifestFile: "api/Api.csproj");

        var analysis = new AnalysisResponse(
            AnalysisId: "multi-update",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "monorepo (2 projects)",
            TargetRuntime: null,
            Summary: new AnalysisSummary(2, 2, new Dictionary<RiskLevel, int>
            {
                [RiskLevel.Critical] = 0,
                [RiskLevel.High] = 0,
                [RiskLevel.Medium] = 0,
                [RiskLevel.Low] = 2
            }, 0),
            Packages: [npmPkg, nugetPkg],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: null,
            Projects:
            [
                new ProjectAnalysisSummary("m-web", "web", Ecosystem.Npm, "web/package.json", null,
                    new AnalysisSummary(1, 1, new Dictionary<RiskLevel, int> { [RiskLevel.Low] = 1 }, 0)),
                new ProjectAnalysisSummary("m-api", "Api", Ecosystem.NuGet, "api/Api.csproj", "net8.0",
                    new AnalysisSummary(1, 1, new Dictionary<RiskLevel, int> { [RiskLevel.Low] = 1 }, 0))
            ]);

        var response = await _updater.UpdatePackagesAsync(
            analysis,
            new PackageUpdateRequest(
            [
                new PackageUpdateTargetRequest(npmPkg.Id, "4.17.21"),
                new PackageUpdateTargetRequest(nugetPkg.Id, "13.0.3")
            ]));

        Assert.All(response.Results, r => Assert.Equal(PackageUpdateStatus.Updated, r.Status));
        Assert.Contains("^4.17.21", await File.ReadAllTextAsync(Path.Combine(webDir, "package.json")));
        Assert.Contains("Version=\"13.0.3\"", await File.ReadAllTextAsync(Path.Combine(apiDir, "Api.csproj")));
        Assert.Equal(0, response.Analysis.Summary.UpgradeablePackages);
        Assert.NotNull(response.Analysis.Projects);
        Assert.All(response.Analysis.Projects, p => Assert.Equal(0, p.Summary.UpgradeablePackages));
    }

    [Fact]
    public async Task PreviewUpdatesAsync_ReturnsCombinedDiffWithoutModifyingDisk()
    {
        var packageJsonPath = Path.Combine(_tempDir, "package.json");
        const string original = """
            {
              "name": "sample-web",
              "dependencies": {
                "lodash": "^4.17.20",
                "chalk": "^5.2.0"
              }
            }
            """;
        await File.WriteAllTextAsync(packageJsonPath, original);

        var analysis = new AnalysisResponse(
            AnalysisId: "preview-1",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "sample-web",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(0, 0, new Dictionary<RiskLevel, int> { [RiskLevel.Critical] = 0, [RiskLevel.High] = 0, [RiskLevel.Medium] = 0, [RiskLevel.Low] = 0 }, 0),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:lodash@4.17.20",
                    Name: "lodash",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "4.17.20",
                    LatestVersion: "4.17.21",
                    LatestCompatibleVersion: "4.17.21",
                    SemVerJump: SemVerJump.Patch,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["lodash"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 20,
                    RiskFactors: [],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: []),
                new PackageAnalysisResult(
                    Id: "npm:chalk@5.2.0",
                    Name: "chalk",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "5.2.0",
                    LatestVersion: "5.3.0",
                    LatestCompatibleVersion: "5.3.0",
                    SemVerJump: SemVerJump.Minor,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["chalk"],
                    RiskLevel: RiskLevel.Medium,
                    RiskScore: 30,
                    RiskFactors: [],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "package.json");

        var preview = await _updater.PreviewUpdatesAsync(
            analysis,
            new PackageUpdateRequest(
            [
                new PackageUpdateTargetRequest("npm:lodash@4.17.20"),
                new PackageUpdateTargetRequest("npm:chalk@5.2.0")
            ]));

        Assert.True(preview.HasChanges);
        var diff = Assert.Single(preview.FileDiffs);
        Assert.Equal("package.json", diff.FilePath);
        Assert.Equal(2, diff.Additions);
        Assert.Equal(2, diff.Deletions);
        Assert.Contains("^4.17.21", diff.UnifiedDiff);
        Assert.Contains("^5.3.0", diff.UnifiedDiff);

        // File on disk must remain untouched.
        Assert.Equal(original, await File.ReadAllTextAsync(packageJsonPath));
    }

    [Fact]
    public async Task RollbackUpdateAsync_RestoresManifestAndRemovesGeneratedLockfileAndPreventsDoubleRollback()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var rollbackStore = new UpdateRollbackStore(cache, Options.Create(new AnalyzerOptions()));
        var updaterWithStore = new PackageUpdaterService(new RiskScoringEngine(), rollbackStore, verificationService: null);

        var packageJsonPath = Path.Combine(_tempDir, "package.json");
        var lockfilePath = Path.Combine(_tempDir, "package-lock.json");
        const string originalPkg = """
            {
              "name": "rollback-demo",
              "dependencies": {
                "lodash": "^4.17.20"
              }
            }
            """;
        await File.WriteAllTextAsync(packageJsonPath, originalPkg);

        var originalPkgResult = new PackageAnalysisResult(
            Id: "npm:lodash@4.17.20",
            Name: "lodash",
            Ecosystem: Ecosystem.Npm,
            CurrentVersion: "4.17.20",
            LatestVersion: "4.17.21",
            LatestCompatibleVersion: "4.17.21",
            SemVerJump: SemVerJump.Patch,
            IsDirect: true,
            Scope: DependencyScope.Runtime,
            DependencyChain: ["lodash"],
            RiskLevel: RiskLevel.Low,
            RiskScore: 20,
            RiskFactors: [],
            SecurityAdvisories: [],
            BreakingChanges: [],
            UsageLocations: []);

        var analysis = new AnalysisResponse(
            AnalysisId: "rollback-1",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "rollback-demo",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(1, 1, new Dictionary<RiskLevel, int> { [RiskLevel.Critical] = 0, [RiskLevel.High] = 0, [RiskLevel.Medium] = 0, [RiskLevel.Low] = 1 }, 0),
            Packages: [originalPkgResult],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "package.json");

        var updateResponse = await updaterWithStore.UpdatePackagesAsync(
            analysis,
            new PackageUpdateRequest([new PackageUpdateTargetRequest("npm:lodash@4.17.20")]));

        Assert.NotNull(updateResponse.RollbackId);
        Assert.Contains("^4.17.21", await File.ReadAllTextAsync(packageJsonPath));
        Assert.Equal(0, updateResponse.Analysis.Summary.UpgradeablePackages);

        // Simulate lockfile created during post-update sync.
        await File.WriteAllTextAsync(lockfilePath, "{\"lockfileVersion\": 3}");

        var rollback = await updaterWithStore.RollbackUpdateAsync(
            updateResponse.Analysis,
            new PackageUpdateRollbackRequest(updateResponse.RollbackId));

        Assert.Contains("package.json", rollback.RestoredFiles);
        Assert.Contains("package-lock.json", rollback.RemovedFiles);
        Assert.Equal(originalPkg, await File.ReadAllTextAsync(packageJsonPath));
        Assert.False(File.Exists(lockfilePath));
        Assert.Equal(1, rollback.Analysis.Summary.UpgradeablePackages);
        Assert.Equal("4.17.20", rollback.Analysis.Packages[0].CurrentVersion);

        // Second rollback with same ID must fail cleanly.
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            updaterWithStore.RollbackUpdateAsync(
                rollback.Analysis,
                new PackageUpdateRollbackRequest(updateResponse.RollbackId)));
    }
}
