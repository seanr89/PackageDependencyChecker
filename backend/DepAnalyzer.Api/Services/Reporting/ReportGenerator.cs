using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Reporting;

public sealed class ReportGenerator : IReportGenerator
{
    private const string MarkdownContentType = "text/markdown; charset=utf-8";
    private const string HtmlContentType = "text/html; charset=utf-8";
    private const string JsonContentType = "application/json; charset=utf-8";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        WriteIndented = true
    };

    private static readonly RiskLevel[] OrderedRiskLevels =
    [
        RiskLevel.Critical,
        RiskLevel.High,
        RiskLevel.Medium,
        RiskLevel.Low
    ];

    public GeneratedReport Generate(
        AnalysisResponse analysis,
        ReportFormat format,
        RiskLevel? minRiskLevel = null,
        string? projectManifestId = null,
        bool groupByProject = false)
    {
        ArgumentNullException.ThrowIfNull(analysis);

        var normalizedProjectId = string.IsNullOrWhiteSpace(projectManifestId)
            ? null
            : projectManifestId.Trim();
        var selectedProject = normalizedProjectId is not null
            ? analysis.Projects?.FirstOrDefault(p =>
                string.Equals(p.ManifestId, normalizedProjectId, StringComparison.Ordinal))
            : null;
        var filteredPackages = FilterPackages(analysis.Packages, minRiskLevel, normalizedProjectId);

        return format switch
        {
            ReportFormat.Markdown => new GeneratedReport(
                Encoding.UTF8.GetBytes(BuildMarkdown(analysis, filteredPackages, minRiskLevel, selectedProject, groupByProject)),
                MarkdownContentType,
                BuildSafeFileName(analysis, ".md")),

            ReportFormat.Html => new GeneratedReport(
                Encoding.UTF8.GetBytes(BuildHtml(analysis, filteredPackages, minRiskLevel, selectedProject, groupByProject)),
                HtmlContentType,
                BuildSafeFileName(analysis, ".html")),

            ReportFormat.Json => new GeneratedReport(
                JsonSerializer.SerializeToUtf8Bytes(
                    analysis with
                    {
                        Packages = filteredPackages,
                        Projects = normalizedProjectId is not null && analysis.Projects is not null
                            ? analysis.Projects
                                .Where(p => string.Equals(p.ManifestId, normalizedProjectId, StringComparison.Ordinal))
                                .ToList()
                            : analysis.Projects
                    },
                    JsonOptions),
                JsonContentType,
                BuildSafeFileName(analysis, ".json")),

            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported report format.")
        };
    }

    private static IReadOnlyList<PackageAnalysisResult> FilterPackages(
        IReadOnlyList<PackageAnalysisResult> packages,
        RiskLevel? minRiskLevel,
        string? projectManifestId)
    {
        IEnumerable<PackageAnalysisResult> query = packages;

        if (!string.IsNullOrWhiteSpace(projectManifestId))
        {
            query = query.Where(p =>
                string.Equals(p.ManifestId, projectManifestId, StringComparison.Ordinal));
        }

        if (minRiskLevel is not null)
        {
            var minRank = GetRiskRank(minRiskLevel.Value);
            query = query.Where(p => GetRiskRank(p.RiskLevel) >= minRank);
        }

        return query.ToArray();
    }

    private static int GetRiskRank(RiskLevel riskLevel) => riskLevel switch
    {
        RiskLevel.Critical => 3,
        RiskLevel.High => 2,
        RiskLevel.Medium => 1,
        RiskLevel.Low => 0,
        _ => -1
    };

    private static bool IsQuickWin(PackageAnalysisResult package) =>
        package.SecurityAdvisories.Count > 0 &&
        package.RiskLevel == RiskLevel.Low &&
        package.SemVerJump != SemVerJump.None;

    private static bool WasUsageScanRun(AnalysisResponse analysis) =>
        !string.IsNullOrWhiteSpace(analysis.RepoPath) &&
        !analysis.Warnings.Any(w => w.Code == WarningCode.UsageScanSkipped);

    private static bool IsUsageScanEligible(PackageAnalysisResult pkg) =>
        pkg.IsDirect &&
        pkg.Ecosystem is Ecosystem.Npm or Ecosystem.NuGet &&
        (pkg.SemVerJump == SemVerJump.Major ||
         pkg.BreakingChanges.Count > 0 ||
         pkg.SecurityAdvisories.Count > 0);

    private static int GetUsageFileCount(PackageAnalysisResult pkg) =>
        pkg.UsageLocations.Count == 0
            ? 0
            : pkg.UsageLocations
                .Select(l => l.FilePath)
                .Distinct(StringComparer.Ordinal)
                .Count();

    private static string FormatUsageSummaryText(PackageAnalysisResult pkg, bool usageScanRan)
    {
        if (pkg.UsageLocations.Count > 0)
        {
            var fileCount = GetUsageFileCount(pkg);
            return $"Imported in repo ({fileCount} {(fileCount == 1 ? "file" : "files")})";
        }

        if (usageScanRan && IsUsageScanEligible(pkg))
        {
            return "No direct imports found";
        }

        return "—";
    }

    private static bool HasNotableHealthSignals(PackageHealth? health) =>
        health is not null &&
        (health.IsDeprecated ||
         health.IsArchived == true ||
         health.IsStale ||
         health.OpenSsfScore.HasValue ||
         health.PublishedAtUtc.HasValue);

    private static int CountKnownExploitedAdvisories(IReadOnlyList<PackageAnalysisResult> packages) =>
        packages
            .SelectMany(p => p.SecurityAdvisories)
            .Where(a => a.IsKnownExploited == true)
            .Select(a => a.Id)
            .Distinct(StringComparer.Ordinal)
            .Count();

    private static double? GetMaxEpssScore(PackageAnalysisResult package)
    {
        double? max = null;
        foreach (var adv in package.SecurityAdvisories)
        {
            if (adv.EpssScore.HasValue && (!max.HasValue || adv.EpssScore.Value > max.Value))
            {
                max = adv.EpssScore.Value;
            }
        }
        return max;
    }

    private static string FormatEpssPercent(double score) =>
        score > 0.0 && score < 0.001
            ? "<0.1%"
            : $"{(score * 100.0).ToString("0.0", CultureInfo.InvariantCulture)}%";

    private static string FormatEpssPercentile(double percentile) =>
        $"{(percentile * 100.0).ToString("0.0", CultureInfo.InvariantCulture)}%";

    private static int GetRiskCount(AnalysisSummary summary, RiskLevel riskLevel) =>
        summary.RiskCounts.TryGetValue(riskLevel, out var count) ? count : 0;

    private static IOrderedEnumerable<PackageAnalysisResult> SortPackages(IEnumerable<PackageAnalysisResult> packages) =>
        packages
            .OrderByDescending(p => p.RiskScore)
            .ThenByDescending(p => p.IsDirect)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.CurrentVersion, StringComparer.OrdinalIgnoreCase);

    private static string BuildSafeFileName(AnalysisResponse analysis, string extension)
    {
        var projectSlug = SanitizeSlug(analysis.ProjectName, maxLength: 48, fallback: "report");
        var idSlug = SanitizeSlug(analysis.AnalysisId, maxLength: 16, fallback: "export");
        return $"dependency-report-{projectSlug}-{idSlug}{extension}";
    }

    private static string SanitizeSlug(string? value, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        var previousWasDash = false;

        foreach (var ch in value)
        {
            if (sb.Length >= maxLength)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                previousWasDash = false;
            }
            else if (ch is '-' or '_' or '.' or ' ')
            {
                if (sb.Length > 0 && !previousWasDash)
                {
                    sb.Append('-');
                    previousWasDash = true;
                }
            }
        }

        var result = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(result) ? fallback : result;
    }

    private static string? GetSafeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(uri.Host) ? null : uri.AbsoluteUri;
    }

    private static string FormatLikelihoodLabel(ParentResolutionLikelihood likelihood) => likelihood switch
    {
        ParentResolutionLikelihood.Eliminates => "Likely eliminates",
        ParentResolutionLikelihood.BumpsVersion => "Likely bumps version",
        ParentResolutionLikelihood.Unlikely => "Override likely needed",
        _ => "May resolve"
    };

    private static string FormatEcosystemLabel(Ecosystem ecosystem) => ecosystem switch
    {
        Ecosystem.Npm => "npm",
        Ecosystem.NuGet => "NuGet",
        Ecosystem.Docker => "Docker",
        _ => ecosystem.ToString()
    };

    private static string BuildMarkdown(
        AnalysisResponse analysis,
        IReadOnlyList<PackageAnalysisResult> filteredPackages,
        RiskLevel? minRiskLevel,
        ProjectAnalysisSummary? selectedProject,
        bool groupByProject)
    {
        var sb = new StringBuilder();
        var ecosystemLabel = analysis.Projects is { Count: > 1 }
            ? string.Join(", ", analysis.Projects.Select(p => FormatEcosystemLabel(p.Ecosystem)).Distinct(StringComparer.Ordinal))
            : FormatEcosystemLabel(analysis.Ecosystem);

        sb.Append("# Dependency Upgrade Risk Report — ");
        sb.AppendLine(MdInline(analysis.ProjectName));
        sb.AppendLine();

        sb.Append($"- **Ecosystem:** {ecosystemLabel}");
        sb.Append($"  \n- **Analysis ID:** `{MdCode(analysis.AnalysisId)}`");
        sb.Append($"  \n- **Generated At (UTC):** {analysis.GeneratedAtUtc:yyyy-MM-dd HH:mm:ss 'UTC'}");
        if (!string.IsNullOrWhiteSpace(analysis.TargetRuntime))
        {
            sb.Append($"  \n- **Target Runtime:** `{MdCode(analysis.TargetRuntime)}`");
        }
        if (selectedProject is not null)
        {
            sb.Append($"  \n- **Project Filter:** `{MdCode(selectedProject.ProjectName)}` (`{MdCode(selectedProject.PrimaryManifestFile)}`)");
        }
        if (minRiskLevel is not null)
        {
            sb.Append($"  \n- **Filter:** `{minRiskLevel.Value}` and above ({filteredPackages.Count} of {analysis.Packages.Count} packages shown)");
        }
        sb.AppendLine();
        sb.AppendLine();

        // Executive Summary Table
        sb.AppendLine("## Executive Summary");
        sb.AppendLine();
        sb.AppendLine("| Metric | Count |");
        sb.AppendLine("| :--- | ---: |");
        sb.AppendLine($"| Total Packages | {analysis.Summary.TotalPackages} |");
        sb.AppendLine($"| Upgradeable Packages | {analysis.Summary.UpgradeablePackages} |");
        sb.AppendLine($"| Critical Risk | {GetRiskCount(analysis.Summary, RiskLevel.Critical)} |");
        sb.AppendLine($"| High Risk | {GetRiskCount(analysis.Summary, RiskLevel.High)} |");
        sb.AppendLine($"| Medium Risk | {GetRiskCount(analysis.Summary, RiskLevel.Medium)} |");
        sb.AppendLine($"| Low Risk | {GetRiskCount(analysis.Summary, RiskLevel.Low)} |");
        var kevCount = CountKnownExploitedAdvisories(analysis.Packages);
        sb.AppendLine($"| CVEs Fixed by Upgrades | {analysis.Summary.TotalCvesFixedByUpgrades} |");
        sb.AppendLine($"| Known Exploited (CISA KEV) | {kevCount} |");
        sb.AppendLine();

        // Projects Overview Table (multi-project scans)
        if (analysis.Projects is { Count: > 1 })
        {
            sb.AppendLine("## Projects Overview");
            sb.AppendLine();
            sb.AppendLine("| Project | Ecosystem | Manifest | Packages | Upgradeable | Critical | High | Medium | Low | CVEs Fixed |");
            sb.AppendLine("| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var proj in analysis.Projects)
            {
                sb.AppendLine(
                    $"| **{MdTableCell(proj.ProjectName)}** | {FormatEcosystemLabel(proj.Ecosystem)} | `{MdTableCell(proj.PrimaryManifestFile)}` | {proj.Summary.TotalPackages} | {proj.Summary.UpgradeablePackages} | {GetRiskCount(proj.Summary, RiskLevel.Critical)} | {GetRiskCount(proj.Summary, RiskLevel.High)} | {GetRiskCount(proj.Summary, RiskLevel.Medium)} | {GetRiskCount(proj.Summary, RiskLevel.Low)} | {proj.Summary.TotalCvesFixedByUpgrades} |");
            }
            sb.AppendLine();
        }

        // Quick Wins
        var usageScanRan = WasUsageScanRun(analysis);
        var quickWins = SortPackages(filteredPackages.Where(IsQuickWin)).ToArray();
        if (quickWins.Length > 0)
        {
            var showQuickWinUsage = usageScanRan || quickWins.Any(p => p.UsageLocations.Count > 0);
            sb.AppendLine("## Quick Wins");
            sb.AppendLine();
            sb.AppendLine("Low-risk, upgradeable packages with known security advisories:");
            sb.AppendLine();
            if (showQuickWinUsage)
            {
                sb.AppendLine("| Package | Upgrade | Compatible Target | Security Advisories | Code Usage |");
                sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
            }
            else
            {
                sb.AppendLine("| Package | Upgrade | Compatible Target | Security Advisories |");
                sb.AppendLine("| :--- | :--- | :--- | :--- |");
            }
            foreach (var pkg in quickWins)
            {
                var compatible = !string.IsNullOrWhiteSpace(pkg.LatestCompatibleVersion) &&
                                 !string.Equals(pkg.LatestCompatibleVersion, pkg.LatestVersion, StringComparison.OrdinalIgnoreCase)
                    ? $"`{MdCode(pkg.LatestCompatibleVersion)}`"
                    : "Same as latest";
                var advisories = string.Join(", ", pkg.SecurityAdvisories.Select(a =>
                {
                    var extras = new List<string> { a.Severity.ToString() };
                    if (a.IsKnownExploited == true)
                    {
                        extras.Add("CISA KEV");
                    }
                    if (a.EpssScore.HasValue)
                    {
                        extras.Add($"EPSS {FormatEpssPercent(a.EpssScore.Value)}");
                    }
                    if (!string.IsNullOrWhiteSpace(a.FixedInVersion))
                    {
                        extras.Add($"fix: {MdTableCell(a.FixedInVersion)}");
                    }
                    return $"{MdTableCell(a.Id)} ({string.Join(", ", extras)})";
                }));
                if (showQuickWinUsage)
                {
                    var usageText = MdTableCell(FormatUsageSummaryText(pkg, usageScanRan));
                    sb.AppendLine($"| `{MdTableCell(pkg.Name)}` | `{MdTableCell(pkg.CurrentVersion)}` → `{MdTableCell(pkg.LatestVersion)}` | {compatible} | {advisories} | {usageText} |");
                }
                else
                {
                    sb.AppendLine($"| `{MdTableCell(pkg.Name)}` | `{MdTableCell(pkg.CurrentVersion)}` → `{MdTableCell(pkg.LatestVersion)}` | {compatible} | {advisories} |");
                }
            }
            sb.AppendLine();
        }

        // Warnings
        if (analysis.Warnings.Count > 0)
        {
            sb.AppendLine("## Warnings");
            sb.AppendLine();
            foreach (var warning in analysis.Warnings)
            {
                var pkgSuffix = string.IsNullOrWhiteSpace(warning.PackageName)
                    ? string.Empty
                    : $" (`{MdCode(warning.PackageName)}`)";
                sb.AppendLine($"- **`{FormatWarningCode(warning.Code)}`** ({warning.Stage.ToString().ToLowerInvariant()}){pkgSuffix}: {MdInline(warning.Message)}");
            }
            sb.AppendLine();
        }

        // Grouped Packages
        if (filteredPackages.Count == 0)
        {
            sb.AppendLine("## Packages");
            sb.AppendLine();
            sb.AppendLine("No packages match the selected filter.");
            sb.AppendLine();
            return sb.ToString();
        }

        if (groupByProject && analysis.Projects is { Count: > 1 })
        {
            foreach (var proj in analysis.Projects)
            {
                var projPackages = SortPackages(filteredPackages.Where(p =>
                    string.Equals(p.ManifestId, proj.ManifestId, StringComparison.Ordinal))).ToArray();
                if (projPackages.Length == 0)
                {
                    continue;
                }

                sb.AppendLine($"## Project: {MdInline(proj.ProjectName)} ({FormatEcosystemLabel(proj.Ecosystem)} · `{MdCode(proj.PrimaryManifestFile)}` · {projPackages.Length})");
                sb.AppendLine();

                foreach (var pkg in projPackages)
                {
                    AppendMarkdownPackage(sb, pkg, usageScanRan);
                }
            }

            return sb.ToString();
        }

        foreach (var level in OrderedRiskLevels)
        {
            var group = SortPackages(filteredPackages.Where(p => p.RiskLevel == level)).ToArray();
            if (group.Length == 0)
            {
                continue;
            }

            sb.AppendLine($"## {level} Risk Upgrades ({group.Length})");
            sb.AppendLine();

            foreach (var pkg in group)
            {
                AppendMarkdownPackage(sb, pkg, usageScanRan);
            }
        }

        return sb.ToString();
    }

    private static void AppendMarkdownPackage(StringBuilder sb, PackageAnalysisResult pkg, bool usageScanRan)
    {
        var versionText = pkg.SemVerJump == SemVerJump.None
            ? $"`{MdCode(pkg.CurrentVersion)}` (up to date)"
            : $"`{MdCode(pkg.CurrentVersion)}` → `{MdCode(pkg.LatestVersion)}`";

        sb.AppendLine($"### {MdInline(pkg.Name)} — {versionText}");
        sb.AppendLine();

        var dependencyKind = pkg.IsDirect ? "Direct" : "Transitive";
        if (!string.IsNullOrWhiteSpace(pkg.ProjectName))
        {
            var manifestNote = !string.IsNullOrWhiteSpace(pkg.ManifestFile)
                ? $" (`{MdCode(pkg.ManifestFile)}`)"
                : string.Empty;
            sb.AppendLine($"- **Project:** {MdInline(pkg.ProjectName)}{manifestNote}");
        }
        sb.AppendLine($"- **Risk:** {pkg.RiskLevel} (score `{pkg.RiskScore}`/100)");
        sb.AppendLine($"- **SemVer Jump:** {pkg.SemVerJump}");
        sb.AppendLine($"- **Dependency:** {dependencyKind} (`{pkg.Scope.ToString().ToLowerInvariant()}`)");

        if (!string.IsNullOrWhiteSpace(pkg.LatestCompatibleVersion) &&
            !string.Equals(pkg.LatestCompatibleVersion, pkg.LatestVersion, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"- **Latest Compatible Version:** `{MdCode(pkg.LatestCompatibleVersion)}`");
        }

        if (pkg.DependencyChains is { Count: > 1 })
        {
            var totalCount = pkg.TotalDependencyChainCount ?? pkg.DependencyChains.Count;
            var countSuffix = totalCount > pkg.DependencyChains.Count
                ? $" (showing {pkg.DependencyChains.Count} of {totalCount})"
                : $" ({pkg.DependencyChains.Count})";
            sb.AppendLine($"- **Dependency Chains{countSuffix}:**");
            foreach (var chain in pkg.DependencyChains)
            {
                sb.AppendLine($"  - {string.Join(" → ", chain.Select(c => $"`{MdCode(c)}`"))}");
            }
        }
        else if (pkg.DependencyChain.Count > 0)
        {
            sb.AppendLine($"- **Dependency Chain:** {string.Join(" → ", pkg.DependencyChain.Select(c => $"`{MdCode(c)}`"))}");
        }

        var repoUrl = GetSafeHttpUrl(pkg.RepositoryUrl);
        var releaseNotesUrl = GetSafeHttpUrl(pkg.ReleaseNotesUrl);
        if (repoUrl is not null || releaseNotesUrl is not null)
        {
            var links = new List<string>(2);
            if (repoUrl is not null)
            {
                links.Add($"[Repository]({repoUrl})");
            }
            if (releaseNotesUrl is not null)
            {
                links.Add($"[Release Notes]({releaseNotesUrl})");
            }
            sb.AppendLine($"- **Links:** {string.Join(" · ", links)}");
        }

        if (HasNotableHealthSignals(pkg.Health))
        {
            var health = pkg.Health!;
            var healthParts = new List<string>();
            if (health.IsDeprecated)
            {
                healthParts.Add("Deprecated");
            }
            if (health.IsArchived == true)
            {
                healthParts.Add("Archived on GitHub");
            }
            if (health.IsStale)
            {
                healthParts.Add("Stale");
            }
            if (health.OpenSsfScore.HasValue)
            {
                var safeScorecardUrl = GetSafeHttpUrl(health.OpenSsfScorecardUrl);
                var scoreLabel = $"{health.OpenSsfScore.Value:0.0}/10";
                healthParts.Add(safeScorecardUrl is not null
                    ? $"OpenSSF Scorecard: [{scoreLabel}]({safeScorecardUrl})"
                    : $"OpenSSF Scorecard: {scoreLabel}");
            }
            if (health.PublishedAtUtc.HasValue)
            {
                healthParts.Add($"Last Published: {health.PublishedAtUtc.Value:yyyy-MM-dd}");
            }

            if (healthParts.Count > 0)
            {
                sb.AppendLine($"- **Package Health:** {string.Join(" · ", healthParts)}");
            }

            if (health.IsDeprecated)
            {
                var notice = MdInline(health.DeprecationMessage ?? "This package is deprecated.");
                var replacement = !string.IsNullOrWhiteSpace(health.AlternatePackage)
                    ? $" (Suggested replacement: `{MdCode(health.AlternatePackage)}`)"
                    : string.Empty;
                sb.AppendLine($"- **Deprecation Notice:** {notice}{replacement}");
            }
        }

        if (pkg.ParentRecommendations is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("**Why Is This Installed? (Direct Parents):**");
            foreach (var rec in pkg.ParentRecommendations)
            {
                var targetVersion = !string.IsNullOrWhiteSpace(rec.ParentLatestCompatibleVersion)
                    ? rec.ParentLatestCompatibleVersion
                    : rec.ParentLatestVersion;
                var versionJump = rec.ParentSemVerJump == SemVerJump.None
                    ? $"`{MdCode(rec.ParentCurrentVersion)}` (up to date)"
                    : $"`{MdCode(rec.ParentCurrentVersion)}` → `{MdCode(targetVersion)}`";
                var likelihoodLabel = FormatLikelihoodLabel(rec.ResolutionLikelihood);
                var rangeNote = !string.IsNullOrWhiteSpace(rec.TargetDependencyRange)
                    ? $" · range: `{MdCode(rec.TargetDependencyRange)}`"
                    : string.Empty;
                sb.AppendLine($"- **`{MdCode(rec.ParentName)}`** ({versionJump}, {likelihoodLabel}{rangeNote}): {MdInline(rec.Summary)}");
            }
        }

        if (pkg.RiskFactors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("**Risk Factors:**");
            foreach (var factor in pkg.RiskFactors)
            {
                sb.AppendLine($"- {MdInline(factor)}");
            }
        }

        if (pkg.SecurityAdvisories.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("**Security Advisories:**");
            foreach (var adv in pkg.SecurityAdvisories)
            {
                var safeRef = GetSafeHttpUrl(adv.ReferenceUrl);
                var idLabel = safeRef is not null ? $"[{MdInline(adv.Id)}]({safeRef})" : $"`{MdCode(adv.Id)}`";
                var fixedText = string.IsNullOrWhiteSpace(adv.FixedInVersion)
                    ? string.Empty
                    : $" (fixed in `{MdCode(adv.FixedInVersion)}`)";
                var kevText = adv.IsKnownExploited == true
                    ? string.IsNullOrWhiteSpace(adv.KevDateAdded)
                        ? " **[CISA KEV]**"
                        : $" **[CISA KEV, added {MdInline(adv.KevDateAdded)}]**"
                    : string.Empty;
                var epssText = adv.EpssScore.HasValue
                    ? adv.EpssPercentile.HasValue
                        ? $" · EPSS: {FormatEpssPercent(adv.EpssScore.Value)} ({FormatEpssPercentile(adv.EpssPercentile.Value)} pct)"
                        : $" · EPSS: {FormatEpssPercent(adv.EpssScore.Value)}"
                    : string.Empty;
                sb.AppendLine($"- **{adv.Severity}** {idLabel}{kevText}: {MdInline(adv.Summary)}{fixedText}{epssText}");
            }
        }

        if (pkg.BreakingChanges.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("**Breaking Changes:**");
            foreach (var bc in pkg.BreakingChanges)
            {
                var safeSource = GetSafeHttpUrl(bc.SourceUrl);
                var titleText = safeSource is not null
                    ? $"[{MdInline(bc.Title)}]({safeSource})"
                    : $"**{MdInline(bc.Title)}**";
                sb.AppendLine($"- `{MdCode(bc.Version)}` — {titleText}: {MdInline(bc.Description)}");
                if (bc.MatchedSymbols.Count > 0)
                {
                    var symbols = string.Join(", ", bc.MatchedSymbols.Select(s => $"`{MdCode(s)}`"));
                    sb.AppendLine($"  - Matched symbols: {symbols}");
                }
            }
        }

        if (pkg.UsageLocations.Count > 0)
        {
            var fileCount = GetUsageFileCount(pkg);
            sb.AppendLine();
            sb.AppendLine($"- **Codebase Usage:** Imported in repo ({fileCount} {(fileCount == 1 ? "file" : "files")}, {pkg.UsageLocations.Count} {(pkg.UsageLocations.Count == 1 ? "match" : "matches")})");
            sb.AppendLine();
            sb.AppendLine("**Usage Locations:**");
            foreach (var loc in pkg.UsageLocations)
            {
                sb.AppendLine($"- `{MdCode(loc.FilePath)}:{loc.LineNumber}`");
                var fence = GetSafeCodeFence(loc.Snippet);
                sb.AppendLine($"  {fence}");
                sb.AppendLine($"  {loc.Snippet}");
                sb.AppendLine($"  {fence}");
            }
        }
        else if (usageScanRan && IsUsageScanEligible(pkg))
        {
            sb.AppendLine();
            sb.AppendLine("- **Codebase Usage:** No direct imports found *(caveat: transitive dependencies, indirect calls, dynamic imports, or reflection may still invoke this package)*");
        }

        sb.AppendLine();
    }

    private static string MdInline(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();
    }

    private static string MdCode(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return MdInline(value).Replace('`', '\'');
    }

    private static string MdTableCell(string? value) =>
        MdCode(value).Replace("|", "\\|", StringComparison.Ordinal);

    private static string GetSafeCodeFence(string? snippet)
    {
        var maxRun = 0;
        if (!string.IsNullOrEmpty(snippet))
        {
            var currentRun = 0;
            foreach (var ch in snippet)
            {
                if (ch == '`')
                {
                    currentRun++;
                    if (currentRun > maxRun)
                    {
                        maxRun = currentRun;
                    }
                }
                else
                {
                    currentRun = 0;
                }
            }
        }

        return new string('`', Math.Max(3, maxRun + 1));
    }

    private static string BuildHtml(
        AnalysisResponse analysis,
        IReadOnlyList<PackageAnalysisResult> filteredPackages,
        RiskLevel? minRiskLevel,
        ProjectAnalysisSummary? selectedProject,
        bool groupByProject)
    {
        var sb = new StringBuilder();
        var ecosystemLabel = analysis.Projects is { Count: > 1 }
            ? string.Join(" / ", analysis.Projects.Select(p => FormatEcosystemLabel(p.Ecosystem)).Distinct(StringComparer.Ordinal))
            : FormatEcosystemLabel(analysis.Ecosystem);
        var usageScanRan = WasUsageScanRun(analysis);
        var quickWins = SortPackages(filteredPackages.Where(IsQuickWin)).ToArray();

        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\">");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine($"  <title>Dependency Upgrade Risk Report — {H(analysis.ProjectName)}</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine(HtmlStyles);
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <main class=\"container\">");

        // Header
        sb.AppendLine("    <header class=\"report-header\">");
        sb.AppendLine($"      <div class=\"eyebrow\">{H(ecosystemLabel)} Dependency Report</div>");
        sb.AppendLine($"      <h1>{H(analysis.ProjectName)}</h1>");
        sb.AppendLine("      <div class=\"meta-row\">");
        sb.AppendLine($"        <span><strong>Analysis ID:</strong> <code>{H(analysis.AnalysisId)}</code></span>");
        sb.AppendLine($"        <span><strong>Generated:</strong> {H(analysis.GeneratedAtUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"))}</span>");
        if (!string.IsNullOrWhiteSpace(analysis.TargetRuntime))
        {
            sb.AppendLine($"        <span><strong>Target Runtime:</strong> <code>{H(analysis.TargetRuntime)}</code></span>");
        }
        if (selectedProject is not null)
        {
            sb.AppendLine($"        <span class=\"filter-pill\">Project: {H(selectedProject.ProjectName)}</span>");
        }
        if (minRiskLevel is not null)
        {
            sb.AppendLine($"        <span class=\"filter-pill\">Filter: {H(minRiskLevel.Value.ToString())}+ ({filteredPackages.Count} of {analysis.Packages.Count})</span>");
        }
        sb.AppendLine("      </div>");
        sb.AppendLine("    </header>");

        // KPI Summary Cards
        sb.AppendLine("    <section class=\"kpi-grid\" aria-label=\"Executive Summary\">");
        AppendKpiCard(sb, "Total Packages", analysis.Summary.TotalPackages.ToString(), "neutral");
        AppendKpiCard(sb, "Upgradeable", analysis.Summary.UpgradeablePackages.ToString(), "neutral");
        AppendKpiCard(sb, "Critical Risk", GetRiskCount(analysis.Summary, RiskLevel.Critical).ToString(), "critical");
        AppendKpiCard(sb, "High Risk", GetRiskCount(analysis.Summary, RiskLevel.High).ToString(), "high");
        AppendKpiCard(sb, "Medium Risk", GetRiskCount(analysis.Summary, RiskLevel.Medium).ToString(), "medium");
        AppendKpiCard(sb, "Low Risk", GetRiskCount(analysis.Summary, RiskLevel.Low).ToString(), "low");
        var kevCount = CountKnownExploitedAdvisories(analysis.Packages);
        AppendKpiCard(sb, "CVEs Fixed", analysis.Summary.TotalCvesFixedByUpgrades.ToString(), "accent");
        AppendKpiCard(sb, "Known Exploited (KEV)", kevCount.ToString(), kevCount > 0 ? "critical" : "neutral");
        sb.AppendLine("    </section>");

        // Projects Overview (multi-project scans)
        if (analysis.Projects is { Count: > 1 })
        {
            sb.AppendLine("    <section class=\"callout\" aria-label=\"Projects Overview\">");
            sb.AppendLine($"      <h2>Projects Overview ({analysis.Projects.Count})</h2>");
            sb.AppendLine("      <div style=\"overflow-x:auto;\">");
            sb.AppendLine("        <table style=\"width:100%;border-collapse:collapse;font-size:13px;margin-top:8px;\">");
            sb.AppendLine("          <thead><tr style=\"text-align:left;border-bottom:1px solid #cbd5e1;\"><th style=\"padding:6px 8px;\">Project</th><th style=\"padding:6px 8px;\">Ecosystem</th><th style=\"padding:6px 8px;\">Manifest</th><th style=\"padding:6px 8px;text-align:right;\">Packages</th><th style=\"padding:6px 8px;text-align:right;\">Upgradeable</th><th style=\"padding:6px 8px;text-align:right;\">Critical/High</th><th style=\"padding:6px 8px;text-align:right;\">CVEs Fixed</th></tr></thead>");
            sb.AppendLine("          <tbody>");
            foreach (var proj in analysis.Projects)
            {
                var critHigh = GetRiskCount(proj.Summary, RiskLevel.Critical) + GetRiskCount(proj.Summary, RiskLevel.High);
                sb.AppendLine($"            <tr style=\"border-bottom:1px solid #e2e8f0;\"><td style=\"padding:6px 8px;\"><strong>{H(proj.ProjectName)}</strong></td><td style=\"padding:6px 8px;\">{H(FormatEcosystemLabel(proj.Ecosystem))}</td><td style=\"padding:6px 8px;\"><code>{H(proj.PrimaryManifestFile)}</code></td><td style=\"padding:6px 8px;text-align:right;\">{proj.Summary.TotalPackages}</td><td style=\"padding:6px 8px;text-align:right;\">{proj.Summary.UpgradeablePackages}</td><td style=\"padding:6px 8px;text-align:right;\">{critHigh}</td><td style=\"padding:6px 8px;text-align:right;\">{proj.Summary.TotalCvesFixedByUpgrades}</td></tr>");
            }
            sb.AppendLine("          </tbody>");
            sb.AppendLine("        </table>");
            sb.AppendLine("      </div>");
            sb.AppendLine("    </section>");
        }

        // Quick Wins Callout
        if (quickWins.Length > 0)
        {
            sb.AppendLine("    <section class=\"callout quick-wins\">");
            sb.AppendLine($"      <h2>Quick Wins ({quickWins.Length})</h2>");
            sb.AppendLine("      <p>Low-risk, upgradeable packages that resolve known security advisories:</p>");
            sb.AppendLine("      <ul class=\"quick-win-list\">");
            foreach (var pkg in quickWins)
            {
                var compatibleNote = !string.IsNullOrWhiteSpace(pkg.LatestCompatibleVersion) &&
                                     !string.Equals(pkg.LatestCompatibleVersion, pkg.LatestVersion, StringComparison.OrdinalIgnoreCase)
                    ? $" <span class=\"muted\">(compatible: <code>{H(pkg.LatestCompatibleVersion)}</code>)</span>"
                    : string.Empty;
                var cveIds = string.Join(", ", pkg.SecurityAdvisories.Select(a => $"<code>{H(a.Id)}</code> ({H(a.Severity.ToString())})"));
                var usageBadge = string.Empty;
                if (pkg.UsageLocations.Count > 0)
                {
                    var fileCount = GetUsageFileCount(pkg);
                    usageBadge = $" <span class=\"tag tag-usage-found\">Imported in repo ({fileCount} {(fileCount == 1 ? "file" : "files")})</span>";
                }
                else if (usageScanRan && IsUsageScanEligible(pkg))
                {
                    usageBadge = " <span class=\"tag tag-usage-none\">No direct imports found</span>";
                }
                sb.AppendLine($"        <li><strong>{H(pkg.Name)}</strong>: <code>{H(pkg.CurrentVersion)}</code> &rarr; <code>{H(pkg.LatestVersion)}</code>{compatibleNote} &mdash; {cveIds}{usageBadge}</li>");
            }
            sb.AppendLine("      </ul>");
            sb.AppendLine("    </section>");
        }

        // Warnings Block
        if (analysis.Warnings.Count > 0)
        {
            sb.AppendLine("    <section class=\"callout warnings\">");
            sb.AppendLine($"      <h2>Warnings ({analysis.Warnings.Count})</h2>");
            sb.AppendLine("      <ul>");
            foreach (var warning in analysis.Warnings)
            {
                var pkgLabel = string.IsNullOrWhiteSpace(warning.PackageName)
                    ? string.Empty
                    : $" <code>{H(warning.PackageName)}</code>";
                sb.AppendLine($"        <li><strong><code>{H(FormatWarningCode(warning.Code))}</code></strong> ({H(warning.Stage.ToString().ToLowerInvariant())}){pkgLabel}: {H(warning.Message)}</li>");
            }
            sb.AppendLine("      </ul>");
            sb.AppendLine("    </section>");
        }

        // Grouped Packages
        if (filteredPackages.Count == 0)
        {
            sb.AppendLine("    <section class=\"empty-state\">");
            sb.AppendLine("      <p>No packages match the selected filter.</p>");
            sb.AppendLine("    </section>");
        }
        else if (groupByProject && analysis.Projects is { Count: > 1 })
        {
            foreach (var proj in analysis.Projects)
            {
                var projGroup = SortPackages(filteredPackages.Where(p =>
                    string.Equals(p.ManifestId, proj.ManifestId, StringComparison.Ordinal))).ToArray();
                if (projGroup.Length == 0)
                {
                    continue;
                }

                sb.AppendLine("    <section class=\"risk-section\">");
                sb.AppendLine($"      <h2>{H(proj.ProjectName)} <span class=\"tag\">{H(FormatEcosystemLabel(proj.Ecosystem))}</span> <code style=\"font-size:12px;\">{H(proj.PrimaryManifestFile)}</code> ({projGroup.Length})</h2>");
                foreach (var pkg in projGroup)
                {
                    AppendHtmlPackage(sb, pkg, usageScanRan);
                }
                sb.AppendLine("    </section>");
            }
        }
        else
        {
            foreach (var level in OrderedRiskLevels)
            {
                var group = SortPackages(filteredPackages.Where(p => p.RiskLevel == level)).ToArray();
                if (group.Length == 0)
                {
                    continue;
                }

                sb.AppendLine("    <section class=\"risk-section\">");
                sb.AppendLine($"      <h2><span class=\"badge badge-{level.ToString().ToLowerInvariant()}\">{H(level.ToString())}</span> {H(level.ToString())} Risk Upgrades ({group.Length})</h2>");
                foreach (var pkg in group)
                {
                    AppendHtmlPackage(sb, pkg, usageScanRan);
                }
                sb.AppendLine("    </section>");
            }
        }

        sb.AppendLine("  </main>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static void AppendKpiCard(StringBuilder sb, string label, string value, string tone)
    {
        sb.AppendLine($"      <div class=\"kpi-card kpi-{tone}\">");
        sb.AppendLine($"        <div class=\"kpi-value\">{H(value)}</div>");
        sb.AppendLine($"        <div class=\"kpi-label\">{H(label)}</div>");
        sb.AppendLine("      </div>");
    }

    private static void AppendHtmlPackage(StringBuilder sb, PackageAnalysisResult pkg, bool usageScanRan)
    {
        var levelClass = pkg.RiskLevel.ToString().ToLowerInvariant();
        var versionHtml = pkg.SemVerJump == SemVerJump.None
            ? $"<code>{H(pkg.CurrentVersion)}</code> <span class=\"muted\">(up to date)</span>"
            : $"<code>{H(pkg.CurrentVersion)}</code> &rarr; <code>{H(pkg.LatestVersion)}</code>";

        sb.AppendLine("      <details class=\"pkg-card\">");
        sb.AppendLine("        <summary>");
        sb.AppendLine($"          <span class=\"badge badge-{levelClass}\">{H(pkg.RiskLevel.ToString())} {pkg.RiskScore}</span>");
        sb.AppendLine($"          <span class=\"pkg-name\">{H(pkg.Name)}</span>");
        sb.AppendLine($"          <span class=\"pkg-versions\">{versionHtml}</span>");
        sb.AppendLine("          <span class=\"pkg-tags\">");
        if (!string.IsNullOrWhiteSpace(pkg.ProjectName))
        {
            sb.AppendLine($"            <span class=\"tag\">{H(pkg.ProjectName)}</span>");
        }
        sb.AppendLine($"            <span class=\"tag\">{H(pkg.SemVerJump.ToString())}</span>");
        sb.AppendLine($"            <span class=\"tag\">{(pkg.IsDirect ? "Direct" : "Transitive")}</span>");
        if (pkg.SecurityAdvisories.Count > 0)
        {
            sb.AppendLine($"            <span class=\"tag tag-cve\">{pkg.SecurityAdvisories.Count} CVE{(pkg.SecurityAdvisories.Count == 1 ? "" : "s")}</span>");
            if (pkg.SecurityAdvisories.Any(a => a.IsKnownExploited == true))
            {
                sb.AppendLine("            <span class=\"tag tag-kev\">CISA KEV</span>");
            }
            var maxEpss = GetMaxEpssScore(pkg);
            if (maxEpss.HasValue)
            {
                sb.AppendLine($"            <span class=\"tag tag-epss\">EPSS {H(FormatEpssPercent(maxEpss.Value))}</span>");
            }
        }
        if (pkg.BreakingChanges.Count > 0)
        {
            sb.AppendLine($"            <span class=\"tag tag-breaking\">{pkg.BreakingChanges.Count} breaking</span>");
        }
        if (pkg.UsageLocations.Count > 0)
        {
            var fileCount = GetUsageFileCount(pkg);
            sb.AppendLine($"            <span class=\"tag tag-usage-found\">Imported in repo ({fileCount} {(fileCount == 1 ? "file" : "files")})</span>");
        }
        else if (usageScanRan && IsUsageScanEligible(pkg))
        {
            sb.AppendLine("            <span class=\"tag tag-usage-none\">No direct imports found</span>");
        }
        if (pkg.Health is { } summaryHealth)
        {
            if (summaryHealth.IsDeprecated)
            {
                sb.AppendLine("            <span class=\"tag tag-deprecated\">Deprecated</span>");
            }
            if (summaryHealth.IsArchived == true)
            {
                sb.AppendLine("            <span class=\"tag tag-archived\">Archived</span>");
            }
            if (summaryHealth.IsStale)
            {
                sb.AppendLine("            <span class=\"tag tag-stale\">Stale</span>");
            }
            if (summaryHealth.OpenSsfScore.HasValue)
            {
                sb.AppendLine($"            <span class=\"tag tag-scorecard\">Scorecard {summaryHealth.OpenSsfScore.Value:0.0}/10</span>");
            }
        }
        sb.AppendLine("          </span>");
        sb.AppendLine("        </summary>");

        sb.AppendLine("        <div class=\"pkg-body\">");
        sb.AppendLine("          <div class=\"pkg-meta\">");
        sb.AppendLine($"            <span><strong>Scope:</strong> {H(pkg.Scope.ToString().ToLowerInvariant())}</span>");
        if (!string.IsNullOrWhiteSpace(pkg.LatestCompatibleVersion) &&
            !string.Equals(pkg.LatestCompatibleVersion, pkg.LatestVersion, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"            <span><strong>Latest Compatible:</strong> <code>{H(pkg.LatestCompatibleVersion)}</code></span>");
        }
        if (pkg.DependencyChains is { Count: > 1 })
        {
            var totalCount = pkg.TotalDependencyChainCount ?? pkg.DependencyChains.Count;
            var countSuffix = totalCount > pkg.DependencyChains.Count
                ? $" (showing {pkg.DependencyChains.Count} of {totalCount})"
                : $" ({pkg.DependencyChains.Count})";
            sb.AppendLine($"            <span><strong>Chains{H(countSuffix)}:</strong> {pkg.DependencyChains.Count} paths</span>");
        }
        else if (pkg.DependencyChain.Count > 0)
        {
            var chain = string.Join(" &rarr; ", pkg.DependencyChain.Select(c => $"<code>{H(c)}</code>"));
            sb.AppendLine($"            <span><strong>Chain:</strong> {chain}</span>");
        }

        var safeRepoUrl = GetSafeHttpUrl(pkg.RepositoryUrl);
        if (safeRepoUrl is not null)
        {
            sb.AppendLine($"            <a href=\"{H(safeRepoUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">Repository</a>");
        }
        var safeReleaseNotesUrl = GetSafeHttpUrl(pkg.ReleaseNotesUrl);
        if (safeReleaseNotesUrl is not null)
        {
            sb.AppendLine($"            <a href=\"{H(safeReleaseNotesUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">Release Notes</a>");
        }
        sb.AppendLine("          </div>");

        if (HasNotableHealthSignals(pkg.Health))
        {
            var health = pkg.Health!;
            sb.AppendLine("          <div class=\"sub-block\">");
            sb.AppendLine("            <h3>Package Health</h3>");
            sb.AppendLine("            <ul>");
            if (health.IsDeprecated)
            {
                var notice = H(health.DeprecationMessage ?? "This package is deprecated.");
                var replacement = !string.IsNullOrWhiteSpace(health.AlternatePackage)
                    ? $" <span class=\"muted\">(Suggested replacement: <code>{H(health.AlternatePackage)}</code>)</span>"
                    : string.Empty;
                sb.AppendLine($"              <li><span class=\"tag tag-deprecated\">Deprecated</span> {notice}{replacement}</li>");
            }
            if (health.IsArchived == true)
            {
                sb.AppendLine("              <li><span class=\"tag tag-archived\">Archived</span> Repository is archived on GitHub.</li>");
            }
            if (health.PublishedAtUtc.HasValue || health.IsStale)
            {
                var publishedText = health.PublishedAtUtc.HasValue
                    ? $"Last published: <code>{H(health.PublishedAtUtc.Value.ToString("yyyy-MM-dd"))}</code>"
                    : "Last publish date unknown";
                var staleBadge = health.IsStale ? "<span class=\"tag tag-stale\">Stale</span> " : string.Empty;
                sb.AppendLine($"              <li>{staleBadge}{publishedText}</li>");
            }
            if (health.OpenSsfScore.HasValue)
            {
                var scoreLabel = $"{health.OpenSsfScore.Value:0.0}/10";
                var safeScorecardUrl = GetSafeHttpUrl(health.OpenSsfScorecardUrl);
                var scoreHtml = safeScorecardUrl is not null
                    ? $"<a href=\"{H(safeScorecardUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">{H(scoreLabel)}</a>"
                    : H(scoreLabel);
                sb.AppendLine($"              <li><strong>OpenSSF Scorecard:</strong> {scoreHtml}</li>");
            }
            sb.AppendLine("            </ul>");
            sb.AppendLine("          </div>");
        }

        if (pkg.ParentRecommendations is { Count: > 0 } || pkg.DependencyChains is { Count: > 1 })
        {
            sb.AppendLine("          <div class=\"sub-block\">");
            sb.AppendLine("            <h3>Why Is This Installed?</h3>");
            if (pkg.ParentRecommendations is { Count: > 0 })
            {
                sb.AppendLine("            <ul>");
                foreach (var rec in pkg.ParentRecommendations)
                {
                    var targetVersion = !string.IsNullOrWhiteSpace(rec.ParentLatestCompatibleVersion)
                        ? rec.ParentLatestCompatibleVersion
                        : rec.ParentLatestVersion;
                    var parentVersionHtml = rec.ParentSemVerJump == SemVerJump.None
                        ? $"<code>{H(rec.ParentCurrentVersion)}</code> <span class=\"muted\">(up to date)</span>"
                        : $"<code>{H(rec.ParentCurrentVersion)}</code> &rarr; <code>{H(targetVersion)}</code>";
                    var likelihoodLabel = FormatLikelihoodLabel(rec.ResolutionLikelihood);
                    var rangeHtml = !string.IsNullOrWhiteSpace(rec.TargetDependencyRange)
                        ? $" <span class=\"tag\">{H(rec.TargetDependencyRange)}</span>"
                        : string.Empty;
                    sb.AppendLine($"              <li><strong><code>{H(rec.ParentName)}</code></strong> ({parentVersionHtml}) <span class=\"tag\">{H(likelihoodLabel)}</span>{rangeHtml} &mdash; {H(rec.Summary)}</li>");
                }
                sb.AppendLine("            </ul>");
            }
            if (pkg.DependencyChains is { Count: > 1 })
            {
                var totalCount = pkg.TotalDependencyChainCount ?? pkg.DependencyChains.Count;
                if (totalCount > pkg.DependencyChains.Count)
                {
                    sb.AppendLine($"            <p class=\"muted\">Showing {pkg.DependencyChains.Count} of {totalCount} unique dependency paths.</p>");
                }
                sb.AppendLine("            <ul>");
                foreach (var chain in pkg.DependencyChains)
                {
                    var chainHtml = string.Join(" &rarr; ", chain.Select(c => $"<code>{H(c)}</code>"));
                    sb.AppendLine($"              <li>{chainHtml}</li>");
                }
                sb.AppendLine("            </ul>");
            }
            sb.AppendLine("          </div>");
        }

        if (pkg.RiskFactors.Count > 0)
        {
            sb.AppendLine("          <div class=\"sub-block\">");
            sb.AppendLine("            <h3>Risk Factors</h3>");
            sb.AppendLine("            <ul>");
            foreach (var factor in pkg.RiskFactors)
            {
                sb.AppendLine($"              <li>{H(factor)}</li>");
            }
            sb.AppendLine("            </ul>");
            sb.AppendLine("          </div>");
        }

        if (pkg.SecurityAdvisories.Count > 0)
        {
            sb.AppendLine("          <div class=\"sub-block\">");
            sb.AppendLine("            <h3>Security Advisories</h3>");
            sb.AppendLine("            <ul>");
            foreach (var adv in pkg.SecurityAdvisories)
            {
                var safeRef = GetSafeHttpUrl(adv.ReferenceUrl);
                var idHtml = safeRef is not null
                    ? $"<a href=\"{H(safeRef)}\" target=\"_blank\" rel=\"noopener noreferrer\"><code>{H(adv.Id)}</code></a>"
                    : $"<code>{H(adv.Id)}</code>";
                var fixedHtml = string.IsNullOrWhiteSpace(adv.FixedInVersion)
                    ? string.Empty
                    : $" <span class=\"muted\">(fixed in <code>{H(adv.FixedInVersion)}</code>)</span>";
                var kevHtml = adv.IsKnownExploited == true
                    ? string.IsNullOrWhiteSpace(adv.KevDateAdded)
                        ? " <span class=\"badge badge-kev\">CISA KEV</span>"
                        : $" <span class=\"badge badge-kev\">CISA KEV</span> <span class=\"muted\">(added {H(adv.KevDateAdded)})</span>"
                    : string.Empty;
                var epssHtml = adv.EpssScore.HasValue
                    ? adv.EpssPercentile.HasValue
                        ? $" <span class=\"tag tag-epss\">EPSS {H(FormatEpssPercent(adv.EpssScore.Value))} ({H(FormatEpssPercentile(adv.EpssPercentile.Value))} pct)</span>"
                        : $" <span class=\"tag tag-epss\">EPSS {H(FormatEpssPercent(adv.EpssScore.Value))}</span>"
                    : string.Empty;
                sb.AppendLine($"              <li><span class=\"badge badge-sev-{adv.Severity.ToString().ToLowerInvariant()}\">{H(adv.Severity.ToString())}</span> {idHtml}{kevHtml}{epssHtml}: {H(adv.Summary)}{fixedHtml}</li>");
            }
            sb.AppendLine("            </ul>");
            sb.AppendLine("          </div>");
        }

        if (pkg.BreakingChanges.Count > 0)
        {
            sb.AppendLine("          <div class=\"sub-block\">");
            sb.AppendLine("            <h3>Breaking Changes</h3>");
            sb.AppendLine("            <ul>");
            foreach (var bc in pkg.BreakingChanges)
            {
                var safeSource = GetSafeHttpUrl(bc.SourceUrl);
                var titleHtml = safeSource is not null
                    ? $"<a href=\"{H(safeSource)}\" target=\"_blank\" rel=\"noopener noreferrer\">{H(bc.Title)}</a>"
                    : $"<strong>{H(bc.Title)}</strong>";
                sb.AppendLine($"              <li><code>{H(bc.Version)}</code> &mdash; {titleHtml}: {H(bc.Description)}");
                if (bc.MatchedSymbols.Count > 0)
                {
                    var symbols = string.Join(" ", bc.MatchedSymbols.Select(s => $"<code class=\"symbol\">{H(s)}</code>"));
                    sb.AppendLine($"                <div class=\"symbols\">Matched symbols: {symbols}</div>");
                }
                sb.AppendLine("              </li>");
            }
            sb.AppendLine("            </ul>");
            sb.AppendLine("          </div>");
        }

        if (pkg.UsageLocations.Count > 0)
        {
            var fileCount = GetUsageFileCount(pkg);
            sb.AppendLine("          <div class=\"sub-block\">");
            sb.AppendLine("            <h3>Usage Locations</h3>");
            sb.AppendLine($"            <p class=\"usage-status usage-found\"><strong>Imported in repo:</strong> {pkg.UsageLocations.Count} {(pkg.UsageLocations.Count == 1 ? "match" : "matches")} across {fileCount} {(fileCount == 1 ? "file" : "files")}.</p>");
            foreach (var loc in pkg.UsageLocations)
            {
                sb.AppendLine("            <div class=\"usage-item\">");
                sb.AppendLine($"              <div class=\"usage-path\"><code>{H(loc.FilePath)}:{loc.LineNumber}</code></div>");
                sb.AppendLine($"              <pre><code>{H(loc.Snippet)}</code></pre>");
                sb.AppendLine("            </div>");
            }
            sb.AppendLine("          </div>");
        }
        else if (usageScanRan && IsUsageScanEligible(pkg))
        {
            sb.AppendLine("          <div class=\"sub-block\">");
            sb.AppendLine("            <h3>Codebase Usage</h3>");
            sb.AppendLine("            <p class=\"usage-status usage-none\"><strong>No direct imports found</strong> in scanned source files. <em>Caveat:</em> transitive dependencies, indirect calls, dynamic imports, reflection, or runtime plugins may still invoke this package.</p>");
            sb.AppendLine("          </div>");
        }

        sb.AppendLine("        </div>");
        sb.AppendLine("      </details>");
    }

    private static string FormatWarningCode(WarningCode code) => code switch
    {
        WarningCode.LockfileMissing => "LOCKFILE_MISSING",
        WarningCode.CpmVersionUnresolved => "CPM_VERSION_UNRESOLVED",
        WarningCode.RegistryLookupFailed => "REGISTRY_LOOKUP_FAILED",
        WarningCode.OsvLookupFailed => "OSV_LOOKUP_FAILED",
        WarningCode.GitHubRateLimited => "GITHUB_RATE_LIMITED",
        WarningCode.GitHubTransitiveSkipped => "GITHUB_TRANSITIVE_SKIPPED",
        WarningCode.UsageScanSkipped => "USAGE_SCAN_SKIPPED",
        WarningCode.UsageScanTruncated => "USAGE_SCAN_TRUNCATED",
        WarningCode.InvalidManifestPart => "INVALID_MANIFEST_PART",
        WarningCode.ScorecardUnavailable => "SCORECARD_UNAVAILABLE",
        WarningCode.KevFeedUnavailable => "KEV_FEED_UNAVAILABLE",
        WarningCode.EpssLookupFailed => "EPSS_LOOKUP_FAILED",
        _ => code.ToString()
    };

    private static string H(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private const string HtmlStyles = """
        :root {
          --bg: #f8fafc;
          --surface: #ffffff;
          --border: #e2e8f0;
          --text: #0f172a;
          --muted: #475569;
          --code-bg: #f1f5f9;
          --critical: #b91c1c;
          --critical-bg: #fef2f2;
          --high: #c2410c;
          --high-bg: #fff7ed;
          --medium: #a16207;
          --medium-bg: #fefce8;
          --low: #15803d;
          --low-bg: #f0fdf4;
          --accent: #1d4ed8;
          --accent-bg: #eff6ff;
        }
        * { box-sizing: border-box; }
        body {
          margin: 0;
          font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Helvetica, Arial, sans-serif;
          background: var(--bg);
          color: var(--text);
          line-height: 1.5;
        }
        .container {
          max-width: 1080px;
          margin: 0 auto;
          padding: 2rem 1.25rem 3rem;
        }
        .report-header {
          margin-bottom: 1.5rem;
          padding-bottom: 1rem;
          border-bottom: 1px solid var(--border);
        }
        .eyebrow {
          font-size: 0.75rem;
          font-weight: 700;
          letter-spacing: 0.08em;
          text-transform: uppercase;
          color: var(--accent);
        }
        h1 { margin: 0.25rem 0 0.5rem; font-size: 1.75rem; }
        h2 { margin: 0 0 0.75rem; font-size: 1.15rem; display: flex; align-items: center; gap: 0.5rem; }
        h3 { margin: 0 0 0.4rem; font-size: 0.9rem; color: var(--muted); text-transform: uppercase; letter-spacing: 0.04em; }
        .meta-row {
          display: flex;
          flex-wrap: wrap;
          gap: 0.5rem 1.25rem;
          font-size: 0.875rem;
          color: var(--muted);
        }
        .filter-pill {
          background: var(--accent-bg);
          color: var(--accent);
          padding: 0.1rem 0.5rem;
          border-radius: 999px;
          font-weight: 600;
        }
        code {
          font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
          font-size: 0.87em;
          background: var(--code-bg);
          padding: 0.1rem 0.35rem;
          border-radius: 4px;
        }
        pre {
          margin: 0.25rem 0 0;
          background: #0f172a;
          color: #e2e8f0;
          padding: 0.65rem 0.85rem;
          border-radius: 6px;
          overflow-x: auto;
        }
        pre code {
          background: transparent;
          color: inherit;
          padding: 0;
        }
        .kpi-grid {
          display: grid;
          grid-template-columns: repeat(auto-fit, minmax(130px, 1fr));
          gap: 0.75rem;
          margin-bottom: 1.5rem;
        }
        .kpi-card {
          background: var(--surface);
          border: 1px solid var(--border);
          border-radius: 8px;
          padding: 0.85rem 1rem;
        }
        .kpi-value { font-size: 1.5rem; font-weight: 700; line-height: 1.2; }
        .kpi-label { font-size: 0.8rem; color: var(--muted); margin-top: 0.2rem; }
        .kpi-critical .kpi-value { color: var(--critical); }
        .kpi-high .kpi-value { color: var(--high); }
        .kpi-medium .kpi-value { color: var(--medium); }
        .kpi-low .kpi-value { color: var(--low); }
        .kpi-accent .kpi-value { color: var(--accent); }
        .callout {
          border-radius: 8px;
          padding: 1rem 1.25rem;
          margin-bottom: 1.25rem;
          border: 1px solid var(--border);
        }
        .callout p { margin: 0 0 0.5rem; font-size: 0.9rem; }
        .callout ul { margin: 0; padding-left: 1.25rem; }
        .callout li { margin: 0.3rem 0; font-size: 0.9rem; }
        .quick-wins { background: var(--low-bg); border-color: #bbf7d0; }
        .quick-wins h2 { color: var(--low); }
        .warnings { background: var(--medium-bg); border-color: #fde68a; }
        .warnings h2 { color: var(--medium); }
        .risk-section { margin-top: 1.5rem; }
        .pkg-card {
          background: var(--surface);
          border: 1px solid var(--border);
          border-radius: 8px;
          margin-bottom: 0.6rem;
          overflow: hidden;
        }
        .pkg-card > summary {
          list-style: none;
          cursor: pointer;
          padding: 0.75rem 1rem;
          display: flex;
          flex-wrap: wrap;
          align-items: center;
          gap: 0.5rem 0.75rem;
          font-size: 0.92rem;
        }
        .pkg-card > summary:hover { background: #f8fafc; }
        .pkg-card[open] > summary { border-bottom: 1px solid var(--border); }
        .pkg-name { font-weight: 600; }
        .pkg-versions { color: var(--muted); }
        .pkg-tags { margin-left: auto; display: flex; flex-wrap: wrap; gap: 0.35rem; }
        .tag {
          font-size: 0.75rem;
          padding: 0.1rem 0.45rem;
          border-radius: 4px;
          background: var(--code-bg);
          color: var(--muted);
        }
        .tag-cve { background: var(--critical-bg); color: var(--critical); font-weight: 600; }
        .tag-kev { background: #991b1b; color: #ffffff; font-weight: 700; }
        .tag-epss { background: var(--high-bg); color: var(--high); font-weight: 600; }
        .tag-breaking { background: var(--high-bg); color: var(--high); font-weight: 600; }
        .tag-deprecated { background: var(--critical-bg); color: var(--critical); font-weight: 600; }
        .tag-archived { background: #e2e8f0; color: #334155; font-weight: 600; }
        .tag-stale { background: var(--medium-bg); color: var(--medium); font-weight: 600; }
        .tag-scorecard { background: var(--accent-bg); color: var(--accent); font-weight: 600; }
        .tag-usage-found { background: #eef2ff; color: #3730a3; font-weight: 600; }
        .tag-usage-none { background: var(--code-bg); color: var(--muted); }
        .badge {
          display: inline-block;
          font-size: 0.72rem;
          font-weight: 700;
          padding: 0.15rem 0.5rem;
          border-radius: 999px;
          text-transform: uppercase;
          letter-spacing: 0.03em;
        }
        .badge-critical, .badge-sev-critical { background: var(--critical-bg); color: var(--critical); }
        .badge-kev { background: #991b1b; color: #ffffff; }
        .badge-high, .badge-sev-high { background: var(--high-bg); color: var(--high); }
        .badge-medium, .badge-sev-medium { background: var(--medium-bg); color: var(--medium); }
        .badge-low, .badge-sev-low { background: var(--low-bg); color: var(--low); }
        .badge-sev-unknown { background: var(--code-bg); color: var(--muted); }
        .pkg-body { padding: 0.9rem 1rem 1rem; font-size: 0.9rem; }
        .pkg-meta {
          display: flex;
          flex-wrap: wrap;
          gap: 0.4rem 1.25rem;
          margin-bottom: 0.75rem;
          color: var(--muted);
        }
        .sub-block { margin-top: 0.85rem; }
        .sub-block ul { margin: 0; padding-left: 1.25rem; }
        .sub-block li { margin: 0.25rem 0; }
        .symbols { margin-top: 0.25rem; font-size: 0.85rem; color: var(--muted); }
        .symbol { margin-right: 0.25rem; }
        .usage-item { margin-top: 0.5rem; }
        .usage-path { font-size: 0.82rem; color: var(--muted); }
        .usage-status {
          margin: 0.25rem 0 0.5rem;
          padding: 0.45rem 0.7rem;
          border-radius: 6px;
          font-size: 0.85rem;
        }
        .usage-found { background: #eef2ff; color: #312e81; border: 1px solid #c7d2fe; }
        .usage-none { background: var(--code-bg); color: var(--muted); border: 1px dashed #cbd5e1; }
        .muted { color: var(--muted); }
        .empty-state {
          background: var(--surface);
          border: 1px dashed var(--border);
          border-radius: 8px;
          padding: 2rem;
          text-align: center;
          color: var(--muted);
        }
        a { color: var(--accent); text-decoration: none; }
        a:hover { text-decoration: underline; }
        @media print {
          body { background: #ffffff; }
          .container { max-width: none; padding: 0; }
          .pkg-card { break-inside: avoid; }
        }
        """;
}
