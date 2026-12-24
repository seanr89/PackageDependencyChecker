using System.Text.Json;
using System.Text.RegularExpressions;
using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Parsers;

public sealed partial class NpmManifestParser : IManifestParser
{
    private const string PackageLockFileName = "package-lock.json";
    private const string PackageJsonFileName = "package.json";
    private const string NodeModulesSegment = "node_modules/";
    private const string DefaultProjectName = "unknown-npm-project";

    public Ecosystem Ecosystem => Ecosystem.Npm;

    public bool CanParse(IReadOnlyCollection<ManifestFileInput> files)
    {
        if (files is null || files.Count == 0)
        {
            return false;
        }

        return files.Any(IsPackageLock) || files.Any(IsPackageJson);
    }

    public ParsedManifest Parse(IReadOnlyCollection<ManifestFileInput> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var lockfile = files.FirstOrDefault(IsPackageLock);
        var packageJson = files.FirstOrDefault(IsPackageJson);

        if (lockfile is null && packageJson is null)
        {
            throw new FormatException(
                "No npm manifest file found. Provide package-lock.json (lockfileVersion 2 or 3) and/or package.json.");
        }

        var companionMetadata = packageJson is not null
            ? ParsePackageJson(packageJson)
            : null;

        if (lockfile is not null)
        {
            return ParseWithLockfile(lockfile, companionMetadata);
        }

        return ParsePackageJsonFallback(companionMetadata!);
    }

    private static ParsedManifest ParseWithLockfile(
        ManifestFileInput lockfile,
        PackageJsonMetadata? companion)
    {
        using var document = ParseJsonObject(lockfile);
        var root = document.RootElement;

        var lockfileVersion = ReadLockfileVersion(root, lockfile.FileName);
        if (lockfileVersion is < 2 or > 3)
        {
            throw new FormatException(
                $"Unsupported package-lock.json lockfileVersion '{lockfileVersion}' in '{lockfile.FileName}'. " +
                "Only lockfileVersion 2 and 3 are supported. Regenerate the lockfile with npm 7+ (e.g., 'npm install --package-lock-only').");
        }

        if (!root.TryGetProperty("packages", out var packagesElement) ||
            packagesElement.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException(
                $"Malformed '{lockfile.FileName}': missing a valid 'packages' object required for lockfileVersion {lockfileVersion}.");
        }

        var lockRootEntry = packagesElement.TryGetProperty(string.Empty, out var rootPkgElement) &&
                            rootPkgElement.ValueKind == JsonValueKind.Object
            ? rootPkgElement
            : (JsonElement?)null;

        var projectName =
            companion?.Name ??
            ReadOptionalString(lockRootEntry, "name") ??
            ReadOptionalString(root, "name") ??
            DefaultProjectName;

        var targetRuntime =
            companion?.NodeEngine ??
            ReadEnginesNode(lockRootEntry);

        var directRuntimeNames = companion is not null
            ? companion.RuntimeDependencies.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : ReadDependencyKeys(lockRootEntry, "dependencies", lockfile.FileName);

        var directDevNames = companion is not null
            ? companion.DevDependencies.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : ReadDependencyKeys(lockRootEntry, "devDependencies", lockfile.FileName);

        var entries = ReadLockfileEntries(packagesElement, lockfile.FileName);

        var resolutionByPath = new Dictionary<string, PathResolution>(StringComparer.Ordinal);

        // Pass 1: BFS from direct runtime dependencies so runtime scope and shortest runtime chains win.
        TraverseFromDirectDependencies(
            directRuntimeNames,
            DependencyScope.Runtime,
            entries,
            resolutionByPath);

        // Pass 2: BFS from direct dev dependencies to classify dev reachability and capture shorter chains.
        TraverseFromDirectDependencies(
            directDevNames,
            DependencyScope.Dev,
            entries,
            resolutionByPath);

        // Merge all package entries (including any not reached by graph edges in minimal lockfiles).
        var merged = new Dictionary<string, MutableDependency>(StringComparer.Ordinal);

        foreach (var (path, entry) in entries)
        {
            if (resolutionByPath.TryGetValue(path, out var resolution))
            {
                MergeDependency(
                    merged,
                    entry.Name,
                    entry.Version,
                    resolution.IsDirect,
                    resolution.Scope,
                    resolution.ShortestChain);
                continue;
            }

            var pathSegments = ExtractPathSegments(path);
            var isTopLevel = pathSegments.Count == 1;
            var isDirectRuntime = isTopLevel && directRuntimeNames.Contains(entry.Name);
            var isDirectDev = isTopLevel && directDevNames.Contains(entry.Name);
            var isDirect = isDirectRuntime || isDirectDev;

            var scope = isDirectRuntime
                ? DependencyScope.Runtime
                : isDirectDev
                    ? DependencyScope.Dev
                    : entry.IsDev == true
                        ? DependencyScope.Dev
                        : DependencyScope.Runtime;

            var chain = pathSegments.Count > 0 ? pathSegments : [entry.Name];
            MergeDependency(merged, entry.Name, entry.Version, isDirect, scope, chain);
        }

        return new ParsedManifest(
            Ecosystem: Ecosystem.Npm,
            ProjectName: projectName,
            TargetRuntime: targetRuntime,
            Dependencies: BuildSortedDependencies(merged),
            Warnings: []);
    }

    private static ParsedManifest ParsePackageJsonFallback(PackageJsonMetadata packageJson)
    {
        var merged = new Dictionary<string, MutableDependency>(StringComparer.Ordinal);

        foreach (var (name, range) in packageJson.RuntimeDependencies)
        {
            var version = NormalizeSemVerRange(range);
            MergeDependency(merged, name, version, isDirect: true, DependencyScope.Runtime, [name]);
        }

        foreach (var (name, range) in packageJson.DevDependencies)
        {
            var version = NormalizeSemVerRange(range);
            MergeDependency(merged, name, version, isDirect: true, DependencyScope.Dev, [name]);
        }

        var warnings = new List<AnalysisWarning>
        {
            new(
                WarningCode.LockfileMissing,
                AnalysisStage.Parsing,
                "No package-lock.json was provided. Direct dependencies were parsed from package.json using normalized semver range estimates; transitive dependencies and exact resolved versions are unavailable.")
        };

        return new ParsedManifest(
            Ecosystem: Ecosystem.Npm,
            ProjectName: packageJson.Name ?? DefaultProjectName,
            TargetRuntime: packageJson.NodeEngine,
            Dependencies: BuildSortedDependencies(merged),
            Warnings: warnings);
    }

    private static PackageJsonMetadata ParsePackageJson(ManifestFileInput file)
    {
        using var document = ParseJsonObject(file);
        var root = document.RootElement;

        var name = ReadOptionalString(root, "name");
        var nodeEngine = ReadEnginesNode(root);
        var runtimeDeps = ReadDependencyMap(root, "dependencies", file.FileName);
        var devDeps = ReadDependencyMap(root, "devDependencies", file.FileName);

        return new PackageJsonMetadata(name, nodeEngine, runtimeDeps, devDeps);
    }

    private static JsonDocument ParseJsonObject(ManifestFileInput file)
    {
        if (string.IsNullOrWhiteSpace(file.Content))
        {
            throw new FormatException($"Manifest file '{file.FileName}' is empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(file.Content);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Malformed JSON in '{file.FileName}': {ex.Message}", ex);
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new FormatException($"Manifest file '{file.FileName}' must contain a JSON object at the root.");
        }

        return document;
    }

    private static int ReadLockfileVersion(JsonElement root, string fileName)
    {
        if (!root.TryGetProperty("lockfileVersion", out var versionElement))
        {
            throw new FormatException(
                $"Malformed '{fileName}': missing 'lockfileVersion' property. Only lockfileVersion 2 and 3 are supported.");
        }

        if (versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out var version))
        {
            throw new FormatException(
                $"Malformed '{fileName}': 'lockfileVersion' must be an integer (supported values: 2, 3).");
        }

        return version;
    }

    private static Dictionary<string, LockfilePackageEntry> ReadLockfileEntries(
        JsonElement packagesElement,
        string fileName)
    {
        var entries = new Dictionary<string, LockfilePackageEntry>(StringComparer.Ordinal);

        foreach (var property in packagesElement.EnumerateObject())
        {
            var path = property.Name;
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var pkgObj = property.Value;

            // Skip workspace/symlink entries; they do not represent distinct resolved registry versions.
            if (pkgObj.TryGetProperty("link", out var linkProp) &&
                linkProp.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var nameFromPath = ExtractPackageName(path);
            if (string.IsNullOrWhiteSpace(nameFromPath))
            {
                continue;
            }

            var version = ReadOptionalString(pkgObj, "version");
            if (string.IsNullOrWhiteSpace(version))
            {
                continue;
            }

            // Use explicit "name" field when present to support npm package aliases.
            var resolvedName = ReadOptionalString(pkgObj, "name") ?? nameFromPath;
            var isDev = pkgObj.TryGetProperty("dev", out var devProp) &&
                        (devProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                ? devProp.GetBoolean()
                : (bool?)null;

            var childDependencies = new HashSet<string>(StringComparer.Ordinal);
            foreach (var depName in ReadDependencyKeys(pkgObj, "dependencies", fileName))
            {
                childDependencies.Add(depName);
            }

            foreach (var depName in ReadDependencyKeys(pkgObj, "optionalDependencies", fileName))
            {
                childDependencies.Add(depName);
            }

            entries[path] = new LockfilePackageEntry(
                resolvedName,
                version,
                isDev,
                childDependencies.ToArray());
        }

        return entries;
    }

    private static void TraverseFromDirectDependencies(
        HashSet<string> directNames,
        DependencyScope scope,
        Dictionary<string, LockfilePackageEntry> entries,
        Dictionary<string, PathResolution> resolutions)
    {
        var visitedForScope = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(string Path, IReadOnlyList<string> Chain)>();

        foreach (var directName in directNames)
        {
            var directPath = ResolveDirectEntryPath(directName, entries);
            if (directPath is null)
            {
                continue;
            }

            var displayName = entries[directPath].Name;
            IReadOnlyList<string> chain = [displayName];
            RecordResolution(resolutions, directPath, isDirect: true, scope, chain);

            if (visitedForScope.Add(directPath))
            {
                queue.Enqueue((directPath, chain));
            }
        }

        while (queue.Count > 0)
        {
            var (currentPath, currentChain) = queue.Dequeue();
            var currentEntry = entries[currentPath];

            foreach (var childName in currentEntry.ChildDependencies)
            {
                var childPath = ResolveNestedPackagePath(currentPath, childName, entries);
                if (childPath is null)
                {
                    continue;
                }

                var childEntry = entries[childPath];
                var nextChain = new string[currentChain.Count + 1];
                for (var i = 0; i < currentChain.Count; i++)
                {
                    nextChain[i] = currentChain[i];
                }

                nextChain[^1] = childEntry.Name;

                RecordResolution(resolutions, childPath, isDirect: false, scope, nextChain);

                if (visitedForScope.Add(childPath))
                {
                    queue.Enqueue((childPath, nextChain));
                }
            }
        }
    }

    private static string? ResolveDirectEntryPath(
        string packageName,
        Dictionary<string, LockfilePackageEntry> entries)
    {
        var exactPath = $"{NodeModulesSegment}{packageName}";
        if (entries.ContainsKey(exactPath))
        {
            return exactPath;
        }

        // Handle case-insensitive direct name lookup from package.json.
        foreach (var path in entries.Keys)
        {
            if (ExtractPathSegments(path).Count == 1 &&
                string.Equals(ExtractPackageName(path), packageName, StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
        }

        return null;
    }

    private static string? ResolveNestedPackagePath(
        string parentPath,
        string childName,
        Dictionary<string, LockfilePackageEntry> entries)
    {
        var candidatePrefix = parentPath;
        while (true)
        {
            var candidate = $"{candidatePrefix}/{NodeModulesSegment}{childName}";
            if (entries.ContainsKey(candidate))
            {
                return candidate;
            }

            var lastNodeModulesIndex = candidatePrefix.LastIndexOf(NodeModulesSegment, StringComparison.Ordinal);
            if (lastNodeModulesIndex <= 0)
            {
                break;
            }

            candidatePrefix = candidatePrefix[..lastNodeModulesIndex].TrimEnd('/');
            if (string.IsNullOrEmpty(candidatePrefix))
            {
                break;
            }
        }

        var hoistedPath = $"{NodeModulesSegment}{childName}";
        return entries.ContainsKey(hoistedPath) ? hoistedPath : null;
    }

    private static void RecordResolution(
        Dictionary<string, PathResolution> resolutions,
        string path,
        bool isDirect,
        DependencyScope scope,
        IReadOnlyList<string> chain)
    {
        if (!resolutions.TryGetValue(path, out var existing))
        {
            resolutions[path] = new PathResolution(isDirect, scope, chain);
            return;
        }

        var mergedDirect = existing.IsDirect || isDirect;
        var mergedScope = ElevateScope(existing.Scope, scope);
        var shortestChain = chain.Count < existing.ShortestChain.Count
            ? chain
            : existing.ShortestChain;

        resolutions[path] = new PathResolution(mergedDirect, mergedScope, shortestChain);
    }

    private static void MergeDependency(
        Dictionary<string, MutableDependency> merged,
        string name,
        string version,
        bool isDirect,
        DependencyScope scope,
        IReadOnlyList<string> dependencyChain)
    {
        var id = $"npm:{name.ToLowerInvariant()}@{version}";

        if (!merged.TryGetValue(id, out var existing))
        {
            merged[id] = new MutableDependency(id, name, version, isDirect, scope, dependencyChain);
            return;
        }

        existing.IsDirect = existing.IsDirect || isDirect;
        existing.Scope = ElevateScope(existing.Scope, scope);

        if (dependencyChain.Count < existing.DependencyChain.Count)
        {
            existing.DependencyChain = dependencyChain;
        }
    }

    private static IReadOnlyList<ParsedDependency> BuildSortedDependencies(
        Dictionary<string, MutableDependency> merged)
    {
        return merged.Values
            .OrderByDescending(d => d.IsDirect)
            .ThenBy(d => ScopeSortOrder(d.Scope))
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.CurrentVersion, StringComparer.OrdinalIgnoreCase)
            .Select(d => new ParsedDependency(
                Id: d.Id,
                Name: d.Name,
                Ecosystem: Ecosystem.Npm,
                CurrentVersion: d.CurrentVersion,
                IsDirect: d.IsDirect,
                Scope: d.Scope,
                DependencyChain: d.DependencyChain))
            .ToArray();
    }

    private static DependencyScope ElevateScope(DependencyScope left, DependencyScope right) =>
        ScopeSortOrder(left) <= ScopeSortOrder(right) ? left : right;

    private static int ScopeSortOrder(DependencyScope scope) => scope switch
    {
        DependencyScope.Runtime => 0,
        DependencyScope.Dev => 1,
        DependencyScope.Test => 2,
        _ => 3
    };

    private static string? ExtractPackageName(string lockfilePath)
    {
        var lastIndex = lockfilePath.LastIndexOf(NodeModulesSegment, StringComparison.Ordinal);
        if (lastIndex < 0)
        {
            return null;
        }

        var name = lockfilePath[(lastIndex + NodeModulesSegment.Length)..].Trim('/');
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static List<string> ExtractPathSegments(string lockfilePath)
    {
        var segments = new List<string>();
        var currentIndex = 0;

        while (true)
        {
            var foundIndex = lockfilePath.IndexOf(NodeModulesSegment, currentIndex, StringComparison.Ordinal);
            if (foundIndex < 0)
            {
                break;
            }

            var nameStart = foundIndex + NodeModulesSegment.Length;
            var nextNodeModules = lockfilePath.IndexOf($"/{NodeModulesSegment}", nameStart, StringComparison.Ordinal);
            var segment = nextNodeModules < 0
                ? lockfilePath[nameStart..]
                : lockfilePath[nameStart..nextNodeModules];

            segment = segment.Trim('/');
            if (!string.IsNullOrWhiteSpace(segment))
            {
                segments.Add(segment);
            }

            if (nextNodeModules < 0)
            {
                break;
            }

            currentIndex = nextNodeModules + 1;
        }

        return segments;
    }

    private static string? ReadOptionalString(JsonElement? element, string propertyName)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return ReadOptionalString(element.Value, propertyName);
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop) ||
            prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = prop.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? ReadEnginesNode(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return ReadEnginesNode(element.Value);
    }

    private static string? ReadEnginesNode(JsonElement element)
    {
        if (!element.TryGetProperty("engines", out var enginesProp) ||
            enginesProp.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return ReadOptionalString(enginesProp, "node");
    }

    private static Dictionary<string, string> ReadDependencyMap(
        JsonElement element,
        string propertyName,
        string fileName)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!element.TryGetProperty(propertyName, out var mapProp) ||
            mapProp.ValueKind == JsonValueKind.Null)
        {
            return result;
        }

        if (mapProp.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException(
                $"Malformed '{fileName}': '{propertyName}' must be a JSON object.");
        }

        foreach (var dep in mapProp.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(dep.Name))
            {
                continue;
            }

            var value = dep.Value.ValueKind == JsonValueKind.String
                ? dep.Value.GetString() ?? string.Empty
                : string.Empty;
            result[dep.Name.Trim()] = value.Trim();
        }

        return result;
    }

    private static HashSet<string> ReadDependencyKeys(
        JsonElement? element,
        string propertyName,
        string fileName)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return ReadDependencyKeys(element.Value, propertyName, fileName);
    }

    private static HashSet<string> ReadDependencyKeys(
        JsonElement element,
        string propertyName,
        string fileName)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!element.TryGetProperty(propertyName, out var mapProp) ||
            mapProp.ValueKind == JsonValueKind.Null)
        {
            return result;
        }

        if (mapProp.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException(
                $"Malformed '{fileName}': '{propertyName}' must be a JSON object.");
        }

        foreach (var dep in mapProp.EnumerateObject())
        {
            if (!string.IsNullOrWhiteSpace(dep.Name))
            {
                result.Add(dep.Name.Trim());
            }
        }

        return result;
    }

    internal static string NormalizeSemVerRange(string rawRange)
    {
        if (string.IsNullOrWhiteSpace(rawRange))
        {
            return "0.0.0";
        }

        var trimmed = rawRange.Trim();

        // Unwrap npm alias syntax such as "npm:lodash@^4.17.21".
        if (trimmed.StartsWith("npm:", StringComparison.OrdinalIgnoreCase))
        {
            var lastAt = trimmed.LastIndexOf('@');
            if (lastAt > 4 && lastAt < trimmed.Length - 1)
            {
                trimmed = trimmed[(lastAt + 1)..].Trim();
            }
            else
            {
                return "0.0.0";
            }
        }

        var alternatives = trimmed.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var alternative in alternatives)
        {
            var match = SemVerRangeRegex().Match(alternative);
            if (!match.Success)
            {
                continue;
            }

            var major = match.Groups["major"].Value;
            var minor = NormalizeNumericPart(match.Groups["minor"].Value);
            var patch = NormalizeNumericPart(match.Groups["patch"].Value);
            var prerelease = match.Groups["pre"].Value;
            var build = match.Groups["build"].Value;

            return $"{major}.{minor}.{patch}{prerelease}{build}";
        }

        return "0.0.0";
    }

    private static string NormalizeNumericPart(string value) =>
        string.IsNullOrEmpty(value) || value is "x" or "X" or "*"
            ? "0"
            : value;

    private static bool IsPackageLock(ManifestFileInput file) =>
        string.Equals(Path.GetFileName(file.FileName), PackageLockFileName, StringComparison.OrdinalIgnoreCase);

    private static bool IsPackageJson(ManifestFileInput file) =>
        string.Equals(Path.GetFileName(file.FileName), PackageJsonFileName, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(
        @"^(?:>=|<=|>|<|=|\^|~|v)?\s*(?<major>\d+)(?:\.(?<minor>\d+|x|X|\*))?(?:\.(?<patch>\d+|x|X|\*))?(?<pre>-[0-9A-Za-z.-]+)?(?<build>\+[0-9A-Za-z.-]+)?",
        RegexOptions.CultureInvariant)]
    private static partial Regex SemVerRangeRegex();

    private sealed record PackageJsonMetadata(
        string? Name,
        string? NodeEngine,
        Dictionary<string, string> RuntimeDependencies,
        Dictionary<string, string> DevDependencies);

    private sealed record LockfilePackageEntry(
        string Name,
        string Version,
        bool? IsDev,
        IReadOnlyList<string> ChildDependencies);

    private sealed record PathResolution(
        bool IsDirect,
        DependencyScope Scope,
        IReadOnlyList<string> ShortestChain);

    private sealed class MutableDependency(
        string id,
        string name,
        string currentVersion,
        bool isDirect,
        DependencyScope scope,
        IReadOnlyList<string> dependencyChain)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string CurrentVersion { get; } = currentVersion;
        public bool IsDirect { get; set; } = isDirect;
        public DependencyScope Scope { get; set; } = scope;
        public IReadOnlyList<string> DependencyChain { get; set; } = dependencyChain;
    }
}
