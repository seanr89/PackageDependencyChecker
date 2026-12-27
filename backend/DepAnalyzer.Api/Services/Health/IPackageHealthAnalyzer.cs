using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Health;

public sealed record PackageHealthQuery(
    string PackageKey,
    string Name,
    Ecosystem Ecosystem,
    bool IsDirect,
    bool IsDeprecated,
    string? DeprecationMessage,
    string? AlternatePackage,
    DateTimeOffset? PublishedAtUtc,
    string? RepositoryUrl);

public sealed record PackageHealthAnalysisResult(
    IReadOnlyDictionary<string, PackageHealth> HealthByPackage,
    IReadOnlyList<AnalysisWarning> Warnings);

public interface IPackageHealthAnalyzer
{
    Task<PackageHealthAnalysisResult> AnalyzeAsync(
        IReadOnlyCollection<PackageHealthQuery> packages,
        CancellationToken cancellationToken = default);
}
