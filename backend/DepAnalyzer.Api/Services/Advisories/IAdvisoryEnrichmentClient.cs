using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Advisories;

public sealed record AdvisoryEnrichmentResult(
    IReadOnlyDictionary<string, IReadOnlyList<SecurityAdvisory>> AdvisoriesByPackage,
    IReadOnlyList<AnalysisWarning> Warnings);

public interface IAdvisoryEnrichmentClient
{
    Task<AdvisoryEnrichmentResult> EnrichAsync(
        IReadOnlyDictionary<string, IReadOnlyList<SecurityAdvisory>> advisoriesByPackage,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? cveIdsByAdvisoryId = null,
        CancellationToken cancellationToken = default);
}
