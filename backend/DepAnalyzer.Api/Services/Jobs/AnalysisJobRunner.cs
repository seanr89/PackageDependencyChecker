using System.Threading.Channels;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Advisories;
using DepAnalyzer.Api.Services.Changelogs;
using DepAnalyzer.Api.Services.Graph;
using DepAnalyzer.Api.Services.Health;
using DepAnalyzer.Api.Services.Parsers;
using DepAnalyzer.Api.Services.Registries;
using DepAnalyzer.Api.Services.RepoScanner;
using DepAnalyzer.Api.Services.Scoring;

namespace DepAnalyzer.Api.Services.Jobs;

public sealed record AnalysisJobRequest(
    string AnalysisId,
    Ecosystem? ExpectedEcosystem,
    IReadOnlyList<ManifestFileInput> Files,
    string? RepoPath,
    string? ManifestId,
    IReadOnlyList<AnalysisWarning>? InitialWarnings = null,
    IReadOnlyList<string>? ManifestIds = null,
    string? WorkspaceId = null,
    bool ScanAll = false);

public sealed class AnalysisJobRunner : BackgroundService
{
    private const int DefaultChannelCapacity = 100;

    private readonly Channel<AnalysisJobRequest> _channel;
    private readonly IAnalysisJobStore _jobStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AnalysisJobRunner> _logger;

    public AnalysisJobRunner(
        IAnalysisJobStore jobStore,
        IServiceScopeFactory scopeFactory,
        ILogger<AnalysisJobRunner> logger)
    {
        ArgumentNullException.ThrowIfNull(jobStore);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(logger);

        _jobStore = jobStore;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _channel = Channel.CreateBounded<AnalysisJobRequest>(new BoundedChannelOptions(DefaultChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    public ValueTask EnqueueAsync(
        AnalysisJobRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _channel.Writer.WriteAsync(request, cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var request in _channel.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunJobSafelyAsync(request, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is shutting down cleanly.
        }
    }

    private async Task RunJobSafelyAsync(
        AnalysisJobRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            await ProcessJobAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Analysis job {AnalysisId} canceled during shutdown.", request.AnalysisId);
            _jobStore.Fail(request.AnalysisId, "Analysis was canceled because the server is shutting down.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Analysis job {AnalysisId} failed.", request.AnalysisId);
            _jobStore.Fail(request.AnalysisId, ex.Message);
        }
    }

    private async Task ProcessJobAsync(
        AnalysisJobRequest request,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var services = scope.ServiceProvider;

        var parsers = services.GetServices<IManifestParser>().ToList();
        var registryClients = services.GetServices<IRegistryClient>().ToList();
        var advisoryClient = services.GetRequiredService<IAdvisoryClient>();
        var advisoryEnrichmentClient = services.GetService<IAdvisoryEnrichmentClient>();
        var changelogAnalyzer = services.GetRequiredService<IChangelogAnalyzer>();
        var healthAnalyzer = services.GetService<IPackageHealthAnalyzer>();
        var scoringEngine = services.GetRequiredService<IRiskScoringEngine>();

        var warnings = new List<AnalysisWarning>();
        if (request.InitialWarnings is { Count: > 0 })
        {
            warnings.AddRange(request.InitialWarnings);
        }

        // Stage 1: Parsing
        var parsedContexts = new List<ParsedManifestContext>();
        string? workspaceName = null;

        var requestedManifestIds = BuildRequestedManifestIds(request);
        var useBatchRepoLoad = request.ScanAll ||
                               !string.IsNullOrWhiteSpace(request.WorkspaceId) ||
                               requestedManifestIds.Count > 1;

        EmitProgress(request.AnalysisId, AnalysisStage.Parsing, 10, 0, Math.Max(1, request.Files.Count), "Parsing manifest files...");

        if (useBatchRepoLoad)
        {
            if (string.IsNullOrWhiteSpace(request.RepoPath))
            {
                throw new InvalidOperationException(
                    "A repository path is required for multi-manifest or workspace analysis.");
            }

            var repoDiscovery = services.GetService<IRepoDiscoveryService>()
                ?? throw new InvalidOperationException(
                    "Repository discovery service is not configured for workspace analysis.");

            var batch = await repoDiscovery
                .LoadManifestsAsync(
                    request.RepoPath,
                    requestedManifestIds,
                    request.WorkspaceId,
                    request.ScanAll,
                    cancellationToken)
                .ConfigureAwait(false);

            workspaceName = batch.WorkspaceName;
            warnings.AddRange(batch.Warnings);

            foreach (var loaded in batch.Manifests)
            {
                warnings.AddRange(loaded.Warnings);
                if (loaded.Files.Count == 0)
                {
                    warnings.Add(new AnalysisWarning(
                        WarningCode.InvalidManifestPart,
                        AnalysisStage.Parsing,
                        $"Skipped project '{loaded.Manifest.DisplayName}' ({loaded.Manifest.PrimaryFile}): no readable manifest files."));
                    continue;
                }

                var parser = SelectParser(parsers, loaded.Files, loaded.Manifest.Ecosystem);
                var parsed = parser.Parse(loaded.Files);
                warnings.AddRange(parsed.Warnings);

                parsedContexts.Add(new ParsedManifestContext(
                    ManifestId: loaded.Manifest.Id,
                    ProjectName: string.IsNullOrWhiteSpace(loaded.Manifest.DisplayName)
                        ? parsed.ProjectName
                        : loaded.Manifest.DisplayName,
                    PrimaryManifestFile: loaded.Manifest.PrimaryFile,
                    Parsed: parsed));
            }

            if (parsedContexts.Count == 0)
            {
                throw new InvalidOperationException("No manifest files were available for parsing.");
            }
        }
        else
        {
            var filesToParse = request.Files;
            var expectedEcosystem = request.ExpectedEcosystem;
            string? primaryManifestFile = null;
            string manifestId = request.ManifestId ?? "default";

            if (!string.IsNullOrWhiteSpace(request.ManifestId))
            {
                if (string.IsNullOrWhiteSpace(request.RepoPath))
                {
                    throw new InvalidOperationException("A repository path is required when manifestId is specified.");
                }

                var repoDiscovery = services.GetService<IRepoDiscoveryService>()
                    ?? throw new InvalidOperationException(
                        "Repository discovery service is not configured for manifestId-based analysis.");

                var loaded = await repoDiscovery
                    .LoadManifestAsync(request.RepoPath, request.ManifestId, cancellationToken)
                    .ConfigureAwait(false);

                filesToParse = loaded.Files;
                expectedEcosystem = loaded.Manifest.Ecosystem;
                primaryManifestFile = loaded.Manifest.PrimaryFile;
                manifestId = loaded.Manifest.Id;
                warnings.AddRange(loaded.Warnings);
            }
            else if (filesToParse.Count > 0)
            {
                primaryManifestFile = filesToParse[0].FileName;
            }

            if (filesToParse.Count == 0)
            {
                throw new InvalidOperationException("No manifest files were available for parsing.");
            }

            var parser = SelectParser(parsers, filesToParse, expectedEcosystem);
            var parsedManifest = parser.Parse(filesToParse);
            warnings.AddRange(parsedManifest.Warnings);

            parsedContexts.Add(new ParsedManifestContext(
                ManifestId: manifestId,
                ProjectName: parsedManifest.ProjectName,
                PrimaryManifestFile: primaryManifestFile ?? string.Empty,
                Parsed: parsedManifest));
        }

        var isMultiProject = parsedContexts.Count > 1;
        var scopedDependencies = new List<ScopedDependency>();
        foreach (var ctx in parsedContexts)
        {
            foreach (var dep in ctx.Parsed.Dependencies)
            {
                var resultId = isMultiProject ? $"{ctx.ManifestId}::{dep.Id}" : dep.Id;
                var packageVersionKey = BuildPackageVersionKey(dep.Ecosystem, dep.Name, dep.CurrentVersion);
                var registryKey = BuildRegistryKey(packageVersionKey, ctx.Parsed.TargetRuntime);
                var advisoryKey = BuildAdvisoryKey(packageVersionKey, dep.OsvEcosystemOverride);
                var healthKey = BuildPackageKey(dep.Ecosystem, dep.Name);

                scopedDependencies.Add(new ScopedDependency(
                    ResultId: resultId,
                    PackageVersionKey: packageVersionKey,
                    RegistryKey: registryKey,
                    AdvisoryKey: advisoryKey,
                    HealthKey: healthKey,
                    Context: ctx,
                    Dependency: dep));
            }
        }

        var totalDeps = scopedDependencies.Count;
        var responseProjectName = ResolveResponseProjectName(parsedContexts, workspaceName, request.RepoPath);
        var primaryEcosystem = parsedContexts[0].Parsed.Ecosystem;
        var responsePrimaryManifestFile = isMultiProject
            ? null
            : (string.IsNullOrWhiteSpace(parsedContexts[0].PrimaryManifestFile)
                ? null
                : parsedContexts[0].PrimaryManifestFile);
        var responseTargetRuntime = ResolveResponseTargetRuntime(parsedContexts);

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Parsing,
            15,
            totalDeps,
            totalDeps,
            isMultiProject
                ? $"Parsed {totalDeps} package(s) across {parsedContexts.Count} project(s)."
                : $"Parsed {totalDeps} package(s) from {responseProjectName}.");

        // Stage 2: Registries (deduplicated per ecosystem + package + version + targetRuntime)
        var uniqueRegistryEntries = new Dictionary<string, ScopedDependency>(StringComparer.Ordinal);
        foreach (var entry in scopedDependencies)
        {
            if (entry.Dependency.Ecosystem == Ecosystem.Docker && !entry.Dependency.IsDirect)
            {
                continue;
            }

            uniqueRegistryEntries.TryAdd(entry.RegistryKey, entry);
        }

        var ecosystemsInScan = parsedContexts
            .Select(c => c.Parsed.Ecosystem)
            .Distinct()
            .ToList();

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Registries,
            20,
            0,
            uniqueRegistryEntries.Count,
            isMultiProject
                ? $"Looking up {uniqueRegistryEntries.Count} unique package(s) across {ecosystemsInScan.Count} ecosystem(s)..."
                : $"Looking up {totalDeps} package(s) in {primaryEcosystem} registry...");

        var registryByLookupKey = new Dictionary<string, RegistryLookupResult>(StringComparer.Ordinal);
        foreach (var ecosystem in ecosystemsInScan)
        {
            var registryClient = registryClients.FirstOrDefault(c => c.Ecosystem == ecosystem)
                ?? throw new InvalidOperationException(
                    $"No registry client is registered for ecosystem '{ecosystem}'.");

            var ecoQueries = uniqueRegistryEntries.Values
                .Where(e => e.Dependency.Ecosystem == ecosystem)
                .Select(e => new RegistryLookupQuery(
                    PackageKey: e.RegistryKey,
                    Name: e.Dependency.Name,
                    Ecosystem: e.Dependency.Ecosystem,
                    CurrentVersion: e.Dependency.CurrentVersion,
                    TargetRuntime: e.Context.Parsed.TargetRuntime))
                .ToList();

            if (ecoQueries.Count == 0)
            {
                continue;
            }

            var registryBatch = await registryClient
                .LookupAsync(ecoQueries, cancellationToken)
                .ConfigureAwait(false);
            warnings.AddRange(registryBatch.Warnings);

            foreach (var (key, lookup) in registryBatch.Results)
            {
                registryByLookupKey[key] = lookup;
            }
        }

        var registryByResultId = new Dictionary<string, RegistryLookupResult>(scopedDependencies.Count, StringComparer.Ordinal);
        foreach (var entry in scopedDependencies)
        {
            if (registryByLookupKey.TryGetValue(entry.RegistryKey, out var lookup))
            {
                registryByResultId[entry.ResultId] = lookup;
            }
            else
            {
                registryByResultId[entry.ResultId] = new RegistryLookupResult(
                    PackageKey: entry.ResultId,
                    Name: entry.Dependency.Name,
                    Ecosystem: entry.Dependency.Ecosystem,
                    CurrentVersion: entry.Dependency.CurrentVersion,
                    LatestVersion: entry.Dependency.CurrentVersion,
                    LatestCompatibleVersion: entry.Dependency.CurrentVersion,
                    IsRuntimeCompatible: true,
                    LookupFailed: true);
            }
        }

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Registries,
            35,
            totalDeps,
            totalDeps,
            $"Completed registry lookups for {uniqueRegistryEntries.Count} unique package(s).");

        // Stage 3: Advisories + KEV/EPSS enrichment (deduplicated by package + version)
        var uniqueAdvisoryEntries = new Dictionary<string, ScopedDependency>(StringComparer.Ordinal);
        foreach (var entry in scopedDependencies)
        {
            uniqueAdvisoryEntries.TryAdd(entry.AdvisoryKey, entry);
        }

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Advisories,
            40,
            0,
            uniqueAdvisoryEntries.Count,
            $"Checking security advisories for {uniqueAdvisoryEntries.Count} unique package(s)...");

        var advisoryQueries = uniqueAdvisoryEntries.Values
            .Select(entry =>
            {
                var reg = registryByResultId[entry.ResultId];
                return new AdvisoryPackageQuery(
                    PackageKey: entry.AdvisoryKey,
                    Name: entry.Dependency.Name,
                    Ecosystem: entry.Dependency.Ecosystem,
                    CurrentVersion: entry.Dependency.CurrentVersion,
                    LatestVersion: reg.LatestVersion,
                    OsvEcosystemOverride: entry.Dependency.OsvEcosystemOverride);
            })
            .ToList();

        var advisoryResult = await advisoryClient
            .QueryAdvisoriesAsync(advisoryQueries, cancellationToken)
            .ConfigureAwait(false);
        warnings.AddRange(advisoryResult.Warnings);

        var dedupAdvisoriesByKey = new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(
            uniqueAdvisoryEntries.Count,
            StringComparer.Ordinal);
        foreach (var (advisoryKey, entry) in uniqueAdvisoryEntries)
        {
            var queriedAdvisories = advisoryResult.AdvisoriesByPackage.TryGetValue(advisoryKey, out var foundAdvisories)
                ? foundAdvisories
                : [];
            dedupAdvisoriesByKey[advisoryKey] = entry.Dependency.InitialAdvisories is { Count: > 0 }
                ? [.. entry.Dependency.InitialAdvisories, .. queriedAdvisories]
                : queriedAdvisories;
        }

        if (advisoryEnrichmentClient is not null)
        {
            var enrichmentResult = await advisoryEnrichmentClient
                .EnrichAsync(dedupAdvisoriesByKey, advisoryResult.CveIdsByAdvisoryId, cancellationToken)
                .ConfigureAwait(false);
            warnings.AddRange(enrichmentResult.Warnings);

            foreach (var (advisoryKey, enrichedList) in enrichmentResult.AdvisoriesByPackage)
            {
                dedupAdvisoriesByKey[advisoryKey] = enrichedList;
            }
        }

        var advisoriesByResultId = new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(
            scopedDependencies.Count,
            StringComparer.Ordinal);
        foreach (var entry in scopedDependencies)
        {
            advisoriesByResultId[entry.ResultId] = dedupAdvisoriesByKey.TryGetValue(entry.AdvisoryKey, out var found)
                ? found
                : [];
        }

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Advisories,
            55,
            totalDeps,
            totalDeps,
            $"Completed advisory checks ({advisoryResult.TotalCvesFixedByUpgrades} CVE(s) fixed by upgrades).");

        // Stage 4: Changelogs & Health (deduplicated)
        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Changelogs,
            60,
            0,
            totalDeps,
            "Analyzing release notes and breaking changes...");

        var jumpByResultId = new Dictionary<string, SemVerJump>(scopedDependencies.Count, StringComparer.Ordinal);
        var changelogKeyByResultId = new Dictionary<string, string>(scopedDependencies.Count, StringComparer.Ordinal);
        var dedupChangelogBuilders = new Dictionary<string, ChangelogQuery>(StringComparer.Ordinal);

        foreach (var entry in scopedDependencies)
        {
            var reg = registryByResultId[entry.ResultId];
            var jump = scoringEngine.ComputeSemVerJump(entry.Dependency.CurrentVersion, reg.LatestVersion);
            jumpByResultId[entry.ResultId] = jump;

            var changelogKey = $"{entry.PackageVersionKey}->{reg.LatestVersion}";
            changelogKeyByResultId[entry.ResultId] = changelogKey;

            if (dedupChangelogBuilders.TryGetValue(changelogKey, out var existing))
            {
                if (!existing.IsDirect && entry.Dependency.IsDirect)
                {
                    dedupChangelogBuilders[changelogKey] = existing with { IsDirect = true };
                }
            }
            else
            {
                dedupChangelogBuilders[changelogKey] = new ChangelogQuery(
                    PackageKey: changelogKey,
                    Name: entry.Dependency.Name,
                    Ecosystem: entry.Dependency.Ecosystem,
                    CurrentVersion: entry.Dependency.CurrentVersion,
                    LatestVersion: reg.LatestVersion,
                    SemVerJump: jump,
                    IsDirect: entry.Dependency.IsDirect,
                    RepositoryUrl: reg.RepositoryUrl);
            }
        }

        var changelogResult = await changelogAnalyzer
            .AnalyzeAsync(dedupChangelogBuilders.Values.ToList(), cancellationToken)
            .ConfigureAwait(false);
        warnings.AddRange(changelogResult.Warnings);

        var healthByKey = new Dictionary<string, PackageHealth>(StringComparer.Ordinal);
        if (healthAnalyzer is not null)
        {
            var dedupHealthQueries = new Dictionary<string, PackageHealthQuery>(StringComparer.Ordinal);
            foreach (var entry in scopedDependencies)
            {
                var reg = registryByResultId[entry.ResultId];
                if (dedupHealthQueries.TryGetValue(entry.HealthKey, out var existing))
                {
                    if (!existing.IsDirect && entry.Dependency.IsDirect)
                    {
                        dedupHealthQueries[entry.HealthKey] = existing with { IsDirect = true };
                    }
                }
                else
                {
                    dedupHealthQueries[entry.HealthKey] = new PackageHealthQuery(
                        PackageKey: entry.HealthKey,
                        Name: entry.Dependency.Name,
                        Ecosystem: entry.Dependency.Ecosystem,
                        IsDirect: entry.Dependency.IsDirect,
                        IsDeprecated: reg.IsDeprecated,
                        DeprecationMessage: reg.DeprecationMessage,
                        AlternatePackage: reg.AlternatePackage,
                        PublishedAtUtc: reg.PublishedAtUtc,
                        RepositoryUrl: reg.RepositoryUrl);
                }
            }

            var healthResult = await healthAnalyzer
                .AnalyzeAsync(dedupHealthQueries.Values.ToList(), cancellationToken)
                .ConfigureAwait(false);
            warnings.AddRange(healthResult.Warnings);

            foreach (var (pkgKey, health) in healthResult.HealthByPackage)
            {
                healthByKey[pkgKey] = health;
            }
        }

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Changelogs,
            72,
            totalDeps,
            totalDeps,
            "Completed changelog analysis.");

        // Stage 5: Optional local repository usage scanning (deduplicated)
        var usageByResultId = new Dictionary<string, IReadOnlyList<UsageLocation>>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(request.RepoPath))
        {
            var eligibleUsageResultIds = new HashSet<string>(StringComparer.Ordinal);
            var dedupUsageTargets = new Dictionary<string, UsageScanTarget>(StringComparer.Ordinal);
            foreach (var entry in scopedDependencies)
            {
                if (!entry.Dependency.IsDirect)
                {
                    continue;
                }

                var jump = jumpByResultId[entry.ResultId];
                var clKey = changelogKeyByResultId[entry.ResultId];
                var breakingChanges = changelogResult.ResultsByPackage.TryGetValue(clKey, out var cl)
                    ? cl.BreakingChanges
                    : [];
                var advisories = advisoriesByResultId.TryGetValue(entry.ResultId, out var foundAdvisories)
                    ? foundAdvisories
                    : [];
                var hasSecurityAdvisories = advisories.Count > 0;

                if (jump != SemVerJump.Major && breakingChanges.Count == 0 && !hasSecurityAdvisories)
                {
                    continue;
                }

                eligibleUsageResultIds.Add(entry.ResultId);

                if (dedupUsageTargets.TryGetValue(entry.HealthKey, out var existingTarget))
                {
                    var mergedJump = existingTarget.SemVerJump == SemVerJump.Major || jump == SemVerJump.Major
                        ? SemVerJump.Major
                        : existingTarget.SemVerJump;
                    IReadOnlyList<BreakingChangeItem> mergedBreakingChanges =
                        existingTarget.BreakingChanges.Count == 0
                            ? breakingChanges
                            : breakingChanges.Count == 0
                                ? existingTarget.BreakingChanges
                                : existingTarget.BreakingChanges.Concat(breakingChanges).ToList();

                    dedupUsageTargets[entry.HealthKey] = existingTarget with
                    {
                        SemVerJump = mergedJump,
                        BreakingChanges = mergedBreakingChanges,
                        HasSecurityAdvisories = existingTarget.HasSecurityAdvisories || hasSecurityAdvisories
                    };
                }
                else
                {
                    dedupUsageTargets[entry.HealthKey] = new UsageScanTarget(
                        PackageKey: entry.HealthKey,
                        Name: entry.Dependency.Name,
                        Ecosystem: entry.Dependency.Ecosystem,
                        IsDirect: true,
                        SemVerJump: jump,
                        BreakingChanges: breakingChanges,
                        HasSecurityAdvisories: hasSecurityAdvisories);
                }
            }

            var usageTargets = dedupUsageTargets.Values.ToList();
            var usageScanner = services.GetService<IUsageScanner>();
            if (usageScanner is null)
            {
                warnings.Add(new AnalysisWarning(
                    Code: WarningCode.UsageScanSkipped,
                    Stage: AnalysisStage.Usage,
                    Message: "Local repository usage scanning was skipped because no usage scanner is registered."));

                EmitProgress(
                    request.AnalysisId,
                    AnalysisStage.Usage,
                    82,
                    0,
                    usageTargets.Count,
                    "Usage scan skipped because no usage scanner is registered.");
            }
            else if (usageTargets.Count == 0)
            {
                EmitProgress(
                    request.AnalysisId,
                    AnalysisStage.Usage,
                    82,
                    0,
                    0,
                    "No direct major, breaking, or vulnerable packages required usage scanning.");
            }
            else
            {
                EmitProgress(
                    request.AnalysisId,
                    AnalysisStage.Usage,
                    76,
                    0,
                    usageTargets.Count,
                    $"Scanning local repository usage for {usageTargets.Count} unique package(s)...");

                var usageResult = await usageScanner
                    .ScanAsync(request.RepoPath, usageTargets, cancellationToken)
                    .ConfigureAwait(false);
                warnings.AddRange(usageResult.Warnings);

                foreach (var entry in scopedDependencies)
                {
                    if (!entry.Dependency.IsDirect ||
                        !eligibleUsageResultIds.Contains(entry.ResultId) ||
                        !usageResult.LocationsByPackage.TryGetValue(entry.HealthKey, out var allLocations) ||
                        allLocations.Count == 0)
                    {
                        continue;
                    }

                    usageByResultId[entry.ResultId] = ScopeUsageLocationsForProject(
                        allLocations,
                        entry.Context.PrimaryManifestFile,
                        isMultiProject);
                }

                EmitProgress(
                    request.AnalysisId,
                    AnalysisStage.Usage,
                    82,
                    usageTargets.Count,
                    usageTargets.Count,
                    $"Completed local repository usage scan for {usageTargets.Count} unique package(s).");
            }
        }

        // Stage 6: Deterministic risk scoring
        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Scoring,
            88,
            0,
            totalDeps,
            $"Scoring upgrade risk for {totalDeps} package(s)...");

        var packageResults = new List<PackageAnalysisResult>(totalDeps);
        foreach (var entry in scopedDependencies)
        {
            var dep = entry.Dependency;
            var reg = registryByResultId[entry.ResultId];
            var advisories = advisoriesByResultId.TryGetValue(entry.ResultId, out var foundAdvisories)
                ? foundAdvisories
                : [];
            var clKey = changelogKeyByResultId[entry.ResultId];
            var changelog = changelogResult.ResultsByPackage.TryGetValue(clKey, out var foundChangelog)
                ? foundChangelog
                : null;
            var breakingChanges = changelog?.BreakingChanges ?? [];
            var usageLocations = usageByResultId.TryGetValue(entry.ResultId, out var foundUsage)
                ? foundUsage
                : [];

            var targetRuntime = entry.Context.Parsed.TargetRuntime;
            var isRuntimeIncompatible = !string.IsNullOrWhiteSpace(targetRuntime) && !reg.LookupFailed
                ? !reg.IsRuntimeCompatible
                : (bool?)null;

            var latestCompatible = reg.LatestCompatibleVersion ?? reg.LatestVersion;

            var scoringResult = scoringEngine.Score(new RiskScoringInput(
                PackageName: dep.Name,
                CurrentVersion: dep.CurrentVersion,
                LatestVersion: reg.LatestVersion,
                LatestCompatibleVersion: latestCompatible,
                IsDirect: dep.IsDirect,
                Scope: dep.Scope,
                TargetRuntime: targetRuntime,
                SecurityAdvisories: advisories,
                BreakingChanges: breakingChanges,
                UsageLocations: usageLocations,
                IsRuntimeIncompatible: isRuntimeIncompatible));

            packageResults.Add(new PackageAnalysisResult(
                Id: entry.ResultId,
                Name: dep.Name,
                Ecosystem: dep.Ecosystem,
                CurrentVersion: dep.CurrentVersion,
                LatestVersion: reg.LatestVersion,
                LatestCompatibleVersion: latestCompatible,
                SemVerJump: scoringResult.SemVerJump,
                IsDirect: dep.IsDirect,
                Scope: dep.Scope,
                DependencyChain: dep.DependencyChain,
                RiskLevel: scoringResult.RiskLevel,
                RiskScore: scoringResult.RiskScore,
                RiskFactors: scoringResult.RiskFactors,
                SecurityAdvisories: advisories,
                BreakingChanges: breakingChanges,
                UsageLocations: usageLocations,
                RepositoryUrl: reg.RepositoryUrl,
                ReleaseNotesUrl: changelog?.ReleaseNotesUrl ?? reg.ReleaseNotesUrl,
                Health: healthByKey.GetValueOrDefault(entry.HealthKey),
                ProjectName: isMultiProject ? entry.Context.ProjectName : null,
                ManifestId: isMultiProject ? entry.Context.ManifestId : null,
                ManifestFile: isMultiProject ? entry.Context.PrimaryManifestFile : null,
                DependencyChains: dep.DependencyChains,
                TotalDependencyChainCount: dep.TotalDependencyChainCount));
        }

        packageResults = DependencyGraphAnalyzer.AttachParentRecommendations(packageResults, registryByResultId);

        var sortedPackages = packageResults
            .OrderByDescending(p => p.RiskScore)
            .ThenByDescending(p => p.IsDirect)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.CurrentVersion, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ProjectName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var summary = BuildSummary(sortedPackages, advisoryResult.TotalCvesFixedByUpgrades);

        IReadOnlyList<ProjectAnalysisSummary>? projectSummaries = null;
        if (isMultiProject)
        {
            projectSummaries = parsedContexts
                .Select(ctx =>
                {
                    var projectPackages = sortedPackages
                        .Where(p => string.Equals(p.ManifestId, ctx.ManifestId, StringComparison.Ordinal))
                        .ToList();
                    var projectCvesFixed = CountCvesFixedByUpgrades(projectPackages);
                    return new ProjectAnalysisSummary(
                        ManifestId: ctx.ManifestId,
                        ProjectName: ctx.ProjectName,
                        Ecosystem: ctx.Parsed.Ecosystem,
                        PrimaryManifestFile: ctx.PrimaryManifestFile,
                        TargetRuntime: ctx.Parsed.TargetRuntime,
                        Summary: BuildSummary(projectPackages, projectCvesFixed));
                })
                .ToList();
        }

        var response = new AnalysisResponse(
            AnalysisId: request.AnalysisId,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: primaryEcosystem,
            ProjectName: responseProjectName,
            TargetRuntime: responseTargetRuntime,
            Summary: summary,
            Packages: sortedPackages,
            Warnings: warnings,
            RepoPath: request.RepoPath,
            PrimaryManifestFile: responsePrimaryManifestFile,
            Projects: projectSummaries);

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Scoring,
            95,
            totalDeps,
            totalDeps,
            "Completed risk scoring.");

        // Stage 7: Completed (atomically stores final result and closes SSE channels)
        _jobStore.Complete(request.AnalysisId, response);
    }

    private void EmitProgress(
        string analysisId,
        AnalysisStage stage,
        int percent,
        int completedItems,
        int totalItems,
        string message)
    {
        _jobStore.PublishProgress(new AnalysisProgressEvent(
            AnalysisId: analysisId,
            Stage: stage,
            Percent: percent,
            CompletedItems: completedItems,
            TotalItems: totalItems,
            Message: message,
            TimestampUtc: DateTimeOffset.UtcNow));
    }

    private static IManifestParser SelectParser(
        IReadOnlyList<IManifestParser> parsers,
        IReadOnlyCollection<ManifestFileInput> files,
        Ecosystem? expectedEcosystem)
    {
        if (expectedEcosystem.HasValue)
        {
            var matched = parsers.FirstOrDefault(p =>
                p.Ecosystem == expectedEcosystem.Value && p.CanParse(files));
            if (matched is not null)
            {
                return matched;
            }
        }

        var fallback = parsers.FirstOrDefault(p => p.CanParse(files));
        return fallback ?? throw new InvalidOperationException(
            "No manifest parser can handle the provided manifest files.");
    }

    private static List<string> BuildRequestedManifestIds(AnalysisJobRequest request)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(request.ManifestId) && seen.Add(request.ManifestId.Trim()))
        {
            ids.Add(request.ManifestId.Trim());
        }

        if (request.ManifestIds is { Count: > 0 })
        {
            foreach (var raw in request.ManifestIds)
            {
                var trimmed = raw?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed))
                {
                    ids.Add(trimmed);
                }
            }
        }

        return ids;
    }

    private static string BuildPackageKey(Ecosystem ecosystem, string name) =>
        $"{ecosystem.ToString().ToLowerInvariant()}:{name.Trim().ToLowerInvariant()}";

    private static string BuildPackageVersionKey(Ecosystem ecosystem, string name, string version) =>
        $"{BuildPackageKey(ecosystem, name)}@{version.Trim()}";

    private static string BuildRegistryKey(string packageVersionKey, string? targetRuntime) =>
        string.IsNullOrWhiteSpace(targetRuntime)
            ? packageVersionKey
            : $"{packageVersionKey}|rt:{targetRuntime.Trim().ToLowerInvariant()}";

    private static string BuildAdvisoryKey(string packageVersionKey, string? osvEcosystemOverride) =>
        string.IsNullOrWhiteSpace(osvEcosystemOverride)
            ? packageVersionKey
            : $"{packageVersionKey}|osv:{osvEcosystemOverride.Trim().ToLowerInvariant()}";

    private static string ResolveResponseProjectName(
        IReadOnlyList<ParsedManifestContext> contexts,
        string? workspaceName,
        string? repoPath)
    {
        if (contexts.Count == 1)
        {
            return contexts[0].Parsed.ProjectName;
        }

        if (!string.IsNullOrWhiteSpace(workspaceName))
        {
            return workspaceName;
        }

        if (!string.IsNullOrWhiteSpace(repoPath))
        {
            var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(repoPath));
            if (!string.IsNullOrWhiteSpace(folderName))
            {
                return $"{folderName} ({contexts.Count} projects)";
            }
        }

        return $"Workspace ({contexts.Count} projects)";
    }

    private static string? ResolveResponseTargetRuntime(IReadOnlyList<ParsedManifestContext> contexts)
    {
        if (contexts.Count == 1)
        {
            return contexts[0].Parsed.TargetRuntime;
        }

        var distinctRuntimes = contexts
            .Select(c => c.Parsed.TargetRuntime)
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return distinctRuntimes.Count == 1 ? distinctRuntimes[0] : null;
    }

    private static IReadOnlyList<UsageLocation> ScopeUsageLocationsForProject(
        IReadOnlyList<UsageLocation> allLocations,
        string primaryManifestFile,
        bool isMultiProject)
    {
        if (!isMultiProject || string.IsNullOrWhiteSpace(primaryManifestFile))
        {
            return allLocations;
        }

        var normalized = primaryManifestFile.Replace('\\', '/');
        var lastSlash = normalized.LastIndexOf('/');
        if (lastSlash <= 0)
        {
            return allLocations;
        }

        var projectDirPrefix = normalized[..(lastSlash + 1)];
        return allLocations
            .Where(loc => loc.FilePath.Replace('\\', '/').StartsWith(projectDirPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static AnalysisSummary BuildSummary(
        IReadOnlyList<PackageAnalysisResult> packages,
        int totalCvesFixedByUpgrades)
    {
        var riskCounts = new Dictionary<RiskLevel, int>
        {
            [RiskLevel.Critical] = 0,
            [RiskLevel.High] = 0,
            [RiskLevel.Medium] = 0,
            [RiskLevel.Low] = 0
        };

        var upgradeableCount = 0;
        foreach (var pkg in packages)
        {
            riskCounts[pkg.RiskLevel]++;
            if (pkg.SemVerJump != SemVerJump.None)
            {
                upgradeableCount++;
            }
        }

        return new AnalysisSummary(
            TotalPackages: packages.Count,
            UpgradeablePackages: upgradeableCount,
            RiskCounts: riskCounts,
            TotalCvesFixedByUpgrades: totalCvesFixedByUpgrades);
    }

    private static int CountCvesFixedByUpgrades(IReadOnlyList<PackageAnalysisResult> packages)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in packages)
        {
            if (pkg.SemVerJump == SemVerJump.None)
            {
                continue;
            }

            foreach (var advisory in pkg.SecurityAdvisories)
            {
                if (!string.IsNullOrWhiteSpace(advisory.FixedInVersion))
                {
                    ids.Add(advisory.Id);
                }
            }
        }

        return ids.Count;
    }

    private sealed record ParsedManifestContext(
        string ManifestId,
        string ProjectName,
        string PrimaryManifestFile,
        ParsedManifest Parsed);

    private sealed record ScopedDependency(
        string ResultId,
        string PackageVersionKey,
        string RegistryKey,
        string AdvisoryKey,
        string HealthKey,
        ParsedManifestContext Context,
        ParsedDependency Dependency);
}
