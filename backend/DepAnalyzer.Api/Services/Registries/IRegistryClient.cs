using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Registries;

public static class RegistryHttpClientNames
{
    public const string Npm = "NpmRegistry";
    public const string NuGet = "NuGetRegistry";
    public const string Docker = "DockerRegistry";
}

public sealed record RegistryLookupQuery(
    string PackageKey,
    string Name,
    Ecosystem Ecosystem,
    string CurrentVersion,
    string? TargetRuntime = null);

public sealed record RegistryLookupResult(
    string PackageKey,
    string Name,
    Ecosystem Ecosystem,
    string CurrentVersion,
    string LatestVersion,
    string? LatestCompatibleVersion,
    bool IsRuntimeCompatible,
    string? RepositoryUrl = null,
    string? ReleaseNotesUrl = null,
    bool LookupFailed = false,
    bool IsDeprecated = false,
    string? DeprecationMessage = null,
    string? AlternatePackage = null,
    DateTimeOffset? PublishedAtUtc = null,
    IReadOnlyDictionary<string, string>? TargetVersionDependencies = null);

public sealed record RegistryBatchResult(
    IReadOnlyDictionary<string, RegistryLookupResult> Results,
    IReadOnlyList<AnalysisWarning> Warnings);

public interface IRegistryClient
{
    Ecosystem Ecosystem { get; }

    Task<RegistryBatchResult> LookupAsync(
        IReadOnlyCollection<RegistryLookupQuery> queries,
        CancellationToken cancellationToken = default);
}
