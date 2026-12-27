using System.Text.RegularExpressions;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Reporting;
using DepAnalyzer.Api.Services.RepoScanner;
using DepAnalyzer.Api.Services.Updates;
using Microsoft.Extensions.DependencyInjection;

namespace DepAnalyzer.Api.Services.Git;

public sealed partial class GitWorkflowService : IGitWorkflowService
{
    private const int MaxDirtyFilesReturned = 50;
    private const int MaxBranchNameLength = 120;

    private readonly IGitCommandRunner _git;
    private readonly IPackageUpdaterService _updaterService;
    private readonly TimeProvider _timeProvider;

    [ActivatorUtilitiesConstructor]
    public GitWorkflowService(
        IGitCommandRunner git,
        IPackageUpdaterService updaterService)
        : this(git, updaterService, TimeProvider.System)
    {
    }

    public GitWorkflowService(
        IGitCommandRunner git,
        IPackageUpdaterService updaterService,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(updaterService);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _git = git;
        _updaterService = updaterService;
        _timeProvider = timeProvider;
    }

    public async Task<GitRepoStatusResponse> GetStatusAsync(
        string repoPath,
        CancellationToken cancellationToken = default)
    {
        var canonicalRepoRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(repoPath);
        var defaultBranchBase = BuildBaseBranchName();

        var workTreeResult = await _git
            .RunAsync(canonicalRepoRoot, ["rev-parse", "--is-inside-work-tree"], cancellationToken)
            .ConfigureAwait(false);

        if (workTreeResult.ExitCode != 0 ||
            !string.Equals(workTreeResult.Stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return new GitRepoStatusResponse(
                IsGitRepository: false,
                CurrentBranch: null,
                IsDirty: false,
                DirtyFiles: [],
                IsDetachedHead: false,
                SuggestedBranchName: defaultBranchBase,
                WarningMessage: "The attached directory is not a Git repository. You can still copy the generated PR Markdown.");
        }

        var (currentBranch, isDetachedHead) = await GetCurrentBranchAsync(canonicalRepoRoot, cancellationToken)
            .ConfigureAwait(false);
        var dirtyFiles = await GetDirtyFilesAsync(canonicalRepoRoot, cancellationToken)
            .ConfigureAwait(false);
        var isDirty = dirtyFiles.Count > 0;
        var suggestedBranch = await SuggestAvailableBranchNameAsync(canonicalRepoRoot, defaultBranchBase, cancellationToken)
            .ConfigureAwait(false);

        string? warning = null;
        if (isDirty && isDetachedHead)
        {
            warning = "Repository is in detached HEAD state and has uncommitted changes. DepCheck will only commit manifest files it modifies.";
        }
        else if (isDirty)
        {
            warning = $"Repository has {dirtyFiles.Count} uncommitted change(s). DepCheck will warn before modifying files and only commit manifests it updates.";
        }
        else if (isDetachedHead)
        {
            warning = "Repository is currently in detached HEAD state. A new branch will be created from the current commit.";
        }

        return new GitRepoStatusResponse(
            IsGitRepository: true,
            CurrentBranch: currentBranch,
            IsDirty: isDirty,
            DirtyFiles: dirtyFiles,
            IsDetachedHead: isDetachedHead,
            SuggestedBranchName: suggestedBranch,
            WarningMessage: warning);
    }

    public async Task<CreateQuickWinsBranchResponse> CreateQuickWinsBranchAsync(
        AnalysisResponse analysis,
        CreateQuickWinsBranchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(analysis.RepoPath))
        {
            throw new InvalidOperationException(
                "This analysis is not linked to a local repository path. Re-run in Mode B with a local Git repository to create a branch.");
        }

        var canonicalRepoRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(analysis.RepoPath);

        var workTreeResult = await _git
            .RunAsync(canonicalRepoRoot, ["rev-parse", "--is-inside-work-tree"], cancellationToken)
            .ConfigureAwait(false);
        if (workTreeResult.ExitCode != 0 ||
            !string.Equals(workTreeResult.Stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The linked repository directory is not a Git repository.");
        }

        var branchName = string.IsNullOrWhiteSpace(request.BranchName)
            ? await SuggestAvailableBranchNameAsync(canonicalRepoRoot, BuildBaseBranchName(), cancellationToken)
                .ConfigureAwait(false)
            : ValidateBranchName(request.BranchName.Trim());

        if (await BranchExistsAsync(canonicalRepoRoot, branchName, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Branch '{branchName}' already exists. Choose a different branch name.");
        }

        var dirtyFiles = await GetDirtyFilesAsync(canonicalRepoRoot, cancellationToken).ConfigureAwait(false);
        if (dirtyFiles.Count > 0 && !request.AllowDirtyWorkingTree)
        {
            throw new GitDirtyWorkingTreeException(dirtyFiles);
        }

        var isQuickWins = request.Packages is null || request.Packages.Count == 0;
        var targets = ResolveTargets(analysis, request.Packages);
        if (targets.Count == 0)
        {
            throw new ArgumentException(
                isQuickWins
                    ? "No Quick Win upgrades are available in this analysis."
                    : "At least one package must be selected.",
                nameof(request));
        }

        var packagesById = analysis.Packages.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var preUpdatePackages = targets
            .Select(t => packagesById.TryGetValue(t.PackageId, out var pkg) ? pkg : null)
            .Where(static p => p is not null)
            .Cast<PackageAnalysisResult>()
            .ToList();

        var previousBranch = await ResolvePreviousRefAsync(canonicalRepoRoot, cancellationToken).ConfigureAwait(false);

        var checkoutResult = await _git
            .RunAsync(canonicalRepoRoot, ["checkout", "-b", branchName], cancellationToken)
            .ConfigureAwait(false);
        if (checkoutResult.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(checkoutResult.Stderr)
                ? "Unknown git error."
                : checkoutResult.Stderr.Trim();
            throw new InvalidOperationException($"Failed to create branch '{branchName}': {detail}");
        }

        PackageUpdateResponse updateResponse;
        try
        {
            updateResponse = await _updaterService
                .UpdatePackagesAsync(analysis, new PackageUpdateRequest(targets), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await TryRollbackBranchAsync(canonicalRepoRoot, previousBranch, branchName, cancellationToken)
                .ConfigureAwait(false);
            throw;
        }

        var modifiedFiles = updateResponse.Results
            .Where(r => r.Status == PackageUpdateStatus.Updated)
            .SelectMany(r => r.ModifiedFiles)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (modifiedFiles.Count == 0)
        {
            await TryRollbackBranchAsync(canonicalRepoRoot, previousBranch, branchName, cancellationToken)
                .ConfigureAwait(false);
            throw new InvalidOperationException(
                "No manifest files were updated, so the temporary branch was rolled back.");
        }

        var updatedIds = updateResponse.Results
            .Where(r => r.Status == PackageUpdateStatus.Updated)
            .Select(r => r.PackageId)
            .ToHashSet(StringComparer.Ordinal);

        var updatedSourcePackages = preUpdatePackages
            .Where(p => updatedIds.Contains(p.Id))
            .ToList();
        var pr = PrDescriptionGenerator.Generate(
            analysis,
            updatedSourcePackages.Count > 0 ? updatedSourcePackages : preUpdatePackages,
            isQuickWins);

        var committed = false;
        string? commitSha = null;
        if (request.CommitChanges)
        {
            var addArgs = new List<string> { "add", "--" };
            addArgs.AddRange(modifiedFiles);
            var addResult = await _git.RunAsync(canonicalRepoRoot, addArgs, cancellationToken).ConfigureAwait(false);
            if (addResult.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Updates were applied on branch '{branchName}', but staging failed: {addResult.Stderr.Trim()}");
            }

            var commitMessage = string.IsNullOrWhiteSpace(request.CommitMessage)
                ? pr.Title
                : request.CommitMessage.Trim();

            var commitArgs = new List<string> { "commit", "-m", commitMessage, "--only", "--" };
            commitArgs.AddRange(modifiedFiles);
            var commitResult = await _git.RunAsync(canonicalRepoRoot, commitArgs, cancellationToken).ConfigureAwait(false);
            if (commitResult.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Updates were staged on branch '{branchName}', but committing failed: {commitResult.Stderr.Trim()}");
            }

            committed = true;
            var revResult = await _git
                .RunAsync(canonicalRepoRoot, ["rev-parse", "--short", "HEAD"], cancellationToken)
                .ConfigureAwait(false);
            if (revResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(revResult.Stdout))
            {
                commitSha = revResult.Stdout.Trim();
            }
        }

        var suggestedPushCommand = $"git push -u origin {branchName}";
        var suggestedGhPrCommand = $"gh pr create --title \"{EscapeDoubleQuotes(pr.Title)}\" --body-file pr-body.md";

        return new CreateQuickWinsBranchResponse(
            BranchName: branchName,
            PreviousBranch: previousBranch,
            Committed: committed,
            CommitSha: commitSha,
            ModifiedFiles: modifiedFiles,
            UpdateResults: updateResponse.Results,
            Analysis: updateResponse.Analysis,
            PrTitle: pr.Title,
            PrBodyMarkdown: pr.BodyMarkdown,
            SuggestedPushCommand: suggestedPushCommand,
            SuggestedGhPrCommand: suggestedGhPrCommand);
    }

    public static string ValidateBranchName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            throw new ArgumentException("Branch name cannot be empty.", nameof(branchName));
        }

        var trimmed = branchName.Trim();
        if (trimmed.Length > MaxBranchNameLength)
        {
            throw new ArgumentException($"Branch name cannot exceed {MaxBranchNameLength} characters.", nameof(branchName));
        }

        if (trimmed.StartsWith('-') ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains("@{", StringComparison.Ordinal) ||
            trimmed.Contains("//", StringComparison.Ordinal) ||
            trimmed.Contains("/.", StringComparison.Ordinal) ||
            trimmed.EndsWith('/') ||
            trimmed.EndsWith('.') ||
            trimmed.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            !BranchNameRegex().IsMatch(trimmed))
        {
            throw new ArgumentException($"Branch name '{trimmed}' is not a valid Git branch name.", nameof(branchName));
        }

        return trimmed;
    }

    private static List<PackageUpdateTargetRequest> ResolveTargets(
        AnalysisResponse analysis,
        IReadOnlyList<PackageUpdateTargetRequest>? requested)
    {
        if (requested is { Count: > 0 })
        {
            return requested
                .Where(t => !string.IsNullOrWhiteSpace(t.PackageId))
                .ToList();
        }

        return analysis.Packages
            .Where(p => p.SecurityAdvisories.Count > 0 &&
                        p.RiskLevel == RiskLevel.Low &&
                        p.SemVerJump != SemVerJump.None)
            .Select(p => new PackageUpdateTargetRequest(
                PackageId: p.Id,
                TargetVersion: !string.IsNullOrWhiteSpace(p.LatestCompatibleVersion)
                    ? p.LatestCompatibleVersion
                    : p.LatestVersion))
            .ToList();
    }

    private string BuildBaseBranchName() =>
        $"depcheck/quick-wins-{_timeProvider.GetUtcNow():yyyy-MM-dd}";

    private async Task<string> SuggestAvailableBranchNameAsync(
        string canonicalRepoRoot,
        string baseName,
        CancellationToken cancellationToken)
    {
        if (!await BranchExistsAsync(canonicalRepoRoot, baseName, cancellationToken).ConfigureAwait(false))
        {
            return baseName;
        }

        for (var suffix = 2; suffix <= 100; suffix++)
        {
            var candidate = $"{baseName}-{suffix}";
            if (!await BranchExistsAsync(canonicalRepoRoot, candidate, cancellationToken).ConfigureAwait(false))
            {
                return candidate;
            }
        }

        return $"{baseName}-{Guid.NewGuid().ToString("N")[..6]}";
    }

    private async Task<bool> BranchExistsAsync(
        string canonicalRepoRoot,
        string branchName,
        CancellationToken cancellationToken)
    {
        var result = await _git
            .RunAsync(canonicalRepoRoot, ["show-ref", "--verify", "--quiet", $"refs/heads/{branchName}"], cancellationToken)
            .ConfigureAwait(false);
        return result.ExitCode == 0;
    }

    private async Task<(string? Branch, bool IsDetachedHead)> GetCurrentBranchAsync(
        string canonicalRepoRoot,
        CancellationToken cancellationToken)
    {
        var result = await _git
            .RunAsync(canonicalRepoRoot, ["symbolic-ref", "--short", "-q", "HEAD"], cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Stdout))
        {
            return (result.Stdout.Trim(), false);
        }

        return (null, true);
    }

    private async Task<string> ResolvePreviousRefAsync(
        string canonicalRepoRoot,
        CancellationToken cancellationToken)
    {
        var (branch, _) = await GetCurrentBranchAsync(canonicalRepoRoot, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(branch))
        {
            return branch;
        }

        var headSha = await _git
            .RunAsync(canonicalRepoRoot, ["rev-parse", "--short", "HEAD"], cancellationToken)
            .ConfigureAwait(false);
        if (headSha.ExitCode == 0 && !string.IsNullOrWhiteSpace(headSha.Stdout))
        {
            return headSha.Stdout.Trim();
        }

        return "HEAD";
    }

    private async Task<IReadOnlyList<string>> GetDirtyFilesAsync(
        string canonicalRepoRoot,
        CancellationToken cancellationToken)
    {
        var result = await _git
            .RunAsync(canonicalRepoRoot, ["status", "--porcelain"], cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return [];
        }

        return result.Stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.TrimEnd())
            .Where(static line => line.Length > 0)
            .Take(MaxDirtyFilesReturned)
            .ToList();
    }

    private async Task TryRollbackBranchAsync(
        string canonicalRepoRoot,
        string previousBranch,
        string createdBranch,
        CancellationToken cancellationToken)
    {
        try
        {
            await _git.RunAsync(canonicalRepoRoot, ["checkout", previousBranch], cancellationToken)
                .ConfigureAwait(false);
            await _git.RunAsync(canonicalRepoRoot, ["branch", "-d", createdBranch], cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Preserve the original failure exception if rollback fails.
        }
    }

    private static string EscapeDoubleQuotes(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex BranchNameRegex();
}
