using System.Text;
using System.Text.RegularExpressions;
using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Parsers;

public sealed partial class DockerfileManifestParser : IManifestParser
{
    private static readonly Regex SensitiveKeyRegex = new(
        @"(^|_)(PASSWORD|PASSWD|PWD|SECRET|TOKEN|API[_-]?KEY|PRIVATE[_-]?KEY|ACCESS[_-]?KEY|AUTH[_-]?KEY|CLIENT[_-]?SECRET|CONN(ECTION)?[_-]?STR(ING)?|CREDENTIAL|SIGNING[_-]?KEY|JWT[_-]?SECRET|DB[_-]?PASS)(_|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PipeToShellRegex = new(
        @"\b(curl|wget)\b[^|;&\n]*\|\s*(sudo\s+)?(sh|bash|ash|dash|zsh)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RemoteAddRegex = new(
        @"^ADD\s+(?:--\S+\s+)*https?://",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ArgVarSubstitutionRegex = new(
        @"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?::-(?<default>[^}]*))?\}|\$(?<bare>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ApkAddRegex = new(
        @"\bapk\s+(?:--[a-zA-Z0-9-]+\s+)*add\b(?<args>[^&|;\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AptInstallRegex = new(
        @"\bapt(?:-get)?\s+(?:-[a-zA-Z]+\s+|--[a-zA-Z0-9-]+\s+)*install\b(?<args>[^&|;\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DnfYumInstallRegex = new(
        @"\b(?:dnf|yum)\s+(?:-[a-zA-Z]+\s+|--[a-zA-Z0-9-]+\s+)*install\b(?<args>[^&|;\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public Ecosystem Ecosystem => Ecosystem.Docker;

    public bool CanParse(IReadOnlyCollection<ManifestFileInput> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return files.Any(f => DockerfileFileHelper.IsDockerfileName(f.FileName));
    }

    public ParsedManifest Parse(IReadOnlyCollection<ManifestFileInput> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var dockerFile = files.FirstOrDefault(f => DockerfileFileHelper.IsDockerfileName(f.FileName))
            ?? throw new InvalidOperationException("No Dockerfile was found in the provided manifest files.");

        var projectName = DeriveProjectName(dockerFile.FileName);
        var logicalLines = ReadLogicalLines(dockerFile.Content ?? string.Empty);

        var globalArgs = new Dictionary<string, string>(StringComparer.Ordinal);
        var stages = new List<ParsedStage>();
        var stageAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<AnalysisWarning>();
        ParsedStage? currentStage = null;

        foreach (var (lineNumber, text) in logicalLines)
        {
            var (instruction, rest) = SplitInstruction(text);
            if (string.IsNullOrEmpty(instruction))
            {
                continue;
            }

            switch (instruction.ToUpperInvariant())
            {
                case "ARG":
                {
                    var (argName, argValue) = ParseArgDeclaration(rest);
                    if (!string.IsNullOrEmpty(argName))
                    {
                        if (currentStage is null)
                        {
                            if (argValue is not null)
                            {
                                globalArgs[argName] = argValue;
                            }
                        }
                        else
                        {
                            if (argValue is not null)
                            {
                                currentStage.StageArgs[argName] = argValue;
                            }
                            else if (globalArgs.TryGetValue(argName, out var inherited))
                            {
                                currentStage.StageArgs[argName] = inherited;
                            }

                            CheckSecretAssignment(currentStage, "ARG", argName, argValue, lineNumber);
                        }
                    }

                    break;
                }

                case "FROM":
                {
                    var parsedFrom = ParseFromInstruction(rest, globalArgs);
                    if (parsedFrom is null)
                    {
                        warnings.Add(new AnalysisWarning(
                            Code: WarningCode.InvalidManifestPart,
                            Stage: AnalysisStage.Parsing,
                            Message: $"Could not parse FROM instruction at line {lineNumber}."));
                        continue;
                    }

                    var isScratch = string.Equals(parsedFrom.ImageName, "scratch", StringComparison.OrdinalIgnoreCase);
                    var isStageAlias = stageAliases.Contains(parsedFrom.ImageName);

                    if (!string.IsNullOrWhiteSpace(parsedFrom.Alias))
                    {
                        stageAliases.Add(parsedFrom.Alias);
                    }

                    var stage = new ParsedStage(
                        Index: stages.Count,
                        LineNumber: lineNumber,
                        Alias: parsedFrom.Alias,
                        ImageName: parsedFrom.ImageName,
                        Tag: parsedFrom.Tag,
                        Digest: parsedFrom.Digest,
                        IsScratchOrAlias: isScratch || isStageAlias);

                    stages.Add(stage);
                    currentStage = stage;

                    if (!stage.IsScratchOrAlias)
                    {
                        EvaluateBaseImageFindings(stage);
                    }

                    break;
                }

                case "USER":
                {
                    if (currentStage is not null)
                    {
                        var userSpec = rest.Trim().Split(':', 2)[0].Trim();
                        currentStage.LastUser = userSpec;
                    }

                    break;
                }

                case "ENV":
                {
                    if (currentStage is not null)
                    {
                        foreach (var (envKey, envValue) in ParseEnvAssignments(rest))
                        {
                            CheckSecretAssignment(currentStage, "ENV", envKey, envValue, lineNumber);
                        }
                    }

                    break;
                }

                case "RUN":
                {
                    if (currentStage is not null)
                    {
                        if (PipeToShellRegex.IsMatch(rest))
                        {
                            currentStage.Advisories.Add(new SecurityAdvisory(
                                Id: $"DOCKER-PIPE-TO-SHELL-L{lineNumber}",
                                Severity: AdvisorySeverity.High,
                                Summary: $"Line {lineNumber}: Piping remote script directly to a shell (curl/wget | sh) risks executing unverified code. Download, verify a checksum, then execute.",
                                FixedInVersion: null,
                                ReferenceUrl: "https://docs.docker.com/build/building/best-practices/"));
                        }

                        ExtractOsPackages(currentStage, rest);
                    }

                    break;
                }

                case "ADD":
                {
                    if (currentStage is not null && RemoteAddRegex.IsMatch(text))
                    {
                        currentStage.Advisories.Add(new SecurityAdvisory(
                            Id: $"DOCKER-REMOTE-ADD-L{lineNumber}",
                            Severity: AdvisorySeverity.Medium,
                            Summary: $"Line {lineNumber}: ADD with a remote HTTP(S) URL does not verify checksums and increases image layers. Prefer COPY or a verified download in RUN.",
                            FixedInVersion: null,
                            ReferenceUrl: "https://docs.docker.com/build/building/best-practices/#add-or-copy"));
                    }

                    break;
                }
            }
        }

        // Check final stage for running as root (only when there is at least one non-scratch stage)
        var finalStage = stages.LastOrDefault(s => !s.IsScratchOrAlias);
        if (finalStage is not null && IsRunningAsRoot(finalStage.LastUser))
        {
            finalStage.Advisories.Add(new SecurityAdvisory(
                Id: "DOCKER-ROOT-USER",
                Severity: AdvisorySeverity.High,
                Summary: string.IsNullOrWhiteSpace(finalStage.LastUser)
                    ? "Final image stage has no USER instruction and will run as root by default. Add a non-root USER instruction."
                    : $"Final image stage explicitly sets USER {finalStage.LastUser} (root). Switch to a non-root user before the end of the stage.",
                FixedInVersion: null,
                ReferenceUrl: "https://docs.docker.com/build/building/best-practices/#user"));
        }

        var dependencies = new List<ParsedDependency>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var stage in stages)
        {
            if (stage.IsScratchOrAlias)
            {
                continue;
            }

            var currentVersion = FormatStageVersion(stage.Tag, stage.Digest);
            var id = $"docker:{stage.ImageName.ToLowerInvariant()}@{currentVersion}";
            var stageLabel = string.IsNullOrWhiteSpace(stage.Alias)
                ? $"stage-{stage.Index + 1}"
                : stage.Alias;

            IReadOnlyList<string> imageChain = [projectName, stageLabel, stage.ImageName];
            if (seenIds.Add(id))
            {
                dependencies.Add(new ParsedDependency(
                    Id: id,
                    Name: stage.ImageName,
                    Ecosystem: Ecosystem.Docker,
                    CurrentVersion: currentVersion,
                    IsDirect: true,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: imageChain,
                    InitialAdvisories: stage.Advisories.Count > 0 ? stage.Advisories.ToList() : null,
                    OsvEcosystemOverride: null,
                    DependencyChains: [imageChain],
                    TotalDependencyChainCount: 1));
            }
            else
            {
                // Merge advisories and unique stage chains if the exact same image@version appears in another stage
                var existingIdx = dependencies.FindIndex(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    var existing = dependencies[existingIdx];
                    var mergedAdvisories = existing.InitialAdvisories;
                    if (stage.Advisories.Count > 0)
                    {
                        var merged = new List<SecurityAdvisory>(existing.InitialAdvisories ?? []);
                        foreach (var adv in stage.Advisories)
                        {
                            if (!merged.Any(m => string.Equals(m.Id, adv.Id, StringComparison.OrdinalIgnoreCase)))
                            {
                                merged.Add(adv);
                            }
                        }

                        mergedAdvisories = merged;
                    }

                    var existingChains = existing.DependencyChains?.ToList() ?? [existing.DependencyChain];
                    var totalChainCount = existing.TotalDependencyChainCount ?? existingChains.Count;
                    var imageChainKey = string.Join('\0', imageChain);
                    if (!existingChains.Any(c => string.Equals(string.Join('\0', c), imageChainKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        totalChainCount++;
                        if (existingChains.Count < 10)
                        {
                            existingChains.Add(imageChain);
                        }
                    }

                    dependencies[existingIdx] = existing with
                    {
                        InitialAdvisories = mergedAdvisories,
                        DependencyChains = existingChains,
                        TotalDependencyChainCount = totalChainCount
                    };
                }
            }

            var osvEcosystem = DetectOsPackageEcosystem(stage.ImageName, stage.Tag);
            foreach (var osPkg in stage.OsPackages)
            {
                var osPkgId = $"docker:{osPkg.Name.ToLowerInvariant()}@{osPkg.Version}";
                IReadOnlyList<string> osPkgChain = [projectName, stageLabel, stage.ImageName, osPkg.Name];
                if (!seenIds.Add(osPkgId))
                {
                    var existingIdx = dependencies.FindIndex(d => string.Equals(d.Id, osPkgId, StringComparison.OrdinalIgnoreCase));
                    if (existingIdx >= 0)
                    {
                        var existing = dependencies[existingIdx];
                        var existingChains = existing.DependencyChains?.ToList() ?? [existing.DependencyChain];
                        var totalChainCount = existing.TotalDependencyChainCount ?? existingChains.Count;
                        var osChainKey = string.Join('\0', osPkgChain);
                        if (!existingChains.Any(c => string.Equals(string.Join('\0', c), osChainKey, StringComparison.OrdinalIgnoreCase)))
                        {
                            totalChainCount++;
                            if (existingChains.Count < 10)
                            {
                                existingChains.Add(osPkgChain);
                            }
                        }

                        dependencies[existingIdx] = existing with
                        {
                            DependencyChains = existingChains,
                            TotalDependencyChainCount = totalChainCount
                        };
                    }

                    continue;
                }

                dependencies.Add(new ParsedDependency(
                    Id: osPkgId,
                    Name: osPkg.Name,
                    Ecosystem: Ecosystem.Docker,
                    CurrentVersion: osPkg.Version,
                    IsDirect: false,
                    Scope: DependencyScope.Runtime,
                    DependencyChain: osPkgChain,
                    InitialAdvisories: null,
                    OsvEcosystemOverride: osvEcosystem,
                    DependencyChains: [osPkgChain],
                    TotalDependencyChainCount: 1));
            }
        }

        if (dependencies.Count == 0)
        {
            warnings.Add(new AnalysisWarning(
                Code: WarningCode.InvalidManifestPart,
                Stage: AnalysisStage.Parsing,
                Message: "No external base images (FROM instructions) were found in the Dockerfile."));
        }

        return new ParsedManifest(
            Ecosystem: Ecosystem.Docker,
            ProjectName: projectName,
            TargetRuntime: null,
            Dependencies: dependencies,
            Warnings: warnings);
    }

    private static void EvaluateBaseImageFindings(ParsedStage stage)
    {
        var hasDigest = !string.IsNullOrWhiteSpace(stage.Digest);

        if (string.IsNullOrWhiteSpace(stage.Tag) && !hasDigest)
        {
            stage.Advisories.Add(new SecurityAdvisory(
                Id: "DOCKER-UNPINNED-TAG",
                Severity: AdvisorySeverity.Medium,
                Summary: $"Line {stage.LineNumber}: Base image '{stage.ImageName}' has no tag or @sha256 digest (implicitly uses :latest). Pin to a specific version tag or digest for reproducible builds.",
                FixedInVersion: null,
                ReferenceUrl: "https://docs.docker.com/build/building/best-practices/#from"));
            return;
        }

        if (string.Equals(stage.Tag, "latest", StringComparison.OrdinalIgnoreCase) && !hasDigest)
        {
            stage.Advisories.Add(new SecurityAdvisory(
                Id: "DOCKER-LATEST-TAG",
                Severity: AdvisorySeverity.Medium,
                Summary: $"Line {stage.LineNumber}: Base image '{stage.ImageName}:latest' uses the mutable :latest tag without a @sha256 digest. Pin to a specific release version.",
                FixedInVersion: null,
                ReferenceUrl: "https://docs.docker.com/build/building/best-practices/#from"));
            return;
        }

        if (!string.IsNullOrWhiteSpace(stage.Tag) && IsKnownEolBaseImage(stage.ImageName, stage.Tag, out var eolReason))
        {
            stage.Advisories.Add(new SecurityAdvisory(
                Id: "DOCKER-EOL-BASE-IMAGE",
                Severity: AdvisorySeverity.High,
                Summary: $"Line {stage.LineNumber}: Base image '{stage.ImageName}:{stage.Tag}' appears to be end-of-life ({eolReason}) and no longer receives security patches.",
                FixedInVersion: null,
                ReferenceUrl: "https://endoflife.date/"));
        }
    }

    private static bool IsKnownEolBaseImage(string imageName, string tag, out string reason)
    {
        reason = string.Empty;
        var normalizedImage = imageName.ToLowerInvariant();
        if (normalizedImage.StartsWith("docker.io/library/", StringComparison.Ordinal))
        {
            normalizedImage = normalizedImage["docker.io/library/".Length..];
        }
        else if (normalizedImage.StartsWith("library/", StringComparison.Ordinal))
        {
            normalizedImage = normalizedImage["library/".Length..];
        }

        var normalizedTag = tag.ToLowerInvariant();

        if (normalizedImage == "node")
        {
            if (TryExtractLeadingMajor(normalizedTag, out var major) && major <= 18)
            {
                reason = $"Node.js {major}.x is EOL";
                return true;
            }
        }
        else if (normalizedImage == "python")
        {
            if (TryExtractMajorMinor(normalizedTag, out var major, out var minor) &&
                (major < 3 || (major == 3 && minor <= 8)))
            {
                reason = $"Python {major}.{minor} is EOL";
                return true;
            }
        }
        else if (normalizedImage == "alpine")
        {
            if (TryExtractMajorMinor(normalizedTag, out var major, out var minor) &&
                (major < 3 || (major == 3 && minor <= 17)))
            {
                reason = $"Alpine {major}.{minor} is EOL";
                return true;
            }
        }
        else if (normalizedImage == "ubuntu")
        {
            if (normalizedTag.StartsWith("16.04", StringComparison.Ordinal) ||
                normalizedTag.StartsWith("18.04", StringComparison.Ordinal) ||
                normalizedTag.StartsWith("20.04", StringComparison.Ordinal) ||
                normalizedTag.Contains("xenial", StringComparison.Ordinal) ||
                normalizedTag.Contains("bionic", StringComparison.Ordinal) ||
                normalizedTag.Contains("focal", StringComparison.Ordinal))
            {
                reason = $"Ubuntu {tag} standard support has ended";
                return true;
            }
        }
        else if (normalizedImage == "debian")
        {
            if (normalizedTag.Contains("jessie", StringComparison.Ordinal) ||
                normalizedTag.Contains("stretch", StringComparison.Ordinal) ||
                normalizedTag.Contains("buster", StringComparison.Ordinal) ||
                normalizedTag.StartsWith("8", StringComparison.Ordinal) ||
                normalizedTag.StartsWith("9", StringComparison.Ordinal) ||
                normalizedTag.StartsWith("10", StringComparison.Ordinal))
            {
                reason = $"Debian {tag} is EOL";
                return true;
            }
        }
        else if (normalizedImage.StartsWith("mcr.microsoft.com/dotnet/", StringComparison.Ordinal))
        {
            if (TryExtractLeadingMajor(normalizedTag, out var major) && major <= 7)
            {
                reason = $".NET {major}.0 is EOL";
                return true;
            }
        }

        return false;
    }

    private static bool TryExtractLeadingMajor(string tag, out int major)
    {
        major = 0;
        var match = LeadingMajorRegex().Match(tag);
        return match.Success && int.TryParse(match.Groups[1].Value, out major);
    }

    private static bool TryExtractMajorMinor(string tag, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        var match = LeadingMajorMinorRegex().Match(tag);
        return match.Success
               && int.TryParse(match.Groups[1].Value, out major)
               && int.TryParse(match.Groups[2].Value, out minor);
    }

    private static void CheckSecretAssignment(
        ParsedStage stage,
        string instruction,
        string key,
        string? value,
        int lineNumber)
    {
        if (string.IsNullOrWhiteSpace(key) || !SensitiveKeyRegex.IsMatch(key))
        {
            return;
        }

        var trimmedValue = value?.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(trimmedValue))
        {
            return;
        }

        // Skip variable references like $SECRET or ${SECRET}
        if (trimmedValue.StartsWith('$'))
        {
            return;
        }

        // Strictly redact the secret value — never include trimmedValue in any finding or message!
        stage.Advisories.Add(new SecurityAdvisory(
            Id: $"DOCKER-HARDCODED-SECRET-{key.ToUpperInvariant()}",
            Severity: AdvisorySeverity.Critical,
            Summary: $"Line {lineNumber}: Potential hardcoded secret in {instruction} '{key}' (value redacted). Use BuildKit secrets (--mount=type=secret) or runtime environment injection instead.",
            FixedInVersion: null,
            ReferenceUrl: "https://docs.docker.com/build/building/secrets/"));
    }

    private static void ExtractOsPackages(ParsedStage stage, string runCommand)
    {
        foreach (Match match in ApkAddRegex.Matches(runCommand))
        {
            ParsePinnedPackageTokens(stage, match.Groups["args"].Value, '=');
        }

        foreach (Match match in AptInstallRegex.Matches(runCommand))
        {
            ParsePinnedPackageTokens(stage, match.Groups["args"].Value, '=');
        }

        foreach (Match match in DnfYumInstallRegex.Matches(runCommand))
        {
            ParsePinnedPackageTokens(stage, match.Groups["args"].Value, '=');
        }
    }

    private static void ParsePinnedPackageTokens(ParsedStage stage, string argsSegment, char separator)
    {
        var tokens = argsSegment.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawToken in tokens)
        {
            var token = rawToken.Trim('"', '\'');
            if (string.IsNullOrEmpty(token) || token.StartsWith('-') || token.StartsWith('$'))
            {
                continue;
            }

            var eqIndex = token.IndexOf(separator);
            if (eqIndex <= 0 || eqIndex >= token.Length - 1)
            {
                continue;
            }

            var pkgName = token[..eqIndex].Trim();
            var pkgVersion = token[(eqIndex + 1)..].Trim();
            if (pkgName.Length == 0 || pkgVersion.Length == 0 || pkgVersion.StartsWith('$'))
            {
                continue;
            }

            if (!stage.OsPackages.Any(p =>
                    string.Equals(p.Name, pkgName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.Version, pkgVersion, StringComparison.OrdinalIgnoreCase)))
            {
                stage.OsPackages.Add((pkgName, pkgVersion));
            }
        }
    }

    private static string? DetectOsPackageEcosystem(string imageName, string? tag)
    {
        var combined = $"{imageName}:{tag}".ToLowerInvariant();
        if (combined.Contains("alpine", StringComparison.Ordinal))
        {
            return "Alpine";
        }

        if (combined.Contains("ubuntu", StringComparison.Ordinal))
        {
            return "Ubuntu";
        }

        if (combined.Contains("debian", StringComparison.Ordinal) ||
            combined.Contains("bookworm", StringComparison.Ordinal) ||
            combined.Contains("bullseye", StringComparison.Ordinal) ||
            combined.Contains("buster", StringComparison.Ordinal))
        {
            return "Debian";
        }

        return null;
    }

    private static bool IsRunningAsRoot(string? lastUser)
    {
        if (string.IsNullOrWhiteSpace(lastUser))
        {
            return true;
        }

        return string.Equals(lastUser, "root", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(lastUser, "0", StringComparison.Ordinal);
    }

    private static string FormatStageVersion(string? tag, string? digest)
    {
        if (!string.IsNullOrWhiteSpace(tag) && !string.IsNullOrWhiteSpace(digest))
        {
            var shortDigest = digest.Length > 19 ? digest[..19] : digest;
            return $"{tag}@{shortDigest}";
        }

        if (!string.IsNullOrWhiteSpace(tag))
        {
            return tag;
        }

        if (!string.IsNullOrWhiteSpace(digest))
        {
            return digest.Length > 19 ? digest[..19] : digest;
        }

        return "latest";
    }

    private static List<(int LineNumber, string Text)> ReadLogicalLines(string content)
    {
        var result = new List<(int LineNumber, string Text)>();
        var rawLines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var buffer = new StringBuilder();
        var startLine = 0;

        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i];
            var trimmed = line.Trim();

            if (buffer.Length == 0)
            {
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                {
                    continue;
                }

                startLine = i + 1;
            }
            else if (trimmed.StartsWith('#'))
            {
                // Dockerfile comments inside line continuations are ignored.
                continue;
            }

            if (trimmed.EndsWith('\\'))
            {
                buffer.Append(trimmed[..^1]).Append(' ');
            }
            else
            {
                buffer.Append(trimmed);
                var combined = buffer.ToString().Trim();
                if (combined.Length > 0)
                {
                    result.Add((startLine, combined));
                }

                buffer.Clear();
            }
        }

        if (buffer.Length > 0)
        {
            var remaining = buffer.ToString().Trim();
            if (remaining.Length > 0)
            {
                result.Add((startLine, remaining));
            }
        }

        return result;
    }

    private static (string Instruction, string Arguments) SplitInstruction(string line)
    {
        var idx = 0;
        while (idx < line.Length && !char.IsWhiteSpace(line[idx]))
        {
            idx++;
        }

        var instruction = line[..idx];
        var rest = idx < line.Length ? line[idx..].Trim() : string.Empty;
        return (instruction, rest);
    }

    private static (string Name, string? Value) ParseArgDeclaration(string rest)
    {
        var eqIdx = rest.IndexOf('=');
        if (eqIdx < 0)
        {
            return (rest.Trim(), null);
        }

        var name = rest[..eqIdx].Trim();
        var value = rest[(eqIdx + 1)..].Trim().Trim('"', '\'');
        return (name, value);
    }

    private static List<(string Key, string Value)> ParseEnvAssignments(string rest)
    {
        var assignments = new List<(string Key, string Value)>();
        if (string.IsNullOrWhiteSpace(rest))
        {
            return assignments;
        }

        if (!rest.Contains('='))
        {
            // Legacy form: ENV KEY value with spaces
            var (key, value) = SplitInstruction(rest);
            if (!string.IsNullOrEmpty(key))
            {
                assignments.Add((key, value));
            }

            return assignments;
        }

        foreach (Match match in EnvKeyValueRegex().Matches(rest))
        {
            var key = match.Groups["key"].Value;
            var value = match.Groups["val"].Value;
            assignments.Add((key, value));
        }

        return assignments;
    }

    private static ParsedFrom? ParseFromInstruction(string rest, Dictionary<string, string> globalArgs)
    {
        var tokens = rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var idx = 0;
        while (idx < tokens.Length && tokens[idx].StartsWith("--", StringComparison.Ordinal))
        {
            idx++;
        }

        if (idx >= tokens.Length)
        {
            return null;
        }

        var rawImageRef = SubstituteArgs(tokens[idx], globalArgs);
        string? alias = null;
        if (idx + 2 < tokens.Length && string.Equals(tokens[idx + 1], "AS", StringComparison.OrdinalIgnoreCase))
        {
            alias = tokens[idx + 2];
        }

        if (string.IsNullOrWhiteSpace(rawImageRef))
        {
            return null;
        }

        string? digest = null;
        var atIdx = rawImageRef.IndexOf('@');
        var imageWithoutDigest = rawImageRef;
        if (atIdx >= 0)
        {
            digest = rawImageRef[(atIdx + 1)..].Trim();
            imageWithoutDigest = rawImageRef[..atIdx];
        }

        string? tag = null;
        var lastSlash = imageWithoutDigest.LastIndexOf('/');
        var lastColon = imageWithoutDigest.LastIndexOf(':');
        var imageName = imageWithoutDigest;
        if (lastColon > lastSlash)
        {
            tag = imageWithoutDigest[(lastColon + 1)..].Trim();
            imageName = imageWithoutDigest[..lastColon];
        }

        if (string.IsNullOrWhiteSpace(imageName))
        {
            return null;
        }

        return new ParsedFrom(imageName.Trim(), tag, digest, alias);
    }

    private static string SubstituteArgs(string input, Dictionary<string, string> args)
    {
        return ArgVarSubstitutionRegex.Replace(input, match =>
        {
            var name = match.Groups["name"].Success ? match.Groups["name"].Value : match.Groups["bare"].Value;
            if (args.TryGetValue(name, out var val) && !string.IsNullOrEmpty(val))
            {
                return val;
            }

            if (match.Groups["default"].Success)
            {
                return match.Groups["default"].Value;
            }

            return match.Value;
        });
    }

    private static string DeriveProjectName(string fileName)
    {
        var normalized = fileName.Replace('\\', '/').Trim('/');
        var dir = Path.GetDirectoryName(normalized)?.Replace('\\', '/');
        var baseName = Path.GetFileName(normalized);
        return string.IsNullOrEmpty(dir) ? baseName : $"{dir}/{baseName}";
    }

    [GeneratedRegex(@"^v?(\d+)(?:$|[.\-])", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingMajorRegex();

    [GeneratedRegex(@"^v?(\d+)\.(\d+)(?:$|[.\-])", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingMajorMinorRegex();

    [GeneratedRegex(@"(?<key>[A-Za-z_][A-Za-z0-9_]*)=(?<val>""[^""]*""|'[^']*'|\S*)", RegexOptions.CultureInvariant)]
    private static partial Regex EnvKeyValueRegex();

    private sealed record ParsedFrom(string ImageName, string? Tag, string? Digest, string? Alias);

    private sealed class ParsedStage(
        int Index,
        int LineNumber,
        string? Alias,
        string ImageName,
        string? Tag,
        string? Digest,
        bool IsScratchOrAlias)
    {
        public int Index { get; } = Index;
        public int LineNumber { get; } = LineNumber;
        public string? Alias { get; } = Alias;
        public string ImageName { get; } = ImageName;
        public string? Tag { get; } = Tag;
        public string? Digest { get; } = Digest;
        public bool IsScratchOrAlias { get; } = IsScratchOrAlias;
        public string? LastUser { get; set; }
        public Dictionary<string, string> StageArgs { get; } = new(StringComparer.Ordinal);
        public List<SecurityAdvisory> Advisories { get; } = [];
        public List<(string Name, string Version)> OsPackages { get; } = [];
    }
}
