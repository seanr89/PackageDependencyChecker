using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.RepoScanner;
using DepAnalyzer.Api.Services.Scoring;
using Microsoft.Extensions.DependencyInjection;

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

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly IRiskScoringEngine _scoringEngine;
    private readonly IUpdateRollbackStore? _rollbackStore;
    private readonly IPostUpdateVerificationService? _verificationService;

    public PackageUpdaterService(IRiskScoringEngine scoringEngine)
        : this(scoringEngine, rollbackStore: null, verificationService: null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public PackageUpdaterService(
        IRiskScoringEngine scoringEngine,
        IUpdateRollbackStore? rollbackStore,
        IPostUpdateVerificationService? verificationService)
    {
        ArgumentNullException.ThrowIfNull(scoringEngine);
        _scoringEngine = scoringEngine;
        _rollbackStore = rollbackStore;
        _verificationService = verificationService;
    }

    public async Task<PackageUpdatePreviewResponse> PreviewUpdatesAsync(
        AnalysisResponse analysis,
        PackageUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        var staged = await StageUpdatesAsync(analysis, request, cancellationToken).ConfigureAwait(false);
        return new PackageUpdatePreviewResponse(
            Results: staged.Results,
            FileDiffs: staged.FileDiffs,
            HasChanges: staged.FileDiffs.Count > 0);
    }

    public async Task<PackageUpdateResponse> UpdatePackagesAsync(
        AnalysisResponse analysis,
        PackageUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        var staged = await StageUpdatesAsync(analysis, request, cancellationToken).ConfigureAwait(false);
        var modifiedBuffers = staged.Buffers.Values
            .Where(b => b.IsModified)
            .ToList();

        string? rollbackId = null;
        if (modifiedBuffers.Count > 0)
        {
            var fileEntries = await CaptureRollbackEntriesAsync(
                staged.CanonicalRepoRoot,
                modifiedBuffers,
                cancellationToken).ConfigureAwait(false);

            foreach (var buffer in modifiedBuffers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await File.WriteAllTextAsync(buffer.FullPath, buffer.CurrentContent, Utf8NoBom, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (_rollbackStore is not null)
            {
                var snapshot = new UpdateRollbackSnapshot(
                    RollbackId: string.Empty,
                    AnalysisId: analysis.AnalysisId,
                    CanonicalRepoRoot: staged.CanonicalRepoRoot,
                    PreUpdateAnalysis: analysis,
                    ModifiedFiles: modifiedBuffers.Select(b => b.RelativePath).ToList(),
                    UpdatedPackageIds: staged.UpdatedPackageMap.Keys.ToList(),
                    FileEntries: fileEntries,
                    CreatedAtUtc: DateTimeOffset.UtcNow);
                rollbackId = _rollbackStore.Save(snapshot);
            }
        }

        var nextPackages = analysis.Packages
            .Select(pkg => staged.UpdatedPackageMap.TryGetValue(pkg.Id, out var updated) ? updated : pkg)
            .ToList();

        var updatedAnalysis = staged.UpdatedPackageMap.Count > 0
            ? AnalysisSummaryRebuilder.Rebuild(analysis, nextPackages)
            : analysis;

        PostUpdateVerificationResult? verificationResult = null;
        if (request.Verification?.HasAnyEnabled == true &&
            _verificationService is not null &&
            modifiedBuffers.Count > 0)
        {
            var verifyResponse = await _verificationService.VerifyAndRefreshAsync(
                updatedAnalysis,
                modifiedBuffers.Select(b => b.RelativePath).ToList(),
                staged.UpdatedPackageMap.Keys.ToList(),
                request.Verification,
                rollbackId,
                cancellationToken).ConfigureAwait(false);

            verificationResult = verifyResponse.Verification;
            updatedAnalysis = verifyResponse.Analysis;
        }

        return new PackageUpdateResponse(
            Results: staged.Results,
            Analysis: updatedAnalysis,
            FileDiffs: staged.FileDiffs,
            RollbackId: rollbackId,
            Verification: verificationResult);
    }

    public async Task<PackageUpdateRollbackResponse> RollbackUpdateAsync(
        AnalysisResponse analysis,
        PackageUpdateRollbackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RollbackId))
        {
            throw new ArgumentException("rollbackId is required.", nameof(request));
        }

        if (_rollbackStore is null ||
            !_rollbackStore.TryTake(analysis.AnalysisId, request.RollbackId, out var snapshot))
        {
            throw new KeyNotFoundException(
                $"No rollback snapshot '{request.RollbackId}' was found for analysis '{analysis.AnalysisId}'. It may have expired or already been reverted.");
        }

        var canonicalRepoRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(snapshot.CanonicalRepoRoot);
        var restoredFiles = new List<string>();
        var removedFiles = new List<string>();

        foreach (var entry in snapshot.FileEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, entry.RelativePath, out var fullPath, out var rejectReason))
            {
                throw new InvalidOperationException(
                    $"Cannot rollback '{entry.RelativePath}': {rejectReason}");
            }

            if (File.Exists(fullPath) && RepoPathGuard.IsReparsePointOrSymlink(new FileInfo(fullPath)))
            {
                throw new InvalidOperationException(
                    $"Cannot rollback '{entry.RelativePath}': target file is a symlink or reparse point.");
            }

            if (entry.Existed)
            {
                if (entry.OriginalBytes is null)
                {
                    continue;
                }

                await File.WriteAllBytesAsync(fullPath, entry.OriginalBytes, cancellationToken)
                    .ConfigureAwait(false);
                restoredFiles.Add(entry.RelativePath);
            }
            else if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
                removedFiles.Add(entry.RelativePath);
            }
        }

        var totalAffected = restoredFiles.Count + removedFiles.Count;
        var message = totalAffected == 0
            ? "No files needed to be restored."
            : $"Reverted {restoredFiles.Count} modified file(s)" +
              (removedFiles.Count > 0 ? $" and removed {removedFiles.Count} generated file(s)." : ".");

        return new PackageUpdateRollbackResponse(
            RollbackId: snapshot.RollbackId,
            RestoredFiles: restoredFiles,
            RemovedFiles: removedFiles,
            Analysis: snapshot.PreUpdateAnalysis,
            Message: message);
    }

    private async Task<StagedUpdateBatch> StageUpdatesAsync(
        AnalysisResponse analysis,
        PackageUpdateRequest request,
        CancellationToken cancellationToken)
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
        var buffers = new Dictionary<string, FileEditBuffer>(RepoPathGuard.PathComparer);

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
                    Ecosystem.Npm => await StageNpmManifestAsync(
                        canonicalRepoRoot,
                        targetManifestFile,
                        pkg,
                        resolvedTargetVersion,
                        buffers,
                        cancellationToken).ConfigureAwait(false),
                    Ecosystem.NuGet => await StageNuGetManifestAsync(
                        canonicalRepoRoot,
                        targetManifestFile,
                        pkg,
                        resolvedTargetVersion,
                        buffers,
                        cancellationToken).ConfigureAwait(false),
                    Ecosystem.Docker => await StageDockerfileManifestAsync(
                        canonicalRepoRoot,
                        targetManifestFile,
                        pkg,
                        resolvedTargetVersion,
                        buffers,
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

        var fileDiffs = new List<ManifestFileDiff>();
        foreach (var buffer in buffers.Values)
        {
            if (!buffer.IsModified)
            {
                continue;
            }

            var diff = ManifestDiffBuilder.BuildDiff(
                buffer.RelativePath,
                buffer.Ecosystem,
                buffer.OriginalContent,
                buffer.CurrentContent);

            if (diff is not null)
            {
                fileDiffs.Add(diff);
            }
        }

        return new StagedUpdateBatch(canonicalRepoRoot, results, updatedPackageMap, buffers, fileDiffs);
    }

    private static async Task<List<FileRollbackEntry>> CaptureRollbackEntriesAsync(
        string canonicalRepoRoot,
        IReadOnlyList<FileEditBuffer> modifiedBuffers,
        CancellationToken cancellationToken)
    {
        var entries = new List<FileRollbackEntry>();
        var seenRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var buffer in modifiedBuffers)
        {
            if (!seenRelPaths.Add(buffer.RelativePath))
            {
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(buffer.FullPath, cancellationToken).ConfigureAwait(false);
            entries.Add(new FileRollbackEntry(buffer.RelativePath, Existed: true, OriginalBytes: bytes));
        }

        // Also snapshot companion lockfiles so rollback reverts post-update lockfile sync.
        foreach (var buffer in modifiedBuffers)
        {
            var dir = Path.GetDirectoryName(buffer.FullPath);
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            if (buffer.Ecosystem == Ecosystem.Npm)
            {
                await TryCaptureCompanionFileAsync(
                    canonicalRepoRoot,
                    Path.Combine(dir, "package-lock.json"),
                    seenRelPaths,
                    entries,
                    cancellationToken).ConfigureAwait(false);

                var rootLock = Path.Combine(canonicalRepoRoot, "package-lock.json");
                if (!string.Equals(Path.GetFullPath(rootLock), Path.GetFullPath(Path.Combine(dir, "package-lock.json")), RepoPathGuard.PathComparison) &&
                    File.Exists(rootLock))
                {
                    await TryCaptureCompanionFileAsync(
                        canonicalRepoRoot,
                        rootLock,
                        seenRelPaths,
                        entries,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            else if (buffer.Ecosystem == Ecosystem.NuGet &&
                     buffer.FullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                await TryCaptureCompanionFileAsync(
                    canonicalRepoRoot,
                    Path.Combine(dir, "packages.lock.json"),
                    seenRelPaths,
                    entries,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return entries;
    }

    private static async Task TryCaptureCompanionFileAsync(
        string canonicalRepoRoot,
        string fullPath,
        HashSet<string> seenRelPaths,
        List<FileRollbackEntry> entries,
        CancellationToken cancellationToken)
    {
        var relPath = RepoPathGuard.ToRelativeNormalizedPath(canonicalRepoRoot, fullPath);
        if (!RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, relPath, out var safePath, out _))
        {
            return;
        }

        if (!seenRelPaths.Add(relPath))
        {
            return;
        }

        if (!File.Exists(safePath))
        {
            entries.Add(new FileRollbackEntry(relPath, Existed: false, OriginalBytes: null));
            return;
        }

        var info = new FileInfo(safePath);
        if (RepoPathGuard.IsReparsePointOrSymlink(info) ||
            info.Length > UpdateRollbackStore.MaxSnapshotFileSizeBytes)
        {
            return;
        }

        var bytes = await File.ReadAllBytesAsync(safePath, cancellationToken).ConfigureAwait(false);
        entries.Add(new FileRollbackEntry(relPath, Existed: true, OriginalBytes: bytes));
    }

    private static async Task<FileEditBuffer> LoadBufferAsync(
        string canonicalRepoRoot,
        string fullPath,
        Ecosystem ecosystem,
        Dictionary<string, FileEditBuffer> buffers,
        CancellationToken cancellationToken)
    {
        var normalizedFullPath = Path.GetFullPath(fullPath);
        if (buffers.TryGetValue(normalizedFullPath, out var existing))
        {
            return existing;
        }

        var fileInfo = new FileInfo(normalizedFullPath);
        if (RepoPathGuard.IsReparsePointOrSymlink(fileInfo))
        {
            throw new InvalidOperationException(
                $"Refusing to modify symlink or reparse point: '{RepoPathGuard.ToRelativeNormalizedPath(canonicalRepoRoot, normalizedFullPath)}'.");
        }

        var raw = await File.ReadAllTextAsync(normalizedFullPath, cancellationToken).ConfigureAwait(false);
        var relPath = RepoPathGuard.ToRelativeNormalizedPath(canonicalRepoRoot, normalizedFullPath);
        var buffer = new FileEditBuffer(normalizedFullPath, relPath, ecosystem, raw, raw);
        buffers[normalizedFullPath] = buffer;
        return buffer;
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

    private static async Task<IReadOnlyList<string>> StageNpmManifestAsync(
        string canonicalRepoRoot,
        string? primaryManifestFile,
        PackageAnalysisResult pkg,
        string targetVersion,
        Dictionary<string, FileEditBuffer> buffers,
        CancellationToken cancellationToken)
    {
        var packageJsonFullPath = ResolveNpmPackageJsonPath(canonicalRepoRoot, primaryManifestFile);
        if (packageJsonFullPath is null)
        {
            throw new InvalidOperationException(
                "Could not locate package.json in the local repository to apply the update.");
        }

        var buffer = await LoadBufferAsync(canonicalRepoRoot, packageJsonFullPath, Ecosystem.Npm, buffers, cancellationToken)
            .ConfigureAwait(false);

        var rootNode = JsonNode.Parse(buffer.CurrentContent) as JsonObject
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

        buffer.CurrentContent = rootNode.ToJsonString(IndentedJsonOptions) + Environment.NewLine;
        return [buffer.RelativePath];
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

    private static async Task<IReadOnlyList<string>> StageNuGetManifestAsync(
        string canonicalRepoRoot,
        string? primaryManifestFile,
        PackageAnalysisResult pkg,
        string targetVersion,
        Dictionary<string, FileEditBuffer> buffers,
        CancellationToken cancellationToken)
    {
        var csprojFullPath = ResolveCsprojPath(canonicalRepoRoot, primaryManifestFile);
        if (csprojFullPath is null)
        {
            throw new InvalidOperationException(
                "Could not locate the .csproj file in the local repository to apply the update.");
        }

        var csprojBuffer = await LoadBufferAsync(canonicalRepoRoot, csprojFullPath, Ecosystem.NuGet, buffers, cancellationToken)
            .ConfigureAwait(false);
        var csprojDoc = XDocument.Parse(csprojBuffer.CurrentContent, LoadOptions.PreserveWhitespace);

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
            csprojBuffer.CurrentContent = RenderXDocument(csprojDoc);
            modifiedFiles.Add(csprojBuffer.RelativePath);
            return modifiedFiles;
        }

        if (matchedReference || pkg.IsDirect)
        {
            var cpmPath = FindDirectoryPackagesProps(canonicalRepoRoot, Path.GetDirectoryName(csprojFullPath));
            if (cpmPath is not null)
            {
                var cpmBuffer = await LoadBufferAsync(canonicalRepoRoot, cpmPath, Ecosystem.NuGet, buffers, cancellationToken)
                    .ConfigureAwait(false);
                var cpmDoc = XDocument.Parse(cpmBuffer.CurrentContent, LoadOptions.PreserveWhitespace);

                if (UpdateDirectoryPackagesPropsDoc(cpmDoc, pkg.Name, targetVersion))
                {
                    cpmBuffer.CurrentContent = RenderXDocument(cpmDoc);
                    modifiedFiles.Add(cpmBuffer.RelativePath);
                    return modifiedFiles;
                }
            }
        }

        return modifiedFiles;
    }

    private static bool UpdateDirectoryPackagesPropsDoc(
        XDocument cpmDoc,
        string packageName,
        string targetVersion)
    {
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

        return updated;
    }

    private static async Task<IReadOnlyList<string>> StageDockerfileManifestAsync(
        string canonicalRepoRoot,
        string? primaryManifestFile,
        PackageAnalysisResult pkg,
        string targetVersion,
        Dictionary<string, FileEditBuffer> buffers,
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

        var buffer = await LoadBufferAsync(canonicalRepoRoot, dockerFilePath, Ecosystem.Docker, buffers, cancellationToken)
            .ConfigureAwait(false);
        var escapedImage = Regex.Escape(pkg.Name);
        var fromPattern = new Regex(
            $@"^(?<prefix>\s*FROM\s+(?:--\S+\s+)*)(?<image>{escapedImage})(?::(?<tag>[^\s@]+))?(?<digest>@sha256:[a-fA-F0-9]+)?(?<suffix>(?:\s+AS\s+\S+)?\s*)$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

        var updated = false;
        var nextContent = fromPattern.Replace(buffer.CurrentContent, match =>
        {
            updated = true;
            return $"{match.Groups["prefix"].Value}{match.Groups["image"].Value}:{targetVersion}{match.Groups["suffix"].Value}";
        });

        if (!updated)
        {
            return [];
        }

        buffer.CurrentContent = nextContent;
        return [buffer.RelativePath];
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
            var isAtRoot = string.Equals(normalizedCurrent, normalizedRoot, RepoPathGuard.PathComparison);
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

    private static string RenderXDocument(XDocument document) =>
        document.Declaration is not null
            ? $"{document.Declaration}{Environment.NewLine}{document}"
            : document.ToString(SaveOptions.DisableFormatting);

    private PackageAnalysisResult BuildUpdatedPackageResult(
        PackageAnalysisResult existing,
        string newCurrentVersion,
        string? targetRuntime)
    {
        var jump = _scoringEngine.ComputeSemVerJump(newCurrentVersion, existing.LatestVersion);
        var isUpToDate = jump == SemVerJump.None;

        var remainingAdvisories = isUpToDate
            ? []
            : existing.SecurityAdvisories
                .Where(adv =>
                    string.IsNullOrWhiteSpace(adv.FixedInVersion) ||
                    _scoringEngine.ComputeSemVerJump(newCurrentVersion, adv.FixedInVersion) != SemVerJump.None)
                .ToList();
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

    private sealed class FileEditBuffer(
        string fullPath,
        string relativePath,
        Ecosystem ecosystem,
        string originalContent,
        string currentContent)
    {
        public string FullPath { get; } = fullPath;
        public string RelativePath { get; } = relativePath;
        public Ecosystem Ecosystem { get; } = ecosystem;
        public string OriginalContent { get; } = originalContent;
        public string CurrentContent { get; set; } = currentContent;
        public bool IsModified => !string.Equals(OriginalContent, CurrentContent, StringComparison.Ordinal);
    }

    private sealed record StagedUpdateBatch(
        string CanonicalRepoRoot,
        List<PackageUpdateItemResult> Results,
        Dictionary<string, PackageAnalysisResult> UpdatedPackageMap,
        Dictionary<string, FileEditBuffer> Buffers,
        List<ManifestFileDiff> FileDiffs);

    [GeneratedRegex(@"^(?<prefix>\^|~|>=|<=|>|<|=)\s*\d", RegexOptions.CultureInvariant)]
    private static partial Regex NpmRangePrefixRegex();
}
