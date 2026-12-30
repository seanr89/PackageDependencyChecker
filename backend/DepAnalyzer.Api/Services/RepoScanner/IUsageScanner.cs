using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.RepoScanner;

public sealed record UsageScanTarget(
    string PackageKey,
    string Name,
    Ecosystem Ecosystem,
    bool IsDirect,
    SemVerJump SemVerJump,
    IReadOnlyList<BreakingChangeItem> BreakingChanges,
    bool HasSecurityAdvisories = false);

public sealed record UsageScanResult(
    IReadOnlyDictionary<string, IReadOnlyList<UsageLocation>> LocationsByPackage,
    IReadOnlyList<AnalysisWarning> Warnings);

public interface IUsageScanner
{
    Task<UsageScanResult> ScanAsync(
        string repoPath,
        IReadOnlyCollection<UsageScanTarget> targets,
        CancellationToken cancellationToken = default);
}
