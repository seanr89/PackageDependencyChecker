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

public sealed record PackageUpdateTargetRequest(
    string PackageId,
    string? TargetVersion = null);

public sealed record PackageUpdateRequest(
    IReadOnlyList<PackageUpdateTargetRequest> Packages);

public sealed record PackageUpdateItemResult(
    string PackageId,
    string PackageName,
    PackageUpdateStatus Status,
    string PreviousVersion,
    string? UpdatedVersion,
    IReadOnlyList<string> ModifiedFiles,
    string Message);

public sealed record PackageUpdateResponse(
    IReadOnlyList<PackageUpdateItemResult> Results,
    AnalysisResponse Analysis);
