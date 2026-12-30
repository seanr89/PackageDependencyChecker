using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;

namespace DepAnalyzer.Api.Services.RepoScanner;

public sealed record LoadedRepoManifest(
    DiscoveredManifest Manifest,
    IReadOnlyList<ManifestFileInput> Files,
    IReadOnlyList<AnalysisWarning> Warnings);

public sealed record LoadedRepoManifestBatch(
    string RepoPath,
    string? WorkspaceName,
    IReadOnlyList<LoadedRepoManifest> Manifests,
    IReadOnlyList<AnalysisWarning> Warnings);

public interface IRepoDiscoveryService
{
    Task<RepoDiscoveryResponse> DiscoverAsync(
        string repoPath,
        CancellationToken cancellationToken = default);

    Task<LoadedRepoManifest> LoadManifestAsync(
        string repoPath,
        string manifestId,
        CancellationToken cancellationToken = default);

    Task<LoadedRepoManifestBatch> LoadManifestsAsync(
        string repoPath,
        IReadOnlyCollection<string> manifestIds,
        string? workspaceId = null,
        bool scanAll = false,
        CancellationToken cancellationToken = default);
}
