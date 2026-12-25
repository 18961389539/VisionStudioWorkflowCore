using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api;

public sealed class FrameDropTelemetryOptions
{
    public const string SectionName = "Production:FrameDrop";
    public const string AlarmCode = "PROD-FRAME-DROP-THRESHOLD";

    /// <summary>Maximum allowed dropped+rejected frames per batch/scope before raising an alarm (0 = disabled).</summary>
    public long MaxDropCount { get; set; } = 10;

    /// <summary>Maximum allowed drop rate (0..1) before raising an alarm (0 = disabled).</summary>
    public double MaxDropRate { get; set; } = 0.05;

    /// <summary>Minimum received frames before drop rate threshold is evaluated.</summary>
    public long MinReceivedForRate { get; set; } = 20;

    /// <summary>Maximum number of structured drop events retained in memory.</summary>
    public int MaxRetainedEvents { get; set; } = 5000;
}

public sealed record FrameDropEvent(
    string Id,
    long DropCount,
    string Reason,
    string? CameraId,
    string? StationId,
    string? BatchId,
    string? ProductId,
    string? RecipeCode,
    DateTimeOffset Timestamp,
    string? FrameId = null,
    string? RunId = null,
    string? Detail = null);

public sealed record BatchFrameLifecycleStats(
    string BatchId,
    long FrameReceived,
    long FrameQueued,
    long FrameDropped,
    long FrameStarted,
    long FrameCompleted,
    long FrameTimedOut,
    long FrameRejected,
    long FrameRetried,
    long FrameCancelled,
    double FrameDropRate,
    IReadOnlyDictionary<string, long> DropReasons,
    string? StationId = null,
    string? CameraId = null,
    string? ProductId = null,
    string? RecipeCode = null,
    DateTimeOffset? FirstEventAt = null,
    DateTimeOffset? LastEventAt = null);

public sealed record FrameDropQuery(
    string? BatchId = null,
    string? StationId = null,
    string? CameraId = null,
    string? ProductId = null,
    string? RecipeCode = null,
    string? Reason = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Take = 200);

public sealed record FrameDropQueryResult(
    long TotalReceived,
    long TotalDropped,
    long TotalRejected,
    double DropRate,
    IReadOnlyDictionary<string, long> DropReasons,
    IReadOnlyList<FrameDropEvent> Events);

public sealed class FrameDropTelemetryService
{
    public const string ThresholdAlarmCode = FrameDropTelemetryOptions.AlarmCode;

    private readonly AlarmStore? _alarms;
    private readonly ILogger<FrameDropTelemetryService> _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, BatchCounterBucket> _batches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DimensionKey, DimensionBucket> _dimensions = new();
    private readonly List<FrameDropEvent> _dropEvents = new();
    private FrameDropTelemetryOptions _options;

    public FrameDropTelemetryService(
        AlarmStore? alarms = null,
        IConfiguration? configuration = null,
        IOptions<FrameDropTelemetryOptions>? options = null,
        ILogger<FrameDropTelemetryService>? logger = null)
    {
        _alarms = alarms;
        _logger = logger ?? NullLogger<FrameDropTelemetryService>.Instance;
        _options = options?.Value is { } opt
            ? CloneOptions(opt)
            : new FrameDropTelemetryOptions();
        if (options is null && configuration is not null)
            configuration.GetSection(FrameDropTelemetryOptions.SectionName).Bind(_options);
    }

    public FrameDropTelemetryOptions CurrentThresholds
    {
        get
        {
            lock (_sync) return CloneOptions(_options);
        }
    }

    public void ConfigureThresholds(long? maxDropCount = null, double? maxDropRate = null, long? minReceivedForRate = null)
    {
        lock (_sync)
        {
            if (maxDropCount.HasValue) _options.MaxDropCount = Math.Max(0, maxDropCount.Value);
            if (maxDropRate.HasValue) _options.MaxDropRate = Math.Clamp(maxDropRate.Value, 0.0, 1.0);
            if (minReceivedForRate.HasValue) _options.MinReceivedForRate = Math.Max(1, minReceivedForRate.Value);
        }
    }

    public void RecordLifecycle(
        FrameLifecycleEventKind kind,
        string? batchId,
        string? stationId = null,
        string? cameraId = null,
        string? productId = null,
        string? recipeCode = null,
        string? reason = null,
        string? detail = null,
        string? frameId = null,
        string? runId = null,
        long count = 1,
        DateTimeOffset? timestamp = null)
    {
        var effectiveCount = Math.Max(1, count);
        var ts = timestamp ?? DateTimeOffset.UtcNow;
        var effectiveBatchId = NormalizeBatchId(batchId);
        var normalizedStation = NormalizeOptional(stationId);
        var normalizedCamera = NormalizeOptional(cameraId);
        var normalizedProduct = NormalizeOptional(productId);
        var normalizedRecipe = NormalizeOptional(recipeCode) ?? normalizedProduct;

        AlarmTriggerInfo? alarmToRaise = null;
        lock (_sync)
        {
            var batch = GetOrCreateBatchLocked(effectiveBatchId, normalizedStation, normalizedCamera, normalizedProduct, normalizedRecipe, ts);
            var dim = GetOrCreateDimensionLocked(effectiveBatchId, normalizedStation, normalizedCamera, normalizedProduct, normalizedRecipe);

            switch (kind)
            {
                case FrameLifecycleEventKind.Received:
                    batch.FrameReceived += effectiveCount;
                    dim.FrameReceived += effectiveCount;
                    break;
                case FrameLifecycleEventKind.Queued:
                    batch.FrameQueued += effectiveCount;
                    dim.FrameQueued += effectiveCount;
                    break;
                case FrameLifecycleEventKind.Started:
                    batch.FrameStarted += effectiveCount;
                    dim.FrameStarted += effectiveCount;
                    break;
                case FrameLifecycleEventKind.Completed:
                    batch.FrameCompleted += effectiveCount;
                    dim.FrameCompleted += effectiveCount;
                    break;
                case FrameLifecycleEventKind.TimedOut:
                    batch.FrameTimedOut += effectiveCount;
                    dim.FrameTimedOut += effectiveCount;
                    break;
                case FrameLifecycleEventKind.Retried:
                    batch.FrameRetried += effectiveCount;
                    dim.FrameRetried += effectiveCount;
                    break;
                case FrameLifecycleEventKind.Cancelled:
                    batch.FrameCancelled += effectiveCount;
                    dim.FrameCancelled += effectiveCount;
                    break;
                case FrameLifecycleEventKind.Dropped:
                    batch.FrameDropped += effectiveCount;
                    dim.FrameDropped += effectiveCount;
                    alarmToRaise = RecordDropEventLocked(
                        batch, effectiveBatchId, normalizedStation, normalizedCamera, normalizedProduct, normalizedRecipe,
                        effectiveCount, reason ?? "FrameDropped", ts, frameId, runId, detail);
                    break;
                case FrameLifecycleEventKind.Rejected:
                    batch.FrameRejected += effectiveCount;
                    dim.FrameRejected += effectiveCount;
                    alarmToRaise = RecordDropEventLocked(
                        batch, effectiveBatchId, normalizedStation, normalizedCamera, normalizedProduct, normalizedRecipe,
                        effectiveCount, reason ?? "RejectedBackpressure", ts, frameId, runId, detail);
                    break;
            }
        }

        if (alarmToRaise is not null)
            _ = RaiseThresholdAlarmAsync(alarmToRaise, CancellationToken.None);
    }

    public Task RecordDropAsync(
        string reason,
        string? batchId,
        string? stationId = null,
        string? cameraId = null,
        string? productId = null,
        string? recipeCode = null,
        long dropCount = 1,
        string? frameId = null,
        string? runId = null,
        string? detail = null,
        bool isRejection = false,
        DateTimeOffset? timestamp = null,
        CancellationToken ct = default)
    {
        var effectiveCount = Math.Max(1, dropCount);
        var ts = timestamp ?? DateTimeOffset.UtcNow;
        var effectiveBatchId = NormalizeBatchId(batchId);
        var normalizedStation = NormalizeOptional(stationId);
        var normalizedCamera = NormalizeOptional(cameraId);
        var normalizedProduct = NormalizeOptional(productId);
        var normalizedRecipe = NormalizeOptional(recipeCode) ?? normalizedProduct;
        var kind = isRejection || IsRejectionReason(reason)
            ? FrameLifecycleEventKind.Rejected
            : FrameLifecycleEventKind.Dropped;

        AlarmTriggerInfo? alarmToRaise;
        lock (_sync)
        {
            var batch = GetOrCreateBatchLocked(effectiveBatchId, normalizedStation, normalizedCamera, normalizedProduct, normalizedRecipe, ts);
            var dim = GetOrCreateDimensionLocked(effectiveBatchId, normalizedStation, normalizedCamera, normalizedProduct, normalizedRecipe);

            if (kind == FrameLifecycleEventKind.Rejected)
            {
                batch.FrameRejected += effectiveCount;
                dim.FrameRejected += effectiveCount;
            }
            else
            {
                batch.FrameDropped += effectiveCount;
                dim.FrameDropped += effectiveCount;
            }

            alarmToRaise = RecordDropEventLocked(
                batch, effectiveBatchId, normalizedStation, normalizedCamera, normalizedProduct, normalizedRecipe,
                effectiveCount, reason, ts, frameId, runId, detail);
        }

        return alarmToRaise is not null
            ? RaiseThresholdAlarmAsync(alarmToRaise, ct)
            : Task.CompletedTask;
    }

    public void ObserveLaneEvent(FrameLifecycleEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        RecordLifecycle(
            kind: evt.Kind,
            batchId: evt.BatchId,
            stationId: evt.StationId,
            cameraId: evt.CameraId,
            productId: evt.ProductId,
            recipeCode: evt.RecipeVersion,
            reason: evt.Reason ?? evt.Decision?.ToString(),
            detail: evt.Detail,
            frameId: evt.FrameId,
            count: 1,
            timestamp: evt.Timestamp == default ? DateTimeOffset.UtcNow : evt.Timestamp);
    }

    public Action<FrameLifecycleEvent> CreateLaneObserver(
        string? defaultBatchId = null,
        string? defaultStationId = null,
        string? defaultCameraId = null,
        string? defaultProductId = null,
        string? defaultRecipeCode = null)
    {
        return evt =>
        {
            var enriched = evt with
            {
                BatchId = evt.BatchId ?? defaultBatchId,
                StationId = evt.StationId ?? defaultStationId,
                CameraId = evt.CameraId ?? defaultCameraId,
                ProductId = evt.ProductId ?? defaultProductId,
                RecipeVersion = evt.RecipeVersion ?? defaultRecipeCode
            };
            ObserveLaneEvent(enriched);
        };
    }

    public BatchFrameLifecycleStats? GetBatchStats(
        string batchId,
        string? stationId = null,
        string? cameraId = null,
        string? productId = null)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return null;
        var key = batchId.Trim();
        var hasDimensionFilter = !string.IsNullOrWhiteSpace(stationId) ||
                                 !string.IsNullOrWhiteSpace(cameraId) ||
                                 !string.IsNullOrWhiteSpace(productId);

        lock (_sync)
        {
            if (!_batches.TryGetValue(key, out var batch))
                return null;

            if (!hasDimensionFilter)
                return batch.ToStats();

            var matchingDims = _dimensions.Where(kv =>
                string.Equals(kv.Key.BatchId, key, StringComparison.OrdinalIgnoreCase) &&
                MatchesFilter(kv.Key.StationId, stationId) &&
                MatchesFilter(kv.Key.CameraId, cameraId) &&
                (MatchesFilter(kv.Key.ProductId, productId) || MatchesFilter(kv.Key.RecipeCode, productId)))
                .Select(kv => kv.Value)
                .ToArray();

            if (matchingDims.Length == 0)
                return null;

            long received = 0, queued = 0, dropped = 0, started = 0, completed = 0, timedOut = 0, rejected = 0, retried = 0, cancelled = 0;
            foreach (var d in matchingDims)
            {
                received += d.FrameReceived;
                queued += d.FrameQueued;
                dropped += d.FrameDropped;
                started += d.FrameStarted;
                completed += d.FrameCompleted;
                timedOut += d.FrameTimedOut;
                rejected += d.FrameRejected;
                retried += d.FrameRetried;
                cancelled += d.FrameCancelled;
            }

            var reasons = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var evt in _dropEvents)
            {
                if (!string.Equals(evt.BatchId, key, StringComparison.OrdinalIgnoreCase)) continue;
                if (!MatchesFilter(evt.StationId, stationId)) continue;
                if (!MatchesFilter(evt.CameraId, cameraId)) continue;
                if (!MatchesProductOrRecipe(evt, productId)) continue;
                reasons[evt.Reason] = reasons.GetValueOrDefault(evt.Reason) + evt.DropCount;
            }

            return new BatchFrameLifecycleStats(
                BatchId: batch.BatchId,
                FrameReceived: received,
                FrameQueued: queued,
                FrameDropped: dropped,
                FrameStarted: started,
                FrameCompleted: completed,
                FrameTimedOut: timedOut,
                FrameRejected: rejected,
                FrameRetried: retried,
                FrameCancelled: cancelled,
                FrameDropRate: ComputeDropRate(received, dropped, rejected),
                DropReasons: reasons,
                StationId: NormalizeOptional(stationId) ?? batch.StationId,
                CameraId: NormalizeOptional(cameraId) ?? batch.CameraId,
                ProductId: NormalizeOptional(productId) ?? batch.ProductId,
                RecipeCode: batch.RecipeCode,
                FirstEventAt: batch.FirstEventAt,
                LastEventAt: batch.LastEventAt);
        }
    }

    public IReadOnlyList<BatchFrameLifecycleStats> ListBatchStats()
    {
        lock (_sync)
        {
            return _batches.Values
                .OrderByDescending(b => b.LastEventAt)
                .Select(b => b.ToStats())
                .ToArray();
        }
    }

    public FrameDropQueryResult QueryDrops(FrameDropQuery? query = null)
    {
        query ??= new FrameDropQuery();
        var take = Math.Clamp(query.Take <= 0 ? 200 : query.Take, 1, 1000);

        lock (_sync)
        {
            long totalReceived = 0;
            long totalDropped = 0;
            long totalRejected = 0;

            foreach (var (key, dim) in _dimensions)
            {
                if (!MatchesFilter(key.BatchId, query.BatchId)) continue;
                if (!MatchesFilter(key.StationId, query.StationId)) continue;
                if (!MatchesFilter(key.CameraId, query.CameraId)) continue;
                if (!MatchesFilter(key.ProductId, query.ProductId) && !MatchesFilter(key.RecipeCode, query.ProductId)) continue;
                if (!MatchesFilter(key.RecipeCode, query.RecipeCode)) continue;
                totalReceived += dim.FrameReceived;
            }

            var reasons = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var matchedEvents = new List<FrameDropEvent>();
            for (var i = _dropEvents.Count - 1; i >= 0; i--)
            {
                var evt = _dropEvents[i];
                if (!MatchesFilter(evt.BatchId, query.BatchId)) continue;
                if (!MatchesFilter(evt.StationId, query.StationId)) continue;
                if (!MatchesFilter(evt.CameraId, query.CameraId)) continue;
                if (!MatchesProductOrRecipe(evt, query.ProductId)) continue;
                if (!MatchesFilter(evt.RecipeCode, query.RecipeCode)) continue;
                if (!MatchesFilter(evt.Reason, query.Reason)) continue;
                if (query.From.HasValue && evt.Timestamp < query.From.Value) continue;
                if (query.To.HasValue && evt.Timestamp > query.To.Value) continue;

                if (IsRejectionReason(evt.Reason))
                    totalRejected += evt.DropCount;
                else
                    totalDropped += evt.DropCount;

                reasons[evt.Reason] = reasons.GetValueOrDefault(evt.Reason) + evt.DropCount;
                if (matchedEvents.Count < take)
                    matchedEvents.Add(evt);
            }

            var dropRate = ComputeDropRate(totalReceived, totalDropped, totalRejected);
            return new FrameDropQueryResult(
                TotalReceived: totalReceived,
                TotalDropped: totalDropped,
                TotalRejected: totalRejected,
                DropRate: dropRate,
                DropReasons: reasons,
                Events: matchedEvents);
        }
    }

    private AlarmTriggerInfo? RecordDropEventLocked(
        BatchCounterBucket batch,
        string batchId,
        string? stationId,
        string? cameraId,
        string? productId,
        string? recipeCode,
        long dropCount,
        string reason,
        DateTimeOffset timestamp,
        string? frameId,
        string? runId,
        string? detail)
    {
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "FrameDropped" : reason.Trim();
        batch.DropReasons[normalizedReason] = batch.DropReasons.GetValueOrDefault(normalizedReason) + dropCount;

        var evt = new FrameDropEvent(
            Id: Guid.NewGuid().ToString("N"),
            DropCount: dropCount,
            Reason: normalizedReason,
            CameraId: cameraId,
            StationId: stationId,
            BatchId: batchId,
            ProductId: productId,
            RecipeCode: recipeCode,
            Timestamp: timestamp,
            FrameId: frameId,
            RunId: runId,
            Detail: detail);

        _dropEvents.Add(evt);
        var maxRetained = Math.Max(100, _options.MaxRetainedEvents);
        if (_dropEvents.Count > maxRetained)
            _dropEvents.RemoveRange(0, _dropEvents.Count - maxRetained);

        var totalLoss = batch.FrameDropped + batch.FrameRejected;
        var dropRate = ComputeDropRate(batch.FrameReceived, batch.FrameDropped, batch.FrameRejected);
        var countExceeded = _options.MaxDropCount > 0 && totalLoss > _options.MaxDropCount;
        var rateExceeded = _options.MaxDropRate > 0 &&
                           batch.FrameReceived >= _options.MinReceivedForRate &&
                           dropRate > _options.MaxDropRate;

        if (!countExceeded && !rateExceeded)
            return null;

        var source = string.IsNullOrWhiteSpace(stationId) || ProductionRuntimeStationIds.IsDefault(stationId)
            ? "ProductionRuntime"
            : $"ProductionRuntime:{stationId}";
        var message = $"Frame drop threshold exceeded for batch '{batchId}' (station='{stationId ?? "default"}', camera='{cameraId ?? "-"}', product='{productId ?? "-"}'): " +
                      $"dropped={batch.FrameDropped}, rejected={batch.FrameRejected}, received={batch.FrameReceived}, dropRate={dropRate:P2}, reason={normalizedReason}.";
        return new AlarmTriggerInfo(source, message, runId);
    }

    private async Task RaiseThresholdAlarmAsync(AlarmTriggerInfo info, CancellationToken ct)
    {
        if (_alarms is null) return;
        try
        {
            await _alarms.RaiseAsync(
                ThresholdAlarmCode,
                AlarmSeverity.Warning,
                info.Source,
                info.Message,
                info.RunId,
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to raise frame drop threshold alarm ({Code}).", ThresholdAlarmCode);
        }
    }

    private BatchCounterBucket GetOrCreateBatchLocked(
        string batchId,
        string? stationId,
        string? cameraId,
        string? productId,
        string? recipeCode,
        DateTimeOffset timestamp)
    {
        if (!_batches.TryGetValue(batchId, out var bucket))
        {
            bucket = new BatchCounterBucket(batchId, stationId, cameraId, productId, recipeCode, timestamp);
            _batches[batchId] = bucket;
        }
        else
        {
            bucket.StationId ??= stationId;
            bucket.CameraId ??= cameraId;
            bucket.ProductId ??= productId;
            bucket.RecipeCode ??= recipeCode;
            if (timestamp < bucket.FirstEventAt) bucket.FirstEventAt = timestamp;
            if (timestamp > bucket.LastEventAt) bucket.LastEventAt = timestamp;
        }
        return bucket;
    }

    private DimensionBucket GetOrCreateDimensionLocked(
        string batchId,
        string? stationId,
        string? cameraId,
        string? productId,
        string? recipeCode)
    {
        var key = new DimensionKey(batchId, stationId ?? "", cameraId ?? "", productId ?? "", recipeCode ?? "");
        if (!_dimensions.TryGetValue(key, out var bucket))
        {
            bucket = new DimensionBucket();
            _dimensions[key] = bucket;
        }
        return bucket;
    }

    private static double ComputeDropRate(long received, long dropped, long rejected)
    {
        var loss = dropped + rejected;
        if (loss <= 0) return 0.0;
        if (received <= 0) return 1.0;
        return Math.Min(1.0, (double)loss / received);
    }

    private static bool IsRejectionReason(string? reason)
        => !string.IsNullOrWhiteSpace(reason) &&
           reason.StartsWith("Rejected", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeBatchId(string? batchId)
        => string.IsNullOrWhiteSpace(batchId) ? "default-batch" : batchId.Trim();

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool MatchesFilter(string? actual, string? expected)
        => string.IsNullOrWhiteSpace(expected) ||
           string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool MatchesProductOrRecipe(FrameDropEvent evt, string? productId)
        => string.IsNullOrWhiteSpace(productId) ||
           string.Equals(evt.ProductId, productId.Trim(), StringComparison.OrdinalIgnoreCase) ||
           string.Equals(evt.RecipeCode, productId.Trim(), StringComparison.OrdinalIgnoreCase);

    private static FrameDropTelemetryOptions CloneOptions(FrameDropTelemetryOptions src) => new()
    {
        MaxDropCount = src.MaxDropCount,
        MaxDropRate = src.MaxDropRate,
        MinReceivedForRate = src.MinReceivedForRate,
        MaxRetainedEvents = src.MaxRetainedEvents
    };

    private sealed record AlarmTriggerInfo(string Source, string Message, string? RunId);

    private readonly record struct DimensionKey(
        string BatchId,
        string StationId,
        string CameraId,
        string ProductId,
        string RecipeCode);

    private sealed class DimensionBucket
    {
        public long FrameReceived;
        public long FrameQueued;
        public long FrameDropped;
        public long FrameStarted;
        public long FrameCompleted;
        public long FrameTimedOut;
        public long FrameRejected;
        public long FrameRetried;
        public long FrameCancelled;
    }

    private sealed class BatchCounterBucket(
        string batchId,
        string? stationId,
        string? cameraId,
        string? productId,
        string? recipeCode,
        DateTimeOffset timestamp)
    {
        public string BatchId { get; } = batchId;
        public string? StationId { get; set; } = stationId;
        public string? CameraId { get; set; } = cameraId;
        public string? ProductId { get; set; } = productId;
        public string? RecipeCode { get; set; } = recipeCode;
        public DateTimeOffset FirstEventAt { get; set; } = timestamp;
        public DateTimeOffset LastEventAt { get; set; } = timestamp;
        public long FrameReceived;
        public long FrameQueued;
        public long FrameDropped;
        public long FrameStarted;
        public long FrameCompleted;
        public long FrameTimedOut;
        public long FrameRejected;
        public long FrameRetried;
        public long FrameCancelled;
        public Dictionary<string, long> DropReasons { get; } = new(StringComparer.OrdinalIgnoreCase);

        public BatchFrameLifecycleStats ToStats() => new(
            BatchId: BatchId,
            FrameReceived: FrameReceived,
            FrameQueued: FrameQueued,
            FrameDropped: FrameDropped,
            FrameStarted: FrameStarted,
            FrameCompleted: FrameCompleted,
            FrameTimedOut: FrameTimedOut,
            FrameRejected: FrameRejected,
            FrameRetried: FrameRetried,
            FrameCancelled: FrameCancelled,
            FrameDropRate: ComputeDropRate(FrameReceived, FrameDropped, FrameRejected),
            DropReasons: new Dictionary<string, long>(DropReasons, StringComparer.OrdinalIgnoreCase),
            StationId: StationId,
            CameraId: CameraId,
            ProductId: ProductId,
            RecipeCode: RecipeCode,
            FirstEventAt: FirstEventAt,
            LastEventAt: LastEventAt);
    }
}
