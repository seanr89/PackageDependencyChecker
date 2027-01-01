using System.Text.Json;
using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Tests;

public sealed class ContractSerializationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null
    };

    [Fact]
    public void AllEnums_SerializeAndDeserializeExactContractLiterals()
    {
        AssertEnumValues(new (Ecosystem Value, string Literal)[]
        {
            (Ecosystem.Npm, "npm"),
            (Ecosystem.NuGet, "nuget"),
            (Ecosystem.Docker, "docker")
        });

        AssertEnumValues(new (DependencyScope Value, string Literal)[]
        {
            (DependencyScope.Runtime, "runtime"),
            (DependencyScope.Dev, "dev"),
            (DependencyScope.Test, "test")
        });

        AssertEnumValues(new (RiskLevel Value, string Literal)[]
        {
            (RiskLevel.Critical, "Critical"),
            (RiskLevel.High, "High"),
            (RiskLevel.Medium, "Medium"),
            (RiskLevel.Low, "Low")
        });

        AssertEnumValues(new (AdvisorySeverity Value, string Literal)[]
        {
            (AdvisorySeverity.Critical, "Critical"),
            (AdvisorySeverity.High, "High"),
            (AdvisorySeverity.Medium, "Medium"),
            (AdvisorySeverity.Low, "Low"),
            (AdvisorySeverity.Unknown, "Unknown")
        });

        AssertEnumValues(new (SemVerJump Value, string Literal)[]
        {
            (SemVerJump.None, "None"),
            (SemVerJump.Patch, "Patch"),
            (SemVerJump.Minor, "Minor"),
            (SemVerJump.Major, "Major"),
            (SemVerJump.Prerelease, "Prerelease")
        });

        AssertEnumValues(new (AnalysisStage Value, string Literal)[]
        {
            (AnalysisStage.Queued, "queued"),
            (AnalysisStage.Parsing, "parsing"),
            (AnalysisStage.Registries, "registries"),
            (AnalysisStage.Advisories, "advisories"),
            (AnalysisStage.Changelogs, "changelogs"),
            (AnalysisStage.Usage, "usage"),
            (AnalysisStage.Scoring, "scoring"),
            (AnalysisStage.Completed, "completed"),
            (AnalysisStage.Failed, "failed")
        });

        AssertEnumValues(new (WarningCode Value, string Literal)[]
        {
            (WarningCode.LockfileMissing, "LOCKFILE_MISSING"),
            (WarningCode.CpmVersionUnresolved, "CPM_VERSION_UNRESOLVED"),
            (WarningCode.RegistryLookupFailed, "REGISTRY_LOOKUP_FAILED"),
            (WarningCode.OsvLookupFailed, "OSV_LOOKUP_FAILED"),
            (WarningCode.GitHubRateLimited, "GITHUB_RATE_LIMITED"),
            (WarningCode.GitHubTransitiveSkipped, "GITHUB_TRANSITIVE_SKIPPED"),
            (WarningCode.UsageScanSkipped, "USAGE_SCAN_SKIPPED"),
            (WarningCode.UsageScanTruncated, "USAGE_SCAN_TRUNCATED"),
            (WarningCode.InvalidManifestPart, "INVALID_MANIFEST_PART"),
            (WarningCode.ScorecardUnavailable, "SCORECARD_UNAVAILABLE"),
            (WarningCode.KevFeedUnavailable, "KEV_FEED_UNAVAILABLE"),
            (WarningCode.EpssLookupFailed, "EPSS_LOOKUP_FAILED")
        });

        AssertEnumValues(new (ReportFormat Value, string Literal)[]
        {
            (ReportFormat.Markdown, "markdown"),
            (ReportFormat.Html, "html"),
            (ReportFormat.Json, "json")
        });

        AssertEnumValues(new (WorkspaceKind Value, string Literal)[]
        {
            (WorkspaceKind.DotNetSolution, "dotnet-solution"),
            (WorkspaceKind.NpmWorkspace, "npm-workspace"),
            (WorkspaceKind.PnpmWorkspace, "pnpm-workspace"),
            (WorkspaceKind.YarnWorkspace, "yarn-workspace")
        });

        AssertEnumValues(new (ParentResolutionLikelihood Value, string Literal)[]
        {
            (ParentResolutionLikelihood.Eliminates, "eliminates"),
            (ParentResolutionLikelihood.BumpsVersion, "bumps-version"),
            (ParentResolutionLikelihood.Unlikely, "unlikely"),
            (ParentResolutionLikelihood.Unknown, "unknown")
        });

        AssertEnumValues(new (DiffLineKind Value, string Literal)[]
        {
            (DiffLineKind.Context, "context"),
            (DiffLineKind.Added, "added"),
            (DiffLineKind.Removed, "removed")
        });

        AssertEnumValues(new (NpmSyncMode Value, string Literal)[]
        {
            (NpmSyncMode.PackageLockOnly, "package-lock-only"),
            (NpmSyncMode.FullInstall, "full-install")
        });

        AssertEnumValues(new (VerificationStepKind Value, string Literal)[]
        {
            (VerificationStepKind.LockfileSync, "lockfile-sync"),
            (VerificationStepKind.Build, "build"),
            (VerificationStepKind.Test, "test")
        });

        AssertEnumValues(new (VerificationStepStatus Value, string Literal)[]
        {
            (VerificationStepStatus.Succeeded, "succeeded"),
            (VerificationStepStatus.Failed, "failed"),
            (VerificationStepStatus.TimedOut, "timed-out"),
            (VerificationStepStatus.Skipped, "skipped")
        });
    }

    [Fact]
    public void AnalysisResponse_RoundTripsWithCamelCaseAndRiskCountKeys()
    {
        var timestamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var original = new AnalysisResponse(
            AnalysisId: "scan-123",
            GeneratedAtUtc: timestamp,
            Ecosystem: Ecosystem.NuGet,
            ProjectName: "SampleApp",
            TargetRuntime: "net8.0",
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
                TotalCvesFixedByUpgrades: 1),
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
                    DependencyChain: ["SampleApp", "Newtonsoft.Json"],
                    RiskLevel: RiskLevel.High,
                    RiskScore: 60,
                    RiskFactors: ["Major version jump (+45)", "Direct runtime dependency (+15)"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory(
                            Id: "GHSA-5crp-9r3c-p9vr",
                            Severity: AdvisorySeverity.High,
                            Summary: "Improper handling of exceptional conditions",
                            FixedInVersion: "13.0.1",
                            ReferenceUrl: "https://osv.dev/vulnerability/GHSA-5crp-9r3c-p9vr",
                            IsKnownExploited: true,
                            EpssScore: 0.875,
                            EpssPercentile: 0.992,
                            KevDateAdded: "2024-03-15")
                    ],
                    BreakingChanges:
                    [
                        new BreakingChangeItem(
                            Version: "13.0.1",
                            Title: "Removed obsolete API",
                            Description: "Removed `JsonConvert.Legacy`.",
                            MatchedSymbols: ["JsonConvert.Legacy"],
                            SourceUrl: "https://github.com/JamesNK/Newtonsoft.Json/releases/tag/13.0.1")
                    ],
                    UsageLocations:
                    [
                        new UsageLocation("src/Program.cs", 12, "using Newtonsoft.Json;")
                    ],
                    RepositoryUrl: "https://github.com/JamesNK/Newtonsoft.Json",
                    ReleaseNotesUrl: "https://github.com/JamesNK/Newtonsoft.Json/releases",
                    Health: new PackageHealth(
                        IsDeprecated: true,
                        DeprecationMessage: "Use System.Text.Json for new projects.",
                        AlternatePackage: "System.Text.Json",
                        PublishedAtUtc: new DateTimeOffset(2023, 3, 8, 12, 0, 0, TimeSpan.Zero),
                        IsStale: true,
                        IsArchived: false,
                        OpenSsfScore: 7.4,
                        OpenSsfScorecardUrl: "https://scorecard.dev/viewer/?uri=github.com/JamesNK/Newtonsoft.Json"),
                    DependencyChains: [["SampleApp", "Newtonsoft.Json"], ["SampleApp", "Wrapper", "Newtonsoft.Json"]],
                    TotalDependencyChainCount: 3,
                    ParentRecommendations:
                    [
                        new ParentUpgradeRecommendation(
                            ParentPackageId: "nuget:wrapper@1.0.0",
                            ParentName: "Wrapper",
                            ParentCurrentVersion: "1.0.0",
                            ParentLatestVersion: "2.0.0",
                            ParentLatestCompatibleVersion: "2.0.0",
                            ParentSemVerJump: SemVerJump.Major,
                            ParentRiskLevel: RiskLevel.High,
                            ParentScope: DependencyScope.Runtime,
                            IsDirectChild: true,
                            ResolutionLikelihood: ParentResolutionLikelihood.BumpsVersion,
                            TargetDependencyRange: "[13.0.3, )",
                            Summary: "Upgrading Wrapper bumps Newtonsoft.Json.",
                            Paths: [["SampleApp", "Wrapper", "Newtonsoft.Json"]])
                    ])
            ],
            Warnings:
            [
                new AnalysisWarning(
                    Code: WarningCode.GitHubTransitiveSkipped,
                    Stage: AnalysisStage.Changelogs,
                    Message: "Transitive lookups skipped because GITHUB_TOKEN is not set.",
                    PackageName: null)
            ]);

        var json = JsonSerializer.Serialize(original, JsonOptions);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("scan-123", root.GetProperty("analysisId").GetString());
        Assert.Equal("nuget", root.GetProperty("ecosystem").GetString());
        Assert.Equal("net8.0", root.GetProperty("targetRuntime").GetString());

        var riskCounts = root.GetProperty("summary").GetProperty("riskCounts");
        Assert.Equal(0, riskCounts.GetProperty("Critical").GetInt32());
        Assert.Equal(1, riskCounts.GetProperty("High").GetInt32());
        Assert.Equal(0, riskCounts.GetProperty("Medium").GetInt32());
        Assert.Equal(0, riskCounts.GetProperty("Low").GetInt32());

        var pkg = root.GetProperty("packages")[0];
        Assert.Equal("nuget:newtonsoft.json@12.0.3", pkg.GetProperty("id").GetString());
        Assert.Equal("13.0.3", pkg.GetProperty("latestCompatibleVersion").GetString());
        Assert.Equal("Major", pkg.GetProperty("semVerJump").GetString());
        Assert.Equal("runtime", pkg.GetProperty("scope").GetString());
        Assert.Equal("High", pkg.GetProperty("riskLevel").GetString());
        Assert.Equal("High", pkg.GetProperty("securityAdvisories")[0].GetProperty("severity").GetString());
        var advisory = pkg.GetProperty("securityAdvisories")[0];
        Assert.True(advisory.GetProperty("isKnownExploited").GetBoolean());
        Assert.Equal(0.875, advisory.GetProperty("epssScore").GetDouble());
        Assert.Equal(0.992, advisory.GetProperty("epssPercentile").GetDouble());
        Assert.Equal("2024-03-15", advisory.GetProperty("kevDateAdded").GetString());

        var health = pkg.GetProperty("health");
        Assert.True(health.GetProperty("isDeprecated").GetBoolean());
        Assert.Equal("Use System.Text.Json for new projects.", health.GetProperty("deprecationMessage").GetString());
        Assert.Equal("System.Text.Json", health.GetProperty("alternatePackage").GetString());
        Assert.True(health.GetProperty("isStale").GetBoolean());
        Assert.False(health.GetProperty("isArchived").GetBoolean());
        Assert.Equal(7.4, health.GetProperty("openSsfScore").GetDouble());
        Assert.Equal(
            "https://scorecard.dev/viewer/?uri=github.com/JamesNK/Newtonsoft.Json",
            health.GetProperty("openSsfScorecardUrl").GetString());
        Assert.Equal(
            new DateTimeOffset(2023, 3, 8, 12, 0, 0, TimeSpan.Zero),
            health.GetProperty("publishedAtUtc").GetDateTimeOffset());

        var warning = root.GetProperty("warnings")[0];
        Assert.Equal("GITHUB_TRANSITIVE_SKIPPED", warning.GetProperty("code").GetString());
        Assert.Equal("changelogs", warning.GetProperty("stage").GetString());

        var roundTripped = JsonSerializer.Deserialize<AnalysisResponse>(json, JsonOptions);
        Assert.NotNull(roundTripped);
        Assert.Equal(original.AnalysisId, roundTripped.AnalysisId);
        Assert.Equal(original.Ecosystem, roundTripped.Ecosystem);
        Assert.Equal(1, roundTripped.Summary.RiskCounts[RiskLevel.High]);
        Assert.Equal(original.Packages[0].Id, roundTripped.Packages[0].Id);
        Assert.Equal(original.Packages[0].LatestCompatibleVersion, roundTripped.Packages[0].LatestCompatibleVersion);
        Assert.Equal(original.Packages[0].SecurityAdvisories[0], roundTripped.Packages[0].SecurityAdvisories[0]);
        Assert.Equal(original.Packages[0].Health, roundTripped.Packages[0].Health);
        Assert.Equal(3, roundTripped.Packages[0].TotalDependencyChainCount);
        Assert.Equal(2, roundTripped.Packages[0].DependencyChains!.Count);
        var rec = Assert.Single(roundTripped.Packages[0].ParentRecommendations!);
        Assert.Equal(ParentResolutionLikelihood.BumpsVersion, rec.ResolutionLikelihood);
        Assert.Equal("[13.0.3, )", rec.TargetDependencyRange);
        Assert.Equal(original.Warnings[0], roundTripped.Warnings[0]);
    }

    [Fact]
    public void JobRepoAndReportContracts_RoundTripWithCamelCaseAndEnumLiterals()
    {
        var accepted = new AnalysisJobAccepted(
            AnalysisId: "job-1",
            Status: AnalysisStage.Queued,
            EventsUrl: "/api/analysis/job-1/events",
            ResultUrl: "/api/analysis/job-1");
        var acceptedJson = JsonSerializer.Serialize(accepted, JsonOptions);
        using (var doc = JsonDocument.Parse(acceptedJson))
        {
            Assert.Equal("job-1", doc.RootElement.GetProperty("analysisId").GetString());
            Assert.Equal("queued", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("/api/analysis/job-1/events", doc.RootElement.GetProperty("eventsUrl").GetString());
            Assert.Equal("/api/analysis/job-1", doc.RootElement.GetProperty("resultUrl").GetString());
        }
        Assert.Equal(accepted, JsonSerializer.Deserialize<AnalysisJobAccepted>(acceptedJson, JsonOptions));

        var progress = new AnalysisProgressEvent(
            AnalysisId: "job-1",
            Stage: AnalysisStage.Advisories,
            Percent: 45,
            CompletedItems: 9,
            TotalItems: 20,
            Message: "Checking advisories",
            TimestampUtc: new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            ErrorMessage: null);
        var progressJson = JsonSerializer.Serialize(progress, JsonOptions);
        using (var doc = JsonDocument.Parse(progressJson))
        {
            Assert.Equal("advisories", doc.RootElement.GetProperty("stage").GetString());
            Assert.Equal(45, doc.RootElement.GetProperty("percent").GetInt32());
            Assert.Equal(9, doc.RootElement.GetProperty("completedItems").GetInt32());
            Assert.Equal(20, doc.RootElement.GetProperty("totalItems").GetInt32());
        }
        Assert.Equal(progress, JsonSerializer.Deserialize<AnalysisProgressEvent>(progressJson, JsonOptions));

        var manifest = new DiscoveredManifest(
            Id: "m-1",
            Ecosystem: Ecosystem.Npm,
            DisplayName: "frontend",
            PrimaryFile: "frontend/package-lock.json",
            SupportingFiles: ["frontend/package.json"],
            HasLockfile: true);
        var workspace = new DiscoveredWorkspace(
            Id: "ws-1",
            Kind: WorkspaceKind.NpmWorkspace,
            DisplayName: "monorepo",
            RootFile: "package.json",
            ManifestIds: ["m-1"]);
        var discovery = new RepoDiscoveryResponse(
            RepoPath: "/repo",
            Manifests: [manifest],
            Warnings: ["Skipped symlink"],
            Workspaces: [workspace]);
        var discoveryJson = JsonSerializer.Serialize(discovery, JsonOptions);
        using (var doc = JsonDocument.Parse(discoveryJson))
        {
            Assert.Equal("/repo", doc.RootElement.GetProperty("repoPath").GetString());
            var m = doc.RootElement.GetProperty("manifests")[0];
            Assert.Equal("npm", m.GetProperty("ecosystem").GetString());
            Assert.True(m.GetProperty("hasLockfile").GetBoolean());
            var ws = doc.RootElement.GetProperty("workspaces")[0];
            Assert.Equal("ws-1", ws.GetProperty("id").GetString());
            Assert.Equal("npm-workspace", ws.GetProperty("kind").GetString());
            Assert.Equal("package.json", ws.GetProperty("rootFile").GetString());
            Assert.Equal("m-1", ws.GetProperty("manifestIds")[0].GetString());
        }
        var roundTrippedDiscovery = JsonSerializer.Deserialize<RepoDiscoveryResponse>(discoveryJson, JsonOptions);
        Assert.NotNull(roundTrippedDiscovery);
        Assert.Equal(discovery.RepoPath, roundTrippedDiscovery.RepoPath);
        Assert.Single(roundTrippedDiscovery.Manifests);
        Assert.Equal(manifest.Id, roundTrippedDiscovery.Manifests[0].Id);
        Assert.Equal(manifest.SupportingFiles, roundTrippedDiscovery.Manifests[0].SupportingFiles);
        Assert.NotNull(roundTrippedDiscovery.Workspaces);
        Assert.Single(roundTrippedDiscovery.Workspaces);
        Assert.Equal(workspace.Kind, roundTrippedDiscovery.Workspaces[0].Kind);
        Assert.Equal(workspace.ManifestIds, roundTrippedDiscovery.Workspaces[0].ManifestIds);

        var export = new ReportExportRequest(
            AnalysisId: "job-1",
            Format: ReportFormat.Markdown,
            MinRiskLevel: RiskLevel.Medium,
            ProjectManifestId: "m-1",
            GroupByProject: true);
        var exportJson = JsonSerializer.Serialize(export, JsonOptions);
        using (var doc = JsonDocument.Parse(exportJson))
        {
            Assert.Equal("job-1", doc.RootElement.GetProperty("analysisId").GetString());
            Assert.Equal("markdown", doc.RootElement.GetProperty("format").GetString());
            Assert.Equal("Medium", doc.RootElement.GetProperty("minRiskLevel").GetString());
            Assert.Equal("m-1", doc.RootElement.GetProperty("projectManifestId").GetString());
            Assert.True(doc.RootElement.GetProperty("groupByProject").GetBoolean());
        }
        Assert.Equal(export, JsonSerializer.Deserialize<ReportExportRequest>(exportJson, JsonOptions));
    }

    [Fact]
    public void GitWorkflowContracts_RoundTripWithCamelCase()
    {
        var status = new GitRepoStatusResponse(
            IsGitRepository: true,
            CurrentBranch: "main",
            IsDirty: true,
            DirtyFiles: [" M README.md"],
            IsDetachedHead: false,
            SuggestedBranchName: "depcheck/quick-wins-2026-12-27",
            WarningMessage: "Uncommitted changes detected.");
        var statusJson = JsonSerializer.Serialize(status, JsonOptions);
        using (var doc = JsonDocument.Parse(statusJson))
        {
            Assert.True(doc.RootElement.GetProperty("isGitRepository").GetBoolean());
            Assert.Equal("main", doc.RootElement.GetProperty("currentBranch").GetString());
            Assert.True(doc.RootElement.GetProperty("isDirty").GetBoolean());
            Assert.Equal("depcheck/quick-wins-2026-12-27", doc.RootElement.GetProperty("suggestedBranchName").GetString());
        }
        var statusRoundTrip = JsonSerializer.Deserialize<GitRepoStatusResponse>(statusJson, JsonOptions);
        Assert.NotNull(statusRoundTrip);
        Assert.Equal(status.IsGitRepository, statusRoundTrip.IsGitRepository);
        Assert.Equal(status.DirtyFiles, statusRoundTrip.DirtyFiles);
        Assert.Equal(status.SuggestedBranchName, statusRoundTrip.SuggestedBranchName);

        var req = new CreateQuickWinsBranchRequest(
            Packages: [new PackageUpdateTargetRequest("npm:qs@6.11.0", "6.11.2")],
            BranchName: "depcheck/quick-wins-2026-12-27",
            AllowDirtyWorkingTree: true,
            CommitChanges: true,
            CommitMessage: "chore(deps): quick wins");
        var reqJson = JsonSerializer.Serialize(req, JsonOptions);
        var reqRoundTrip = JsonSerializer.Deserialize<CreateQuickWinsBranchRequest>(reqJson, JsonOptions);
        Assert.NotNull(reqRoundTrip);
        Assert.Equal(req.BranchName, reqRoundTrip.BranchName);
        Assert.True(reqRoundTrip.AllowDirtyWorkingTree);
        Assert.Single(reqRoundTrip.Packages!);

        var emptyAnalysis = new AnalysisResponse(
            AnalysisId: "scan-1",
            GeneratedAtUtc: new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero),
            Ecosystem: Ecosystem.Npm,
            ProjectName: "app",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(
                TotalPackages: 0,
                UpgradeablePackages: 0,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 0,
                    [RiskLevel.High] = 0,
                    [RiskLevel.Medium] = 0,
                    [RiskLevel.Low] = 0
                },
                TotalCvesFixedByUpgrades: 0),
            Packages: [],
            Warnings: []);

        var resp = new CreateQuickWinsBranchResponse(
            BranchName: "depcheck/quick-wins-2026-12-27",
            PreviousBranch: "main",
            Committed: true,
            CommitSha: "abc1234",
            ModifiedFiles: ["package.json"],
            UpdateResults: [],
            Analysis: emptyAnalysis,
            PrTitle: "chore(deps): apply 1 security Quick Win upgrade",
            PrBodyMarkdown: "## Summary",
            SuggestedPushCommand: "git push -u origin depcheck/quick-wins-2026-12-27",
            SuggestedGhPrCommand: "gh pr create --title \"...\" --body-file pr-body.md");
        var respJson = JsonSerializer.Serialize(resp, JsonOptions);
        using (var doc = JsonDocument.Parse(respJson))
        {
            Assert.Equal("abc1234", doc.RootElement.GetProperty("commitSha").GetString());
            Assert.Equal("chore(deps): apply 1 security Quick Win upgrade", doc.RootElement.GetProperty("prTitle").GetString());
        }
        var respRoundTrip = JsonSerializer.Deserialize<CreateQuickWinsBranchResponse>(respJson, JsonOptions);
        Assert.NotNull(respRoundTrip);
        Assert.Equal(resp.BranchName, respRoundTrip.BranchName);
        Assert.Equal(resp.ModifiedFiles, respRoundTrip.ModifiedFiles);
        Assert.Equal(resp.SuggestedPushCommand, respRoundTrip.SuggestedPushCommand);
    }

    [Fact]
    public void PostUpdatePreviewVerifyAndRollbackContracts_RoundTripWithCamelCase()
    {
        var preview = new PackageUpdatePreviewResponse(
            Results:
            [
                new PackageUpdateItemResult("npm:lodash@4.17.20", "lodash", PackageUpdateStatus.Updated, "4.17.20", "4.17.21", ["package.json"], "Updated")
            ],
            FileDiffs:
            [
                new ManifestFileDiff(
                    "package.json",
                    Ecosystem.Npm,
                    "--- a/package.json\n+++ b/package.json",
                    [new DiffLine(DiffLineKind.Removed, 4, null, "\"lodash\": \"^4.17.20\""), new DiffLine(DiffLineKind.Added, null, 4, "\"lodash\": \"^4.17.21\"")],
                    Additions: 1,
                    Deletions: 1)
            ],
            HasChanges: true);
        var previewJson = JsonSerializer.Serialize(preview, JsonOptions);
        var previewRoundTrip = JsonSerializer.Deserialize<PackageUpdatePreviewResponse>(previewJson, JsonOptions);
        Assert.NotNull(previewRoundTrip);
        Assert.True(previewRoundTrip.HasChanges);
        Assert.Single(previewRoundTrip.FileDiffs);
        Assert.Equal(DiffLineKind.Added, previewRoundTrip.FileDiffs[0].Lines[1].Kind);

        var verifyReq = new PostUpdateVerifyRequest(
            RollbackId: "rb-1",
            Verification: new PostUpdateVerificationOptions(SyncLockfile: true, NpmSyncMode: NpmSyncMode.PackageLockOnly, RunBuild: true, RunTests: true),
            ModifiedFiles: ["package.json"]);
        var verifyReqJson = JsonSerializer.Serialize(verifyReq, JsonOptions);
        var verifyReqRoundTrip = JsonSerializer.Deserialize<PostUpdateVerifyRequest>(verifyReqJson, JsonOptions);
        Assert.NotNull(verifyReqRoundTrip);
        Assert.True(verifyReqRoundTrip.Verification.SyncLockfile);
        Assert.Equal(NpmSyncMode.PackageLockOnly, verifyReqRoundTrip.Verification.NpmSyncMode);

        var emptyAnalysis = new AnalysisResponse(
            "scan-1",
            new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero),
            Ecosystem.Npm,
            "app",
            null,
            new AnalysisSummary(0, 0, new Dictionary<RiskLevel, int> { [RiskLevel.Critical] = 0, [RiskLevel.High] = 0, [RiskLevel.Medium] = 0, [RiskLevel.Low] = 0 }, 0),
            [],
            []);

        var verifyResp = new PostUpdateVerifyResponse(
            Verification: new PostUpdateVerificationResult(
                Succeeded: true,
                LockfileRefreshed: true,
                RefreshedLockfiles: ["package-lock.json"],
                Steps:
                [
                    new VerificationCommandResult(
                        VerificationStepKind.LockfileSync,
                        Ecosystem.Npm,
                        ".",
                        "npm install --package-lock-only",
                        VerificationStepStatus.Succeeded,
                        ExitCode: 0,
                        DurationMs: 250,
                        Stdout: "ok",
                        Stderr: "",
                        OutputTruncated: false,
                        Message: "Completed")
                ]),
            Analysis: emptyAnalysis,
            RollbackId: "rb-1");
        var verifyRespJson = JsonSerializer.Serialize(verifyResp, JsonOptions);
        var verifyRespRoundTrip = JsonSerializer.Deserialize<PostUpdateVerifyResponse>(verifyRespJson, JsonOptions);
        Assert.NotNull(verifyRespRoundTrip);
        Assert.True(verifyRespRoundTrip.Verification.LockfileRefreshed);
        Assert.Equal(VerificationStepStatus.Succeeded, verifyRespRoundTrip.Verification.Steps[0].Status);

        var rollbackReq = new PackageUpdateRollbackRequest("rb-1");
        var rollbackReqJson = JsonSerializer.Serialize(rollbackReq, JsonOptions);
        Assert.Equal(rollbackReq, JsonSerializer.Deserialize<PackageUpdateRollbackRequest>(rollbackReqJson, JsonOptions));

        var rollbackResp = new PackageUpdateRollbackResponse("rb-1", ["package.json"], ["package-lock.json"], emptyAnalysis, "Reverted");
        var rollbackRespJson = JsonSerializer.Serialize(rollbackResp, JsonOptions);
        var rollbackRespRoundTrip = JsonSerializer.Deserialize<PackageUpdateRollbackResponse>(rollbackRespJson, JsonOptions);
        Assert.NotNull(rollbackRespRoundTrip);
        Assert.Equal(["package.json"], rollbackRespRoundTrip.RestoredFiles);
        Assert.Equal(["package-lock.json"], rollbackRespRoundTrip.RemovedFiles);
    }

    private static void AssertEnumValues<TEnum>((TEnum Value, string Literal)[] cases)
        where TEnum : struct, Enum
    {
        var defined = Enum.GetValues<TEnum>();
        Assert.Equal(defined.Length, cases.Length);

        foreach (var (value, literal) in cases)
        {
            var json = JsonSerializer.Serialize(value, JsonOptions);
            Assert.Equal($"\"{literal}\"", json);
            var parsed = JsonSerializer.Deserialize<TEnum>(json, JsonOptions);
            Assert.Equal(value, parsed);
        }
    }
}
