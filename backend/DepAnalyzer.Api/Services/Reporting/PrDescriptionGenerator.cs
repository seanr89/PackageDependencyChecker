using System.Globalization;
using System.Text;
using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Reporting;

public sealed record GeneratedPrDescription(string Title, string BodyMarkdown);

public static class PrDescriptionGenerator
{
    public static GeneratedPrDescription Generate(
        AnalysisResponse analysis,
        IReadOnlyList<PackageAnalysisResult> selectedPackages,
        bool isQuickWins = false)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(selectedPackages);

        var count = selectedPackages.Count;
        var ecosystemLabel = FormatEcosystemLabel(analysis.Ecosystem);
        var title = isQuickWins
            ? $"chore(deps): apply {count} security Quick Win {(count == 1 ? "upgrade" : "upgrades")}"
            : $"chore(deps): upgrade {count} {ecosystemLabel} {(count == 1 ? "package" : "packages")}";

        var sb = new StringBuilder();
        sb.AppendLine($"## {EscapeText(isQuickWins ? "Security Quick Win Upgrades" : "Dependency Upgrades")}");
        sb.AppendLine();
        sb.Append($"- **Project:** `{EscapeCode(analysis.ProjectName)}`");
        sb.AppendLine();
        sb.Append($"- **Ecosystem:** {ecosystemLabel}");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(analysis.TargetRuntime))
        {
            sb.Append($"- **Target Runtime:** `{EscapeCode(analysis.TargetRuntime)}`");
            sb.AppendLine();
        }
        sb.AppendLine();

        // Summary table
        sb.AppendLine("## Summary");
        sb.AppendLine();
        sb.AppendLine("| Package | Current | Target | SemVer Jump | Risk Level |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
        foreach (var pkg in selectedPackages)
        {
            var target = !string.IsNullOrWhiteSpace(pkg.LatestCompatibleVersion)
                ? pkg.LatestCompatibleVersion
                : pkg.LatestVersion;
            sb.AppendLine(
                $"| `{EscapeTableCell(pkg.Name)}` | `{EscapeTableCell(pkg.CurrentVersion)}` | `{EscapeTableCell(target)}` | {pkg.SemVerJump} | {pkg.RiskLevel} ({pkg.RiskScore}) |");
        }
        sb.AppendLine();

        // Security advisories resolved
        var advisories = selectedPackages
            .SelectMany(pkg => pkg.SecurityAdvisories.Select(adv => (Package: pkg, Advisory: adv)))
            .ToList();
        if (advisories.Count > 0)
        {
            sb.AppendLine("## Security Advisories Resolved");
            sb.AppendLine();
            foreach (var (pkg, adv) in advisories)
            {
                var safeRef = GetSafeHttpUrl(adv.ReferenceUrl);
                var idLabel = safeRef is not null
                    ? $"[{EscapeText(adv.Id)}]({safeRef})"
                    : $"`{EscapeCode(adv.Id)}`";
                var fixedText = !string.IsNullOrWhiteSpace(adv.FixedInVersion)
                    ? $" (fixed in `{EscapeCode(adv.FixedInVersion)}`)"
                    : string.Empty;
                var kevText = adv.IsKnownExploited == true ? " **[CISA KEV]**" : string.Empty;
                var epssText = adv.EpssScore.HasValue
                    ? $" · EPSS {FormatEpssPercent(adv.EpssScore.Value)}"
                    : string.Empty;
                var usageFileCount = pkg.UsageLocations
                    .Select(l => l.FilePath)
                    .Distinct(StringComparer.Ordinal)
                    .Count();
                var usageText = usageFileCount > 0
                    ? $" · Imported in repo ({usageFileCount} {(usageFileCount == 1 ? "file" : "files")})"
                    : string.Empty;
                sb.AppendLine(
                    $"- **`{EscapeCode(pkg.Name)}`** — **{adv.Severity}** {idLabel}{kevText}{epssText}{usageText}: {EscapeText(adv.Summary)}{fixedText}");
            }
            sb.AppendLine();
        }

        // Breaking changes
        var breakingChanges = selectedPackages
            .SelectMany(pkg => pkg.BreakingChanges.Select(bc => (Package: pkg, Change: bc)))
            .ToList();
        if (breakingChanges.Count > 0)
        {
            sb.AppendLine("## Breaking Changes");
            sb.AppendLine();
            foreach (var (pkg, bc) in breakingChanges)
            {
                var safeSource = GetSafeHttpUrl(bc.SourceUrl);
                var titleLabel = safeSource is not null
                    ? $"[{EscapeText(bc.Title)}]({safeSource})"
                    : $"**{EscapeText(bc.Title)}**";
                sb.AppendLine(
                    $"- **`{EscapeCode(pkg.Name)}`** (`{EscapeCode(bc.Version)}`) — {titleLabel}: {EscapeText(bc.Description)}");
                if (bc.MatchedSymbols.Count > 0)
                {
                    var symbols = string.Join(", ", bc.MatchedSymbols.Select(s => $"`{EscapeCode(s)}`"));
                    sb.AppendLine($"  - Matched symbols: {symbols}");
                }
            }
            sb.AppendLine();
        }

        // Package health notes
        var healthNotes = selectedPackages
            .Where(pkg => pkg.Health is { } h && (h.IsDeprecated || h.IsArchived == true || h.IsStale))
            .ToList();
        if (healthNotes.Count > 0)
        {
            sb.AppendLine("## Package Health Notes");
            sb.AppendLine();
            foreach (var pkg in healthNotes)
            {
                var health = pkg.Health!;
                var flags = new List<string>();
                if (health.IsDeprecated)
                {
                    flags.Add("Deprecated");
                }
                if (health.IsArchived == true)
                {
                    flags.Add("Archived on GitHub");
                }
                if (health.IsStale)
                {
                    flags.Add("Stale");
                }

                var detail = string.Empty;
                if (health.IsDeprecated)
                {
                    var msg = !string.IsNullOrWhiteSpace(health.DeprecationMessage)
                        ? EscapeText(health.DeprecationMessage)
                        : "This package has been deprecated.";
                    detail = $" — {msg}";
                    if (!string.IsNullOrWhiteSpace(health.AlternatePackage))
                    {
                        detail += $" (Suggested replacement: `{EscapeCode(health.AlternatePackage)}`)";
                    }
                }

                sb.AppendLine($"- **`{EscapeCode(pkg.Name)}`**: {string.Join(", ", flags)}{detail}");
            }
            sb.AppendLine();
        }

        // Verification checklist
        sb.AppendLine("## Verification Checklist");
        sb.AppendLine();
        sb.AppendLine(analysis.Ecosystem switch
        {
            Ecosystem.Npm => "- [ ] Run `npm install` and verify lockfile updates cleanly",
            Ecosystem.NuGet => "- [ ] Run `dotnet restore` and confirm no target framework conflicts",
            Ecosystem.Docker => "- [ ] Run `docker build` and verify updated base image layers",
            _ => "- [ ] Refresh lockfile / restore dependencies"
        });
        sb.AppendLine("- [ ] Run build and automated test suite");
        sb.AppendLine("- [ ] Review upstream release notes for any behavioral changes");
        sb.AppendLine("- [ ] Smoke-test affected runtime flows before merging");
        sb.AppendLine();
        sb.AppendLine("_Generated by DepCheck._");

        return new GeneratedPrDescription(title, sb.ToString());
    }

    private static string FormatEpssPercent(double score) =>
        score > 0.0 && score < 0.001
            ? "<0.1%"
            : $"{(score * 100.0).ToString("0.0", CultureInfo.InvariantCulture)}%";

    private static string FormatEcosystemLabel(Ecosystem ecosystem) => ecosystem switch
    {
        Ecosystem.Npm => "npm",
        Ecosystem.NuGet => "NuGet",
        Ecosystem.Docker => "Docker",
        _ => ecosystem.ToString()
    };

    private static string EscapeText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Trim();
    }

    private static string EscapeCode(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Replace('`', '\'')
            .Trim();
    }

    private static string EscapeTableCell(string? value) =>
        EscapeCode(value)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal);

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

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        return uri.AbsoluteUri
            .Replace("(", "%28", StringComparison.Ordinal)
            .Replace(")", "%29", StringComparison.Ordinal);
    }
}
