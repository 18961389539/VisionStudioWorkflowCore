using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 传动/编码器标定（calibration.conveyor，2026-10-27 · 缺口分析 P1-11；2026-12-17 可靠性增强）。
///
/// 现场缺口：`calibration.planar` 只解决"像素↔毫米"，`handEye2D/3D` 解决"相机↔机器人"，
/// 但传送带动态抓取还差最关键的一环——**编码器计数 ↔ 工件实际位置**，以及
/// **触发延迟期间工件又走了多远**。这一环之前只能在上位机里写死，换线体就得改代码。
///
/// 本节点只做这两步换算，不碰硬件：
/// - `position = counts / countsPerUnit`：编码器计数折算成工程单位；
/// - `triggerOffset = lineSpeed × triggerDelayMs / 1000`：从"触发拍照"到"实际抓取/判定"之间
///   工件继续前进的距离；
/// - `compensatedPosition = position ± triggerOffset`：正/反转线体用 compensationSign 切换。
///
/// 为什么单独成节点而不是塞进相机驱动：编码器比例和线速是**工艺参数**，换产品就要改；
/// 放在流程里能被配方管理、能被追溯记录，也不会因为换相机品牌而重写。
///
/// 2026-12-17 可靠性增强（对应改进清单同一行的四列）：
/// 1. 时间线对齐：输出 compensatedAt / sampleAgeMs / timelineJson，把锁存→触发→补偿三个时刻
///    与"判定时刻样本有多旧"直观摊开；
/// 2. 计数器量程策略：counterPolicy=strict|wrap|ignore + counterModulus，区分正常回绕(wrap)
///    与设备重置(reset)/迟到样本(stale)，不再把回绕一律当错误；
/// 3. 速度不确定性：可选 lineSpeedAtTarget + speedToleranceRatio，给出 offsetUncertainty 区间，
///    明确 triggerOffset 是恒速推算(constant-speed-estimate)而非实测；速度突变超容差时阻断目标；
/// 4. 以上工况全部反映到 targetAllowed + reason，便于回放核对放行条件。
///
/// 所有新参数默认关闭/保持旧行为：counterPolicy=strict、speedToleranceRatio=0、
/// useTargetSpeed=false、maxSampleAgeMs=0，因此既有配方行为不变。
/// </summary>
public sealed class ConveyorCalibrationNode : IVisionNodeExecutor
{
    public string Type => "calibration.conveyor";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var counts = context.TryGetValue("encoder", out var encoderInput)
            ? encoderInput.Require<double>("encoder")
            : node.GetDouble("encoder", 0);
        if (!double.IsFinite(counts) || Math.Abs(counts) > 1e15)
            throw new InvalidOperationException("calibration.conveyor encoder count must be finite.");

        var maxEncoderAgeMs = node.GetDouble("maxEncoderAgeMs", 0);
        if (!double.IsFinite(maxEncoderAgeMs) || maxEncoderAgeMs is < 0 or > 60000)
            throw new InvalidOperationException("calibration.conveyor maxEncoderAgeMs must be finite within 0..60000 (0 disables).");
        var encoderSampleId = context.TryGetValue("encoderSampleId", out var sampleInput)
            ? sampleInput.Require<long>("encoderSampleId")
            : node.GetInt("encoderSampleId", 0);
        var previousEncoderSampleId = context.TryGetValue("previousEncoderSampleId", out var previousInput)
            ? previousInput.Require<long>("previousEncoderSampleId")
            : node.GetInt("previousEncoderSampleId", 0);
        if (encoderSampleId < 0 || previousEncoderSampleId < 0)
            throw new InvalidOperationException("calibration.conveyor encoder sample ids must be >= 0.");
        var latchedAtText = context.TryGetValue("encoderLatchedAt", out var latchedInput)
            ? latchedInput.Require<string>("encoderLatchedAt")
            : node.GetString("encoderLatchedAt", "");
        var triggeredAtText = context.TryGetValue("triggeredAt", out var triggeredInput)
            ? triggeredInput.Require<string>("triggeredAt")
            : node.GetString("triggeredAt", "");
        DateTimeOffset? latchedAt = null;
        DateTimeOffset? triggeredAt = null;
        if (!string.IsNullOrWhiteSpace(latchedAtText))
        {
            if (!DateTimeOffset.TryParse(latchedAtText, out var parsed)) throw new InvalidOperationException("calibration.conveyor encoderLatchedAt must be an ISO-8601 timestamp.");
            latchedAt = parsed;
        }
        if (!string.IsNullOrWhiteSpace(triggeredAtText))
        {
            if (!DateTimeOffset.TryParse(triggeredAtText, out var parsed)) throw new InvalidOperationException("calibration.conveyor triggeredAt must be an ISO-8601 timestamp.");
            triggeredAt = parsed;
        }
        double? encoderAgeMs = latchedAt is { } latch && triggeredAt is { } trigger ? (trigger - latch).TotalMilliseconds : null;
        if (maxEncoderAgeMs > 0)
        {
            if (encoderAgeMs is not { } latchAge)
                throw new InvalidOperationException("calibration.conveyor maxEncoderAgeMs requires both encoderLatchedAt and triggeredAt.");
            if (latchAge < 0 || latchAge > maxEncoderAgeMs)
                throw new InvalidOperationException($"calibration.conveyor encoder latch age {latchAge:0.###} ms is outside 0..maxEncoderAgeMs={maxEncoderAgeMs:0.###}; re-latch the encoder.");
        }

        var countsPerUnit = node.GetDouble("countsPerUnit", 1000);
        if (!double.IsFinite(countsPerUnit) || countsPerUnit <= 0)
            throw new InvalidOperationException(
                "calibration.conveyor countsPerUnit must be > 0 (encoder counts per millimetre of travel).");

        var unit = node.GetString("unit", "mm").Trim();
        if (unit.Length is < 1 or > 16)
            throw new InvalidOperationException("calibration.conveyor unit must be 1..16 characters.");

        var triggerDelayMs = node.GetDouble("triggerDelayMs", 0);
        if (!double.IsFinite(triggerDelayMs) || triggerDelayMs is < 0 or > 60000)
            throw new InvalidOperationException("calibration.conveyor triggerDelayMs must be finite within 0..60000.");

        var lineSpeed = node.GetDouble("lineSpeedUnitPerSec", 0);
        if (!double.IsFinite(lineSpeed) || lineSpeed is < 0 or > 1e6)
            throw new InvalidOperationException("calibration.conveyor lineSpeedUnitPerSec must be finite within 0..1000000.");

        var sign = node.GetString("compensationSign", "add").Trim().ToLowerInvariant();
        if (sign is not ("add" or "subtract"))
            throw new InvalidOperationException("calibration.conveyor compensationSign must be add or subtract.");

        var configuredDirection = Choice(node, "lineDirection", "unconfirmed", "unconfirmed", "forward", "reverse");
        var observedDirection = context.TryGetValue("speedDirection", out var directionInput)
            ? directionInput.Require<string>("speedDirection").Trim().ToLowerInvariant()
            : node.GetString("speedDirection", "unknown").Trim().ToLowerInvariant();
        if (observedDirection is not ("unknown" or "forward" or "reverse"))
            throw new InvalidOperationException("calibration.conveyor speedDirection must be unknown, forward or reverse.");
        var motionState = context.TryGetValue("motionState", out var stateInput)
            ? stateInput.Require<string>("motionState").Trim().ToLowerInvariant()
            : node.GetString("motionState", "unknown").Trim().ToLowerInvariant();
        if (motionState is not ("unknown" or "steady" or "decelerating" or "reversing" or "stopped"))
            throw new InvalidOperationException("calibration.conveyor motionState must be unknown, steady, decelerating, reversing or stopped.");

        // ---- 计数器量程策略：区分正常回绕(wrap)、设备重置(reset)、迟到样本(stale) ----
        // strict 为默认，完全保留旧行为：样本 id 回退一律报错；wrap 才做量程判定；ignore 只报告。
        var counterPolicy = Choice(node, "counterPolicy", "strict", "strict", "wrap", "ignore");
        var counterModulus = ReadNonNegativeLong(node, "counterModulus", 0, 1e15);
        var wrapGuard = ReadNonNegativeLong(node, "wrapGuard", 0, 1e9);
        var (counterEvent, sampleDelta, counterAllowed) = ClassifyCounter(
            encoderSampleId, previousEncoderSampleId, counterPolicy, counterModulus, wrapGuard);

        var position = counts / countsPerUnit;
        var triggerOffset = lineSpeed * triggerDelayMs / 1000.0;
        var expectedSign = configuredDirection == "forward" ? "add" : "subtract";
        var directionConfirmed = configuredDirection != "unconfirmed" && observedDirection == configuredDirection;
        var motionAllowed = motionState == "steady" || motionState == "stopped" && lineSpeed == 0;
        var signAllowed = configuredDirection != "unconfirmed" && sign == expectedSign;
        var compensated = sign == "add" ? position + triggerOffset : position - triggerOffset;
        // 极小 countsPerUnit 会让 position/offset 溢出；发布前必须拒绝非有限目标，而不是只看方向门限。
        if (!double.IsFinite(position) || !double.IsFinite(triggerOffset) || !double.IsFinite(compensated))
            throw new InvalidOperationException(
                $"calibration.conveyor.nonFiniteTarget: counts={counts} / countsPerUnit={countsPerUnit} produced non-finite position={position}, triggerOffset={triggerOffset}, compensated={compensated}; re-latch the encoder or fix countsPerUnit.");

        // ---- 时间线对齐：锁存( latch ) → 触发( trigger ) → 补偿/判定( compensate ) ----
        // sampleAgeMs 是判定时刻样本的年龄 = encoderAgeMs + triggerDelayMs，即"用它抓取时它多旧"。
        DateTimeOffset? compensatedAt = triggeredAt is { } trig ? trig.AddMilliseconds(triggerDelayMs) : null;
        double? sampleAgeMs = latchedAt is { } lt && compensatedAt is { } cp ? (cp - lt).TotalMilliseconds : null;
        string? timelineJson = null;
        if (latchedAt is { } latchTime && triggeredAt is { } triggerTime && compensatedAt is { } compensateTime)
        {
            var timelinePayload = new Dictionary<string, object?>
            {
                ["latchedAt"] = latchTime.ToString("O"),
                ["triggeredAt"] = triggerTime.ToString("O"),
                ["compensatedAt"] = compensateTime.ToString("O"),
                ["triggerDelayMs"] = triggerDelayMs,
                ["encoderAgeMs"] = encoderAgeMs!.Value,
                ["sampleAgeMs"] = sampleAgeMs!.Value
            };
            timelineJson = JsonSerializer.Serialize(timelinePayload);
        }

        var maxSampleAgeMs = node.GetDouble("maxSampleAgeMs", 0);
        if (!double.IsFinite(maxSampleAgeMs) || maxSampleAgeMs is < 0 or > 60000)
            throw new InvalidOperationException("calibration.conveyor maxSampleAgeMs must be finite within 0..60000 (0 disables).");
        var ageAllowed = !(maxSampleAgeMs > 0 && sampleAgeMs is { } age && age > maxSampleAgeMs);

        // ---- 速度不确定性：恒速推算区间化，绝不冒充实测 ----
        var speedToleranceRatio = node.GetDouble("speedToleranceRatio", 0);
        if (!double.IsFinite(speedToleranceRatio) || speedToleranceRatio is < 0 or > 1)
            throw new InvalidOperationException("calibration.conveyor speedToleranceRatio must be finite within 0..1.");
        var useTargetSpeed = node.GetBool("useTargetSpeed", false);
        var targetSpeedParameter = node.GetDouble("lineSpeedAtTargetUnitPerSec", 0);
        if (!double.IsFinite(targetSpeedParameter) || targetSpeedParameter is < 0 or > 1e6)
            throw new InvalidOperationException("calibration.conveyor lineSpeedAtTargetUnitPerSec must be finite within 0..1000000.");
        double? targetSpeed = null;
        if (context.TryGetValue("lineSpeedAtTarget", out var targetSpeedInput))
            targetSpeed = targetSpeedInput.Require<double>("lineSpeedAtTarget");
        else if (useTargetSpeed)
            targetSpeed = targetSpeedParameter;
        if (targetSpeed is { } probe && (!double.IsFinite(probe) || probe is < 0 or > 1e6))
            throw new InvalidOperationException("calibration.conveyor lineSpeedAtTarget must be finite within 0..1000000.");

        var offsetLow = triggerOffset;
        var offsetHigh = triggerOffset;
        var offsetUncertainty = 0d;
        var offsetBasis = "constant-speed-estimate";
        var speedChangeRatio = 0d;
        var speedStable = true;
        if (targetSpeed is { } speedAtTarget)
        {
            speedChangeRatio = lineSpeed > 0 ? Math.Abs(speedAtTarget - lineSpeed) / lineSpeed : 0;
            speedStable = speedChangeRatio <= speedToleranceRatio;
            var vMin = Math.Min(lineSpeed, speedAtTarget);
            var vMax = Math.Max(lineSpeed, speedAtTarget);
            offsetLow = vMin * triggerDelayMs / 1000.0;
            offsetHigh = vMax * triggerDelayMs / 1000.0;
            offsetUncertainty = offsetHigh - offsetLow;
            offsetBasis = speedStable ? "speed-bracketed" : "speed-change-unstable";
        }
        var speedAllowed = speedStable;

        // ---- 放行条件：在原有方向/运动/符号之上叠加计数器、样本年龄、速度稳定性 ----
        var targetAllowed = directionConfirmed && motionAllowed && signAllowed
            && counterAllowed && ageAllowed && speedAllowed;
        var reason = targetAllowed ? "ok"
            : !directionConfirmed ? configuredDirection == "unconfirmed"
                ? "line direction is not confirmed"
                : "observed speed direction conflicts with configured line direction"
            : !motionAllowed ? "robot target blocked while conveyor is decelerating, reversing or motion state is unknown"
            : !signAllowed ? "compensationSign conflicts with configured line direction"
            : !counterAllowed ? counterEvent == "reset"
                ? "encoder counter reset detected; sample id baseline lost, re-latch the encoder"
                : "encoder sample is stale (no new latch); re-latch the encoder"
            : !ageAllowed ? "sample age at compensation exceeds maxSampleAgeMs"
            : "speed changed beyond speedToleranceRatio; constant-speed offset is unreliable";

        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("unit", unit), ("counts", counts), ("countsPerUnit", countsPerUnit),
            ("encoderSampleId", encoderSampleId), ("previousEncoderSampleId", previousEncoderSampleId),
            ("counterPolicy", counterPolicy), ("counterModulus", counterModulus), ("counterEvent", counterEvent),
            ("sampleDelta", sampleDelta), ("counterAllowed", counterAllowed),
            ("encoderLatchedAt", latchedAt?.ToString("O")), ("triggeredAt", triggeredAt?.ToString("O")),
            ("compensatedAt", compensatedAt?.ToString("O")),
            ("encoderAgeMs", encoderAgeMs), ("sampleAgeMs", sampleAgeMs), ("maxSampleAgeMs", maxSampleAgeMs),
            ("maxEncoderAgeMs", maxEncoderAgeMs),
            ("position", position), ("triggerOffset", triggerOffset),
            ("offsetLow", offsetLow), ("offsetHigh", offsetHigh), ("offsetUncertainty", offsetUncertainty),
            ("offsetBasis", offsetBasis), ("targetSpeed", targetSpeed), ("speedChangeRatio", speedChangeRatio),
            ("speedStable", speedStable),
            ("lineSpeed", lineSpeed), ("triggerDelayMs", triggerDelayMs), ("sign", sign),
            ("lineDirection", configuredDirection), ("speedDirection", observedDirection),
            ("motionState", motionState), ("targetAllowed", targetAllowed), ("reason", reason));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["position"] = VisionValue.Double(position),
            ["triggerOffset"] = VisionValue.Double(triggerOffset),
            ["targetAllowed"] = VisionValue.Boolean(targetAllowed),
            ["unit"] = VisionValue.String(unit),
            ["encoderAgeMs"] = encoderAgeMs is { } ageMs ? VisionValue.Double(ageMs) : new VisionValue(VisionDataType.Double, null),
            ["encoderSampleId"] = VisionValue.Integer(encoderSampleId),
            ["counterEvent"] = VisionValue.String(counterEvent),
            ["sampleDelta"] = VisionValue.Integer(sampleDelta),
            ["offsetUncertainty"] = VisionValue.Double(offsetUncertainty),
            ["offsetBasis"] = VisionValue.String(offsetBasis),
            ["speedStable"] = VisionValue.Boolean(speedStable),
            ["reason"] = VisionValue.String(reason),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        var summary = new Dictionary<string, object?>
        {
            ["unit"] = unit, ["counts"] = counts, ["countsPerUnit"] = countsPerUnit,
            ["encoderSampleId"] = encoderSampleId, ["previousEncoderSampleId"] = previousEncoderSampleId,
            ["counterPolicy"] = counterPolicy, ["counterModulus"] = counterModulus,
            ["counterEvent"] = counterEvent, ["sampleDelta"] = sampleDelta, ["counterAllowed"] = counterAllowed,
            ["encoderLatchedAt"] = latchedAt?.ToString("O"), ["triggeredAt"] = triggeredAt?.ToString("O"),
            ["compensatedAt"] = compensatedAt?.ToString("O"), ["timelineJson"] = timelineJson,
            ["encoderAgeMs"] = encoderAgeMs, ["sampleAgeMs"] = sampleAgeMs, ["maxSampleAgeMs"] = maxSampleAgeMs,
            ["maxEncoderAgeMs"] = maxEncoderAgeMs,
            ["position"] = position, ["triggerOffset"] = triggerOffset,
            ["offsetLow"] = offsetLow, ["offsetHigh"] = offsetHigh, ["offsetUncertainty"] = offsetUncertainty,
            ["offsetBasis"] = offsetBasis, ["targetSpeed"] = targetSpeed, ["speedChangeRatio"] = speedChangeRatio,
            ["speedStable"] = speedStable,
            ["lineSpeed"] = lineSpeed, ["triggerDelayMs"] = triggerDelayMs, ["sign"] = sign,
            ["lineDirection"] = configuredDirection, ["speedDirection"] = observedDirection,
            ["motionState"] = motionState, ["targetAllowed"] = targetAllowed, ["reason"] = reason,
            ["diagnostics"] = diagnostics
        };
        if (targetAllowed)
        {
            outputs["compensatedPosition"] = VisionValue.Double(compensated);
            summary["compensatedPosition"] = compensated;
        }
        if (compensatedAt is { } compAt) outputs["compensatedAt"] = VisionValue.String(compAt.ToString("O"));
        if (sampleAgeMs is { } sampleAge) outputs["sampleAgeMs"] = VisionValue.Double(sampleAge);
        if (timelineJson is { } timelineText) outputs["timelineJson"] = VisionValue.String(timelineText);

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    /// <summary>
    /// 分类样本 id 变化。strict=旧行为（回退即抛错）；wrap=按量程区分回绕与重置；ignore=只报告不阻断。
    /// 回绕判据：previous 落在量程高端(>= modulus-guard)且 current 落在低端(<= guard)，
    /// 这才是"计数器绕回"；其余 current&lt;previous 视为设备重置（基准丢失，必须重新锁存）。
    /// </summary>
    private static (string Event, long Delta, bool Allowed) ClassifyCounter(
        long current, long previous, string policy, long modulus, long guard)
    {
        if (current <= 0 || previous <= 0)
            return ("none", Math.Max(0, current - previous), true);
        if (current > previous)
            return ("advance", current - previous, true);
        var staleMessage = $"calibration.conveyor encoderSampleId {current} is not newer than previousEncoderSampleId {previous}; re-latch the encoder.";
        if (current == previous)
        {
            if (policy == "strict") throw new InvalidOperationException(staleMessage);
            return ("stale", 0, policy != "wrap");
        }
        // current < previous
        var isWrap = policy == "wrap" && modulus > 0
            && previous >= modulus - guard && current <= guard;
        if (isWrap)
        {
            var delta = modulus - (previous - current);
            return ("wrap", delta > 0 ? delta : 0, true);
        }
        if (policy == "strict") throw new InvalidOperationException(staleMessage);
        return ("reset", current - previous, policy != "wrap");
    }

    private static long ReadNonNegativeLong(NodeDefinition node, string name, double fallback, double max)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || value < 0 || value > max || value != Math.Floor(value))
            throw new InvalidOperationException($"calibration.conveyor {name} must be a non-negative integer within 0..{max:0}.");
        return (long)value;
    }

    private static string Choice(NodeDefinition node, string name, string fallback, params string[] choices)
    {
        var value = node.GetString(name, fallback).Trim().ToLowerInvariant();
        return choices.FirstOrDefault(choice => choice == value)
            ?? throw new InvalidOperationException($"calibration.conveyor {name} must be {string.Join(", ", choices)}.");
    }
}
