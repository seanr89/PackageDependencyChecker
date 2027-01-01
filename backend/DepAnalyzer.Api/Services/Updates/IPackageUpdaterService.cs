using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Updates;

public interface IPackageUpdaterService
{
    Task<PackageUpdatePreviewResponse> PreviewUpdatesAsync(
        AnalysisResponse analysis,
        PackageUpdateRequest request,
        CancellationToken cancellationToken = default);

    Task<PackageUpdateResponse> UpdatePackagesAsync(
        AnalysisResponse analysis,
        PackageUpdateRequest request,
        CancellationToken cancellationToken = default);

    Task<PackageUpdateRollbackResponse> RollbackUpdateAsync(
        AnalysisResponse analysis,
        PackageUpdateRollbackRequest request,
        CancellationToken cancellationToken = default);
}
