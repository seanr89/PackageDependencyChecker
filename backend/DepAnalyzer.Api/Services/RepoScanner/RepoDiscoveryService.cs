using System.Security.Cryptography;
using System.Text;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.RepoScanner;

public sealed class RepoDiscoveryService : IRepoDiscoveryService
{
    private const string PackageJsonFileName = "package.json";
    private const string PackageLockFileName = "package-lock.json";
    private const string CpmFileName = "Directory.Packages.props";
    private const string NuGetLockFileName = "packages.lock.json";
    private const string CsprojExtension = ".csproj";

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
            else if (fileName.EndsWith(CsprojExtension, StringComparison.OrdinalIgnoreCase))
            {
                csprojFiles.Add(file);
                WarnIfOversized(file, canonicalRoot, maxFileSizeBytes, warnings);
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

        return Task.FromResult(new RepoDiscoveryResponse(canonicalRoot, manifests, warnings));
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

        var canonicalRoot = discovery.RepoPath;
        var maxFileSizeBytes = Math.Max(0L, _options.MaxFileSizeBytes);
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
