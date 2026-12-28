using System.Threading.Channels;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Advisories;
using DepAnalyzer.Api.Services.Changelogs;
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
    IReadOnlyList<AnalysisWarning>? InitialWarnings = null);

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
        var filesToParse = request.Files;
        var expectedEcosystem = request.ExpectedEcosystem;
        string? primaryManifestFile = null;

        EmitProgress(request.AnalysisId, AnalysisStage.Parsing, 10, 0, filesToParse.Count, "Parsing manifest files...");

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

        var dependencies = parsedManifest.Dependencies;
        var totalDeps = dependencies.Count;

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Parsing,
            15,
            totalDeps,
            totalDeps,
            $"Parsed {totalDeps} package(s) from {parsedManifest.ProjectName}.");

        // Stage 2: Registries
        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Registries,
            20,
            0,
            totalDeps,
            $"Looking up {totalDeps} package(s) in {parsedManifest.Ecosystem} registry...");

        var registryClient = registryClients.FirstOrDefault(c => c.Ecosystem == parsedManifest.Ecosystem)
            ?? throw new InvalidOperationException(
                $"No registry client is registered for ecosystem '{parsedManifest.Ecosystem}'.");

        var registryQueries = dependencies
            .Where(dep => dep.Ecosystem != Ecosystem.Docker || dep.IsDirect)
            .Select(dep => new RegistryLookupQuery(
                PackageKey: dep.Id,
                Name: dep.Name,
                Ecosystem: dep.Ecosystem,
                CurrentVersion: dep.CurrentVersion,
                TargetRuntime: parsedManifest.TargetRuntime))
            .ToList();

        var registryBatch = await registryClient
            .LookupAsync(registryQueries, cancellationToken)
            .ConfigureAwait(false);
        warnings.AddRange(registryBatch.Warnings);

        var registryByKey = new Dictionary<string, RegistryLookupResult>(StringComparer.Ordinal);
        foreach (var dep in dependencies)
        {
            if (registryBatch.Results.TryGetValue(dep.Id, out var lookup))
            {
                registryByKey[dep.Id] = lookup;
            }
            else
            {
                registryByKey[dep.Id] = new RegistryLookupResult(
                    PackageKey: dep.Id,
                    Name: dep.Name,
                    Ecosystem: dep.Ecosystem,
                    CurrentVersion: dep.CurrentVersion,
                    LatestVersion: dep.CurrentVersion,
                    LatestCompatibleVersion: dep.CurrentVersion,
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
            $"Completed registry lookups for {totalDeps} package(s).");

        // Stage 3: Advisories
        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Advisories,
            40,
            0,
            totalDeps,
            $"Checking security advisories for {totalDeps} package(s)...");

        var advisoryQueries = dependencies
            .Select(dep =>
            {
                var reg = registryByKey[dep.Id];
                return new AdvisoryPackageQuery(
                    PackageKey: dep.Id,
                    Name: dep.Name,
                    Ecosystem: dep.Ecosystem,
                    CurrentVersion: dep.CurrentVersion,
                    LatestVersion: reg.LatestVersion,
                    OsvEcosystemOverride: dep.OsvEcosystemOverride);
            })
            .ToList();

        var advisoryResult = await advisoryClient
            .QueryAdvisoriesAsync(advisoryQueries, cancellationToken)
            .ConfigureAwait(false);
        warnings.AddRange(advisoryResult.Warnings);

        var advisoriesByPackage = new Dictionary<string, IReadOnlyList<SecurityAdvisory>>(
            dependencies.Count,
            StringComparer.Ordinal);
        foreach (var dep in dependencies)
        {
            var queriedAdvisories = advisoryResult.AdvisoriesByPackage.TryGetValue(dep.Id, out var foundAdvisories)
                ? foundAdvisories
                : [];
            advisoriesByPackage[dep.Id] = dep.InitialAdvisories is { Count: > 0 }
                ? [.. dep.InitialAdvisories, .. queriedAdvisories]
                : queriedAdvisories;
        }

        if (advisoryEnrichmentClient is not null)
        {
            var enrichmentResult = await advisoryEnrichmentClient
                .EnrichAsync(advisoriesByPackage, advisoryResult.CveIdsByAdvisoryId, cancellationToken)
                .ConfigureAwait(false);
            warnings.AddRange(enrichmentResult.Warnings);

            foreach (var (pkgKey, enrichedList) in enrichmentResult.AdvisoriesByPackage)
            {
                advisoriesByPackage[pkgKey] = enrichedList;
            }
        }

        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Advisories,
            55,
            totalDeps,
            totalDeps,
            $"Completed advisory checks ({advisoryResult.TotalCvesFixedByUpgrades} CVE(s) fixed by upgrades).");

        // Stage 4: Changelogs
        EmitProgress(
            request.AnalysisId,
            AnalysisStage.Changelogs,
            60,
            0,
            totalDeps,
            "Analyzing release notes and breaking changes...");

        var jumpByKey = new Dictionary<string, SemVerJump>(StringComparer.Ordinal);
        var changelogQueries = new List<ChangelogQuery>(totalDeps);
        foreach (var dep in dependencies)
        {
            var reg = registryByKey[dep.Id];
            var jump = scoringEngine.ComputeSemVerJump(dep.CurrentVersion, reg.LatestVersion);
            jumpByKey[dep.Id] = jump;

            changelogQueries.Add(new ChangelogQuery(
                PackageKey: dep.Id,
                Name: dep.Name,
                Ecosystem: dep.Ecosystem,
                CurrentVersion: dep.CurrentVersion,
                LatestVersion: reg.LatestVersion,
                SemVerJump: jump,
                IsDirect: dep.IsDirect,
                RepositoryUrl: reg.RepositoryUrl));
        }

        var changelogResult = await changelogAnalyzer
            .AnalyzeAsync(changelogQueries, cancellationToken)
            .ConfigureAwait(false);
        warnings.AddRange(changelogResult.Warnings);

        var healthByKey = new Dictionary<string, PackageHealth>(StringComparer.Ordinal);
        if (healthAnalyzer is not null)
        {
            var healthQueries = dependencies
                .Select(dep =>
                {
                    var reg = registryByKey[dep.Id];
                    return new PackageHealthQuery(
                        PackageKey: dep.Id,
                        Name: dep.Name,
                        Ecosystem: dep.Ecosystem,
                        IsDirect: dep.IsDirect,
                        IsDeprecated: reg.IsDeprecated,
                        DeprecationMessage: reg.DeprecationMessage,
                        AlternatePackage: reg.AlternatePackage,
                        PublishedAtUtc: reg.PublishedAtUtc,
                        RepositoryUrl: reg.RepositoryUrl);
                })
                .ToList();

            var healthResult = await healthAnalyzer
                .AnalyzeAsync(healthQueries, cancellationToken)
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

        // Stage 5: Optional local repository usage scanning
        var usageByKey = new Dictionary<string, IReadOnlyList<UsageLocation>>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(request.RepoPath))
        {
            var usageTargets = dependencies
                .Where(dep =>
                {
                    if (!dep.IsDirect)
                    {
                        return false;
                    }

                    var jump = jumpByKey[dep.Id];
                    var hasBreaking = changelogResult.ResultsByPackage.TryGetValue(dep.Id, out var cl) &&
                                      cl.BreakingChanges.Count > 0;
                    return jump == SemVerJump.Major || hasBreaking;
                })
                .Select(dep =>
                {
                    var breakingChanges = changelogResult.ResultsByPackage.TryGetValue(dep.Id, out var cl)
                        ? cl.BreakingChanges
                        : [];

                    return new UsageScanTarget(
                        PackageKey: dep.Id,
                        Name: dep.Name,
                        Ecosystem: dep.Ecosystem,
                        IsDirect: dep.IsDirect,
                        SemVerJump: jumpByKey[dep.Id],
                        BreakingChanges: breakingChanges);
                })
                .ToList();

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
                    "No direct major or breaking packages required usage scanning.");
            }
            else
            {
                EmitProgress(
                    request.AnalysisId,
                    AnalysisStage.Usage,
                    76,
                    0,
                    usageTargets.Count,
                    $"Scanning local repository usage for {usageTargets.Count} package(s)...");

                var usageResult = await usageScanner
                    .ScanAsync(request.RepoPath, usageTargets, cancellationToken)
                    .ConfigureAwait(false);
                warnings.AddRange(usageResult.Warnings);

                foreach (var (pkgKey, locations) in usageResult.LocationsByPackage)
                {
                    usageByKey[pkgKey] = locations;
                }

                EmitProgress(
                    request.AnalysisId,
                    AnalysisStage.Usage,
                    82,
                    usageTargets.Count,
                    usageTargets.Count,
                    $"Completed local repository usage scan for {usageTargets.Count} package(s).");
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
        foreach (var dep in dependencies)
        {
            var reg = registryByKey[dep.Id];
            var advisories = advisoriesByPackage.TryGetValue(dep.Id, out var foundAdvisories)
                ? foundAdvisories
                : [];
            var changelog = changelogResult.ResultsByPackage.TryGetValue(dep.Id, out var foundChangelog)
                ? foundChangelog
                : null;
            var breakingChanges = changelog?.BreakingChanges ?? [];
            var usageLocations = usageByKey.TryGetValue(dep.Id, out var foundUsage)
                ? foundUsage
                : [];

            var isRuntimeIncompatible = !string.IsNullOrWhiteSpace(parsedManifest.TargetRuntime) && !reg.LookupFailed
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
                TargetRuntime: parsedManifest.TargetRuntime,
                SecurityAdvisories: advisories,
                BreakingChanges: breakingChanges,
                UsageLocations: usageLocations,
                IsRuntimeIncompatible: isRuntimeIncompatible));

            packageResults.Add(new PackageAnalysisResult(
                Id: dep.Id,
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
                Health: healthByKey.GetValueOrDefault(dep.Id)));
        }

        var sortedPackages = packageResults
            .OrderByDescending(p => p.RiskScore)
            .ThenByDescending(p => p.IsDirect)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.CurrentVersion, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var riskCounts = new Dictionary<RiskLevel, int>
        {
            [RiskLevel.Critical] = 0,
            [RiskLevel.High] = 0,
            [RiskLevel.Medium] = 0,
            [RiskLevel.Low] = 0
        };

        var upgradeableCount = 0;
        foreach (var pkg in sortedPackages)
        {
            riskCounts[pkg.RiskLevel]++;
            if (pkg.SemVerJump != SemVerJump.None)
            {
                upgradeableCount++;
            }
        }

        var summary = new AnalysisSummary(
            TotalPackages: sortedPackages.Count,
            UpgradeablePackages: upgradeableCount,
            RiskCounts: riskCounts,
            TotalCvesFixedByUpgrades: advisoryResult.TotalCvesFixedByUpgrades);

        var response = new AnalysisResponse(
            AnalysisId: request.AnalysisId,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Ecosystem: parsedManifest.Ecosystem,
            ProjectName: parsedManifest.ProjectName,
            TargetRuntime: parsedManifest.TargetRuntime,
            Summary: summary,
            Packages: sortedPackages,
            Warnings: warnings,
            RepoPath: request.RepoPath,
            PrimaryManifestFile: primaryManifestFile);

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
}
