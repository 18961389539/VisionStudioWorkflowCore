using System.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Optical;

internal sealed class OpticalTrialEvaluator
{
    private readonly OpticalHardwareApplier _hardware;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _restoreTimeout;

    public OpticalTrialEvaluator(
        OpticalHardwareApplier hardware,
        TimeSpan operationTimeout,
        TimeSpan restoreTimeout)
    {
        _hardware = hardware;
        _operationTimeout = operationTimeout;
        _restoreTimeout = restoreTimeout;
    }

    public async Task<OpticalTrialOutcome> ApplyAndEvaluateCoreAsync(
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
                token => _hardware.ApplyHardwareConfigAsync(entry, normalized, acknowledgeManual: false, token),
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
                Session: OpticalDebugSessionStore.ToInfo(entry));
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

    public async Task<OpticalTrialOutcome> CaptureEvaluateAndRecordCoreAsync(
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

        using var merged = await _hardware.CaptureFrameOrHdrAsync(entry, config, multipliers, ct);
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
            Session: OpticalDebugSessionStore.ToInfo(entry));
    }

    public async Task<OpticalDebugSessionInfo> RestoreBaselineCoreAsync(SessionEntry entry, CancellationToken ct)
    {
        entry.PendingStep = null;
        entry.PendingManualPrompt = null;
        var baselineConfig = BuildBaselineConfig(entry);

        try
        {
            var readback = await WithTimeoutAsync(_restoreTimeout, "restore-baseline", async token =>
            {
                var (manual, rb) = await _hardware.ApplyHardwareConfigAsync(entry, baselineConfig, acknowledgeManual: false, token);
                if (manual.RequiresManual)
                    throw new ApiConflictException($"Baseline restore requires manual adjustment: {manual.Prompt}");

                OpticalHardwareApplier.VerifyBaselineReadback(entry, baselineConfig, rb);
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
            return OpticalDebugSessionStore.ToInfo(entry);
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

    public static OpticalCandidateConfig NormalizeCandidate(OpticalCandidateConfig candidate)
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

    public static async Task<T> WithTimeoutAsync<T>(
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

    private static OpticalCandidateConfig BuildBaselineConfig(SessionEntry entry) => new(
        ExposureUs: entry.Baseline.CameraSettings.ExposureUs,
        GainDb: entry.Baseline.CameraSettings.GainDb,
        LightChannels: entry.Baseline.LightChannels,
        FocusPositionMm: entry.Baseline.FocusPositionMm,
        PolarizerMode: entry.Baseline.PolarizerMode,
        PolarizerAngleDeg: entry.Baseline.PolarizerAngleDeg,
        ExposureMultipliers: entry.Baseline.ExposureMultipliers);
}
