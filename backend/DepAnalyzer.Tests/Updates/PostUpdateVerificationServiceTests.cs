using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;
using DepAnalyzer.Api.Services.Scoring;
using DepAnalyzer.Api.Services.Updates;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.Updates;

public sealed class PostUpdateVerificationServiceTests : IDisposable
{
    private readonly string _tempDir;

    public PostUpdateVerificationServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"depcheck-verify-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task VerifyAndRefreshAsync_Npm_RunsInOrderRefreshesLockfileAndRescores()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "package.json"), """
            {
              "name": "web",
              "scripts": {
                "build": "vite build",
                "test": "vitest run"
              },
              "dependencies": {
                "lodash": "^4.17.21"
              }
            }
            """);

        var runner = new FakeCommandRunner(async spec =>
        {
            if (spec.Executable == "npm" && spec.Arguments.SequenceEqual(["install", "--package-lock-only"]))
            {
                // Regenerated lockfile bumps transitive helper 1.0.0 -> 1.2.0 and removes dropped-leaf.
                await File.WriteAllTextAsync(Path.Combine(_tempDir, "package-lock.json"), """
                    {
                      "name": "web",
                      "lockfileVersion": 3,
                      "packages": {
                        "": {
                          "name": "web",
                          "dependencies": { "lodash": "^4.17.21" }
                        },
                        "node_modules/lodash": {
                          "version": "4.17.21",
                          "dependencies": { "helper": "1.2.0" }
                        },
                        "node_modules/helper": {
                          "version": "1.2.0"
                        }
                      }
                    }
                    """);
                return new CommandExecutionResult(0, "up to date", string.Empty, false, false, 120);
            }

            return new CommandExecutionResult(0, "ok", string.Empty, false, false, 80);
        });

        var service = CreateService(runner);
        var analysis = new AnalysisResponse(
            AnalysisId: "npm-verify",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "web",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(0, 0, new Dictionary<RiskLevel, int> { [RiskLevel.Critical] = 0, [RiskLevel.High] = 0, [RiskLevel.Medium] = 0, [RiskLevel.Low] = 0 }, 0),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:lodash@4.17.21",
                    Name: "lodash",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "4.17.21",
                    LatestVersion: "4.17.21",
                    LatestCompatibleVersion: "4.17.21",
                    SemVerJump: SemVerJump.None,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["lodash"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 0,
                    RiskFactors: [],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: []),
                new PackageAnalysisResult(
                    Id: "npm:helper@1.0.0",
                    Name: "helper",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "1.0.0",
                    LatestVersion: "1.2.0",
                    LatestCompatibleVersion: "1.2.0",
                    SemVerJump: SemVerJump.Minor,
                    IsDirect: false,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["lodash", "helper"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 15,
                    RiskFactors: ["Minor jump"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory("GHSA-helper-1", AdvisorySeverity.High, "Fixed in 1.2.0", FixedInVersion: "1.2.0")
                    ],
                    BreakingChanges: [],
                    UsageLocations: []),
                new PackageAnalysisResult(
                    Id: "npm:dropped-leaf@0.5.0",
                    Name: "dropped-leaf",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "0.5.0",
                    LatestVersion: "1.0.0",
                    LatestCompatibleVersion: "1.0.0",
                    SemVerJump: SemVerJump.Major,
                    IsDirect: false,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["lodash", "dropped-leaf"],
                    RiskLevel: RiskLevel.Medium,
                    RiskScore: 45,
                    RiskFactors: ["Major jump"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "package.json");

        var response = await service.VerifyAndRefreshAsync(
            analysis,
            ["package.json"],
            ["npm:lodash@4.17.20"],
            new PostUpdateVerificationOptions(
                SyncLockfile: true,
                NpmSyncMode: NpmSyncMode.PackageLockOnly,
                RunBuild: true,
                RunTests: true));

        Assert.True(response.Verification.Succeeded);
        Assert.True(response.Verification.LockfileRefreshed);
        Assert.Equal(["package-lock.json"], response.Verification.RefreshedLockfiles);
        Assert.Equal(
            [
                "npm install --package-lock-only",
                "npm run build",
                "npm test"
            ],
            runner.Calls.Select(c => PostUpdateCommandBuilder.FormatDisplayCommand(c.Executable, c.Arguments)).ToArray());

        var helper = Assert.Single(response.Analysis.Packages, p => p.Name == "helper");
        Assert.Equal("1.2.0", helper.CurrentVersion);
        Assert.Equal(SemVerJump.None, helper.SemVerJump);
        Assert.Equal(0, helper.RiskScore);
        Assert.Empty(helper.SecurityAdvisories);
        Assert.DoesNotContain(response.Analysis.Packages, p => p.Name == "dropped-leaf");
        Assert.Equal(0, response.Analysis.Summary.UpgradeablePackages);
    }

    [Fact]
    public async Task VerifyAndRefreshAsync_SkipsBuildAndTestWhenLockfileSyncFails()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "package.json"), """
            {
              "name": "web",
              "scripts": { "build": "tsc", "test": "vitest" }
            }
            """);

        var runner = new FakeCommandRunner(_ =>
            Task.FromResult(new CommandExecutionResult(1, string.Empty, "ERESOLVE conflict", false, false, 50)));

        var service = CreateService(runner);
        var analysis = new AnalysisResponse(
            AnalysisId: "npm-fail",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "web",
            TargetRuntime: null,
            Summary: new AnalysisSummary(0, 0, new Dictionary<RiskLevel, int> { [RiskLevel.Critical] = 0, [RiskLevel.High] = 0, [RiskLevel.Medium] = 0, [RiskLevel.Low] = 0 }, 0),
            Packages: [],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "package.json");

        var response = await service.VerifyAndRefreshAsync(
            analysis,
            ["package.json"],
            [],
            new PostUpdateVerificationOptions(SyncLockfile: true, RunBuild: true, RunTests: true));

        Assert.False(response.Verification.Succeeded);
        Assert.Single(runner.Calls);
        Assert.Equal(3, response.Verification.Steps.Count);
        Assert.Equal(VerificationStepStatus.Failed, response.Verification.Steps[0].Status);
        Assert.Equal("ERESOLVE conflict", response.Verification.Steps[0].Stderr);
        Assert.Equal(VerificationStepStatus.Skipped, response.Verification.Steps[1].Status);
        Assert.Equal(VerificationStepStatus.Skipped, response.Verification.Steps[2].Status);
    }

    [Fact]
    public async Task VerifyAndRefreshAsync_SkipsMissingNpmScriptsAndReportsTimeout()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "package.json"), """
            {
              "name": "web",
              "scripts": { "test": "vitest run" }
            }
            """);

        var runner = new FakeCommandRunner(_ =>
            Task.FromResult(new CommandExecutionResult(null, "partial", "timed out", TimedOut: true, OutputTruncated: false, DurationMs: 10_000)));

        var service = CreateService(runner);
        var analysis = new AnalysisResponse(
            AnalysisId: "npm-timeout",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "web",
            TargetRuntime: null,
            Summary: new AnalysisSummary(0, 0, new Dictionary<RiskLevel, int> { [RiskLevel.Critical] = 0, [RiskLevel.High] = 0, [RiskLevel.Medium] = 0, [RiskLevel.Low] = 0 }, 0),
            Packages: [],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "package.json");

        var response = await service.VerifyAndRefreshAsync(
            analysis,
            ["package.json"],
            [],
            new PostUpdateVerificationOptions(SyncLockfile: false, RunBuild: true, RunTests: true));

        Assert.False(response.Verification.Succeeded);
        Assert.Equal(VerificationStepStatus.Skipped, response.Verification.Steps[0].Status);
        Assert.Contains("No 'build' script", response.Verification.Steps[0].Message);
        Assert.Equal(VerificationStepStatus.TimedOut, response.Verification.Steps[1].Status);
    }

    [Fact]
    public async Task VerifyAndRefreshAsync_NuGet_RestoresAndRefreshesPackagesLockJson()
    {
        var csprojPath = Path.Combine(_tempDir, "Api.csproj");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
              </ItemGroup>
            </Project>
            """);

        var runner = new FakeCommandRunner(async spec =>
        {
            if (spec.Executable == "dotnet" && spec.Arguments.SequenceEqual(["restore", "Api.csproj"]))
            {
                await File.WriteAllTextAsync(Path.Combine(_tempDir, "packages.lock.json"), """
                    {
                      "version": 1,
                      "dependencies": {
                        "net8.0": {
                          "Newtonsoft.Json": {
                            "type": "Direct",
                            "requested": "[13.0.3, )",
                            "resolved": "13.0.3",
                            "dependencies": {
                              "System.Text.Encodings.Web": "8.0.0"
                            }
                          },
                          "System.Text.Encodings.Web": {
                            "type": "Transitive",
                            "resolved": "8.0.0"
                          }
                        }
                      }
                    }
                    """);
            }

            return new CommandExecutionResult(0, "restored", string.Empty, false, false, 150);
        });

        var service = CreateService(runner);
        var analysis = new AnalysisResponse(
            AnalysisId: "nuget-verify",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: Ecosystem.NuGet,
            ProjectName: "Api",
            TargetRuntime: "net8.0",
            Summary: new AnalysisSummary(0, 0, new Dictionary<RiskLevel, int> { [RiskLevel.Critical] = 0, [RiskLevel.High] = 0, [RiskLevel.Medium] = 0, [RiskLevel.Low] = 0 }, 0),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "nuget:newtonsoft.json@13.0.3",
                    Name: "Newtonsoft.Json",
                    Ecosystem: Ecosystem.NuGet,
                    CurrentVersion: "13.0.3",
                    LatestVersion: "13.0.3",
                    LatestCompatibleVersion: "13.0.3",
                    SemVerJump: SemVerJump.None,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["Api", "Newtonsoft.Json"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 0,
                    RiskFactors: [],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: []),
                new PackageAnalysisResult(
                    Id: "nuget:system.text.encodings.web@7.0.0",
                    Name: "System.Text.Encodings.Web",
                    Ecosystem: Ecosystem.NuGet,
                    CurrentVersion: "7.0.0",
                    LatestVersion: "8.0.0",
                    LatestCompatibleVersion: "8.0.0",
                    SemVerJump: SemVerJump.Major,
                    IsDirect: false,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["Api", "Newtonsoft.Json", "System.Text.Encodings.Web"],
                    RiskLevel: RiskLevel.High,
                    RiskScore: 50,
                    RiskFactors: ["Major jump"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: [],
            RepoPath: _tempDir,
            PrimaryManifestFile: "Api.csproj");

        var response = await service.VerifyAndRefreshAsync(
            analysis,
            ["Api.csproj"],
            ["nuget:newtonsoft.json@13.0.1"],
            new PostUpdateVerificationOptions(SyncLockfile: true, RunBuild: true, RunTests: true));

        Assert.True(response.Verification.Succeeded);
        Assert.True(response.Verification.LockfileRefreshed);
        Assert.Equal(["packages.lock.json"], response.Verification.RefreshedLockfiles);
        Assert.Equal(
            ["dotnet restore Api.csproj", "dotnet build Api.csproj", "dotnet test Api.csproj"],
            runner.Calls.Select(c => PostUpdateCommandBuilder.FormatDisplayCommand(c.Executable, c.Arguments)).ToArray());

        var transitive = Assert.Single(response.Analysis.Packages, p => p.Name == "System.Text.Encodings.Web");
        Assert.Equal("8.0.0", transitive.CurrentVersion);
        Assert.Equal(SemVerJump.None, transitive.SemVerJump);
        Assert.Equal(0, transitive.RiskScore);
    }

    private static PostUpdateVerificationService CreateService(ICommandExecutionRunner runner) =>
        new(
            runner,
            [new NpmManifestParser(), new NuGetManifestParser()],
            new RiskScoringEngine(),
            Options.Create(new AnalyzerOptions { PostUpdateCommandTimeoutSeconds = 30, MaxPostUpdateOutputBytes = 4096 }));

    private sealed class FakeCommandRunner(
        Func<CommandExecutionSpec, Task<CommandExecutionResult>> handler) : ICommandExecutionRunner
    {
        public List<CommandExecutionSpec> Calls { get; } = [];

        public Task<CommandExecutionResult> RunAsync(
            CommandExecutionSpec spec,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(spec);
            return handler(spec);
        }
    }
}
