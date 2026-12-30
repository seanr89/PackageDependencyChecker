using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.RepoScanner;

public sealed partial class RepoDiscoveryService : IRepoDiscoveryService
{
    private const string PackageJsonFileName = "package.json";
    private const string PackageLockFileName = "package-lock.json";
    private const string YarnLockFileName = "yarn.lock";
    private const string PnpmWorkspaceFileName = "pnpm-workspace.yaml";
    private const string CpmFileName = "Directory.Packages.props";
    private const string NuGetLockFileName = "packages.lock.json";
    private const string CsprojExtension = ".csproj";
    private const string SlnExtension = ".sln";
    private const string SlnxExtension = ".slnx";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private readonly AnalyzerOptions _options;

    public RepoDiscoveryService(IOptions<AnalyzerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? new AnalyzerOptions();
    }

    public Task<RepoDiscoveryResponse> DiscoverAsync(
        string repoPath,
        CancellationToken cancellationToken = default)
    {
        var canonicalRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(repoPath);
        var maxFiles = Math.Max(0, _options.MaxFilesToScan);
        var maxFileSizeBytes = Math.Max(0L, _options.MaxFileSizeBytes);

        var warnings = new List<string>();
        var npmDirectories = new Dictionary<string, NpmDirectoryEntry>(RepoPathGuard.PathComparer);
        var csprojFiles = new List<FileInfo>();
        var nuGetLockByDir = new Dictionary<string, FileInfo>(RepoPathGuard.PathComparer);
        var dockerFiles = new List<FileInfo>();
        var slnFiles = new List<FileInfo>();
        var slnxFiles = new List<FileInfo>();
        var pnpmWorkspaceFiles = new List<FileInfo>();
        var yarnLockDirs = new HashSet<string>(RepoPathGuard.PathComparer);

        var enumeration = RepoPathGuard.EnumerateFilesSafely(canonicalRoot, maxFiles, cancellationToken);
        foreach (var file in enumeration.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileName = file.Name;
            var dirPath = file.DirectoryName;
            if (string.IsNullOrEmpty(dirPath))
            {
                continue;
            }

            if (string.Equals(fileName, PackageLockFileName, StringComparison.OrdinalIgnoreCase))
            {
                var entry = GetOrCreateNpmEntry(npmDirectories, dirPath);
                entry.PackageLock = file;
                WarnIfOversized(file, canonicalRoot, maxFileSizeBytes, warnings);
            }
            else if (string.Equals(fileName, PackageJsonFileName, StringComparison.OrdinalIgnoreCase))
            {
                var entry = GetOrCreateNpmEntry(npmDirectories, dirPath);
                entry.PackageJson = file;
                WarnIfOversized(file, canonicalRoot, maxFileSizeBytes, warnings);
            }
            else if (string.Equals(fileName, YarnLockFileName, StringComparison.OrdinalIgnoreCase))
            {
                yarnLockDirs.Add(dirPath);
            }
            else if (string.Equals(fileName, PnpmWorkspaceFileName, StringComparison.OrdinalIgnoreCase))
            {
                pnpmWorkspaceFiles.Add(file);
            }
            else if (fileName.EndsWith(CsprojExtension, StringComparison.OrdinalIgnoreCase))
            {
                csprojFiles.Add(file);
                WarnIfOversized(file, canonicalRoot, maxFileSizeBytes, warnings);
            }
            else if (fileName.EndsWith(SlnExtension, StringComparison.OrdinalIgnoreCase))
            {
                slnFiles.Add(file);
            }
            else if (fileName.EndsWith(SlnxExtension, StringComparison.OrdinalIgnoreCase))
            {
                slnxFiles.Add(file);
            }
            else if (string.Equals(fileName, NuGetLockFileName, StringComparison.OrdinalIgnoreCase))
            {
                nuGetLockByDir[dirPath] = file;
            }
            else if (DockerfileFileHelper.IsDockerfileName(fileName))
            {
                dockerFiles.Add(file);
                WarnIfOversized(file, canonicalRoot, maxFileSizeBytes, warnings);
            }
        }

        if (enumeration.Truncated)
        {
            warnings.Add(
                $"Repository discovery stopped after scanning {maxFiles} files (MaxFilesToScan limit). Some manifests may not be listed.");
        }

        var manifests = new List<DiscoveredManifest>();
        var rootFolderName = Path.GetFileName(canonicalRoot);
        if (string.IsNullOrEmpty(rootFolderName))
        {
            rootFolderName = canonicalRoot;
        }

        foreach (var (dirPath, entry) in npmDirectories)
        {
            var primary = entry.PackageLock ?? entry.PackageJson;
            if (primary is null)
            {
                continue;
            }

            var primaryRel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, primary.FullName);
            var supporting = new List<string>();
            var hasLockfile = entry.PackageLock is not null;

            if (entry.PackageLock is not null && entry.PackageJson is not null)
            {
                supporting.Add(RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, entry.PackageJson.FullName));
            }

            var dirRel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, dirPath);
            var displayName = dirRel == "."
                ? rootFolderName
                : dirRel;

            manifests.Add(new DiscoveredManifest(
                Id: ComputeManifestId(Ecosystem.Npm, primaryRel),
                Ecosystem: Ecosystem.Npm,
                DisplayName: displayName,
                PrimaryFile: primaryRel,
                SupportingFiles: supporting,
                HasLockfile: hasLockfile));
        }

        foreach (var csproj in csprojFiles)
        {
            var primaryRel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, csproj.FullName);
            var supporting = new List<string>();
            var hasLockfile = false;

            var dirPath = csproj.DirectoryName;
            if (!string.IsNullOrEmpty(dirPath))
            {
                var cpmFile = FindNearestAncestorFile(canonicalRoot, dirPath, CpmFileName);
                if (cpmFile is not null)
                {
                    supporting.Add(RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, cpmFile.FullName));
                }

                if (nuGetLockByDir.TryGetValue(dirPath, out var lockFile))
                {
                    supporting.Add(RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, lockFile.FullName));
                    hasLockfile = true;
                }
            }

            var displayName = Path.GetFileNameWithoutExtension(csproj.Name);
            manifests.Add(new DiscoveredManifest(
                Id: ComputeManifestId(Ecosystem.NuGet, primaryRel),
                Ecosystem: Ecosystem.NuGet,
                DisplayName: displayName,
                PrimaryFile: primaryRel,
                SupportingFiles: supporting,
                HasLockfile: hasLockfile));
        }

        foreach (var dockerFile in dockerFiles)
        {
            var primaryRel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, dockerFile.FullName);
            manifests.Add(new DiscoveredManifest(
                Id: ComputeManifestId(Ecosystem.Docker, primaryRel),
                Ecosystem: Ecosystem.Docker,
                DisplayName: primaryRel,
                PrimaryFile: primaryRel,
                SupportingFiles: [],
                HasLockfile: false));
        }

        manifests.Sort(static (a, b) =>
        {
            var ecoCmp = a.Ecosystem.CompareTo(b.Ecosystem);
            return ecoCmp != 0
                ? ecoCmp
                : StringComparer.OrdinalIgnoreCase.Compare(a.PrimaryFile, b.PrimaryFile);
        });

        var workspaces = DiscoverWorkspaces(
            canonicalRoot,
            rootFolderName,
            maxFileSizeBytes,
            manifests,
            npmDirectories,
            slnFiles,
            slnxFiles,
            pnpmWorkspaceFiles,
            yarnLockDirs,
            cancellationToken);

        return Task.FromResult(new RepoDiscoveryResponse(canonicalRoot, manifests, warnings, workspaces));
    }

    public async Task<LoadedRepoManifest> LoadManifestAsync(
        string repoPath,
        string manifestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestId);

        var discovery = await DiscoverAsync(repoPath, cancellationToken);
        var manifest = discovery.Manifests.FirstOrDefault(m =>
            string.Equals(m.Id, manifestId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException(
                $"Manifest '{manifestId}' was not found in '{discovery.RepoPath}'.");

        var maxFileSizeBytes = Math.Max(0L, _options.MaxFileSizeBytes);
        return await LoadManifestFilesAsync(discovery.RepoPath, manifest, maxFileSizeBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<LoadedRepoManifestBatch> LoadManifestsAsync(
        string repoPath,
        IReadOnlyCollection<string> manifestIds,
        string? workspaceId = null,
        bool scanAll = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifestIds);

        var discovery = await DiscoverAsync(repoPath, cancellationToken).ConfigureAwait(false);
        var manifestsById = discovery.Manifests.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        string? workspaceName = null;

        if (scanAll)
        {
            if (discovery.Manifests.Count == 0)
            {
                throw new InvalidOperationException(
                    $"No supported manifests were found in '{discovery.RepoPath}'.");
            }

            foreach (var manifest in discovery.Manifests)
            {
                selectedIds.Add(manifest.Id);
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(workspaceId))
            {
                var workspace = discovery.Workspaces?.FirstOrDefault(w =>
                    string.Equals(w.Id, workspaceId.Trim(), StringComparison.Ordinal))
                    ?? throw new KeyNotFoundException(
                        $"Workspace '{workspaceId}' was not found in '{discovery.RepoPath}'.");

                workspaceName = workspace.DisplayName;
                foreach (var id in workspace.ManifestIds)
                {
                    if (manifestsById.ContainsKey(id))
                    {
                        selectedIds.Add(id);
                    }
                }
            }

            foreach (var rawId in manifestIds)
            {
                var id = rawId?.Trim();
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                if (!manifestsById.ContainsKey(id))
                {
                    throw new KeyNotFoundException(
                        $"Manifest '{id}' was not found in '{discovery.RepoPath}'.");
                }

                selectedIds.Add(id);
            }
        }

        if (selectedIds.Count == 0)
        {
            throw new InvalidOperationException(
                "No valid manifests were selected for analysis.");
        }

        var maxFileSizeBytes = Math.Max(0L, _options.MaxFileSizeBytes);
        var loadedManifests = new List<LoadedRepoManifest>(selectedIds.Count);
        var batchWarnings = new List<AnalysisWarning>();

        foreach (var manifest in discovery.Manifests)
        {
            if (!selectedIds.Contains(manifest.Id))
            {
                continue;
            }

            var loaded = await LoadManifestFilesAsync(discovery.RepoPath, manifest, maxFileSizeBytes, cancellationToken)
                .ConfigureAwait(false);
            loadedManifests.Add(loaded);
        }

        return new LoadedRepoManifestBatch(
            RepoPath: discovery.RepoPath,
            WorkspaceName: workspaceName,
            Manifests: loadedManifests,
            Warnings: batchWarnings);
    }

    private static async Task<LoadedRepoManifest> LoadManifestFilesAsync(
        string canonicalRoot,
        DiscoveredManifest manifest,
        long maxFileSizeBytes,
        CancellationToken cancellationToken)
    {
        var files = new List<ManifestFileInput>();
        var warnings = new List<AnalysisWarning>();

        var relativePaths = new List<string>(1 + manifest.SupportingFiles.Count)
        {
            manifest.PrimaryFile
        };
        relativePaths.AddRange(manifest.SupportingFiles);

        foreach (var relativePath in relativePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!RepoPathGuard.TryResolveSafeFile(canonicalRoot, relativePath, out var fullPath, out var rejectReason))
            {
                warnings.Add(new AnalysisWarning(
                    WarningCode.InvalidManifestPart,
                    AnalysisStage.Parsing,
                    $"Skipped manifest file '{relativePath}': {rejectReason}"));
                continue;
            }

            FileInfo fileInfo;
            try
            {
                fileInfo = new FileInfo(fullPath);
                if (!fileInfo.Exists)
                {
                    warnings.Add(new AnalysisWarning(
                        WarningCode.InvalidManifestPart,
                        AnalysisStage.Parsing,
                        $"Skipped manifest file '{relativePath}': file no longer exists."));
                    continue;
                }

                if (RepoPathGuard.IsReparsePointOrSymlink(fileInfo))
                {
                    warnings.Add(new AnalysisWarning(
                        WarningCode.InvalidManifestPart,
                        AnalysisStage.Parsing,
                        $"Skipped manifest file '{relativePath}': symlinks and reparse points are not allowed."));
                    continue;
                }

                if (fileInfo.Length > maxFileSizeBytes)
                {
                    warnings.Add(new AnalysisWarning(
                        WarningCode.InvalidManifestPart,
                        AnalysisStage.Parsing,
                        $"Skipped manifest file '{relativePath}': size ({fileInfo.Length} bytes) exceeds MaxFileSizeBytes ({maxFileSizeBytes} bytes)."));
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add(new AnalysisWarning(
                    WarningCode.InvalidManifestPart,
                    AnalysisStage.Parsing,
                    $"Skipped manifest file '{relativePath}': {ex.Message}"));
                continue;
            }

            try
            {
                var content = await File.ReadAllTextAsync(fullPath, cancellationToken);
                files.Add(new ManifestFileInput(relativePath, content));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add(new AnalysisWarning(
                    WarningCode.InvalidManifestPart,
                    AnalysisStage.Parsing,
                    $"Failed to read manifest file '{relativePath}': {ex.Message}"));
            }
        }

        return new LoadedRepoManifest(manifest, files, warnings);
    }

    internal static string ComputeWorkspaceId(WorkspaceKind kind, string normalizedRelativeRootFile)
    {
        var kindToken = kind switch
        {
            WorkspaceKind.DotNetSolution => "dotnet-solution",
            WorkspaceKind.NpmWorkspace => "npm-workspace",
            WorkspaceKind.PnpmWorkspace => "pnpm-workspace",
            WorkspaceKind.YarnWorkspace => "yarn-workspace",
            _ => kind.ToString().ToLowerInvariant()
        };
        var normalized = normalizedRelativeRootFile.Replace('\\', '/').ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"ws:{kindToken}:{normalized}"));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private static IReadOnlyList<DiscoveredWorkspace> DiscoverWorkspaces(
        string canonicalRoot,
        string rootFolderName,
        long maxFileSizeBytes,
        IReadOnlyList<DiscoveredManifest> manifests,
        Dictionary<string, NpmDirectoryEntry> npmDirectories,
        List<FileInfo> slnFiles,
        List<FileInfo> slnxFiles,
        List<FileInfo> pnpmWorkspaceFiles,
        HashSet<string> yarnLockDirs,
        CancellationToken cancellationToken)
    {
        var workspaces = new List<DiscoveredWorkspace>();

        var nugetByPrimaryRel = new Dictionary<string, DiscoveredManifest>(StringComparer.OrdinalIgnoreCase);
        var npmByDirRel = new Dictionary<string, DiscoveredManifest>(StringComparer.OrdinalIgnoreCase);

        foreach (var manifest in manifests)
        {
            if (manifest.Ecosystem == Ecosystem.NuGet)
            {
                nugetByPrimaryRel[manifest.PrimaryFile] = manifest;
            }
            else if (manifest.Ecosystem == Ecosystem.Npm)
            {
                var dirRel = GetNormalizedParentDirectory(manifest.PrimaryFile);
                npmByDirRel[dirRel] = manifest;
            }
        }

        foreach (var slnFile in slnFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadSmallTextFile(slnFile, maxFileSizeBytes, out var content))
            {
                continue;
            }

            var rootFileRel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, slnFile.FullName);
            var slnDirRel = GetNormalizedParentDirectory(rootFileRel);
            var matchedIds = ExtractSlnManifestIds(canonicalRoot, slnDirRel, content, nugetByPrimaryRel);
            if (matchedIds.Count > 0)
            {
                workspaces.Add(new DiscoveredWorkspace(
                    Id: ComputeWorkspaceId(WorkspaceKind.DotNetSolution, rootFileRel),
                    Kind: WorkspaceKind.DotNetSolution,
                    DisplayName: Path.GetFileNameWithoutExtension(slnFile.Name),
                    RootFile: rootFileRel,
                    ManifestIds: matchedIds));
            }
        }

        foreach (var slnxFile in slnxFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadSmallTextFile(slnxFile, maxFileSizeBytes, out var content))
            {
                continue;
            }

            var rootFileRel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, slnxFile.FullName);
            var slnxDirRel = GetNormalizedParentDirectory(rootFileRel);
            var matchedIds = ExtractSlnxManifestIds(canonicalRoot, slnxDirRel, content, nugetByPrimaryRel);
            if (matchedIds.Count > 0)
            {
                workspaces.Add(new DiscoveredWorkspace(
                    Id: ComputeWorkspaceId(WorkspaceKind.DotNetSolution, rootFileRel),
                    Kind: WorkspaceKind.DotNetSolution,
                    DisplayName: Path.GetFileNameWithoutExtension(slnxFile.Name),
                    RootFile: rootFileRel,
                    ManifestIds: matchedIds));
            }
        }

        var pnpmWorkspaceDirs = new HashSet<string>(RepoPathGuard.PathComparer);
        foreach (var pnpmFile in pnpmWorkspaceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadSmallTextFile(pnpmFile, maxFileSizeBytes, out var content) ||
                string.IsNullOrEmpty(pnpmFile.DirectoryName))
            {
                continue;
            }

            var patterns = ParsePnpmWorkspacePatterns(content);
            if (patterns.Count == 0)
            {
                continue;
            }

            var rootFileRel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, pnpmFile.FullName);
            var wsDirRel = GetNormalizedParentDirectory(rootFileRel);
            var matchedIds = MatchNpmWorkspaceManifestIds(wsDirRel, patterns, npmByDirRel);
            if (matchedIds.Count > 0)
            {
                pnpmWorkspaceDirs.Add(pnpmFile.DirectoryName);
                var displayName = wsDirRel == "." ? rootFolderName : wsDirRel;
                workspaces.Add(new DiscoveredWorkspace(
                    Id: ComputeWorkspaceId(WorkspaceKind.PnpmWorkspace, rootFileRel),
                    Kind: WorkspaceKind.PnpmWorkspace,
                    DisplayName: displayName,
                    RootFile: rootFileRel,
                    ManifestIds: matchedIds));
            }
        }

        foreach (var (dirPath, entry) in npmDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.PackageJson is null || pnpmWorkspaceDirs.Contains(dirPath))
            {
                continue;
            }

            if (!TryReadSmallTextFile(entry.PackageJson, maxFileSizeBytes, out var content))
            {
                continue;
            }

            var patterns = ParsePackageJsonWorkspaces(content);
            if (patterns.Count == 0)
            {
                continue;
            }

            var rootFileRel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, entry.PackageJson.FullName);
            var wsDirRel = GetNormalizedParentDirectory(rootFileRel);
            var matchedIds = MatchNpmWorkspaceManifestIds(wsDirRel, patterns, npmByDirRel);
            if (matchedIds.Count > 0)
            {
                var kind = yarnLockDirs.Contains(dirPath)
                    ? WorkspaceKind.YarnWorkspace
                    : WorkspaceKind.NpmWorkspace;
                var displayName = wsDirRel == "." ? rootFolderName : wsDirRel;
                workspaces.Add(new DiscoveredWorkspace(
                    Id: ComputeWorkspaceId(kind, rootFileRel),
                    Kind: kind,
                    DisplayName: displayName,
                    RootFile: rootFileRel,
                    ManifestIds: matchedIds));
            }
        }

        workspaces.Sort(static (a, b) =>
        {
            var kindCmp = a.Kind.CompareTo(b.Kind);
            return kindCmp != 0
                ? kindCmp
                : StringComparer.OrdinalIgnoreCase.Compare(a.RootFile, b.RootFile);
        });

        return workspaces;
    }

    private static bool TryReadSmallTextFile(FileInfo file, long maxFileSizeBytes, out string content)
    {
        content = string.Empty;
        try
        {
            if (!file.Exists || RepoPathGuard.IsReparsePointOrSymlink(file) || file.Length > maxFileSizeBytes)
            {
                return false;
            }

            content = File.ReadAllText(file.FullName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<string> ExtractSlnManifestIds(
        string canonicalRoot,
        string slnDirRel,
        string content,
        Dictionary<string, DiscoveredManifest> nugetByPrimaryRel)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            foreach (Match match in SlnProjectRegex().Matches(content))
            {
                if (!match.Success)
                {
                    continue;
                }

                var rawProjectPath = match.Groups["path"].Value.Trim();
                if (!rawProjectPath.EndsWith(CsprojExtension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryResolveWorkspaceProjectManifest(
                        canonicalRoot,
                        slnDirRel,
                        rawProjectPath,
                        nugetByPrimaryRel,
                        out var manifest) &&
                    seen.Add(manifest.Id))
                {
                    ids.Add(manifest.Id);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Skip malformed solution file safely.
        }

        return ids;
    }

    private static List<string> ExtractSlnxManifestIds(
        string canonicalRoot,
        string slnxDirRel,
        string content,
        Dictionary<string, DiscoveredManifest> nugetByPrimaryRel)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var stringReader = new StringReader(content);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            var doc = XDocument.Load(xmlReader);

            foreach (var element in doc.Descendants())
            {
                if (!string.Equals(element.Name.LocalName, "Project", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var pathAttr = element.Attributes().FirstOrDefault(a =>
                    string.Equals(a.Name.LocalName, "Path", StringComparison.OrdinalIgnoreCase));
                var rawProjectPath = pathAttr?.Value.Trim();
                if (string.IsNullOrWhiteSpace(rawProjectPath) ||
                    !rawProjectPath.EndsWith(CsprojExtension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryResolveWorkspaceProjectManifest(
                        canonicalRoot,
                        slnxDirRel,
                        rawProjectPath,
                        nugetByPrimaryRel,
                        out var manifest) &&
                    seen.Add(manifest.Id))
                {
                    ids.Add(manifest.Id);
                }
            }
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            // Ignore malformed .slnx files.
        }

        return ids;
    }

    private static bool TryResolveWorkspaceProjectManifest(
        string canonicalRoot,
        string solutionDirRel,
        string rawProjectPath,
        Dictionary<string, DiscoveredManifest> nugetByPrimaryRel,
        out DiscoveredManifest manifest)
    {
        manifest = null!;
        var normalizedPath = rawProjectPath.Replace('\\', '/').Trim();
        var combinedRel = solutionDirRel == "."
            ? normalizedPath
            : $"{solutionDirRel}/{normalizedPath}";

        if (!RepoPathGuard.TryResolveSafeFile(canonicalRoot, combinedRel, out var fullPath, out _))
        {
            return false;
        }

        var relNormalized = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, fullPath);
        return nugetByPrimaryRel.TryGetValue(relNormalized, out manifest!);
    }

    private static List<string> ParsePackageJsonWorkspaces(string content)
    {
        var patterns = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("workspaces", out var wsElement))
            {
                return patterns;
            }

            if (wsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in wsElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            patterns.Add(val);
                        }
                    }
                }
            }
            else if (wsElement.ValueKind == JsonValueKind.Object &&
                     wsElement.TryGetProperty("packages", out var packagesElement) &&
                     packagesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in packagesElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            patterns.Add(val);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed package.json during workspace detection.
        }

        return patterns;
    }

    internal static List<string> ParsePnpmWorkspacePatterns(string content)
    {
        var patterns = new List<string>();
        var inPackagesBlock = false;
        var packagesIndent = -1;

        var lines = content.Split(['\r', '\n']);
        foreach (var rawLine in lines)
        {
            var trimmedStart = rawLine.TrimStart();
            if (string.IsNullOrWhiteSpace(trimmedStart) || trimmedStart.StartsWith('#'))
            {
                continue;
            }

            var indent = rawLine.Length - trimmedStart.Length;

            if (!inPackagesBlock)
            {
                if (trimmedStart.StartsWith("packages:", StringComparison.OrdinalIgnoreCase))
                {
                    inPackagesBlock = true;
                    packagesIndent = indent;
                }

                continue;
            }

            if (indent <= packagesIndent && !trimmedStart.StartsWith('-'))
            {
                break;
            }

            if (!trimmedStart.StartsWith('-'))
            {
                continue;
            }

            var value = trimmedStart[1..].Trim();
            var commentIdx = FindUnquotedHashIndex(value);
            if (commentIdx >= 0)
            {
                value = value[..commentIdx].Trim();
            }

            if (value.Length >= 2 &&
                ((value[0] == '\'' && value[^1] == '\'') ||
                 (value[0] == '"' && value[^1] == '"')))
            {
                value = value[1..^1].Trim();
            }

            if (!string.IsNullOrWhiteSpace(value))
            {
                patterns.Add(value);
            }
        }

        return patterns;
    }

    private static int FindUnquotedHashIndex(string value)
    {
        char? quote = null;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (quote.HasValue)
            {
                if (ch == quote.Value)
                {
                    quote = null;
                }
            }
            else if (ch is '\'' or '"')
            {
                quote = ch;
            }
            else if (ch == '#')
            {
                return i;
            }
        }

        return -1;
    }

    private static List<string> MatchNpmWorkspaceManifestIds(
        string workspaceDirRel,
        IReadOnlyList<string> patterns,
        Dictionary<string, DiscoveredManifest> npmByDirRel)
    {
        var memberIds = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasMemberMatch = false;

        var sortedEntries = npmByDirRel
            .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var (dirRel, manifest) in sortedEntries)
        {
            if (string.Equals(dirRel, workspaceDirRel, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!TryGetRelativeSubPath(workspaceDirRel, dirRel, out var subPath))
            {
                continue;
            }

            if (MatchesWorkspacePatterns(subPath, patterns) && seen.Add(manifest.Id))
            {
                memberIds.Add(manifest.Id);
                hasMemberMatch = true;
            }
        }

        if (!hasMemberMatch)
        {
            return [];
        }

        if (npmByDirRel.TryGetValue(workspaceDirRel, out var rootManifest) && seen.Add(rootManifest.Id))
        {
            memberIds.Insert(0, rootManifest.Id);
        }

        return memberIds;
    }

    private static bool TryGetRelativeSubPath(string baseDirRel, string candidateDirRel, out string subPath)
    {
        subPath = string.Empty;
        if (baseDirRel == ".")
        {
            if (candidateDirRel == ".")
            {
                return false;
            }

            subPath = candidateDirRel;
            return true;
        }

        var prefix = baseDirRel + "/";
        if (!candidateDirRel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        subPath = candidateDirRel[prefix.Length..];
        return !string.IsNullOrWhiteSpace(subPath);
    }

    internal static bool MatchesWorkspacePatterns(string candidateRelDir, IReadOnlyList<string> patterns)
    {
        var normalizedCandidate = candidateRelDir.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(normalizedCandidate))
        {
            return false;
        }

        var matchedPositive = false;
        foreach (var rawPattern in patterns)
        {
            var trimmed = rawPattern.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            var isNegated = trimmed.StartsWith('!');
            var patternBody = (isNegated ? trimmed[1..] : trimmed)
                .Replace('\\', '/')
                .Trim();

            while (patternBody.StartsWith("./", StringComparison.Ordinal))
            {
                patternBody = patternBody[2..];
            }

            patternBody = patternBody.Trim('/');
            if (string.IsNullOrEmpty(patternBody))
            {
                continue;
            }

            if (GlobMatch(normalizedCandidate, patternBody))
            {
                if (isNegated)
                {
                    return false;
                }

                matchedPositive = true;
            }
        }

        return matchedPositive;
    }

    private static bool GlobMatch(string candidate, string pattern)
    {
        var regexBuilder = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var ch = pattern[i];
            if (ch == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                    {
                        i++;
                        regexBuilder.Append("(?:.*/)?");
                    }
                    else
                    {
                        regexBuilder.Append(".*");
                    }
                }
                else
                {
                    regexBuilder.Append("[^/]*");
                }
            }
            else if (ch == '?')
            {
                regexBuilder.Append("[^/]");
            }
            else
            {
                regexBuilder.Append(Regex.Escape(ch.ToString()));
            }
        }

        regexBuilder.Append('$');

        try
        {
            return Regex.IsMatch(
                candidate,
                regexBuilder.ToString(),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                RegexTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string GetNormalizedParentDirectory(string normalizedRelativeFile)
    {
        var idx = normalizedRelativeFile.LastIndexOf('/');
        return idx <= 0 ? "." : normalizedRelativeFile[..idx];
    }

    [GeneratedRegex(
        @"Project\(\""[^""]+\""\)\s*=\s*\""[^""]+\""\s*,\s*\""(?<path>[^""]+)\""",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex SlnProjectRegex();

    internal static string ComputeManifestId(Ecosystem ecosystem, string normalizedRelativePrimaryPath)
    {
        var ecosystemToken = ecosystem == Ecosystem.Npm ? "npm" : "nuget";
        var normalized = normalizedRelativePrimaryPath.Replace('\\', '/').ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{ecosystemToken}:{normalized}"));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private static NpmDirectoryEntry GetOrCreateNpmEntry(
        Dictionary<string, NpmDirectoryEntry> map,
        string dirPath)
    {
        if (!map.TryGetValue(dirPath, out var entry))
        {
            entry = new NpmDirectoryEntry();
            map[dirPath] = entry;
        }

        return entry;
    }

    private static void WarnIfOversized(
        FileInfo file,
        string canonicalRoot,
        long maxFileSizeBytes,
        List<string> warnings)
    {
        try
        {
            if (file.Length > maxFileSizeBytes)
            {
                var rel = RepoPathGuard.ToRelativeNormalizedPath(canonicalRoot, file.FullName);
                warnings.Add(
                    $"Manifest file '{rel}' ({file.Length} bytes) exceeds MaxFileSizeBytes ({maxFileSizeBytes} bytes) and will be skipped when loaded.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient metadata failures during discovery.
        }
    }

    private static FileInfo? FindNearestAncestorFile(
        string canonicalRoot,
        string startDirPath,
        string targetFileName)
    {
        DirectoryInfo? current;
        try
        {
            current = new DirectoryInfo(Path.GetFullPath(startDirPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        while (current is not null)
        {
            string currentFull;
            try
            {
                currentFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(current.FullName));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            var isRoot = string.Equals(currentFull, canonicalRoot, RepoPathGuard.PathComparison);
            if (!isRoot && !RepoPathGuard.IsUnderRoot(canonicalRoot, currentFull))
            {
                return null;
            }

            if (!isRoot && RepoPathGuard.IsReparsePointOrSymlink(current))
            {
                return null;
            }

            try
            {
                var match = current.EnumerateFiles()
                    .FirstOrDefault(f =>
                        string.Equals(f.Name, targetFileName, StringComparison.OrdinalIgnoreCase) &&
                        !RepoPathGuard.IsReparsePointOrSymlink(f) &&
                        RepoPathGuard.IsUnderRoot(canonicalRoot, Path.GetFullPath(f.FullName)));

                if (match is not null)
                {
                    return match;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                return null;
            }

            if (isRoot)
            {
                break;
            }

            current = current.Parent;
        }

        return null;
    }

    private sealed class NpmDirectoryEntry
    {
        public FileInfo? PackageLock { get; set; }
        public FileInfo? PackageJson { get; set; }
    }
}

internal static class RepoPathGuard
{
    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        "bin",
        "obj",
        ".git",
        "dist",
        "build",
        ".next",
        "coverage"
    };

    internal static string ValidateAndCanonicalizeDirectory(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            throw new ArgumentException("Repository path must not be empty.", nameof(repoPath));
        }

        if (repoPath.Contains('\0'))
        {
            throw new ArgumentException("Repository path contains invalid null character.", nameof(repoPath));
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(repoPath);
        }
        catch (Exception ex) when (ex is NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"Invalid repository path: '{repoPath}'.", nameof(repoPath), ex);
        }

        canonical = Path.TrimEndingDirectorySeparator(canonical);
        if (string.IsNullOrEmpty(canonical))
        {
            canonical = Path.DirectorySeparatorChar.ToString();
        }

        if (File.Exists(canonical))
        {
            throw new ArgumentException($"Repository path is a file, not a directory: '{canonical}'.", nameof(repoPath));
        }

        if (!Directory.Exists(canonical))
        {
            throw new DirectoryNotFoundException($"Repository directory does not exist: '{canonical}'.");
        }

        return canonical;
    }

    internal static bool IsUnderRoot(string canonicalRoot, string canonicalCandidate)
    {
        var rootWithSeparator = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;

        return canonicalCandidate.StartsWith(rootWithSeparator, PathComparison);
    }

    internal static bool IsIgnoredDirectory(string directoryName) =>
        IgnoredDirectories.Contains(directoryName);

    internal static bool IsReparsePointOrSymlink(FileSystemInfo info)
    {
        try
        {
            return (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static string ToRelativeNormalizedPath(string canonicalRoot, string fullPath) =>
        Path.GetRelativePath(canonicalRoot, fullPath).Replace('\\', '/');

    internal static bool TryResolveSafeFile(
        string canonicalRoot,
        string relativePath,
        out string fullPath,
        out string rejectReason)
    {
        fullPath = string.Empty;
        rejectReason = string.Empty;

        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains('\0'))
        {
            rejectReason = "invalid relative path.";
            return false;
        }

        if (Path.IsPathRooted(relativePath))
        {
            rejectReason = "path must be relative to the repository root.";
            return false;
        }

        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(canonicalRoot, relativePath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            rejectReason = "path could not be canonicalized.";
            return false;
        }

        if (!IsUnderRoot(canonicalRoot, candidate))
        {
            rejectReason = "resolved path escapes the repository root.";
            return false;
        }

        // Verify no intermediate directory segment under canonicalRoot is a symlink/reparse point.
        var relativeNormalized = Path.GetRelativePath(canonicalRoot, candidate);
        var segments = relativeNormalized.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = canonicalRoot;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            var dirInfo = new DirectoryInfo(current);
            if (!dirInfo.Exists)
            {
                rejectReason = "parent directory does not exist.";
                return false;
            }

            if (IsReparsePointOrSymlink(dirInfo))
            {
                rejectReason = "parent directory is a symlink or reparse point.";
                return false;
            }
        }

        fullPath = candidate;
        return true;
    }

    internal static SafeFileEnumeration EnumerateFilesSafely(
        string canonicalRoot,
        int maxFiles,
        CancellationToken cancellationToken)
    {
        var files = new List<FileInfo>();
        var truncated = false;
        var queue = new Queue<DirectoryInfo>();
        queue.Enqueue(new DirectoryInfo(canonicalRoot));

        while (queue.Count > 0 && !truncated)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentDir = queue.Dequeue();

            DirectoryInfo[] subDirs;
            try
            {
                subDirs = currentDir.GetDirectories();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                continue;
            }

            Array.Sort(subDirs, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            foreach (var subDir in subDirs)
            {
                if (IsIgnoredDirectory(subDir.Name) || IsReparsePointOrSymlink(subDir))
                {
                    continue;
                }

                try
                {
                    var fullSubDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(subDir.FullName));
                    if (!IsUnderRoot(canonicalRoot, fullSubDir))
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                queue.Enqueue(subDir);
            }

            FileInfo[] dirFiles;
            try
            {
                dirFiles = currentDir.GetFiles();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                continue;
            }

            Array.Sort(dirFiles, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            foreach (var file in dirFiles)
            {
                if (IsReparsePointOrSymlink(file))
                {
                    continue;
                }

                try
                {
                    var fullFile = Path.GetFullPath(file.FullName);
                    if (!IsUnderRoot(canonicalRoot, fullFile))
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                if (files.Count >= maxFiles)
                {
                    truncated = true;
                    break;
                }

                files.Add(file);
            }
        }

        return new SafeFileEnumeration(files, truncated);
    }

    internal readonly record struct SafeFileEnumeration(IReadOnlyList<FileInfo> Files, bool Truncated);
}
