using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 坐标节点统一诊断信封（2026-12-18）：<c>valid / found / errorCode / warningCount / sourceFrame /
/// targetFrame / unit / transformPath / conditionNumber / residual / diagnosticsJson</c>。
///
/// 语义约定：
/// <list type="bullet">
/// <item><description><c>valid</c>：坐标结果的有效性标记（来自统一坐标的 Valid，变换节点按输入传播）；</description></item>
/// <item><description><c>found</c>：本次执行是否得到结果（成功返回恒为 true；失败以异常表达，不产出部分结果）；</description></item>
/// <item><description><c>errorCode</c>：成功为 <c>none</c>；失败时写入异常消息前缀（<c>{nodeType} errorCode=…: …</c>）；</description></item>
/// <item><description><c>warningCount</c> / <c>diagnosticsJson.warnings</c>：未校验坐标系、invalid 坐标、
/// 非刚性/镜像变换、来源不完整、坐标系树去重等软告警计数与代码列表；</description></item>
/// <item><description><c>sourceFrame</c> / <c>targetFrame</c>：本次坐标/变换跨越的起止坐标系（frameTree 没有单一
/// 起止系，故不输出这两个端口）；</description></item>
/// <item><description><c>transformPath</c>：本次实际经过的坐标系链，格式 <c>A -&gt; B -&gt; C</c>；
/// 单坐标系数值为单个坐标系名，frameTree 为空串；</description></item>
/// <item><description><c>conditionNumber</c>：所用线性映射的条件数（2×2 场景为 1-范数条件数），
/// 不涉及线性映射的节点为 0；</description></item>
/// <item><description><c>residual</c>：本次操作的内部闭合/校验残差（逆变换往返残差、三维刚体矩阵残差、
/// 坐标系树反向边闭合残差），精确或不适用的节点为 0；</description></item>
/// <item><description><c>diagnosticsJson</c>：与 <c>diagnostics</c> 同内容的 JSON，顶层合并上述信封字段，
/// 并保留节点原有诊断字段。</description></item>
/// </list>
/// </summary>
internal readonly record struct CoordinateEnvelope
{
    public const string NoneErrorCode = "none";

    public CoordinateEnvelope()
    {
        Valid = true;
        Found = true;
        ErrorCode = NoneErrorCode;
        Warnings = Array.Empty<string>();
        SourceFrame = null;
        TargetFrame = null;
        Unit = null;
        TransformPath = null;
        ConditionNumber = 0;
        Residual = 0;
    }

    public bool Valid { get; init; }
    public bool Found { get; init; }
    public string ErrorCode { get; init; }
    public IReadOnlyList<string> Warnings { get; init; }
    public string? SourceFrame { get; init; }
    public string? TargetFrame { get; init; }
    public string? Unit { get; init; }
    public string? TransformPath { get; init; }
    public double ConditionNumber { get; init; }
    public double Residual { get; init; }
    public int WarningCount => Warnings.Count;
}

/// <summary>坐标节点软告警代码（写入 warningCount / diagnosticsJson.warnings，不使节点失败）。</summary>
internal static class CoordinateWarnings
{
    public const string UnverifiedFrame = "unverified-frame";
    public const string InvalidCoordinate = "invalid-coordinate";
    public const string NonRigidTransform = "non-rigid-transform";
    public const string HandednessChanged = "handedness-changed";
    public const string ProvenanceIncomplete = "provenance-incomplete";
    public const string DuplicateEdgesRemoved = "duplicate-edges-removed";
    public const string NearSingularMatrix = "near-singular-matrix";
    public const string NonRigidLineDistortion = "non-rigid-line-distortion";
    public const string LineLengthChanged = "line-length-changed";
    public const string LineDirectionChanged = "line-direction-changed";
    public const string CalibrationExtrapolation = "calibration-extrapolation";
    public const string CalibrationAssetUnbound = "calibration-asset-unbound";

    public static IReadOnlyList<string> Collect(params (bool Condition, string Code)[] rules)
    {
        List<string>? collected = null;
        foreach (var (condition, code) in rules)
            if (condition) (collected ??= []).Add(code);
        return collected is null ? Array.Empty<string>() : collected;
    }
}

/// <summary>
/// 坐标节点统一输出/异常入口。
/// <see cref="Finish"/> 把信封字段并入输出、摘要与诊断 JSON；<see cref="Guard"/> 保证任何
/// <see cref="InvalidOperationException"/> 都以 <c>{nodeType} errorCode={code}: …</c> 并附结构化失败信息抛出，
/// 抛出的仍是 <see cref="InvalidOperationException"/>（不改变既有失败语义与异常类型）。
/// </summary>
internal static class CoordinateNodeDiagnostics
{
    public static NodeExecutorResult Finish(string nodeType, NodeExecutorResult raw, CoordinateEnvelope envelope)
    {
        var conditionNumber = double.IsFinite(envelope.ConditionNumber) ? envelope.ConditionNumber : 0;
        var residual = double.IsFinite(envelope.Residual) ? envelope.Residual : 0;
        var transformPath = envelope.TransformPath ?? string.Empty;

        var outputs = new Dictionary<string, VisionValue>(raw.Outputs, StringComparer.OrdinalIgnoreCase);
        var diagnostic = ReadDiagnosticObject(outputs);
        ApplyDiagnosticFields(diagnostic, nodeType, envelope, conditionNumber, residual, transformPath);
        var json = diagnostic.ToJsonString();

        outputs["valid"] = VisionValue.Boolean(envelope.Valid);
        outputs["found"] = VisionValue.Boolean(envelope.Found);
        outputs["errorCode"] = VisionValue.String(envelope.ErrorCode);
        outputs["warningCount"] = VisionValue.Integer(envelope.WarningCount);
        if (!string.IsNullOrEmpty(envelope.SourceFrame)) outputs["sourceFrame"] = VisionValue.String(envelope.SourceFrame);
        if (!string.IsNullOrEmpty(envelope.TargetFrame)) outputs["targetFrame"] = VisionValue.String(envelope.TargetFrame);
        if (!string.IsNullOrEmpty(envelope.Unit)) outputs["unit"] = VisionValue.String(envelope.Unit);
        outputs["transformPath"] = VisionValue.String(transformPath);
        outputs["conditionNumber"] = VisionValue.Double(conditionNumber);
        outputs["residual"] = VisionValue.Double(residual);
        outputs["diagnostics"] = VisionValue.String(json);
        outputs["diagnosticsJson"] = VisionValue.String(json);

        var summary = new Dictionary<string, object?>(raw.Summary, StringComparer.OrdinalIgnoreCase)
        {
            ["valid"] = envelope.Valid,
            ["found"] = envelope.Found,
            ["errorCode"] = envelope.ErrorCode,
            ["warningCount"] = envelope.WarningCount,
            ["warnings"] = envelope.Warnings,
            ["transformPath"] = transformPath,
            ["conditionNumber"] = conditionNumber,
            ["residual"] = residual,
            ["diagnostics"] = json,
            ["diagnosticsJson"] = json
        };
        if (!string.IsNullOrEmpty(envelope.SourceFrame)) summary["sourceFrame"] = envelope.SourceFrame;
        if (!string.IsNullOrEmpty(envelope.TargetFrame)) summary["targetFrame"] = envelope.TargetFrame;
        if (!string.IsNullOrEmpty(envelope.Unit)) summary["unit"] = envelope.Unit;

        return new NodeExecutorResult(outputs, summary, raw.Overlays);
    }

    /// <summary>
    /// 包装坐标节点主体：同步失败统一补 <c>errorCode</c> 与结构化失败诊断；
    /// 已带统一前缀的异常原样透传，参数空值等编程错误不在捕获范围。
    /// </summary>
    public static ValueTask<NodeExecutorResult> Guard(string nodeType, Func<ValueTask<NodeExecutorResult>> execute)
    {
        try
        {
            return execute();
        }
        catch (InvalidOperationException ex) when (!ex.Message.StartsWith(nodeType + " errorCode=", StringComparison.Ordinal))
        {
            throw Unify(nodeType, ex);
        }
    }

    private static InvalidOperationException Unify(string nodeType, InvalidOperationException exception)
    {
        var errorCode = CoordinateErrorClassifier.Classify(exception.Message);
        var failure = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["node"] = nodeType,
            ["valid"] = false,
            ["found"] = false,
            ["errorCode"] = errorCode,
            ["warningCount"] = 0
        });
        return new InvalidOperationException($"{nodeType} errorCode={errorCode}: {exception.Message} {failure}", exception);
    }

    private static JsonObject ReadDiagnosticObject(IReadOnlyDictionary<string, VisionValue> outputs)
    {
        if (outputs.TryGetValue("diagnostics", out var existing) && existing.Value is string text && text.Length > 0)
        {
            try
            {
                if (JsonNode.Parse(text) is JsonObject parsed) return parsed;
            }
            catch (JsonException)
            {
                // 非 JSON 的旧诊断文本：放弃保留原文，按信封重建（不抛错，避免诊断输出阻塞节点结果）。
            }
        }
        return new JsonObject();
    }

    private static void ApplyDiagnosticFields(
        JsonObject diagnostic,
        string nodeType,
        CoordinateEnvelope envelope,
        double conditionNumber,
        double residual,
        string transformPath)
    {
        diagnostic["node"] = nodeType;
        diagnostic["valid"] = envelope.Valid;
        diagnostic["found"] = envelope.Found;
        diagnostic["errorCode"] = envelope.ErrorCode;
        diagnostic["warningCount"] = envelope.WarningCount;
        var warnings = new JsonArray();
        foreach (var warning in envelope.Warnings) warnings.Add(warning);
        diagnostic["warnings"] = warnings;
        if (!string.IsNullOrEmpty(envelope.SourceFrame)) diagnostic["sourceFrame"] = envelope.SourceFrame;
        if (!string.IsNullOrEmpty(envelope.TargetFrame)) diagnostic["targetFrame"] = envelope.TargetFrame;
        if (!string.IsNullOrEmpty(envelope.Unit)) diagnostic["unit"] = envelope.Unit;
        diagnostic["transformPath"] = transformPath;
        diagnostic["conditionNumber"] = conditionNumber;
        diagnostic["residual"] = residual;
    }
}

/// <summary>
/// 把坐标节点抛出的人类可读失败信息归类为稳定 errorCode。规则按"具体 → 宽泛"排列，
/// 未命中任何规则时回落到 <c>invalidInput</c>，保证失败永远带码而不是空字符串。
/// </summary>
internal static class CoordinateErrorClassifier
{
    public static string Classify(string? message)
    {
        var text = message ?? string.Empty;
        static bool Has(string source, string token) => source.Contains(token, StringComparison.OrdinalIgnoreCase);

        // 显式语义标记（历史诊断已带 token 的优先原样沿用）
        if (Has(text, "conflictingInputs")) return "conflictingInputs";
        if (Has(text, "originValidityUnconfirmed")) return "originValidityUnconfirmed";
        if (Has(text, "coordinateSpaceMismatch")) return "coordinateSpaceMismatch";
        if (Has(text, "labelCountMismatch")) return "labelCountMismatch";
        if (Has(text, "outOfRange")) return "outOfRange";
        if (Has(text, "out of range")) return "outOfRange";
        if (Has(text, "outOfWorkspace")) return "outOfWorkspace";
        if (Has(text, "handednessMismatch")) return "handednessMismatch";
        if (Has(text, "negativeDepth")) return "negativeDepth";
        if (Has(text, "invalidDepth")) return "invalidDepth";
        if (Has(text, "covarianceInvalid")) return "covarianceInvalid";
        if (Has(text, "chainFrameMismatch")) return "chainFrameMismatch";
        if (Has(text, "chainUnitMismatch")) return "chainUnitMismatch";
        if (Has(text, "chainInvalid")) return "invalidChain";
        if (Has(text, "cloudInvalid")) return "invalidCloud";
        if (Has(text, "typeMismatch")) return "typeMismatch";
        if (Has(text, "missingInput")) return "missingInput";
        if (Has(text, "poseRequired") || Has(text, "transformRequired") || Has(text, "lineRequired") || Has(text, "calibrationRequired")
            || Has(text, "poseSourceRequired")) return "missingInput";
        if (Has(text, "robotTargetRequiresCalibration")) return "robotTargetRequiresCalibration";
        if (Has(text, "guidanceModeInvalid") || Has(text, "calibrationAssetIncomplete") || Has(text, "invalidWorkspace")
            || Has(text, "lineKindInvalid") || Has(text, "directionInvalid") || Has(text, "pixelConventionInvalid")
            || Has(text, "imageScaleInvalid") || Has(text, "distortionModeInvalid") || Has(text, "calibrationInvalid")
            || Has(text, "extrinsicsInvalid") || Has(text, "regionInvalid") || Has(text, "unsupportedDistortionModel")
            || Has(text, "rayParallelToPlane") || Has(text, "poseSourceMismatch") || Has(text, "confidenceInvalid")
            || Has(text, "confidenceTooLow") || Has(text, "rotationOptionsInvalid") || Has(text, "planeOrientationDegenerate")
            || Has(text, "poseMapDegenerate")) return "invalidParameter";
        if (Has(text, "distortionInversionFailed")) return "outOfRange";
        if (Has(text, "workspaceOutOfBounds")) return "outOfRange";
        if (Has(text, "planeInvalid")) return "planeInvalid";
        if (Has(text, "assetHashMismatch")) return "assetHashMismatch";
        if (Has(text, "hashMismatch")) return "hashMismatch";
        if (Has(text, "assetMismatch")) return "assetMismatch";
        if (Has(text, "matrixOrderMismatch")) return "matrixOrderMismatch";
        if (Has(text, "matrixInvalid")) return "invalidMatrix";
        if (Has(text, "assetInvalid")) return "invalidAsset";
        if (Has(text, "unsupportedMatrix")) return "unsupportedMatrix";
        if (Has(text, "transformNotYetValid")) return "transformNotYetValid";
        if (Has(text, "transformExpired")) return "transformExpired";
        if (Has(text, "notYetValid")) return "notYetValid";
        if (Has(text, "expired")) return "expired";
        if (Has(text, "projectivePoleCrossing") || Has(text, "line at infinity")) return "projectivePoleCrossing";
        if (Has(text, "handednessChanged") || Has(text, "mirrors orientation")) return "handednessChanged";
        if (Has(text, "handednessConflict") || Has(text, "cannot declare LeftHanded")) return "handednessConflict";
        if (Has(text, "implicitCoordinateGuess") || Has(text, "must use pixel unit") || Has(text, "must use a mechanical unit"))
            return "implicitCoordinateGuess";
        if (Has(text, "matrixInvalid") || Has(text, "must be a finite row-major 4x4 matrix")) return "invalidRigidTransform";
        if (Has(text, "is not a rigid transform")) return "invalidRigidTransform";
        if (Has(text, "frameMismatch")) return "frameMismatch";
        if (Has(text, "unitMismatch")) return "unitMismatch";

        // 坐标系/单位不匹配：RequireFrameUnitMatch（frameMatch=/unitMatch=）与 distance 的 mismatch (frame,unit)
        var mismatchLabel = text.IndexOf("mismatch (", StringComparison.OrdinalIgnoreCase);
        if (mismatchLabel >= 0)
        {
            var close = text.IndexOf(')', mismatchLabel);
            var label = close > mismatchLabel ? text[mismatchLabel..close] : text[mismatchLabel..];
            var frame = Has(label, "frame");
            var unit = Has(label, "unit");
            if (frame && unit) return "frameUnitMismatch";
            if (frame) return "frameMismatch";
            if (unit) return "unitMismatch";
        }
        if (Has(text, "frameMatch=") || Has(text, "unitMatch="))
        {
            var frame = Has(text, "frameMatch=False");
            var unit = Has(text, "unitMatch=False");
            if (frame && unit) return "frameUnitMismatch";
            if (frame) return "frameMismatch";
            if (unit) return "unitMismatch";
        }

        if (Has(text, "cycleDetected") || Has(text, "closed loop")) return "cycleDetected";
        if (Has(text, "multipleRoots") || Has(text, "multiple root")) return "multipleRoots";
        if (Has(text, "multipleParents") || Has(text, "multiple parents")) return "multipleParents";
        if (Has(text, "duplicateFrameName") || Has(text, "duplicate coordinate frame name")) return "duplicateFrameName";
        if (Has(text, "invalidValidity")) return "invalidValidity";
        if (Has(text, "invalidTransformKind")) return "invalidParameter";
        if (Has(text, "unknown frame")) return "unknownFrame";
        if (Has(text, "not in the connected frame tree")) return "unknownFrame";
        if (Has(text, "no path from")) return "noPath";
        if (Has(text, "conflicting duplicate edge") || Has(text, "conflicting reverse edges") || Has(text, "not inverses") || Has(text, "share a unit"))
            return "conflictingGraph";
        if (Has(text, "is unverified because no frame tree")) return "unverifiedFrame";

        // 数值与矩阵健康度
        if (Has(text, "condition number") || Has(text, "not numerically stable")) return "illConditioned";
        if (Has(text, "degenerate transformed line")) return "degenerateGeometry";
        if (Has(text, "singular") || Has(text, "near-degenerate") || Has(text, "degenerate") || Has(text, "collapsed")
            || Has(text, "zero scale"))
            return "degenerateTransform";
        if (Has(text, "frameContractJson")) return "invalidFrameContract";
        if (Has(text, "timestamp")) return "invalidTimestamp";

        // 语法/参数/几何校验
        if (Has(text, "syntax error") || Has(text, "transformsJson") || Has(text, "JSON line") || Has(text, "expected object"))
            return "invalidJson";
        if (Has(text, "minLength")) return "lengthBelowMinimum";
        if (Has(text, "within +/-") || Has(text, "beyond +/-") || Has(text, "within 0..") || Has(text, "rangeExceeded") || Has(text, "exceeds")
            || Has(text, "at most 256"))
            return "outOfRange";
        if (Has(text, "must be a finite") || Has(text, "must be finite") || Has(text, "is not finite") || Has(text, "non-finite")
            || Has(text, "NaN") || Has(text, "Infinity") || Has(text, "nonFinite"))
            return "nonFinite";
        if (Has(text, "frame must be") || Has(text, "frame must name") || Has(text, "frame must differ")
            || Has(text, "must name a coordinate frame") || Has(text, "frame name is too long")
            || Has(text, "is not supported here"))
        {
            if (Has(text, "unit") && Has(text, "is not supported here")) return "invalidUnit";
            return "invalidFrame";
        }
        if (Has(text, "unit") && (Has(text, "not supported") || Has(text, "unsupported") || Has(text, "must name a unit") || Has(text, "unit '")))
            return "invalidUnit";
        if (Has(text, "must be non-empty") || Has(text, "must differ") || Has(text, "must both be")
            || Has(text, "accepts at most") || Has(text, "order must be") || Has(text, "metric must be")
            || Has(text, "coincidenceTolerance") || Has(text, "requires at least") || Has(text, "expects schemaVersion")
            || Has(text, "not supported here"))
            return "invalidParameter";
        if (Has(text, "must be")) return "invalidParameter";
        return "invalidInput";
    }
}
