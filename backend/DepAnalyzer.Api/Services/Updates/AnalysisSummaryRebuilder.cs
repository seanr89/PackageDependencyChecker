using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Updates;

internal static class AnalysisSummaryRebuilder
{
    internal static AnalysisResponse Rebuild(
        AnalysisResponse original,
        IReadOnlyList<PackageAnalysisResult> nextPackages)
    {
        var nextSummary = ComputeSummary(nextPackages);
        IReadOnlyList<ProjectAnalysisSummary>? nextProjects = null;

        if (original.Projects is { Count: > 0 })
        {
            nextProjects = original.Projects
                .Select(project =>
                {
                    var projectPackages = nextPackages
                        .Where(p => string.Equals(p.ManifestId, project.ManifestId, StringComparison.Ordinal))
                        .ToList();
                    return project with { Summary = ComputeSummary(projectPackages) };
                })
                .ToList();
        }

        return original with
        {
            Summary = nextSummary,
            Packages = nextPackages,
            Projects = nextProjects
        };
    }

    internal static AnalysisSummary ComputeSummary(IReadOnlyList<PackageAnalysisResult> packages)
    {
        var riskCounts = new Dictionary<RiskLevel, int>
        {
            [RiskLevel.Critical] = 0,
            [RiskLevel.High] = 0,
            [RiskLevel.Medium] = 0,
            [RiskLevel.Low] = 0
        };

        var upgradeableCount = 0;
        var remainingAdvisoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in packages)
        {
            riskCounts[pkg.RiskLevel]++;
            if (pkg.SemVerJump != SemVerJump.None)
            {
                upgradeableCount++;
                foreach (var advisory in pkg.SecurityAdvisories)
                {
                    if (!string.IsNullOrWhiteSpace(advisory.FixedInVersion))
                    {
                        remainingAdvisoryIds.Add(advisory.Id);
                    }
                }
            }
        }

        return new AnalysisSummary(
            TotalPackages: packages.Count,
            UpgradeablePackages: upgradeableCount,
            RiskCounts: riskCounts,
            TotalCvesFixedByUpgrades: remainingAdvisoryIds.Count);
    }
}
