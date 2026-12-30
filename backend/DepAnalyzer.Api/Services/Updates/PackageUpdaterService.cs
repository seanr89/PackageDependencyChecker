using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.RepoScanner;
using DepAnalyzer.Api.Services.Scoring;

namespace DepAnalyzer.Api.Services.Updates;

public sealed partial class PackageUpdaterService : IPackageUpdaterService
{
    private static readonly string[] NpmDependencySections =
    [
        "dependencies",
        "devDependencies",
        "optionalDependencies",
        "peerDependencies"
    ];

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IRiskScoringEngine _scoringEngine;

    public PackageUpdaterService(IRiskScoringEngine scoringEngine)
    {
        ArgumentNullException.ThrowIfNull(scoringEngine);
        _scoringEngine = scoringEngine;
    }

    public async Task<PackageUpdateResponse> UpdatePackagesAsync(
        AnalysisResponse analysis,
        PackageUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(analysis.RepoPath))
        {
            throw new InvalidOperationException(
                "This analysis is not linked to a local repository path. Re-run with a local repository path to apply package updates.");
        }

        if (request.Packages is null || request.Packages.Count == 0)
        {
            throw new ArgumentException("At least one package must be specified for update.", nameof(request));
        }

        var canonicalRepoRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(analysis.RepoPath);
        var packagesById = analysis.Packages.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var updatedPackageMap = new Dictionary<string, PackageAnalysisResult>(StringComparer.Ordinal);
        var results = new List<PackageUpdateItemResult>(request.Packages.Count);

        foreach (var target in request.Packages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(target.PackageId) ||
                !packagesById.TryGetValue(target.PackageId, out var pkg))
            {
                results.Add(new PackageUpdateItemResult(
                    PackageId: target.PackageId ?? string.Empty,
                    PackageName: target.PackageId ?? string.Empty,
                    Status: PackageUpdateStatus.Failed,
                    PreviousVersion: string.Empty,
                    UpdatedVersion: null,
                    ModifiedFiles: [],
                    Message: $"Package '{target.PackageId}' was not found in this analysis."));
                continue;
            }

            var resolvedTargetVersion = ResolveTargetVersion(pkg, target.TargetVersion);
            if (string.IsNullOrWhiteSpace(resolvedTargetVersion) ||
                string.Equals(pkg.CurrentVersion, resolvedTargetVersion, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new PackageUpdateItemResult(
                    PackageId: pkg.Id,
                    PackageName: pkg.Name,
                    Status: PackageUpdateStatus.Skipped,
                    PreviousVersion: pkg.CurrentVersion,
                    UpdatedVersion: pkg.CurrentVersion,
                    ModifiedFiles: [],
                    Message: $"{pkg.Name} is already at version {pkg.CurrentVersion}."));
                continue;
            }

            try
            {
                var targetManifestFile = pkg.ManifestFile ?? analysis.PrimaryManifestFile;
                var modifiedFiles = pkg.Ecosystem switch
                {
                    Ecosystem.Npm => await UpdateNpmManifestAsync(
                        canonicalRepoRoot,
                        targetManifestFile,
                        pkg,
                        resolvedTargetVersion,
                        cancellationToken).ConfigureAwait(false),
                    Ecosystem.NuGet => await UpdateNuGetManifestAsync(
                        canonicalRepoRoot,
                        targetManifestFile,
                        pkg,
                        resolvedTargetVersion,
                        cancellationToken).ConfigureAwait(false),
                    Ecosystem.Docker => await UpdateDockerfileManifestAsync(
                        canonicalRepoRoot,
                        targetManifestFile,
                        pkg,
                        resolvedTargetVersion,
                        cancellationToken).ConfigureAwait(false),
                    _ => throw new NotSupportedException($"Unsupported ecosystem '{pkg.Ecosystem}'.")
                };

                if (modifiedFiles.Count == 0)
                {
                    results.Add(new PackageUpdateItemResult(
                        PackageId: pkg.Id,
                        PackageName: pkg.Name,
                        Status: PackageUpdateStatus.Failed,
                        PreviousVersion: pkg.CurrentVersion,
                        UpdatedVersion: null,
                        ModifiedFiles: [],
                        Message: $"Could not find a direct manifest entry for {pkg.Name} to update."));
                    continue;
                }

                var projectRuntime = !string.IsNullOrWhiteSpace(pkg.ManifestId) && analysis.Projects is { Count: > 0 }
                    ? analysis.Projects.FirstOrDefault(p => string.Equals(p.ManifestId, pkg.ManifestId, StringComparison.Ordinal))?.TargetRuntime
                    : analysis.TargetRuntime;
                var updatedPkg = BuildUpdatedPackageResult(pkg, resolvedTargetVersion, projectRuntime);
                updatedPackageMap[pkg.Id] = updatedPkg;

                results.Add(new PackageUpdateItemResult(
                    PackageId: pkg.Id,
                    PackageName: pkg.Name,
                    Status: PackageUpdateStatus.Updated,
                    PreviousVersion: pkg.CurrentVersion,
                    UpdatedVersion: resolvedTargetVersion,
                    ModifiedFiles: modifiedFiles,
                    Message: $"Updated {pkg.Name} from {pkg.CurrentVersion} to {resolvedTargetVersion} in {string.Join(", ", modifiedFiles)}."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
            {
                results.Add(new PackageUpdateItemResult(
                    PackageId: pkg.Id,
                    PackageName: pkg.Name,
                    Status: PackageUpdateStatus.Failed,
                    PreviousVersion: pkg.CurrentVersion,
                    UpdatedVersion: null,
                    ModifiedFiles: [],
                    Message: ex.Message));
            }
        }

        var updatedAnalysis = RebuildAnalysisResponse(analysis, updatedPackageMap);
        return new PackageUpdateResponse(results, updatedAnalysis);
    }

    private static string ResolveTargetVersion(PackageAnalysisResult pkg, string? requestedTargetVersion)
    {
        if (!string.IsNullOrWhiteSpace(requestedTargetVersion))
        {
            return requestedTargetVersion.Trim();
        }

        if (!string.IsNullOrWhiteSpace(pkg.LatestCompatibleVersion))
        {
            return pkg.LatestCompatibleVersion;
        }

        return pkg.LatestVersion;
    }

    private static async Task<IReadOnlyList<string>> UpdateNpmManifestAsync(
        string canonicalRepoRoot,
        string? primaryManifestFile,
        PackageAnalysisResult pkg,
        string targetVersion,
        CancellationToken cancellationToken)
    {
        var packageJsonFullPath = ResolveNpmPackageJsonPath(canonicalRepoRoot, primaryManifestFile);
        if (packageJsonFullPath is null)
        {
            throw new InvalidOperationException(
                "Could not locate package.json in the local repository to apply the update.");
        }

        var rawJson = await File.ReadAllTextAsync(packageJsonFullPath, cancellationToken).ConfigureAwait(false);
        var rootNode = JsonNode.Parse(rawJson) as JsonObject
            ?? throw new InvalidOperationException("package.json does not contain a valid JSON object.");

        var updated = false;
        foreach (var sectionName in NpmDependencySections)
        {
            if (rootNode[sectionName] is not JsonObject section)
            {
                continue;
            }

            if (section.TryGetPropertyValue(pkg.Name, out var existingValue) &&
                existingValue is JsonValue val &&
                val.TryGetValue<string>(out var currentSpec))
            {
                section[pkg.Name] = ApplyNpmVersionRangePrefix(currentSpec, targetVersion);
                updated = true;
            }
        }

        if (!updated && !pkg.IsDirect)
        {
            var overrides = rootNode["overrides"] as JsonObject;
            if (overrides is null)
            {
                overrides = new JsonObject();
                rootNode["overrides"] = overrides;
            }

            overrides[pkg.Name] = targetVersion;
            updated = true;
        }

        if (!updated)
        {
            return [];
        }

        var formatted = rootNode.ToJsonString(IndentedJsonOptions) + Environment.NewLine;
        await File.WriteAllTextAsync(packageJsonFullPath, formatted, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
            .ConfigureAwait(false);

        var relativePath = Path.GetRelativePath(canonicalRepoRoot, packageJsonFullPath).Replace('\\', '/');
        return [relativePath];
    }

    private static string? ResolveNpmPackageJsonPath(string canonicalRepoRoot, string? primaryManifestFile)
    {
        if (!string.IsNullOrWhiteSpace(primaryManifestFile))
        {
            var normalized = primaryManifestFile.Replace('\\', '/').TrimStart('/');
            var candidateRelative = normalized.EndsWith("package.json", StringComparison.OrdinalIgnoreCase)
                ? normalized
                : Path.Combine(Path.GetDirectoryName(normalized) ?? string.Empty, "package.json");

            if (RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, candidateRelative, out var fullPath, out _) &&
                File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        if (RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, "package.json", out var rootPackageJson, out _) &&
            File.Exists(rootPackageJson))
        {
            return rootPackageJson;
        }

        return null;
    }

    private static string ApplyNpmVersionRangePrefix(string existingSpec, string targetVersion)
    {
        var trimmed = existingSpec.Trim();
        var match = NpmRangePrefixRegex().Match(trimmed);
        if (match.Success)
        {
            return $"{match.Groups["prefix"].Value}{targetVersion}";
        }

        return targetVersion;
    }

    private static async Task<IReadOnlyList<string>> UpdateNuGetManifestAsync(
        string canonicalRepoRoot,
        string? primaryManifestFile,
        PackageAnalysisResult pkg,
        string targetVersion,
        CancellationToken cancellationToken)
    {
        var csprojFullPath = ResolveCsprojPath(canonicalRepoRoot, primaryManifestFile);
        if (csprojFullPath is null)
        {
            throw new InvalidOperationException(
                "Could not locate the .csproj file in the local repository to apply the update.");
        }

        var csprojText = await File.ReadAllTextAsync(csprojFullPath, cancellationToken).ConfigureAwait(false);
        var csprojDoc = XDocument.Parse(csprojText, LoadOptions.PreserveWhitespace);

        var modifiedFiles = new List<string>();
        var matchedReference = false;
        var updatedInCsproj = false;

        foreach (var element in csprojDoc.Descendants().Where(e =>
                     string.Equals(e.Name.LocalName, "PackageReference", StringComparison.OrdinalIgnoreCase)))
        {
            var includeAttr = element.Attributes().FirstOrDefault(a =>
                string.Equals(a.Name.LocalName, "Include", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Name.LocalName, "Update", StringComparison.OrdinalIgnoreCase));

            if (includeAttr is null ||
                !string.Equals(includeAttr.Value.Trim(), pkg.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matchedReference = true;

            var versionAttr = element.Attributes().FirstOrDefault(a =>
                string.Equals(a.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase));
            if (versionAttr is not null)
            {
                versionAttr.Value = targetVersion;
                updatedInCsproj = true;
                continue;
            }

            var versionChild = element.Elements().FirstOrDefault(e =>
                string.Equals(e.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase));
            if (versionChild is not null)
            {
                versionChild.Value = targetVersion;
                updatedInCsproj = true;
            }
        }

        if (updatedInCsproj)
        {
            await SaveXDocumentAsync(csprojFullPath, csprojDoc, cancellationToken).ConfigureAwait(false);
            modifiedFiles.Add(Path.GetRelativePath(canonicalRepoRoot, csprojFullPath).Replace('\\', '/'));
            return modifiedFiles;
        }

        if (matchedReference || pkg.IsDirect)
        {
            var cpmPath = FindDirectoryPackagesProps(canonicalRepoRoot, Path.GetDirectoryName(csprojFullPath));
            if (cpmPath is not null)
            {
                var cpmUpdated = await UpdateDirectoryPackagesPropsAsync(
                    cpmPath,
                    pkg.Name,
                    targetVersion,
                    cancellationToken).ConfigureAwait(false);
                if (cpmUpdated)
                {
                    modifiedFiles.Add(Path.GetRelativePath(canonicalRepoRoot, cpmPath).Replace('\\', '/'));
                    return modifiedFiles;
                }
            }
        }

        return modifiedFiles;
    }

    private static async Task<bool> UpdateDirectoryPackagesPropsAsync(
        string cpmPath,
        string packageName,
        string targetVersion,
        CancellationToken cancellationToken)
    {
        var cpmText = await File.ReadAllTextAsync(cpmPath, cancellationToken).ConfigureAwait(false);
        var cpmDoc = XDocument.Parse(cpmText, LoadOptions.PreserveWhitespace);

        var updated = false;
        foreach (var element in cpmDoc.Descendants().Where(e =>
                     string.Equals(e.Name.LocalName, "PackageVersion", StringComparison.OrdinalIgnoreCase)))
        {
            var includeAttr = element.Attributes().FirstOrDefault(a =>
                string.Equals(a.Name.LocalName, "Include", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Name.LocalName, "Update", StringComparison.OrdinalIgnoreCase));

            if (includeAttr is null ||
                !string.Equals(includeAttr.Value.Trim(), packageName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var versionAttr = element.Attributes().FirstOrDefault(a =>
                string.Equals(a.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase));
            if (versionAttr is not null)
            {
                versionAttr.Value = targetVersion;
                updated = true;
                continue;
            }

            var versionChild = element.Elements().FirstOrDefault(e =>
                string.Equals(e.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase));
            if (versionChild is not null)
            {
                versionChild.Value = targetVersion;
                updated = true;
            }
        }

        if (updated)
        {
            await SaveXDocumentAsync(cpmPath, cpmDoc, cancellationToken).ConfigureAwait(false);
        }

        return updated;
    }

    private static async Task<IReadOnlyList<string>> UpdateDockerfileManifestAsync(
        string canonicalRepoRoot,
        string? primaryManifestFile,
        PackageAnalysisResult pkg,
        string targetVersion,
        CancellationToken cancellationToken)
    {
        if (!pkg.IsDirect)
        {
            return [];
        }

        var dockerFilePath = ResolveDockerfilePath(canonicalRepoRoot, primaryManifestFile);
        if (dockerFilePath is null)
        {
            throw new InvalidOperationException(
                "Could not locate the Dockerfile in the local repository to apply the update.");
        }

        var content = await File.ReadAllTextAsync(dockerFilePath, cancellationToken).ConfigureAwait(false);
        var escapedImage = Regex.Escape(pkg.Name);
        var fromPattern = new Regex(
            $@"^(?<prefix>\s*FROM\s+(?:--\S+\s+)*)(?<image>{escapedImage})(?::(?<tag>[^\s@]+))?(?<digest>@sha256:[a-fA-F0-9]+)?(?<suffix>(?:\s+AS\s+\S+)?\s*)$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

        var updated = false;
        var nextContent = fromPattern.Replace(content, match =>
        {
            updated = true;
            return $"{match.Groups["prefix"].Value}{match.Groups["image"].Value}:{targetVersion}{match.Groups["suffix"].Value}";
        });

        if (!updated)
        {
            return [];
        }

        await File.WriteAllTextAsync(
                dockerFilePath,
                nextContent,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken)
            .ConfigureAwait(false);

        var relativePath = Path.GetRelativePath(canonicalRepoRoot, dockerFilePath).Replace('\\', '/');
        return [relativePath];
    }

    private static string? ResolveDockerfilePath(string canonicalRepoRoot, string? primaryManifestFile)
    {
        if (!string.IsNullOrWhiteSpace(primaryManifestFile))
        {
            var normalized = primaryManifestFile.Replace('\\', '/').TrimStart('/');
            if (RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, normalized, out var directPath, out _) &&
                File.Exists(directPath))
            {
                return directPath;
            }
        }

        if (RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, "Dockerfile", out var rootDockerfile, out _) &&
            File.Exists(rootDockerfile))
        {
            return rootDockerfile;
        }

        return null;
    }

    private static string? ResolveCsprojPath(string canonicalRepoRoot, string? primaryManifestFile)
    {
        if (!string.IsNullOrWhiteSpace(primaryManifestFile))
        {
            var normalized = primaryManifestFile.Replace('\\', '/').TrimStart('/');
            if (RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, normalized, out var directPath, out _) &&
                File.Exists(directPath) &&
                directPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                return directPath;
            }

            var targetFileName = Path.GetFileName(normalized);
            if (!string.IsNullOrWhiteSpace(targetFileName) &&
                targetFileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var found = FindFileByNameInRepo(canonicalRepoRoot, targetFileName);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static string? FindFileByNameInRepo(string canonicalRepoRoot, string targetFileName)
    {
        var pending = new Queue<string>();
        pending.Enqueue(canonicalRepoRoot);

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    if (!RepoPathGuard.IsIgnoredDirectory(name) &&
                        !RepoPathGuard.IsReparsePointOrSymlink(new DirectoryInfo(entry)))
                    {
                        pending.Enqueue(entry);
                    }
                }
                else if (string.Equals(name, targetFileName, StringComparison.OrdinalIgnoreCase) &&
                         !RepoPathGuard.IsReparsePointOrSymlink(new FileInfo(entry)))
                {
                    return entry;
                }
            }
        }

        return null;
    }

    private static string? FindDirectoryPackagesProps(string canonicalRepoRoot, string? startDirectory)
    {
        var current = startDirectory;
        var normalizedRoot = Path.TrimEndingDirectorySeparator(canonicalRepoRoot);

        while (!string.IsNullOrWhiteSpace(current))
        {
            var normalizedCurrent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
            var isAtRoot = string.Equals(normalizedCurrent, normalizedRoot, StringComparison.OrdinalIgnoreCase);
            if (!isAtRoot && !RepoPathGuard.IsUnderRoot(canonicalRepoRoot, normalizedCurrent))
            {
                break;
            }

            var candidate = Path.Combine(normalizedCurrent, "Directory.Packages.props");
            if (File.Exists(candidate) && !RepoPathGuard.IsReparsePointOrSymlink(new FileInfo(candidate)))
            {
                return candidate;
            }

            if (isAtRoot)
            {
                break;
            }

            current = Path.GetDirectoryName(normalizedCurrent);
        }

        return null;
    }

    private static async Task SaveXDocumentAsync(
        string fullPath,
        XDocument document,
        CancellationToken cancellationToken)
    {
        var content = document.Declaration is not null
            ? $"{document.Declaration}{Environment.NewLine}{document}"
            : document.ToString(SaveOptions.DisableFormatting);

        await File.WriteAllTextAsync(
                fullPath,
                content,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private PackageAnalysisResult BuildUpdatedPackageResult(
        PackageAnalysisResult existing,
        string newCurrentVersion,
        string? targetRuntime)
    {
        var jump = _scoringEngine.ComputeSemVerJump(newCurrentVersion, existing.LatestVersion);
        var isUpToDate = jump == SemVerJump.None;

        var remainingAdvisories = isUpToDate ? [] : existing.SecurityAdvisories;
        var remainingBreaking = isUpToDate ? [] : existing.BreakingChanges;

        var scoring = _scoringEngine.Score(new RiskScoringInput(
            PackageName: existing.Name,
            CurrentVersion: newCurrentVersion,
            LatestVersion: existing.LatestVersion,
            LatestCompatibleVersion: existing.LatestCompatibleVersion ?? existing.LatestVersion,
            IsDirect: existing.IsDirect,
            Scope: existing.Scope,
            TargetRuntime: targetRuntime,
            SecurityAdvisories: remainingAdvisories,
            BreakingChanges: remainingBreaking,
            UsageLocations: existing.UsageLocations,
            IsRuntimeIncompatible: null));

        return existing with
        {
            CurrentVersion = newCurrentVersion,
            SemVerJump = scoring.SemVerJump,
            RiskLevel = scoring.RiskLevel,
            RiskScore = scoring.RiskScore,
            RiskFactors = scoring.RiskFactors,
            SecurityAdvisories = remainingAdvisories,
            BreakingChanges = remainingBreaking
        };
    }

    private static AnalysisResponse RebuildAnalysisResponse(
        AnalysisResponse original,
        Dictionary<string, PackageAnalysisResult> updatedPackageMap)
    {
        if (updatedPackageMap.Count == 0)
        {
            return original;
        }

        var nextPackages = original.Packages
            .Select(pkg => updatedPackageMap.TryGetValue(pkg.Id, out var updated) ? updated : pkg)
            .ToList();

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

    private static AnalysisSummary ComputeSummary(IReadOnlyList<PackageAnalysisResult> packages)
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

    [GeneratedRegex(@"^(?<prefix>\^|~|>=|<=|>|<|=)\s*\d", RegexOptions.CultureInvariant)]
    private static partial Regex NpmRangePrefixRegex();
}
