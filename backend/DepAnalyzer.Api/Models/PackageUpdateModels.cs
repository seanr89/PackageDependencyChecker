using System.Text.Json.Serialization;

namespace DepAnalyzer.Api.Models;

[JsonConverter(typeof(JsonStringEnumConverter<PackageUpdateStatus>))]
public enum PackageUpdateStatus
{
    [JsonStringEnumMemberName("updated")]
    Updated,

    [JsonStringEnumMemberName("skipped")]
    Skipped,

    [JsonStringEnumMemberName("failed")]
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter<DiffLineKind>))]
public enum DiffLineKind
{
    [JsonStringEnumMemberName("context")]
    Context,

    [JsonStringEnumMemberName("added")]
    Added,

    [JsonStringEnumMemberName("removed")]
    Removed
}

[JsonConverter(typeof(JsonStringEnumConverter<NpmSyncMode>))]
public enum NpmSyncMode
{
    [JsonStringEnumMemberName("package-lock-only")]
    PackageLockOnly,

    [JsonStringEnumMemberName("full-install")]
    FullInstall
}

[JsonConverter(typeof(JsonStringEnumConverter<VerificationStepKind>))]
public enum VerificationStepKind
{
    [JsonStringEnumMemberName("lockfile-sync")]
    LockfileSync,

    [JsonStringEnumMemberName("build")]
    Build,

    [JsonStringEnumMemberName("test")]
    Test
}

[JsonConverter(typeof(JsonStringEnumConverter<VerificationStepStatus>))]
public enum VerificationStepStatus
{
    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("timed-out")]
    TimedOut,

    [JsonStringEnumMemberName("skipped")]
    Skipped
}

public sealed record PostUpdateVerificationOptions(
    bool SyncLockfile = false,
    NpmSyncMode NpmSyncMode = NpmSyncMode.PackageLockOnly,
    bool RunBuild = false,
    bool RunTests = false)
{
    [JsonIgnore]
    public bool HasAnyEnabled => SyncLockfile || RunBuild || RunTests;
}

public sealed record PackageUpdateTargetRequest(
    string PackageId,
    string? TargetVersion = null);

public sealed record PackageUpdateRequest(
    IReadOnlyList<PackageUpdateTargetRequest> Packages,
    PostUpdateVerificationOptions? Verification = null);

public sealed record PackageUpdateItemResult(
    string PackageId,
    string PackageName,
    PackageUpdateStatus Status,
    string PreviousVersion,
    string? UpdatedVersion,
    IReadOnlyList<string> ModifiedFiles,
    string Message);

public sealed record DiffLine(
    DiffLineKind Kind,
    int? OldLineNumber,
    int? NewLineNumber,
    string Content);

public sealed record ManifestFileDiff(
    string FilePath,
    Ecosystem Ecosystem,
    string UnifiedDiff,
    IReadOnlyList<DiffLine> Lines,
    int Additions,
    int Deletions);

public sealed record PackageUpdatePreviewResponse(
    IReadOnlyList<PackageUpdateItemResult> Results,
    IReadOnlyList<ManifestFileDiff> FileDiffs,
    bool HasChanges);

public sealed record VerificationCommandResult(
    VerificationStepKind Kind,
    Ecosystem Ecosystem,
    string WorkingDirectory,
    string Command,
    VerificationStepStatus Status,
    int? ExitCode,
    long DurationMs,
    string Stdout,
    string Stderr,
    bool OutputTruncated = false,
    string? Message = null);

public sealed record PostUpdateVerificationResult(
    bool Succeeded,
    bool LockfileRefreshed,
    IReadOnlyList<string> RefreshedLockfiles,
    IReadOnlyList<VerificationCommandResult> Steps);

public sealed record PackageUpdateResponse(
    IReadOnlyList<PackageUpdateItemResult> Results,
    AnalysisResponse Analysis,
    IReadOnlyList<ManifestFileDiff>? FileDiffs = null,
    string? RollbackId = null,
    PostUpdateVerificationResult? Verification = null);

public sealed record PostUpdateVerifyRequest(
    string? RollbackId,
    PostUpdateVerificationOptions Verification,
    IReadOnlyList<string>? ModifiedFiles = null);

public sealed record PostUpdateVerifyResponse(
    PostUpdateVerificationResult Verification,
    AnalysisResponse Analysis,
    string? RollbackId = null);

public sealed record PackageUpdateRollbackRequest(
    string RollbackId);

public sealed record PackageUpdateRollbackResponse(
    string RollbackId,
    IReadOnlyList<string> RestoredFiles,
    IReadOnlyList<string> RemovedFiles,
    AnalysisResponse Analysis,
    string Message);
