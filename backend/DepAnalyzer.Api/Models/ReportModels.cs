using System.Text.Json.Serialization;

namespace DepAnalyzer.Api.Models;

[JsonConverter(typeof(JsonStringEnumConverter<ReportFormat>))]
public enum ReportFormat
{
    [JsonStringEnumMemberName("markdown")]
    Markdown,

    [JsonStringEnumMemberName("html")]
    Html,

    [JsonStringEnumMemberName("json")]
    Json
}

public sealed record ReportExportRequest(
    string AnalysisId,
    ReportFormat Format,
    RiskLevel? MinRiskLevel = null,
    string? ProjectManifestId = null,
    bool GroupByProject = false);
