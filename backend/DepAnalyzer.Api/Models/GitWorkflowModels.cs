namespace DepAnalyzer.Api.Models;

public sealed record GitRepoStatusResponse(
    bool IsGitRepository,
    string? CurrentBranch,
    bool IsDirty,
    IReadOnlyList<string> DirtyFiles,
    bool IsDetachedHead,
    string SuggestedBranchName,
    string? WarningMessage = null);

public sealed record CreateQuickWinsBranchRequest(
    IReadOnlyList<PackageUpdateTargetRequest>? Packages = null,
    string? BranchName = null,
    bool AllowDirtyWorkingTree = false,
    bool CommitChanges = true,
    string? CommitMessage = null);

public sealed record CreateQuickWinsBranchResponse(
    string BranchName,
    string PreviousBranch,
    bool Committed,
    string? CommitSha,
    IReadOnlyList<string> ModifiedFiles,
    IReadOnlyList<PackageUpdateItemResult> UpdateResults,
    AnalysisResponse Analysis,
    string PrTitle,
    string PrBodyMarkdown,
    string SuggestedPushCommand,
    string SuggestedGhPrCommand);
