using DepAnalyzer.Api.Services.RepoScanner;
using Microsoft.AspNetCore.Mvc;

namespace DepAnalyzer.Api.Endpoints;

public sealed record RepoDiscoverRequest(string? RepoPath);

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

        return app;
    }
}
