using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Graph;
using DepAnalyzer.Api.Services.Registries;

namespace DepAnalyzer.Tests.Graph;

public sealed class DependencyGraphAnalyzerTests
{
    private static PackageAnalysisResult MakePackage(
        string name,
        Ecosystem ecosystem = Ecosystem.Npm,
        string currentVersion = "1.0.0",
        string latestVersion = "2.0.0",
        string? latestCompatibleVersion = null,
        SemVerJump jump = SemVerJump.Major,
        bool isDirect = false,
        DependencyScope scope = DependencyScope.Runtime,
        RiskLevel risk = RiskLevel.Medium,
        IReadOnlyList<IReadOnlyList<string>>? chains = null,
        IReadOnlyList<SecurityAdvisory>? advisories = null,
        string? manifestId = null)
    {
        var idPrefix = manifestId is not null ? $"{manifestId}::" : string.Empty;
        var ecoLiteral = ecosystem == Ecosystem.NuGet ? "nuget" : "npm";
        var id = $"{idPrefix}{ecoLiteral}:{name.ToLowerInvariant()}@{currentVersion}";
        var resolvedChains = chains ?? [[name]];
        return new PackageAnalysisResult(
            Id: id,
            Name: name,
            Ecosystem: ecosystem,
            CurrentVersion: currentVersion,
            LatestVersion: latestVersion,
            LatestCompatibleVersion: latestCompatibleVersion ?? latestVersion,
            SemVerJump: jump,
            IsDirect: isDirect,
            Scope: scope,
            DependencyChain: resolvedChains[0],
            RiskLevel: risk,
            RiskScore: risk == RiskLevel.Low ? 10 : 50,
            RiskFactors: [],
            SecurityAdvisories: advisories ?? [],
            BreakingChanges: [],
            UsageLocations: [],
            ManifestId: manifestId,
            DependencyChains: resolvedChains,
            TotalDependencyChainCount: resolvedChains.Count);
    }

    private static RegistryLookupResult MakeRegistry(
        PackageAnalysisResult pkg,
        IReadOnlyDictionary<string, string>? targetDeps) =>
        new(
            PackageKey: pkg.Id,
            Name: pkg.Name,
            Ecosystem: pkg.Ecosystem,
            CurrentVersion: pkg.CurrentVersion,
            LatestVersion: pkg.LatestVersion,
            LatestCompatibleVersion: pkg.LatestCompatibleVersion,
            IsRuntimeCompatible: true,
            TargetVersionDependencies: targetDeps);

    [Fact]
    public void AttachParentRecommendations_DetectsEliminatesBumpsVersionUnknownAndUnlikely()
    {
        var parentEliminates = MakePackage("parent-drop", isDirect: true, risk: RiskLevel.Low);
        var parentBumps = MakePackage("parent-bump", isDirect: true, risk: RiskLevel.Medium);
        var parentWide = MakePackage("parent-wide", isDirect: true, risk: RiskLevel.Low);
        var parentPinned = MakePackage("parent-pin", isDirect: true, risk: RiskLevel.Low);
        var parentUpToDate = MakePackage("parent-current", currentVersion: "1.0.0", latestVersion: "1.0.0", jump: SemVerJump.None, isDirect: true, risk: RiskLevel.Low);

        var vulnLeaf = MakePackage(
            "vuln-leaf",
            currentVersion: "1.2.0",
            latestVersion: "2.1.0",
            isDirect: false,
            chains:
            [
                ["parent-drop", "vuln-leaf"],
                ["parent-bump", "vuln-leaf"],
                ["parent-wide", "vuln-leaf"],
                ["parent-pin", "vuln-leaf"],
                ["parent-current", "vuln-leaf"]
            ],
            advisories:
            [
                new SecurityAdvisory("GHSA-test-1", AdvisorySeverity.High, "Vuln", FixedInVersion: "1.5.0")
            ]);

        var registry = new Dictionary<string, RegistryLookupResult>(StringComparer.Ordinal)
        {
            [parentEliminates.Id] = MakeRegistry(parentEliminates, new Dictionary<string, string>()),
            [parentBumps.Id] = MakeRegistry(parentBumps, new Dictionary<string, string> { ["vuln-leaf"] = "^1.5.0" }),
            [parentWide.Id] = MakeRegistry(parentWide, new Dictionary<string, string> { ["vuln-leaf"] = ">=1.0.0 <3.0.0" }),
            [parentPinned.Id] = MakeRegistry(parentPinned, new Dictionary<string, string> { ["vuln-leaf"] = "1.2.0" }),
            [parentUpToDate.Id] = MakeRegistry(parentUpToDate, new Dictionary<string, string> { ["vuln-leaf"] = "^1.2.0" })
        };

        var result = DependencyGraphAnalyzer.AttachParentRecommendations(
            [parentEliminates, parentBumps, parentWide, parentPinned, parentUpToDate, vulnLeaf],
            registry);

        var analyzedLeaf = Assert.Single(result, p => p.Name == "vuln-leaf");
        Assert.NotNull(analyzedLeaf.ParentRecommendations);
        Assert.Equal(5, analyzedLeaf.ParentRecommendations.Count);

        // Verify sorting order: Eliminates -> BumpsVersion -> Unknown -> Unlikely
        Assert.Equal("parent-drop", analyzedLeaf.ParentRecommendations[0].ParentName);
        Assert.Equal(ParentResolutionLikelihood.Eliminates, analyzedLeaf.ParentRecommendations[0].ResolutionLikelihood);

        Assert.Equal("parent-bump", analyzedLeaf.ParentRecommendations[1].ParentName);
        Assert.Equal(ParentResolutionLikelihood.BumpsVersion, analyzedLeaf.ParentRecommendations[1].ResolutionLikelihood);
        Assert.Equal("^1.5.0", analyzedLeaf.ParentRecommendations[1].TargetDependencyRange);

        Assert.Equal("parent-wide", analyzedLeaf.ParentRecommendations[2].ParentName);
        Assert.Equal(ParentResolutionLikelihood.Unknown, analyzedLeaf.ParentRecommendations[2].ResolutionLikelihood);

        var unlikelyParents = analyzedLeaf.ParentRecommendations.Skip(3).ToList();
        Assert.All(unlikelyParents, r => Assert.Equal(ParentResolutionLikelihood.Unlikely, r.ResolutionLikelihood));
        Assert.Contains(unlikelyParents, r => r.ParentName == "parent-pin");
        Assert.Contains(unlikelyParents, r => r.ParentName == "parent-current");
    }

    [Fact]
    public void AttachParentRecommendations_DetectsDroppedIndirectIntermediateDependency()
    {
        var parent = MakePackage("parent-lib", isDirect: true, risk: RiskLevel.Low);
        var leaf = MakePackage(
            "deep-leaf",
            isDirect: false,
            chains: [["parent-lib", "removed-mid", "deep-leaf"]]);

        var registry = new Dictionary<string, RegistryLookupResult>(StringComparer.Ordinal)
        {
            [parent.Id] = MakeRegistry(parent, new Dictionary<string, string> { ["unrelated"] = "^1.0.0" })
        };

        var result = DependencyGraphAnalyzer.AttachParentRecommendations([parent, leaf], registry);
        var analyzedLeaf = Assert.Single(result, p => p.Name == "deep-leaf");
        var rec = Assert.Single(analyzedLeaf.ParentRecommendations!);

        Assert.False(rec.IsDirectChild);
        Assert.Equal(ParentResolutionLikelihood.Eliminates, rec.ResolutionLikelihood);
        Assert.Contains("removed-mid", rec.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AttachParentRecommendations_EvaluatesNuGetRangesAndIsolatesMultiProjectManifests()
    {
        var parentProjA = MakePackage("NuParent", Ecosystem.NuGet, isDirect: true, manifestId: "proj-a");
        var leafProjA = MakePackage(
            "NuLeaf",
            Ecosystem.NuGet,
            currentVersion: "1.0.0",
            latestVersion: "3.0.0",
            isDirect: false,
            chains: [["AppA", "NuParent", "NuLeaf"]],
            advisories: [new SecurityAdvisory("GHSA-nu-1", AdvisorySeverity.High, "Vuln", FixedInVersion: "2.0.0")],
            manifestId: "proj-a");

        var leafProjB = MakePackage(
            "NuLeaf",
            Ecosystem.NuGet,
            currentVersion: "1.0.0",
            latestVersion: "3.0.0",
            isDirect: false,
            chains: [["AppB", "NuParent", "NuLeaf"]],
            manifestId: "proj-b");

        var registry = new Dictionary<string, RegistryLookupResult>(StringComparer.Ordinal)
        {
            [parentProjA.Id] = MakeRegistry(parentProjA, new Dictionary<string, string> { ["NuLeaf"] = "[2.0.0, 3.0.0)" })
        };

        var result = DependencyGraphAnalyzer.AttachParentRecommendations([parentProjA, leafProjA, leafProjB], registry);

        var recA = Assert.Single(result.Single(p => p.ManifestId == "proj-a" && p.Name == "NuLeaf").ParentRecommendations!);
        Assert.Equal(ParentResolutionLikelihood.BumpsVersion, recA.ResolutionLikelihood);
        Assert.Equal("[2.0.0, 3.0.0)", recA.TargetDependencyRange);

        // proj-b has no direct NuParent of its own, so proj-a's parent must NOT leak into proj-b.
        var leafB = result.Single(p => p.ManifestId == "proj-b");
        Assert.Null(leafB.ParentRecommendations);
    }

    [Fact]
    public void AttachParentRecommendations_ReturnsUnknownWhenMetadataMissingOrRangeUnparseable()
    {
        var parentNoMeta = MakePackage("no-meta", isDirect: true);
        var parentGitRange = MakePackage("git-range", isDirect: true);
        var leaf = MakePackage(
            "leaf",
            isDirect: false,
            chains:
            [
                ["no-meta", "leaf"],
                ["git-range", "leaf"]
            ]);

        var registry = new Dictionary<string, RegistryLookupResult>(StringComparer.Ordinal)
        {
            [parentNoMeta.Id] = MakeRegistry(parentNoMeta, targetDeps: null),
            [parentGitRange.Id] = MakeRegistry(parentGitRange, new Dictionary<string, string> { ["leaf"] = "git+https://github.com/org/leaf.git" })
        };

        var result = DependencyGraphAnalyzer.AttachParentRecommendations([parentNoMeta, parentGitRange, leaf], registry);
        var analyzedLeaf = result.Single(p => p.Name == "leaf");
        Assert.Equal(2, analyzedLeaf.ParentRecommendations!.Count);
        Assert.All(analyzedLeaf.ParentRecommendations, r =>
            Assert.Equal(ParentResolutionLikelihood.Unknown, r.ResolutionLikelihood));
    }
}
