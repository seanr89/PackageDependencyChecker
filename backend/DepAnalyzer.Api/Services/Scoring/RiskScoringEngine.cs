using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Scoring;

public sealed class RiskScoringEngine : IRiskScoringEngine
{
    private const int MajorJumpWeight = 45;
    private const int MultiMajorJumpWeight = 15;
    private const int MinorJumpWeight = 15;
    private const int PatchJumpWeight = 5;
    private const int DirectRuntimeWeight = 15;
    private const int DevOrTestDiscount = -15;
    private const int BreakingChangesWeight = 20;
    private const int ConfirmedRepoUsageWeight = 25;
    private const int RuntimeIncompatibilityWeight = 40;

    private const int MinUpgradeableScore = 5;
    private const int MaxScore = 100;
    private const int CriticalThreshold = 75;
    private const int HighThreshold = 50;
    private const int MediumThreshold = 25;

    public RiskScoringResult Score(RiskScoringInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var semVerJump = ComputeSemVerJump(input.CurrentVersion, input.LatestVersion);
        if (semVerJump == SemVerJump.None)
        {
            return new RiskScoringResult(
                SemVerJump: SemVerJump.None,
                RiskScore: 0,
                RiskLevel: RiskLevel.Low,
                RiskFactors:
                [
                    $"No upgrade available ({NormalizeVersionLabel(input.CurrentVersion)} -> {NormalizeVersionLabel(input.LatestVersion)})."
                ],
                IsQuickWin: false);
        }

        var rawScore = 0;
        var factors = new List<string>();

        var hasCurrent = ParsedSemVer.TryParse(input.CurrentVersion, out var currentVer);
        var hasLatest = ParsedSemVer.TryParse(input.LatestVersion, out var latestVer);

        switch (semVerJump)
        {
            case SemVerJump.Major:
                rawScore += MajorJumpWeight;
                factors.Add(
                    $"Major SemVer jump from {NormalizeVersionLabel(input.CurrentVersion)} to {NormalizeVersionLabel(input.LatestVersion)} (+{MajorJumpWeight}).");

                if (hasCurrent && hasLatest)
                {
                    var majorDelta = latestVer.Major - currentVer.Major;
                    if (majorDelta >= 2)
                    {
                        rawScore += MultiMajorJumpWeight;
                        factors.Add(
                            $"Multi-major jump spanning {majorDelta} major versions (+{MultiMajorJumpWeight}).");
                    }
                }
                break;

            case SemVerJump.Minor:
                rawScore += MinorJumpWeight;
                factors.Add(
                    $"Minor SemVer jump from {NormalizeVersionLabel(input.CurrentVersion)} to {NormalizeVersionLabel(input.LatestVersion)} (+{MinorJumpWeight}).");
                break;

            case SemVerJump.Patch:
                rawScore += PatchJumpWeight;
                factors.Add(
                    $"Patch SemVer jump from {NormalizeVersionLabel(input.CurrentVersion)} to {NormalizeVersionLabel(input.LatestVersion)} (+{PatchJumpWeight}).");
                break;

            case SemVerJump.Prerelease:
                factors.Add(
                    $"Prerelease version transition from {NormalizeVersionLabel(input.CurrentVersion)} to {NormalizeVersionLabel(input.LatestVersion)} (+0).");
                break;
        }

        var isDirectRuntime = input.IsDirect && input.Scope == DependencyScope.Runtime;
        if (isDirectRuntime)
        {
            rawScore += DirectRuntimeWeight;
            factors.Add($"Direct runtime dependency (+{DirectRuntimeWeight}).");
        }

        if (input.Scope is DependencyScope.Dev or DependencyScope.Test)
        {
            var scopeLabel = input.Scope == DependencyScope.Dev ? "dev" : "test";
            rawScore += DevOrTestDiscount;
            factors.Add($"Non-production ({scopeLabel}) dependency discount ({DevOrTestDiscount}).");
        }

        if (input.BreakingChanges.Count > 0)
        {
            rawScore += BreakingChangesWeight;
            factors.Add(
                $"Documented breaking changes detected ({input.BreakingChanges.Count} item(s)) (+{BreakingChangesWeight}).");
        }

        if (input.UsageLocations.Count > 0 && (semVerJump == SemVerJump.Major || input.BreakingChanges.Count > 0))
        {
            rawScore += ConfirmedRepoUsageWeight;
            factors.Add(
                $"Confirmed repository usage ({input.UsageLocations.Count} location(s)) for a major or breaking upgrade (+{ConfirmedRepoUsageWeight}).");
        }

        var hasKnownRuntime = !string.IsNullOrWhiteSpace(input.TargetRuntime);
        var isRuntimeIncompatible = hasKnownRuntime && DetermineRuntimeIncompatibility(input);
        if (isRuntimeIncompatible)
        {
            rawScore += RuntimeIncompatibilityWeight;
            factors.Add(
                $"Latest version {NormalizeVersionLabel(input.LatestVersion)} is incompatible with target runtime '{input.TargetRuntime!.Trim()}' (+{RuntimeIncompatibilityWeight}).");
        }

        var clampedScore = Math.Clamp(rawScore, MinUpgradeableScore, MaxScore);
        if (clampedScore != rawScore)
        {
            factors.Add($"Risk score clamped from {rawScore} to {clampedScore} (upgradeable range {MinUpgradeableScore}-{MaxScore}).");
        }

        var riskLevel = DetermineRiskLevel(clampedScore, isRuntimeIncompatible, isDirectRuntime, factors);
        var isQuickWin = input.SecurityAdvisories.Count > 0
                         && riskLevel == RiskLevel.Low
                         && semVerJump != SemVerJump.None;

        return new RiskScoringResult(
            SemVerJump: semVerJump,
            RiskScore: clampedScore,
            RiskLevel: riskLevel,
            RiskFactors: factors,
            IsQuickWin: isQuickWin);
    }

    public SemVerJump ComputeSemVerJump(string currentVersion, string latestVersion)
    {
        if (string.IsNullOrWhiteSpace(currentVersion) || string.IsNullOrWhiteSpace(latestVersion))
        {
            return SemVerJump.None;
        }

        var normalizedCurrent = NormalizeVersionCore(currentVersion);
        var normalizedLatest = NormalizeVersionCore(latestVersion);

        if (string.Equals(normalizedCurrent, normalizedLatest, StringComparison.OrdinalIgnoreCase))
        {
            return SemVerJump.None;
        }

        var parsedCurrentOk = ParsedSemVer.TryParse(currentVersion, out var current);
        var parsedLatestOk = ParsedSemVer.TryParse(latestVersion, out var latest);

        if (!parsedCurrentOk || !parsedLatestOk)
        {
            return SemVerJump.Prerelease;
        }

        if (latest.CompareTo(current) <= 0)
        {
            return SemVerJump.None;
        }

        if (latest.IsPrerelease)
        {
            return SemVerJump.Prerelease;
        }

        if (latest.Major > current.Major)
        {
            return SemVerJump.Major;
        }

        if (latest.Minor > current.Minor)
        {
            return SemVerJump.Minor;
        }

        if (latest.Patch > current.Patch || latest.Revision > current.Revision)
        {
            return SemVerJump.Patch;
        }

        if (current.IsPrerelease && !latest.IsPrerelease)
        {
            return SemVerJump.Prerelease;
        }

        return SemVerJump.None;
    }

    private static bool DetermineRuntimeIncompatibility(RiskScoringInput input)
    {
        if (input.IsRuntimeIncompatible.HasValue)
        {
            return input.IsRuntimeIncompatible.Value;
        }

        if (string.IsNullOrWhiteSpace(input.LatestCompatibleVersion))
        {
            return false;
        }

        var latest = NormalizeVersionCore(input.LatestVersion);
        var latestCompatible = NormalizeVersionCore(input.LatestCompatibleVersion);
        if (string.Equals(latest, latestCompatible, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ParsedSemVer.TryParse(input.LatestVersion, out var latestVer)
            && ParsedSemVer.TryParse(input.LatestCompatibleVersion, out var compatibleVer))
        {
            return compatibleVer.CompareTo(latestVer) < 0;
        }

        return true;
    }

    private static RiskLevel DetermineRiskLevel(
        int score,
        bool isRuntimeIncompatible,
        bool isDirectRuntime,
        List<string> factors)
    {
        if (isRuntimeIncompatible && isDirectRuntime && score < CriticalThreshold)
        {
            factors.Add("Escalated to Critical due to runtime incompatibility on a direct runtime dependency.");
            return RiskLevel.Critical;
        }

        if (score >= CriticalThreshold || (isRuntimeIncompatible && isDirectRuntime))
        {
            return RiskLevel.Critical;
        }

        if (score >= HighThreshold)
        {
            return RiskLevel.High;
        }

        if (score >= MediumThreshold)
        {
            return RiskLevel.Medium;
        }

        return RiskLevel.Low;
    }

    private static string NormalizeVersionLabel(string version) =>
        string.IsNullOrWhiteSpace(version) ? "unknown" : version.Trim();

    private static string NormalizeVersionCore(string version)
    {
        var trimmed = version.Trim();
        if (trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V') && char.IsDigit(trimmed[1]))
        {
            trimmed = trimmed[1..];
        }

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        return trimmed;
    }

    private readonly record struct ParsedSemVer(
        int Major,
        int Minor,
        int Patch,
        int Revision,
        string? Prerelease) : IComparable<ParsedSemVer>
    {
        public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

        public static bool TryParse(string? raw, out ParsedSemVer result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var core = NormalizeVersionCore(raw);
            if (core.Length == 0)
            {
                return false;
            }

            string? prerelease = null;
            var dashIndex = core.IndexOf('-');
            if (dashIndex >= 0)
            {
                prerelease = core[(dashIndex + 1)..];
                core = core[..dashIndex];
                if (string.IsNullOrEmpty(prerelease))
                {
                    return false;
                }
            }

            var segments = core.Split('.');
            if (segments.Length is < 1 or > 4)
            {
                return false;
            }

            var values = new int[4];
            for (var i = 0; i < segments.Length; i++)
            {
                if (!int.TryParse(segments[i], out var parsed) || parsed < 0)
                {
                    return false;
                }

                values[i] = parsed;
            }

            result = new ParsedSemVer(values[0], values[1], values[2], values[3], prerelease);
            return true;
        }

        public int CompareTo(ParsedSemVer other)
        {
            var majorCmp = Major.CompareTo(other.Major);
            if (majorCmp != 0) return majorCmp;

            var minorCmp = Minor.CompareTo(other.Minor);
            if (minorCmp != 0) return minorCmp;

            var patchCmp = Patch.CompareTo(other.Patch);
            if (patchCmp != 0) return patchCmp;

            var revisionCmp = Revision.CompareTo(other.Revision);
            if (revisionCmp != 0) return revisionCmp;

            if (!IsPrerelease && !other.IsPrerelease) return 0;
            if (IsPrerelease && !other.IsPrerelease) return -1;
            if (!IsPrerelease && other.IsPrerelease) return 1;

            return ComparePrerelease(Prerelease!, other.Prerelease!);
        }

        private static int ComparePrerelease(string left, string right)
        {
            var leftParts = left.Split('.');
            var rightParts = right.Split('.');
            var minLength = Math.Min(leftParts.Length, rightParts.Length);

            for (var i = 0; i < minLength; i++)
            {
                var l = leftParts[i];
                var r = rightParts[i];
                if (string.Equals(l, r, StringComparison.Ordinal))
                {
                    continue;
                }

                var lIsNum = int.TryParse(l, out var lNum);
                var rIsNum = int.TryParse(r, out var rNum);

                if (lIsNum && rIsNum)
                {
                    return lNum.CompareTo(rNum);
                }

                if (lIsNum != rIsNum)
                {
                    // Per SemVer 2.0, numeric identifiers have lower precedence than non-numeric.
                    return lIsNum ? -1 : 1;
                }

                return string.CompareOrdinal(l, r);
            }

            return leftParts.Length.CompareTo(rightParts.Length);
        }
    }
}
