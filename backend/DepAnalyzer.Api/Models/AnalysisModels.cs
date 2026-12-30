using System.Text.Json.Serialization;

namespace DepAnalyzer.Api.Models;

[JsonConverter(typeof(JsonStringEnumConverter<Ecosystem>))]
public enum Ecosystem
{
    [JsonStringEnumMemberName("npm")]
    Npm,

    [JsonStringEnumMemberName("nuget")]
    NuGet,

    [JsonStringEnumMemberName("docker")]
    Docker
}

[JsonConverter(typeof(JsonStringEnumConverter<DependencyScope>))]
public enum DependencyScope
{
    [JsonStringEnumMemberName("runtime")]
    Runtime,

    [JsonStringEnumMemberName("dev")]
    Dev,

    [JsonStringEnumMemberName("test")]
    Test
}

[JsonConverter(typeof(JsonStringEnumConverter<RiskLevel>))]
public enum RiskLevel
{
    [JsonStringEnumMemberName("Critical")]
    Critical,

    [JsonStringEnumMemberName("High")]
    High,

    [JsonStringEnumMemberName("Medium")]
    Medium,

    [JsonStringEnumMemberName("Low")]
    Low
}

[JsonConverter(typeof(JsonStringEnumConverter<AdvisorySeverity>))]
public enum AdvisorySeverity
{
    [JsonStringEnumMemberName("Critical")]
    Critical,

    [JsonStringEnumMemberName("High")]
    High,

    [JsonStringEnumMemberName("Medium")]
    Medium,

    [JsonStringEnumMemberName("Low")]
    Low,

    [JsonStringEnumMemberName("Unknown")]
    Unknown
}

[JsonConverter(typeof(JsonStringEnumConverter<SemVerJump>))]
public enum SemVerJump
{
    [JsonStringEnumMemberName("None")]
    None,

    [JsonStringEnumMemberName("Patch")]
    Patch,

    [JsonStringEnumMemberName("Minor")]
    Minor,

    [JsonStringEnumMemberName("Major")]
    Major,

    [JsonStringEnumMemberName("Prerelease")]
    Prerelease
}

[JsonConverter(typeof(JsonStringEnumConverter<WarningCode>))]
public enum WarningCode
{
    [JsonStringEnumMemberName("LOCKFILE_MISSING")]
    LockfileMissing,

    [JsonStringEnumMemberName("CPM_VERSION_UNRESOLVED")]
    CpmVersionUnresolved,

    [JsonStringEnumMemberName("REGISTRY_LOOKUP_FAILED")]
    RegistryLookupFailed,

    [JsonStringEnumMemberName("OSV_LOOKUP_FAILED")]
    OsvLookupFailed,

    [JsonStringEnumMemberName("GITHUB_RATE_LIMITED")]
    GitHubRateLimited,

    [JsonStringEnumMemberName("GITHUB_TRANSITIVE_SKIPPED")]
    GitHubTransitiveSkipped,

    [JsonStringEnumMemberName("USAGE_SCAN_SKIPPED")]
    UsageScanSkipped,

    [JsonStringEnumMemberName("USAGE_SCAN_TRUNCATED")]
    UsageScanTruncated,

    [JsonStringEnumMemberName("INVALID_MANIFEST_PART")]
    InvalidManifestPart,

    [JsonStringEnumMemberName("SCORECARD_UNAVAILABLE")]
    ScorecardUnavailable,

    [JsonStringEnumMemberName("KEV_FEED_UNAVAILABLE")]
    KevFeedUnavailable,

    [JsonStringEnumMemberName("EPSS_LOOKUP_FAILED")]
    EpssLookupFailed
}

public sealed record AnalysisWarning(
    WarningCode Code,
    AnalysisStage Stage,
    string Message,
    string? PackageName = null);

public sealed record ProjectAnalysisSummary(
    string ManifestId,
    string ProjectName,
    Ecosystem Ecosystem,
    string PrimaryManifestFile,
    string? TargetRuntime,
    AnalysisSummary Summary);

public sealed record AnalysisResponse(
    string AnalysisId,
    DateTimeOffset GeneratedAtUtc,
    Ecosystem Ecosystem,
    string ProjectName,
    string? TargetRuntime,
    AnalysisSummary Summary,
    IReadOnlyList<PackageAnalysisResult> Packages,
    IReadOnlyList<AnalysisWarning> Warnings,
    string? RepoPath = null,
    string? PrimaryManifestFile = null,
    IReadOnlyList<ProjectAnalysisSummary>? Projects = null);

public sealed record AnalysisSummary(
    int TotalPackages,
    int UpgradeablePackages,
    IReadOnlyDictionary<RiskLevel, int> RiskCounts,
    int TotalCvesFixedByUpgrades);

public sealed record PackageAnalysisResult(
    string Id,
    string Name,
    Ecosystem Ecosystem,
    string CurrentVersion,
    string LatestVersion,
    string? LatestCompatibleVersion,
    SemVerJump SemVerJump,
    bool IsDirect,
    DependencyScope Scope,
    IReadOnlyList<string> DependencyChain,
    RiskLevel RiskLevel,
    int RiskScore,
    IReadOnlyList<string> RiskFactors,
    IReadOnlyList<SecurityAdvisory> SecurityAdvisories,
    IReadOnlyList<BreakingChangeItem> BreakingChanges,
    IReadOnlyList<UsageLocation> UsageLocations,
    string? RepositoryUrl = null,
    string? ReleaseNotesUrl = null,
    PackageHealth? Health = null,
    string? ProjectName = null,
    string? ManifestId = null,
    string? ManifestFile = null);

public sealed record PackageHealth(
    bool IsDeprecated = false,
    string? DeprecationMessage = null,
    string? AlternatePackage = null,
    DateTimeOffset? PublishedAtUtc = null,
    bool IsStale = false,
    bool? IsArchived = null,
    double? OpenSsfScore = null,
    string? OpenSsfScorecardUrl = null);

public sealed record SecurityAdvisory(
    string Id,
    AdvisorySeverity Severity,
    string Summary,
    string? FixedInVersion = null,
    string? ReferenceUrl = null,
    bool? IsKnownExploited = null,
    double? EpssScore = null,
    double? EpssPercentile = null,
    string? KevDateAdded = null);

public sealed record BreakingChangeItem(
    string Version,
    string Title,
    string Description,
    IReadOnlyList<string> MatchedSymbols,
    string? SourceUrl = null);

public sealed record UsageLocation(
    string FilePath,
    int LineNumber,
    string Snippet);
