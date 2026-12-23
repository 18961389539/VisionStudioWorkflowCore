using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Optical;

public sealed record OpticalAutoTuneRequest(
    bool OptimizeExposure = true,
    bool OptimizeGain = true,
    bool OptimizeLightIntensity = true,
    bool OptimizeLightCombination = true,
    bool OptimizeFocus = true,
    bool OptimizeMultiExposure = false,
    bool OptimizePolarization = true,
    double MinExposureUs = 500,
    double MaxExposureUs = 30000,
    double MinGainDb = 0,
    double MaxGainDb = 18,
    double MinFocusMm = 10,
    double MaxFocusMm = 40,
    int FocusSteps = 5,
    OpticalObjectiveWeights? Weights = null,
    OpticalRoi? TargetRoi = null,
    OpticalRoi? BackgroundRoi = null,
    OpticalDefectObservation? DefectObservation = null);

public sealed record OpticalAutoTuneResult(
    OpticalDebugSessionInfo Session,
    OpticalTrialRecord? BestTrial,
    int TrialsExecuted,
    bool PausedForManualConfirmation,
    string? ManualPrompt);

/// <summary>
/// 多阶段光学参数协同自动优化器：
/// 1. 曝光时间 -> 有效灰度范围
/// 2. 增益 -> 降低噪声
/// 3. 光源亮度 -> 提高缺陷对比度
/// 4. 多通道光源组合 -> 抑制反光
/// 5. 电动对焦位置 -> 提高清晰度（无电动执行器时暂停提示手动调节）
/// 6. 偏振配置 -> 减少镜面反射（无电动偏振器时暂停提示手动调节）
/// 7. 多次曝光 HDR -> 提高动态范围（受最大节拍约束）
/// </summary>
public sealed class OpticalTuningOptimizer(OpticalDebugSessionService sessions)
{
    public async Task<OpticalAutoTuneResult> RunAsync(
        string sessionId,
        OpticalAutoTuneRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var info = sessions.GetSession(sessionId);
        var weights = request.Weights ?? new OpticalObjectiveWeights();
        var bestConfig = info.BestTrial?.Config ?? info.Current;
        var initialTrials = info.History.Count;

        if (info.PendingManualPrompt is not null || info.Status == "AwaitingManualConfirmation")
        {
            return new OpticalAutoTuneResult(
                Session: info,
                BestTrial: info.BestTrial,
                TrialsExecuted: 0,
                PausedForManualConfirmation: true,
                ManualPrompt: info.PendingManualPrompt);
        }

        OpticalAutoTuneResult PausedForManual(OpticalTrialOutcome outcome)
        {
            var latest = sessions.GetSession(sessionId);
            return new OpticalAutoTuneResult(
                Session: latest,
                BestTrial: latest.BestTrial,
                TrialsExecuted: latest.History.Count - initialTrials,
                PausedForManualConfirmation: true,
                ManualPrompt: outcome.ManualActionPrompt ?? latest.PendingManualPrompt);
        }

        // Stage 0: Evaluate current baseline/starting point if no history yet
        if (info.History.Count == 0)
        {
            var baselineOutcome = await sessions.ApplyAndEvaluateAsync(
                sessionId, "Baseline", bestConfig, weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
            if (baselineOutcome.RequiresManualAction) return PausedForManual(baselineOutcome);
            if (baselineOutcome.Trial is { } baselineTrial) bestConfig = baselineTrial.Config;
        }

        // Stage 1: Exposure time -> Effective gray range
        if (request.OptimizeExposure)
        {
            var expCandidates = BuildLogSpace(request.MinExposureUs, request.MaxExposureUs, 5);
            foreach (var exp in expCandidates)
            {
                ct.ThrowIfCancellationRequested();
                var outcome = await sessions.ApplyAndEvaluateAsync(
                    sessionId,
                    "Exposure",
                    bestConfig with { ExposureUs = Math.Round(exp, 1) },
                    weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
                if (outcome.RequiresManualAction) return PausedForManual(outcome);
                if (outcome.Trial?.IsBest == true) bestConfig = outcome.Trial.Config;
            }
        }

        // Stage 2: Gain -> Reduce noise
        if (request.OptimizeGain)
        {
            var gainCandidates = BuildLinSpace(request.MinGainDb, request.MaxGainDb, 4);
            foreach (var gain in gainCandidates)
            {
                ct.ThrowIfCancellationRequested();
                var outcome = await sessions.ApplyAndEvaluateAsync(
                    sessionId,
                    "Gain",
                    bestConfig with { GainDb = Math.Round(gain, 2) },
                    weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
                if (outcome.RequiresManualAction) return PausedForManual(outcome);
                if (outcome.Trial?.IsBest == true) bestConfig = outcome.Trial.Config;
            }
        }

        // Stage 3: Light intensity -> Improve defect contrast
        if (request.OptimizeLightIntensity && bestConfig.LightChannels.Count > 0)
        {
            var intensityLevels = new[] { 64, 128, 192, 240 };
            foreach (var level in intensityLevels)
            {
                ct.ThrowIfCancellationRequested();
                var scaledChannels = bestConfig.LightChannels
                    .Select(ch => ch with { Enabled = true, Intensity = level })
                    .ToArray();
                var outcome = await sessions.ApplyAndEvaluateAsync(
                    sessionId,
                    "LightIntensity",
                    bestConfig with { LightChannels = scaledChannels },
                    weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
                if (outcome.RequiresManualAction) return PausedForManual(outcome);
                if (outcome.Trial?.IsBest == true) bestConfig = outcome.Trial.Config;
            }
        }

        // Stage 4: Multi-channel light combination -> Suppress glare/reflection
        if (request.OptimizeLightCombination && bestConfig.LightChannels.Count >= 2)
        {
            var baseIntensity = bestConfig.LightChannels.Max(c => c.Intensity);
            var combos = BuildChannelCombinations(bestConfig.LightChannels, Math.Max(64, baseIntensity));
            foreach (var combo in combos)
            {
                ct.ThrowIfCancellationRequested();
                var outcome = await sessions.ApplyAndEvaluateAsync(
                    sessionId,
                    "LightCombination",
                    bestConfig with { LightChannels = combo },
                    weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
                if (outcome.RequiresManualAction) return PausedForManual(outcome);
                if (outcome.Trial?.IsBest == true) bestConfig = outcome.Trial.Config;
            }
        }

        // Stage 5: Motorized focus -> Improve sharpness (or manual confirmation fallback)
        if (request.OptimizeFocus && bestConfig.FocusPositionMm.HasValue)
        {
            var focusPositions = BuildLinSpace(request.MinFocusMm, request.MaxFocusMm, Math.Clamp(request.FocusSteps, 3, 9));
            foreach (var pos in focusPositions)
            {
                ct.ThrowIfCancellationRequested();
                var outcome = await sessions.ApplyAndEvaluateAsync(
                    sessionId,
                    "Focus",
                    bestConfig with { FocusPositionMm = Math.Round(pos, 3) },
                    weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
                if (outcome.RequiresManualAction) return PausedForManual(outcome);
                if (outcome.Trial?.IsBest == true) bestConfig = outcome.Trial.Config;
            }
        }

        // Stage 6: Polarization -> Reduce specular reflection
        if (request.OptimizePolarization && bestConfig.PolarizerMode.HasValue)
        {
            var polCandidates = new (PolarizerMode Mode, double Angle)[]
            {
                (PolarizerMode.Bypass, 0),
                (PolarizerMode.LinearAngle, 45),
                (PolarizerMode.Crossed, 90),
                (PolarizerMode.LinearAngle, 135)
            };
            foreach (var (mode, angle) in polCandidates)
            {
                ct.ThrowIfCancellationRequested();
                var outcome = await sessions.ApplyAndEvaluateAsync(
                    sessionId,
                    "Polarization",
                    bestConfig with { PolarizerMode = mode, PolarizerAngleDeg = angle },
                    weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
                if (outcome.RequiresManualAction) return PausedForManual(outcome);
                if (outcome.Trial?.IsBest == true) bestConfig = outcome.Trial.Config;
            }
        }

        // Stage 7: Multi-exposure HDR -> Improve dynamic range
        if (request.OptimizeMultiExposure)
        {
            var hdrSets = new double[][]
            {
                [1.0],
                [0.5, 1.5],
                [0.35, 1.0, 2.0]
            };
            foreach (var mults in hdrSets)
            {
                ct.ThrowIfCancellationRequested();
                var outcome = await sessions.ApplyAndEvaluateAsync(
                    sessionId,
                    "MultiExposureHDR",
                    bestConfig with { ExposureMultipliers = mults },
                    weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
                if (outcome.RequiresManualAction) return PausedForManual(outcome);
                if (outcome.Trial?.IsBest == true) bestConfig = outcome.Trial.Config;
            }
        }

        // Only a constraint-passing candidate may be recommended or applied as final state.
        var finalSession = sessions.GetSession(sessionId);
        if (finalSession.BestTrial is { } best && best.Evaluation.PassesConstraints)
        {
            var verifyOutcome = await sessions.ApplyAndEvaluateAsync(
                sessionId,
                "FinalVerify",
                best.Config,
                weights, request.TargetRoi, request.BackgroundRoi, request.DefectObservation, ct);
            if (verifyOutcome.RequiresManualAction) return PausedForManual(verifyOutcome);
            finalSession = sessions.GetSession(sessionId);
        }

        return new OpticalAutoTuneResult(
            Session: finalSession,
            BestTrial: finalSession.BestTrial is { Evaluation.PassesConstraints: true } bestTrial ? bestTrial : null,
            TrialsExecuted: finalSession.History.Count - initialTrials,
            PausedForManualConfirmation: false,
            ManualPrompt: null);
    }

    private static IReadOnlyList<double> BuildLinSpace(double min, double max, int count)
    {
        if (count <= 1 || Math.Abs(max - min) < 1e-9) return [min];
        return Enumerable.Range(0, count)
            .Select(i => min + (max - min) * i / (count - 1))
            .ToArray();
    }

    private static IReadOnlyList<double> BuildLogSpace(double min, double max, int count)
    {
        var lo = Math.Max(10.0, min);
        var hi = Math.Max(lo + 1.0, max);
        if (count <= 1) return [lo];
        var logLo = Math.Log(lo);
        var logHi = Math.Log(hi);
        return Enumerable.Range(0, count)
            .Select(i => Math.Exp(logLo + (logHi - logLo) * i / (count - 1)))
            .ToArray();
    }

    private static IReadOnlyList<IReadOnlyList<LightChannelState>> BuildChannelCombinations(
        IReadOnlyList<LightChannelState> template,
        int baseIntensity)
    {
        var results = new List<IReadOnlyList<LightChannelState>>();
        // Single-channel isolation & asymmetric pairs to suppress directional glare
        for (int active = 0; active < template.Count; active++)
        {
            results.Add(template.Select((ch, idx) => ch with
            {
                Enabled = idx == active,
                Intensity = idx == active ? baseIntensity : 0
            }).ToArray());
        }
        // Even channels vs odd channels (e.g., dome/ring vs low-angle)
        results.Add(template.Select((ch, idx) => ch with
        {
            Enabled = idx % 2 == 0,
            Intensity = idx % 2 == 0 ? baseIntensity : 0
        }).ToArray());
        results.Add(template.Select((ch, idx) => ch with
        {
            Enabled = idx % 2 == 1,
            Intensity = idx % 2 == 1 ? baseIntensity : 0
        }).ToArray());
        return results;
    }
}
