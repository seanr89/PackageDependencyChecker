using System.Text.RegularExpressions;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.RepoScanner;

public sealed class LocalUsageScanner : IUsageScanner
{
    private const int MaxSnippetLength = 240;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> NpmExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts",
        ".tsx",
        ".js",
        ".jsx",
        ".mjs",
        ".cjs"
    };

    private static readonly HashSet<string> NuGetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs"
    };

    private static readonly HashSet<string> NuGetSuffixSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "Abstractions",
        "Core",
        "Extensions",
        "AspNetCore",
        "SqlServer",
        "Hosting"
    };

    private static readonly HashSet<string> BroadNuGetRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft",
        "System",
        "Google",
        "Azure",
        "AWS",
        "Amazon"
    };

    private readonly AnalyzerOptions _options;

    public LocalUsageScanner(IOptions<AnalyzerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? new AnalyzerOptions();
    }

    public async Task<UsageScanResult> ScanAsync(
        string repoPath,
        IReadOnlyCollection<UsageScanTarget> targets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var canonicalRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(repoPath);
        var maxFiles = Math.Max(0, _options.MaxFilesToScan);
        var maxFileSizeBytes = Math.Max(0L, _options.MaxFileSizeBytes);
        var maxLocationsPerPackage = Math.Max(1, _options.MaxUsageLocationsPerPackage);

        var npmMatchers = new List<TargetMatcher>();
        var nuGetMatchers = new List<TargetMatcher>();
        var seenPackageKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var target in targets)
        {
            if (!target.IsDirect ||
                (target.SemVerJump != SemVerJump.Major &&
                 target.BreakingChanges.Count == 0 &&
                 !target.HasSecurityAdvisories) ||
                string.IsNullOrWhiteSpace(target.Name) ||
                !seenPackageKeys.Add(target.PackageKey))
            {
                continue;
            }

            if (target.Ecosystem == Ecosystem.Npm)
            {
                npmMatchers.Add(BuildNpmMatcher(target));
            }
            else if (target.Ecosystem == Ecosystem.NuGet)
            {
                nuGetMatchers.Add(BuildNuGetMatcher(target));
            }
        }

        if (npmMatchers.Count == 0 && nuGetMatchers.Count == 0)
        {
            return new UsageScanResult(
                new Dictionary<string, IReadOnlyList<UsageLocation>>(StringComparer.Ordinal),
                []);
        }

        var enumeration = RepoPathGuard.EnumerateFilesSafely(canonicalRoot, maxFiles, cancellationToken);
        var warnings = new List<AnalysisWarning>();

        foreach (var file in enumeration.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var activeMatchers = GetMatchersForExtension(file.Extension, npmMatchers, nuGetMatchers);
            if (activeMatchers is null)
            {
                continue;
            }

            var anyBelowCap = activeMatchers.Any(m => m.Locations.Count < maxLocationsPerPackage);
            if (!anyBelowCap)
            {
                continue;
            }

            try
            {
                if (file.Length > maxFileSizeBytes)
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            string content;
            try
            {
                content = await File.ReadAllTextAsync(file.FullName, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (string.IsNullOrEmpty(content))
            {
                continue;
            }

            var relativePath = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, file.FullName);
            var lineStarts = ComputeLineStartOffsets(content);

            foreach (var matcher in activeMatchers)
            {
                if (matcher.Locations.Count >= maxLocationsPerPackage)
                {
                    continue;
                }

                ScanFileForMatcher(matcher, relativePath, content, lineStarts, maxLocationsPerPackage);
            }
        }

        if (enumeration.Truncated)
        {
            warnings.Add(new AnalysisWarning(
                WarningCode.UsageScanTruncated,
                AnalysisStage.Usage,
                $"Usage scan stopped after reaching MaxFilesToScan ({maxFiles} files)."));
        }

        var locationsByPackage = new Dictionary<string, IReadOnlyList<UsageLocation>>(StringComparer.Ordinal);
        foreach (var matcher in npmMatchers.Concat(nuGetMatchers))
        {
            if (matcher.Locations.Count > 0)
            {
                locationsByPackage[matcher.PackageKey] = matcher.Locations;
            }
        }

        return new UsageScanResult(locationsByPackage, warnings);
    }

    private static List<TargetMatcher>? GetMatchersForExtension(
        string extension,
        List<TargetMatcher> npmMatchers,
        List<TargetMatcher> nuGetMatchers)
    {
        if (NpmExtensions.Contains(extension) && npmMatchers.Count > 0)
        {
            return npmMatchers;
        }

        if (NuGetExtensions.Contains(extension) && nuGetMatchers.Count > 0)
        {
            return nuGetMatchers;
        }

        return null;
    }

    private static TargetMatcher BuildNpmMatcher(UsageScanTarget target)
    {
        var escapedPkg = Regex.Escape(target.Name.Trim());
        var pattern =
            $@"\bimport\s+(?:(?:type\s+)?[\w*\s{{}},$]+?\s+from\s+)?['""]{escapedPkg}(?:/[^'""]*)?['""]" +
            $@"|\b(?:require|import)\s*\(\s*['""]{escapedPkg}(?:/[^'""]*)?['""]\s*\)";

        var regex = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
        return new TargetMatcher(target.PackageKey, [regex]);
    }

    private static TargetMatcher BuildNuGetMatcher(UsageScanTarget target)
    {
        var regexes = new List<Regex>();

        foreach (var prefix in DeriveNuGetNamespacePrefixes(target.Name))
        {
            var escapedPrefix = Regex.Escape(prefix);
            var usingPattern =
                $@"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]*\s*=\s*)?{escapedPrefix}(?:\.[A-Za-z_][A-Za-z0-9_]*)*\s*;";

            regexes.Add(new Regex(
                usingPattern,
                RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.Compiled,
                RegexTimeout));
        }

        var symbols = target.BreakingChanges
            .SelectMany(bc => bc.MatchedSymbols)
            .Select(s => s?.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal);

        foreach (var symbol in symbols)
        {
            var escapedSymbol = Regex.Escape(symbol!);
            var symbolPattern = $@"(?<![A-Za-z0-9_]){escapedSymbol}(?![A-Za-z0-9_])";
            regexes.Add(new Regex(symbolPattern, RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout));
        }

        return new TargetMatcher(target.PackageKey, regexes);
    }

    internal static IReadOnlyList<string> DeriveNuGetNamespacePrefixes(string packageName)
    {
        var trimmed = packageName.Trim();
        var segments = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return [];
        }

        var prefixes = new List<string> { string.Join('.', segments) };

        if (segments.Length >= 2 && NuGetSuffixSegments.Contains(segments[^1]))
        {
            var parentSegments = segments[..^1];
            var shouldIncludeParent = parentSegments.Length >= 2 || !BroadNuGetRoots.Contains(parentSegments[0]);
            if (shouldIncludeParent)
            {
                var parentPrefix = string.Join('.', parentSegments);
                if (!prefixes.Contains(parentPrefix, StringComparer.OrdinalIgnoreCase))
                {
                    prefixes.Add(parentPrefix);
                }
            }
        }

        return prefixes;
    }

    private static void ScanFileForMatcher(
        TargetMatcher matcher,
        string relativePath,
        string content,
        int[] lineStarts,
        int maxLocationsPerPackage)
    {
        var hits = new SortedDictionary<int, string>();

        foreach (var regex in matcher.Patterns)
        {
            try
            {
                foreach (Match match in regex.Matches(content))
                {
                    if (!match.Success)
                    {
                        continue;
                    }

                    var lineNumber = GetLineNumber(lineStarts, match.Index);
                    if (!hits.ContainsKey(lineNumber))
                    {
                        hits[lineNumber] = BuildSnippet(content, lineStarts, match, lineNumber);
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip runaway regex match on an unusual file and continue scanning.
            }
        }

        foreach (var (lineNumber, snippet) in hits)
        {
            if (matcher.Locations.Count >= maxLocationsPerPackage)
            {
                break;
            }

            if (!matcher.SeenFileLines.Add((relativePath, lineNumber)))
            {
                continue;
            }

            matcher.Locations.Add(new UsageLocation(relativePath, lineNumber, snippet));
        }
    }

    private static int[] ComputeLineStartOffsets(string content)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return [.. starts];
    }

    private static int GetLineNumber(int[] lineStarts, int index)
    {
        var pos = Array.BinarySearch(lineStarts, index);
        return pos >= 0 ? pos + 1 : ~pos;
    }

    private static string BuildSnippet(string content, int[] lineStarts, Match match, int startLineNumber)
    {
        var matchEndIndex = Math.Max(match.Index, match.Index + match.Length - 1);
        var endLineNumber = GetLineNumber(lineStarts, matchEndIndex);

        string raw;
        if (endLineNumber > startLineNumber)
        {
            raw = Regex.Replace(match.Value, @"\s+", " ").Trim();
        }
        else
        {
            var lineStart = lineStarts[startLineNumber - 1];
            var lineEnd = startLineNumber < lineStarts.Length
                ? lineStarts[startLineNumber] - 1
                : content.Length;

            if (lineEnd > lineStart && content[lineEnd - 1] == '\r')
            {
                lineEnd--;
            }

            raw = content[lineStart..lineEnd].Trim();
        }

        return raw.Length > MaxSnippetLength
            ? raw[..MaxSnippetLength]
            : raw;
    }

    private sealed class TargetMatcher(string packageKey, IReadOnlyList<Regex> patterns)
    {
        public string PackageKey { get; } = packageKey;
        public IReadOnlyList<Regex> Patterns { get; } = patterns;
        public List<UsageLocation> Locations { get; } = [];
        public HashSet<(string FilePath, int LineNumber)> SeenFileLines { get; } = [];
    }
}
