using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Jobs;
using DepAnalyzer.Api.Services.Reporting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DepAnalyzer.Tests.Reporting;

public sealed class ReportGeneratorTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null
    };

    private readonly ReportGenerator _generator = new();
    private readonly WebApplicationFactory<Program> _factory;

    public ReportGeneratorTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public void GenerateMarkdown_WithFullFixture_IncludesSummaryQuickWinsWarningsAndGroupedSections()
    {
        var analysis = CreateFullFixture();

        var report = _generator.Generate(analysis, ReportFormat.Markdown);

        Assert.Equal("text/markdown; charset=utf-8", report.ContentType);
        Assert.EndsWith(".md", report.FileName);
        Assert.StartsWith("dependency-report-sample-web-app-", report.FileName);

        var md = Encoding.UTF8.GetString(report.Content);

        // Executive Summary table
        Assert.Contains("## Executive Summary", md);
        Assert.Contains("| Total Packages | 5 |", md);
        Assert.Contains("| Upgradeable Packages | 4 |", md);
        Assert.Contains("| Critical Risk | 1 |", md);
        Assert.Contains("| High Risk | 1 |", md);
        Assert.Contains("| Medium Risk | 1 |", md);
        Assert.Contains("| Low Risk | 2 |", md);
        Assert.Contains("| CVEs Fixed by Upgrades | 3 |", md);

        // Quick Wins section includes Low+Patch+CVE, strictly excludes Low+None+CVE
        var quickWinsSection = ExtractMarkdownSection(md, "## Quick Wins", "## ");
        Assert.Contains("qs", quickWinsSection);
        Assert.Contains("GHSA-quick-0001", quickWinsSection);
        Assert.DoesNotContain("unpatched-pkg", quickWinsSection);
        Assert.DoesNotContain("react-router", quickWinsSection);

        // Warnings section
        var warningsSection = ExtractMarkdownSection(md, "## Warnings", "## ");
        Assert.Contains("GITHUB_RATE_LIMITED", warningsSection);
        Assert.Contains("GitHub API rate limit reached.", warningsSection);

        // Grouped sections & ordering
        var criticalIdx = md.IndexOf("## Critical Risk Upgrades (1)", StringComparison.Ordinal);
        var highIdx = md.IndexOf("## High Risk Upgrades (1)", StringComparison.Ordinal);
        var mediumIdx = md.IndexOf("## Medium Risk Upgrades (1)", StringComparison.Ordinal);
        var lowIdx = md.IndexOf("## Low Risk Upgrades (2)", StringComparison.Ordinal);
        Assert.True(criticalIdx > 0 && highIdx > criticalIdx && mediumIdx > highIdx && lowIdx > mediumIdx);

        // Critical package details: version jump, latestCompatibleVersion, riskFactors, breaking changes, matchedSymbols, CVEs, usage snippets
        Assert.Contains("`5.30.0` → `7.1.0`", md);
        Assert.Contains("`6.28.0`", md);
        Assert.Contains("Major version jump (+45)", md);
        Assert.Contains("Removed legacy Switch API", md);
        Assert.Contains("`Switch`", md);
        Assert.Contains("`Redirect`", md);
        Assert.Contains("GHSA-crit-0001", md);
        Assert.Contains("src/App.tsx:4", md);
        Assert.Contains("import { Switch } from 'react-router';", md);
    }

    [Fact]
    public void GenerateHtml_WithFullFixture_RendersStandaloneStyledDocumentWithCollapsibleDetails()
    {
        var analysis = CreateFullFixture();

        var report = _generator.Generate(analysis, ReportFormat.Html);

        Assert.Equal("text/html; charset=utf-8", report.ContentType);
        Assert.EndsWith(".html", report.FileName);

        var html = Encoding.UTF8.GetString(report.Content);

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<style>", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Executive Summary", html);
        Assert.Contains("Quick Wins (1)", html);
        Assert.Contains("Warnings (1)", html);
        Assert.Contains("<details class=\"pkg-card\">", html);
        Assert.Contains("react-router", html);
        Assert.Contains("6.28.0", html);
        Assert.Contains("GHSA-crit-0001", html);
        Assert.Contains("Matched symbols:", html);
        Assert.Contains("Switch", html);
        Assert.Contains("src/App.tsx:4", html);
        Assert.Contains("href=\"https://github.com/remix-run/react-router\"", html);

        // Quick Wins callout excludes SemVerJump.None package with CVE
        var quickWinsStart = html.IndexOf("class=\"callout quick-wins\"", StringComparison.Ordinal);
        var quickWinsEnd = html.IndexOf("</section>", quickWinsStart, StringComparison.Ordinal);
        var quickWinsHtml = html[quickWinsStart..quickWinsEnd];
        Assert.Contains("qs", quickWinsHtml);
        Assert.DoesNotContain("unpatched-pkg", quickWinsHtml);
    }

    [Fact]
    public void GenerateReports_WithKevAndEpss_IncludesExploitabilitySignalsAndHtmlEncodes()
    {
        var baseFixture = CreateFullFixture();
        var packages = baseFixture.Packages.Select(pkg => pkg.Name == "qs"
            ? pkg with
            {
                SecurityAdvisories =
                [
                    new SecurityAdvisory(
                        Id: "GHSA-quick-0001",
                        Severity: AdvisorySeverity.Medium,
                        Summary: "Exploited advisory",
                        FixedInVersion: "6.11.2",
                        IsKnownExploited: true,
                        EpssScore: 0.875,
                        EpssPercentile: 0.992,
                        KevDateAdded: "2024-03-15<script>alert(1)</script>")
                ]
            }
            : pkg).ToList();
        var analysis = baseFixture with { Packages = packages };

        var md = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Markdown).Content);
        Assert.Contains("| Known Exploited (CISA KEV) | 1 |", md);
        Assert.Contains("CISA KEV", md);
        Assert.Contains("EPSS: 87.5% (99.2% pct)", md);

        var html = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Html).Content);
        Assert.Contains("Known Exploited (KEV)", html);
        Assert.Contains("badge-kev", html);
        Assert.Contains("EPSS 87.5% (99.2% pct)", html);
        Assert.Contains("2024-03-15&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);

        var json = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Json).Content);
        using var doc = JsonDocument.Parse(json);
        var qsAdv = doc.RootElement.GetProperty("packages")
            .EnumerateArray()
            .First(p => p.GetProperty("name").GetString() == "qs")
            .GetProperty("securityAdvisories")[0];
        Assert.True(qsAdv.GetProperty("isKnownExploited").GetBoolean());
        Assert.Equal(0.875, qsAdv.GetProperty("epssScore").GetDouble());
        Assert.Equal(0.992, qsAdv.GetProperty("epssPercentile").GetDouble());
    }

    [Fact]
    public void GenerateReports_WithModeBUsageScan_SurfacesImportedAndNoDirectImportsWithCaveat()
    {
        var analysis = new AnalysisResponse(
            AnalysisId: "scan-reach-001",
            GeneratedAtUtc: new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
            Ecosystem: Ecosystem.Npm,
            ProjectName: "ReachabilityApp",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(
                TotalPackages: 2,
                UpgradeablePackages: 2,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 0,
                    [RiskLevel.High] = 0,
                    [RiskLevel.Medium] = 0,
                    [RiskLevel.Low] = 2
                },
                TotalCvesFixedByUpgrades: 2),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:used-vuln@1.0.0",
                    Name: "used-vuln",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "1.0.0",
                    LatestVersion: "1.0.1",
                    LatestCompatibleVersion: "1.0.1",
                    SemVerJump: SemVerJump.Patch,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["ReachabilityApp", "used-vuln"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 20,
                    RiskFactors: ["Patch jump (+5)", "Direct runtime (+15)"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory("GHSA-used-1", AdvisorySeverity.High, "Issue", FixedInVersion: "1.0.1")
                    ],
                    BreakingChanges: [],
                    UsageLocations:
                    [
                        new UsageLocation("src/index.ts", 1, "import u from 'used-vuln';<script>alert(1)</script>")
                    ]),
                new PackageAnalysisResult(
                    Id: "npm:unused-vuln@2.0.0",
                    Name: "unused-vuln",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "2.0.0",
                    LatestVersion: "2.0.1",
                    LatestCompatibleVersion: "2.0.1",
                    SemVerJump: SemVerJump.Patch,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["ReachabilityApp", "unused-vuln"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 20,
                    RiskFactors: ["Patch jump (+5)", "Direct runtime (+15)"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory("GHSA-unused-1", AdvisorySeverity.Medium, "Issue", FixedInVersion: "2.0.1")
                    ],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: [],
            RepoPath: "/repo/path");

        var md = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Markdown).Content);
        Assert.Contains("| Code Usage |", md);
        Assert.Contains("Imported in repo (1 file)", md);
        Assert.Contains("No direct imports found", md);
        Assert.Contains("transitive dependencies", md);

        var html = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Html).Content);
        Assert.Contains("tag-usage-found", html);
        Assert.Contains("tag-usage-none", html);
        Assert.Contains("Imported in repo", html);
        Assert.Contains("No direct imports found", html);
        Assert.Contains("transitive dependencies", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.OrdinalIgnoreCase);

        var json = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Json).Content);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("/repo/path", doc.RootElement.GetProperty("repoPath").GetString());
        var usedPkg = doc.RootElement.GetProperty("packages")
            .EnumerateArray()
            .First(p => p.GetProperty("name").GetString() == "used-vuln");
        Assert.Equal(1, usedPkg.GetProperty("usageLocations").GetArrayLength());

        // Without RepoPath, "No direct imports found" must NOT appear
        var modeA = analysis with { RepoPath = null };
        var modeAMd = Encoding.UTF8.GetString(_generator.Generate(modeA, ReportFormat.Markdown).Content);
        var modeAHtml = Encoding.UTF8.GetString(_generator.Generate(modeA, ReportFormat.Html).Content);
        Assert.DoesNotContain("No direct imports found", modeAMd);
        Assert.DoesNotContain("No direct imports found", modeAHtml);

        // With USAGE_SCAN_SKIPPED warning, "No direct imports found" must NOT appear
        var skipped = analysis with
        {
            Warnings = [new AnalysisWarning(WarningCode.UsageScanSkipped, AnalysisStage.Usage, "Skipped.")]
        };
        var skippedMd = Encoding.UTF8.GetString(_generator.Generate(skipped, ReportFormat.Markdown).Content);
        var skippedHtml = Encoding.UTF8.GetString(_generator.Generate(skipped, ReportFormat.Html).Content);
        Assert.DoesNotContain("No direct imports found", skippedMd);
        Assert.DoesNotContain("No direct imports found", skippedHtml);
    }

    [Fact]
    public void GenerateJson_WithFullFixtureAndFilter_PreservesCamelCaseAndSummaryContext()
    {
        var analysis = CreateFullFixture();

        var report = _generator.Generate(analysis, ReportFormat.Json, minRiskLevel: RiskLevel.High);

        Assert.Equal("application/json; charset=utf-8", report.ContentType);
        Assert.EndsWith(".json", report.FileName);

        var json = Encoding.UTF8.GetString(report.Content);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(analysis.AnalysisId, root.GetProperty("analysisId").GetString());
        Assert.Equal("npm", root.GetProperty("ecosystem").GetString());
        Assert.Equal(5, root.GetProperty("summary").GetProperty("totalPackages").GetInt32());

        var packages = root.GetProperty("packages");
        Assert.Equal(2, packages.GetArrayLength());
        Assert.All(packages.EnumerateArray(), p =>
        {
            var level = p.GetProperty("riskLevel").GetString();
            Assert.True(level is "Critical" or "High");
        });

        // Round-trips cleanly into AnalysisResponse
        var roundTripped = JsonSerializer.Deserialize<AnalysisResponse>(json, JsonOptions);
        Assert.NotNull(roundTripped);
        Assert.Equal(2, roundTripped.Packages.Count);
        Assert.Equal(analysis.Summary.TotalPackages, roundTripped.Summary.TotalPackages);
    }

    [Fact]
    public void Generate_WithEmptyOptionalArrays_RendersCleanlyWithoutWarningsOrEmptyErrors()
    {
        var analysis = new AnalysisResponse(
            AnalysisId: "scan-empty-001",
            GeneratedAtUtc: new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero),
            Ecosystem: Ecosystem.NuGet,
            ProjectName: "MinimalApp",
            TargetRuntime: null,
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
                TotalCvesFixedByUpgrades: 0),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "nuget:serilog@3.1.0",
                    Name: "Serilog",
                    Ecosystem: Ecosystem.NuGet,
                    CurrentVersion: "3.1.0",
                    LatestVersion: "3.1.1",
                    LatestCompatibleVersion: "3.1.1",
                    SemVerJump: SemVerJump.Patch,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: [],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 20,
                    RiskFactors: ["Patch version jump (+5)", "Direct runtime dependency (+15)"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: []);

        var md = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Markdown).Content);
        Assert.DoesNotContain("## Warnings", md);
        Assert.DoesNotContain("## Quick Wins", md);
        Assert.DoesNotContain("**Security Advisories:**", md);
        Assert.DoesNotContain("**Breaking Changes:**", md);
        Assert.DoesNotContain("**Usage Locations:**", md);
        Assert.Contains("Serilog", md);

        var html = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Html).Content);
        Assert.DoesNotContain("callout warnings", html);
        Assert.DoesNotContain("callout quick-wins", html);
        Assert.DoesNotContain("<h3>Security Advisories</h3>", html);
        Assert.DoesNotContain("<h3>Breaking Changes</h3>", html);
        Assert.DoesNotContain("<h3>Usage Locations</h3>", html);
        Assert.Contains("Serilog", html);

        var json = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Json).Content);
        var parsed = JsonSerializer.Deserialize<AnalysisResponse>(json, JsonOptions);
        Assert.NotNull(parsed);
        Assert.Empty(parsed.Warnings);
        Assert.Empty(parsed.Packages[0].SecurityAdvisories);
        Assert.Empty(parsed.Packages[0].BreakingChanges);
        Assert.Empty(parsed.Packages[0].UsageLocations);
    }

    [Fact]
    public void Generate_WithPackageHealthSignals_IncludesHealthDetailsAndEscapesUntrustedContent()
    {
        var analysis = new AnalysisResponse(
            AnalysisId: "scan-health-001",
            GeneratedAtUtc: new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero),
            Ecosystem: Ecosystem.Npm,
            ProjectName: "HealthApp",
            TargetRuntime: "node >=20",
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
                TotalCvesFixedByUpgrades: 0),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:legacy-lib@1.0.0",
                    Name: "legacy-lib",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "1.0.0",
                    LatestVersion: "1.0.1",
                    LatestCompatibleVersion: "1.0.1",
                    SemVerJump: SemVerJump.Patch,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["HealthApp", "legacy-lib"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 20,
                    RiskFactors: ["Patch jump (+5)", "Direct runtime (+15)"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: [],
                    Health: new PackageHealth(
                        IsDeprecated: true,
                        DeprecationMessage: "Use <script>alert(1)</script> modern-lib",
                        AlternatePackage: "<b>modern-lib</b>",
                        PublishedAtUtc: new DateTimeOffset(2022, 1, 15, 0, 0, 0, TimeSpan.Zero),
                        IsStale: true,
                        IsArchived: true,
                        OpenSsfScore: 3.4,
                        OpenSsfScorecardUrl: "javascript:alert(2)"))
            ],
            Warnings:
            [
                new AnalysisWarning(
                    WarningCode.ScorecardUnavailable,
                    AnalysisStage.Changelogs,
                    "Scorecard temporarily unavailable.")
            ]);

        var md = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Markdown).Content);
        Assert.Contains("Package Health:", md);
        Assert.Contains("Deprecated", md);
        Assert.Contains("Archived on GitHub", md);
        Assert.Contains("Stale", md);
        Assert.Contains("OpenSSF Scorecard: 3.4/10", md);
        Assert.DoesNotContain("javascript:alert(2)", md);
        Assert.Contains("Last Published: 2022-01-15", md);
        Assert.Contains("SCORECARD_UNAVAILABLE", md);

        var html = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Html).Content);
        Assert.Contains("tag-deprecated", html);
        Assert.Contains("tag-archived", html);
        Assert.Contains("tag-stale", html);
        Assert.Contains("Scorecard 3.4/10", html);
        Assert.Contains("<h3>Package Health</h3>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.Contains("&lt;b&gt;modern-lib&lt;/b&gt;", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:alert(2)", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SCORECARD_UNAVAILABLE", html);

        var json = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Json).Content);
        using var doc = JsonDocument.Parse(json);
        var health = doc.RootElement.GetProperty("packages")[0].GetProperty("health");
        Assert.True(health.GetProperty("isDeprecated").GetBoolean());
        Assert.True(health.GetProperty("isArchived").GetBoolean());
        Assert.True(health.GetProperty("isStale").GetBoolean());
        Assert.Equal(3.4, health.GetProperty("openSsfScore").GetDouble());
    }

    [Theory]
    [InlineData(RiskLevel.Critical, new[] { "react-router" })]
    [InlineData(RiskLevel.High, new[] { "react-router", "axios" })]
    [InlineData(RiskLevel.Medium, new[] { "react-router", "axios", "date-fns" })]
    [InlineData(RiskLevel.Low, new[] { "react-router", "axios", "date-fns", "qs", "unpatched-pkg" })]
    [InlineData(null, new[] { "react-router", "axios", "date-fns", "qs", "unpatched-pkg" })]
    public void MinRiskLevel_FiltersPackagesAcrossAllFormats(RiskLevel? minRiskLevel, string[] expectedNames)
    {
        var analysis = CreateFullFixture();

        var json = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Json, minRiskLevel).Content);
        var parsed = JsonSerializer.Deserialize<AnalysisResponse>(json, JsonOptions)!;
        Assert.Equal(expectedNames.OrderBy(n => n), parsed.Packages.Select(p => p.Name).OrderBy(n => n));
        Assert.Equal(analysis.Summary.TotalPackages, parsed.Summary.TotalPackages);

        var md = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Markdown, minRiskLevel).Content);
        var html = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Html, minRiskLevel).Content);

        foreach (var pkg in analysis.Packages)
        {
            if (expectedNames.Contains(pkg.Name))
            {
                Assert.Contains(pkg.Name, md);
                Assert.Contains(pkg.Name, html);
            }
            else
            {
                Assert.DoesNotContain(pkg.Name, md);
                Assert.DoesNotContain(pkg.Name, html);
            }
        }
    }

    [Fact]
    public void QuickWins_ExcludesSemVerJumpNone_EvenWhenCvesArePresent()
    {
        var analysis = new AnalysisResponse(
            AnalysisId: "scan-qw-none",
            GeneratedAtUtc: new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            Ecosystem: Ecosystem.Npm,
            ProjectName: "QuickWinEdge",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(
                TotalPackages: 1,
                UpgradeablePackages: 0,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 0,
                    [RiskLevel.High] = 0,
                    [RiskLevel.Medium] = 0,
                    [RiskLevel.Low] = 1
                },
                TotalCvesFixedByUpgrades: 0),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:unpatched-lib@2.0.0",
                    Name: "unpatched-lib",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "2.0.0",
                    LatestVersion: "2.0.0",
                    LatestCompatibleVersion: "2.0.0",
                    SemVerJump: SemVerJump.None,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["QuickWinEdge", "unpatched-lib"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 0,
                    RiskFactors: ["Already on latest version"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory("GHSA-none-0001", AdvisorySeverity.Critical, "No upstream fix yet")
                    ],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings: []);

        var md = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Markdown).Content);
        Assert.DoesNotContain("## Quick Wins", md);

        var html = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Html).Content);
        Assert.DoesNotContain("callout quick-wins", html);
    }

    [Fact]
    public void GenerateHtml_EscapesUntrustedStrings_AndSanitizesUnsafeUrlSchemes()
    {
        const string xss = "<script>alert(1)</script>";
        const string imgXss = "<img src=x onerror=\"alert(2)\">";

        var analysis = new AnalysisResponse(
            AnalysisId: "scan-xss-001",
            GeneratedAtUtc: new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            Ecosystem: Ecosystem.Npm,
            ProjectName: $"evil-proj\" {xss}",
            TargetRuntime: $"node {xss}",
            Summary: new AnalysisSummary(
                TotalPackages: 1,
                UpgradeablePackages: 1,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 1,
                    [RiskLevel.High] = 0,
                    [RiskLevel.Medium] = 0,
                    [RiskLevel.Low] = 0
                },
                TotalCvesFixedByUpgrades: 1),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:evil-pkg@1.0.0",
                    Name: $"evil-pkg-{xss}",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "1.0.0",
                    LatestVersion: "2.0.0",
                    LatestCompatibleVersion: $"1.5.0-{xss}",
                    SemVerJump: SemVerJump.Major,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["app", $"chain-{xss}"],
                    RiskLevel: RiskLevel.Critical,
                    RiskScore: 80,
                    RiskFactors: [$"Factor {xss}"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory(
                            Id: $"CVE-2026-0001-{xss}",
                            Severity: AdvisorySeverity.High,
                            Summary: $"Advisory summary {xss} {imgXss}",
                            FixedInVersion: $"1.2.0-{xss}",
                            ReferenceUrl: "javascript:alert(1)")
                    ],
                    BreakingChanges:
                    [
                        new BreakingChangeItem(
                            Version: "2.0.0",
                            Title: $"Release title {xss}",
                            Description: $"Release notes {xss} {imgXss}",
                            MatchedSymbols: [$"Symbol.{xss}"],
                            SourceUrl: "data:text/html,<script>alert(3)</script>")
                    ],
                    UsageLocations:
                    [
                        new UsageLocation($"src/{xss}.ts", 7, $"const x = \"{xss}\";")
                    ],
                    RepositoryUrl: "javascript:alert('repo')",
                    ReleaseNotesUrl: "vbscript:msgbox(1)")
            ],
            Warnings:
            [
                new AnalysisWarning(
                    WarningCode.RegistryLookupFailed,
                    AnalysisStage.Registries,
                    $"Warning message {xss}",
                    PackageName: $"warn-pkg-{xss}")
            ]);

        var report = _generator.Generate(analysis, ReportFormat.Html);
        var html = Encoding.UTF8.GetString(report.Content);

        // No raw script tags, img tags, or dangerous URL schemes anywhere
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text/html", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vbscript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=", html, StringComparison.OrdinalIgnoreCase);

        // Escaped content IS present
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.Contains("&lt;img src=x onerror=&quot;alert(2)&quot;&gt;", html);

        // Filename is sanitized against header injection / path traversal / XSS
        Assert.DoesNotContain("<", report.FileName);
        Assert.DoesNotContain(">", report.FileName);
        Assert.DoesNotContain("\"", report.FileName);
        Assert.DoesNotContain("/", report.FileName);
        Assert.DoesNotContain("\\", report.FileName);
        Assert.DoesNotContain("\r", report.FileName);
        Assert.DoesNotContain("\n", report.FileName);

        // Markdown also strips unsafe URL schemes
        var md = Encoding.UTF8.GetString(_generator.Generate(analysis, ReportFormat.Markdown).Content);
        Assert.DoesNotContain("javascript:", md, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text/html", md, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vbscript:", md, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("markdown", "text/markdown", ".md")]
    [InlineData("html", "text/html", ".html")]
    [InlineData("json", "application/json", ".json")]
    public async Task ExportEndpoint_Returns200WithProperHeadersAndAttachment(
        string format,
        string expectedMediaType,
        string expectedExtension)
    {
        var analysis = CreateFullFixture() with { ProjectName = "../../evil\"name\r\napp" };
        var jobStore = _factory.Services.GetRequiredService<IAnalysisJobStore>();
        jobStore.CreateJob(analysis.AnalysisId);
        jobStore.Complete(analysis.AnalysisId, analysis);

        using var client = _factory.CreateClient();
        var payload = JsonSerializer.Serialize(new
        {
            analysisId = analysis.AnalysisId,
            format,
            minRiskLevel = "High"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/reports/export", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedMediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);

        var disposition = response.Content.Headers.ContentDisposition;
        Assert.NotNull(disposition);
        Assert.Equal("attachment", disposition.DispositionType);

        var fileName = disposition.FileName?.Trim('"') ?? string.Empty;
        Assert.EndsWith(expectedExtension, fileName);
        Assert.DoesNotContain("..", fileName);
        Assert.DoesNotContain("/", fileName);
        Assert.DoesNotContain("\\", fileName);
        Assert.DoesNotContain("\r", fileName);
        Assert.DoesNotContain("\n", fileName);

        var body = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(body));
        Assert.Contains("react-router", body);
        Assert.DoesNotContain("date-fns", body); // filtered out by minRiskLevel: High
    }

    [Fact]
    public async Task ExportEndpoint_Returns404ProblemDetails_ForUnknownAnalysisId()
    {
        using var client = _factory.CreateClient();
        using var content = new StringContent(
            """{"analysisId":"does-not-exist-999","format":"markdown"}""",
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync("/api/reports/export", content);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertProblemDetailsAsync(response);
    }

    [Fact]
    public async Task ExportEndpoint_Returns409ProblemDetails_ForIncompleteAndFailedJobs()
    {
        var jobStore = _factory.Services.GetRequiredService<IAnalysisJobStore>();
        var runningId = $"running-{Guid.NewGuid():N}";
        jobStore.CreateJob(runningId);

        var failedId = $"failed-{Guid.NewGuid():N}";
        jobStore.CreateJob(failedId);
        jobStore.Fail(failedId, "Simulated upstream failure.");

        using var client = _factory.CreateClient();

        using (var content = new StringContent(
                   JsonSerializer.Serialize(new { analysisId = runningId, format = "json" }),
                   Encoding.UTF8,
                   "application/json"))
        using (var response = await client.PostAsync("/api/reports/export", content))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            await AssertProblemDetailsAsync(response);
        }

        using (var content = new StringContent(
                   JsonSerializer.Serialize(new { analysisId = failedId, format = "html" }),
                   Encoding.UTF8,
                   "application/json"))
        using (var response = await client.PostAsync("/api/reports/export", content))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            await AssertProblemDetailsAsync(response);
        }
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"analysisId":"","format":"markdown"}""")]
    [InlineData("""{"analysisId":"   ","format":"html"}""")]
    [InlineData("""{"analysisId":"abc","format":"pdf"}""")]
    [InlineData("""{"analysisId":"abc","format":0}""")]
    [InlineData("""{"analysisId":"abc","format":99}""")]
    [InlineData("""{"analysisId":"abc","format":"json","minRiskLevel":"Severe"}""")]
    [InlineData("""{"analysisId":"abc","format":"json","minRiskLevel":1}""")]
    public async Task ExportEndpoint_Returns400ProblemDetails_ForInvalidRequests(string jsonBody)
    {
        using var client = _factory.CreateClient();
        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/reports/export", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertProblemDetailsAsync(response);
    }

    [Fact]
    public async Task ExportEndpoint_Returns400ProblemDetails_ForNonJsonContentType()
    {
        using var client = _factory.CreateClient();
        using var content = new StringContent("analysisId=abc&format=json", Encoding.UTF8, "application/x-www-form-urlencoded");

        using var response = await client.PostAsync("/api/reports/export", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertProblemDetailsAsync(response);
    }

    private static string ExtractMarkdownSection(string markdown, string startHeading, string nextPrefix)
    {
        var start = markdown.IndexOf(startHeading, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Section '{startHeading}' was not found in Markdown output.");
        var searchFrom = start + startHeading.Length;
        var next = markdown.IndexOf($"\n{nextPrefix}", searchFrom, StringComparison.Ordinal);
        return next >= 0 ? markdown[start..next] : markdown[start..];
    }

    private static async Task AssertProblemDetailsAsync(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("status", out _));
        Assert.True(doc.RootElement.TryGetProperty("title", out _));
    }

    private static AnalysisResponse CreateFullFixture() =>
        new(
            AnalysisId: $"scan-full-{Guid.NewGuid():N}"[..16],
            GeneratedAtUtc: new DateTimeOffset(2026, 2, 1, 10, 30, 0, TimeSpan.Zero),
            Ecosystem: Ecosystem.Npm,
            ProjectName: "sample-web-app",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(
                TotalPackages: 5,
                UpgradeablePackages: 4,
                RiskCounts: new Dictionary<RiskLevel, int>
                {
                    [RiskLevel.Critical] = 1,
                    [RiskLevel.High] = 1,
                    [RiskLevel.Medium] = 1,
                    [RiskLevel.Low] = 2
                },
                TotalCvesFixedByUpgrades: 3),
            Packages:
            [
                new PackageAnalysisResult(
                    Id: "npm:react-router@5.30.0",
                    Name: "react-router",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "5.30.0",
                    LatestVersion: "7.1.0",
                    LatestCompatibleVersion: "6.28.0",
                    SemVerJump: SemVerJump.Major,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["sample-web-app", "react-router"],
                    RiskLevel: RiskLevel.Critical,
                    RiskScore: 95,
                    RiskFactors:
                    [
                        "Major version jump (+45)",
                        "Multi-major jump >= 2 (+15)",
                        "Direct runtime dependency (+15)",
                        "Documented breaking changes (+20)"
                    ],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory(
                            "GHSA-crit-0001",
                            AdvisorySeverity.High,
                            "Open redirect vulnerability",
                            FixedInVersion: "6.28.0",
                            ReferenceUrl: "https://osv.dev/vulnerability/GHSA-crit-0001")
                    ],
                    BreakingChanges:
                    [
                        new BreakingChangeItem(
                            "6.0.0",
                            "Removed legacy Switch API",
                            "Replaced `Switch` and `Redirect` with `Routes` and `Navigate`.",
                            ["Switch", "Redirect"],
                            "https://github.com/remix-run/react-router/releases/tag/v6.0.0")
                    ],
                    UsageLocations:
                    [
                        new UsageLocation("src/App.tsx", 4, "import { Switch } from 'react-router';")
                    ],
                    RepositoryUrl: "https://github.com/remix-run/react-router",
                    ReleaseNotesUrl: "https://github.com/remix-run/react-router/releases"),

                new PackageAnalysisResult(
                    Id: "npm:axios@0.27.2",
                    Name: "axios",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "0.27.2",
                    LatestVersion: "1.7.9",
                    LatestCompatibleVersion: "1.7.9",
                    SemVerJump: SemVerJump.Major,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["sample-web-app", "axios"],
                    RiskLevel: RiskLevel.High,
                    RiskScore: 60,
                    RiskFactors: ["Major version jump (+45)", "Direct runtime dependency (+15)"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory(
                            "GHSA-high-0001",
                            AdvisorySeverity.High,
                            "SSRF via protocol-relative URL",
                            FixedInVersion: "1.7.4")
                    ],
                    BreakingChanges: [],
                    UsageLocations: []),

                new PackageAnalysisResult(
                    Id: "npm:date-fns@3.6.0",
                    Name: "date-fns",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "3.6.0",
                    LatestVersion: "3.9.0",
                    LatestCompatibleVersion: "3.9.0",
                    SemVerJump: SemVerJump.Minor,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["sample-web-app", "date-fns"],
                    RiskLevel: RiskLevel.Medium,
                    RiskScore: 30,
                    RiskFactors: ["Minor version jump (+15)", "Direct runtime dependency (+15)"],
                    SecurityAdvisories: [],
                    BreakingChanges: [],
                    UsageLocations: []),

                new PackageAnalysisResult(
                    Id: "npm:qs@6.11.0",
                    Name: "qs",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "6.11.0",
                    LatestVersion: "6.11.2",
                    LatestCompatibleVersion: "6.11.2",
                    SemVerJump: SemVerJump.Patch,
                    IsDirect: false,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: ["sample-web-app", "express", "qs"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 5,
                    RiskFactors: ["Patch version jump (+5)"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory(
                            "GHSA-quick-0001",
                            AdvisorySeverity.Medium,
                            "Prototype pollution in query parser",
                            FixedInVersion: "6.11.2")
                    ],
                    BreakingChanges: [],
                    UsageLocations: []),

                new PackageAnalysisResult(
                    Id: "npm:unpatched-pkg@1.0.0",
                    Name: "unpatched-pkg",
                    Ecosystem: Ecosystem.Npm,
                    CurrentVersion: "1.0.0",
                    LatestVersion: "1.0.0",
                    LatestCompatibleVersion: "1.0.0",
                    SemVerJump: SemVerJump.None,
                    IsDirect: false,
                    Scope: DependencyScope.Dev,
                    DependencyChain: ["sample-web-app", "unpatched-pkg"],
                    RiskLevel: RiskLevel.Low,
                    RiskScore: 0,
                    RiskFactors: ["Already on latest version"],
                    SecurityAdvisories:
                    [
                        new SecurityAdvisory(
                            "GHSA-none-9999",
                            AdvisorySeverity.Low,
                            "Unpatched upstream advisory")
                    ],
                    BreakingChanges: [],
                    UsageLocations: [])
            ],
            Warnings:
            [
                new AnalysisWarning(
                    WarningCode.GitHubRateLimited,
                    AnalysisStage.Changelogs,
                    "GitHub API rate limit reached.")
            ]);

    [Fact]
    public void Generate_MultiProjectReport_IncludesProjectsOverview_SupportsFilteringGroupingAndHtmlEncoding()
    {
        var baseFixture = CreateFullFixture();
        var projA = new ProjectAnalysisSummary(
            ManifestId: "m-api",
            ProjectName: "Api <script>alert(1)</script>",
            Ecosystem: Ecosystem.NuGet,
            PrimaryManifestFile: "backend/Api/Api.csproj",
            TargetRuntime: "net8.0",
            Summary: new AnalysisSummary(1, 1, new Dictionary<RiskLevel, int>
            {
                [RiskLevel.Critical] = 1,
                [RiskLevel.High] = 0,
                [RiskLevel.Medium] = 0,
                [RiskLevel.Low] = 0
            }, 0));
        var projB = new ProjectAnalysisSummary(
            ManifestId: "m-web",
            ProjectName: "frontend",
            Ecosystem: Ecosystem.Npm,
            PrimaryManifestFile: "frontend/package.json",
            TargetRuntime: "node >=20",
            Summary: new AnalysisSummary(1, 1, new Dictionary<RiskLevel, int>
            {
                [RiskLevel.Critical] = 0,
                [RiskLevel.High] = 0,
                [RiskLevel.Medium] = 1,
                [RiskLevel.Low] = 0
            }, 0));

        var multiAnalysis = baseFixture with
        {
            ProjectName = "monorepo (2 projects)",
            Projects = [projA, projB],
            Packages =
            [
                baseFixture.Packages[0] with
                {
                    Id = "m-api::nuget:newtonsoft.json@12.0.3",
                    Name = "Newtonsoft.Json",
                    Ecosystem = Ecosystem.NuGet,
                    ProjectName = projA.ProjectName,
                    ManifestId = projA.ManifestId,
                    ManifestFile = projA.PrimaryManifestFile
                },
                baseFixture.Packages[1] with
                {
                    Id = "m-web::npm:date-fns@3.6.0",
                    Name = "date-fns",
                    Ecosystem = Ecosystem.Npm,
                    ProjectName = projB.ProjectName,
                    ManifestId = projB.ManifestId,
                    ManifestFile = projB.PrimaryManifestFile
                }
            ]
        };

        var mdGrouped = Encoding.UTF8.GetString(
            _generator.Generate(multiAnalysis, ReportFormat.Markdown, groupByProject: true).Content);
        Assert.Contains("## Projects Overview", mdGrouped);
        Assert.Contains("## Project: Api <script>alert(1)</script>", mdGrouped);
        Assert.Contains("## Project: frontend", mdGrouped);

        var htmlGrouped = Encoding.UTF8.GetString(
            _generator.Generate(multiAnalysis, ReportFormat.Html, groupByProject: true).Content);
        Assert.Contains("Projects Overview (2)", htmlGrouped);
        Assert.DoesNotContain("<script>alert(1)</script>", htmlGrouped, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Api &lt;script&gt;alert(1)&lt;/script&gt;", htmlGrouped);

        var mdFiltered = Encoding.UTF8.GetString(
            _generator.Generate(multiAnalysis, ReportFormat.Markdown, projectManifestId: "m-web").Content);
        Assert.Contains("date-fns", mdFiltered);
        Assert.DoesNotContain("Newtonsoft.Json", mdFiltered);

        var jsonFiltered = Encoding.UTF8.GetString(
            _generator.Generate(multiAnalysis, ReportFormat.Json, projectManifestId: "m-web").Content);
        using var doc = JsonDocument.Parse(jsonFiltered);
        Assert.Equal(1, doc.RootElement.GetProperty("packages").GetArrayLength());
        Assert.Equal(1, doc.RootElement.GetProperty("projects").GetArrayLength());
    }

    [Fact]
    public void Generate_MultiPathAndParentRecommendations_RendersInMarkdownAndSafelyEncodesHtml()
    {
        const string xss = "<img src=x onerror=alert(1)>";
        var baseFixture = CreateFullFixture();
        var enriched = baseFixture with
        {
            Packages =
            [
                baseFixture.Packages[0] with
                {
                    IsDirect = false,
                    DependencyChain = ["app", "parent-a", "leaf"],
                    DependencyChains =
                    [
                        ["app", "parent-a", "leaf"],
                        ["app", $"parent-{xss}", "leaf"]
                    ],
                    TotalDependencyChainCount = 5,
                    ParentRecommendations =
                    [
                        new ParentUpgradeRecommendation(
                            ParentPackageId: "npm:parent-a@1.0.0",
                            ParentName: $"parent-a-{xss}",
                            ParentCurrentVersion: "1.0.0",
                            ParentLatestVersion: "2.0.0",
                            ParentLatestCompatibleVersion: "2.0.0",
                            ParentSemVerJump: SemVerJump.Major,
                            ParentRiskLevel: RiskLevel.Low,
                            ParentScope: DependencyScope.Runtime,
                            IsDirectChild: true,
                            ResolutionLikelihood: ParentResolutionLikelihood.BumpsVersion,
                            TargetDependencyRange: "^2.0.0",
                            Summary: $"Upgrading bumps leaf {xss}.",
                            Paths: [["app", "parent-a", "leaf"]])
                    ]
                }
            ]
        };

        var md = Encoding.UTF8.GetString(_generator.Generate(enriched, ReportFormat.Markdown).Content);
        Assert.Contains("Dependency Chains (showing 2 of 5)", md);
        Assert.Contains("Why Is This Installed? (Direct Parents):", md);
        Assert.Contains("Likely bumps version", md);

        var html = Encoding.UTF8.GetString(_generator.Generate(enriched, ReportFormat.Html).Content);
        Assert.Contains("Why Is This Installed?", html);
        Assert.Contains("Showing 2 of 5 unique dependency paths.", html);
        Assert.Contains("Likely bumps version", html);
        Assert.DoesNotContain(xss, html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html);
    }
}
