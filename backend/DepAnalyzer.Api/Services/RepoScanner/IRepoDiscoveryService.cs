using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;

namespace DepAnalyzer.Api.Services.RepoScanner;

public sealed record LoadedRepoManifest(
    DiscoveredManifest Manifest,
    IReadOnlyList<ManifestFileInput> Files,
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
}
