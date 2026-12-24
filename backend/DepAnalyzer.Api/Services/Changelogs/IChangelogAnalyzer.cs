using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Changelogs;

public sealed record ChangelogQuery(
    string PackageKey,
    string Name,
    Ecosystem Ecosystem,
    string CurrentVersion,
    string LatestVersion,
    SemVerJump SemVerJump,
    bool IsDirect,
    string? RepositoryUrl = null);

public sealed record PackageChangelogResult(
    string PackageKey,
    IReadOnlyList<BreakingChangeItem> BreakingChanges,
    string? ReleaseNotesUrl = null);

public sealed record ChangelogAnalysisResult(
    IReadOnlyDictionary<string, PackageChangelogResult> ResultsByPackage,
    IReadOnlyList<AnalysisWarning> Warnings);

public interface IChangelogAnalyzer
{
    Task<ChangelogAnalysisResult> AnalyzeAsync(
        IReadOnlyCollection<ChangelogQuery> packages,
        CancellationToken cancellationToken = default);
}
