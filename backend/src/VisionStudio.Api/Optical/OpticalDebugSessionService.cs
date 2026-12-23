using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Optical;

public sealed record OpticalHardwareSnapshot(
    string CameraId,
    CameraSettings CameraSettings,
    string? LightControllerId,
    IReadOnlyList<LightChannelState> LightChannels,
    string? FocusActuatorId,
    double? FocusPositionMm,
    string? PolarizerId,
    PolarizerMode? PolarizerMode,
    double? PolarizerAngleDeg,
    IReadOnlyList<double> ExposureMultipliers,
    DateTimeOffset CapturedAt);

public sealed record OpticalCandidateConfig(
    double ExposureUs,
    double GainDb,
    IReadOnlyList<LightChannelState> LightChannels,
    double? FocusPositionMm = null,
    PolarizerMode? PolarizerMode = null,
    double? PolarizerAngleDeg = null,
    IReadOnlyList<double>? ExposureMultipliers = null);

public sealed record OpticalTrialRecord(
    int TrialIndex,
    string Stage,
    OpticalCandidateConfig Config,
    OpticalEvaluationResult Evaluation,
    bool IsBest,
    bool RequiresManualAction = false,
    string? ManualActionPrompt = null,
    DateTimeOffset RecordedAt = default);

public sealed record OpticalDebugSessionInfo(
    string SessionId,
    string Actor,
    bool AuthorizedDebugMode,
    string CameraId,
    string? LightControllerId,
    string? FocusActuatorId,
    string? PolarizerId,
    bool FocusMotorized,
    bool PolarizerMotorized,
    OpticalHardwareSnapshot Baseline,
    OpticalCandidateConfig Current,
    OpticalTrialRecord? BestTrial,
    IReadOnlyList<OpticalTrialRecord> History,
    bool BaselineRestored,
    string Status,
    string? PendingManualPrompt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record StartOpticalDebugSessionRequest(
    string CameraId,
    string? LightControllerId = null,
    string? FocusActuatorId = null,
    string? PolarizerId = null);

/// <summary>
/// 授权光学调试会话服务：
/// - 强制在 Engineer/DeviceEdit 授权且非生产运行状态下进入；
/// - 持有相机/光源/对焦/偏振设备的独占租约（DeviceLeaseRegistry）与动作意图（DeviceActionAuthorizationService）；
/// - 进入前持久化原始硬件配置快照，支持随时一键恢复原始配置。
/// </summary>
public sealed class OpticalDebugSessionService : IAsyncDisposable
{
    private sealed class SessionEntry
    {
        public required string SessionId { get; init; }
        public required string Actor { get; init; }
        public required DeviceLease Lease { get; init; }
        public required OpticalHardwareSnapshot Baseline { get; init; }
        public required bool FocusMotorized { get; init; }
        public required bool PolarizerMotorized { get; init; }
        public OpticalCandidateConfig Current { get; set; } = null!;
        public OpticalTrialRecord? BestTrial { get; set; }
        public List<OpticalTrialRecord> History { get; } = [];
        public bool BaselineRestored { get; set; }
        public string Status { get; set; } = "Authorized";
        public string? PendingManualPrompt { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly CameraManager _cameras;
    private readonly LightControllerManager _lights;
    private readonly OpticalActuatorRegistry _actuators;
    private readonly DeviceLeaseRegistry _leases;
    private readonly DeviceActionAuthorizationService _authorization;
    private readonly ProductionRuntimeService _production;
    private readonly string _baselineDir;
    private int _disposed;

    public OpticalDebugSessionService(
        CameraManager cameras,
        LightControllerManager lights,
        OpticalActuatorRegistry actuators,
        DeviceLeaseRegistry leases,
        DeviceActionAuthorizationService authorization,
        ProductionRuntimeService production,
        IWebHostEnvironment environment,
        IConfiguration configuration)
    {
        _cameras = cameras;
        _lights = lights;
        _actuators = actuators;
        _leases = leases;
        _authorization = authorization;
        _production = production;
        _baselineDir = Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "optical-tuning", "baselines");
        Directory.CreateDirectory(_baselineDir);
    }

    public IReadOnlyList<OpticalDebugSessionInfo> ListSessions()
        => _sessions.Values.OrderByDescending(s => s.CreatedAt).Select(ToInfo).ToArray();

    public OpticalDebugSessionInfo GetSession(string sessionId)
        => ToInfo(RequireEntry(sessionId));

    public async Task<OpticalDebugSessionInfo> StartAsync(
        StartOpticalDebugSessionRequest request,
        string actor,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.CameraId))
            throw new ApiValidationException("CameraId is required to enter authorized optical debug mode.");

        var cameraId = request.CameraId.Trim();
        _production.EnsureDependencyMutationAllowed("camera", cameraId);
        if (!string.IsNullOrWhiteSpace(request.LightControllerId))
            _production.EnsureDependencyMutationAllowed("device", request.LightControllerId.Trim());

        var camera = _cameras.Require(cameraId);
        var light = !string.IsNullOrWhiteSpace(request.LightControllerId)
            ? _lights.Require(request.LightControllerId.Trim())
            : null;
        var focus = _actuators.FindFocus(request.FocusActuatorId);
        var polarizer = _actuators.FindPolarizer(request.PolarizerId);

        var resources = new List<DeviceLeaseResource>
        {
            new(DeviceLeaseResourceKinds.Camera, cameraId)
        };
        if (light is not null)
            resources.Add(new DeviceLeaseResource(DeviceLeaseResourceKinds.Device, light.Id));
        if (focus is not null)
            resources.Add(new DeviceLeaseResource(DeviceLeaseResourceKinds.Device, focus.Id));
        if (polarizer is not null)
            resources.Add(new DeviceLeaseResource(DeviceLeaseResourceKinds.Device, polarizer.Id));

        var sessionId = Guid.NewGuid().ToString("N");
        var lease = _leases.AcquireOrThrow(
            DeviceLeaseOwner.DebugSession($"optical:{sessionId}"),
            resources,
            $"Enter authorized optical debug mode for camera '{cameraId}'");

        try
        {
            if (camera.State == CameraState.Closed)
                await _cameras.OpenAsync(cameraId, ct);
            if (light is not null && !light.IsConnected)
                await light.ConnectAsync(ct);
            if (focus is not null && !focus.IsConnected)
                await focus.ConnectAsync(ct);
            if (polarizer is not null && !polarizer.IsConnected)
                await polarizer.ConnectAsync(ct);

            var lightStatus = light is not null ? await light.GetStatusAsync(ct) : null;
            var focusStatus = focus is not null ? await focus.GetStatusAsync(ct) : null;
            var polStatus = polarizer is not null ? await polarizer.GetStatusAsync(ct) : null;

            var baseline = new OpticalHardwareSnapshot(
                CameraId: cameraId,
                CameraSettings: camera.Settings,
                LightControllerId: light?.Id,
                LightChannels: lightStatus?.Channels ?? [],
                FocusActuatorId: focus?.Id,
                FocusPositionMm: focusStatus?.PositionMm,
                PolarizerId: polarizer?.Id,
                PolarizerMode: polStatus?.Mode,
                PolarizerAngleDeg: polStatus?.AngleDeg,
                ExposureMultipliers: [1.0],
                CapturedAt: DateTimeOffset.UtcNow);

            await PersistBaselineAsync(sessionId, baseline, ct);

            var current = new OpticalCandidateConfig(
                ExposureUs: baseline.CameraSettings.ExposureUs,
                GainDb: baseline.CameraSettings.GainDb,
                LightChannels: baseline.LightChannels,
                FocusPositionMm: baseline.FocusPositionMm,
                PolarizerMode: baseline.PolarizerMode,
                PolarizerAngleDeg: baseline.PolarizerAngleDeg,
                ExposureMultipliers: [1.0]);

            var entry = new SessionEntry
            {
                SessionId = sessionId,
                Actor = actor,
                Lease = lease,
                Baseline = baseline,
                FocusMotorized = focus?.IsMotorized ?? false,
                PolarizerMotorized = polarizer?.IsMotorized ?? false,
                Current = current,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            _sessions[sessionId] = entry;
            return ToInfo(entry);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<OpticalTrialRecord> ApplyAndEvaluateAsync(
        string sessionId,
        string stage,
        OpticalCandidateConfig candidate,
        OpticalObjectiveWeights? weights = null,
        OpticalRoi? targetRoi = null,
        OpticalRoi? backgroundRoi = null,
        OpticalDefectObservation? defectObservation = null,
        CancellationToken ct = default)
    {
        var entry = RequireEntry(sessionId);
        await entry.Gate.WaitAsync(ct);
        try
        {
            var result = await ApplyAndEvaluateCoreAsync(entry, stage, candidate, weights, targetRoi, backgroundRoi, defectObservation, ct);
            return result;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<OpticalDebugSessionInfo> RestoreBaselineAsync(string sessionId, CancellationToken ct = default)
    {
        var entry = RequireEntry(sessionId);
        await entry.Gate.WaitAsync(ct);
        try
        {
            await ApplyHardwareConfigAsync(
                entry,
                new OpticalCandidateConfig(
                    ExposureUs: entry.Baseline.CameraSettings.ExposureUs,
                    GainDb: entry.Baseline.CameraSettings.GainDb,
                    LightChannels: entry.Baseline.LightChannels,
                    FocusPositionMm: entry.Baseline.FocusPositionMm,
                    PolarizerMode: entry.Baseline.PolarizerMode,
                    PolarizerAngleDeg: entry.Baseline.PolarizerAngleDeg,
                    ExposureMultipliers: entry.Baseline.ExposureMultipliers),
                ct);

            entry.BaselineRestored = true;
            entry.Status = "BaselineRestored";
            entry.PendingManualPrompt = null;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            return ToInfo(entry);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<OpticalDebugSessionInfo> ConfirmManualStepAsync(
        string sessionId,
        double? focusPositionMm,
        PolarizerMode? polarizerMode,
        double? polarizerAngleDeg,
        CancellationToken ct = default)
    {
        var entry = RequireEntry(sessionId);
        await entry.Gate.WaitAsync(ct);
        try
        {
            entry.Current = entry.Current with
            {
                FocusPositionMm = focusPositionMm ?? entry.Current.FocusPositionMm,
                PolarizerMode = polarizerMode ?? entry.Current.PolarizerMode,
                PolarizerAngleDeg = polarizerAngleDeg ?? entry.Current.PolarizerAngleDeg
            };
            entry.PendingManualPrompt = null;
            entry.Status = "Authorized";
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            return ToInfo(entry);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<OpticalDebugSessionInfo> CloseAsync(string sessionId, bool restoreBaseline = false, CancellationToken ct = default)
    {
        if (!_sessions.TryRemove(sessionId, out var entry))
            throw new ApiNotFoundException($"Optical debug session '{sessionId}' not found.");

        await entry.Gate.WaitAsync(ct);
        try
        {
            if (restoreBaseline && !entry.BaselineRestored)
            {
                await ApplyHardwareConfigAsync(
                    entry,
                    new OpticalCandidateConfig(
                        ExposureUs: entry.Baseline.CameraSettings.ExposureUs,
                        GainDb: entry.Baseline.CameraSettings.GainDb,
                        LightChannels: entry.Baseline.LightChannels,
                        FocusPositionMm: entry.Baseline.FocusPositionMm,
                        PolarizerMode: entry.Baseline.PolarizerMode,
                        PolarizerAngleDeg: entry.Baseline.PolarizerAngleDeg,
                        ExposureMultipliers: entry.Baseline.ExposureMultipliers),
                    ct);
                entry.BaselineRestored = true;
            }
            entry.Status = "Closed";
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            return ToInfo(entry);
        }
        finally
        {
            entry.Gate.Release();
            entry.Lease.Dispose();
        }
    }

    internal async Task<OpticalTrialRecord> ApplyAndEvaluateCoreAsync(
        string sessionId,
        string stage,
        OpticalCandidateConfig candidate,
        OpticalObjectiveWeights? weights,
        OpticalRoi? targetRoi,
        OpticalRoi? backgroundRoi,
        OpticalDefectObservation? defectObservation,
        CancellationToken ct)
    {
        var entry = RequireEntry(sessionId);
        return await ApplyAndEvaluateCoreAsync(entry, stage, candidate, weights, targetRoi, backgroundRoi, defectObservation, ct);
    }

    private async Task<OpticalTrialRecord> ApplyAndEvaluateCoreAsync(
        SessionEntry entry,
        string stage,
        OpticalCandidateConfig candidate,
        OpticalObjectiveWeights? weights,
        OpticalRoi? targetRoi,
        OpticalRoi? backgroundRoi,
        OpticalDefectObservation? defectObservation,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (requiresManual, manualPrompt) = await ApplyHardwareConfigAsync(entry, candidate, ct);

        var multipliers = candidate.ExposureMultipliers is { Count: > 0 }
            ? candidate.ExposureMultipliers
            : [1.0];

        using var merged = await CaptureFrameOrHdrAsync(entry, candidate.ExposureUs, multipliers, ct);
        sw.Stop();

        var metrics = OpticalMetricsEvaluator.EvaluateImage(merged, sw.Elapsed.TotalMilliseconds, targetRoi, backgroundRoi);
        var eval = OpticalObjectiveScorer.Score(metrics, weights, defectObservation);

        var isBest = entry.BestTrial is null
            || (eval.PassesConstraints && !entry.BestTrial.Evaluation.PassesConstraints)
            || (eval.PassesConstraints == entry.BestTrial.Evaluation.PassesConstraints
                && eval.CompositeScore > entry.BestTrial.Evaluation.CompositeScore);

        var trial = new OpticalTrialRecord(
            TrialIndex: entry.History.Count + 1,
            Stage: stage,
            Config: candidate,
            Evaluation: eval,
            IsBest: isBest,
            RequiresManualAction: requiresManual,
            ManualActionPrompt: manualPrompt,
            RecordedAt: DateTimeOffset.UtcNow);

        entry.History.Add(trial);
        if (isBest)
            entry.BestTrial = trial;
        entry.Current = candidate;
        entry.BaselineRestored = false;
        entry.PendingManualPrompt = manualPrompt;
        entry.Status = requiresManual ? "AwaitingManualConfirmation" : "Authorized";
        entry.UpdatedAt = DateTimeOffset.UtcNow;

        return trial;
    }

    private async Task<(bool RequiresManual, string? Prompt)> ApplyHardwareConfigAsync(
        SessionEntry entry,
        OpticalCandidateConfig candidate,
        CancellationToken ct)
    {
        var deviceIds = new List<string>();
        if (entry.Baseline.LightControllerId is not null) deviceIds.Add(entry.Baseline.LightControllerId);
        if (entry.Baseline.FocusActuatorId is not null) deviceIds.Add(entry.Baseline.FocusActuatorId);
        if (entry.Baseline.PolarizerId is not null) deviceIds.Add(entry.Baseline.PolarizerId);

        using var commandScope = DeviceCommandOwnership.Enter(entry.Lease);
        using var intent = _authorization.BeginManualIntent(
            "optical.debug.apply",
            deviceIds,
            [],
            [entry.Baseline.CameraId]);

        try
        {
            var cam = _cameras.Require(entry.Baseline.CameraId);
            var nextSettings = (cam.Settings with
            {
                ExposureUs = candidate.ExposureUs,
                GainDb = candidate.GainDb
            }).Normalize();
            await _cameras.ApplySettingsAsync(entry.Baseline.CameraId, nextSettings, ct);

            if (entry.Baseline.LightControllerId is { } lightId && candidate.LightChannels.Count > 0)
            {
                await _lights.ApplyChannelsAsync(lightId, candidate.LightChannels, ct);
            }

            string? manualPrompt = null;
            bool requiresManual = false;

            if (candidate.FocusPositionMm.HasValue)
            {
                var focus = _actuators.FindFocus(entry.Baseline.FocusActuatorId);
                if (focus is not null && focus.IsMotorized)
                {
                    await focus.MoveToAsync(candidate.FocusPositionMm.Value, ct);
                }
                else if (Math.Abs(candidate.FocusPositionMm.Value - (entry.Current.FocusPositionMm ?? 0)) > 1e-3)
                {
                    requiresManual = true;
                    manualPrompt = $"请手动将镜头对焦位置调节至 {candidate.FocusPositionMm.Value:F2} mm 后确认继续。";
                }
            }

            if (candidate.PolarizerMode.HasValue || candidate.PolarizerAngleDeg.HasValue)
            {
                var pol = _actuators.FindPolarizer(entry.Baseline.PolarizerId);
                var mode = candidate.PolarizerMode ?? PolarizerMode.LinearAngle;
                var angle = candidate.PolarizerAngleDeg ?? 0.0;
                if (pol is not null && pol.IsMotorized)
                {
                    await pol.SetPolarizationAsync(mode, angle, ct);
                }
                else if (candidate.PolarizerAngleDeg != entry.Current.PolarizerAngleDeg || candidate.PolarizerMode != entry.Current.PolarizerMode)
                {
                    requiresManual = true;
                    manualPrompt = string.IsNullOrEmpty(manualPrompt)
                        ? $"请手动调整偏振配置为 {mode} ({angle:F0}°) 后确认继续。"
                        : $"{manualPrompt} 同时调整偏振为 {mode} ({angle:F0}°)。";
                }
            }

            intent.Complete();
            return (requiresManual, manualPrompt);
        }
        catch (Exception ex)
        {
            intent.MarkUnknown($"optical hardware apply failed: {ex.Message}");
            throw;
        }
    }

    private async Task<Mat> CaptureFrameOrHdrAsync(
        SessionEntry entry,
        double baseExposureUs,
        IReadOnlyList<double> multipliers,
        CancellationToken ct)
    {
        var cameraId = entry.Baseline.CameraId;
        var cam = _cameras.Require(cameraId);
        var frames = new List<Mat>(multipliers.Count);
        try
        {
            foreach (var mult in multipliers)
            {
                if (multipliers.Count > 1)
                {
                    var expSettings = (cam.Settings with { ExposureUs = baseExposureUs * mult }).Normalize();
                    await _cameras.ApplySettingsAsync(cameraId, expSettings, ct);
                }

                if (cam.State != CameraState.Streaming)
                    await _cameras.StartAsync(cameraId, ct);

                if (cam.Settings.TriggerMode == CameraTriggerMode.Software)
                    await cam.ExecuteSoftwareTriggerAsync(ct);

                using var frame = await cam.GrabAsync(TimeSpan.FromSeconds(5), ct);
                frames.Add(frame.DetachImage());
            }

            if (frames.Count == 1)
            {
                var single = frames[0];
                frames.Clear();
                return single;
            }

            return OpticalMetricsEvaluator.MergeMultiExposureHdr(frames);
        }
        finally
        {
            foreach (var f in frames) f.Dispose();
            if (multipliers.Count > 1)
            {
                var restoreBase = (cam.Settings with { ExposureUs = baseExposureUs }).Normalize();
                // 调试结束后尽力恢复基准曝光；相机掉线时不应让正常返回变异常。
                try { await _cameras.ApplySettingsAsync(cameraId, restoreBase, ct); } catch { /* best-effort: 曝光恢复失败不覆盖调试结果 */ }
            }
        }
    }

    private async Task PersistBaselineAsync(string sessionId, OpticalHardwareSnapshot baseline, CancellationToken ct)
    {
        var path = Path.Combine(_baselineDir, $"{sessionId}.json");
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, baseline, JsonOptions, ct);
    }

    private SessionEntry RequireEntry(string sessionId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _sessions.TryGetValue(sessionId, out var entry)
            ? entry
            : throw new ApiNotFoundException($"Optical debug session '{sessionId}' not found.");
    }

    private static OpticalDebugSessionInfo ToInfo(SessionEntry entry) => new(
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
        UpdatedAt: entry.UpdatedAt);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var entry in _sessions.Values)
        {
            try { entry.Lease.Dispose(); } catch { /* best-effort: 设备租约释放失败不阻断其余会话清理 */ }
            entry.Gate.Dispose();
        }
        _sessions.Clear();
        await Task.CompletedTask;
    }
}
