using System.Runtime.CompilerServices;
using System.Threading.Channels;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Jobs;

public sealed class AnalysisJobStore : IAnalysisJobStore
{
    private const string CacheKeyPrefix = "analysis-job:";

    private readonly IMemoryCache _cache;
    private readonly TimeSpan _slidingExpiration;

    public AnalysisJobStore(
        IMemoryCache cache,
        IOptions<AnalyzerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);

        _cache = cache;
        var retentionMinutes = Math.Max(1, options.Value.AnalysisRetentionMinutes);
        _slidingExpiration = TimeSpan.FromMinutes(retentionMinutes);
    }

    public AnalysisJobSnapshot CreateJob(string analysisId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(analysisId);

        var initialEvent = new AnalysisProgressEvent(
            AnalysisId: analysisId,
            Stage: AnalysisStage.Queued,
            Percent: 0,
            CompletedItems: 0,
            TotalItems: 0,
            Message: "Analysis job queued.",
            TimestampUtc: DateTimeOffset.UtcNow);

        var entry = new JobEntry(analysisId, initialEvent);
        var cacheOptions = new MemoryCacheEntryOptions
        {
            SlidingExpiration = _slidingExpiration
        };
        cacheOptions.RegisterPostEvictionCallback((_, value, _, _) =>
        {
            if (value is JobEntry evicted)
            {
                evicted.CloseSubscribers();
            }
        });

        _cache.Set(BuildCacheKey(analysisId), entry, cacheOptions);
        return entry.CreateSnapshot();
    }

    public bool TryGetSnapshot(string analysisId, out AnalysisJobSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(analysisId) ||
            !_cache.TryGetValue(BuildCacheKey(analysisId), out JobEntry? entry) ||
            entry is null)
        {
            snapshot = default!;
            return false;
        }

        snapshot = entry.CreateSnapshot();
        return true;
    }

    public void PublishProgress(AnalysisProgressEvent progressEvent)
    {
        ArgumentNullException.ThrowIfNull(progressEvent);

        if (!_cache.TryGetValue(BuildCacheKey(progressEvent.AnalysisId), out JobEntry? entry) || entry is null)
        {
            return;
        }

        entry.PublishProgress(progressEvent);
    }

    public void Complete(string analysisId, AnalysisResponse response)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(analysisId);
        ArgumentNullException.ThrowIfNull(response);

        if (!_cache.TryGetValue(BuildCacheKey(analysisId), out JobEntry? entry) || entry is null)
        {
            return;
        }

        var totalPackages = response.Packages.Count;
        var completedEvent = new AnalysisProgressEvent(
            AnalysisId: analysisId,
            Stage: AnalysisStage.Completed,
            Percent: 100,
            CompletedItems: totalPackages,
            TotalItems: totalPackages,
            Message: $"Analysis completed for {totalPackages} package(s).",
            TimestampUtc: DateTimeOffset.UtcNow);

        entry.Complete(response, completedEvent);
    }

    public void UpdateResult(string analysisId, AnalysisResponse response)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(analysisId);
        ArgumentNullException.ThrowIfNull(response);

        if (!_cache.TryGetValue(BuildCacheKey(analysisId), out JobEntry? entry) || entry is null)
        {
            return;
        }

        entry.UpdateResult(response);
    }

    public void Fail(string analysisId, string errorMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(analysisId);

        if (!_cache.TryGetValue(BuildCacheKey(analysisId), out JobEntry? entry) || entry is null)
        {
            return;
        }

        var resolvedError = string.IsNullOrWhiteSpace(errorMessage)
            ? "The analysis job failed unexpectedly."
            : errorMessage;

        var failedEvent = new AnalysisProgressEvent(
            AnalysisId: analysisId,
            Stage: AnalysisStage.Failed,
            Percent: 100,
            CompletedItems: 0,
            TotalItems: 0,
            Message: "Analysis failed.",
            TimestampUtc: DateTimeOffset.UtcNow,
            ErrorMessage: resolvedError);

        entry.Fail(resolvedError, failedEvent);
    }

    public IAsyncEnumerable<AnalysisProgressEvent>? Subscribe(
        string analysisId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(analysisId) ||
            !_cache.TryGetValue(BuildCacheKey(analysisId), out JobEntry? entry) ||
            entry is null)
        {
            return null;
        }

        return StreamEventsAsync(entry, cancellationToken);
    }

    private static async IAsyncEnumerable<AnalysisProgressEvent> StreamEventsAsync(
        JobEntry entry,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (history, subscriber) = entry.SubscribeAndSnapshot();

        try
        {
            foreach (var pastEvent in history)
            {
                yield return pastEvent;
            }

            if (subscriber is null)
            {
                yield break;
            }

            await foreach (var liveEvent in subscriber.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return liveEvent;
            }
        }
        finally
        {
            if (subscriber is not null)
            {
                entry.Unsubscribe(subscriber);
            }
        }
    }

    private static string BuildCacheKey(string analysisId) => $"{CacheKeyPrefix}{analysisId}";

    private sealed class JobEntry
    {
        private readonly Lock _sync = new();
        private readonly string _analysisId;
        private readonly List<AnalysisProgressEvent> _events = [];
        private readonly List<Channel<AnalysisProgressEvent>> _subscribers = [];

        private AnalysisStage _status;
        private AnalysisResponse? _result;
        private string? _errorMessage;

        public JobEntry(string analysisId, AnalysisProgressEvent initialEvent)
        {
            _analysisId = analysisId;
            _status = initialEvent.Stage;
            _events.Add(initialEvent);
        }

        private bool IsTerminal => _status is AnalysisStage.Completed or AnalysisStage.Failed;

        public AnalysisJobSnapshot CreateSnapshot()
        {
            lock (_sync)
            {
                var latest = _events.Count > 0 ? _events[^1] : null;
                return new AnalysisJobSnapshot(_analysisId, _status, latest, _result, _errorMessage);
            }
        }

        public void PublishProgress(AnalysisProgressEvent progressEvent)
        {
            lock (_sync)
            {
                if (IsTerminal)
                {
                    return;
                }

                _status = progressEvent.Stage;
                _events.Add(progressEvent);

                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryWrite(progressEvent);
                }

                if (IsTerminal)
                {
                    CloseSubscribersLocked();
                }
            }
        }

        public void Complete(AnalysisResponse response, AnalysisProgressEvent completedEvent)
        {
            lock (_sync)
            {
                if (IsTerminal)
                {
                    return;
                }

                _result = response;
                _status = AnalysisStage.Completed;
                _events.Add(completedEvent);

                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryWrite(completedEvent);
                }

                CloseSubscribersLocked();
            }
        }

        public void UpdateResult(AnalysisResponse response)
        {
            lock (_sync)
            {
                if (_status != AnalysisStage.Completed)
                {
                    return;
                }

                _result = response;
            }
        }

        public void Fail(string errorMessage, AnalysisProgressEvent failedEvent)
        {
            lock (_sync)
            {
                if (IsTerminal)
                {
                    return;
                }

                _errorMessage = errorMessage;
                _status = AnalysisStage.Failed;
                _events.Add(failedEvent);

                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryWrite(failedEvent);
                }

                CloseSubscribersLocked();
            }
        }

        public (IReadOnlyList<AnalysisProgressEvent> History, Channel<AnalysisProgressEvent>? Subscriber)
            SubscribeAndSnapshot()
        {
            lock (_sync)
            {
                var history = _events.ToArray();
                if (IsTerminal)
                {
                    return (history, null);
                }

                var channel = Channel.CreateUnbounded<AnalysisProgressEvent>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false
                });
                _subscribers.Add(channel);
                return (history, channel);
            }
        }

        public void Unsubscribe(Channel<AnalysisProgressEvent> subscriber)
        {
            lock (_sync)
            {
                _subscribers.Remove(subscriber);
            }
        }

        public void CloseSubscribers()
        {
            lock (_sync)
            {
                CloseSubscribersLocked();
            }
        }

        private void CloseSubscribersLocked()
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryComplete();
            }

            _subscribers.Clear();
        }
    }
}
