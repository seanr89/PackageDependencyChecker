using DepAnalyzer.Api.Services.RepoScanner;
using Microsoft.AspNetCore.Mvc;

namespace DepAnalyzer.Api.Endpoints;

public sealed record RepoDiscoverRequest(string? RepoPath);

public sealed record RepoPickDirectoryRequest(string? InitialPath);

public static class RepoEndpoints
{
    public static IEndpointRouteBuilder MapRepoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/repo/discover", async (
            RepoDiscoverRequest? request,
            [FromServices] IRepoDiscoveryService discoveryService,
            CancellationToken cancellationToken) =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.RepoPath))
            {
                return Results.Problem(
                    title: "Invalid repository path",
                    detail: "The 'repoPath' field is required.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var response = await discoveryService.DiscoverAsync(request.RepoPath, cancellationToken);
                return Results.Ok(response);
            }
            catch (Exception ex) when (ex is ArgumentException or DirectoryNotFoundException)
            {
                return Results.Problem(
                    title: "Invalid repository path",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/repo/pick-directory", async (
            RepoPickDirectoryRequest? request,
            [FromServices] IDirectoryPickerService pickerService,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var result = await pickerService.PickDirectoryAsync(request?.InitialPath, cancellationToken);
                return Results.Ok(result);
            }
            catch (PlatformNotSupportedException ex)
            {
                return Results.Problem(
                    title: "Directory picker unavailable",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status501NotImplemented);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(
                    title: "Directory picker failed",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        return app;
    }
}
