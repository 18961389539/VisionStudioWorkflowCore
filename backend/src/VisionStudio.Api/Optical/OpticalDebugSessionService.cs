using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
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

/// <summary>实际从硬件读回的配置；与待执行配置和已确认的有效试验分开保存。</summary>
public sealed record OpticalHardwareReadback(
    string CameraId,
    CameraSettings CameraSettings,
    bool CameraConnected,
    string? LightControllerId,
    IReadOnlyList<LightChannelState> LightChannels,
    bool? LightConnected,
    string? FocusActuatorId,
    double? FocusPositionMm,
    bool? FocusConnected,
    string? PolarizerId,
    PolarizerMode? PolarizerMode,
    double? PolarizerAngleDeg,
    bool? PolarizerConnected,
    DateTimeOffset ReadAt);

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
    DateTimeOffset RecordedAt,
    bool RequiresManualAction = false,
    string? ManualActionPrompt = null);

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
    DateTimeOffset UpdatedAt,
    OpticalCandidateConfig? PendingConfig = null,
    OpticalHardwareReadback? HardwareReadback = null,
    string? LastError = null);

/// <summary>一次评估尝试的结果：手动暂停时 Trial 为空且不写入历史/最佳试验。</summary>
public sealed record OpticalTrialOutcome(
    OpticalTrialRecord? Trial,
    bool RequiresManualAction,
    string? ManualActionPrompt,
    OpticalCandidateConfig? PendingConfig,
    OpticalDebugSessionInfo Session);

public sealed record StartOpticalDebugSessionRequest(
    string CameraId,
    string? LightControllerId = null,
    string? FocusActuatorId = null,
    string? PolarizerId = null);

/// <summary>
/// 授权光学调试会话服务：
/// - 强制在 Engineer/DeviceEdit 授权且非生产运行状态下进入；
/// - 持有相机/光源/对焦/偏振设备的独占租约（DeviceLeaseRegistry）与动作意图（DeviceActionAuthorizationService）；
/// - 进入前持久化原始硬件配置快照，支持随时一键恢复原始配置；
/// - 待执行配置（PendingConfig）、设备回读（HardwareReadback）和有效试验（History/BestTrial）严格分离。
/// </summary>
public sealed class OpticalDebugSessionService : IAsyncDisposable
{
    private sealed record ManualRequirement(bool RequiresManual, string? Prompt);

    private sealed class PendingManualStep
    {
        public required string Stage { get; init; }
        public required OpticalCandidateConfig Config { get; init; }
        public required string Prompt { get; init; }
        public OpticalObjectiveWeights? Weights { get; init; }
        public OpticalRoi? TargetRoi { get; init; }
        public OpticalRoi? BackgroundRoi { get; init; }
        public OpticalDefectObservation? DefectObservation { get; init; }
    }

    private sealed class SessionEntry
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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultRestoreTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultStabilizationDelay = TimeSpan.FromMilliseconds(120);
    private const double FocusToleranceMm = 0.05;
    private const double PolarizerAngleToleranceDeg = 0.5;

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly CameraManager _cameras;
    private readonly LightControllerManager _lights;
    private readonly OpticalActuatorRegistry _actuators;
    private readonly DeviceLeaseRegistry _leases;
    private readonly DeviceActionAuthorizationService _authorization;
    private readonly ProductionRuntimeService _production;
    private readonly string _baselineDir;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _restoreTimeout;
    private readonly TimeSpan _stabilizationDelay;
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
        _operationTimeout = ResolveDuration(configuration, "OpticalTuning:OperationTimeoutMs", DefaultOperationTimeout);
        _restoreTimeout = ResolveDuration(configuration, "OpticalTuning:RestoreTimeoutMs", DefaultRestoreTimeout);
        _stabilizationDelay = ResolveDuration(configuration, "OpticalTuning:StabilizationDelayMs", DefaultStabilizationDelay);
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

            await PersistBaselineAsync(sessionId, baseline, ct);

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

            _sessions[sessionId] = entry;
            return ToInfo(entry);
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
        var entry = RequireEntry(sessionId);
        await entry.Gate.WaitAsync(ct);
        try
        {
            return await ApplyAndEvaluateCoreAsync(entry, stage, candidate, weights, targetRoi, backgroundRoi, defectObservation, ct);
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
            return await RestoreBaselineCoreAsync(entry, ct);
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
            var pending = entry.PendingStep
                ?? throw new ApiConflictException("No manual adjustment step is awaiting confirmation.");

            var confirmed = NormalizeCandidate(pending.Config with
            {
                FocusPositionMm = focusPositionMm ?? pending.Config.FocusPositionMm,
                PolarizerMode = polarizerMode ?? pending.Config.PolarizerMode,
                PolarizerAngleDeg = polarizerAngleDeg ?? pending.Config.PolarizerAngleDeg
            });

            try
            {
                await WithTimeoutAsync(_operationTimeout, "confirm-manual", async token =>
                {
                    var (manual, readback) = await ApplyHardwareConfigAsync(entry, confirmed, acknowledgeManual: true, token);
                    if (manual.RequiresManual)
                        throw new ApiConflictException(manual.Prompt ?? "Manual adjustment could not be confirmed.");

                    entry.HardwareReadback = readback with
                    {
                        FocusPositionMm = IsManualFocus(entry) ? confirmed.FocusPositionMm ?? readback.FocusPositionMm : readback.FocusPositionMm,
                        PolarizerMode = IsManualPolarizer(entry) ? confirmed.PolarizerMode ?? readback.PolarizerMode : readback.PolarizerMode,
                        PolarizerAngleDeg = IsManualPolarizer(entry) ? confirmed.PolarizerAngleDeg ?? readback.PolarizerAngleDeg : readback.PolarizerAngleDeg
                    };

                    await DiscardBufferedFramesAndStabilizeAsync(entry, token);
                    await CaptureEvaluateAndRecordCoreAsync(
                        entry,
                        confirmed,
                        pending.Stage,
                        pending.Weights,
                        pending.TargetRoi,
                        pending.BackgroundRoi,
                        pending.DefectObservation,
                        token);
                    return true;
                }, ct);

                return ToInfo(entry);
            }
            catch (Exception ex)
            {
                entry.Status = "AwaitingManualConfirmation";
                entry.PendingManualPrompt = pending.Prompt;
                entry.PendingStep = pending;
                entry.LastError = ex.Message;
                entry.UpdatedAt = DateTimeOffset.UtcNow;
                if (ex is ApiProblemException) throw;
                if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
                throw new ApiUnavailableException($"Manual confirmation capture failed: {ex.Message}", ex);
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<OpticalDebugSessionInfo> CloseAsync(string sessionId, bool restoreBaseline = false, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry))
            throw new ApiNotFoundException($"Optical debug session '{sessionId}' not found.");

        await entry.Gate.WaitAsync(ct);
        var closed = false;
        try
        {
            if (restoreBaseline && !entry.BaselineRestored)
                await RestoreBaselineCoreAsync(entry, ct);

            entry.PendingStep = null;
            entry.PendingManualPrompt = null;
            entry.Status = "Closed";
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            _sessions.TryRemove(new KeyValuePair<string, SessionEntry>(sessionId, entry));
            closed = true;
            return ToInfo(entry);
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
        var entry = RequireEntry(sessionId);
        return await ApplyAndEvaluateCoreAsync(entry, stage, candidate, weights, targetRoi, backgroundRoi, defectObservation, ct);
    }

    private async Task<OpticalTrialOutcome> ApplyAndEvaluateCoreAsync(
        SessionEntry entry,
        string stage,
        OpticalCandidateConfig candidate,
        OpticalObjectiveWeights? weights,
        OpticalRoi? targetRoi,
        OpticalRoi? backgroundRoi,
        OpticalDefectObservation? defectObservation,
        CancellationToken ct)
    {
        if (entry.PendingStep is not null)
            throw new ApiConflictException("A manual adjustment step is pending confirmation. Confirm it before evaluating another candidate.");

        var normalized = NormalizeCandidate(candidate);

        (ManualRequirement Manual, OpticalHardwareReadback Readback) applied;
        try
        {
            applied = await WithTimeoutAsync(
                _operationTimeout,
                "apply-hardware",
                token => ApplyHardwareConfigAsync(entry, normalized, acknowledgeManual: false, token),
                ct);
        }
        catch (Exception ex)
        {
            entry.Status = "ApplyFailed";
            entry.LastError = ex.Message;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            if (ex is ApiProblemException) throw;
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw new ApiUnavailableException($"Optical hardware apply failed: {ex.Message}", ex);
        }

        entry.HardwareReadback = applied.Readback;
        entry.BaselineRestored = false;
        entry.UpdatedAt = DateTimeOffset.UtcNow;

        if (applied.Manual.RequiresManual)
        {
            var prompt = applied.Manual.Prompt ?? "Manual optical adjustment is required before capture.";
            entry.PendingStep = new PendingManualStep
            {
                Stage = stage,
                Config = normalized,
                Prompt = prompt,
                Weights = weights,
                TargetRoi = targetRoi,
                BackgroundRoi = backgroundRoi,
                DefectObservation = defectObservation
            };
            entry.PendingManualPrompt = prompt;
            entry.Status = "AwaitingManualConfirmation";
            entry.LastError = null;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            return new OpticalTrialOutcome(
                Trial: null,
                RequiresManualAction: true,
                ManualActionPrompt: prompt,
                PendingConfig: normalized,
                Session: ToInfo(entry));
        }

        try
        {
            return await CaptureEvaluateAndRecordCoreAsync(
                entry,
                normalized,
                stage,
                weights,
                targetRoi,
                backgroundRoi,
                defectObservation,
                ct);
        }
        catch (Exception ex)
        {
            entry.Status = "EvaluationFailed";
            entry.LastError = ex.Message;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            if (ex is ApiProblemException) throw;
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw new ApiUnavailableException($"Optical evaluation capture failed: {ex.Message}", ex);
        }
    }

    private async Task<OpticalTrialOutcome> CaptureEvaluateAndRecordCoreAsync(
        SessionEntry entry,
        OpticalCandidateConfig config,
        string stage,
        OpticalObjectiveWeights? weights,
        OpticalRoi? targetRoi,
        OpticalRoi? backgroundRoi,
        OpticalDefectObservation? defectObservation,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var multipliers = config.ExposureMultipliers is { Count: > 0 }
            ? config.ExposureMultipliers
            : [1.0];

        using var merged = await CaptureFrameOrHdrAsync(entry, config, multipliers, ct);
        sw.Stop();

        var metrics = OpticalMetricsEvaluator.EvaluateImage(merged, sw.Elapsed.TotalMilliseconds, targetRoi, backgroundRoi);
        var eval = OpticalObjectiveScorer.Score(metrics, weights, defectObservation);

        var isBest = eval.PassesConstraints
            && (entry.BestTrial is null || eval.CompositeScore > entry.BestTrial.Evaluation.CompositeScore);

        var trial = new OpticalTrialRecord(
            TrialIndex: entry.History.Count + 1,
            Stage: stage,
            Config: config,
            Evaluation: eval,
            IsBest: isBest,
            RequiresManualAction: false,
            ManualActionPrompt: null,
            RecordedAt: DateTimeOffset.UtcNow);

        entry.History.Add(trial);
        if (isBest)
            entry.BestTrial = trial;
        entry.Current = config;
        entry.PendingStep = null;
        entry.PendingManualPrompt = null;
        entry.BaselineRestored = false;
        entry.Status = "Authorized";
        entry.LastError = null;
        entry.UpdatedAt = DateTimeOffset.UtcNow;

        return new OpticalTrialOutcome(
            Trial: trial,
            RequiresManualAction: false,
            ManualActionPrompt: null,
            PendingConfig: null,
            Session: ToInfo(entry));
    }

    private async Task<OpticalDebugSessionInfo> RestoreBaselineCoreAsync(SessionEntry entry, CancellationToken ct)
    {
        entry.PendingStep = null;
        entry.PendingManualPrompt = null;
        var baselineConfig = BuildBaselineConfig(entry);

        try
        {
            var readback = await WithTimeoutAsync(_restoreTimeout, "restore-baseline", async token =>
            {
                var (manual, rb) = await ApplyHardwareConfigAsync(entry, baselineConfig, acknowledgeManual: false, token);
                if (manual.RequiresManual)
                    throw new ApiConflictException($"Baseline restore requires manual adjustment: {manual.Prompt}");

                VerifyBaselineReadback(entry, baselineConfig, rb);
                return rb;
            }, ct);

            entry.BaselineRestored = true;
            entry.Status = "BaselineRestored";
            entry.Current = baselineConfig;
            entry.HardwareReadback = readback;
            entry.PendingStep = null;
            entry.PendingManualPrompt = null;
            entry.LastError = null;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            return ToInfo(entry);
        }
        catch (Exception ex)
        {
            entry.BaselineRestored = false;
            entry.Status = "BaselineRestoreFailed";
            entry.LastError = ex.Message;
            entry.PendingManualPrompt = null;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            if (ex is ApiProblemException) throw;
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw new ApiUnavailableException($"Failed to restore optical baseline: {ex.Message}", ex);
        }
    }

    private async Task<(ManualRequirement Manual, OpticalHardwareReadback Readback)> ApplyHardwareConfigAsync(
        SessionEntry entry,
        OpticalCandidateConfig candidate,
        bool acknowledgeManual,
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

        var issued = false;
        var settled = false;
        try
        {
            var cam = _cameras.Require(entry.Baseline.CameraId);
            if (cam.State == CameraState.Faulted)
                throw new DeviceDisconnectedException($"Camera '{cam.Id}' is faulted: {cam.LastError ?? "unknown error"}.");
            if (cam.State == CameraState.Closed)
                await _cameras.OpenAsync(entry.Baseline.CameraId, ct);

            issued = true;
            var nextSettings = (cam.Settings with
            {
                ExposureUs = candidate.ExposureUs,
                GainDb = candidate.GainDb
            }).Normalize();
            await _cameras.ApplySettingsAsync(entry.Baseline.CameraId, nextSettings, ct);

            if (entry.Baseline.LightControllerId is { } lightId && candidate.LightChannels.Count > 0)
            {
                var light = _lights.Require(lightId);
                if (!light.IsConnected)
                    await light.ConnectAsync(ct);
                await _lights.ApplyChannelsAsync(lightId, candidate.LightChannels, ct);
            }

            var focus = _actuators.FindFocus(entry.Baseline.FocusActuatorId);
            if (candidate.FocusPositionMm is { } targetFocus && focus is not null && focus.IsMotorized)
            {
                if (!focus.IsConnected)
                    throw new DeviceDisconnectedException($"Focus actuator '{focus.Id}' is disconnected.");
                await focus.MoveToAsync(targetFocus, ct);
            }

            var pol = _actuators.FindPolarizer(entry.Baseline.PolarizerId);
            if ((candidate.PolarizerMode.HasValue || candidate.PolarizerAngleDeg.HasValue) && pol is not null && pol.IsMotorized)
            {
                if (!pol.IsConnected)
                    throw new DeviceDisconnectedException($"Polarizer '{pol.Id}' is disconnected.");
                var mode = candidate.PolarizerMode ?? PolarizerMode.LinearAngle;
                var angle = candidate.PolarizerAngleDeg ?? (mode == PolarizerMode.Crossed ? 90.0 : 0.0);
                await pol.SetPolarizationAsync(mode, angle, ct);
            }

            var readback = await ReadHardwareStateAsync(entry, ct);
            var mismatches = new List<string>();

            if (!readback.CameraConnected)
            {
                mismatches.Add("camera is not connected");
            }
            else
            {
                if (!NearlyEqual(readback.CameraSettings.ExposureUs, nextSettings.ExposureUs, 0.5))
                    mismatches.Add($"camera exposure expected {nextSettings.ExposureUs:F1} us, read {readback.CameraSettings.ExposureUs:F1} us");
                if (!NearlyEqual(readback.CameraSettings.GainDb, nextSettings.GainDb, 0.01))
                    mismatches.Add($"camera gain expected {nextSettings.GainDb:F2} dB, read {readback.CameraSettings.GainDb:F2} dB");
            }

            if (candidate.LightChannels.Count > 0 && entry.Baseline.LightControllerId is not null)
            {
                if (readback.LightConnected != true)
                    mismatches.Add("light controller is not connected");
                else
                    mismatches.AddRange(VerifyLightChannels(candidate.LightChannels, readback.LightChannels));
            }

            if (candidate.FocusPositionMm is { } expectedFocus && focus is not null && focus.IsMotorized)
            {
                if (readback.FocusConnected != true)
                    mismatches.Add("focus actuator is not connected");
                else if (readback.FocusPositionMm is null || !NearlyEqual(readback.FocusPositionMm.Value, expectedFocus, FocusToleranceMm))
                    mismatches.Add($"focus expected {expectedFocus:F3} mm, read {readback.FocusPositionMm?.ToString("F3", CultureInfo.InvariantCulture) ?? "null"} mm");
            }

            if ((candidate.PolarizerMode.HasValue || candidate.PolarizerAngleDeg.HasValue) && pol is not null && pol.IsMotorized)
            {
                var mode = candidate.PolarizerMode ?? PolarizerMode.LinearAngle;
                var angle = candidate.PolarizerAngleDeg ?? (mode == PolarizerMode.Crossed ? 90.0 : 0.0);
                mismatches.AddRange(VerifyPolarizer(mode, angle, readback));
            }

            if (mismatches.Count > 0)
            {
                intent.Complete();
                settled = true;
                throw new ApiConflictException("Optical hardware readback mismatch after apply: " + string.Join("; ", mismatches));
            }

            string? manualPrompt = null;
            var requiresManual = false;

            if (candidate.FocusPositionMm is { } requestedFocus && !(focus?.IsMotorized ?? false))
            {
                if (focus is not null && readback.FocusConnected != true)
                {
                    throw new DeviceDisconnectedException($"Focus actuator '{focus.Id}' is disconnected.");
                }

                var actualFocus = readback.FocusPositionMm
                    ?? entry.HardwareReadback?.FocusPositionMm
                    ?? entry.Baseline.FocusPositionMm
                    ?? entry.Current.FocusPositionMm;
                if (actualFocus is null || !NearlyEqual(actualFocus.Value, requestedFocus, FocusToleranceMm))
                {
                    if (!acknowledgeManual)
                    {
                        requiresManual = true;
                        manualPrompt = $"请手动将镜头对焦位置调节至 {requestedFocus:F2} mm 后确认继续。";
                    }
                }
            }

            if (candidate.PolarizerMode.HasValue || candidate.PolarizerAngleDeg.HasValue)
            {
                if (!(pol?.IsMotorized ?? false))
                {
                    if (pol is not null && readback.PolarizerConnected != true)
                    {
                        throw new DeviceDisconnectedException($"Polarizer '{pol.Id}' is disconnected.");
                    }

                    var mode = candidate.PolarizerMode ?? PolarizerMode.LinearAngle;
                    var angle = candidate.PolarizerAngleDeg ?? (mode == PolarizerMode.Crossed ? 90.0 : 0.0);
                    var actualMode = readback.PolarizerMode
                        ?? entry.HardwareReadback?.PolarizerMode
                        ?? entry.Baseline.PolarizerMode
                        ?? entry.Current.PolarizerMode;
                    var actualAngle = readback.PolarizerAngleDeg
                        ?? entry.HardwareReadback?.PolarizerAngleDeg
                        ?? entry.Baseline.PolarizerAngleDeg
                        ?? entry.Current.PolarizerAngleDeg;
                    var mismatch = actualMode != mode
                        || (mode != PolarizerMode.Bypass
                            && (actualAngle is null || !NearlyEqual(actualAngle.Value, ExpectedPolarizerAngle(mode, angle), PolarizerAngleToleranceDeg)));
                    if (mismatch && !acknowledgeManual)
                    {
                        requiresManual = true;
                        var prompt = $"请手动调整偏振配置为 {mode} ({angle:F0}°) 后确认继续。";
                        manualPrompt = string.IsNullOrEmpty(manualPrompt)
                            ? prompt
                            : $"{manualPrompt} 同时调整偏振为 {mode} ({angle:F0}°)。";
                    }
                }
            }

            intent.Complete();
            settled = true;
            return (new ManualRequirement(requiresManual, manualPrompt), readback);
        }
        catch (Exception ex)
        {
            if (!settled)
            {
                if (issued)
                    intent.MarkUnknown($"optical hardware apply failed: {ex.Message}");
                else
                    intent.AbortBeforeIssue();
            }
            throw;
        }
    }

    private async Task<OpticalHardwareReadback> ReadHardwareStateAsync(SessionEntry entry, CancellationToken ct)
    {
        var cam = _cameras.Require(entry.Baseline.CameraId);

        var light = entry.Baseline.LightControllerId is null
            ? null
            : _lights.Require(entry.Baseline.LightControllerId);
        var lightStatus = light is null ? null : await light.GetStatusAsync(ct);

        var focus = _actuators.FindFocus(entry.Baseline.FocusActuatorId);
        var focusStatus = focus is null ? null : await focus.GetStatusAsync(ct);

        var pol = _actuators.FindPolarizer(entry.Baseline.PolarizerId);
        var polStatus = pol is null ? null : await pol.GetStatusAsync(ct);

        return new OpticalHardwareReadback(
            CameraId: entry.Baseline.CameraId,
            CameraSettings: cam.Settings,
            CameraConnected: cam.State is CameraState.Open or CameraState.Streaming,
            LightControllerId: light?.Id,
            LightChannels: lightStatus?.Channels ?? [],
            LightConnected: light is null ? null : lightStatus?.Connected ?? light.IsConnected,
            FocusActuatorId: focus?.Id,
            FocusPositionMm: focusStatus?.PositionMm,
            FocusConnected: focus is null ? null : focusStatus?.Connected ?? focus.IsConnected,
            PolarizerId: pol?.Id,
            PolarizerMode: polStatus?.Mode,
            PolarizerAngleDeg: polStatus?.AngleDeg,
            PolarizerConnected: pol is null ? null : polStatus?.Connected ?? pol.IsConnected,
            ReadAt: DateTimeOffset.UtcNow);
    }

    private async Task DiscardBufferedFramesAndStabilizeAsync(SessionEntry entry, CancellationToken ct)
    {
        var cameraId = entry.Baseline.CameraId;
        if (_cameras.IsAcquisitionActive(cameraId))
            await _cameras.StopAsync(cameraId, ct);

        if (_stabilizationDelay > TimeSpan.Zero)
            await Task.Delay(_stabilizationDelay, ct);
    }

    private async Task<Mat> CaptureFrameOrHdrAsync(
        SessionEntry entry,
        OpticalCandidateConfig config,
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
                var expSettings = (cam.Settings with { ExposureUs = config.ExposureUs * mult }).Normalize();
                await _cameras.ApplySettingsAsync(cameraId, expSettings, ct);

                var triggerBeforeGrab = cam.Settings.TriggerMode == CameraTriggerMode.Software;
                using var lease = await _cameras.AcquireAsync(
                    cameraId,
                    CameraFrameMode.Next,
                    TimeSpan.FromSeconds(5),
                    autoStart: true,
                    triggerBeforeGrab: triggerBeforeGrab,
                    cancellationToken: ct);
                frames.Add(lease.Image.Clone());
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
                var restoreBase = (cam.Settings with { ExposureUs = config.ExposureUs }).Normalize();
                // 调试结束后尽力恢复基准曝光；相机掉线时不应让正常返回变异常。
                try { await _cameras.ApplySettingsAsync(cameraId, restoreBase, CancellationToken.None); } catch { /* best-effort */ }
            }
        }
    }

    private static void VerifyBaselineReadback(SessionEntry entry, OpticalCandidateConfig expected, OpticalHardwareReadback readback)
    {
        var mismatches = new List<string>();
        if (!readback.CameraConnected)
        {
            mismatches.Add("camera is not connected");
        }
        else
        {
            if (!NearlyEqual(readback.CameraSettings.ExposureUs, expected.ExposureUs, 0.5))
                mismatches.Add($"camera exposure expected {expected.ExposureUs:F1} us, read {readback.CameraSettings.ExposureUs:F1} us");
            if (!NearlyEqual(readback.CameraSettings.GainDb, expected.GainDb, 0.01))
                mismatches.Add($"camera gain expected {expected.GainDb:F2} dB, read {readback.CameraSettings.GainDb:F2} dB");
        }

        if (expected.LightChannels.Count > 0)
        {
            if (readback.LightConnected != true)
                mismatches.Add("light controller is not connected");
            else
                mismatches.AddRange(VerifyLightChannels(expected.LightChannels, readback.LightChannels));
        }

        if (expected.FocusPositionMm is { } expectedFocus)
        {
            if (entry.Baseline.FocusActuatorId is not null && readback.FocusConnected != true)
                mismatches.Add("focus actuator is not connected");
            else if (readback.FocusPositionMm is null || !NearlyEqual(readback.FocusPositionMm.Value, expectedFocus, FocusToleranceMm))
                mismatches.Add($"focus expected {expectedFocus:F3} mm, read {readback.FocusPositionMm?.ToString("F3", CultureInfo.InvariantCulture) ?? "null"} mm");
        }

        if (expected.PolarizerMode.HasValue || expected.PolarizerAngleDeg.HasValue)
        {
            if (entry.Baseline.PolarizerId is not null && readback.PolarizerConnected != true)
            {
                mismatches.Add("polarizer is not connected");
            }
            else
            {
                var mode = expected.PolarizerMode ?? PolarizerMode.LinearAngle;
                var angle = expected.PolarizerAngleDeg ?? (mode == PolarizerMode.Crossed ? 90.0 : 0.0);
                mismatches.AddRange(VerifyPolarizer(mode, angle, readback));
            }
        }

        if (mismatches.Count > 0)
            throw new ApiConflictException("Optical baseline restore verification failed: " + string.Join("; ", mismatches));
    }

    private static IEnumerable<string> VerifyLightChannels(
        IReadOnlyList<LightChannelState> expected,
        IReadOnlyList<LightChannelState> actual)
    {
        foreach (var want in expected)
        {
            var got = actual.FirstOrDefault(x => x.Channel == want.Channel);
            if (got is null)
            {
                yield return $"light channel {want.Channel} missing in readback";
                continue;
            }
            if (got.Enabled != want.Enabled)
                yield return $"light channel {want.Channel} enabled expected {want.Enabled}, read {got.Enabled}";
            if (got.Intensity != want.Intensity)
                yield return $"light channel {want.Channel} intensity expected {want.Intensity}, read {got.Intensity}";
            if (got.StrobeDurationUs != want.StrobeDurationUs)
                yield return $"light channel {want.Channel} strobe expected {want.StrobeDurationUs} us, read {got.StrobeDurationUs} us";
            if (!string.Equals(got.TriggerSource, want.TriggerSource, StringComparison.OrdinalIgnoreCase))
                yield return $"light channel {want.Channel} trigger source expected {want.TriggerSource}, read {got.TriggerSource}";
        }
    }

    private static IEnumerable<string> VerifyPolarizer(PolarizerMode mode, double angle, OpticalHardwareReadback readback)
    {
        if (readback.PolarizerConnected == false)
        {
            yield return "polarizer is not connected";
            yield break;
        }
        if (readback.PolarizerMode != mode)
            yield return $"polarizer mode expected {mode}, read {readback.PolarizerMode?.ToString() ?? "null"}";
        if (mode != PolarizerMode.Bypass)
        {
            var expectedAngle = ExpectedPolarizerAngle(mode, angle);
            if (readback.PolarizerAngleDeg is null || !NearlyEqual(readback.PolarizerAngleDeg.Value, expectedAngle, PolarizerAngleToleranceDeg))
                yield return $"polarizer angle expected {expectedAngle:F1} deg, read {readback.PolarizerAngleDeg?.ToString("F1", CultureInfo.InvariantCulture) ?? "null"} deg";
        }
    }

    private static double ExpectedPolarizerAngle(PolarizerMode mode, double angle)
        => mode == PolarizerMode.Crossed ? 90.0 : angle;

    private bool IsManualFocus(SessionEntry entry)
    {
        var focus = _actuators.FindFocus(entry.Baseline.FocusActuatorId);
        return focus is null || !focus.IsMotorized;
    }

    private bool IsManualPolarizer(SessionEntry entry)
    {
        var pol = _actuators.FindPolarizer(entry.Baseline.PolarizerId);
        return pol is null || !pol.IsMotorized;
    }

    private static OpticalCandidateConfig BuildBaselineConfig(SessionEntry entry) => new(
        ExposureUs: entry.Baseline.CameraSettings.ExposureUs,
        GainDb: entry.Baseline.CameraSettings.GainDb,
        LightChannels: entry.Baseline.LightChannels,
        FocusPositionMm: entry.Baseline.FocusPositionMm,
        PolarizerMode: entry.Baseline.PolarizerMode,
        PolarizerAngleDeg: entry.Baseline.PolarizerAngleDeg,
        ExposureMultipliers: entry.Baseline.ExposureMultipliers);

    private static OpticalCandidateConfig NormalizeCandidate(OpticalCandidateConfig candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!double.IsFinite(candidate.ExposureUs) || candidate.ExposureUs <= 0)
            throw new ApiValidationException("ExposureUs must be a positive finite value.");
        if (!double.IsFinite(candidate.GainDb))
            throw new ApiValidationException("GainDb must be finite.");
        if (candidate.FocusPositionMm is { } focus && !double.IsFinite(focus))
            throw new ApiValidationException("FocusPositionMm must be finite.");
        if (candidate.PolarizerAngleDeg is { } angle && (!double.IsFinite(angle) || angle < 0 || angle > 180))
            throw new ApiValidationException("PolarizerAngleDeg must be in [0, 180].");
        if (candidate.ExposureMultipliers is { } mults && mults.Any(m => !double.IsFinite(m) || m <= 0))
            throw new ApiValidationException("ExposureMultipliers must be positive finite values.");

        var normalized = new CameraSettings(ExposureUs: candidate.ExposureUs, GainDb: candidate.GainDb).Normalize();
        return candidate with
        {
            ExposureUs = normalized.ExposureUs,
            GainDb = normalized.GainDb,
            LightChannels = candidate.LightChannels is { Count: > 0 } channels ? channels : [],
            ExposureMultipliers = candidate.ExposureMultipliers is { Count: > 0 } multipliers ? multipliers : [1.0]
        };
    }

    private static bool NearlyEqual(double left, double right, double tolerance)
        => Math.Abs(left - right) <= tolerance;

    private static TimeSpan ResolveDuration(IConfiguration configuration, string key, TimeSpan fallback)
    {
        var raw = configuration[key];
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) && milliseconds > 0
            ? TimeSpan.FromMilliseconds(milliseconds)
            : fallback;
    }

    private static async Task<T> WithTimeoutAsync<T>(
        TimeSpan timeout,
        string operation,
        Func<CancellationToken, Task<T>> action,
        CancellationToken callerCt)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await action(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
        {
            throw new ApiUnavailableException(
                $"Optical hardware operation '{operation}' timed out after {timeout.TotalMilliseconds:F0} ms.");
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
        UpdatedAt: entry.UpdatedAt,
        PendingConfig: entry.PendingStep?.Config,
        HardwareReadback: entry.HardwareReadback,
        LastError: entry.LastError);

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
