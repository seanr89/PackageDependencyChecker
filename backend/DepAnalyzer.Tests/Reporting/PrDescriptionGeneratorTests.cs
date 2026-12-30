using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Reporting;

namespace DepAnalyzer.Tests.Reporting;

public sealed class PrDescriptionGeneratorTests
{
    [Fact]
    public void Generate_QuickWinsNpm_IncludesSummaryAdvisoriesBreakingHealthAndChecklist()
    {
        var analysis = CreateAnalysis(Ecosystem.Npm, "node >=20");
        var packages = new List<PackageAnalysisResult>
        {
            new(
                Id: "npm:qs@6.11.0",
                Name: "qs",
                Ecosystem: Ecosystem.Npm,
                CurrentVersion: "6.11.0",
                LatestVersion: "6.12.0",
                LatestCompatibleVersion: "6.11.2",
                SemVerJump: SemVerJump.Patch,
                IsDirect: false,
                Scope: DependencyScope.Runtime,
                DependencyChain: ["web-app", "express", "qs"],
                RiskLevel: RiskLevel.Low,
                RiskScore: 5,
                RiskFactors: ["Patch jump (+5)"],
                SecurityAdvisories:
                [
                    new SecurityAdvisory(
                        "GHSA-1234-abcd",
                        AdvisorySeverity.High,
                        "Prototype pollution in parser",
                        FixedInVersion: "6.11.2",
                        ReferenceUrl: "https://osv.dev/vulnerability/GHSA-1234-abcd")
                ],
                BreakingChanges:
                [
                    new BreakingChangeItem(
                        "6.11.2",
                        "Strict depth check",
                        "Rejects excessive nested keys.",
                        ["parse", "stringify"],
                        SourceUrl: "https://github.com/ljharb/qs/releases/tag/v6.11.2")
                ],
                UsageLocations: [],
                Health: new PackageHealth(
                    IsDeprecated: true,
                    DeprecationMessage: "Switch to native URLSearchParams.",
                    AlternatePackage: "URLSearchParams",
                    IsStale: true,
                    IsArchived: true))
        };

        var pr = PrDescriptionGenerator.Generate(analysis, packages, isQuickWins: true);

        Assert.Equal("chore(deps): apply 1 security Quick Win upgrade", pr.Title);
        Assert.Contains("## Security Quick Win Upgrades", pr.BodyMarkdown);
        Assert.Contains("| `qs` | `6.11.0` | `6.11.2` | Patch | Low (5) |", pr.BodyMarkdown);
        Assert.Contains("[GHSA-1234-abcd](https://osv.dev/vulnerability/GHSA-1234-abcd)", pr.BodyMarkdown);
        Assert.Contains("(fixed in `6.11.2`)", pr.BodyMarkdown);
        Assert.Contains("[Strict depth check](https://github.com/ljharb/qs/releases/tag/v6.11.2)", pr.BodyMarkdown);
        Assert.Contains("Matched symbols: `parse`, `stringify`", pr.BodyMarkdown);
        Assert.Contains("Deprecated, Archived on GitHub, Stale", pr.BodyMarkdown);
        Assert.Contains("Suggested replacement: `URLSearchParams`", pr.BodyMarkdown);
        Assert.Contains("- [ ] Run `npm install`", pr.BodyMarkdown);
    }

    [Fact]
    public void Generate_IncludesImportedInRepoTagOnAdvisoriesWhenUsageLocationsPresent()
    {
        var analysis = CreateAnalysis(Ecosystem.Npm, "node >=20");
        var packages = new List<PackageAnalysisResult>
        {
            new(
                Id: "npm:axios@0.27.2",
                Name: "axios",
                Ecosystem: Ecosystem.Npm,
                CurrentVersion: "0.27.2",
                LatestVersion: "0.27.3",
                LatestCompatibleVersion: "0.27.3",
                SemVerJump: SemVerJump.Patch,
                IsDirect: true,
                Scope: DependencyScope.Runtime,
                DependencyChain: ["web-app", "axios"],
                RiskLevel: RiskLevel.Low,
                RiskScore: 20,
                RiskFactors: [],
                SecurityAdvisories:
                [
                    new SecurityAdvisory("GHSA-used-axios", AdvisorySeverity.High, "SSRF", FixedInVersion: "0.27.3")
                ],
                BreakingChanges: [],
                UsageLocations:
                [
                    new UsageLocation("src/api.ts", 1, "import axios from 'axios';"),
                    new UsageLocation("src/auth.ts", 3, "import axios from 'axios';")
                ])
        };

        var pr = PrDescriptionGenerator.Generate(analysis, packages, isQuickWins: true);
        Assert.Contains("· Imported in repo (2 files):", pr.BodyMarkdown);
    }

    [Theory]
    [InlineData(Ecosystem.NuGet, "NuGet", "dotnet restore")]
    [InlineData(Ecosystem.Docker, "Docker", "docker build")]
    public void Generate_AdaptsTitleAndChecklistToEcosystem(Ecosystem ecosystem, string expectedLabel, string expectedCommand)
    {
        var analysis = CreateAnalysis(ecosystem);
        var packages = new List<PackageAnalysisResult>
        {
            new(
                Id: "id-1",
                Name: "pkg-a",
                Ecosystem: ecosystem,
                CurrentVersion: "1.0.0",
                LatestVersion: "1.1.0",
                LatestCompatibleVersion: "1.1.0",
                SemVerJump: SemVerJump.Minor,
                IsDirect: true,
                Scope: DependencyScope.Runtime,
                DependencyChain: ["pkg-a"],
                RiskLevel: RiskLevel.Medium,
                RiskScore: 30,
                RiskFactors: [],
                SecurityAdvisories: [],
                BreakingChanges: [],
                UsageLocations: [])
        };

        var pr = PrDescriptionGenerator.Generate(analysis, packages, isQuickWins: false);

        Assert.Equal($"chore(deps): upgrade 1 {expectedLabel} package", pr.Title);
        Assert.Contains(expectedCommand, pr.BodyMarkdown);
        Assert.DoesNotContain("## Security Advisories Resolved", pr.BodyMarkdown);
        Assert.DoesNotContain("## Breaking Changes", pr.BodyMarkdown);
        Assert.DoesNotContain("## Package Health Notes", pr.BodyMarkdown);
    }

    [Fact]
    public void Generate_EscapesUntrustedMarkdownHtmlAndUnsafeUrls()
    {
        var analysis = CreateAnalysis(Ecosystem.Npm);
        var packages = new List<PackageAnalysisResult>
        {
            new(
                Id: "npm:evil|pkg@1.0.0",
                Name: "evil|pkg`name",
                Ecosystem: Ecosystem.Npm,
                CurrentVersion: "1.0.0\ninjected",
                LatestVersion: "1.0.1",
                LatestCompatibleVersion: "1.0.1",
                SemVerJump: SemVerJump.Patch,
                IsDirect: true,
                Scope: DependencyScope.Runtime,
                DependencyChain: [],
                RiskLevel: RiskLevel.Low,
                RiskScore: 5,
                RiskFactors: [],
                SecurityAdvisories:
                [
                    new SecurityAdvisory(
                        "GHSA-<xss>",
                        AdvisorySeverity.High,
                        "<script>alert(1)</script>\n|col|",
                        FixedInVersion: "1.0.1`",
                        ReferenceUrl: "javascript:alert(2)")
                ],
                BreakingChanges:
                [
                    new BreakingChangeItem(
                        "1.0.1",
                        "<b>Break</b>",
                        "Line1\r\n<img src=x onerror=alert(3)>",
                        ["sym`1"],
                        SourceUrl: "data:text/html,boom")
                ],
                UsageLocations: [],
                Health: new PackageHealth(
                    IsDeprecated: true,
                    DeprecationMessage: "<script>bad()</script>",
                    AlternatePackage: "safe`pkg"))
        };

        var pr = PrDescriptionGenerator.Generate(analysis, packages, isQuickWins: true);

        Assert.DoesNotContain("<script>", pr.BodyMarkdown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img ", pr.BodyMarkdown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>Break</b>", pr.BodyMarkdown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", pr.BodyMarkdown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text/html", pr.BodyMarkdown, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", pr.BodyMarkdown);
        Assert.Contains("evil\\|pkg'name", pr.BodyMarkdown);
        Assert.Contains("1.0.0 injected", pr.BodyMarkdown);
        Assert.Contains("`sym'1`", pr.BodyMarkdown);
        Assert.Contains("`safe'pkg`", pr.BodyMarkdown);
    }

    private static AnalysisResponse CreateAnalysis(Ecosystem ecosystem, string? targetRuntime = null) =>
        new(
            AnalysisId: "scan-pr-1",
            GeneratedAtUtc: new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
            Ecosystem: ecosystem,
            ProjectName: "web-app",
            TargetRuntime: targetRuntime,
            Summary: new AnalysisSummary(
                TotalPackages: 1,
                UpgradeablePackages: 1,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 0,
                    [RiskLevel.High] = 0,
                    [RiskLevel.Medium] = 0,
                    [RiskLevel.Low] = 1
                },
                TotalCvesFixedByUpgrades: 1),
            Packages: [],
            Warnings: []);
}
