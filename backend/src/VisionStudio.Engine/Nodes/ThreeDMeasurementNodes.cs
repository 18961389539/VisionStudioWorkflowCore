using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.Contracts;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Pure-managed 3D point cloud registration, density/occlusion inspection, CAD surface deviation,
/// heatmap payload generation, and 3D GUM uncertainty propagation.
/// Explicitly distinguishes <c>pointcloud_missing</c> from <c>registration_failed</c>.
/// </summary>
public sealed class PointCloudCompare3DNode : IVisionNodeExecutor
{
    public string Type => BuiltInNodeTypes.MeasurePointCloudCompare3D;

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var pointCloudData = context.TryGetValue("pointCloudData", out var pcVal) && pcVal.Value is string pcStr
            ? pcStr
            : node.GetString("pointCloudData", "");
        var pointCloudFormat = node.GetString("pointCloudFormat", "auto").Trim();

        var referenceData = context.TryGetValue("referenceData", out var refVal) && refVal.Value is string refStr
            ? refStr
            : node.GetString("referenceData", "");
        var referenceFormat = node.GetString("referenceFormat", "auto").Trim();

        var unit = node.GetString("unit", "mm").Trim();
        var tolerance = node.GetDouble("tolerance", 0.5);
        var enableRegistration = node.GetBool("enableRegistration", true);
        var registrationMode = node.GetString("registrationMode", "ransacPlusIcp").Trim();
        var voxelSize = node.GetDouble("voxelSize", 0);
        var maxIcpIterations = Math.Clamp(node.GetInt("icpMaxIterations", 40), 1, 500);
        var inlierThreshold = Math.Max(1e-6, node.GetDouble("inlierThreshold", 1.0));
        var minInlierRatio = Math.Clamp(node.GetDouble("minInlierRatio", 0.5), 0.0, 1.0);
        var minRegQualityScore = Math.Clamp(node.GetDouble("minRegistrationQualityScore", 0.5), 0.0, 1.0);
        var occlusionRadius = Math.Max(1e-6, node.GetDouble("occlusionRadius", 2.0));
        var minDensityRatio = Math.Clamp(node.GetDouble("minDensityRatio", 0.5), 0.0, 1.0);
        var maxHeatmapPoints = Math.Clamp(node.GetInt("maxHeatmapPoints", 2000), 10, 50000);
        var colorScale = node.GetString("colorScale", "coolwarm").Trim();
        var randomSeed = node.GetInt("randomSeed", 42);

        var sensorNoiseSigma = Math.Max(0, node.GetDouble("sensorNoiseSigma", 0.02));
        var calTransRms = Math.Max(0, node.GetDouble("calibrationTranslationRms", 0));
        var calRotRmsDeg = Math.Max(0, node.GetDouble("calibrationRotationRmsDeg", 0));
        var leverArm = Math.Max(0, node.GetDouble("leverArm", 100.0));
        var coverageFactor = Math.Max(1.0, node.GetDouble("coverageFactor", 2.0));

        if (context.TryGetValue("calibrationJson", out var calVal) && calVal.Value is string calJson && !string.IsNullOrWhiteSpace(calJson))
            TryExtractCalibrationRms(calJson, ref calTransRms, ref calRotRmsDeg);

        var backend = AlgorithmPackageRegistry.Default.RequireBackend<IThreeDAlgorithmBackend>(AlgorithmPackageIds.ThreeD);
        var res = backend.ComparePointCloud3D(new PointCloudCompare3DRequest(
            PointCloudData: pointCloudData,
            PointCloudFormat: pointCloudFormat,
            ReferenceData: referenceData,
            ReferenceFormat: referenceFormat,
            EnableRegistration: enableRegistration,
            RegistrationMode: registrationMode,
            VoxelSize: voxelSize,
            MaxIcpIterations: maxIcpIterations,
            InlierThreshold: inlierThreshold,
            MinInlierRatio: minInlierRatio,
            MinRegistrationQualityScore: minRegQualityScore,
            Tolerance: tolerance,
            Unit: unit,
            OcclusionRadius: occlusionRadius,
            MinDensityRatio: minDensityRatio,
            MaxHeatmapPoints: maxHeatmapPoints,
            ColorScale: colorScale,
            RandomSeed: randomSeed,
            SensorNoiseSigma: sensorNoiseSigma,
            CalibrationTranslationRms: calTransRms,
            CalibrationRotationRmsDeg: calRotRmsDeg,
            LeverArm: leverArm,
            CoverageFactor: coverageFactor), cancellationToken);

        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(res.Found),
            ["passed"] = VisionValue.Boolean(res.Passed),
            ["unit"] = VisionValue.String(unit),
            ["nominal"] = VisionValue.Double(0.0),
            ["tolerance"] = VisionValue.Double(tolerance),
            ["qualityScore"] = VisionValue.Double(res.RegistrationQualityScore),
            ["residualRms"] = VisionValue.Double(res.RegistrationRmse),
            ["inlierRatio"] = VisionValue.Double(res.RegistrationInlierRatio),
            ["sampleCount"] = VisionValue.Integer(res.SourcePointCount),
            ["inlierCount"] = VisionValue.Integer(res.RegistrationInlierCount),
            ["outlierCount"] = VisionValue.Integer(res.Found ? res.OutOfToleranceCount : Math.Max(0, res.SourcePointCount - res.RegistrationInlierCount)),
            ["reasonCode"] = VisionValue.String(res.ReasonCode),
            ["algorithmBackend"] = VisionValue.String("managed"),
            ["registrationQualityScore"] = VisionValue.Double(res.RegistrationQualityScore),
            ["registrationRmse"] = VisionValue.Double(res.RegistrationRmse),
            ["registrationInlierRatio"] = VisionValue.Double(res.RegistrationInlierRatio),
            ["registrationConverged"] = VisionValue.Boolean(res.RegistrationConverged),
            ["registrationTransformJson"] = VisionValue.String(JsonSerializer.Serialize(res.RegistrationTransform4x4)),
            ["maxDeviation"] = VisionValue.Double(res.MaxDeviation),
            ["meanDeviation"] = VisionValue.Double(res.MeanDeviation),
            ["meanAbsDeviation"] = VisionValue.Double(res.MeanAbsDeviation),
            ["stdDeviation"] = VisionValue.Double(res.StdDeviation),
            ["passRate"] = VisionValue.Double(res.PassRate),
            ["densityReportJson"] = VisionValue.String(res.DensityReportJson),
            ["occlusionRegionsJson"] = VisionValue.String(res.OcclusionRegionsJson),
            ["anomalyRegionsJson"] = VisionValue.String(res.AnomalyRegionsJson),
            ["heatmapJson"] = VisionValue.String(res.HeatmapJson),
            ["uncertaintyReportJson"] = VisionValue.String(res.UncertaintyReportJson)
        };

        if (res.Found)
        {
            outputs["value"] = VisionValue.Double(res.MaxDeviation);
            outputs["deviation"] = VisionValue.Double(res.MaxDeviation);
            outputs["uncertainty"] = VisionValue.Double(res.ExpandedUncertainty);
            outputs["uncertaintyKind"] = VisionValue.String(res.UncertaintyKind);
            outputs["coverageRatio"] = VisionValue.Double(1.0 - res.OcclusionCoverageRatio);
        }

        if (!string.IsNullOrWhiteSpace(res.FailureCategory))
            outputs["failureCategory"] = VisionValue.String(res.FailureCategory);

        var diag = JsonSerializer.Serialize(new
        {
            nodeType = Type,
            algorithmBackend = "managed",
            res.Found,
            res.Passed,
            res.FailureCategory,
            res.ReasonCode,
            res.Reason,
            res.SourcePointCount,
            res.ReferencePointCount,
            registration = new
            {
                res.RegistrationConverged,
                res.RegistrationIterations,
                res.RegistrationRmse,
                res.RegistrationInlierRatio,
                res.RegistrationQualityScore
            },
            density = new
            {
                res.MeanNearestNeighborSpacing,
                res.LowDensityRatio,
                res.IsDensityAdequate,
                res.OcclusionCoverageRatio,
                res.OcclusionRegionCount
            },
            deviation = new
            {
                res.MaxDeviation,
                res.MeanDeviation,
                res.MeanAbsDeviation,
                res.StdDeviation,
                res.PassRate,
                res.AnomalyRegionCount
            },
            uncertainty = new
            {
                res.CombinedStandardUncertainty,
                res.ExpandedUncertainty,
                res.UncertaintyKind
            }
        });
        outputs["diagnostics"] = VisionValue.String(diag);

        var summary = new Dictionary<string, object?>
        {
            ["found"] = res.Found,
            ["passed"] = res.Passed,
            ["failureCategory"] = res.FailureCategory,
            ["reasonCode"] = res.ReasonCode,
            ["reason"] = res.Reason,
            ["maxDeviation"] = res.MaxDeviation,
            ["meanDeviation"] = res.MeanDeviation,
            ["stdDeviation"] = res.StdDeviation,
            ["registrationQualityScore"] = res.RegistrationQualityScore,
            ["registrationRmse"] = res.RegistrationRmse,
            ["registrationInlierRatio"] = res.RegistrationInlierRatio,
            ["registrationConverged"] = res.RegistrationConverged,
            ["uncertainty"] = res.ExpandedUncertainty,
            ["algorithmBackend"] = "managed",
            ["diagnostics"] = diag
        };

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    private static void TryExtractCalibrationRms(string json, ref double transRms, ref double rotRmsDeg)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("translationRms", out var tr) && tr.TryGetDouble(out var trVal) && double.IsFinite(trVal))
                transRms = Math.Max(0, trVal);
            if (root.TryGetProperty("rotationRmsDeg", out var rr) && rr.TryGetDouble(out var rrVal) && double.IsFinite(rrVal))
                rotRmsDeg = Math.Max(0, rrVal);
        }
        catch (JsonException)
        {
            // Ignore optional metadata parse failure
        }
    }
}
