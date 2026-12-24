namespace DepAnalyzer.Api.Models;

public sealed record DiscoveredManifest(
    string Id,
    Ecosystem Ecosystem,
    string DisplayName,
    string PrimaryFile,
    IReadOnlyList<string> SupportingFiles,
    bool HasLockfile);

public sealed record RepoDiscoveryResponse(
    string RepoPath,
    IReadOnlyList<DiscoveredManifest> Manifests,
    IReadOnlyList<string> Warnings);
