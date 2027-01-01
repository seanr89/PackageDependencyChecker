using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Updates;

public interface IPostUpdateVerificationService
{
    Task<PostUpdateVerifyResponse> VerifyAndRefreshAsync(
        AnalysisResponse analysis,
        IReadOnlyList<string> modifiedFiles,
        IReadOnlyList<string> updatedPackageIds,
        PostUpdateVerificationOptions options,
        string? rollbackId = null,
        CancellationToken cancellationToken = default);
}
