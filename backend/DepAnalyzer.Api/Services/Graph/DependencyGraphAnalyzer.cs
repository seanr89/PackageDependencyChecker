using System.Text.RegularExpressions;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Registries;

namespace DepAnalyzer.Api.Services.Graph;

public static partial class DependencyGraphAnalyzer
{
    public static List<PackageAnalysisResult> AttachParentRecommendations(
        IReadOnlyList<PackageAnalysisResult> packages,
        IReadOnlyDictionary<string, RegistryLookupResult> registryByResultId)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(registryByResultId);

        if (packages.Count == 0)
        {
            return [];
        }

        // Partition by ManifestId so monorepo/multi-project scans never cross-link packages across manifests.
        var directLookupByManifest = new Dictionary<string, Dictionary<string, PackageAnalysisResult>>(StringComparer.Ordinal);
        foreach (var pkg in packages)
        {
            if (!pkg.IsDirect)
            {
                continue;
            }

            var manifestKey = pkg.ManifestId ?? string.Empty;
            if (!directLookupByManifest.TryGetValue(manifestKey, out var directByName))
            {
                directByName = new Dictionary<string, PackageAnalysisResult>(StringComparer.OrdinalIgnoreCase);
                directLookupByManifest[manifestKey] = directByName;
            }

            if (!directByName.TryGetValue(pkg.Name, out var existing) ||
                GetRiskRank(pkg.RiskLevel) < GetRiskRank(existing.RiskLevel))
            {
                directByName[pkg.Name] = pkg;
            }
        }

        var results = new List<PackageAnalysisResult>(packages.Count);

        foreach (var pkg in packages)
        {
            var chains = pkg.DependencyChains is { Count: > 0 }
                ? pkg.DependencyChains
                : pkg.DependencyChain.Count > 0
                    ? [pkg.DependencyChain]
                    : [];

            if (chains.Count == 0)
            {
                results.Add(pkg);
                continue;
            }

            var manifestKey = pkg.ManifestId ?? string.Empty;
            if (!directLookupByManifest.TryGetValue(manifestKey, out var directByName))
            {
                results.Add(pkg);
                continue;
            }

            var groupedByParentId = new Dictionary<string, ParentGroup>(StringComparer.Ordinal);

            foreach (var chain in chains)
            {
                if (chain.Count < 2)
                {
                    continue;
                }

                // Exclude the final segment (the package itself) when locating the direct parent.
                var parentIdx = -1;
                PackageAnalysisResult? parentPkg = null;
                for (var i = 0; i < chain.Count - 1; i++)
                {
                    if (directByName.TryGetValue(chain[i], out var candidate) &&
                        !string.Equals(candidate.Id, pkg.Id, StringComparison.Ordinal))
                    {
                        parentIdx = i;
                        parentPkg = candidate;
                        break;
                    }
                }

                if (parentPkg is null || parentIdx < 0)
                {
                    continue;
                }

                if (!groupedByParentId.TryGetValue(parentPkg.Id, out var group))
                {
                    group = new ParentGroup(parentPkg);
                    groupedByParentId[parentPkg.Id] = group;
                }

                group.AddPath(chain, parentIdx);
            }

            if (groupedByParentId.Count == 0)
            {
                results.Add(pkg);
                continue;
            }

            var recommendations = new List<ParentUpgradeRecommendation>(groupedByParentId.Count);
            foreach (var group in groupedByParentId.Values)
            {
                var parentPkg = group.Parent;
                var parentTargetVersion = !string.IsNullOrWhiteSpace(parentPkg.LatestCompatibleVersion)
                    ? parentPkg.LatestCompatibleVersion
                    : parentPkg.LatestVersion;
                var parentHasUpgrade = parentPkg.SemVerJump != SemVerJump.None &&
                                       !string.Equals(parentPkg.CurrentVersion, parentTargetVersion, StringComparison.OrdinalIgnoreCase);

                IReadOnlyDictionary<string, string>? parentTargetDeps =
                    registryByResultId.TryGetValue(parentPkg.Id, out var reg)
                        ? reg.TargetVersionDependencies
                        : null;

                var (likelihood, declaredRange, summary) = EvaluateRecommendation(
                    pkg,
                    parentPkg,
                    parentTargetVersion,
                    parentHasUpgrade,
                    parentTargetDeps,
                    group.IsDirectChild,
                    group.ImmediateChildren);

                recommendations.Add(new ParentUpgradeRecommendation(
                    ParentPackageId: parentPkg.Id,
                    ParentName: parentPkg.Name,
                    ParentCurrentVersion: parentPkg.CurrentVersion,
                    ParentLatestVersion: parentPkg.LatestVersion,
                    ParentLatestCompatibleVersion: parentPkg.LatestCompatibleVersion,
                    ParentSemVerJump: parentPkg.SemVerJump,
                    ParentRiskLevel: parentPkg.RiskLevel,
                    ParentScope: parentPkg.Scope,
                    IsDirectChild: group.IsDirectChild,
                    ResolutionLikelihood: likelihood,
                    TargetDependencyRange: declaredRange,
                    Summary: summary,
                    Paths: group.Paths));
            }

            recommendations.Sort((left, right) =>
            {
                var likelihoodCmp = GetLikelihoodRank(left.ResolutionLikelihood)
                    .CompareTo(GetLikelihoodRank(right.ResolutionLikelihood));
                if (likelihoodCmp != 0) return likelihoodCmp;

                var riskCmp = GetRiskRank(left.ParentRiskLevel)
                    .CompareTo(GetRiskRank(right.ParentRiskLevel));
                if (riskCmp != 0) return riskCmp;

                return StringComparer.OrdinalIgnoreCase.Compare(left.ParentName, right.ParentName);
            });

            results.Add(pkg with { ParentRecommendations = recommendations });
        }

        return results;
    }

    private static (ParentResolutionLikelihood Likelihood, string? TargetDependencyRange, string Summary) EvaluateRecommendation(
        PackageAnalysisResult pkg,
        PackageAnalysisResult parentPkg,
        string parentTargetVersion,
        bool parentHasUpgrade,
        IReadOnlyDictionary<string, string>? parentDeps,
        bool isDirectChild,
        IReadOnlyList<string> immediateChildren)
    {
        if (!parentHasUpgrade)
        {
            return (
                ParentResolutionLikelihood.Unlikely,
                null,
                $"{parentPkg.Name} is already at its latest compatible version ({parentPkg.CurrentVersion}); pin or override {pkg.Name} directly if needed.");
        }

        if (parentDeps is null)
        {
            return (
                ParentResolutionLikelihood.Unknown,
                null,
                $"Upgrading {parentPkg.Name} to {parentTargetVersion} may update {pkg.Name}, but target dependency metadata is unavailable.");
        }

        if (!isDirectChild)
        {
            var intermediateNames = immediateChildren.Count > 0
                ? string.Join(", ", immediateChildren)
                : "an intermediate package";
            var anyIntermediateRetained = immediateChildren.Any(child => parentDeps.ContainsKey(child));

            if (immediateChildren.Count > 0 && !anyIntermediateRetained)
            {
                return (
                    ParentResolutionLikelihood.Eliminates,
                    null,
                    $"Upgrading {parentPkg.Name} to {parentTargetVersion} drops intermediate dependency {intermediateNames}, removing this path to {pkg.Name}.");
            }

            return (
                ParentResolutionLikelihood.Unknown,
                null,
                $"Pulls in {pkg.Name} indirectly via {intermediateNames}; upgrading {parentPkg.Name} to {parentTargetVersion} may update transitive dependencies.");
        }

        // Direct child of parentPkg.
        if (!parentDeps.TryGetValue(pkg.Name, out var declaredRange) || string.IsNullOrWhiteSpace(declaredRange))
        {
            var otherIntermediates = immediateChildren
                .Where(child => !string.Equals(child, pkg.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var anyIndirectRetained = otherIntermediates.Any(child => parentDeps.ContainsKey(child));

            if (!anyIndirectRetained)
            {
                return (
                    ParentResolutionLikelihood.Eliminates,
                    null,
                    $"Upgrading {parentPkg.Name} to {parentTargetVersion} removes {pkg.Name} from its direct dependencies.");
            }

            return (
                ParentResolutionLikelihood.Unknown,
                null,
                $"Upgrading {parentPkg.Name} to {parentTargetVersion} removes the direct dependency on {pkg.Name}, though an indirect path via {string.Join(", ", otherIntermediates)} remains.");
        }

        var hasCurrent = RegistrySemVer.TryParse(pkg.CurrentVersion, out var currentVer);
        if (!hasCurrent)
        {
            return (
                ParentResolutionLikelihood.Unknown,
                declaredRange,
                $"{parentPkg.Name} {parentTargetVersion} declares {pkg.Name} ({declaredRange}); unable to compare against current version {pkg.CurrentVersion}.");
        }

        if (!TryEvaluateRange(pkg.Ecosystem, declaredRange, currentVer, out var allowsCurrent))
        {
            return (
                ParentResolutionLikelihood.Unknown,
                declaredRange,
                $"{parentPkg.Name} {parentTargetVersion} declares {pkg.Name} ({declaredRange}); manual review is required to confirm whether it resolves the current version.");
        }

        var hasLatest = RegistrySemVer.TryParse(pkg.LatestVersion, out var latestVer);
        var allowsLatest = hasLatest && TryEvaluateRange(pkg.Ecosystem, declaredRange, latestVer, out var latestOk) && latestOk;
        var highestFix = FindHighestFixVersionAboveCurrent(pkg.SecurityAdvisories, currentVer);

        if (highestFix is not null)
        {
            var fixVer = highestFix.Value;
            var allowsFix = TryEvaluateRange(pkg.Ecosystem, declaredRange, fixVer, out var fixOk) && fixOk;

            if (!allowsCurrent && (allowsFix || allowsLatest))
            {
                return (
                    ParentResolutionLikelihood.BumpsVersion,
                    declaredRange,
                    $"Upgrading {parentPkg.Name} to {parentTargetVersion} requires {pkg.Name} {declaredRange}, bumping past {pkg.CurrentVersion} toward fix {fixVer.OriginalString}.");
            }

            if (!allowsFix && !allowsLatest)
            {
                return (
                    ParentResolutionLikelihood.Unlikely,
                    declaredRange,
                    $"{parentPkg.Name} {parentTargetVersion} constrains {pkg.Name} to {declaredRange}, which does not allow fix {fixVer.OriginalString}.");
            }

            if (allowsCurrent && allowsFix)
            {
                return (
                    ParentResolutionLikelihood.Unknown,
                    declaredRange,
                    $"{parentPkg.Name} {parentTargetVersion} allows {pkg.Name} {declaredRange}, which permits both {pkg.CurrentVersion} and fix {fixVer.OriginalString}; refreshing the lockfile or pinning may be needed.");
            }

            return (
                ParentResolutionLikelihood.Unknown,
                declaredRange,
                $"{parentPkg.Name} {parentTargetVersion} declares {pkg.Name} ({declaredRange}); verify whether it resolves fix {fixVer.OriginalString}.");
        }

        // No known fixedInVersion on advisories — compare against current and latest versions.
        if (!allowsCurrent &&
            TryExtractLowerBound(pkg.Ecosystem, declaredRange, out var lowerBound) &&
            lowerBound is not null &&
            lowerBound.Value.CompareTo(currentVer) > 0)
        {
            return (
                ParentResolutionLikelihood.BumpsVersion,
                declaredRange,
                $"Upgrading {parentPkg.Name} to {parentTargetVersion} requires {pkg.Name} {declaredRange}, bumping past {pkg.CurrentVersion}.");
        }

        if (allowsCurrent && hasLatest && latestVer.CompareTo(currentVer) > 0 && !allowsLatest)
        {
            return (
                ParentResolutionLikelihood.Unlikely,
                declaredRange,
                $"{parentPkg.Name} {parentTargetVersion} constrains {pkg.Name} to {declaredRange}, which keeps {pkg.CurrentVersion} and blocks {pkg.LatestVersion}.");
        }

        return (
            ParentResolutionLikelihood.Unknown,
            declaredRange,
            $"{parentPkg.Name} {parentTargetVersion} declares {pkg.Name} ({declaredRange}); refreshing the lockfile or checking transitive resolution is recommended.");
    }

    private static RegistrySemVer? FindHighestFixVersionAboveCurrent(
        IReadOnlyList<SecurityAdvisory> advisories,
        RegistrySemVer currentVersion)
    {
        RegistrySemVer? highest = null;
        foreach (var advisory in advisories)
        {
            if (string.IsNullOrWhiteSpace(advisory.FixedInVersion))
            {
                continue;
            }

            if (!RegistrySemVer.TryParse(advisory.FixedInVersion, out var fixVer))
            {
                continue;
            }

            if (fixVer.CompareTo(currentVersion) <= 0)
            {
                continue;
            }

            if (highest is null || fixVer.CompareTo(highest.Value) > 0)
            {
                highest = fixVer;
            }
        }

        return highest;
    }

    internal static bool TryEvaluateRange(
        Ecosystem ecosystem,
        string rawRange,
        RegistrySemVer version,
        out bool satisfied)
    {
        satisfied = false;
        if (string.IsNullOrWhiteSpace(rawRange))
        {
            return false;
        }

        return ecosystem switch
        {
            Ecosystem.Npm => TryEvaluateNpmRange(rawRange, version, out satisfied),
            Ecosystem.NuGet => TryEvaluateNuGetRange(rawRange, version, out satisfied),
            _ => false
        };
    }

    internal static bool TryExtractLowerBound(
        Ecosystem ecosystem,
        string rawRange,
        out RegistrySemVer? lowerBound)
    {
        lowerBound = null;
        if (string.IsNullOrWhiteSpace(rawRange))
        {
            return false;
        }

        return ecosystem switch
        {
            Ecosystem.Npm => TryExtractNpmLowerBound(rawRange, out lowerBound),
            Ecosystem.NuGet => TryExtractNuGetLowerBound(rawRange, out lowerBound),
            _ => false
        };
    }

    private static bool TryEvaluateNpmRange(string rawRange, RegistrySemVer version, out bool satisfied)
    {
        satisfied = false;
        var trimmed = rawRange.Trim();
        if (trimmed is "*" or "x" or "X")
        {
            satisfied = true;
            return true;
        }

        if (trimmed.Contains(':') || !NpmValidRangeCharsRegex().IsMatch(trimmed))
        {
            return false;
        }

        var alternatives = trimmed.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (alternatives.Length == 0)
        {
            return false;
        }

        foreach (var alt in alternatives)
        {
            if (!TryEvaluateNpmComparatorSet(alt, version, out var altOk))
            {
                return false;
            }

            if (altOk)
            {
                satisfied = true;
            }
        }

        return true;
    }

    private static bool TryEvaluateNpmComparatorSet(string clause, RegistrySemVer version, out bool satisfied)
    {
        satisfied = false;
        var normalized = OperatorSpaceRegex().Replace(clause.Trim(), "$1");
        var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return false;
        }

        if (tokens.Length == 3 && tokens[1] == "-")
        {
            if (!TryEvaluateNpmSingleComparator($">={tokens[0]}", version, out var minOk) ||
                !TryEvaluateNpmSingleComparator($"<={tokens[2]}", version, out var maxOk))
            {
                return false;
            }

            satisfied = minOk && maxOk;
            return true;
        }

        foreach (var token in tokens)
        {
            if (!TryEvaluateNpmSingleComparator(token, version, out var tokenOk))
            {
                return false;
            }

            if (!tokenOk)
            {
                satisfied = false;
                return true;
            }
        }

        satisfied = true;
        return true;
    }

    private static bool TryEvaluateNpmSingleComparator(string token, RegistrySemVer version, out bool satisfied)
    {
        satisfied = false;
        var trimmed = token.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed is "*" or "x" or "X")
        {
            satisfied = true;
            return true;
        }

        string op;
        string rawVer;
        if (trimmed.StartsWith(">=", StringComparison.Ordinal)) { op = ">="; rawVer = trimmed[2..]; }
        else if (trimmed.StartsWith("<=", StringComparison.Ordinal)) { op = "<="; rawVer = trimmed[2..]; }
        else if (trimmed.StartsWith('>')) { op = ">"; rawVer = trimmed[1..]; }
        else if (trimmed.StartsWith('<')) { op = "<"; rawVer = trimmed[1..]; }
        else if (trimmed.StartsWith('=')) { op = "="; rawVer = trimmed[1..]; }
        else if (trimmed.StartsWith('^')) { op = "^"; rawVer = trimmed[1..]; }
        else if (trimmed.StartsWith('~')) { op = "~"; rawVer = trimmed[1..]; }
        else { op = ""; rawVer = trimmed; }

        if (!TryParsePartialVersion(rawVer, out var parsed) || parsed.Major is null)
        {
            return false;
        }

        var major = parsed.Major.Value;
        var minor = parsed.Minor ?? 0;
        var patch = parsed.Patch ?? 0;
        var baseVer = new RegistrySemVer(major, minor, patch, 0, parsed.Prerelease, rawVer);

        satisfied = op switch
        {
            ">=" => version.CompareTo(baseVer) >= 0,
            ">" => parsed.Minor is null
                ? version.CompareTo(new RegistrySemVer(major + 1, 0, 0, 0, null, "")) >= 0
                : parsed.Patch is null
                    ? version.CompareTo(new RegistrySemVer(major, minor + 1, 0, 0, null, "")) >= 0
                    : version.CompareTo(baseVer) > 0,
            "<=" => parsed.Minor is null
                ? version.CompareTo(new RegistrySemVer(major + 1, 0, 0, 0, null, "")) < 0
                : parsed.Patch is null
                    ? version.CompareTo(new RegistrySemVer(major, minor + 1, 0, 0, null, "")) < 0
                    : version.CompareTo(baseVer) <= 0,
            "<" => version.CompareTo(baseVer) < 0,
            "=" or "" => EvaluateExactOrXRange(version, parsed, baseVer),
            "^" => EvaluateCaretRange(version, parsed, baseVer),
            "~" => EvaluateTildeRange(version, parsed, baseVer),
            _ => false
        };

        return true;
    }

    private static bool TryExtractNpmLowerBound(string rawRange, out RegistrySemVer? lowerBound)
    {
        lowerBound = null;
        var trimmed = rawRange.Trim();
        if (trimmed is "*" or "x" or "X")
        {
            return true;
        }

        if (trimmed.Contains(':') || !NpmValidRangeCharsRegex().IsMatch(trimmed))
        {
            return false;
        }

        var alternatives = trimmed.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var alt in alternatives)
        {
            var normalized = OperatorSpaceRegex().Replace(alt, "$1");
            var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var token in tokens)
            {
                if (token == "-" || token is "*" or "x" or "X")
                {
                    continue;
                }

                var raw = token;
                var strictGreater = false;
                if (raw.StartsWith(">=", StringComparison.Ordinal)) raw = raw[2..];
                else if (raw.StartsWith('>')) { strictGreater = true; raw = raw[1..]; }
                else if (raw.StartsWith("<=", StringComparison.Ordinal) || raw.StartsWith('<')) continue;
                else if (raw.StartsWith('=') || raw.StartsWith('^') || raw.StartsWith('~')) raw = raw[1..];

                if (!TryParsePartialVersion(raw, out var parsed) || parsed.Major is null)
                {
                    return false;
                }

                var major = parsed.Major.Value;
                var minor = parsed.Minor ?? 0;
                var patch = parsed.Patch ?? 0;
                var candidate = strictGreater
                    ? parsed.Minor is null
                        ? new RegistrySemVer(major + 1, 0, 0, 0, null, "")
                        : parsed.Patch is null
                            ? new RegistrySemVer(major, minor + 1, 0, 0, null, "")
                            : new RegistrySemVer(major, minor, patch + 1, 0, null, "")
                    : new RegistrySemVer(major, minor, patch, 0, parsed.Prerelease, raw);

                if (lowerBound is null || candidate.CompareTo(lowerBound.Value) < 0)
                {
                    lowerBound = candidate;
                }
            }
        }

        return true;
    }

    private static bool EvaluateExactOrXRange(RegistrySemVer version, PartialVersion parsed, RegistrySemVer baseVer)
    {
        var major = parsed.Major!.Value;
        if (parsed.Minor is null)
        {
            return version.CompareTo(new RegistrySemVer(major, 0, 0, 0, null, "")) >= 0
                && version.CompareTo(new RegistrySemVer(major + 1, 0, 0, 0, null, "")) < 0;
        }

        if (parsed.Patch is null)
        {
            var minor = parsed.Minor.Value;
            return version.CompareTo(new RegistrySemVer(major, minor, 0, 0, null, "")) >= 0
                && version.CompareTo(new RegistrySemVer(major, minor + 1, 0, 0, null, "")) < 0;
        }

        return version.CompareTo(baseVer) == 0;
    }

    private static bool EvaluateCaretRange(RegistrySemVer version, PartialVersion parsed, RegistrySemVer baseVer)
    {
        if (version.CompareTo(baseVer) < 0)
        {
            return false;
        }

        var major = parsed.Major!.Value;
        RegistrySemVer upper;
        if (major > 0 || parsed.Minor is null)
        {
            upper = new RegistrySemVer(major + 1, 0, 0, 0, null, "");
        }
        else if (parsed.Minor.Value > 0 || parsed.Patch is null)
        {
            upper = new RegistrySemVer(0, parsed.Minor.Value + 1, 0, 0, null, "");
        }
        else
        {
            upper = new RegistrySemVer(0, 0, parsed.Patch.Value + 1, 0, null, "");
        }

        return version.CompareTo(upper) < 0;
    }

    private static bool EvaluateTildeRange(RegistrySemVer version, PartialVersion parsed, RegistrySemVer baseVer)
    {
        if (version.CompareTo(baseVer) < 0)
        {
            return false;
        }

        var major = parsed.Major!.Value;
        var upper = parsed.Minor is null
            ? new RegistrySemVer(major + 1, 0, 0, 0, null, "")
            : new RegistrySemVer(major, parsed.Minor.Value + 1, 0, 0, null, "");

        return version.CompareTo(upper) < 0;
    }

    private static bool TryParseNuGetRange(
        string rawRange,
        out RegistrySemVer? min,
        out bool minInclusive,
        out RegistrySemVer? max,
        out bool maxInclusive)
    {
        min = null;
        minInclusive = false;
        max = null;
        maxInclusive = false;

        var trimmed = rawRange.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed == "*")
        {
            return true;
        }

        var startsBracket = trimmed[0] is '[' or '(';
        var endsBracket = trimmed[^1] is ']' or ')';
        if (startsBracket && endsBracket)
        {
            minInclusive = trimmed[0] == '[';
            maxInclusive = trimmed[^1] == ']';
            var inner = trimmed[1..^1].Trim();

            if (!inner.Contains(','))
            {
                // Exact version match: [1.0.0]
                if (!minInclusive || !maxInclusive || !RegistrySemVer.TryParse(inner, out var exact))
                {
                    return false;
                }

                min = exact;
                max = exact;
                return true;
            }

            var parts = inner.Split(',', 2);
            var minText = parts[0].Trim();
            var maxText = parts[1].Trim();

            if (!string.IsNullOrEmpty(minText))
            {
                if (!RegistrySemVer.TryParse(minText, out var parsedMin))
                {
                    return false;
                }
                min = parsedMin;
            }

            if (!string.IsNullOrEmpty(maxText))
            {
                if (!RegistrySemVer.TryParse(maxText, out var parsedMax))
                {
                    return false;
                }
                max = parsedMax;
            }

            return true;
        }

        // Bare version string in NuGet means >= version.
        if (RegistrySemVer.TryParse(trimmed, out var bareMin))
        {
            min = bareMin;
            minInclusive = true;
            return true;
        }

        return false;
    }

    private static bool TryEvaluateNuGetRange(string rawRange, RegistrySemVer version, out bool satisfied)
    {
        satisfied = false;
        if (!TryParseNuGetRange(rawRange, out var min, out var minInclusive, out var max, out var maxInclusive))
        {
            return false;
        }

        if (min is not null)
        {
            var cmp = version.CompareTo(min.Value);
            if (minInclusive ? cmp < 0 : cmp <= 0)
            {
                satisfied = false;
                return true;
            }
        }

        if (max is not null)
        {
            var cmp = version.CompareTo(max.Value);
            if (maxInclusive ? cmp > 0 : cmp >= 0)
            {
                satisfied = false;
                return true;
            }
        }

        satisfied = true;
        return true;
    }

    private static bool TryExtractNuGetLowerBound(string rawRange, out RegistrySemVer? lowerBound)
    {
        lowerBound = null;
        if (!TryParseNuGetRange(rawRange, out var min, out _, out _, out _))
        {
            return false;
        }

        lowerBound = min;
        return true;
    }

    private static bool TryParsePartialVersion(string input, out PartialVersion parsed)
    {
        parsed = default;
        var match = PartialVersionRegex().Match(input.Trim());
        if (!match.Success)
        {
            return false;
        }

        static int? ParsePart(Group g)
        {
            if (!g.Success) return null;
            if (g.Value is "*" or "x" or "X") return null;
            return int.TryParse(g.Value, out var n) ? n : null;
        }

        parsed = new PartialVersion(
            ParsePart(match.Groups["major"]),
            ParsePart(match.Groups["minor"]),
            ParsePart(match.Groups["patch"]),
            match.Groups["pre"].Success ? match.Groups["pre"].Value : null);
        return true;
    }

    private static int GetLikelihoodRank(ParentResolutionLikelihood likelihood) => likelihood switch
    {
        ParentResolutionLikelihood.Eliminates => 0,
        ParentResolutionLikelihood.BumpsVersion => 1,
        ParentResolutionLikelihood.Unknown => 2,
        ParentResolutionLikelihood.Unlikely => 3,
        _ => 4
    };

    private static int GetRiskRank(RiskLevel risk) => risk switch
    {
        RiskLevel.Low => 0,
        RiskLevel.Medium => 1,
        RiskLevel.High => 2,
        RiskLevel.Critical => 3,
        _ => 4
    };

    [GeneratedRegex(@"^[0-9vVxX*\.\-\+\^~<>=|\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NpmValidRangeCharsRegex();

    [GeneratedRegex(@"(>=|<=|>|<|=|\^|~)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex OperatorSpaceRegex();

    [GeneratedRegex(@"^[vV]?(?<major>\d+|[xX\*])(?:\.(?<minor>\d+|[xX\*])(?:\.(?<patch>\d+|[xX\*]))?)?(?:-(?<pre>[0-9A-Za-z\.-]+))?(?:\+[0-9A-Za-z\.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PartialVersionRegex();

    private readonly record struct PartialVersion(int? Major, int? Minor, int? Patch, string? Prerelease);

    private sealed class ParentGroup(PackageAnalysisResult parent)
    {
        private readonly HashSet<string> _immediateChildSet = new(StringComparer.OrdinalIgnoreCase);

        public PackageAnalysisResult Parent { get; } = parent;
        public bool IsDirectChild { get; private set; }
        public List<IReadOnlyList<string>> Paths { get; } = [];
        public List<string> ImmediateChildren { get; } = [];

        public void AddPath(IReadOnlyList<string> path, int parentIndex)
        {
            Paths.Add(path);
            if (parentIndex == path.Count - 2)
            {
                IsDirectChild = true;
            }

            if (parentIndex + 1 < path.Count)
            {
                var nextNode = path[parentIndex + 1];
                if (_immediateChildSet.Add(nextNode))
                {
                    ImmediateChildren.Add(nextNode);
                }
            }
        }
    }
}
