using System.Text.Json.Serialization;

namespace DepAnalyzer.Api.Models;

[JsonConverter(typeof(JsonStringEnumConverter<AnalysisStage>))]
public enum AnalysisStage
{
    [JsonStringEnumMemberName("queued")]
    Queued,

    [JsonStringEnumMemberName("parsing")]
    Parsing,

    [JsonStringEnumMemberName("registries")]
    Registries,

    [JsonStringEnumMemberName("advisories")]
    Advisories,

    [JsonStringEnumMemberName("changelogs")]
    Changelogs,

    [JsonStringEnumMemberName("usage")]
    Usage,

    [JsonStringEnumMemberName("scoring")]
    Scoring,

    [JsonStringEnumMemberName("completed")]
    Completed,

    [JsonStringEnumMemberName("failed")]
    Failed
}

public sealed record AnalysisJobAccepted(
    string AnalysisId,
    AnalysisStage Status,
    string EventsUrl,
    string ResultUrl);

public sealed record AnalysisProgressEvent(
    string AnalysisId,
    AnalysisStage Stage,
    int Percent,
    int CompletedItems,
    int TotalItems,
    string Message,
    DateTimeOffset TimestampUtc,
    string? ErrorMessage = null);
