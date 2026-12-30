using System.Text.Json.Serialization;

namespace DepAnalyzer.Api.Models;

[JsonConverter(typeof(JsonStringEnumConverter<WorkspaceKind>))]
public enum WorkspaceKind
{
    [JsonStringEnumMemberName("dotnet-solution")]
    DotNetSolution,

    [JsonStringEnumMemberName("npm-workspace")]
    NpmWorkspace,

    [JsonStringEnumMemberName("pnpm-workspace")]
    PnpmWorkspace,

    [JsonStringEnumMemberName("yarn-workspace")]
    YarnWorkspace
}

public sealed record DiscoveredManifest(
    string Id,
    Ecosystem Ecosystem,
    string DisplayName,
    string PrimaryFile,
    IReadOnlyList<string> SupportingFiles,
    bool HasLockfile);

public sealed record DiscoveredWorkspace(
    string Id,
    WorkspaceKind Kind,
    string DisplayName,
    string RootFile,
    IReadOnlyList<string> ManifestIds);

public sealed record RepoDiscoveryResponse(
    string RepoPath,
    IReadOnlyList<DiscoveredManifest> Manifests,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<DiscoveredWorkspace>? Workspaces = null);
