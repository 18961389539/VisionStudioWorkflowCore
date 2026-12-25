using System.Globalization;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Optical;

/// <summary>
/// 授权光学调试会话服务：
/// - 强制在 Engineer/DeviceEdit 授权且非生产运行状态下进入；
/// - 持有相机/光源/对焦/偏振设备的独占租约（DeviceLeaseRegistry）与动作意图（DeviceActionAuthorizationService）；
/// - 进入前持久化原始硬件配置快照，支持随时一键恢复原始配置；
/// - 待执行配置（PendingConfig）、设备回读（HardwareReadback）和有效试验（History/BestTrial）严格分离。
/// </summary>
public sealed class OpticalDebugSessionService : IAsyncDisposable
{
    private static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultRestoreTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultStabilizationDelay = TimeSpan.FromMilliseconds(120);

    private readonly CameraManager _cameras;
    private readonly LightControllerManager _lights;
    private readonly OpticalActuatorRegistry _actuators;
    private readonly DeviceLeaseRegistry _leases;
    private readonly ProductionRuntimeService _production;
    private readonly OpticalDebugSessionStore _store;
    private readonly OpticalTrialEvaluator _evaluator;
    private readonly OpticalManualStepCoordinator _manualCoordinator;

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
        _production = production;

        var baselineDir = Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "optical-tuning", "baselines");
        var operationTimeout = ResolveDuration(configuration, "OpticalTuning:OperationTimeoutMs", DefaultOperationTimeout);
        var restoreTimeout = ResolveDuration(configuration, "OpticalTuning:RestoreTimeoutMs", DefaultRestoreTimeout);
        var stabilizationDelay = ResolveDuration(configuration, "OpticalTuning:StabilizationDelayMs", DefaultStabilizationDelay);

        _store = new OpticalDebugSessionStore(baselineDir);
        var hardware = new OpticalHardwareApplier(cameras, lights, actuators, authorization, stabilizationDelay);
        _evaluator = new OpticalTrialEvaluator(hardware, operationTimeout, restoreTimeout);
        _manualCoordinator = new OpticalManualStepCoordinator(hardware, _evaluator, operationTimeout);
    }

    public IReadOnlyList<OpticalDebugSessionInfo> ListSessions()
        => _store.ListSessions();

    public OpticalDebugSessionInfo GetSession(string sessionId)
        => _store.GetSession(sessionId);

    public async Task<OpticalDebugSessionInfo> StartAsync(
        StartOpticalDebugSessionRequest request,
        string actor,
        CancellationToken ct = default)
    {
        _store.ThrowIfDisposed();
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

            var capturedAt = DateTimeOffset.UtcNow;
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
                CapturedAt: capturedAt);

            await _store.PersistBaselineAsync(sessionId, baseline, ct);

            var current = new OpticalCandidateConfig(
                ExposureUs: baseline.CameraSettings.ExposureUs,
                GainDb: baseline.CameraSettings.GainDb,
                LightChannels: baseline.LightChannels,
                FocusPositionMm: baseline.FocusPositionMm,
                PolarizerMode: baseline.PolarizerMode,
                PolarizerAngleDeg: baseline.PolarizerAngleDeg,
                ExposureMultipliers: [1.0]);

            var readback = new OpticalHardwareReadback(
                CameraId: cameraId,
                CameraSettings: camera.Settings,
                CameraConnected: camera.State is CameraState.Open or CameraState.Streaming,
                LightControllerId: light?.Id,
                LightChannels: lightStatus?.Channels ?? [],
                LightConnected: light is null ? null : lightStatus?.Connected ?? light.IsConnected,
                FocusActuatorId: focus?.Id,
                FocusPositionMm: focusStatus?.PositionMm,
                FocusConnected: focus is null ? null : focusStatus?.Connected ?? focus.IsConnected,
                PolarizerId: polarizer?.Id,
                PolarizerMode: polStatus?.Mode,
                PolarizerAngleDeg: polStatus?.AngleDeg,
                PolarizerConnected: polarizer is null ? null : polStatus?.Connected ?? polarizer.IsConnected,
                ReadAt: capturedAt);

            var entry = new SessionEntry
            {
                SessionId = sessionId,
                Actor = actor,
                Lease = lease,
                Baseline = baseline,
                FocusMotorized = focus?.IsMotorized ?? false,
                PolarizerMotorized = polarizer?.IsMotorized ?? false,
                Current = current,
                HardwareReadback = readback,
                CreatedAt = capturedAt,
                UpdatedAt = capturedAt
            };

            _store.Add(entry);
            return OpticalDebugSessionStore.ToInfo(entry);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<OpticalTrialOutcome> ApplyAndEvaluateAsync(
        string sessionId,
        string stage,
        OpticalCandidateConfig candidate,
        OpticalObjectiveWeights? weights = null,
        OpticalRoi? targetRoi = null,
        OpticalRoi? backgroundRoi = null,
        OpticalDefectObservation? defectObservation = null,
        CancellationToken ct = default)
    {
        var entry = _store.RequireEntry(sessionId);
        await entry.Gate.WaitAsync(ct);
        try
        {
            return await _evaluator.ApplyAndEvaluateCoreAsync(entry, stage, candidate, weights, targetRoi, backgroundRoi, defectObservation, ct);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<OpticalDebugSessionInfo> RestoreBaselineAsync(string sessionId, CancellationToken ct = default)
    {
        var entry = _store.RequireEntry(sessionId);
        await entry.Gate.WaitAsync(ct);
        try
        {
            return await _evaluator.RestoreBaselineCoreAsync(entry, ct);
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
        var entry = _store.RequireEntry(sessionId);
        await entry.Gate.WaitAsync(ct);
        try
        {
            return await _manualCoordinator.ConfirmManualStepAsync(entry, focusPositionMm, polarizerMode, polarizerAngleDeg, ct);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<OpticalDebugSessionInfo> CloseAsync(string sessionId, bool restoreBaseline = false, CancellationToken ct = default)
    {
        if (!_store.TryGetEntry(sessionId, out var entry) || entry is null)
            throw new ApiNotFoundException($"Optical debug session '{sessionId}' not found.");

        await entry.Gate.WaitAsync(ct);
        var closed = false;
        try
        {
            if (restoreBaseline && !entry.BaselineRestored)
                await _evaluator.RestoreBaselineCoreAsync(entry, ct);

            entry.PendingStep = null;
            entry.PendingManualPrompt = null;
            entry.Status = "Closed";
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            _store.TryRemove(sessionId, entry);
            closed = true;
            return OpticalDebugSessionStore.ToInfo(entry);
        }
        finally
        {
            entry.Gate.Release();
            if (closed)
            {
                try { entry.Lease.Dispose(); } catch { /* best-effort: 设备租约释放失败不阻断会话关闭 */ }
            }
        }
    }

    internal async Task<OpticalTrialOutcome> ApplyAndEvaluateCoreAsync(
        string sessionId,
        string stage,
        OpticalCandidateConfig candidate,
        OpticalObjectiveWeights? weights,
        OpticalRoi? targetRoi,
        OpticalRoi? backgroundRoi,
        OpticalDefectObservation? defectObservation,
        CancellationToken ct)
    {
        var entry = _store.RequireEntry(sessionId);
        return await _evaluator.ApplyAndEvaluateCoreAsync(entry, stage, candidate, weights, targetRoi, backgroundRoi, defectObservation, ct);
    }

    public ValueTask DisposeAsync()
        => _store.DisposeAsync();

    private static TimeSpan ResolveDuration(IConfiguration configuration, string key, TimeSpan fallback)
    {
        var raw = configuration[key];
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) && milliseconds > 0
            ? TimeSpan.FromMilliseconds(milliseconds)
            : fallback;
    }
}
