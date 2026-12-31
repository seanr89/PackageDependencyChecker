using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Parsers;

public sealed partial class NuGetManifestParser : IManifestParser
{
    private const string CpmFileName = "Directory.Packages.props";
    private const string LockFileName = "packages.lock.json";
    private const int MaxChainsPerPackage = 10;
    private const int MaxChainDepth = 20;
    private const int MaxExpansionsPerRoot = 10_000;

    private static readonly string[] TestPackagePrefixes =
    [
        "xunit",
        "NUnit",
        "MSTest",
        "Moq",
        "coverlet",
        "Microsoft.NET.Test.Sdk"
    ];

    public Ecosystem Ecosystem => Ecosystem.NuGet;

    public bool CanParse(IReadOnlyCollection<ManifestFileInput> files)
    {
        if (files is null || files.Count == 0)
        {
            return false;
        }

        return files.Any(f => IsCsprojFile(f.FileName));
    }

    public ParsedManifest Parse(IReadOnlyCollection<ManifestFileInput> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var csprojFile = files.FirstOrDefault(f => IsCsprojFile(f.FileName))
            ?? throw new FormatException("No .csproj manifest file was provided.");

        var cpmFile = files.FirstOrDefault(f =>
            string.Equals(Path.GetFileName(f.FileName), CpmFileName, StringComparison.OrdinalIgnoreCase));

        var lockFile = files.FirstOrDefault(f =>
            string.Equals(Path.GetFileName(f.FileName), LockFileName, StringComparison.OrdinalIgnoreCase));

        var csprojDoc = ParseXmlDocument(csprojFile);
        var projectName = ResolveProjectName(csprojFile.FileName, csprojDoc);
        var targetRuntime = ExtractLowestTargetFramework(csprojDoc);

        var cpmVersions = cpmFile is not null
            ? ParseCentralPackageVersions(cpmFile)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var warnings = new List<AnalysisWarning>();
        var directReferences = ExtractPackageReferences(csprojDoc, cpmVersions, warnings, out var unresolvedPackages);

        var merged = new Dictionary<(string NameLower, string Version), MutableDependency>();

        if (lockFile is not null)
        {
            MergeFromLockFile(lockFile, projectName, targetRuntime, directReferences, unresolvedPackages, merged);
        }
        else
        {
            foreach (var direct in directReferences.Values)
            {
                if (direct.Version is null)
                {
                    continue;
                }

                AddOrMergeDependency(
                    merged,
                    direct.Name,
                    direct.Version,
                    isDirect: true,
                    direct.Scope,
                    [[projectName, direct.Name]]);
            }
        }

        var dependencies = merged.Values
            .OrderByDescending(d => d.IsDirect)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Version, StringComparer.OrdinalIgnoreCase)
            .Select(d =>
            {
                var (selectedChains, totalCount) = SelectTopChains(d.Chains, directParentIndex: 1);
                var shortest = selectedChains.Count > 0 ? selectedChains[0] : [];
                return new ParsedDependency(
                    Id: BuildCanonicalId(d.Name, d.Version),
                    Name: d.Name,
                    Ecosystem: Ecosystem.NuGet,
                    CurrentVersion: d.Version,
                    IsDirect: d.IsDirect,
                    Scope: d.Scope,
                    DependencyChain: shortest,
                    DependencyChains: selectedChains,
                    TotalDependencyChainCount: totalCount);
            })
            .ToList();

        return new ParsedManifest(
            Ecosystem: Ecosystem.NuGet,
            ProjectName: projectName,
            TargetRuntime: targetRuntime,
            Dependencies: dependencies,
            Warnings: warnings);
    }

    private static bool IsCsprojFile(string fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        Path.GetFileName(fileName).EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);

    private static XDocument ParseXmlDocument(ManifestFileInput file)
    {
        try
        {
            return XDocument.Parse(file.Content);
        }
        catch (XmlException ex)
        {
            throw new FormatException($"Malformed XML in '{file.FileName}': {ex.Message}", ex);
        }
    }

    private static string ResolveProjectName(string fileName, XDocument doc)
    {
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName));
        if (!string.IsNullOrWhiteSpace(stem))
        {
            return stem;
        }

        var assemblyName = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName.Equals("AssemblyName", StringComparison.OrdinalIgnoreCase))
            ?.Value.Trim();

        return !string.IsNullOrWhiteSpace(assemblyName) ? assemblyName : "UnknownProject";
    }

    private static string? ExtractLowestTargetFramework(XDocument doc)
    {
        var tfms = new List<string>();

        foreach (var element in doc.Descendants())
        {
            var localName = element.Name.LocalName;
            if (!localName.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase) &&
                !localName.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(element.Value))
            {
                continue;
            }

            foreach (var part in element.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(part))
                {
                    tfms.Add(NormalizeTfm(part));
                }
            }
        }

        if (tfms.Count == 0)
        {
            return null;
        }

        return tfms
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(GetTfmSortKey)
            .First();
    }

    private static string NormalizeTfm(string tfm)
    {
        var trimmed = tfm.Trim();

        var longFormMatch = LongFormFrameworkRegex().Match(trimmed);
        if (longFormMatch.Success)
        {
            var identifier = longFormMatch.Groups["id"].Value;
            var major = longFormMatch.Groups["major"].Value;
            var minor = longFormMatch.Groups["minor"].Value;
            var patch = longFormMatch.Groups["patch"].Value;

            if (identifier.Equals(".NETCoreApp", StringComparison.OrdinalIgnoreCase))
            {
                return int.TryParse(major, out var majorNum) && majorNum >= 5
                    ? $"net{major}.{minor}"
                    : $"netcoreapp{major}.{minor}";
            }

            if (identifier.Equals(".NETStandard", StringComparison.OrdinalIgnoreCase))
            {
                return $"netstandard{major}.{minor}";
            }

            if (identifier.Equals(".NETFramework", StringComparison.OrdinalIgnoreCase))
            {
                var suffix = string.IsNullOrEmpty(patch) || patch == "0"
                    ? $"{major}{minor}"
                    : $"{major}{minor}{patch}";
                return $"net{suffix}";
            }
        }

        return trimmed.ToLowerInvariant();
    }

    private static TfmSortKey GetTfmSortKey(string rawTfm)
    {
        var tfm = NormalizeTfm(rawTfm);

        var netStandardMatch = NetStandardRegex().Match(tfm);
        if (netStandardMatch.Success)
        {
            return new TfmSortKey(
                FamilyRank: 0,
                Version: new Version(
                    int.Parse(netStandardMatch.Groups["major"].Value),
                    int.Parse(netStandardMatch.Groups["minor"].Value)),
                Platform: string.Empty,
                Original: tfm);
        }

        var netFrameworkMatch = NetFrameworkRegex().Match(tfm);
        if (netFrameworkMatch.Success)
        {
            var digits = netFrameworkMatch.Groups["digits"].Value;
            var major = digits[0] - '0';
            var minor = digits.Length >= 2 ? digits[1] - '0' : 0;
            var build = digits.Length >= 3 ? digits[2] - '0' : 0;

            return new TfmSortKey(
                FamilyRank: 1,
                Version: new Version(major, minor, build),
                Platform: string.Empty,
                Original: tfm);
        }

        var netCoreAppMatch = NetCoreAppRegex().Match(tfm);
        if (netCoreAppMatch.Success)
        {
            return new TfmSortKey(
                FamilyRank: 2,
                Version: new Version(
                    int.Parse(netCoreAppMatch.Groups["major"].Value),
                    int.Parse(netCoreAppMatch.Groups["minor"].Value)),
                Platform: netCoreAppMatch.Groups["platform"].Value,
                Original: tfm);
        }

        var modernNetMatch = ModernNetRegex().Match(tfm);
        if (modernNetMatch.Success)
        {
            return new TfmSortKey(
                FamilyRank: 3,
                Version: new Version(
                    int.Parse(modernNetMatch.Groups["major"].Value),
                    int.Parse(modernNetMatch.Groups["minor"].Value)),
                Platform: modernNetMatch.Groups["platform"].Value,
                Original: tfm);
        }

        return new TfmSortKey(
            FamilyRank: 99,
            Version: new Version(0, 0),
            Platform: string.Empty,
            Original: tfm);
    }

    private static Dictionary<string, string> ParseCentralPackageVersions(ManifestFileInput cpmFile)
    {
        var doc = ParseXmlDocument(cpmFile);
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var element in doc.Descendants().Where(e =>
                     e.Name.LocalName.Equals("PackageVersion", StringComparison.OrdinalIgnoreCase)))
        {
            var name = GetAttributeOrChildValue(element, "Include")
                ?? GetAttributeOrChildValue(element, "Update");

            var version = GetAttributeOrChildValue(element, "Version");

            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(version))
            {
                versions[name] = version;
            }
        }

        return versions;
    }

    private static Dictionary<string, DirectPackageRef> ExtractPackageReferences(
        XDocument doc,
        Dictionary<string, string> cpmVersions,
        List<AnalysisWarning> warnings,
        out HashSet<string> unresolvedPackages)
    {
        var references = new Dictionary<string, DirectPackageRef>(StringComparer.OrdinalIgnoreCase);
        var rawEntries = new List<(string Name, bool IsUpdate, string? Version, string? PrivateAssets)>();

        foreach (var element in doc.Descendants().Where(e =>
                     e.Name.LocalName.Equals("PackageReference", StringComparison.OrdinalIgnoreCase)))
        {
            var include = element.Attribute("Include")?.Value.Trim();
            var update = element.Attribute("Update")?.Value.Trim();
            var isUpdate = string.IsNullOrWhiteSpace(include) && !string.IsNullOrWhiteSpace(update);
            var name = !string.IsNullOrWhiteSpace(include) ? include : update;

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var versionOverride = GetAttributeOrChildValue(element, "VersionOverride");
            var version = !string.IsNullOrWhiteSpace(versionOverride)
                ? versionOverride
                : GetAttributeOrChildValue(element, "Version");

            var privateAssets = GetAttributeOrChildValue(element, "PrivateAssets");
            rawEntries.Add((name, isUpdate, version, privateAssets));
        }

        // Process Include entries before Update entries so Update can augment existing references.
        foreach (var entry in rawEntries.Where(e => !e.IsUpdate))
        {
            var resolvedVersion = entry.Version;
            if (string.IsNullOrWhiteSpace(resolvedVersion) && cpmVersions.TryGetValue(entry.Name, out var cpmVersion))
            {
                resolvedVersion = cpmVersion;
            }

            var scope = ClassifyScope(entry.Name, entry.PrivateAssets);

            if (references.TryGetValue(entry.Name, out var existing))
            {
                var mergedVersion = !string.IsNullOrWhiteSpace(resolvedVersion) ? resolvedVersion : existing.Version;
                var mergedPrivateAssets = entry.PrivateAssets ?? existing.PrivateAssets;
                references[entry.Name] = existing with
                {
                    Version = mergedVersion,
                    PrivateAssets = mergedPrivateAssets,
                    Scope = ElevateScope(existing.Scope, ClassifyScope(entry.Name, mergedPrivateAssets))
                };
            }
            else
            {
                references[entry.Name] = new DirectPackageRef(entry.Name, resolvedVersion, entry.PrivateAssets, scope);
            }
        }

        foreach (var entry in rawEntries.Where(e => e.IsUpdate))
        {
            if (references.TryGetValue(entry.Name, out var existing))
            {
                var updatedVersion = !string.IsNullOrWhiteSpace(entry.Version) ? entry.Version : existing.Version;
                var updatedPrivateAssets = !string.IsNullOrWhiteSpace(entry.PrivateAssets)
                    ? entry.PrivateAssets
                    : existing.PrivateAssets;

                references[entry.Name] = existing with
                {
                    Version = updatedVersion,
                    PrivateAssets = updatedPrivateAssets,
                    Scope = ClassifyScope(existing.Name, updatedPrivateAssets)
                };
            }
            else
            {
                var resolvedVersion = entry.Version;
                if (string.IsNullOrWhiteSpace(resolvedVersion) && cpmVersions.TryGetValue(entry.Name, out var cpmVersion))
                {
                    resolvedVersion = cpmVersion;
                }

                references[entry.Name] = new DirectPackageRef(
                    entry.Name,
                    resolvedVersion,
                    entry.PrivateAssets,
                    ClassifyScope(entry.Name, entry.PrivateAssets));
            }
        }

        unresolvedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, reference) in references.ToList())
        {
            if (string.IsNullOrWhiteSpace(reference.Version))
            {
                references.Remove(name);
                unresolvedPackages.Add(name);
                warnings.Add(new AnalysisWarning(
                    WarningCode.CpmVersionUnresolved,
                    AnalysisStage.Parsing,
                    $"Could not resolve version for package '{reference.Name}' from the project file or {CpmFileName}.",
                    reference.Name));
            }
        }

        return references;
    }

    private static string? GetAttributeOrChildValue(XElement element, string name)
    {
        var attr = element.Attributes()
            .FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (attr is not null && !string.IsNullOrWhiteSpace(attr.Value))
        {
            return attr.Value.Trim();
        }

        var child = element.Elements()
            .FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (child is not null && !string.IsNullOrWhiteSpace(child.Value))
        {
            return child.Value.Trim();
        }

        return null;
    }

    private static DependencyScope ClassifyScope(string packageName, string? privateAssets)
    {
        if (TestPackagePrefixes.Any(prefix => packageName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return DependencyScope.Test;
        }

        if (!string.IsNullOrWhiteSpace(privateAssets) &&
            privateAssets.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(asset => asset.Equals("all", StringComparison.OrdinalIgnoreCase)))
        {
            return DependencyScope.Dev;
        }

        return DependencyScope.Runtime;
    }

    private static DependencyScope ElevateScope(DependencyScope a, DependencyScope b) =>
        ScopePriority(a) >= ScopePriority(b) ? a : b;

    private static int ScopePriority(DependencyScope scope) => scope switch
    {
        DependencyScope.Runtime => 3,
        DependencyScope.Dev => 2,
        DependencyScope.Test => 1,
        _ => 0
    };

    private static void MergeFromLockFile(
        ManifestFileInput lockFile,
        string projectName,
        string? targetRuntime,
        Dictionary<string, DirectPackageRef> directReferences,
        HashSet<string> unresolvedPackages,
        Dictionary<(string NameLower, string Version), MutableDependency> merged)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(lockFile.Content);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Malformed JSON in '{lockFile.FileName}': {ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException($"Malformed '{lockFile.FileName}': root element must be a JSON object.");
            }

            if (!doc.RootElement.TryGetProperty("dependencies", out var depsElement) ||
                depsElement.ValueKind != JsonValueKind.Object)
            {
                AddDirectOnly(projectName, directReferences, merged);
                return;
            }

            var selectedTarget = SelectLockFileTarget(depsElement, targetRuntime);
            if (selectedTarget is null)
            {
                AddDirectOnly(projectName, directReferences, merged);
                return;
            }

            var nodes = ParseLockFileNodes(selectedTarget.Value, unresolvedPackages);
            var matchedDirectNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Seed direct nodes from both .csproj references and lockfile entries marked "Direct".
            var rootScopes = new Dictionary<string, DependencyScope>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, node) in nodes)
            {
                if (directReferences.TryGetValue(name, out var directRef))
                {
                    matchedDirectNames.Add(name);
                    rootScopes[name] = directRef.Scope;
                }
                else if (node.IsDirect)
                {
                    matchedDirectNames.Add(name);
                    rootScopes[name] = ClassifyScope(node.Name, null);
                }
            }

            // Compute multiple dependency chains from projectName using bounded per-root BFS.
            var dependencyChains = ComputeDependencyChains(projectName, nodes, rootScopes.Keys);
            var propagatedScopes = PropagateScopes(nodes, rootScopes);

            foreach (var (nameLower, node) in nodes)
            {
                var isDirect = rootScopes.ContainsKey(nameLower);
                var scope = propagatedScopes.TryGetValue(nameLower, out var propagated)
                    ? propagated
                    : ClassifyScope(node.Name, null);

                IReadOnlyList<IReadOnlyList<string>> chains =
                    dependencyChains.TryGetValue(nameLower, out var computedChains) && computedChains.Count > 0
                        ? computedChains
                        : [[projectName, node.Name]];

                AddOrMergeDependency(merged, node.Name, node.ResolvedVersion, isDirect, scope, chains);
            }

            // Keep any direct .csproj references that were not present in the lockfile.
            foreach (var (name, direct) in directReferences)
            {
                if (matchedDirectNames.Contains(name) || direct.Version is null)
                {
                    continue;
                }

                AddOrMergeDependency(
                    merged,
                    direct.Name,
                    direct.Version,
                    isDirect: true,
                    direct.Scope,
                    [[projectName, direct.Name]]);
            }
        }
    }

    private static void AddDirectOnly(
        string projectName,
        Dictionary<string, DirectPackageRef> directReferences,
        Dictionary<(string NameLower, string Version), MutableDependency> merged)
    {
        foreach (var direct in directReferences.Values)
        {
            if (direct.Version is null)
            {
                continue;
            }

            AddOrMergeDependency(
                merged,
                direct.Name,
                direct.Version,
                isDirect: true,
                direct.Scope,
                [[projectName, direct.Name]]);
        }
    }

    private static JsonElement? SelectLockFileTarget(JsonElement depsElement, string? targetRuntime)
    {
        var targets = depsElement.EnumerateObject()
            .Where(p => p.Value.ValueKind == JsonValueKind.Object)
            .ToList();

        if (targets.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(targetRuntime))
        {
            var normalizedTarget = NormalizeTfm(targetRuntime);

            var exactMatch = targets.FirstOrDefault(t =>
                NormalizeTfm(t.Name).Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase));
            if (exactMatch.Value.ValueKind == JsonValueKind.Object)
            {
                return exactMatch.Value;
            }

            var baseMatch = targets.FirstOrDefault(t =>
            {
                var baseName = t.Name.Split('/')[0];
                return NormalizeTfm(baseName).Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase);
            });
            if (baseMatch.Value.ValueKind == JsonValueKind.Object)
            {
                return baseMatch.Value;
            }
        }

        // Prefer non-RID target keys ordered by lowest TFM.
        var nonRidTarget = targets
            .Where(t => !t.Name.Contains('/'))
            .OrderBy(t => GetTfmSortKey(t.Name))
            .FirstOrDefault();

        if (nonRidTarget.Value.ValueKind == JsonValueKind.Object)
        {
            return nonRidTarget.Value;
        }

        return targets
            .OrderBy(t => GetTfmSortKey(t.Name.Split('/')[0]))
            .First()
            .Value;
    }

    private static Dictionary<string, LockFileNode> ParseLockFileNodes(
        JsonElement targetElement,
        HashSet<string> unresolvedPackages)
    {
        var nodes = new Dictionary<string, LockFileNode>(StringComparer.OrdinalIgnoreCase);

        foreach (var prop in targetElement.EnumerateObject())
        {
            var packageName = prop.Name;
            if (unresolvedPackages.Contains(packageName) || prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var type = prop.Value.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                ? typeProp.GetString()
                : null;

            if (string.Equals(type, "Project", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var resolved = prop.Value.TryGetProperty("resolved", out var resolvedProp) && resolvedProp.ValueKind == JsonValueKind.String
                ? resolvedProp.GetString()?.Trim()
                : null;

            if (string.IsNullOrWhiteSpace(resolved))
            {
                continue;
            }

            var isDirect = string.Equals(type, "Direct", StringComparison.OrdinalIgnoreCase);
            var children = new List<string>();

            if (prop.Value.TryGetProperty("dependencies", out var childDeps) &&
                childDeps.ValueKind == JsonValueKind.Object)
            {
                foreach (var child in childDeps.EnumerateObject())
                {
                    if (!string.IsNullOrWhiteSpace(child.Name))
                    {
                        children.Add(child.Name);
                    }
                }
            }

            nodes[packageName] = new LockFileNode(packageName, resolved, isDirect, children);
        }

        return nodes;
    }

    private static Dictionary<string, List<IReadOnlyList<string>>> ComputeDependencyChains(
        string projectName,
        Dictionary<string, LockFileNode> nodes,
        IEnumerable<string> rootNames)
    {
        var chains = new Dictionary<string, List<IReadOnlyList<string>>>(StringComparer.OrdinalIgnoreCase);
        var chainKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        void RecordChain(string targetName, IReadOnlyList<string> path)
        {
            if (!chains.TryGetValue(targetName, out var list))
            {
                list = [];
                chains[targetName] = list;
                chainKeys[targetName] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            if (chainKeys[targetName].Add(BuildChainKey(path)))
            {
                list.Add(path);
            }
        }

        foreach (var rootName in rootNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (!nodes.TryGetValue(rootName, out var rootNode))
            {
                continue;
            }

            IReadOnlyList<string> rootPath = [projectName, rootNode.Name];
            RecordChain(rootNode.Name, rootPath);

            var visitCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                [rootNode.Name] = 1
            };
            var queue = new Queue<(string Key, IReadOnlyList<string> Path)>();
            queue.Enqueue((rootNode.Name, rootPath));

            var expansions = 0;
            while (queue.Count > 0 && expansions < MaxExpansionsPerRoot)
            {
                var (currentKey, currentPath) = queue.Dequeue();
                expansions++;

                if (currentPath.Count >= MaxChainDepth + 1)
                {
                    continue;
                }

                if (!nodes.TryGetValue(currentKey, out var currentNode))
                {
                    continue;
                }

                foreach (var childName in currentNode.Children)
                {
                    if (!nodes.TryGetValue(childName, out var childNode))
                    {
                        continue;
                    }

                    // Avoid cycles (skip if child is already in the current path, starting after projectName).
                    var isCycle = false;
                    for (var i = 1; i < currentPath.Count; i++)
                    {
                        if (string.Equals(currentPath[i], childNode.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            isCycle = true;
                            break;
                        }
                    }

                    if (isCycle)
                    {
                        continue;
                    }

                    var childPath = new string[currentPath.Count + 1];
                    for (var i = 0; i < currentPath.Count; i++)
                    {
                        childPath[i] = currentPath[i];
                    }
                    childPath[^1] = childNode.Name;

                    RecordChain(childNode.Name, childPath);

                    if (childPath.Length >= MaxChainDepth + 1)
                    {
                        continue;
                    }

                    var seenCount = visitCounts.GetValueOrDefault(childNode.Name);
                    if (seenCount < MaxChainsPerPackage)
                    {
                        visitCounts[childNode.Name] = seenCount + 1;
                        queue.Enqueue((childNode.Name, childPath));
                    }
                }
            }
        }

        return chains;
    }

    private static Dictionary<string, DependencyScope> PropagateScopes(
        Dictionary<string, LockFileNode> nodes,
        Dictionary<string, DependencyScope> rootScopes)
    {
        var scopes = new Dictionary<string, DependencyScope>(StringComparer.OrdinalIgnoreCase);

        foreach (var scopeLevel in new[] { DependencyScope.Runtime, DependencyScope.Dev, DependencyScope.Test })
        {
            var queue = new Queue<string>();

            foreach (var (rootName, scope) in rootScopes)
            {
                if (scope != scopeLevel || !nodes.TryGetValue(rootName, out var rootNode))
                {
                    continue;
                }

                if (scopes.ContainsKey(rootNode.Name))
                {
                    continue;
                }

                scopes[rootNode.Name] = scopeLevel;
                queue.Enqueue(rootNode.Name);
            }

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!nodes.TryGetValue(current, out var currentNode))
                {
                    continue;
                }

                foreach (var childName in currentNode.Children)
                {
                    if (!nodes.TryGetValue(childName, out var childNode))
                    {
                        continue;
                    }

                    if (scopes.ContainsKey(childNode.Name))
                    {
                        continue;
                    }

                    scopes[childNode.Name] = scopeLevel;
                    queue.Enqueue(childNode.Name);
                }
            }
        }

        return scopes;
    }

    private static void AddOrMergeDependency(
        Dictionary<(string NameLower, string Version), MutableDependency> merged,
        string name,
        string version,
        bool isDirect,
        DependencyScope scope,
        IEnumerable<IReadOnlyList<string>> chains)
    {
        var key = (name.ToLowerInvariant(), version);
        if (!merged.TryGetValue(key, out var existing))
        {
            existing = new MutableDependency(name, version, isDirect, scope);
            merged[key] = existing;
        }
        else
        {
            existing.IsDirect = existing.IsDirect || isDirect;
            existing.Scope = ElevateScope(existing.Scope, scope);
        }

        foreach (var chain in chains)
        {
            existing.AddChain(chain);
        }
    }

    private static (IReadOnlyList<IReadOnlyList<string>> Chains, int TotalCount) SelectTopChains(
        IReadOnlyList<IReadOnlyList<string>> uniqueChains,
        int directParentIndex)
    {
        if (uniqueChains.Count == 0)
        {
            return ([], 0);
        }

        var totalCount = uniqueChains.Count;
        var sorted = uniqueChains
            .OrderBy(c => c.Count)
            .ThenBy(c => c, ChainComparer.Instance)
            .ToList();

        if (sorted.Count <= MaxChainsPerPackage)
        {
            return (sorted, totalCount);
        }

        var selected = new List<IReadOnlyList<string>>(MaxChainsPerPackage);
        var selectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDirectParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var chain in sorted)
        {
            if (selected.Count >= MaxChainsPerPackage)
            {
                break;
            }

            var parent = chain.Count > directParentIndex ? chain[directParentIndex] : chain[0];
            if (seenDirectParents.Add(parent))
            {
                selected.Add(chain);
                selectedKeys.Add(BuildChainKey(chain));
            }
        }

        if (selected.Count < MaxChainsPerPackage)
        {
            foreach (var chain in sorted)
            {
                if (selected.Count >= MaxChainsPerPackage)
                {
                    break;
                }

                if (selectedKeys.Add(BuildChainKey(chain)))
                {
                    selected.Add(chain);
                }
            }
        }

        selected.Sort((left, right) =>
        {
            var lenCmp = left.Count.CompareTo(right.Count);
            return lenCmp != 0 ? lenCmp : ChainComparer.Instance.Compare(left, right);
        });

        return (selected, totalCount);
    }

    private static string BuildChainKey(IReadOnlyList<string> chain) =>
        string.Join('\0', chain);

    private static string BuildCanonicalId(string name, string version) =>
        $"nuget:{name.ToLowerInvariant()}@{version}";

    [GeneratedRegex(@"^(?<id>\.NETCoreApp|\.NETStandard|\.NETFramework),Version=v(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex LongFormFrameworkRegex();

    [GeneratedRegex(@"^netstandard(?<major>\d+)\.(?<minor>\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex NetStandardRegex();

    [GeneratedRegex(@"^net(?<digits>\d{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex NetFrameworkRegex();

    [GeneratedRegex(@"^netcoreapp(?<major>\d+)\.(?<minor>\d+)(?:-(?<platform>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex NetCoreAppRegex();

    [GeneratedRegex(@"^net(?<major>\d+)\.(?<minor>\d+)(?:-(?<platform>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex ModernNetRegex();

    private readonly record struct TfmSortKey(int FamilyRank, Version Version, string Platform, string Original) : IComparable<TfmSortKey>
    {
        public int CompareTo(TfmSortKey other)
        {
            var rankComparison = FamilyRank.CompareTo(other.FamilyRank);
            if (rankComparison != 0)
            {
                return rankComparison;
            }

            var versionComparison = Version.CompareTo(other.Version);
            if (versionComparison != 0)
            {
                return versionComparison;
            }

            var platformComparison = string.Compare(Platform, other.Platform, StringComparison.OrdinalIgnoreCase);
            if (platformComparison != 0)
            {
                return platformComparison;
            }

            return string.Compare(Original, other.Original, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed record DirectPackageRef(
        string Name,
        string? Version,
        string? PrivateAssets,
        DependencyScope Scope);

    private sealed record LockFileNode(
        string Name,
        string ResolvedVersion,
        bool IsDirect,
        IReadOnlyList<string> Children);

    private sealed class MutableDependency(
        string name,
        string version,
        bool isDirect,
        DependencyScope scope)
    {
        private readonly HashSet<string> _chainKeys = new(StringComparer.OrdinalIgnoreCase);

        public string Name { get; } = name;
        public string Version { get; } = version;
        public bool IsDirect { get; set; } = isDirect;
        public DependencyScope Scope { get; set; } = scope;
        public List<IReadOnlyList<string>> Chains { get; } = [];

        public void AddChain(IReadOnlyList<string> chain)
        {
            if (chain.Count > 0 && _chainKeys.Add(BuildChainKey(chain)))
            {
                Chains.Add(chain);
            }
        }
    }

    private sealed class ChainComparer : IComparer<IReadOnlyList<string>>
    {
        public static readonly ChainComparer Instance = new();

        public int Compare(IReadOnlyList<string>? x, IReadOnlyList<string>? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            var min = Math.Min(x.Count, y.Count);
            for (var i = 0; i < min; i++)
            {
                var cmp = StringComparer.OrdinalIgnoreCase.Compare(x[i], y[i]);
                if (cmp != 0) return cmp;
            }

            return x.Count.CompareTo(y.Count);
        }
    }
}
