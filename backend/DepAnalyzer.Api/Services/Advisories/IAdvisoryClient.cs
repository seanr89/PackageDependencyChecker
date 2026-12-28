using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Advisories;

public sealed record AdvisoryPackageQuery(
    string PackageKey,
    string Name,
    Ecosystem Ecosystem,
    string CurrentVersion,
    string? LatestVersion = null,
    string? OsvEcosystemOverride = null);

public sealed record AdvisoryLookupResult(
    IReadOnlyDictionary<string, IReadOnlyList<SecurityAdvisory>> AdvisoriesByPackage,
    int TotalCvesFixedByUpgrades,
    IReadOnlyList<AnalysisWarning> Warnings,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? CveIdsByAdvisoryId = null);

public interface IAdvisoryClient
{
    Task<AdvisoryLookupResult> QueryAdvisoriesAsync(
        IReadOnlyCollection<AdvisoryPackageQuery> packages,
        CancellationToken cancellationToken = default);
}
