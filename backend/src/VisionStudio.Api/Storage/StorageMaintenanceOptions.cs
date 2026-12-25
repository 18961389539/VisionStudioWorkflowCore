using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

public sealed class StorageMaintenanceOptions
{
    public long WarningFreeBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public long CriticalFreeBytes { get; set; } = 512L * 1024 * 1024;
    public long MaxArtifactBytes { get; set; } = 20L * 1024 * 1024 * 1024;
    public long MaxBackupBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public int BackupRetentionCount { get; set; } = 10;
    public string? BackupSecondaryRoot { get; set; }
    public int MonitorIntervalSeconds { get; set; } = 30;
    public bool AutoCleanupOnCritical { get; set; } = true;
    public bool IncludeArtifactsInBackup { get; set; } = true;
    public StorageBackpressurePolicy BackpressurePolicy { get; set; } = StorageBackpressurePolicy.TieredDegrade;
    public int ThrottleCycleDelayMs { get; set; } = 500;
    public int ForecastWindowHours { get; set; } = 24;
    public int ForecastWarningHours { get; set; } = 24;
    public int ForecastCriticalHours { get; set; } = 4;
}

public enum StorageCapacityLevel { Normal, Warning, Critical }

public enum StorageBackpressurePolicy
{
    TieredDegrade = 0,
    FailClosed = 1,
    ThrottleCycle = 2
}

public enum StorageBackpressureDecision
{
    Allow = 0,
    DropNonCriticalArtifacts = 1,
    Throttle = 2,
    Block = 3
}

public sealed record StorageCapacityForecast(
    double BurnRateBytesPerHour,
    double? EstimatedHoursToWarning,
    double? EstimatedHoursToCritical,
    double? EstimatedHoursToFull,
    bool EarlyWarningActive,
    int SampleCount,
    DateTimeOffset ComputedAt);

public sealed record StorageCapacityStatus(
    StorageCapacityLevel Level,
    long AvailableFreeBytes,
    long TotalBytes,
    long DatabaseBytes,
    long ArtifactBytes,
    long BackupBytes,
    bool ArtifactQuotaExceeded,
    bool BackupQuotaExceeded,
    bool ProductionStartAllowed,
    bool ArtifactWritesAllowed,
    DateTimeOffset SampledAt,
    StorageCapacityForecast? Forecast = null,
    StorageBackpressureDecision BackpressureDecision = StorageBackpressureDecision.Allow);
