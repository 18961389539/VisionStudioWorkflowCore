using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine;

public static partial class MeasurementResultContract
{

    /// <summary>
    /// 第 9 项：统一可信度判定（measurement-trust-v1）。
    /// <list type="bullet">
    /// <item><description>Error：算法/设备异常（qualityGrade 为 Error 或 Invalid，如标定失效、基准无效）。</description></item>
    /// <item><description>OK：测量条件全部满足且满足公差（或未配置公差门）。</description></item>
    /// <item><description>NG：测量可信且明确超出公差。</description></item>
    /// <item><description>Review：可信度不足（未找到目标、质量门失败、公差超差但质量同时不可信、Uncertain/Skipped）。</description></item>
    /// </list>
    /// 关键原则：只有可信结果才能判 OK/NG；质量不可信时即使公差数值超限也降为 Review，避免把算法噪声当产品超差。
    /// requiresManualReview = Review 或 Error；conditionsMet 只统计测量条件（标定/基准/质量门/找到目标）。
    /// </summary>
    private static void AssessTrust(IReadOnlyDictionary<string, VisionValue> o, Fields f, bool found)
    {
        var grade = f.QualityGrade ?? nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain);
        var calibration = f.CalibrationStatus ?? "NotRequired";
        var calibrationOk = calibration is "Valid" or "NotRequired";
        var datumOk = Bool(o, "datumValid") != false;
        var reason = f.ReasonCode is { Length: > 0 } code && code != "ok" ? code : null;
        var qualityGateFailed = Bool(o, "qualityPassed") == false || IsQualityReason(f.ReasonCode);

        var unmet = new List<string>();
        void AddUnmet(string? unmetCode)
        {
            if (!string.IsNullOrWhiteSpace(unmetCode) && !unmet.Contains(unmetCode, StringComparer.Ordinal)) unmet.Add(unmetCode);
        }

        if (!calibrationOk)
            AddUnmet(calibration == "Unbound" ? "calibrationUnbound" : calibration == "Unknown" ? "calibrationUnknown" : "calibrationInvalid");
        if (!datumOk) AddUnmet("datumInvalid");
        if (!found) AddUnmet(reason ?? "measurementNotFound");
        if (qualityGateFailed) AddUnmet(reason is not null and not "toleranceExceeded" ? reason : "qualityGateFailed");

        var gradeAllowsTrust = grade is nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass)
            or nameof(VisionStudio.Abstractions.AlgorithmOutcome.Fail);
        if (unmet.Count == 0 && !gradeAllowsTrust)
        {
            AddUnmet(reason ?? grade switch
            {
                nameof(VisionStudio.Abstractions.AlgorithmOutcome.Skipped) => "measurementNotFound",
                nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid) => "invalidResult",
                nameof(VisionStudio.Abstractions.AlgorithmOutcome.Error) => "algorithmError",
                _ => "qualityGateFailed"
            });
        }

        var conditionsMet = found && unmet.Count == 0 && gradeAllowsTrust;
        string decision;
        if (grade is nameof(VisionStudio.Abstractions.AlgorithmOutcome.Error)
            or nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid))
            decision = DecisionError;
        else if (!conditionsMet)
            decision = DecisionReview;
        else
            decision = grade == nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass) ? DecisionOk : DecisionNg;

        f.ConditionsMet = conditionsMet;
        f.IsReliable = conditionsMet && decision is DecisionOk or DecisionNg;
        f.Decision = decision;
        f.RequiresManualReview = decision is DecisionReview or DecisionError;
        f.UnmetConditions = unmet;
        f.FailureReason = decision == DecisionOk
            ? "none"
            : unmet.Count > 0 ? unmet[0]
            : decision == DecisionNg ? reason ?? "toleranceExceeded"
            : reason ?? "qualityGateFailed";
    }

    /// <summary>
    /// 3.2 统一质量判定。质量与判定解耦：
    /// <list type="bullet">
    /// <item><description>标定失效/未绑定、基准无效 → Invalid（不可放行，需报警/复检）。</description></item>
    /// <item><description>拟合残差、覆盖率、内点率等质量门失败 → Uncertain（复检，而不是判产品超差）。</description></item>
    /// <item><description>尺寸/公差超差 → Fail。</description></item>
    /// <item><description>未找到目标 → Skipped（必检项禁止放行）。</description></item>
    /// </list>
    /// 节点已有的 reason/reasonCode/verdict 优先，避免统一契约把节点更具体的语义覆盖成泛化结果。
    /// </summary>
    private static void AssessQuality(
        string key,
        IReadOnlyDictionary<string, VisionValue> o,
        IReadOnlyDictionary<string, object?> s,
        Fields f,
        bool found,
        bool passed)
    {
        var calibration = ResolveCalibrationStatus(o);
        f.CalibrationStatus = calibration;

        var reasonCode = NormalizeReasonCode(Str(o, ReasonCode))
            ?? NormalizeReasonCode(Str(o, "reason"))
            ?? NormalizeReasonCode(Str(s, "reasonCode"))
            ?? NormalizeReasonCode(Str(s, "reason"))
            ?? FirstQualityViolation(o)
            ?? "ok";
        f.ReasonCode ??= reasonCode;

        string grade;
        if (calibration is "Invalid" or "Unbound" or "Expired")
        {
            grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid);
            f.ReasonCode = calibration == "Unbound" ? "calibrationUnbound" : "calibrationInvalid";
        }
        else if (Bool(o, "datumValid") == false)
        {
            grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid);
            f.ReasonCode = "datumInvalid";
        }
        else if (!found)
        {
            grade = IsQualityReason(f.ReasonCode)
                ? nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain)
                : nameof(VisionStudio.Abstractions.AlgorithmOutcome.Skipped);
            if (f.ReasonCode == "ok") f.ReasonCode = "measurementNotFound";
        }
        else if (!passed)
        {
            if (f.Tolerance is not null)
            {
                grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Fail);
                f.ReasonCode = f.ReasonCode == "ok" ? "toleranceExceeded" : f.ReasonCode;
            }
            else
            {
                grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain);
                if (f.ReasonCode == "ok") f.ReasonCode = "qualityGateFailed";
            }
        }
        else if (Bool(o, "qualityPassed") == false || IsQualityReason(f.ReasonCode))
        {
            // 质量门失败但节点仍报告可用（例如只做质量评分、不阻断 found）：统一契约降为复检，绝不放行。
            grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain);
        }
        else
        {
            grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass);
        }

        // 节点若已用 AlgorithmResultContract 输出 verdict，则只在比统一判定更保守时采用它（绝不把 Uncertain 抬成 Pass）。
        if (Str(o, "verdict") is { } verdict && TryParseGrade(verdict) is { } explicitGrade
            && Severity(explicitGrade) > Severity(grade))
        {
            grade = explicitGrade;
            if (explicitGrade != nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass) && f.ReasonCode == "ok")
                f.ReasonCode = NormalizeReasonCode(Str(o, ReasonCode)) ?? "nodeVerdict";
        }

        f.QualityGrade = grade;
    }

    private static string ResolveCalibrationStatus(IReadOnlyDictionary<string, VisionValue> o)
    {
        if (Str(o, "calibrationStatus") is { } raw)
        {
            return raw.Trim().ToLowerInvariant() switch
            {
                "bound" or "valid" or "ok" => "Valid",
                "unbound" or "notbound" or "not-bound" => "Unbound",
                "invalid" or "expired" or "failed" => "Invalid",
                "notrequired" or "not-required" or "none" => "NotRequired",
                _ => "Unknown"
            };
        }
        if (Bool(o, "calibrationValid") is { } valid) return valid ? "Valid" : "Invalid";
        return "NotRequired";
    }

    private static string? FirstQualityViolation(IReadOnlyDictionary<string, VisionValue> o)
    {
        var raw = Str(o, "qualityViolationsJson");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var json = JsonDocument.Parse(raw);
            if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() == 0) return null;
            return NormalizeReasonCode(json.RootElement[0].GetString());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>把节点的 kebab-case reason 转成稳定 camelCase reasonCode；已是 camelCase 的原样保留（首字母小写）。</summary>
    private static string? NormalizeReasonCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text.Length > 80 || text.Any(char.IsWhiteSpace)) return null;
        if (!text.Contains('-') && !text.Contains('_') && !text.Contains('.'))
            return char.ToLowerInvariant(text[0]) + text[1..];
        var parts = text.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var builder = new System.Text.StringBuilder(parts[0].ToLowerInvariant());
        for (var i = 1; i < parts.Length; i++)
            builder.Append(char.ToUpperInvariant(parts[i][0])).Append(parts[i][1..].ToLowerInvariant());
        return builder.ToString();
    }

    /// <summary>质量类原因：值得复检（Uncertain），而不是产品超差（Fail）或未执行（Skipped）。</summary>
    private static bool IsQualityReason(string? reasonCode) => reasonCode is
        "insufficientInliers" or "insufficientInlierRatio" or "rmsExceeded" or "residualExceeded"
        or "maxErrorExceeded" or "angleCoverageInsufficient" or "inlierAngleCoverageInsufficient"
        or "pointSpanTooSmall" or "angularGapExceeded" or "centerShiftExceeded"
        or "conditionNumberExceeded" or "qualityGateFailed" or "lowEdgeQuality" or "insufficientResolution";

    private static string? TryParseGrade(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "pass" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass),
        "fail" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Fail),
        "uncertain" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain),
        "invalid" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid),
        "error" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Error),
        "skipped" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Skipped),
        _ => null
    };

    private static int Severity(string grade) => grade switch
    {
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Error) => 4,
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid) => 3,
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Fail) => 2,
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Skipped) => 1,
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain) => 1,
        _ => 0
    };

    private static string BuildDiagnosticsJson(
        string nodeType,
        IReadOnlyDictionary<string, VisionValue> outputs,
        IReadOnlyDictionary<string, object?> summary,
        Fields fields,
        bool found,
        bool passed,
        string unit,
        string backend)
    {
        var raw = Str(outputs, DiagnosticsJson) ?? Str(outputs, "diagnostics") ?? Str(summary, "diagnostics");
        JsonObject root;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                root = JsonNode.Parse(raw) as JsonObject ?? new JsonObject { ["rawDiagnostics"] = raw };
            }
            catch (JsonException)
            {
                root = new JsonObject { ["rawDiagnostics"] = raw };
            }
        }
        else
        {
            root = new JsonObject();
        }

        if (!root.ContainsKey("node")) root["node"] = nodeType;
        // 不覆盖别的统一契约（如 Defect 的 defect-contract-v1）写入的 schema；测量模型用独立键自报版本。
        root["measurementResultSchema"] = "measurement-result-v1";
        root["measurementTrustSchema"] = "measurement-trust-v1";
        root["measurementSemantics"] = new JsonObject
        {
            ["found"] = "true when the node produced a valid measurement result",
            ["passed"] = "found && tolerance/quality gate result; equals found when no gate is configured or the gate was not evaluated",
            ["optionalFields"] = "value/nominal/tolerance/deviation/uncertainty/repeatability/confidence/sampleCount/inlierCount/outlierCount/fitResidual/coverage/edgeStrength/calibrationId/calibrationVersion are omitted from typed outputs when the node has no evidence; summary carries null for consistency",
            ["qualityScore"] = "algorithm-only quality score 0..1 from edge/inlier evidence, NOT validated metrology accuracy and NOT a substitute for measurement uncertainty",
            ["fitResidual"] = "algorithm fit residual in node units (same as residualRms); low residual does not prove equipment accuracy"
        };
        root["trustSemantics"] = "measurement-trust-v1: decision OK/NG only when isReliable=true; Review=insufficient trust; Error=algorithm/equipment abnormal. uncertaintyKind=Validated requires explicit uncertaintyValidated/uncertaintyKind=Validated evidence; otherwise node uncertainty is AlgorithmEstimate or NotAvailable.";

        root[Found] = found;
        root[Passed] = passed;
        root[Unit] = unit;
        root[AlgorithmBackend] = backend;
        SetDouble(Value, fields.Value);
        SetDouble(Nominal, fields.Nominal);
        SetDouble(Tolerance, fields.Tolerance);
        SetDouble(Deviation, fields.Deviation);
        SetDouble(Uncertainty, fields.Uncertainty);
        SetDouble(Repeatability, fields.Repeatability);
        SetDouble(Confidence, fields.Confidence);
        SetLong(SampleCount, fields.SampleCount);
        SetLong(InlierCount, fields.InlierCount);
        SetLong(OutlierCount, fields.OutlierCount);
        root[QualityGrade] = fields.QualityGrade;
        root[ReasonCode] = fields.ReasonCode;
        SetDouble(ResidualRms, fields.ResidualRms);
        SetDouble(CoverageRatio, fields.CoverageRatio);
        SetDouble(QualityScore, fields.QualityScore);
        root[CalibrationStatus] = fields.CalibrationStatus;
        root[Decision] = fields.Decision;
        root[IsReliable] = fields.IsReliable;
        root[ConditionsMet] = fields.ConditionsMet;
        root[RequiresManualReview] = fields.RequiresManualReview;
        root[FailureReason] = fields.FailureReason;
        SetDouble(FitResidual, fields.FitResidual);
        SetDouble(InlierRatio, fields.InlierRatio);
        SetDouble(EdgeStrength, fields.EdgeStrength);
        SetDouble(Coverage, fields.Coverage);
        if (!string.IsNullOrWhiteSpace(fields.CalibrationId)) root[CalibrationId] = fields.CalibrationId;
        if (!string.IsNullOrWhiteSpace(fields.CalibrationVersion)) root[CalibrationVersion] = fields.CalibrationVersion;
        root[UncertaintyKind] = fields.UncertaintyKind;
        if (!string.IsNullOrWhiteSpace(fields.UncertaintySource)) root["uncertaintySource"] = fields.UncertaintySource;
        var unmet = new JsonArray();
        foreach (var item in fields.UnmetConditions) unmet.Add(item);
        root["unmetConditions"] = unmet;
        return root.ToJsonString();

        void SetDouble(string name, double? value)
        {
            if (value is { } number && double.IsFinite(number)) root[name] = number;
        }

        void SetLong(string name, long? value)
        {
            if (value is { } number) root[name] = number;
        }
    }

    private static string DefaultUnit(string nodeType) => nodeType switch
    {
        "measure.regionintensity" or "measure.grayhistogram" or "measure.grayprojection" => "gray-level",
        "measure.colordifference" => "deltaE",
        "measure.textureentropy" => "bit",
        "measure.blobs" => "px^2",
        "measure.parallelism" or "tolerance.drf" => "deg",
        "measure.metrologymodel" => "1",
        _ => "px"
    };

    private static double? EnvelopeTolerance(double lower, double upper)
    {
        if (!double.IsFinite(lower) || lower <= 0) return upper > 0 && double.IsFinite(upper) ? upper : null;
        if (!double.IsFinite(upper) || upper <= 0) return lower;
        return Math.Max(lower, upper);
    }

    private static bool ResolvePassed(IReadOnlyDictionary<string, VisionValue> outputs, bool found)
    {
        if (Bool(outputs, Passed) is { } explicitPassed) return explicitPassed;
        if (Bool(outputs, "withinTolerance") is { } within)
        {
            if (Bool(outputs, "toleranceEnabled") is { } toleranceEnabled) return found && (!toleranceEnabled || within);
            if (Bool(outputs, "gateEnabled") is { } gateEnabled) return found && (!gateEnabled || within);
            if (Str(outputs, "evaluationState") is { } state)
            {
                var normalized = state.Trim().ToLowerInvariant();
                if (normalized is "not-evaluated" or "not-measured" or "measurement-only") return found;
                return found && within;
            }
            if (Str(outputs, "reason") is { } reason && IsNotEvaluatedReason(reason)) return found;
            return found && within;
        }
        if (Bool(outputs, "qualityPassed") is { } qualityPassed) return found && qualityPassed;
        if (Bool(outputs, "datumValid") is { } datumValid) return found && datumValid;
        return found;
    }

    private static bool IsNotEvaluatedReason(string reason) => reason.Trim().ToLowerInvariant() is
        "tolerance-disabled" or "not-evaluated" or "measurement-only" or "not-measured";

    private sealed record MeasurementResultFields(
        bool Found,
        bool Passed,
        double? Value,
        string Unit,
        double? Nominal,
        double? Tolerance,
        double? Deviation,
        double? Uncertainty,
        double? Repeatability,
        double? Confidence,
        long? SampleCount,
        long? InlierCount,
        long? OutlierCount,
        string AlgorithmBackend,
        string DiagnosticsJson,
        string QualityGrade,
        string ReasonCode,
        double? ResidualRms,
        double? CoverageRatio,
        double? QualityScore,
        string CalibrationStatus,
        string Decision,
        bool IsReliable,
        bool ConditionsMet,
        bool RequiresManualReview,
        string FailureReason,
        double? FitResidual,
        double? InlierRatio,
        double? EdgeStrength,
        double? Coverage,
        string? CalibrationId,
        string? CalibrationVersion,
        string UncertaintyKind,
        double? ConfidenceIntervalLower,
        double? ConfidenceIntervalUpper,
        double? ConfidenceLevel,
        bool? ReleaseBlocked,
        string? ModelVersion,
        string? TemplateVersion,
        string? ThresholdVersion);

    // ---- 输出/摘要读取辅助 ----

    private static bool HasKey(IReadOnlyDictionary<string, VisionValue> outputs, string name)
    {
        if (outputs.ContainsKey(name)) return true;
        foreach (var key in outputs.Keys)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool TryGet(IReadOnlyDictionary<string, VisionValue> outputs, string name, out VisionValue value)
    {
        if (outputs.TryGetValue(name, out value!)) return true;
        foreach (var pair in outputs)
        {
            if (!string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = pair.Value;
            return true;
        }
        value = null!;
        return false;
    }

    private static bool? Bool(IReadOnlyDictionary<string, VisionValue> outputs, string name)
        => TryGet(outputs, name, out var value) && value.Value is bool flag ? flag : null;

    private static double? Num(IReadOnlyDictionary<string, VisionValue> outputs, string name)
    {
        if (!TryGet(outputs, name, out var value)) return null;
        return value.Value switch
        {
            double number => double.IsFinite(number) ? number : null,
            float number => float.IsFinite(number) ? number : null,
            int number => number,
            long number => number,
            short number => number,
            byte number => number,
            decimal number => (double)number,
            _ => null
        };
    }

    private static long? Int(IReadOnlyDictionary<string, VisionValue> outputs, string name)
    {
        if (!TryGet(outputs, name, out var value)) return null;
        return value.Value switch
        {
            long number => number,
            int number => number,
            short number => number,
            byte number => number,
            double number when double.IsFinite(number) && Math.Abs(number - Math.Round(number)) < 1e-9 => (long)Math.Round(number),
            _ => null
        };
    }

    private static string? Str(IReadOnlyDictionary<string, VisionValue> outputs, string name)
        => TryGet(outputs, name, out var value) && value.Value is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static string? Str(IReadOnlyDictionary<string, object?> summary, string name)
    {
        if (summary.TryGetValue(name, out var exact) && exact is string exactText && !string.IsNullOrWhiteSpace(exactText))
            return exactText;
        foreach (var pair in summary)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase) && pair.Value is string text && !string.IsNullOrWhiteSpace(text))
                return text;
        return null;
    }

    private static double? SummaryNum(IReadOnlyDictionary<string, object?> summary, string name)
    {
        if (!summary.TryGetValue(name, out var value)) return null;
        return value switch
        {
            double number when double.IsFinite(number) => number,
            float number when float.IsFinite(number) => number,
            int number => number,
            long number => number,
            _ => null
        };
    }
}
