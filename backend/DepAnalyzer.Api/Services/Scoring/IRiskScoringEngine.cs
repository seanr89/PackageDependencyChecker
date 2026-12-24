using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Scoring;

public interface IRiskScoringEngine
{
    RiskScoringResult Score(RiskScoringInput input);

    SemVerJump ComputeSemVerJump(string currentVersion, string latestVersion);
}

public sealed record RiskScoringInput(
    string PackageName,
    string CurrentVersion,
    string LatestVersion,
    string? LatestCompatibleVersion,
    bool IsDirect,
    DependencyScope Scope,
    string? TargetRuntime,
    IReadOnlyList<SecurityAdvisory> SecurityAdvisories,
    IReadOnlyList<BreakingChangeItem> BreakingChanges,
    IReadOnlyList<UsageLocation> UsageLocations,
    bool? IsRuntimeIncompatible = null);

public sealed record RiskScoringResult(
    SemVerJump SemVerJump,
    int RiskScore,
    RiskLevel RiskLevel,
    IReadOnlyList<string> RiskFactors,
    bool IsQuickWin);
