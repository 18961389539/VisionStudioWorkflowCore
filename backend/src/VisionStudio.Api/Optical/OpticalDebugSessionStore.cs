using System.Collections.Concurrent;
using System.Text.Json;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Optical;

internal sealed record ManualRequirement(bool RequiresManual, string? Prompt);

internal sealed class PendingManualStep
{
    public required string Stage { get; init; }
    public required OpticalCandidateConfig Config { get; init; }
    public required string Prompt { get; init; }
    public OpticalObjectiveWeights? Weights { get; init; }
    public OpticalRoi? TargetRoi { get; init; }
    public OpticalRoi? BackgroundRoi { get; init; }
    public OpticalDefectObservation? DefectObservation { get; init; }
}

internal sealed class SessionEntry
{
    public required string SessionId { get; init; }
    public required string Actor { get; init; }
    public required DeviceLease Lease { get; init; }
    public required OpticalHardwareSnapshot Baseline { get; init; }
    public required bool FocusMotorized { get; init; }
    public required bool PolarizerMotorized { get; init; }
    public OpticalCandidateConfig Current { get; set; } = null!;
    public OpticalHardwareReadback? HardwareReadback { get; set; }
    public PendingManualStep? PendingStep { get; set; }
    public OpticalTrialRecord? BestTrial { get; set; }
    public List<OpticalTrialRecord> History { get; } = [];
    public bool BaselineRestored { get; set; }
    public string Status { get; set; } = "Authorized";
    public string? PendingManualPrompt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

internal sealed class OpticalDebugSessionStore : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly string _baselineDir;
    private int _disposed;

    public OpticalDebugSessionStore(string baselineDir)
    {
        _baselineDir = baselineDir;
        Directory.CreateDirectory(_baselineDir);
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(IsDisposed, this);

    public IReadOnlyList<OpticalDebugSessionInfo> ListSessions()
        => _sessions.Values.OrderByDescending(s => s.CreatedAt).Select(ToInfo).ToArray();

    public OpticalDebugSessionInfo GetSession(string sessionId)
        => ToInfo(RequireEntry(sessionId));

    public SessionEntry RequireEntry(string sessionId)
    {
        ThrowIfDisposed();
        return _sessions.TryGetValue(sessionId, out var entry)
            ? entry
            : throw new ApiNotFoundException($"Optical debug session '{sessionId}' not found.");
    }

    public bool TryGetEntry(string sessionId, out SessionEntry? entry)
        => _sessions.TryGetValue(sessionId, out entry);

    public void Add(SessionEntry entry)
        => _sessions[entry.SessionId] = entry;

    public bool TryRemove(string sessionId, SessionEntry entry)
        => _sessions.TryRemove(new KeyValuePair<string, SessionEntry>(sessionId, entry));

    public async Task PersistBaselineAsync(string sessionId, OpticalHardwareSnapshot baseline, CancellationToken ct)
    {
        var path = Path.Combine(_baselineDir, $"{sessionId}.json");
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, baseline, JsonOptions, ct);
    }

    public static OpticalDebugSessionInfo ToInfo(SessionEntry entry) => new(
        SessionId: entry.SessionId,
        Actor: entry.Actor,
        AuthorizedDebugMode: true,
        CameraId: entry.Baseline.CameraId,
        LightControllerId: entry.Baseline.LightControllerId,
        FocusActuatorId: entry.Baseline.FocusActuatorId,
        PolarizerId: entry.Baseline.PolarizerId,
        FocusMotorized: entry.FocusMotorized,
        PolarizerMotorized: entry.PolarizerMotorized,
        Baseline: entry.Baseline,
        Current: entry.Current,
        BestTrial: entry.BestTrial,
        History: entry.History.ToArray(),
        BaselineRestored: entry.BaselineRestored,
        Status: entry.Status,
        PendingManualPrompt: entry.PendingManualPrompt,
        CreatedAt: entry.CreatedAt,
        UpdatedAt: entry.UpdatedAt,
        PendingConfig: entry.PendingStep?.Config,
        HardwareReadback: entry.HardwareReadback,
        LastError: entry.LastError);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        foreach (var entry in _sessions.Values)
        {
            try { entry.Lease.Dispose(); } catch { /* best-effort: 设备租约释放失败不阻断其余会话清理 */ }
            entry.Gate.Dispose();
        }
        _sessions.Clear();
        return ValueTask.CompletedTask;
    }
}
