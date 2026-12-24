using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Jobs;

public sealed record AnalysisJobSnapshot(
    string AnalysisId,
    AnalysisStage Status,
    AnalysisProgressEvent? LatestEvent,
    AnalysisResponse? Result,
    string? ErrorMessage);

public interface IAnalysisJobStore
{
    AnalysisJobSnapshot CreateJob(string analysisId);

    bool TryGetSnapshot(string analysisId, out AnalysisJobSnapshot snapshot);

    void PublishProgress(AnalysisProgressEvent progressEvent);

    void Complete(string analysisId, AnalysisResponse response);

    void UpdateResult(string analysisId, AnalysisResponse response);

    void Fail(string analysisId, string errorMessage);

    IAsyncEnumerable<AnalysisProgressEvent>? Subscribe(
        string analysisId,
        CancellationToken cancellationToken = default);
}
