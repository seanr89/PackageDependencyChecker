using System.Text.Json;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Jobs;
using DepAnalyzer.Api.Services.Reporting;

namespace DepAnalyzer.Api.Endpoints;

public static class ReportEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        PropertyNameCaseInsensitive = true
    };

    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/reports/export", HandleExportAsync);
        return app;
    }

    private static async Task<IResult> HandleExportAsync(
        HttpRequest request,
        IAnalysisJobStore jobStore,
        IReportGenerator reportGenerator,
        CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType())
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid content type",
                detail: "Expected an application/json request body.");
        }

        ReportExportRequest? exportRequest;
        try
        {
            using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid report request",
                    detail: "Request body must be a JSON object.");
            }

            if (!TryGetPropertyIgnoreCase(doc.RootElement, "format", out var formatElement) ||
                formatElement.ValueKind != JsonValueKind.String)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid report format",
                    detail: "The 'format' field is required and must be one of: markdown, html, json.");
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, "minRiskLevel", out var minRiskElement) &&
                minRiskElement.ValueKind is not JsonValueKind.Null and not JsonValueKind.String)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid minRiskLevel",
                    detail: "The 'minRiskLevel' field must be one of: Critical, High, Medium, Low.");
            }

            exportRequest = doc.RootElement.Deserialize<ReportExportRequest>(JsonOptions);
        }
        catch (JsonException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid report request",
                detail: $"Could not parse request JSON: {ex.Message}");
        }

        if (exportRequest is null || string.IsNullOrWhiteSpace(exportRequest.AnalysisId))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid analysisId",
                detail: "The 'analysisId' field is required.");
        }

        if (!Enum.IsDefined(exportRequest.Format))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid report format",
                detail: "The 'format' field must be one of: markdown, html, json.");
        }

        if (exportRequest.MinRiskLevel.HasValue && !Enum.IsDefined(exportRequest.MinRiskLevel.Value))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid minRiskLevel",
                detail: "The 'minRiskLevel' field must be one of: Critical, High, Medium, Low.");
        }

        var analysisId = exportRequest.AnalysisId.Trim();
        if (!jobStore.TryGetSnapshot(analysisId, out var snapshot))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Analysis not found",
                detail: $"No analysis job was found for id '{analysisId}'.");
        }

        if (snapshot.Status == AnalysisStage.Failed)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Analysis failed",
                detail: snapshot.ErrorMessage ?? "Cannot export a report for a failed analysis job.");
        }

        if (snapshot.Status != AnalysisStage.Completed || snapshot.Result is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Analysis not completed",
                detail: $"Analysis '{analysisId}' is still in progress (stage: {snapshot.Status.ToString().ToLowerInvariant()}).");
        }

        var report = reportGenerator.Generate(
            snapshot.Result,
            exportRequest.Format,
            exportRequest.MinRiskLevel,
            exportRequest.ProjectManifestId,
            exportRequest.GroupByProject);

        return Results.File(report.Content, report.ContentType, report.FileName);
    }

    private static bool TryGetPropertyIgnoreCase(
        JsonElement obj,
        string propertyName,
        out JsonElement value)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
