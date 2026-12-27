using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Git;

public sealed class GitDirtyWorkingTreeException : InvalidOperationException
{
    public IReadOnlyList<string> DirtyFiles { get; }

    public GitDirtyWorkingTreeException(IReadOnlyList<string> dirtyFiles)
        : base("Repository has uncommitted changes. Confirm dirty working tree handling before creating a branch.")
    {
        DirtyFiles = dirtyFiles;
    }
}

public interface IGitWorkflowService
{
    Task<GitRepoStatusResponse> GetStatusAsync(
        string repoPath,
        CancellationToken cancellationToken = default);

    Task<CreateQuickWinsBranchResponse> CreateQuickWinsBranchAsync(
        AnalysisResponse analysis,
        CreateQuickWinsBranchRequest request,
        CancellationToken cancellationToken = default);
}
