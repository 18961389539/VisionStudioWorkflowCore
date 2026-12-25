using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 参数默认值回填声明：目录新增参数时（schemaVersion 提升），把旧执行器硬编码的 fallback 显式写进
/// 历史工作流，保证升级前后语义一致且可审计。
/// </summary>
public sealed record NodeParameterBackfill(string Parameter, object Value, string Reason);

/// <summary>
/// 声明式参数契约迁移规则：目标节点类型、目标 schemaVersion、规则标识与需要回填的默认值。
/// </summary>
public sealed record NodeParameterMigrationRule(
    string NodeType,
    int ToSchemaVersion,
    string RuleId,
    IReadOnlyList<NodeParameterBackfill> Backfills);

/// <summary>
/// 节点参数级契约迁移（2026-12-22 从 <see cref="NodeContractMigrator"/> 抽出并扩展）。
///
/// 两类规则：
/// <list type="number">
/// <item>历史别名/改名参数的改写（保留原有逐节点规则，语义等价）；</item>
/// <item><see cref="Rules"/> 中的声明式默认值回填：目录新增参数后，旧文档缺失这些参数时按旧执行器
/// 的缺省行为显式回填，保证「历史工作流加载后保持原有语义」，并让缺失的新参数有明确记录。</item>
/// </list>
/// </summary>
public static class NodeParameterMigration
{
    /// <summary>
    /// 目录新增参数时的回填表。只回填缺失键；用户显式设置的值永远不会被覆盖。
    /// 每个条目的 Value 必须等于新增参数在目录中的 defaultValue，也等于迁移前执行器的字面量 fallback。
    /// </summary>
    public static IReadOnlyList<NodeParameterMigrationRule> Rules { get; } =
    [
        new(
            NodeType: "jlvision.imageGen",
            ToSchemaVersion: 3,
            RuleId: "jlvision.imageGen.v2-to-v3",
            Backfills:
            [
                new("outputBitDepth", "auto", "Legacy executor fallback (no post-generation depth conversion) kept when the schema declares the parameter."),
                new("outputColorSpace", "auto", "Legacy executor fallback (keep generator channel layout) kept when the schema declares the parameter."),
                new("pixelBudget", 64_000_000, "Legacy executor fallback (64 MP secondary budget combined with maxOutputPixels) kept when the schema declares the parameter.")
            ]),
        new(
            NodeType: "measure.caliper",
            ToSchemaVersion: 4,
            RuleId: "measure.caliper.v3-to-v4",
            Backfills:
            [
                new("suppressGlare", true, "Executor default glare suppression enabled."),
                new("blurCompensation", true, "Executor default subpixel blur compensation enabled.")
            ]),
        new(
            NodeType: "measure.caliperWidth",
            ToSchemaVersion: 3,
            RuleId: "measure.caliperWidth.v2-to-v3",
            Backfills:
            [
                new("suppressGlare", true, "Executor default glare suppression enabled."),
                new("blurCompensation", true, "Executor default subpixel blur compensation enabled.")
            ]),
        new(
            NodeType: "measure.caliperArray",
            ToSchemaVersion: 3,
            RuleId: "measure.caliperArray.v2-to-v3",
            Backfills:
            [
                new("suppressGlare", true, "Executor default glare suppression enabled."),
                new("blurCompensation", true, "Executor default subpixel blur compensation enabled.")
            ]),
        new(
            NodeType: "measure.caliperLine",
            ToSchemaVersion: 3,
            RuleId: "measure.caliperLine.v2-to-v3",
            Backfills:
            [
                new("suppressGlare", true, "Executor default glare suppression enabled."),
                new("blurCompensation", true, "Executor default subpixel blur compensation enabled.")
            ]),
        new(
            NodeType: "measure.caliperCircle",
            ToSchemaVersion: 3,
            RuleId: "measure.caliperCircle.v2-to-v3",
            Backfills:
            [
                new("suppressGlare", true, "Executor default glare suppression enabled."),
                new("blurCompensation", true, "Executor default subpixel blur compensation enabled.")
            ]),
        new(
            NodeType: "defect.dataset",
            ToSchemaVersion: 2,
            RuleId: "defect.dataset.v1-to-v2",
            Backfills:
            [
                new("autoCollectHardSamples", false, "Legacy defect.dataset behavior kept automatic hard-sample collection disabled."),
                new("hardSampleConfidenceMin", 0.35, "Default lower confidence bound for gray-zone hard samples."),
                new("hardSampleConfidenceMax", 0.75, "Default upper confidence bound for gray-zone hard samples."),
                new("flagForReview", false, "Default manual review flag disabled."),
                new("hardSampleKind", "uncertain", "Default hard-sample kind.")
            ]),
        new(
            NodeType: "inference.classification",
            ToSchemaVersion: 2,
            RuleId: "inference.classification.v1-to-v2",
            Backfills:
            [
                new("inputLayout", "nchw", "Default ONNX input tensor layout."),
                new("activation", "none", "Default post-network activation."),
                new("executionProvider", "cpu", "Default ONNX Runtime execution provider.")
            ]),
        new(
            NodeType: "inference.obb",
            ToSchemaVersion: 2,
            RuleId: "inference.obb.v1-to-v2",
            Backfills:
            [
                new("inputLayout", "nchw", "Default ONNX input tensor layout."),
                new("activation", "none", "Default post-network activation."),
                new("executionProvider", "cpu", "Default ONNX Runtime execution provider.")
            ]),
        new(
            NodeType: "recognition.ocr",
            ToSchemaVersion: 2,
            RuleId: "recognition.ocr.v1-to-v2",
            Backfills:
            [
                new("preprocessPreset", "none", "Default OCR preprocessing preset."),
                new("claheClipLimit", 2.5, "Default CLAHE clip limit."),
                new("rotationMode", "none", "Default OCR rotation mode."),
                new("rotationAngleDeg", 0.0, "Default OCR rotation angle."),
                new("arcMode", "none", "Default OCR arc unwarp mode."),
                new("arcCenterX", 0.0, "Default OCR arc center X."),
                new("arcCenterY", 0.0, "Default OCR arc center Y."),
                new("arcInnerRadius", 20.0, "Default OCR arc inner radius."),
                new("arcOuterRadius", 80.0, "Default OCR arc outer radius."),
                new("arcStartAngleDeg", 0.0, "Default OCR arc start angle."),
                new("arcEndAngleDeg", 360.0, "Default OCR arc end angle."),
                new("separateTouchingChars", false, "Default OCR touching char separation disabled."),
                new("touchingKernelSize", 2, "Default OCR touching char kernel size."),
                new("templateVersion", string.Empty, "Default empty template version."),
                new("expectedText", string.Empty, "Default empty expected text."),
                new("expectedLength", 0, "Default expected character count (0=off)."),
                new("expectedPositions", string.Empty, "Default empty expected positions JSON."),
                new("allowedCharset", string.Empty, "Default empty strict allowed charset."),
                new("regexPattern", string.Empty, "Default empty regex pattern."),
                new("positionalPattern", string.Empty, "Default empty positional pattern."),
                new("uncertainCharThreshold", 0.75, "Default uncertain character threshold."),
                new("minCharQuality", 0, "Default minimum character quality (0=off)."),
                new("maxPositionDeviationPx", 0, "Default maximum position deviation (0=off)."),
                new("maxSpacingDeviationPx", 0, "Default maximum spacing deviation (0=off)."),
                new("reviewConfidenceThreshold", 0.75, "Default review confidence threshold."),
                new("ngConfidenceThreshold", 0, "Default NG confidence threshold (0=off).")
            ]),
        new(
            NodeType: "match.shape",
            ToSchemaVersion: 4,
            RuleId: "match.shape.v3-to-v4",
            Backfills:
            [
                new("expectedCount", -1, "Default expected match count (-1=off)."),
                new("minConfidence", 0.05, "Default minimum calibrated confidence."),
                new("rejectFalseMatches", true, "Default false-match rejection enabled."),
                new("minValidEdgeRatio", 0.2, "Default minimum valid edge ratio."),
                new("minGradientConsistency", 0.3, "Default minimum gradient consistency."),
                new("maxBackgroundCompetition", 0.85, "Default maximum background competition."),
                new("sortBy", "calibratedScore", "Default multi-target match ordering.")
            ])
    ];

    public static string? Apply(
        string documentId,
        NodeDefinition node,
        NodeContractMetadata contract,
        Dictionary<string, JsonElement> parameters,
        List<MigrationBlockingReason> blocking,
        List<string> advisories)
    {
        var applied = ApplyLegacyRules(documentId, node, contract, parameters, blocking, advisories);

        foreach (var rule in Rules)
        {
            if (!rule.NodeType.Equals(node.Type, StringComparison.OrdinalIgnoreCase)) continue;
            if (contract.SchemaVersion < rule.ToSchemaVersion) continue;
            // node.SchemaVersion == null 表示旧文档（早于契约版本字段），同样需要回填。
            if (node.SchemaVersion is { } version && version >= rule.ToSchemaVersion) continue;

            var appliedRule = false;
            foreach (var backfill in rule.Backfills)
            {
                if (parameters.ContainsKey(backfill.Parameter)) continue;
                parameters[backfill.Parameter] = ToElement(backfill.Value);
                advisories.Add($"Backfilled {node.Type}.{backfill.Parameter}={Convert.ToString(backfill.Value, CultureInfo.InvariantCulture)}: {backfill.Reason}");
                appliedRule = true;
            }
            if (appliedRule) applied = rule.RuleId;
        }

        return applied;
    }

    private static JsonElement ToElement(object value) => value switch
    {
        string text => JsonSerializer.SerializeToElement(text),
        int number => JsonSerializer.SerializeToElement(number),
        long number => JsonSerializer.SerializeToElement(number),
        double number => JsonSerializer.SerializeToElement(number),
        bool flag => JsonSerializer.SerializeToElement(flag),
        JsonElement element => element.Clone(),
        _ => JsonSerializer.SerializeToElement(value)
    };

    private static string? ApplyLegacyRules(
        string documentId,
        NodeDefinition node,
        NodeContractMetadata contract,
        Dictionary<string, JsonElement> parameters,
        List<MigrationBlockingReason> blocking,
        List<string> advisories)
    {
        var type = node.Type;
        string? applied = null;

        if (type.Equals("measure.caliper", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("refine") && parameters.ContainsKey("edgeThreshold"))
            {
                parameters["refine"] = JsonSerializer.SerializeToElement("none");
                applied = contract.ParameterMigration ?? "measure.caliper.v2-to-v3";
                advisories.Add("Preserved refine='none' for legacy measure.caliper node with explicit edgeThreshold.");
            }
        }
        else if (type.Equals("match.shape", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("modelMode") && !parameters.ContainsKey("trainedModelData"))
            {
                parameters["modelMode"] = JsonSerializer.SerializeToElement("legacy");
                applied = contract.ParameterMigration ?? "match.shape.v2-to-v3";
            }
            if (!parameters.ContainsKey("trainingAngleRangeDeg")
                && parameters.TryGetValue("trainedModelConfig", out var cfg)
                && cfg.ValueKind == JsonValueKind.String
                && cfg.GetString() is { } cfgText
                && (cfgText.StartsWith("shape-v1|", StringComparison.Ordinal) || cfgText.StartsWith("shape-v2|", StringComparison.Ordinal)))
            {
                var angle = parameters.TryGetValue("angleRangeDeg", out var angleEl) && angleEl.ValueKind == JsonValueKind.Number
                    ? angleEl.GetDouble()
                    : 180d;
                parameters["trainingAngleRangeDeg"] = JsonSerializer.SerializeToElement(angle);
                applied = contract.ParameterMigration ?? "match.shape.v2-to-v3";
            }
        }
        else if (type.Equals("image.morphology", StringComparison.OrdinalIgnoreCase))
        {
            if (TryGetString(parameters, "inputMode", out var mode) && string.Equals(mode, "gray", StringComparison.OrdinalIgnoreCase))
            {
                parameters["inputMode"] = JsonSerializer.SerializeToElement("auto");
                applied = "image.morphology.v1-to-v2";
            }
            var op = TryGetString(parameters, "operation", out var opVal) ? opVal.ToLowerInvariant() : "open";
            var isGray = op is "whitetophat" or "blackbottomhat" or "gradient";
            if (parameters.TryGetValue("kernelSize", out var legacyKernel))
            {
                if (!isGray && legacyKernel.ValueKind == JsonValueKind.Number)
                {
                    var k = legacyKernel.GetDouble();
                    if ((TryGetNumber(parameters, "kernelWidth", out var kw) && Math.Abs(kw - k) > 1e-6)
                        || (TryGetNumber(parameters, "kernelHeight", out var kh) && Math.Abs(kh - k) > 1e-6))
                    {
                        blocking.Add(new MigrationBlockingReason(
                            "AMBIGUOUS_PARAMETER_MIGRATION", "Blocking", documentId, node.Id, type,
                            $"Node '{node.Id}' (image.morphology) defines both legacy kernelSize={k} and conflicting kernelWidth/kernelHeight.",
                            "Remove obsolete kernelSize or align kernelWidth/kernelHeight before migrating."));
                        return null;
                    }
                    parameters["kernelWidth"] = JsonSerializer.SerializeToElement(k);
                    parameters["kernelHeight"] = JsonSerializer.SerializeToElement(k);
                }
                else if (isGray)
                {
                    parameters.TryAdd("kernelWidth", JsonSerializer.SerializeToElement(15));
                    parameters.TryAdd("kernelHeight", JsonSerializer.SerializeToElement(15));
                }
                parameters.Remove("kernelSize");
                applied = "image.morphology.v1-to-v2";
            }
        }
        else if (type.Equals("measure.caliperCircle", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("samplingMode") && parameters.ContainsKey("angleStepDeg"))
            {
                parameters["samplingMode"] = JsonSerializer.SerializeToElement("step");
                applied = "measure.caliperCircle.v1-to-v2";
            }
            if (!parameters.ContainsKey("maxFitOutliers"))
            {
                parameters["maxFitOutliers"] = JsonSerializer.SerializeToElement(0);
                applied = "measure.caliperCircle.v1-to-v2";
            }
        }
        else if (type.Equals("measure.caliperLine", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("maxFitOutliers"))
            {
                parameters["maxFitOutliers"] = JsonSerializer.SerializeToElement(0);
                applied = "measure.caliperLine.v1-to-v2";
            }
        }
        else if (type.Equals("measure.contourThickness", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("thicknessMethod") && TryGetString(parameters, "measurementMode", out var mm))
            {
                parameters["thicknessMethod"] = JsonSerializer.SerializeToElement(
                    mm.Equals("innernormal", StringComparison.OrdinalIgnoreCase) ? "normal" : "minimumDistance");
                applied = "measure.contourThickness.v1-to-v2";
            }
        }
        else if (type.Equals("measure.regionIntensity", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("emptyPolicy") && parameters.TryGetValue("requireNonEmpty", out var req))
            {
                var isTrue = (req.ValueKind == JsonValueKind.True)
                    || (req.ValueKind == JsonValueKind.String && string.Equals(req.GetString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase));
                parameters["emptyPolicy"] = JsonSerializer.SerializeToElement(isTrue ? "fail" : "zeros");
                parameters.Remove("requireNonEmpty");
                applied = "measure.regionIntensity.v1-to-v2";
            }
        }
        else if (type.Equals("image.difference", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("mode") && parameters.TryGetValue("diffMode", out var diffMode))
            {
                parameters["mode"] = diffMode.Clone();
                parameters.Remove("diffMode");
                applied = "image.difference.v1-to-v2";
            }
        }
        else if (type.Equals("image.undistort", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("sizeMapping"))
            {
                parameters["sizeMapping"] = JsonSerializer.SerializeToElement("scale");
                applied = "image.undistort.v1-to-v2";
            }
        }
        else if (type.Equals("image.fuse", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("alignmentPolicy"))
            {
                parameters["alignmentPolicy"] = JsonSerializer.SerializeToElement("legacy");
                applied = "image.fuse.v1-to-v2";
            }
        }
        else if (type.Equals("recognition.barcodeQuality", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("decodePolicy"))
            {
                parameters["decodePolicy"] = JsonSerializer.SerializeToElement("legacy");
                applied = "recognition.barcodeQuality.v1-to-v2";
            }
        }
        else if (type.Equals("output.saveImage", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("namingMode"))
            {
                parameters["namingMode"] = JsonSerializer.SerializeToElement("fixed");
                applied = "output.saveImage.v1-to-v2";
            }
            if (!parameters.ContainsKey("conflictPolicy") && parameters.TryGetValue("overwrite", out var ow))
            {
                parameters["conflictPolicy"] = JsonSerializer.SerializeToElement(ow.ValueKind == JsonValueKind.True ? "overwrite" : "fail");
                parameters.Remove("overwrite");
                applied = "output.saveImage.v1-to-v2";
            }
        }
        else if (type.Equals("output.exportResult", StringComparison.OrdinalIgnoreCase))
        {
            if (parameters.TryGetValue("overwrite", out var ow))
            {
                parameters.TryAdd("conflictPolicy", JsonSerializer.SerializeToElement(ow.ValueKind == JsonValueKind.True ? "overwrite" : "fail"));
                parameters.Remove("overwrite");
                applied = "output.exportResult.v1-to-v2";
            }
        }
        else if (type.Equals("output.httpRequest", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("retries") && TryGetString(parameters, "retryPolicy", out var policy))
            {
                var retries = policy.ToLowerInvariant() switch { "backoff" => 2, "once" => 1, _ => 0 };
                parameters["retries"] = JsonSerializer.SerializeToElement(retries);
                parameters.Remove("retryPolicy");
                applied = "output.httpRequest.v1-to-v2";
            }
        }
        else if (type.Equals("measure.metrology", StringComparison.OrdinalIgnoreCase))
        {
            if (parameters.Remove("debugImagePreviewOnly"))
                applied = "measure.metrology.v1-to-v2";
        }
        else if (type.Equals("image.crop", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("roi")
                && parameters.ContainsKey("x") && parameters.ContainsKey("y")
                && parameters.ContainsKey("width") && parameters.ContainsKey("height"))
            {
                if (!TryGetNumber(parameters, "x", out var x) || !TryGetNumber(parameters, "y", out var y)
                    || !TryGetNumber(parameters, "width", out var w) || !TryGetNumber(parameters, "height", out var h)
                    || !double.IsFinite(x) || !double.IsFinite(y) || w <= 0 || h <= 0)
                {
                    blocking.Add(new MigrationBlockingReason(
                        "AMBIGUOUS_PARAMETER_MIGRATION", "Blocking", documentId, node.Id, type,
                        $"Node '{node.Id}' (image.crop) has invalid legacy crop dimensions (x/y/width/height); cannot construct valid Rectangle ROI.",
                        "Fix crop x/y/width/height to positive finite dimensions before migrating."));
                    return null;
                }
                parameters["roi"] = JsonSerializer.SerializeToElement(new { type = "Rectangle", x, y, width = w, height = h });
                applied = "image.crop.v1-to-v2";
            }
        }

        return applied;
    }


    private static bool TryGetString(IReadOnlyDictionary<string, JsonElement> parameters, string key, out string value)
    {
        if (parameters.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { } s)
        {
            value = s.Trim();
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetNumber(IReadOnlyDictionary<string, JsonElement> parameters, string key, out double value)
    {
        if (parameters.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
            return true;
        value = 0;
        return false;
    }
}
