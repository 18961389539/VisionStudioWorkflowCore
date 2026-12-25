using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

public sealed class StorageCapacityService
{
    private readonly string _contentRoot;
    private readonly string _dataRoot;
    private readonly string _artifactRoot;
    private readonly string _backupRoot;
    private readonly SqliteMetadataDatabase _database;
    private readonly IOptionsMonitor<StorageMaintenanceOptions> _optionsSource;
    private readonly StorageCapacityForecaster _forecaster = new();
    /// <summary>每次访问都取当前值（2026-12-01）：现场调容量阈值后无需重启即可生效。</summary>
    private StorageMaintenanceOptions _options => _optionsSource.CurrentValue;
    private StorageCapacityStatus? _last;
    private long _artifactReservations;

    public StorageCapacityService(IWebHostEnvironment env, SqliteMetadataDatabase database, IOptionsMonitor<StorageMaintenanceOptions> options)
    {
        // R05：容量核算必须跟随实际数据根（VISIONSTUDIO_DATA_ROOT），否则发布后数据目录在包外时
        // 会量错卷、量错占用（甚至把整个打包目录算进来）。与 StorageBackupService/媒体服务同源。
        _dataRoot = database.DataRoot;
        _contentRoot = _dataRoot;
        _artifactRoot = Path.Combine(_dataRoot, "artifacts");
        _backupRoot = Path.Combine(_dataRoot, "backups");
        _database = database;
        _optionsSource = options;
        Directory.CreateDirectory(_artifactRoot);
        Directory.CreateDirectory(_backupRoot);
    }

    public StorageCapacityStatus? LastStatus => Volatile.Read(ref _last);

    /// <summary>只读卷剩余空间，不扫描产物目录。执行入口用它做周期级磁盘闸门。</summary>
    public long? TryReadAvailableFreeBytes()
    {
        try
        {
            var root = Path.GetPathRoot(_contentRoot);
            if (string.IsNullOrWhiteSpace(root)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public Task<StorageCapacityStatus> RefreshAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var drive = new DriveInfo(Path.GetPathRoot(_contentRoot)!);
        var available = drive.AvailableFreeSpace;
        var pendingArtifactReservations = Interlocked.Read(ref _artifactReservations);
        var artifactBytes = DirectoryBytes(_artifactRoot) + Math.Max(0, pendingArtifactReservations);
        var backupBytes = DirectoryBytes(_backupRoot);
        static long FileBytes(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
        var databaseBytes = FileBytes(_database.DatabasePath) + FileBytes(_database.DatabasePath + "-wal") + FileBytes(_database.DatabasePath + "-shm");
        var artifactQuota = _options.MaxArtifactBytes > 0 && artifactBytes >= _options.MaxArtifactBytes;
        var backupQuota = _options.MaxBackupBytes > 0 && backupBytes >= _options.MaxBackupBytes;
        var now = DateTimeOffset.UtcNow;
        _forecaster.RecordSample(now, available, databaseBytes + artifactBytes + backupBytes,
            TimeSpan.FromHours(Math.Max(1, _options.ForecastWindowHours)));
        var forecast = _forecaster.ComputeForecast(
            available, _options.WarningFreeBytes, _options.CriticalFreeBytes, _options.ForecastWarningHours, now);

        var level = available <= _options.CriticalFreeBytes || artifactQuota
            ? StorageCapacityLevel.Critical
            : available <= _options.WarningFreeBytes || backupQuota
                ? StorageCapacityLevel.Warning
                : StorageCapacityLevel.Normal;
        var decision = EvaluateBackpressure(level, forecast, isCriticalArtifact: false);
        var productionAllowed = _options.BackpressurePolicy == StorageBackpressurePolicy.FailClosed
            ? level == StorageCapacityLevel.Normal
            : level != StorageCapacityLevel.Critical;
        var status = new StorageCapacityStatus(
            level, available, drive.TotalSize, databaseBytes, artifactBytes, backupBytes,
            artifactQuota, backupQuota,
            productionAllowed,
            available > _options.CriticalFreeBytes && !artifactQuota,
            now,
            forecast,
            decision);
        Volatile.Write(ref _last, status);
        return Task.FromResult(status);
    }

    public StorageBackpressureDecision EvaluateBackpressure(bool isCriticalArtifact = false)
    {
        var current = LastStatus;
        if (current is null) return StorageBackpressureDecision.Allow;
        return EvaluateBackpressure(current.Level, current.Forecast, isCriticalArtifact);
    }

    private StorageBackpressureDecision EvaluateBackpressure(
        StorageCapacityLevel level,
        StorageCapacityForecast? forecast,
        bool isCriticalArtifact)
    {
        return _options.BackpressurePolicy switch
        {
            StorageBackpressurePolicy.FailClosed => level == StorageCapacityLevel.Normal
                ? StorageBackpressureDecision.Allow
                : StorageBackpressureDecision.Block,
            StorageBackpressurePolicy.ThrottleCycle => level == StorageCapacityLevel.Critical
                ? StorageBackpressureDecision.Block
                : level == StorageCapacityLevel.Warning || forecast?.EarlyWarningActive == true
                    ? StorageBackpressureDecision.Throttle
                    : StorageBackpressureDecision.Allow,
            _ => level == StorageCapacityLevel.Critical
                ? (isCriticalArtifact ? StorageBackpressureDecision.Block : StorageBackpressureDecision.DropNonCriticalArtifacts)
                : (level == StorageCapacityLevel.Warning || forecast?.EarlyWarningActive == true) && !isCriticalArtifact
                    ? StorageBackpressureDecision.DropNonCriticalArtifacts
                    : StorageBackpressureDecision.Allow
        };
    }

    public void RecordForecastSample(DateTimeOffset timestamp, long availableFreeBytes, long trackedUsedBytes)
        => _forecaster.RecordSample(timestamp, availableFreeBytes, trackedUsedBytes,
            TimeSpan.FromHours(Math.Max(1, _options.ForecastWindowHours)));

    public StorageCapacityForecast GetForecast(long availableFreeBytes)
        => _forecaster.ComputeForecast(
            availableFreeBytes, _options.WarningFreeBytes, _options.CriticalFreeBytes, _options.ForecastWarningHours, DateTimeOffset.UtcNow);

    public async Task EnsureProductionStartAllowedAsync(CancellationToken ct = default)
    {
        var status = await RefreshAsync(ct);
        if (!status.ProductionStartAllowed)
            throw new ApiUnavailableException($"Storage capacity is critical: {status.AvailableFreeBytes / 1024 / 1024} MiB free, artifacts {status.ArtifactBytes / 1024 / 1024} MiB.");
    }

    public bool CanPersistArtifact(long incomingBytes, bool isCriticalArtifact = false)
    {
        var current = LastStatus;
        if (current is null) return true;
        var decision = EvaluateBackpressure(current.Level, current.Forecast, isCriticalArtifact);
        if (decision is StorageBackpressureDecision.Block or StorageBackpressureDecision.DropNonCriticalArtifacts)
            return false;
        if (!current.ArtifactWritesAllowed) return false;
        var reserved = Interlocked.Read(ref _artifactReservations);
        if (_options.MaxArtifactBytes > 0 && current.ArtifactBytes + reserved + incomingBytes > _options.MaxArtifactBytes) return false;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_contentRoot)!);
            if (drive.AvailableFreeSpace - incomingBytes <= _options.CriticalFreeBytes) return false;
        }
        catch (IOException) { return false; }
        Interlocked.Add(ref _artifactReservations, Math.Max(0, incomingBytes));
        return true;
    }

    public void ReleaseArtifactReservation(long bytes)
    {
        if (bytes <= 0) return;
        var after = Interlocked.Add(ref _artifactReservations, -bytes);
        if (after < 0) Interlocked.Exchange(ref _artifactReservations, 0);
    }

    public async Task EnsureBackupCapacityAsync(long estimatedBytes, CancellationToken ct = default)
    {
        var status = await RefreshAsync(ct);
        if (status.AvailableFreeBytes - Math.Max(estimatedBytes, 0) <= _options.CriticalFreeBytes)
            throw new ApiUnavailableException("Not enough free disk space to create a safe backup while preserving the critical free-space reserve.");
        if (_options.MaxBackupBytes > 0 && status.BackupBytes + Math.Max(estimatedBytes, 0) > _options.MaxBackupBytes)
            throw new ApiConflictException("Backup quota would be exceeded. Delete older backups before creating another backup.");
    }

    public async Task MaintainDatabaseAsync(CancellationToken ct = default)
    {
        try
        {
            await using var conn = await _database.OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA optimize;";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort periodic WAL checkpoint & query planner optimization
        }
    }

    private static long DirectoryBytes(string root)
    {
        if (!Directory.Exists(root)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch (IOException) { /* 单个文件被占用/消失：跳过 */ }
                catch (UnauthorizedAccessException) { /* 单个文件无权限：跳过 */ }
            }
        }
        catch (IOException) { /* 目录枚举失败：返回已统计部分 */ }
        catch (UnauthorizedAccessException) { /* 目录无权限：返回已统计部分 */ }
        return total;
    }
}
