using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using VisionStudio.Engine;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

public sealed class TraceRetentionHostedService : BackgroundService
{
    /// <summary>Runs older than this without finalization are treated as orphaned by periodic maintenance.</summary>
    private static readonly TimeSpan OrphanedRunAge = TimeSpan.FromHours(1);

    private readonly TraceabilityStore _traces;
    private readonly IOptionsMonitor<TraceRetentionOptions> _optionsSource;
    private readonly ILogger<TraceRetentionHostedService> _logger;
    private readonly StorageMaintenanceCoordinator _maintenance;
    private readonly ArtifactTieringService? _tiering;

    public TraceRetentionHostedService(TraceabilityStore traces, IOptionsMonitor<TraceRetentionOptions> options, ILogger<TraceRetentionHostedService> logger, StorageMaintenanceCoordinator maintenance, ArtifactTieringService? tiering = null)
    {
        _traces = traces;
        _optionsSource = options;
        _logger = logger;
        _maintenance = maintenance;
        _tiering = tiering;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Startup reconciliation: a row still "Running" belongs to a previous process that never finalized it.
        try
        {
            var interrupted = await _traces.SweepStaleRunsAsync(TimeSpan.Zero, stoppingToken);
            if (interrupted > 0) _logger.LogWarning("Marked {Count} interrupted run trace(s) as Unknown after startup.", interrupted);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Startup reconciliation of running trace records failed.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            // 每轮重新读取清理周期（2026-12-01）：现场改 TraceRetention 后下一轮即生效，不必重启。
            var interval = TimeSpan.FromMinutes(Math.Max(1, _optionsSource.CurrentValue.CleanupIntervalMinutes));
            try
            {
                await Task.Delay(interval, stoppingToken);
                using var maintenanceLease = _maintenance.TryEnterRequest();
                if (maintenanceLease is null) continue;
                var orphaned = await _traces.SweepStaleRunsAsync(OrphanedRunAge, stoppingToken);
                if (orphaned > 0) _logger.LogWarning("Marked {Count} orphaned run trace(s) as Unknown.", orphaned);
                var changed = await _traces.CleanupAsync(stoppingToken);
                if (changed > 0) _logger.LogInformation("Trace retention cleanup changed {Count} records/artifacts.", changed);
                if (_tiering is not null)
                {
                    var tierSummary = await _tiering.MigrateAsync(stoppingToken);
                    if (tierSummary.MovedToWarm > 0 || tierSummary.MovedToCold > 0)
                        _logger.LogInformation("Artifact tiering migrated {Warm} to Warm and {Cold} to Cold ({Bytes} bytes).",
                            tierSummary.MovedToWarm, tierSummary.MovedToCold, tierSummary.BytesMigrated);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Trace retention cleanup failed.");
            }
        }
    }
}
