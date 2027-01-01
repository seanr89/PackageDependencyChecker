using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Updates;

public sealed record FileRollbackEntry(
    string RelativePath,
    bool Existed,
    byte[]? OriginalBytes);

public sealed record UpdateRollbackSnapshot(
    string RollbackId,
    string AnalysisId,
    string CanonicalRepoRoot,
    AnalysisResponse PreUpdateAnalysis,
    IReadOnlyList<string> ModifiedFiles,
    IReadOnlyList<string> UpdatedPackageIds,
    IReadOnlyList<FileRollbackEntry> FileEntries,
    DateTimeOffset CreatedAtUtc);

public interface IUpdateRollbackStore
{
    string Save(UpdateRollbackSnapshot snapshot);

    bool TryGet(string analysisId, string rollbackId, out UpdateRollbackSnapshot snapshot);

    bool TryTake(string analysisId, string rollbackId, out UpdateRollbackSnapshot snapshot);
}
