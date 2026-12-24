using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Updates;

public interface IPackageUpdaterService
{
    Task<PackageUpdateResponse> UpdatePackagesAsync(
        AnalysisResponse analysis,
        PackageUpdateRequest request,
        CancellationToken cancellationToken = default);
}
