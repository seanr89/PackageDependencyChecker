using System.Text;
using System.Text.Json;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Git;
using DepAnalyzer.Api.Services.Jobs;
using DepAnalyzer.Api.Services.Parsers;
using DepAnalyzer.Api.Services.Updates;

namespace DepAnalyzer.Api.Endpoints;

public static class AnalysisEndpoints
{
    private static readonly JsonSerializerOptions SseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null
    };

    private static readonly HashSet<string> SupportedNpmFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json",
        "package.json"
    };

    private static readonly HashSet<string> SupportedNuGetCompanionFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Directory.Packages.props",
        "packages.lock.json"
    };

    public static IEndpointRouteBuilder MapAnalysisEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/analyze/upload", HandleUploadAsync)
            .DisableAntiforgery();

        app.MapGet("/api/analysis/{id}/events", HandleEventsAsync);

        app.MapGet("/api/analysis/{id}", HandleGetResult);

        app.MapPost("/api/analysis/{id}/update", HandleUpdatePackagesAsync);

        app.MapPost("/api/analysis/{id}/update/preview", HandlePreviewUpdatesAsync);

        app.MapPost("/api/analysis/{id}/update/verify", HandleVerifyUpdatesAsync);

        app.MapPost("/api/analysis/{id}/update/rollback", HandleRollbackUpdateAsync);

        app.MapGet("/api/analysis/{id}/git/status", HandleGetGitStatusAsync);

        app.MapPost("/api/analysis/{id}/git/quick-wins-branch", HandleCreateQuickWinsBranchAsync);

        return app;
    }

    private static async Task<IResult> HandleUploadAsync(
        HttpRequest request,
        IAnalysisJobStore jobStore,
        AnalysisJobRunner jobRunner,
        CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid content type",
                detail: "Expected a multipart/form-data request.");
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Malformed multipart form",
                detail: $"Could not read uploaded form data: {ex.Message}");
        }

        var rawRepoPath = form.TryGetValue("repoPath", out var repoPathValues)
            ? repoPathValues.ToString().Trim()
            : null;
        var rawManifestId = form.TryGetValue("manifestId", out var manifestIdValues)
            ? manifestIdValues.ToString().Trim()
            : null;
        var rawWorkspaceId = form.TryGetValue("workspaceId", out var workspaceIdValues)
            ? workspaceIdValues.ToString().Trim()
            : null;
        var scanAll = form.TryGetValue("scanAll", out var scanAllValues) &&
                      bool.TryParse(scanAllValues.ToString().Trim(), out var parsedScanAll) &&
                      parsedScanAll;

        var manifestIds = new List<string>();
        var seenManifestIds = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(rawManifestId) && seenManifestIds.Add(rawManifestId))
        {
            manifestIds.Add(rawManifestId);
        }

        if (form.TryGetValue("manifestIds", out var manifestIdsValues))
        {
            foreach (var rawEntry in manifestIdsValues)
            {
                if (string.IsNullOrWhiteSpace(rawEntry))
                {
                    continue;
                }

                foreach (var part in rawEntry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!string.IsNullOrWhiteSpace(part) && seenManifestIds.Add(part))
                    {
                        manifestIds.Add(part);
                    }
                }
            }
        }

        string? canonicalRepoPath = null;
        if (!string.IsNullOrWhiteSpace(rawRepoPath))
        {
            if (!TryCanonicalizeDirectory(rawRepoPath, out canonicalRepoPath, out var pathError))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid repoPath",
                    detail: pathError);
            }
        }

        var manifestId = manifestIds.Count == 1 ? manifestIds[0] : null;
        var workspaceId = string.IsNullOrWhiteSpace(rawWorkspaceId) ? null : rawWorkspaceId;
        var isRepoSelectionMode = manifestIds.Count > 0 || workspaceId is not null || scanAll;
        var uploadedFiles = form.Files;

        if (isRepoSelectionMode)
        {
            if (canonicalRepoPath is null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Missing repoPath",
                    detail: "repoPath is required when manifestId, manifestIds, workspaceId, or scanAll is specified.");
            }

            if (uploadedFiles.Count > 0)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Ambiguous manifest input",
                    detail: "Provide either uploaded manifest files or repoPath with manifest/workspace selection, not both.");
            }

            return await EnqueueJobAsync(
                jobStore,
                jobRunner,
                expectedEcosystem: null,
                files: [],
                repoPath: canonicalRepoPath,
                manifestId: manifestId,
                manifestIds: manifestIds.Count > 0 ? manifestIds : null,
                workspaceId: workspaceId,
                scanAll: scanAll,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (uploadedFiles.Count == 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Missing manifest files",
                detail: "Upload at least one supported manifest file or provide repoPath and manifestId.");
        }

        var npmFiles = new List<IFormFile>();
        var nugetFiles = new List<IFormFile>();
        var dockerFiles = new List<IFormFile>();
        var csprojCount = 0;

        foreach (var file in uploadedFiles)
        {
            var safeFileName = Path.GetFileName(file.FileName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(safeFileName))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid manifest file",
                    detail: "Uploaded file is missing a valid file name.");
            }

            if (SupportedNpmFileNames.Contains(safeFileName))
            {
                npmFiles.Add(file);
            }
            else if (safeFileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                nugetFiles.Add(file);
                csprojCount++;
            }
            else if (SupportedNuGetCompanionFileNames.Contains(safeFileName))
            {
                nugetFiles.Add(file);
            }
            else if (DockerfileFileHelper.IsDockerfileName(safeFileName))
            {
                dockerFiles.Add(file);
            }
            else
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Unsupported manifest file",
                    detail: $"File '{safeFileName}' is not a supported manifest. Upload package-lock.json/package.json (npm), .csproj/Directory.Packages.props/packages.lock.json (NuGet), or a Dockerfile.");
            }
        }

        var ecosystemCount = (npmFiles.Count > 0 ? 1 : 0)
                             + (nugetFiles.Count > 0 ? 1 : 0)
                             + (dockerFiles.Count > 0 ? 1 : 0);
        if (ecosystemCount > 1)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Mixed ecosystems",
                detail: "Mixed npm, NuGet, and Docker manifests are not supported in a single analysis. Upload files for one ecosystem at a time.");
        }

        Ecosystem expectedEcosystem;
        List<IFormFile> selectedFiles;

        if (npmFiles.Count > 0)
        {
            expectedEcosystem = Ecosystem.Npm;
            selectedFiles = npmFiles;
        }
        else if (dockerFiles.Count > 0)
        {
            if (dockerFiles.Count > 1)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Multiple Dockerfiles",
                    detail: "Only a single Dockerfile is supported per analysis.");
            }

            expectedEcosystem = Ecosystem.Docker;
            selectedFiles = dockerFiles;
        }
        else
        {
            if (csprojCount == 0)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Missing .csproj file",
                    detail: "NuGet analysis requires a .csproj file.");
            }

            if (csprojCount > 1)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Multiple .csproj files",
                    detail: "Only a single .csproj file is supported per analysis.");
            }

            expectedEcosystem = Ecosystem.NuGet;
            selectedFiles = nugetFiles;
        }

        var manifestInputs = new List<ManifestFileInput>(selectedFiles.Count);
        foreach (var file in selectedFiles)
        {
            var safeFileName = Path.GetFileName(file.FileName.Trim());
            using var stream = file.OpenReadStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var content = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            manifestInputs.Add(new ManifestFileInput(safeFileName, content));
        }

        return await EnqueueJobAsync(
            jobStore,
            jobRunner,
            expectedEcosystem,
            manifestInputs,
            canonicalRepoPath,
            manifestId: null,
            manifestIds: null,
            workspaceId: null,
            scanAll: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> EnqueueJobAsync(
        IAnalysisJobStore jobStore,
        AnalysisJobRunner jobRunner,
        Ecosystem? expectedEcosystem,
        IReadOnlyList<ManifestFileInput> files,
        string? repoPath,
        string? manifestId,
        IReadOnlyList<string>? manifestIds,
        string? workspaceId,
        bool scanAll,
        CancellationToken cancellationToken)
    {
        var analysisId = Guid.NewGuid().ToString("N");
        var eventsUrl = $"/api/analysis/{analysisId}/events";
        var resultUrl = $"/api/analysis/{analysisId}";

        jobStore.CreateJob(analysisId);

        var jobRequest = new AnalysisJobRequest(
            AnalysisId: analysisId,
            ExpectedEcosystem: expectedEcosystem,
            Files: files,
            RepoPath: repoPath,
            ManifestId: manifestId,
            InitialWarnings: null,
            ManifestIds: manifestIds,
            WorkspaceId: workspaceId,
            ScanAll: scanAll);

        await jobRunner.EnqueueAsync(jobRequest, cancellationToken).ConfigureAwait(false);

        var accepted = new AnalysisJobAccepted(
            AnalysisId: analysisId,
            Status: AnalysisStage.Queued,
            EventsUrl: eventsUrl,
            ResultUrl: resultUrl);

        return Results.Accepted(resultUrl, accepted);
    }

    private static async Task HandleEventsAsync(
        string id,
        HttpResponse response,
        IAnalysisJobStore jobStore,
        CancellationToken cancellationToken)
    {
        var eventStream = jobStore.Subscribe(id, cancellationToken);
        if (eventStream is null)
        {
            var problem = Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{id}'.");
            await problem.ExecuteAsync(response.HttpContext).ConfigureAwait(false);
            return;
        }

        response.Headers.ContentType = "text/event-stream; charset=utf-8";
        response.Headers.CacheControl = "no-cache";
        response.Headers.Connection = "keep-alive";
        response.Headers["X-Accel-Buffering"] = "no";

        try
        {
            await foreach (var progressEvent in eventStream.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                var json = JsonSerializer.Serialize(progressEvent, SseJsonOptions);
                await response.WriteAsync($"event: progress\ndata: {json}\n\n", cancellationToken).ConfigureAwait(false);
                await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected from the SSE stream.
        }
    }

    private static IResult HandleGetResult(
        string id,
        IAnalysisJobStore jobStore)
    {
        if (!jobStore.TryGetSnapshot(id, out var snapshot))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{id}'.");
        }

        if (snapshot.Status == AnalysisStage.Completed && snapshot.Result is not null)
        {
            return Results.Ok(snapshot.Result);
        }

        if (snapshot.Status == AnalysisStage.Failed)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "Analysis failed",
                detail: snapshot.ErrorMessage ?? "The analysis job failed unexpectedly.");
        }

        return Results.Accepted($"/api/analysis/{id}", snapshot.LatestEvent);
    }

    private static async Task<IResult> HandleUpdatePackagesAsync(
        string id,
        PackageUpdateRequest? request,
        IAnalysisJobStore jobStore,
        IPackageUpdaterService updaterService,
        CancellationToken cancellationToken)
    {
        if (request is null || request.Packages is null || request.Packages.Count == 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid update request",
                detail: "Provide at least one package to update.");
        }

        if (!jobStore.TryGetSnapshot(id, out var snapshot))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{id}'.");
        }

        if (snapshot.Status != AnalysisStage.Completed || snapshot.Result is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Analysis not ready",
                detail: "Packages can only be updated after analysis has completed.");
        }

        try
        {
            var updateResponse = await updaterService
                .UpdatePackagesAsync(snapshot.Result, request, cancellationToken)
                .ConfigureAwait(false);

            jobStore.UpdateResult(id, updateResponse.Analysis);
            return Results.Ok(updateResponse);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Package update failed",
                detail: ex.Message);
        }
    }

    private static async Task<IResult> HandlePreviewUpdatesAsync(
        string id,
        PackageUpdateRequest? request,
        IAnalysisJobStore jobStore,
        IPackageUpdaterService updaterService,
        CancellationToken cancellationToken)
    {
        if (request is null || request.Packages is null || request.Packages.Count == 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid preview request",
                detail: "Provide at least one package to preview updates.");
        }

        if (!jobStore.TryGetSnapshot(id, out var snapshot))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{id}'.");
        }

        if (snapshot.Status != AnalysisStage.Completed || snapshot.Result is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Analysis not ready",
                detail: "Update previews are only available after analysis has completed.");
        }

        try
        {
            var preview = await updaterService
                .PreviewUpdatesAsync(snapshot.Result, request, cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(preview);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Preview failed",
                detail: ex.Message);
        }
    }

    private static async Task<IResult> HandleVerifyUpdatesAsync(
        string id,
        PostUpdateVerifyRequest? request,
        IAnalysisJobStore jobStore,
        IUpdateRollbackStore rollbackStore,
        IPostUpdateVerificationService verificationService,
        CancellationToken cancellationToken)
    {
        if (request?.Verification is null || !request.Verification.HasAnyEnabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid verification request",
                detail: "Enable at least one post-update verification step (syncLockfile, runBuild, or runTests).");
        }

        if (!jobStore.TryGetSnapshot(id, out var snapshot))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{id}'.");
        }

        if (snapshot.Status != AnalysisStage.Completed || snapshot.Result is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Analysis not ready",
                detail: "Post-update verification can only run after analysis has completed.");
        }

        IReadOnlyList<string> modifiedFiles = request.ModifiedFiles ?? [];
        IReadOnlyList<string> updatedPackageIds = [];

        if (!string.IsNullOrWhiteSpace(request.RollbackId) &&
            rollbackStore.TryGet(id, request.RollbackId, out var rollbackSnapshot))
        {
            if (modifiedFiles.Count == 0)
            {
                modifiedFiles = rollbackSnapshot.ModifiedFiles;
            }

            updatedPackageIds = rollbackSnapshot.UpdatedPackageIds;
        }

        if (modifiedFiles.Count == 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "No modified files",
                detail: "Provide a valid rollbackId or modifiedFiles list to run post-update verification.");
        }

        try
        {
            var verifyResponse = await verificationService
                .VerifyAndRefreshAsync(
                    snapshot.Result,
                    modifiedFiles,
                    updatedPackageIds,
                    request.Verification,
                    request.RollbackId,
                    cancellationToken)
                .ConfigureAwait(false);

            jobStore.UpdateResult(id, verifyResponse.Analysis);
            return Results.Ok(verifyResponse);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Post-update verification failed",
                detail: ex.Message);
        }
    }

    private static async Task<IResult> HandleRollbackUpdateAsync(
        string id,
        PackageUpdateRollbackRequest? request,
        IAnalysisJobStore jobStore,
        IPackageUpdaterService updaterService,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RollbackId))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid rollback request",
                detail: "The 'rollbackId' field is required.");
        }

        if (!jobStore.TryGetSnapshot(id, out var snapshot))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{id}'.");
        }

        if (snapshot.Status != AnalysisStage.Completed || snapshot.Result is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Analysis not ready",
                detail: "Rollback is only available after analysis has completed.");
        }

        try
        {
            var rollbackResponse = await updaterService
                .RollbackUpdateAsync(snapshot.Result, request, cancellationToken)
                .ConfigureAwait(false);

            jobStore.UpdateResult(id, rollbackResponse.Analysis);
            return Results.Ok(rollbackResponse);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Rollback snapshot not found",
                detail: ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Rollback failed",
                detail: ex.Message);
        }
    }

    private static async Task<IResult> HandleGetGitStatusAsync(
        string id,
        IAnalysisJobStore jobStore,
        IGitWorkflowService gitWorkflowService,
        CancellationToken cancellationToken)
    {
        if (!jobStore.TryGetSnapshot(id, out var snapshot))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{id}'.");
        }

        if (snapshot.Status != AnalysisStage.Completed || snapshot.Result is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Analysis not ready",
                detail: "Git status can only be checked after analysis has completed.");
        }

        if (string.IsNullOrWhiteSpace(snapshot.Result.RepoPath))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "No local repository linked",
                detail: "Re-run this scan in Mode B with a local repository path to use Git workflows.");
        }

        try
        {
            var status = await gitWorkflowService
                .GetStatusAsync(snapshot.Result.RepoPath, cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(status);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Git status check failed",
                detail: ex.Message);
        }
    }

    private static async Task<IResult> HandleCreateQuickWinsBranchAsync(
        string id,
        CreateQuickWinsBranchRequest? request,
        IAnalysisJobStore jobStore,
        IGitWorkflowService gitWorkflowService,
        CancellationToken cancellationToken)
    {
        if (!jobStore.TryGetSnapshot(id, out var snapshot))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{id}'.");
        }

        if (snapshot.Status != AnalysisStage.Completed || snapshot.Result is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Analysis not ready",
                detail: "Branches can only be created after analysis has completed.");
        }

        try
        {
            var branchResponse = await gitWorkflowService
                .CreateQuickWinsBranchAsync(snapshot.Result, request ?? new CreateQuickWinsBranchRequest(), cancellationToken)
                .ConfigureAwait(false);

            jobStore.UpdateResult(id, branchResponse.Analysis);
            return Results.Ok(branchResponse);
        }
        catch (GitDirtyWorkingTreeException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Working tree has uncommitted changes",
                detail: ex.Message,
                extensions: new Dictionary<string, object?> { ["dirtyFiles"] = ex.DirtyFiles });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Branch creation failed",
                detail: ex.Message);
        }
    }

    private static bool TryCanonicalizeDirectory(
        string rawRepoPath,
        out string? canonicalPath,
        out string? error)
    {
        canonicalPath = null;
        error = null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawRepoPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Repository path is invalid: {ex.Message}";
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            error = $"Repository directory does not exist: '{rawRepoPath}'.";
            return false;
        }

        canonicalPath = fullPath;
        return true;
    }
}
