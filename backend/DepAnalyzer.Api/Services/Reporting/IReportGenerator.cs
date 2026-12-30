using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Reporting;

public sealed record GeneratedReport(
    byte[] Content,
    string ContentType,
    string FileName);

public interface IReportGenerator
{
    GeneratedReport Generate(
        AnalysisResponse analysis,
        ReportFormat format,
        RiskLevel? minRiskLevel = null,
        string? projectManifestId = null,
        bool groupByProject = false);
}
