using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Optical;

internal sealed class OpticalManualStepCoordinator
{
    private readonly OpticalHardwareApplier _hardware;
    private readonly OpticalTrialEvaluator _evaluator;
    private readonly TimeSpan _operationTimeout;

    public OpticalManualStepCoordinator(
        OpticalHardwareApplier hardware,
        OpticalTrialEvaluator evaluator,
        TimeSpan operationTimeout)
    {
        _hardware = hardware;
        _evaluator = evaluator;
        _operationTimeout = operationTimeout;
    }

    public async Task<OpticalDebugSessionInfo> ConfirmManualStepAsync(
        SessionEntry entry,
        double? focusPositionMm,
        PolarizerMode? polarizerMode,
        double? polarizerAngleDeg,
        CancellationToken ct)
    {
        var pending = entry.PendingStep
            ?? throw new ApiConflictException("No manual adjustment step is awaiting confirmation.");

        var confirmed = OpticalTrialEvaluator.NormalizeCandidate(pending.Config with
        {
            FocusPositionMm = focusPositionMm ?? pending.Config.FocusPositionMm,
            PolarizerMode = polarizerMode ?? pending.Config.PolarizerMode,
            PolarizerAngleDeg = polarizerAngleDeg ?? pending.Config.PolarizerAngleDeg
        });

        try
        {
            await OpticalTrialEvaluator.WithTimeoutAsync(_operationTimeout, "confirm-manual", async token =>
            {
                var (manual, readback) = await _hardware.ApplyHardwareConfigAsync(entry, confirmed, acknowledgeManual: true, token);
                if (manual.RequiresManual)
                    throw new ApiConflictException(manual.Prompt ?? "Manual adjustment could not be confirmed.");

                entry.HardwareReadback = readback with
                {
                    FocusPositionMm = _hardware.IsManualFocus(entry) ? confirmed.FocusPositionMm ?? readback.FocusPositionMm : readback.FocusPositionMm,
                    PolarizerMode = _hardware.IsManualPolarizer(entry) ? confirmed.PolarizerMode ?? readback.PolarizerMode : readback.PolarizerMode,
                    PolarizerAngleDeg = _hardware.IsManualPolarizer(entry) ? confirmed.PolarizerAngleDeg ?? readback.PolarizerAngleDeg : readback.PolarizerAngleDeg
                };

                await _hardware.DiscardBufferedFramesAndStabilizeAsync(entry, token);
                await _evaluator.CaptureEvaluateAndRecordCoreAsync(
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

            return OpticalDebugSessionStore.ToInfo(entry);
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
}
