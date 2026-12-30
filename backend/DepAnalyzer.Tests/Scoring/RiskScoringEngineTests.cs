using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Scoring;

namespace DepAnalyzer.Tests.Scoring;

public sealed class RiskScoringEngineTests
{
    private readonly IRiskScoringEngine _engine = new RiskScoringEngine();

    private static RiskScoringInput CreateInput(
        string currentVersion = "1.0.0",
        string latestVersion = "1.0.0",
        string? latestCompatibleVersion = null,
        bool isDirect = false,
        DependencyScope scope = DependencyScope.Runtime,
        string? targetRuntime = null,
        IReadOnlyList<SecurityAdvisory>? advisories = null,
        IReadOnlyList<BreakingChangeItem>? breakingChanges = null,
        IReadOnlyList<UsageLocation>? usageLocations = null,
        bool? isRuntimeIncompatible = null,
        string packageName = "example-pkg") =>
        new(
            PackageName: packageName,
            CurrentVersion: currentVersion,
            LatestVersion: latestVersion,
            LatestCompatibleVersion: latestCompatibleVersion,
            IsDirect: isDirect,
            Scope: scope,
            TargetRuntime: targetRuntime,
            SecurityAdvisories: advisories ?? [],
            BreakingChanges: breakingChanges ?? [],
            UsageLocations: usageLocations ?? [],
            IsRuntimeIncompatible: isRuntimeIncompatible);

    private static BreakingChangeItem SampleBreakingChange() =>
        new("2.0.0", "Removed legacy API", "Removed `legacyMethod`.", ["legacyMethod"], "https://example.com/release");

    private static UsageLocation SampleUsage() =>
        new("src/index.ts", 12, "import { legacyMethod } from 'example-pkg';");

    private static SecurityAdvisory SampleAdvisory(string id = "GHSA-0001", AdvisorySeverity severity = AdvisorySeverity.Critical) =>
        new(id, severity, "Critical security vulnerability", "1.0.1", $"https://osv.dev/{id}");

    [Fact]
    public void Score_NoUpgradeAvailable_ShortCircuitsToZeroAndLow()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.2.3",
            latestVersion: "1.2.3",
            isDirect: true,
            scope: DependencyScope.Runtime,
            targetRuntime: "net8.0",
            isRuntimeIncompatible: true,
            breakingChanges: [SampleBreakingChange()],
            usageLocations: [SampleUsage()]));

        Assert.Equal(SemVerJump.None, result.SemVerJump);
        Assert.Equal(0, result.RiskScore);
        Assert.Equal(RiskLevel.Low, result.RiskLevel);
        Assert.False(result.IsQuickWin);
        Assert.NotEmpty(result.RiskFactors);
    }

    [Fact]
    public void Score_PatchJump_TransitiveRuntime_ReturnsFiveLow()
    {
        var result = _engine.Score(CreateInput(currentVersion: "1.0.0", latestVersion: "1.0.1"));

        Assert.Equal(SemVerJump.Patch, result.SemVerJump);
        Assert.Equal(5, result.RiskScore);
        Assert.Equal(RiskLevel.Low, result.RiskLevel);
        Assert.NotEmpty(result.RiskFactors);
    }

    [Fact]
    public void Score_PatchJump_DirectRuntime_ReturnsTwentyLow()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.2",
            isDirect: true,
            scope: DependencyScope.Runtime));

        Assert.Equal(SemVerJump.Patch, result.SemVerJump);
        Assert.Equal(20, result.RiskScore);
        Assert.Equal(RiskLevel.Low, result.RiskLevel);
        Assert.NotEmpty(result.RiskFactors);
    }

    [Fact]
    public void Score_MinorJump_TransitiveVsDirect_ReturnsLowAndMedium()
    {
        var transitive = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.3.0",
            isDirect: false,
            scope: DependencyScope.Runtime));

        var direct = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.3.0",
            isDirect: true,
            scope: DependencyScope.Runtime));

        Assert.Equal(SemVerJump.Minor, transitive.SemVerJump);
        Assert.Equal(15, transitive.RiskScore);
        Assert.Equal(RiskLevel.Low, transitive.RiskLevel);

        Assert.Equal(SemVerJump.Minor, direct.SemVerJump);
        Assert.Equal(30, direct.RiskScore);
        Assert.Equal(RiskLevel.Medium, direct.RiskLevel);
    }

    [Fact]
    public void Score_DevMajorJump_ReturnsThirtyMedium()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "2.0.0",
            isDirect: true,
            scope: DependencyScope.Dev));

        Assert.Equal(SemVerJump.Major, result.SemVerJump);
        Assert.Equal(30, result.RiskScore);
        Assert.Equal(RiskLevel.Medium, result.RiskLevel);
        Assert.Contains(result.RiskFactors, f => f.Contains("Major SemVer jump", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.RiskFactors, f => f.Contains("dev", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Score_TestMajorJump_AppliesTestDiscount()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "2.0.0",
            isDirect: true,
            scope: DependencyScope.Test));

        Assert.Equal(30, result.RiskScore);
        Assert.Equal(RiskLevel.Medium, result.RiskLevel);
        Assert.Contains(result.RiskFactors, f => f.Contains("test", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Score_DirectMajorWithoutBreakingChanges_ReturnsSixtyHigh()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "2.0.0",
            isDirect: true,
            scope: DependencyScope.Runtime));

        Assert.Equal(60, result.RiskScore);
        Assert.Equal(RiskLevel.High, result.RiskLevel);
    }

    [Fact]
    public void Score_TransitiveMajorWithBreakingChanges_ReturnsSixtyFiveHigh()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "2.0.0",
            isDirect: false,
            scope: DependencyScope.Runtime,
            breakingChanges: [SampleBreakingChange()]));

        Assert.Equal(65, result.RiskScore);
        Assert.Equal(RiskLevel.High, result.RiskLevel);
    }

    [Fact]
    public void Score_DirectMajorWithBreakingChanges_ReturnsEightyCritical()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "2.0.0",
            isDirect: true,
            scope: DependencyScope.Runtime,
            breakingChanges: [SampleBreakingChange()]));

        // 45 (major) + 15 (direct runtime) + 20 (breaking changes) = 80 -> Critical (>= 75)
        Assert.Equal(80, result.RiskScore);
        Assert.Equal(RiskLevel.Critical, result.RiskLevel);
    }

    [Fact]
    public void Score_ConfirmedRepoUsageOnMajorJump_ReturnsCritical()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "2.0.0",
            isDirect: true,
            scope: DependencyScope.Runtime,
            usageLocations: [SampleUsage()]));

        // 45 (major) + 15 (direct runtime) + 25 (usage) = 85 -> Critical
        Assert.Equal(85, result.RiskScore);
        Assert.Equal(RiskLevel.Critical, result.RiskLevel);
        Assert.Contains(result.RiskFactors, f => f.Contains("usage", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Score_ConfirmedRepoUsageWithoutMajorOrBreaking_DoesNotAddUsagePenalty()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.2.0",
            isDirect: true,
            scope: DependencyScope.Runtime,
            usageLocations: [SampleUsage()]));

        // 15 (minor) + 15 (direct runtime) = 30; usage penalty must not fire.
        Assert.Equal(30, result.RiskScore);
        Assert.Equal(RiskLevel.Medium, result.RiskLevel);
        Assert.DoesNotContain(result.RiskFactors, f => f.Contains("usage", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1", 20, RiskLevel.Low, true)]
    [InlineData("1.0.0", "1.2.0", 30, RiskLevel.Medium, false)]
    [InlineData("1.0.0", "1.1.0-beta.1", 15, RiskLevel.Low, true)]
    [InlineData("1.0.0", "1.0.0", 0, RiskLevel.Low, false)]
    public void Score_CveOnlyUsageHits_DoNotInflateUpgradeRiskScore(
        string currentVersion,
        string latestVersion,
        int expectedScore,
        RiskLevel expectedLevel,
        bool expectedQuickWin)
    {
        var result = _engine.Score(CreateInput(
            currentVersion: currentVersion,
            latestVersion: latestVersion,
            isDirect: true,
            scope: DependencyScope.Runtime,
            advisories: [SampleAdvisory("CVE-2026-1234", AdvisorySeverity.Critical)],
            usageLocations: [SampleUsage()]));

        Assert.Equal(expectedScore, result.RiskScore);
        Assert.Equal(expectedLevel, result.RiskLevel);
        Assert.Equal(expectedQuickWin, result.IsQuickWin);
        Assert.DoesNotContain(result.RiskFactors, f => f.Contains("usage", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Score_ConfirmedRepoUsageWithBreakingChangesOnMinorJump_AddsUsagePenalty()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.2.0",
            isDirect: true,
            scope: DependencyScope.Runtime,
            breakingChanges: [SampleBreakingChange()],
            usageLocations: [SampleUsage()]));

        // 15 (minor) + 15 (direct runtime) + 20 (breaking) + 25 (usage) = 75 -> Critical
        Assert.Equal(75, result.RiskScore);
        Assert.Equal(RiskLevel.Critical, result.RiskLevel);
    }

    [Fact]
    public void Score_RuntimeIncompatibilityOnDirectRuntime_ForcesCriticalBelowSeventyFive()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.1.0",
            latestCompatibleVersion: "1.0.5",
            isDirect: true,
            scope: DependencyScope.Runtime,
            targetRuntime: "net8.0"));

        // 15 (minor) + 15 (direct runtime) + 40 (incompatibility) = 70 -> forced Critical
        Assert.Equal(70, result.RiskScore);
        Assert.Equal(RiskLevel.Critical, result.RiskLevel);
        Assert.Contains(result.RiskFactors, f => f.Contains("incompatible", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.RiskFactors, f => f.Contains("Escalated to Critical", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Score_RuntimeIncompatibilityOnTransitiveOrDev_DoesNotForceCritical()
    {
        var transitive = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.1.0",
            latestCompatibleVersion: "1.0.5",
            isDirect: false,
            scope: DependencyScope.Runtime,
            targetRuntime: "net8.0"));

        // 15 (minor) + 40 (incompatibility) = 55 -> High
        Assert.Equal(55, transitive.RiskScore);
        Assert.Equal(RiskLevel.High, transitive.RiskLevel);

        var dev = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.1",
            isDirect: true,
            scope: DependencyScope.Dev,
            targetRuntime: "node >=20",
            isRuntimeIncompatible: true));

        // 5 (patch) - 15 (dev) + 40 (incompatibility) = 30 -> Medium
        Assert.Equal(30, dev.RiskScore);
        Assert.Equal(RiskLevel.Medium, dev.RiskLevel);
    }

    [Fact]
    public void Score_RuntimeIncompatibilityIgnoredWhenTargetRuntimeUnknown()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.1.0",
            latestCompatibleVersion: "1.0.5",
            isDirect: true,
            scope: DependencyScope.Runtime,
            targetRuntime: "   ",
            isRuntimeIncompatible: true));

        // TargetRuntime is empty/unknown -> incompatibility rule must NOT fire.
        Assert.Equal(30, result.RiskScore);
        Assert.Equal(RiskLevel.Medium, result.RiskLevel);
        Assert.DoesNotContain(result.RiskFactors, f => f.Contains("incompatible", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Score_BoundaryClamp_MinimumFiveForDevPatch()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.1",
            isDirect: false,
            scope: DependencyScope.Dev));

        // 5 (patch) - 15 (dev) = -10 -> clamped to 5
        Assert.Equal(5, result.RiskScore);
        Assert.Equal(RiskLevel.Low, result.RiskLevel);
        Assert.Contains(result.RiskFactors, f => f.Contains("clamped", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Score_BoundaryClamp_MaximumHundredForAllCombinedPenalties()
    {
        var result = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "3.0.0",
            latestCompatibleVersion: "2.9.0",
            isDirect: true,
            scope: DependencyScope.Runtime,
            targetRuntime: "net8.0",
            breakingChanges: [SampleBreakingChange()],
            usageLocations: [SampleUsage()]));

        // 45 (major) + 15 (multi-major) + 15 (direct runtime) + 20 (breaking) + 25 (usage) + 40 (incompat) = 160 -> clamped to 100
        Assert.Equal(100, result.RiskScore);
        Assert.Equal(RiskLevel.Critical, result.RiskLevel);
        Assert.Contains(result.RiskFactors, f => f.Contains("160", StringComparison.Ordinal));
    }

    [Fact]
    public void Score_SecurityAdvisoriesNeverModifyRiskScoreOrRiskLevel()
    {
        var withoutAdvisories = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.5",
            isDirect: true,
            scope: DependencyScope.Runtime,
            advisories: []));

        var withCriticalAdvisories = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.5",
            isDirect: true,
            scope: DependencyScope.Runtime,
            advisories:
            [
                SampleAdvisory("GHSA-1", AdvisorySeverity.Critical),
                SampleAdvisory("GHSA-2", AdvisorySeverity.Critical),
                SampleAdvisory("CVE-2025-9999", AdvisorySeverity.High)
            ]));

        Assert.Equal(withoutAdvisories.RiskScore, withCriticalAdvisories.RiskScore);
        Assert.Equal(withoutAdvisories.RiskLevel, withCriticalAdvisories.RiskLevel);
        Assert.Equal(withoutAdvisories.RiskFactors, withCriticalAdvisories.RiskFactors);
        Assert.False(withoutAdvisories.IsQuickWin);
        Assert.True(withCriticalAdvisories.IsQuickWin);
    }

    [Fact]
    public void Score_IsQuickWin_FalseWhenNoneOrNotLowRisk()
    {
        var noneWithCve = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.0",
            advisories: [SampleAdvisory()]));

        var mediumWithCve = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.2.0",
            isDirect: true,
            scope: DependencyScope.Runtime,
            advisories: [SampleAdvisory()]));

        var lowUpgradeWithCve = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.1",
            isDirect: false,
            scope: DependencyScope.Runtime,
            advisories: [SampleAdvisory()]));

        Assert.False(noneWithCve.IsQuickWin);
        Assert.False(mediumWithCve.IsQuickWin);
        Assert.True(lowUpgradeWithCve.IsQuickWin);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0", SemVerJump.None)]
    [InlineData("v1.0.0", "1.0.0", SemVerJump.None)]
    [InlineData("1.0.0+build.1", "1.0.0+build.2", SemVerJump.None)]
    [InlineData("2.0.0", "1.0.0", SemVerJump.None)]
    [InlineData("", "1.0.0", SemVerJump.None)]
    [InlineData("1.0.0", "1.0.1", SemVerJump.Patch)]
    [InlineData("1.0.0.0", "1.0.0.1", SemVerJump.Patch)]
    [InlineData("1.0.0", "1.1.0", SemVerJump.Minor)]
    [InlineData("1.0", "1.2", SemVerJump.Minor)]
    [InlineData("1.0.0", "2.0.0", SemVerJump.Major)]
    [InlineData("v1.0.0", "v3.0.0", SemVerJump.Major)]
    [InlineData("1.0.0", "2.0.0-beta.1", SemVerJump.Prerelease)]
    [InlineData("2.0.0-alpha.2", "2.0.0-alpha.10", SemVerJump.Prerelease)]
    [InlineData("2.0.0-rc.1", "2.0.0", SemVerJump.Prerelease)]
    [InlineData("1.0.0-beta.1", "2.0.0", SemVerJump.Major)]
    [InlineData("1.0.0-beta.1", "1.1.0", SemVerJump.Minor)]
    [InlineData("1.0.0-beta.1", "1.0.1", SemVerJump.Patch)]
    [InlineData("2.0.0-alpha.10", "2.0.0-alpha.2", SemVerJump.None)]
    public void ComputeSemVerJump_ClassifiesVersionsAccurately(
        string currentVersion,
        string latestVersion,
        SemVerJump expected)
    {
        Assert.Equal(expected, _engine.ComputeSemVerJump(currentVersion, latestVersion));
    }

    [Fact]
    public void Score_MultiMajorDelta_AddsMultiMajorWeight()
    {
        var singleMajor = _engine.Score(CreateInput(currentVersion: "1.0.0", latestVersion: "2.0.0"));
        var multiMajor = _engine.Score(CreateInput(currentVersion: "1.0.0", latestVersion: "3.0.0"));

        Assert.Equal(45, singleMajor.RiskScore);
        Assert.Equal(RiskLevel.Medium, singleMajor.RiskLevel);
        Assert.Equal(60, multiMajor.RiskScore);
        Assert.Equal(RiskLevel.High, multiMajor.RiskLevel);
        Assert.Contains(multiMajor.RiskFactors, f => f.Contains("Multi-major", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Score_PrereleaseJump_ReturnsMinimumClampedScoreWithFactor()
    {
        var result = _engine.Score(CreateInput(currentVersion: "1.0.0", latestVersion: "2.0.0-beta.1"));

        Assert.Equal(SemVerJump.Prerelease, result.SemVerJump);
        Assert.Equal(5, result.RiskScore);
        Assert.Equal(RiskLevel.Low, result.RiskLevel);
        Assert.NotEmpty(result.RiskFactors);
    }

    [Fact]
    public void Score_KevAndHighEpss_DoNotAffectUpgradeRisk()
    {
        var baseline = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.1",
            isDirect: true,
            scope: DependencyScope.Runtime,
            advisories: [new SecurityAdvisory("CVE-2024-0001", AdvisorySeverity.Low, "Baseline")]));

        var exploited = _engine.Score(CreateInput(
            currentVersion: "1.0.0",
            latestVersion: "1.0.1",
            isDirect: true,
            scope: DependencyScope.Runtime,
            advisories:
            [
                new SecurityAdvisory(
                    Id: "CVE-2024-0001",
                    Severity: AdvisorySeverity.Critical,
                    Summary: "Actively exploited",
                    FixedInVersion: "1.0.1",
                    IsKnownExploited: true,
                    EpssScore: 0.99,
                    EpssPercentile: 0.999,
                    KevDateAdded: "2024-01-15")
            ]));

        Assert.Equal(baseline.RiskScore, exploited.RiskScore);
        Assert.Equal(baseline.RiskLevel, exploited.RiskLevel);
        Assert.Equal(baseline.RiskFactors, exploited.RiskFactors);
        Assert.Equal(baseline.IsQuickWin, exploited.IsQuickWin);
    }

    [Fact]
    public void Score_NullInput_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => _engine.Score(null!));
    }
}
