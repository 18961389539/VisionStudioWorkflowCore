using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>算法防错守卫所需的上下文：图像是否为空、标定是否有效、模型是否加载、上游是否成功、是否使用陈旧结果。</summary>
public sealed record AlgorithmGuardContext(
    bool ImageEmpty = false,
    bool? CalibrationValid = null,
    bool? ModelLoaded = null,
    bool? UpstreamSucceeded = null,
    bool UsedStaleResult = false);

/// <summary>一条守卫命中结果：稳定 code + 分级 + 建议降级判定 + 可读原因。</summary>
public sealed record AlgorithmGuardFinding(string Code, string Severity, AlgorithmOutcome SuggestedVerdict, string Message);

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

    /// <summary>六种结果对应的生产默认处置（Pass 放行 / Fail 剔除 / Uncertain 复检 / Invalid 报警复检 / Error 异常 / Skipped 禁放）。</summary>
    public static ProductionDisposition DefaultProductionDisposition(AlgorithmOutcome outcome) => outcome switch
    {
        AlgorithmOutcome.Pass => ProductionDisposition.Release,
        AlgorithmOutcome.Fail => ProductionDisposition.Reject,
        AlgorithmOutcome.Uncertain => ProductionDisposition.Reinspect,
        AlgorithmOutcome.Invalid => ProductionDisposition.AlarmOrReinspect,
        AlgorithmOutcome.Error => ProductionDisposition.ErrorHandling,
        AlgorithmOutcome.Skipped => ProductionDisposition.BlockRelease,
        _ => ProductionDisposition.Reinspect
    };

    public static string DispositionWire(ProductionDisposition disposition) => disposition switch
    {
        ProductionDisposition.Release => "release",
        ProductionDisposition.Reject => "reject",
        ProductionDisposition.Reinspect => "reinspect",
        ProductionDisposition.AlarmOrReinspect => "alarm-or-reinspect",
        ProductionDisposition.ErrorHandling => "error-handling",
        ProductionDisposition.BlockRelease => "block-release",
        _ => "reinspect"
    };

    /// <summary>
    /// 归一化：Pass 必须同时满足 Success 与 Found。执行失败却判 Pass → Error；
    /// 未找到目标却判 Pass → Skipped（绝非 Pass）。这是防止“没找到目标却判定合格”的最后一道闸。
    /// </summary>
    public static AlgorithmResult Normalize(AlgorithmResult result)
    {
        if (result.Verdict != AlgorithmOutcome.Pass) return result;
        if (!result.Success)
            return result with
            {
                Verdict = AlgorithmOutcome.Error,
                ReasonCode = "pass-on-failure",
                Reason = "Pass verdict cannot be emitted when the algorithm did not succeed."
            };
        if (!result.Found)
            return result with
            {
                Verdict = AlgorithmOutcome.Skipped,
                ReasonCode = "not-found-cannot-pass",
                Reason = "Pass verdict cannot be emitted when no target was found."
            };
        return result;
    }

    /// <summary>
    /// 生产防错守卫：识别五类必须阻断的情形——没找到目标却 Pass、图像为空仍检测、标定失效仍 Pass、
    /// AI 模型加载失败仍 Pass、上游失败后使用陈旧结果仍 Pass。返回问题清单（空表示干净）。
    /// </summary>
    public static IReadOnlyList<AlgorithmGuardFinding> EvaluateGuards(AlgorithmResult result, AlgorithmGuardContext context)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(context);
        var findings = new List<AlgorithmGuardFinding>();

        if (!result.Success && result.Verdict == AlgorithmOutcome.Pass)
            findings.Add(new AlgorithmGuardFinding("pass-on-failure", "error", AlgorithmOutcome.Error,
                "Algorithm failed but verdict was Pass."));
        else if (result.Success && !result.Found && result.Verdict == AlgorithmOutcome.Pass)
            findings.Add(new AlgorithmGuardFinding("not-found-cannot-pass", "error", AlgorithmOutcome.Skipped,
                "No target found but verdict was Pass."));

        if (context.ImageEmpty && (result.Success || result.Verdict == AlgorithmOutcome.Pass))
            findings.Add(new AlgorithmGuardFinding("empty-image", "error", AlgorithmOutcome.Invalid,
                "Empty image must not be inspected."));

        if (context.CalibrationValid == false && result.Verdict == AlgorithmOutcome.Pass)
            findings.Add(new AlgorithmGuardFinding("calibration-invalid", "error", AlgorithmOutcome.Invalid,
                "Calibration is invalid but a Pass verdict was emitted."));

        if (context.ModelLoaded == false && result.Verdict == AlgorithmOutcome.Pass)
            findings.Add(new AlgorithmGuardFinding("model-load-failed", "error", AlgorithmOutcome.Error,
                "AI model failed to load but a Pass verdict was emitted."));

        if (context.UsedStaleResult && result.Verdict == AlgorithmOutcome.Pass)
            findings.Add(new AlgorithmGuardFinding("stale-upstream-result", "error", AlgorithmOutcome.Invalid,
                "Pass verdict reused a stale upstream result after an upstream failure."));

        return findings;
    }

    /// <summary>归一化 + 应用守卫：命中任一问题时把 verdict 降级为最严重的问题判定并记录原因，绝不残留 Pass。</summary>
    public static AlgorithmResult ApplyGuards(AlgorithmResult result, AlgorithmGuardContext context)
    {
        var normalized = Normalize(result);
        var findings = EvaluateGuards(normalized, context);
        if (findings.Count == 0) return normalized;

        var verdict = findings
            .Select(finding => finding.SuggestedVerdict)
            .OrderByDescending(SeverityRank)
            .First();
        var codes = string.Join(",", findings.Select(finding => finding.Code).Distinct(StringComparer.Ordinal));
        var reason = string.Join(" ", findings.Select(finding => finding.Message));
        return normalized with { Verdict = verdict, ReasonCode = codes, Reason = reason };
    }

    private static int SeverityRank(AlgorithmOutcome outcome) => outcome switch
    {
        AlgorithmOutcome.Error => 3,
        AlgorithmOutcome.Invalid => 2,
        AlgorithmOutcome.Skipped => 1,
        AlgorithmOutcome.Uncertain => 0,
        _ => -1
    };

    /// <summary>把标准结果写入 outputs/summary（additive，不删除既有端口）。写入前先归一化，保证 Pass 语义自洽。</summary>
    public static void Append(AlgorithmResult result, IDictionary<string, VisionValue> outputs, IDictionary<string, object?> summary)
    {
        ArgumentNullException.ThrowIfNull(result);
        result = Normalize(result);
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