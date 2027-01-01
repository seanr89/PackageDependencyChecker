using DepAnalyzer.Api.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Api.Services.Updates;

public sealed class UpdateRollbackStore : IUpdateRollbackStore
{
    public const long MaxSnapshotFileSizeBytes = 20L * 1024L * 1024L;

    private const string CacheKeyPrefix = "update-rollback:";
    private readonly Lock _sync = new();
    private readonly IMemoryCache _cache;
    private readonly TimeSpan _slidingExpiration;

    public UpdateRollbackStore(
        IMemoryCache cache,
        IOptions<AnalyzerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);

        _cache = cache;
        var retentionMinutes = Math.Max(1, options.Value.AnalysisRetentionMinutes);
        _slidingExpiration = TimeSpan.FromMinutes(retentionMinutes);
    }

    public string Save(UpdateRollbackSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.AnalysisId);

        var rollbackId = string.IsNullOrWhiteSpace(snapshot.RollbackId)
            ? Guid.NewGuid().ToString("N")
            : snapshot.RollbackId.Trim();

        var storedSnapshot = snapshot with { RollbackId = rollbackId };
        var cacheKey = BuildCacheKey(storedSnapshot.AnalysisId, rollbackId);

        lock (_sync)
        {
            _cache.Set(cacheKey, storedSnapshot, new MemoryCacheEntryOptions
            {
                SlidingExpiration = _slidingExpiration
            });
        }

        return rollbackId;
    }

    public bool TryGet(string analysisId, string rollbackId, out UpdateRollbackSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(analysisId) || string.IsNullOrWhiteSpace(rollbackId))
        {
            snapshot = default!;
            return false;
        }

        var cacheKey = BuildCacheKey(analysisId.Trim(), rollbackId.Trim());
        lock (_sync)
        {
            if (_cache.TryGetValue(cacheKey, out UpdateRollbackSnapshot? found) && found is not null)
            {
                snapshot = found;
                return true;
            }
        }

        snapshot = default!;
        return false;
    }

    public bool TryTake(string analysisId, string rollbackId, out UpdateRollbackSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(analysisId) || string.IsNullOrWhiteSpace(rollbackId))
        {
            snapshot = default!;
            return false;
        }

        var cacheKey = BuildCacheKey(analysisId.Trim(), rollbackId.Trim());
        lock (_sync)
        {
            if (_cache.TryGetValue(cacheKey, out UpdateRollbackSnapshot? found) && found is not null)
            {
                _cache.Remove(cacheKey);
                snapshot = found;
                return true;
            }
        }

        snapshot = default!;
        return false;
    }

    private static string BuildCacheKey(string analysisId, string rollbackId) =>
        $"{CacheKeyPrefix}{analysisId}:{rollbackId}";
}
