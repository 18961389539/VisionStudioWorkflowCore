using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record GeometryFitContextMetadata(
    string CoordinateSystem,
    string CalibrationVersion,
    string PointSource,
    bool RoiCropped,
    double MaxResidualLimit,
    int MinValidPoints,
    double MaxOutlierRatio);

internal static class UnifiedGeometryFitHelper
{
    public static GeometryFitContextMetadata ResolveMetadata(
        NodeExecutionContext context,
        NodeDefinition node,
        string defaultPointSource,
        int defaultMinValidPoints = 0)
    {
        var coordinateSystem = node.GetString("coordinateSystem", string.Empty).Trim();
        if (string.IsNullOrEmpty(coordinateSystem) && context.TryGetValue("coordinateSystem", out var csVal))
            coordinateSystem = csVal.Value?.ToString()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(coordinateSystem))
            coordinateSystem = "image";

        var calibrationVersion = node.GetString("calibrationVersion", string.Empty).Trim();
        if (string.IsNullOrEmpty(calibrationVersion) && context.TryGetValue("calibrationVersion", out var cvVal))
            calibrationVersion = cvVal.Value?.ToString()?.Trim() ?? string.Empty;

        var pointSource = node.GetString("pointSource", string.Empty).Trim();
        if (string.IsNullOrEmpty(pointSource) && context.TryGetValue("pointSource", out var psVal))
            pointSource = psVal.Value?.ToString()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(pointSource))
            pointSource = defaultPointSource;

        var roiCropped = node.GetBool("roiCropped", false)
            || node.GetRoi() is not null
            || context.TryGetValue("roi", out _);
        if (context.TryGetValue("roiCropped", out var roiVal) && roiVal.Value is bool b)
            roiCropped = b;

        var maxResidualLimit = node.GetDouble("maxResidualLimit", 0);
        if (!double.IsFinite(maxResidualLimit) || maxResidualLimit < 0)
            throw new InvalidOperationException($"{node.Type} maxResidualLimit must be finite and >= 0 (0 disables).");

        var minValidPoints = node.GetInt("minValidPoints", defaultMinValidPoints);
        if (minValidPoints < 0)
            throw new InvalidOperationException($"{node.Type} minValidPoints must be >= 0 (0 disables).");

        var maxOutlierRatio = node.GetDouble("maxOutlierRatio", 0);
        if (!double.IsFinite(maxOutlierRatio) || maxOutlierRatio is < 0 or > 1)
            throw new InvalidOperationException($"{node.Type} maxOutlierRatio must be within 0..1 (0 disables).");

        return new GeometryFitContextMetadata(
            coordinateSystem,
            calibrationVersion,
            pointSource,
            roiCropped,
            maxResidualLimit,
            minValidPoints,
            maxOutlierRatio);
    }

    public static void ApplyToOutputsAndSummary(
        IDictionary<string, VisionValue> outputs,
        IDictionary<string, object?> summary,
        UnifiedGeometryFitResult unified)
    {
        var json = unified.ToJson();
        outputs["geometryFitJson"] = VisionValue.String(json);
        outputs["geometryType"] = VisionValue.String(unified.GeometryType);
        outputs["residual"] = VisionValue.Double(unified.Residual);
        outputs["maxResidual"] = VisionValue.Double(unified.MaxResidual);
        if (!outputs.ContainsKey("inlierRatio"))
            outputs["inlierRatio"] = VisionValue.Double(unified.InlierRatio);
        if (!outputs.ContainsKey("outlierRatio"))
            outputs["outlierRatio"] = VisionValue.Double(unified.OutlierRatio);
        if (!outputs.ContainsKey("confidence"))
            outputs["confidence"] = VisionValue.Double(unified.Confidence);
        if (!outputs.ContainsKey("isDegenerate"))
            outputs["isDegenerate"] = VisionValue.Boolean(unified.IsDegenerate);
        if (!outputs.ContainsKey("degenerateReason"))
            outputs["degenerateReason"] = VisionValue.String(unified.DegenerateReason);
        if (!outputs.ContainsKey("failureReason"))
            outputs["failureReason"] = VisionValue.String(unified.FailureReason);
        if (!outputs.ContainsKey("evaluationState"))
            outputs["evaluationState"] = VisionValue.String(
                unified.IsDegenerate ? "degenerate"
                : !unified.Found ? "fail"
                : "pass");
        outputs["coordinateSystem"] = VisionValue.String(unified.CoordinateSystem);
        outputs["calibrationVersion"] = VisionValue.String(unified.CalibrationVersion);
        outputs["pointSource"] = VisionValue.String(unified.PointSource);
        outputs["roiCropped"] = VisionValue.Boolean(unified.RoiCropped);

        summary["geometryFitJson"] = json;
        summary["geometryType"] = unified.GeometryType;
        summary["residual"] = Math.Round(unified.Residual, 6);
        summary["maxResidual"] = Math.Round(unified.MaxResidual, 6);
        summary["inlierRatio"] = Math.Round(unified.InlierRatio, 6);
        summary["outlierRatio"] = Math.Round(unified.OutlierRatio, 6);
        summary["confidence"] = Math.Round(unified.Confidence, 6);
        summary["isDegenerate"] = unified.IsDegenerate;
        summary["degenerateReason"] = unified.DegenerateReason;
        summary["failureReason"] = unified.FailureReason;
        summary["coordinateSystem"] = unified.CoordinateSystem;
        summary["calibrationVersion"] = unified.CalibrationVersion;
        summary["pointSource"] = unified.PointSource;
        summary["roiCropped"] = unified.RoiCropped;
    }

    public static NodeExecutorResult BuildFailureResult(
        string geometryType,
        string fitMethod,
        int pointCount,
        string failureReason,
        bool isDegenerate,
        string degenerateReason,
        GeometryFitContextMetadata meta,
        IDictionary<string, VisionValue>? extraOutputs = null)
    {
        var unified = new UnifiedGeometryFitResult(
            GeometryType: geometryType,
            Found: false,
            Center: null,
            Radius: null,
            SemiMajor: null,
            SemiMinor: null,
            Angle: null,
            Length: null,
            StartPoint: null,
            EndPoint: null,
            Residual: 0d,
            MaxResidual: 0d,
            InlierRatio: 0d,
            OutlierRatio: pointCount > 0 ? 1d : 0d,
            Confidence: 0d,
            Uncertainty: null,
            PointCount: pointCount,
            InlierCount: 0,
            OutlierCount: pointCount,
            MinValidPoints: meta.MinValidPoints,
            MaxResidualLimit: meta.MaxResidualLimit,
            FitMethod: fitMethod,
            IsDegenerate: isDegenerate,
            DegenerateReason: degenerateReason,
            FailureReason: failureReason,
            CoordinateSystem: meta.CoordinateSystem,
            CalibrationVersion: meta.CalibrationVersion,
            PointSource: meta.PointSource,
            RoiCropped: meta.RoiCropped);

        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(false),
            ["reason"] = VisionValue.String(failureReason),
            ["pointCount"] = VisionValue.Integer(pointCount),
            ["inlierCount"] = VisionValue.Integer(0),
            ["outlierCount"] = VisionValue.Integer(pointCount),
            ["inlierRatio"] = VisionValue.Double(0d),
            ["outlierRatio"] = VisionValue.Double(pointCount > 0 ? 1d : 0d),
            ["rmsError"] = VisionValue.Double(0d),
            ["maxError"] = VisionValue.Double(0d),
            ["confidence"] = VisionValue.Double(0d),
            ["fitMethod"] = VisionValue.String(fitMethod),
            ["isDegenerate"] = VisionValue.Boolean(isDegenerate),
            ["degenerateReason"] = VisionValue.String(degenerateReason),
            ["failureReason"] = VisionValue.String(failureReason),
            ["evaluationState"] = VisionValue.String(isDegenerate ? "degenerate" : "not-found"),
            ["diagnostics"] = VisionValue.String($"{{\"geometryType\":\"{geometryType}\",\"found\":false,\"failureReason\":\"{failureReason}\",\"isDegenerate\":{(isDegenerate ? "true" : "false")},\"pointCount\":{pointCount}}}")
        };
        if (extraOutputs is not null)
        {
            foreach (var kv in extraOutputs)
                outputs[kv.Key] = kv.Value;
        }

        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = false,
            ["reason"] = failureReason,
            ["pointCount"] = pointCount,
            ["inlierCount"] = 0,
            ["outlierCount"] = pointCount,
            ["fitMethod"] = fitMethod,
            ["evaluationState"] = isDegenerate ? "degenerate" : "not-found"
        };
        ApplyToOutputsAndSummary(outputs, summary, unified);
        return new NodeExecutorResult(outputs, summary, []);
    }
}
