using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 统一算法结果标准（<see cref="AlgorithmResult"/>）的落地适配器：
/// 把结果写入节点 outputs / summary，并提供旧 verdict 字符串到 <see cref="AlgorithmOutcome"/> 的显式映射。
/// 用于“逐步统一”：节点可在保持既有端口的同时，追加 success/found/verdict/reasonCode 等标准字段。
/// </summary>
public static class AlgorithmResultContract
{
    public static string ToWire(AlgorithmOutcome outcome) => outcome switch
    {
        AlgorithmOutcome.Pass => "pass",
        AlgorithmOutcome.Fail => "fail",
        AlgorithmOutcome.Uncertain => "uncertain",
        AlgorithmOutcome.Invalid => "invalid",
        AlgorithmOutcome.Error => "error",
        AlgorithmOutcome.Skipped => "skipped",
        _ => "uncertain"
    };

    /// <summary>解析既有 verdict 字符串；无法识别时保守归为 Uncertain（绝不放行为 Pass）。</summary>
    public static AlgorithmOutcome Parse(string? verdict) => verdict?.Trim().ToLowerInvariant() switch
    {
        "pass" => AlgorithmOutcome.Pass,
        "fail" => AlgorithmOutcome.Fail,
        "uncertain" => AlgorithmOutcome.Uncertain,
        "invalid" => AlgorithmOutcome.Invalid,
        "error" => AlgorithmOutcome.Error,
        "skipped" => AlgorithmOutcome.Skipped,
        _ => AlgorithmOutcome.Uncertain
    };

    /// <summary>
    /// 构造“执行成功但未找到目标”的结果：Verdict=Skipped，绝不等于 Pass，
    /// 避免把“没找到目标”误当成“检测合格”。
    /// </summary>
    public static AlgorithmResult NotFound(string reasonCode = "not-found", string reason = "target not found")
        => new() { Success = true, Found = false, Verdict = AlgorithmOutcome.Skipped, ReasonCode = reasonCode, Reason = reason };

    /// <summary>把标准结果写入 outputs/summary（additive，不删除既有端口）。</summary>
    public static void Append(AlgorithmResult result, IDictionary<string, VisionValue> outputs, IDictionary<string, object?> summary)
    {
        outputs["success"] = VisionValue.Boolean(result.Success);
        outputs["found"] = VisionValue.Boolean(result.Found);
        outputs["verdict"] = VisionValue.String(ToWire(result.Verdict));
        outputs["reasonCode"] = VisionValue.String(result.ReasonCode);
        outputs["reason"] = VisionValue.String(result.Reason);
        outputs["backend"] = VisionValue.String(result.Backend);
        outputs["fallbackUsed"] = VisionValue.Boolean(result.FallbackUsed);
        outputs["algorithmVersion"] = VisionValue.String(result.AlgorithmVersion);
        if (result.Confidence is { } confidence) outputs["confidence"] = VisionValue.Double(confidence);
        if (result.Quality is { } quality) outputs["quality"] = VisionValue.Double(quality);
        if (result.Uncertainty is { } uncertainty) outputs["uncertainty"] = VisionValue.Double(uncertainty);
        if (result.ElapsedMs is { } elapsed) outputs["elapsedMs"] = VisionValue.Double(elapsed);

        summary["success"] = result.Success;
        summary["found"] = result.Found;
        summary["verdict"] = ToWire(result.Verdict);
        summary["reasonCode"] = result.ReasonCode;
        summary["reason"] = result.Reason;
        summary["backend"] = result.Backend;
        summary["fallbackUsed"] = result.FallbackUsed;
        summary["algorithmVersion"] = result.AlgorithmVersion;
        summary["confidence"] = result.Confidence;
        summary["quality"] = result.Quality;
        summary["uncertainty"] = result.Uncertainty;
        summary["elapsedMs"] = result.ElapsedMs;
    }
}