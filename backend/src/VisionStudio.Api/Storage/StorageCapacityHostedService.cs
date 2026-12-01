using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

public sealed class StorageCapacityHostedService(
    StorageCapacityService capacity,
    TraceabilityStore traces,
    AlarmStore alarms,
    StorageMaintenanceCoordinator maintenance,
    IOptionsMonitor<StorageMaintenanceOptions> options,
    ILogger<StorageCapacityHostedService> logger) : BackgroundService
{
    // 每次访问取当前值（2026-12-01）：现场改监控周期或自动清理开关后，下一轮即生效，不必重启。
    private StorageMaintenanceOptions Options => options.CurrentValue;
    private StorageCapacityLevel? _lastLevel;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = TimeSpan.FromSeconds(Math.Clamp(Options.MonitorIntervalSeconds, 5, 3600));
            try
            {
                using (var maintenanceLease = maintenance.TryEnterRequest())
                {
                    if (maintenanceLease is not null)
                    {
                        var status = await capacity.RefreshAsync(stoppingToken);
                        if (status.Level != _lastLevel)
                        {
                            await PublishAlarmTransitionAsync(status, stoppingToken);
                            _lastLevel = status.Level;
                        }
                        if (status.Level == StorageCapacityLevel.Critical && Options.AutoCleanupOnCritical)
                        {
                            var changed = await traces.CleanupAsync(stoppingToken);
                            if (changed > 0)
                                logger.LogWarning("Low-space cleanup changed {TraceChanges} trace records/artifacts.", changed);
                            await capacity.RefreshAsync(stoppingToken);
                        }
                    }
                }
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Storage capacity monitor failed.");
                try { await Task.Delay(interval, stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task PublishAlarmTransitionAsync(StorageCapacityStatus status, CancellationToken ct)
    {
        const string source = "StorageCapacity";
        if (status.Level == StorageCapacityLevel.Critical)
        {
            await alarms.RecoverAsync("STORAGE-DISK-WARNING", source, ct);
            await alarms.RaiseAsync("STORAGE-DISK-CRITICAL", AlarmSeverity.Critical, source,
                $"Storage critical: {status.AvailableFreeBytes / 1024 / 1024} MiB free; artifacts {status.ArtifactBytes / 1024 / 1024} MiB.", null, ct);
        }
        else if (status.Level == StorageCapacityLevel.Warning)
        {
            await alarms.RecoverAsync("STORAGE-DISK-CRITICAL", source, ct);
            await alarms.RaiseAsync("STORAGE-DISK-WARNING", AlarmSeverity.Warning, source,
                $"Storage warning: {status.AvailableFreeBytes / 1024 / 1024} MiB free.", null, ct);
        }
        else
        {
            await alarms.RecoverAsync("STORAGE-DISK-WARNING", source, ct);
            await alarms.RecoverAsync("STORAGE-DISK-CRITICAL", source, ct);
        }
    }
}
