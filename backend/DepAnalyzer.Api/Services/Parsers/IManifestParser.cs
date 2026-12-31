using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Parsers;

public sealed record ManifestFileInput(
    string FileName,
    string Content);

public sealed record ParsedDependency(
    string Id,
    string Name,
    Ecosystem Ecosystem,
    string CurrentVersion,
    bool IsDirect,
    DependencyScope Scope,
    IReadOnlyList<string> DependencyChain,
    IReadOnlyList<SecurityAdvisory>? InitialAdvisories = null,
    string? OsvEcosystemOverride = null,
    IReadOnlyList<IReadOnlyList<string>>? DependencyChains = null,
    int? TotalDependencyChainCount = null);

public sealed record ParsedManifest(
    Ecosystem Ecosystem,
    string ProjectName,
    string? TargetRuntime,
    IReadOnlyList<ParsedDependency> Dependencies,
    IReadOnlyList<AnalysisWarning> Warnings);

public interface IManifestParser
{
    Ecosystem Ecosystem { get; }
    bool CanParse(IReadOnlyCollection<ManifestFileInput> files);
    ParsedManifest Parse(IReadOnlyCollection<ManifestFileInput> files);
}
