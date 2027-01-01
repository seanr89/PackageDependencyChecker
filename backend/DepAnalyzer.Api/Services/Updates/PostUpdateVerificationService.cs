using System.Text.Json;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;
using DepAnalyzer.Api.Services.RepoScanner;
using DepAnalyzer.Api.Services.Scoring;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Updates;

public sealed class PostUpdateVerificationService : IPostUpdateVerificationService
{
    private readonly ICommandExecutionRunner _commandRunner;
    private readonly Dictionary<Ecosystem, IManifestParser> _parsers;
    private readonly IRiskScoringEngine _scoringEngine;
    private readonly AnalyzerOptions _options;

    public PostUpdateVerificationService(
        ICommandExecutionRunner commandRunner,
        IEnumerable<IManifestParser> parsers,
        IRiskScoringEngine scoringEngine,
        IOptions<AnalyzerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentNullException.ThrowIfNull(parsers);
        ArgumentNullException.ThrowIfNull(scoringEngine);
        ArgumentNullException.ThrowIfNull(options);

        _commandRunner = commandRunner;
        _parsers = parsers.ToDictionary(p => p.Ecosystem);
        _scoringEngine = scoringEngine;
        _options = options.Value ?? new AnalyzerOptions();
    }

    public async Task<PostUpdateVerifyResponse> VerifyAndRefreshAsync(
        AnalysisResponse analysis,
        IReadOnlyList<string> modifiedFiles,
        IReadOnlyList<string> updatedPackageIds,
        PostUpdateVerificationOptions options,
        string? rollbackId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(modifiedFiles);
        ArgumentNullException.ThrowIfNull(updatedPackageIds);
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(analysis.RepoPath))
        {
            throw new InvalidOperationException(
                "This analysis is not linked to a local repository path. Post-update verification is only available in Mode B.");
        }

        if (!options.HasAnyEnabled)
        {
            return new PostUpdateVerifyResponse(
                new PostUpdateVerificationResult(
                    Succeeded: true,
                    LockfileRefreshed: false,
                    RefreshedLockfiles: [],
                    Steps: []),
                analysis,
                rollbackId);
        }

        var canonicalRepoRoot = RepoPathGuard.ValidateAndCanonicalizeDirectory(analysis.RepoPath);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(_options.PostUpdateCommandTimeoutSeconds, 10, 600));
        var maxOutputBytes = Math.Max(1024, _options.MaxPostUpdateOutputBytes);

        var (targets, skippedDockerFiles) = ResolveVerificationTargets(
            canonicalRepoRoot,
            analysis,
            modifiedFiles,
            updatedPackageIds);

        var steps = new List<VerificationCommandResult>();
        var refreshedLockfiles = new List<string>();
        var currentAnalysis = analysis;

        foreach (var dockerFile in skippedDockerFiles)
        {
            steps.Add(new VerificationCommandResult(
                Kind: VerificationStepKind.LockfileSync,
                Ecosystem: Ecosystem.Docker,
                WorkingDirectory: GetRelativeDirectory(canonicalRepoRoot, Path.GetDirectoryName(dockerFile) ?? canonicalRepoRoot),
                Command: "docker (skipped)",
                Status: VerificationStepStatus.Skipped,
                ExitCode: null,
                DurationMs: 0,
                Stdout: string.Empty,
                Stderr: string.Empty,
                Message: $"Post-update lockfile sync and build/test verification applies to npm and NuGet manifests, not '{RepoPathGuard.ToRelativeNormalizedPath(canonicalRepoRoot, dockerFile)}'."));
        }

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relWorkDir = GetRelativeDirectory(canonicalRepoRoot, target.WorkingDirectory);
            var syncFailed = false;
            var buildFailed = false;

            if (options.SyncLockfile)
            {
                var syncSpec = target.Ecosystem == Ecosystem.Npm
                    ? PostUpdateCommandBuilder.BuildNpmLockfileSync(
                        canonicalRepoRoot,
                        target.WorkingDirectory,
                        options.NpmSyncMode,
                        timeout,
                        maxOutputBytes)
                    : PostUpdateCommandBuilder.BuildDotNetRestore(
                        canonicalRepoRoot,
                        target.WorkingDirectory,
                        target.ProjectFileName!,
                        timeout,
                        maxOutputBytes);

                var syncStep = await ExecuteStepAsync(
                    VerificationStepKind.LockfileSync,
                    target.Ecosystem,
                    relWorkDir,
                    syncSpec,
                    cancellationToken).ConfigureAwait(false);
                steps.Add(syncStep);

                if (syncStep.Status == VerificationStepStatus.Succeeded)
                {
                    var refreshResult = await RefreshFromLockfileAsync(
                        canonicalRepoRoot,
                        currentAnalysis,
                        target,
                        cancellationToken).ConfigureAwait(false);

                    currentAnalysis = refreshResult.Analysis;
                    if (refreshResult.RefreshedLockfilePath is not null)
                    {
                        refreshedLockfiles.Add(refreshResult.RefreshedLockfilePath);
                    }
                }
                else
                {
                    syncFailed = true;
                }
            }

            if (options.RunBuild)
            {
                if (syncFailed)
                {
                    steps.Add(CreateSkippedStep(
                        VerificationStepKind.Build,
                        target.Ecosystem,
                        relWorkDir,
                        target.Ecosystem == Ecosystem.Npm ? "npm run build" : $"dotnet build {target.ProjectFileName}",
                        "Skipped because lockfile sync failed."));
                    buildFailed = true;
                }
                else if (target.Ecosystem == Ecosystem.Npm &&
                         !await HasNpmScriptAsync(target.WorkingDirectory, "build", cancellationToken).ConfigureAwait(false))
                {
                    steps.Add(CreateSkippedStep(
                        VerificationStepKind.Build,
                        Ecosystem.Npm,
                        relWorkDir,
                        "npm run build",
                        "No 'build' script found in package.json."));
                }
                else
                {
                    var buildSpec = target.Ecosystem == Ecosystem.Npm
                        ? PostUpdateCommandBuilder.BuildNpmBuild(
                            canonicalRepoRoot,
                            target.WorkingDirectory,
                            timeout,
                            maxOutputBytes)
                        : PostUpdateCommandBuilder.BuildDotNetBuild(
                            canonicalRepoRoot,
                            target.WorkingDirectory,
                            target.ProjectFileName!,
                            timeout,
                            maxOutputBytes);

                    var buildStep = await ExecuteStepAsync(
                        VerificationStepKind.Build,
                        target.Ecosystem,
                        relWorkDir,
                        buildSpec,
                        cancellationToken).ConfigureAwait(false);
                    steps.Add(buildStep);

                    if (buildStep.Status is VerificationStepStatus.Failed or VerificationStepStatus.TimedOut)
                    {
                        buildFailed = true;
                    }
                }
            }

            if (options.RunTests)
            {
                if (syncFailed)
                {
                    steps.Add(CreateSkippedStep(
                        VerificationStepKind.Test,
                        target.Ecosystem,
                        relWorkDir,
                        target.Ecosystem == Ecosystem.Npm ? "npm test" : $"dotnet test {target.ProjectFileName}",
                        "Skipped because lockfile sync failed."));
                }
                else if (buildFailed)
                {
                    steps.Add(CreateSkippedStep(
                        VerificationStepKind.Test,
                        target.Ecosystem,
                        relWorkDir,
                        target.Ecosystem == Ecosystem.Npm ? "npm test" : $"dotnet test {target.ProjectFileName}",
                        "Skipped because build failed."));
                }
                else if (target.Ecosystem == Ecosystem.Npm &&
                         !await HasNpmScriptAsync(target.WorkingDirectory, "test", cancellationToken).ConfigureAwait(false))
                {
                    steps.Add(CreateSkippedStep(
                        VerificationStepKind.Test,
                        Ecosystem.Npm,
                        relWorkDir,
                        "npm test",
                        "No 'test' script found in package.json."));
                }
                else
                {
                    var testSpec = target.Ecosystem == Ecosystem.Npm
                        ? PostUpdateCommandBuilder.BuildNpmTest(
                            canonicalRepoRoot,
                            target.WorkingDirectory,
                            timeout,
                            maxOutputBytes)
                        : PostUpdateCommandBuilder.BuildDotNetTest(
                            canonicalRepoRoot,
                            target.WorkingDirectory,
                            target.ProjectFileName!,
                            timeout,
                            maxOutputBytes);

                    var testStep = await ExecuteStepAsync(
                        VerificationStepKind.Test,
                        target.Ecosystem,
                        relWorkDir,
                        testSpec,
                        cancellationToken).ConfigureAwait(false);
                    steps.Add(testStep);
                }
            }
        }

        var succeeded = steps.All(s => s.Status is VerificationStepStatus.Succeeded or VerificationStepStatus.Skipped);
        var distinctLockfiles = refreshedLockfiles.Distinct(StringComparer.Ordinal).ToList();

        return new PostUpdateVerifyResponse(
            Verification: new PostUpdateVerificationResult(
                Succeeded: succeeded,
                LockfileRefreshed: distinctLockfiles.Count > 0,
                RefreshedLockfiles: distinctLockfiles,
                Steps: steps),
            Analysis: currentAnalysis,
            RollbackId: rollbackId);
    }

    private async Task<VerificationCommandResult> ExecuteStepAsync(
        VerificationStepKind kind,
        Ecosystem ecosystem,
        string relWorkDir,
        CommandExecutionSpec spec,
        CancellationToken cancellationToken)
    {
        var displayCommand = PostUpdateCommandBuilder.FormatDisplayCommand(spec.Executable, spec.Arguments);
        var result = await _commandRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(result.StartupError))
        {
            return new VerificationCommandResult(
                Kind: kind,
                Ecosystem: ecosystem,
                WorkingDirectory: relWorkDir,
                Command: displayCommand,
                Status: VerificationStepStatus.Failed,
                ExitCode: null,
                DurationMs: result.DurationMs,
                Stdout: result.Stdout,
                Stderr: string.IsNullOrWhiteSpace(result.Stderr) ? result.StartupError : result.Stderr,
                OutputTruncated: result.OutputTruncated,
                Message: result.StartupError);
        }

        if (result.TimedOut)
        {
            return new VerificationCommandResult(
                Kind: kind,
                Ecosystem: ecosystem,
                WorkingDirectory: relWorkDir,
                Command: displayCommand,
                Status: VerificationStepStatus.TimedOut,
                ExitCode: null,
                DurationMs: result.DurationMs,
                Stdout: result.Stdout,
                Stderr: result.Stderr,
                OutputTruncated: result.OutputTruncated,
                Message: $"Command timed out after {spec.Timeout.TotalSeconds:0}s.");
        }

        var succeeded = result.ExitCode == 0;
        return new VerificationCommandResult(
            Kind: kind,
            Ecosystem: ecosystem,
            WorkingDirectory: relWorkDir,
            Command: displayCommand,
            Status: succeeded ? VerificationStepStatus.Succeeded : VerificationStepStatus.Failed,
            ExitCode: result.ExitCode,
            DurationMs: result.DurationMs,
            Stdout: result.Stdout,
            Stderr: result.Stderr,
            OutputTruncated: result.OutputTruncated,
            Message: succeeded
                ? $"Completed with exit code 0."
                : $"Exited with code {result.ExitCode}.");
    }

    private static VerificationCommandResult CreateSkippedStep(
        VerificationStepKind kind,
        Ecosystem ecosystem,
        string relWorkDir,
        string command,
        string message) =>
        new(
            Kind: kind,
            Ecosystem: ecosystem,
            WorkingDirectory: relWorkDir,
            Command: command,
            Status: VerificationStepStatus.Skipped,
            ExitCode: null,
            DurationMs: 0,
            Stdout: string.Empty,
            Stderr: string.Empty,
            OutputTruncated: false,
            Message: message);

    private static (List<VerificationTarget> Targets, List<string> SkippedDockerFiles) ResolveVerificationTargets(
        string canonicalRepoRoot,
        AnalysisResponse analysis,
        IReadOnlyList<string> modifiedFiles,
        IReadOnlyList<string> updatedPackageIds)
    {
        var targets = new List<VerificationTarget>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedDocker = new List<string>();
        var updatedIdSet = updatedPackageIds.ToHashSet(StringComparer.Ordinal);

        void AddTarget(VerificationTarget target)
        {
            var key = $"{target.Ecosystem}:{target.WorkingDirectory}:{target.ProjectFileName ?? string.Empty}";
            if (seenKeys.Add(key))
            {
                targets.Add(target);
            }
        }

        foreach (var rawRelPath in modifiedFiles)
        {
            if (!RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, rawRelPath, out var fullPath, out _))
            {
                continue;
            }

            var fileName = Path.GetFileName(fullPath);
            var dirPath = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(dirPath))
            {
                continue;
            }

            if (string.Equals(fileName, "package.json", StringComparison.OrdinalIgnoreCase))
            {
                var manifestId = FindManifestIdForFile(analysis, rawRelPath, Ecosystem.Npm);
                AddTarget(new VerificationTarget(Ecosystem.Npm, dirPath, null, manifestId, rawRelPath));
            }
            else if (fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var manifestId = FindManifestIdForFile(analysis, rawRelPath, Ecosystem.NuGet);
                AddTarget(new VerificationTarget(Ecosystem.NuGet, dirPath, fileName, manifestId, rawRelPath));
            }
            else if (string.Equals(fileName, "Directory.Packages.props", StringComparison.OrdinalIgnoreCase))
            {
                var affectedProjects = analysis.Packages
                    .Where(p => p.Ecosystem == Ecosystem.NuGet && (updatedIdSet.Count == 0 || updatedIdSet.Contains(p.Id)))
                    .Select(p => (p.ManifestFile ?? analysis.PrimaryManifestFile, p.ManifestId))
                    .Where(pair => !string.IsNullOrWhiteSpace(pair.Item1))
                    .Distinct()
                    .ToList();

                if (affectedProjects.Count == 0 && !string.IsNullOrWhiteSpace(analysis.PrimaryManifestFile))
                {
                    affectedProjects.Add((analysis.PrimaryManifestFile, null));
                }

                foreach (var (projRelPath, manifestId) in affectedProjects)
                {
                    if (projRelPath is null ||
                        !RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, projRelPath, out var csprojFull, out _))
                    {
                        continue;
                    }

                    var csprojName = Path.GetFileName(csprojFull);
                    var csprojDir = Path.GetDirectoryName(csprojFull);
                    if (!string.IsNullOrWhiteSpace(csprojDir) &&
                        csprojName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(csprojFull))
                    {
                        AddTarget(new VerificationTarget(
                            Ecosystem.NuGet,
                            csprojDir,
                            csprojName,
                            manifestId ?? FindManifestIdForFile(analysis, projRelPath, Ecosystem.NuGet),
                            projRelPath));
                    }
                }
            }
            else if (DockerfileFileHelper.IsDockerfileName(fileName))
            {
                skippedDocker.Add(fullPath);
            }
        }

        return (targets, skippedDocker);
    }

    private static string? FindManifestIdForFile(
        AnalysisResponse analysis,
        string relativeFilePath,
        Ecosystem ecosystem)
    {
        if (analysis.Projects is not { Count: > 0 })
        {
            return null;
        }

        var normalized = relativeFilePath.Replace('\\', '/');
        var normalizedDir = Path.GetDirectoryName(normalized)?.Replace('\\', '/') ?? string.Empty;

        var exact = analysis.Projects.FirstOrDefault(p =>
            p.Ecosystem == ecosystem &&
            string.Equals(p.PrimaryManifestFile.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact.ManifestId;
        }

        var byDir = analysis.Projects.FirstOrDefault(p =>
        {
            if (p.Ecosystem != ecosystem)
            {
                return false;
            }

            var projDir = Path.GetDirectoryName(p.PrimaryManifestFile.Replace('\\', '/'))?.Replace('\\', '/') ?? string.Empty;
            return string.Equals(projDir, normalizedDir, StringComparison.OrdinalIgnoreCase);
        });

        return byDir?.ManifestId;
    }

    private async Task<bool> HasNpmScriptAsync(
        string workingDirectory,
        string scriptName,
        CancellationToken cancellationToken)
    {
        var pkgJsonPath = Path.Combine(workingDirectory, "package.json");
        if (!File.Exists(pkgJsonPath) || RepoPathGuard.IsReparsePointOrSymlink(new FileInfo(pkgJsonPath)))
        {
            return false;
        }

        try
        {
            var raw = await File.ReadAllTextAsync(pkgJsonPath, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("scripts", out var scripts) ||
                scripts.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return scripts.TryGetProperty(scriptName, out var scriptVal) &&
                   scriptVal.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(scriptVal.GetString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private async Task<(AnalysisResponse Analysis, string? RefreshedLockfilePath)> RefreshFromLockfileAsync(
        string canonicalRepoRoot,
        AnalysisResponse analysis,
        VerificationTarget target,
        CancellationToken cancellationToken)
    {
        if (!_parsers.TryGetValue(target.Ecosystem, out var parser))
        {
            return (analysis, null);
        }

        var inputs = new List<ManifestFileInput>();
        string? lockfileRelativePath = null;

        if (target.Ecosystem == Ecosystem.Npm)
        {
            var lockfileInput = await TryReadSafeManifestInputAsync(
                canonicalRepoRoot,
                Path.Combine(target.WorkingDirectory, "package-lock.json"),
                cancellationToken).ConfigureAwait(false);

            if (lockfileInput is null)
            {
                return (analysis, null);
            }

            lockfileRelativePath = lockfileInput.FileName;
            inputs.Add(lockfileInput);

            var pkgJsonInput = await TryReadSafeManifestInputAsync(
                canonicalRepoRoot,
                Path.Combine(target.WorkingDirectory, "package.json"),
                cancellationToken).ConfigureAwait(false);
            if (pkgJsonInput is not null)
            {
                inputs.Add(pkgJsonInput);
            }
        }
        else if (target.Ecosystem == Ecosystem.NuGet && target.ProjectFileName is not null)
        {
            var lockfileInput = await TryReadSafeManifestInputAsync(
                canonicalRepoRoot,
                Path.Combine(target.WorkingDirectory, "packages.lock.json"),
                cancellationToken).ConfigureAwait(false);

            if (lockfileInput is null)
            {
                return (analysis, null);
            }

            lockfileRelativePath = lockfileInput.FileName;
            var csprojInput = await TryReadSafeManifestInputAsync(
                canonicalRepoRoot,
                Path.Combine(target.WorkingDirectory, target.ProjectFileName),
                cancellationToken).ConfigureAwait(false);
            if (csprojInput is null)
            {
                return (analysis, null);
            }

            inputs.Add(csprojInput);
            inputs.Add(lockfileInput);

            var propsPath = FindNearestDirectoryPackagesProps(canonicalRepoRoot, target.WorkingDirectory);
            if (propsPath is not null)
            {
                var propsInput = await TryReadSafeManifestInputAsync(
                    canonicalRepoRoot,
                    propsPath,
                    cancellationToken).ConfigureAwait(false);
                if (propsInput is not null)
                {
                    inputs.Add(propsInput);
                }
            }
        }
        else
        {
            return (analysis, null);
        }

        ParsedManifest parsed;
        try
        {
            parsed = parser.Parse(inputs);
        }
        catch (FormatException)
        {
            return (analysis, null);
        }

        if (parsed.Dependencies.Count == 0)
        {
            return (analysis, lockfileRelativePath);
        }

        var updatedAnalysis = ReconcileAnalysisWithLockfile(analysis, target, parsed);
        return (updatedAnalysis, lockfileRelativePath);
    }

    private AnalysisResponse ReconcileAnalysisWithLockfile(
        AnalysisResponse analysis,
        VerificationTarget target,
        ParsedManifest parsed)
    {
        var parsedByName = parsed.Dependencies
            .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var targetRuntime = !string.IsNullOrWhiteSpace(target.ManifestId) && analysis.Projects is { Count: > 0 }
            ? analysis.Projects.FirstOrDefault(p => string.Equals(p.ManifestId, target.ManifestId, StringComparison.Ordinal))?.TargetRuntime
            : analysis.TargetRuntime;

        var nextPackages = new List<PackageAnalysisResult>(analysis.Packages.Count);
        var changed = false;

        foreach (var pkg in analysis.Packages)
        {
            var belongsToTarget = target.ManifestId is not null
                ? string.Equals(pkg.ManifestId, target.ManifestId, StringComparison.Ordinal)
                : pkg.Ecosystem == target.Ecosystem;

            if (!belongsToTarget)
            {
                nextPackages.Add(pkg);
                continue;
            }

            if (!parsedByName.TryGetValue(pkg.Name, out var parsedDep))
            {
                if (!pkg.IsDirect)
                {
                    // Transitive dependency was eliminated after lockfile regeneration.
                    changed = true;
                    continue;
                }

                nextPackages.Add(pkg);
                continue;
            }

            var newVersion = parsedDep.CurrentVersion;
            var versionChanged = !string.Equals(pkg.CurrentVersion, newVersion, StringComparison.OrdinalIgnoreCase);
            var jump = _scoringEngine.ComputeSemVerJump(newVersion, pkg.LatestVersion);
            var isUpToDate = jump == SemVerJump.None;

            var remainingAdvisories = FilterRemainingAdvisories(pkg.SecurityAdvisories, newVersion, isUpToDate);
            var remainingBreaking = isUpToDate ? [] : pkg.BreakingChanges;

            var scoring = _scoringEngine.Score(new RiskScoringInput(
                PackageName: pkg.Name,
                CurrentVersion: newVersion,
                LatestVersion: pkg.LatestVersion,
                LatestCompatibleVersion: pkg.LatestCompatibleVersion ?? pkg.LatestVersion,
                IsDirect: pkg.IsDirect,
                Scope: pkg.Scope,
                TargetRuntime: targetRuntime,
                SecurityAdvisories: remainingAdvisories,
                BreakingChanges: remainingBreaking,
                UsageLocations: pkg.UsageLocations,
                IsRuntimeIncompatible: null));

            var reconciled = pkg with
            {
                CurrentVersion = newVersion,
                DependencyChain = parsedDep.DependencyChain.Count > 0 ? parsedDep.DependencyChain : pkg.DependencyChain,
                DependencyChains = parsedDep.DependencyChains ?? pkg.DependencyChains,
                TotalDependencyChainCount = parsedDep.TotalDependencyChainCount ?? pkg.TotalDependencyChainCount,
                SemVerJump = scoring.SemVerJump,
                RiskLevel = scoring.RiskLevel,
                RiskScore = scoring.RiskScore,
                RiskFactors = scoring.RiskFactors,
                SecurityAdvisories = remainingAdvisories,
                BreakingChanges = remainingBreaking
            };

            if (versionChanged ||
                reconciled.RiskScore != pkg.RiskScore ||
                reconciled.SecurityAdvisories.Count != pkg.SecurityAdvisories.Count)
            {
                changed = true;
            }

            nextPackages.Add(reconciled);
        }

        return changed
            ? AnalysisSummaryRebuilder.Rebuild(analysis, nextPackages)
            : analysis;
    }

    private IReadOnlyList<SecurityAdvisory> FilterRemainingAdvisories(
        IReadOnlyList<SecurityAdvisory> existingAdvisories,
        string newCurrentVersion,
        bool isUpToDate)
    {
        if (isUpToDate)
        {
            return [];
        }

        if (existingAdvisories.Count == 0)
        {
            return existingAdvisories;
        }

        return existingAdvisories
            .Where(adv =>
                string.IsNullOrWhiteSpace(adv.FixedInVersion) ||
                _scoringEngine.ComputeSemVerJump(newCurrentVersion, adv.FixedInVersion) != SemVerJump.None)
            .ToList();
    }

    private async Task<ManifestFileInput?> TryReadSafeManifestInputAsync(
        string canonicalRepoRoot,
        string fullPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(fullPath))
        {
            return null;
        }

        var relPath = RepoPathGuard.ToRelativeNormalizedPath(canonicalRepoRoot, fullPath);
        if (!RepoPathGuard.TryResolveSafeFile(canonicalRepoRoot, relPath, out var verifiedPath, out _))
        {
            return null;
        }

        var info = new FileInfo(verifiedPath);
        if (!info.Exists || RepoPathGuard.IsReparsePointOrSymlink(info))
        {
            return null;
        }

        var maxBytes = Math.Max(UpdateRollbackStore.MaxSnapshotFileSizeBytes, _options.MaxFileSizeBytes);
        if (info.Length > maxBytes)
        {
            return null;
        }

        try
        {
            var content = await File.ReadAllTextAsync(verifiedPath, cancellationToken).ConfigureAwait(false);
            return new ManifestFileInput(relPath, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FindNearestDirectoryPackagesProps(string canonicalRepoRoot, string startDirectory)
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

    private static string GetRelativeDirectory(string canonicalRepoRoot, string directoryPath)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(canonicalRepoRoot);
        var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        if (string.Equals(normalizedRoot, normalizedDir, RepoPathGuard.PathComparison))
        {
            return ".";
        }

        return RepoPathGuard.ToRelativeNormalizedPath(normalizedRoot, normalizedDir);
    }

    private sealed record VerificationTarget(
        Ecosystem Ecosystem,
        string WorkingDirectory,
        string? ProjectFileName,
        string? ManifestId,
        string SourceManifestFile);
}
