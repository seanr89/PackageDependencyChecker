using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Git;
using DepAnalyzer.Api.Services.Scoring;
using DepAnalyzer.Api.Services.Updates;

namespace DepAnalyzer.Tests.Git;

public sealed class GitWorkflowServiceTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("depcheck/quick-wins-2026-12-27")]
    [InlineData("fix/deps_v2.1")]
    public void ValidateBranchName_AcceptsValidNames(string branchName)
    {
        Assert.Equal(branchName, GitWorkflowService.ValidateBranchName(branchName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-option-injection")]
    [InlineData("bad..name")]
    [InlineData("bad@{ref}")]
    [InlineData("bad//slash")]
    [InlineData("bad/.hidden")]
    [InlineData("trailing/")]
    [InlineData("trailing.")]
    [InlineData("branch.lock")]
    [InlineData("has space")]
    public void ValidateBranchName_RejectsInvalidNames(string branchName)
    {
        Assert.Throws<ArgumentException>(() => GitWorkflowService.ValidateBranchName(branchName));
    }

    [Fact]
    public void ValidateBranchName_RejectsOverlongName()
    {
        var tooLong = new string('a', 121);
        Assert.Throws<ArgumentException>(() => GitWorkflowService.ValidateBranchName(tooLong));
    }

    [Fact]
    public async Task GetStatusAsync_NonGitDirectory_ReturnsGracefulStatus()
    {
        using var temp = TempDir.Create();
        var git = new FakeGitRunner((_, args) =>
            args[0] == "rev-parse"
                ? new GitCommandResult(128, "", "not a git repository")
                : new GitCommandResult(0, "", ""));

        var service = new GitWorkflowService(git, new StubUpdater(), new FakeTimeProvider(FixedNow));
        var status = await service.GetStatusAsync(temp.Path);

        Assert.False(status.IsGitRepository);
        Assert.False(status.IsDirty);
        Assert.NotNull(status.WarningMessage);
        Assert.Equal("depcheck/quick-wins-2026-12-27", status.SuggestedBranchName);
    }

    [Fact]
    public async Task GetStatusAsync_DirtyDetachedRepo_DeduplicatesSuggestedBranch()
    {
        using var temp = TempDir.Create();
        var git = new FakeGitRunner((_, args) =>
        {
            if (args[0] == "rev-parse" && args[1] == "--is-inside-work-tree")
                return new GitCommandResult(0, "true\n", "");
            if (args[0] == "symbolic-ref")
                return new GitCommandResult(1, "", "");
            if (args[0] == "status")
                return new GitCommandResult(0, " M README.md\n?? notes.txt\n", "");
            if (args[0] == "show-ref" && args[3] == "refs/heads/depcheck/quick-wins-2026-12-27")
                return new GitCommandResult(0, "", "");
            return new GitCommandResult(1, "", "");
        });

        var service = new GitWorkflowService(git, new StubUpdater(), new FakeTimeProvider(FixedNow));
        var status = await service.GetStatusAsync(temp.Path);

        Assert.True(status.IsGitRepository);
        Assert.True(status.IsDetachedHead);
        Assert.Null(status.CurrentBranch);
        Assert.True(status.IsDirty);
        Assert.Equal(2, status.DirtyFiles.Count);
        Assert.Equal("depcheck/quick-wins-2026-12-27-2", status.SuggestedBranchName);
        Assert.Contains("detached HEAD", status.WarningMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateQuickWinsBranchAsync_RefusesDirtyTreeWithoutConfirmation()
    {
        using var temp = TempDir.Create();
        var git = new FakeGitRunner((_, args) =>
        {
            if (args[0] == "rev-parse" && args[1] == "--is-inside-work-tree")
                return new GitCommandResult(0, "true\n", "");
            if (args[0] == "show-ref")
                return new GitCommandResult(1, "", "");
            if (args[0] == "status")
                return new GitCommandResult(0, " M src/app.ts\n", "");
            return new GitCommandResult(0, "", "");
        });

        var service = new GitWorkflowService(git, new StubUpdater(), new FakeTimeProvider(FixedNow));
        var analysis = CreateSampleAnalysis(temp.Path);

        var ex = await Assert.ThrowsAsync<GitDirtyWorkingTreeException>(() =>
            service.CreateQuickWinsBranchAsync(analysis, new CreateQuickWinsBranchRequest(AllowDirtyWorkingTree: false)));

        Assert.Single(ex.DirtyFiles);
        Assert.DoesNotContain(git.Calls, c => c.Contains("checkout"));
    }

    [Fact]
    public async Task CreateQuickWinsBranchAsync_RefusesExistingBranch()
    {
        using var temp = TempDir.Create();
        var git = new FakeGitRunner((_, args) =>
        {
            if (args[0] == "rev-parse" && args[1] == "--is-inside-work-tree")
                return new GitCommandResult(0, "true\n", "");
            if (args[0] == "show-ref")
                return new GitCommandResult(0, "", "");
            return new GitCommandResult(0, "", "");
        });

        var service = new GitWorkflowService(git, new StubUpdater(), new FakeTimeProvider(FixedNow));
        var analysis = CreateSampleAnalysis(temp.Path);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateQuickWinsBranchAsync(analysis, new CreateQuickWinsBranchRequest(BranchName: "existing-branch")));
    }

    [Fact]
    public async Task CreateQuickWinsBranchAsync_DirtyTreeAllowed_UsesScopedCommitAndNeverPushes()
    {
        using var temp = TempDir.Create();
        var git = new FakeGitRunner((_, args) =>
        {
            if (args[0] == "rev-parse" && args[1] == "--is-inside-work-tree")
                return new GitCommandResult(0, "true\n", "");
            if (args[0] == "show-ref")
                return new GitCommandResult(1, "", "");
            if (args[0] == "status")
                return new GitCommandResult(0, " M unrelated.txt\n", "");
            if (args[0] == "symbolic-ref")
                return new GitCommandResult(0, "main\n", "");
            if (args[0] == "rev-parse" && args[1] == "--short")
                return new GitCommandResult(0, "abc1234\n", "");
            return new GitCommandResult(0, "", "");
        });

        var updater = new StubUpdater((analysis, _) =>
        {
            var pkg = analysis.Packages[0];
            var updated = pkg with { CurrentVersion = "6.11.2", SemVerJump = SemVerJump.None, SecurityAdvisories = [] };
            return new PackageUpdateResponse(
                [
                    new PackageUpdateItemResult(pkg.Id, pkg.Name, PackageUpdateStatus.Updated, "6.11.0", "6.11.2", ["package.json"], "Updated")
                ],
                analysis with { Packages = [updated] });
        });

        var service = new GitWorkflowService(git, updater, new FakeTimeProvider(FixedNow));
        var analysis = CreateSampleAnalysis(temp.Path);

        var response = await service.CreateQuickWinsBranchAsync(
            analysis,
            new CreateQuickWinsBranchRequest(AllowDirtyWorkingTree: true, CommitChanges: true));

        Assert.Equal("depcheck/quick-wins-2026-12-27", response.BranchName);
        Assert.Equal("main", response.PreviousBranch);
        Assert.True(response.Committed);
        Assert.Equal("abc1234", response.CommitSha);
        Assert.Contains("package.json", response.ModifiedFiles);

        // PR body must retain pre-update version and resolved advisory.
        Assert.Contains("`6.11.0` | `6.11.2`", response.PrBodyMarkdown);
        Assert.Contains("GHSA-quick-0001", response.PrBodyMarkdown);

        // Verify scoped add/commit and ZERO push/remote/gh calls.
        Assert.Contains(git.Calls, c => c.SequenceEqual(["add", "--", "package.json"]));
        Assert.Contains(git.Calls, c => c[0] == "commit" && c.Contains("--only") && c.Contains("package.json"));
        Assert.DoesNotContain(git.Calls, c => c[0] is "push" or "remote" or "gh");
    }

    [Fact]
    public async Task CreateQuickWinsBranchAsync_ZeroFilesModified_RollsBackBranch()
    {
        using var temp = TempDir.Create();
        var git = new FakeGitRunner((_, args) =>
        {
            if (args[0] == "rev-parse" && args[1] == "--is-inside-work-tree")
                return new GitCommandResult(0, "true\n", "");
            if (args[0] == "show-ref")
                return new GitCommandResult(1, "", "");
            if (args[0] == "status")
                return new GitCommandResult(0, "", "");
            if (args[0] == "symbolic-ref")
                return new GitCommandResult(0, "main\n", "");
            return new GitCommandResult(0, "", "");
        });

        var updater = new StubUpdater((analysis, _) =>
            new PackageUpdateResponse([], analysis));

        var service = new GitWorkflowService(git, updater, new FakeTimeProvider(FixedNow));
        var analysis = CreateSampleAnalysis(temp.Path);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateQuickWinsBranchAsync(analysis, new CreateQuickWinsBranchRequest()));

        Assert.Contains(git.Calls, c => c.SequenceEqual(["checkout", "main"]));
        Assert.Contains(git.Calls, c => c.SequenceEqual(["branch", "-d", "depcheck/quick-wins-2026-12-27"]));
    }

    [Fact]
    public async Task CreateQuickWinsBranchAsync_RealTempGitRepo_CreatesBranchAndCommitsManifestOnly()
    {
        using var temp = TempDir.Create();
        var runner = new ProcessGitCommandRunner();

        await runner.RunAsync(temp.Path, ["init", "-b", "main"]);
        await runner.RunAsync(temp.Path, ["config", "user.name", "Test User"]);
        await runner.RunAsync(temp.Path, ["config", "user.email", "test@example.com"]);

        var packageJsonPath = Path.Combine(temp.Path, "package.json");
        await File.WriteAllTextAsync(packageJsonPath, """
            {
              "name": "temp-app",
              "version": "1.0.0",
              "dependencies": {
                "qs": "^6.11.0"
              }
            }
            """);
        await runner.RunAsync(temp.Path, ["add", "package.json"]);
        await runner.RunAsync(temp.Path, ["commit", "-m", "initial"]);

        var updater = new PackageUpdaterService(new RiskScoringEngine());
        var service = new GitWorkflowService(runner, updater, new FakeTimeProvider(FixedNow));
        var analysis = CreateSampleAnalysis(temp.Path) with { PrimaryManifestFile = "package.json" };

        var response = await service.CreateQuickWinsBranchAsync(
            analysis,
            new CreateQuickWinsBranchRequest(CommitChanges: true));

        Assert.True(response.Committed);
        Assert.False(string.IsNullOrWhiteSpace(response.CommitSha));
        Assert.Equal(["package.json"], response.ModifiedFiles);

        var branchCheck = await runner.RunAsync(temp.Path, ["symbolic-ref", "--short", "HEAD"]);
        Assert.Equal("depcheck/quick-wins-2026-12-27", branchCheck.Stdout.Trim());

        var updatedJson = await File.ReadAllTextAsync(packageJsonPath);
        Assert.Contains("^6.11.2", updatedJson);
    }

    private static AnalysisResponse CreateSampleAnalysis(string repoPath) =>
        new(
            AnalysisId: "scan-git-1",
            GeneratedAtUtc: FixedNow,
            Ecosystem: Ecosystem.Npm,
            ProjectName: "temp-app",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(
                TotalPackages: 1,
                UpgradeablePackages: 1,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 0,
                    [RiskLevel.High] = 0,
                    [RiskLevel.Medium] = 0,
                    [RiskLevel.Low] = 1
                },
                TotalCvesFixedByUpgrades: 1),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:qs@6.11.0",
                    Name: "qs",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "6.11.0",
                    LatestVersion: "6.11.2",
                    LatestCompatibleVersion: "6.11.2",
                    SemVerJump: SemVerJump.Patch,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["temp-app", "qs"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 20,
                    RiskFactors: ["Patch jump (+5)", "Direct runtime (+15)"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory("GHSA-quick-0001", AdvisorySeverity.High, "Prototype pollution", FixedInVersion: "6.11.2")
                    ],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: [],
            RepoPath: repoPath);

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeGitRunner(Func<string, IReadOnlyList<string>, GitCommandResult> handler) : IGitCommandRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<GitCommandResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(arguments);
            return Task.FromResult(handler(workingDirectory, arguments));
        }
    }

    private sealed class StubUpdater(
        Func<AnalysisResponse, PackageUpdateRequest, PackageUpdateResponse>? handler = null) : IPackageUpdaterService
    {
        public Task<PackageUpdatePreviewResponse> PreviewUpdatesAsync(
            AnalysisResponse analysis,
            PackageUpdateRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PackageUpdatePreviewResponse([], [], false));

        public Task<PackageUpdateResponse> UpdatePackagesAsync(
            AnalysisResponse analysis,
            PackageUpdateRequest request,
            CancellationToken cancellationToken = default)
        {
            if (handler is not null)
            {
                return Task.FromResult(handler(analysis, request));
            }

            return Task.FromResult(new PackageUpdateResponse([], analysis));
        }

        public Task<PackageUpdateRollbackResponse> RollbackUpdateAsync(
            AnalysisResponse analysis,
            PackageUpdateRollbackRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PackageUpdateRollbackResponse(request.RollbackId, [], [], analysis, "Rolled back."));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; }

        private TempDir(string path) => Path = path;

        public static TempDir Create() =>
            new(Directory.CreateTempSubdirectory("depcheck-git-test-").FullName);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
