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
        var cameraFrame = node.GetString("cameraFrame", "Camera").Trim();
        var workpieceFrame = node.GetString("workpieceFrame", "Workpiece").Trim();
        var robotFrame = node.GetString("robotFrame", "RobotBase").Trim();
        var calibrationId = node.GetString("calibrationId", "").Trim();
        var calibrationVersion = node.GetString("calibrationVersion", "").Trim();
        var cadVersion = node.GetString("cadVersion", "").Trim();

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
        var maxMissingPointRatio = Math.Clamp(node.GetDouble("maxMissingPointRatio", 1.0), 0.0, 1.0);
        var maxOutlierRatio = Math.Clamp(node.GetDouble("maxOutlierRatio", 1.0), 0.0, 1.0);
        var maxHeatmapPoints = Math.Clamp(node.GetInt("maxHeatmapPoints", 2000), 10, 50000);
        var colorScale = node.GetString("colorScale", "coolwarm").Trim();
        var heightMapMode = node.GetString("heightMapMode", "cadNormalDeviation").Trim();
        var heightMapGridResolution = Math.Max(0, node.GetDouble("heightMapGridResolution", 0.0));
        var heightMapVoidFill = node.GetString("heightMapVoidFill", "none").Trim();
        var randomSeed = node.GetInt("randomSeed", 42);

        var sensorNoiseSigma = Math.Max(0, node.GetDouble("sensorNoiseSigma", 0.02));
        var calTransRms = Math.Max(0, node.GetDouble("calibrationTranslationRms", 0));
        var calRotRmsDeg = Math.Max(0, node.GetDouble("calibrationRotationRmsDeg", 0));
        var leverArm = Math.Max(0, node.GetDouble("leverArm", 100.0));
        var coverageFactor = Math.Max(1.0, node.GetDouble("coverageFactor", 2.0));

        if (context.TryGetValue("calibrationJson", out var calVal) && calVal.Value is string calJson && !string.IsNullOrWhiteSpace(calJson))
            TryExtractCalibrationMetadata(calJson, ref calTransRms, ref calRotRmsDeg, ref calibrationId, ref calibrationVersion);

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
            CoverageFactor: coverageFactor,
            CameraFrame: cameraFrame,
            WorkpieceFrame: workpieceFrame,
            RobotFrame: robotFrame,
            CalibrationId: string.IsNullOrWhiteSpace(calibrationId) ? null : calibrationId,
            CalibrationVersion: string.IsNullOrWhiteSpace(calibrationVersion) ? null : calibrationVersion,
            CadVersion: string.IsNullOrWhiteSpace(cadVersion) ? null : cadVersion,
            MaxMissingPointRatio: maxMissingPointRatio,
            MaxOutlierRatio: maxOutlierRatio,
            HeightMapMode: heightMapMode,
            HeightMapGridResolution: heightMapGridResolution,
            HeightMapVoidFill: heightMapVoidFill), cancellationToken);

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
            ["outlierCount"] = VisionValue.Integer(res.OutlierCount),
            ["outlierRatio"] = VisionValue.Double(res.OutlierRatio),
            ["missingPointRatio"] = VisionValue.Double(res.MissingPointRatio),
            ["validPointRatio"] = VisionValue.Double(res.ValidPointRatio),
            ["invalidPointCount"] = VisionValue.Integer(res.InvalidPointCount),
            ["pointCloudQualityScore"] = VisionValue.Double(res.PointCloudQualityScore),
            ["reasonCode"] = VisionValue.String(res.ReasonCode),
            ["algorithmBackend"] = VisionValue.String("managed"),
            ["registrationQualityScore"] = VisionValue.Double(res.RegistrationQualityScore),
            ["registrationRmse"] = VisionValue.Double(res.RegistrationRmse),
            ["registrationMeanError"] = VisionValue.Double(res.RegistrationMeanError),
            ["registrationMaxError"] = VisionValue.Double(res.RegistrationMaxError),
            ["registrationInlierRatio"] = VisionValue.Double(res.RegistrationInlierRatio),
            ["registrationConverged"] = VisionValue.Boolean(res.RegistrationConverged),
            ["registrationTransformJson"] = VisionValue.String(JsonSerializer.Serialize(res.RegistrationTransform4x4)),
            ["maxDeviation"] = VisionValue.Double(res.MaxDeviation),
            ["maxPositiveDeviation"] = VisionValue.Double(res.MaxPositiveDeviation),
            ["maxNegativeDeviation"] = VisionValue.Double(res.MaxNegativeDeviation),
            ["meanDeviation"] = VisionValue.Double(res.MeanDeviation),
            ["meanAbsDeviation"] = VisionValue.Double(res.MeanAbsDeviation),
            ["rmsDeviation"] = VisionValue.Double(res.RmsDeviation),
            ["stdDeviation"] = VisionValue.Double(res.StdDeviation),
            ["medianAbsDeviation"] = VisionValue.Double(res.MedianAbsDeviation),
            ["p95AbsDeviation"] = VisionValue.Double(res.P95AbsDeviation),
            ["withinToleranceCount"] = VisionValue.Integer(res.WithinToleranceCount),
            ["outOfToleranceCount"] = VisionValue.Integer(res.OutOfToleranceCount),
            ["passRate"] = VisionValue.Double(res.PassRate),
            ["densityReportJson"] = VisionValue.String(res.DensityReportJson),
            ["occlusionRegionsJson"] = VisionValue.String(res.OcclusionRegionsJson),
            ["anomalyRegionsJson"] = VisionValue.String(res.AnomalyRegionsJson),
            ["heatmapJson"] = VisionValue.String(res.HeatmapJson),
            ["heightMapJson"] = VisionValue.String(res.HeightMapJson),
            ["coordinateSystemJson"] = VisionValue.String(res.CoordinateSystemJson),
            ["uncertaintyReportJson"] = VisionValue.String(res.UncertaintyReportJson)
        };

        if (!string.IsNullOrWhiteSpace(res.CalibrationId))
            outputs["calibrationId"] = VisionValue.String(res.CalibrationId);
        if (!string.IsNullOrWhiteSpace(res.CalibrationVersion))
            outputs["calibrationVersion"] = VisionValue.String(res.CalibrationVersion);
        if (!string.IsNullOrWhiteSpace(res.CadVersion))
            outputs["cadVersion"] = VisionValue.String(res.CadVersion);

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
            res.InvalidPointCount,
            unit,
            calibration = new
            {
                res.CalibrationId,
                res.CalibrationVersion
            },
            cad = new
            {
                res.CadVersion
            },
            coordinateSystem = new
            {
                cameraFrame,
                workpieceFrame,
                robotFrame,
                unit
            },
            registration = new
            {
                res.RegistrationConverged,
                res.RegistrationIterations,
                res.RegistrationRmse,
                res.RegistrationMeanError,
                res.RegistrationMaxError,
                res.RegistrationInlierRatio,
                res.RegistrationQualityScore
            },
            pointCloudQuality = new
            {
                res.PointCloudQualityScore,
                res.ValidPointRatio,
                res.MissingPointRatio,
                res.OutlierRatio,
                res.OutlierCount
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
                res.MaxPositiveDeviation,
                res.MaxNegativeDeviation,
                res.MeanDeviation,
                res.MeanAbsDeviation,
                res.RmsDeviation,
                res.StdDeviation,
                res.MedianAbsDeviation,
                res.P95AbsDeviation,
                res.WithinToleranceCount,
                res.OutOfToleranceCount,
                res.PassRate,
                res.AnomalyRegionCount
            },
            heightMap = new
            {
                mode = heightMapMode,
                gridResolution = heightMapGridResolution,
                voidFill = heightMapVoidFill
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
            ["unit"] = unit,
            ["failureCategory"] = res.FailureCategory,
            ["reasonCode"] = res.ReasonCode,
            ["reason"] = res.Reason,
            ["calibrationId"] = res.CalibrationId,
            ["calibrationVersion"] = res.CalibrationVersion,
            ["cadVersion"] = res.CadVersion,
            ["pointCloudQualityScore"] = res.PointCloudQualityScore,
            ["missingPointRatio"] = res.MissingPointRatio,
            ["outlierRatio"] = res.OutlierRatio,
            ["maxDeviation"] = res.MaxDeviation,
            ["meanDeviation"] = res.MeanDeviation,
            ["rmsDeviation"] = res.RmsDeviation,
            ["stdDeviation"] = res.StdDeviation,
            ["p95AbsDeviation"] = res.P95AbsDeviation,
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

    private static void TryExtractCalibrationMetadata(
        string json,
        ref double transRms,
        ref double rotRmsDeg,
        ref string calibrationId,
        ref string calibrationVersion)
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
            if (string.IsNullOrWhiteSpace(calibrationId))
            {
                if (root.TryGetProperty("calibrationId", out var cid) && cid.ValueKind == JsonValueKind.String)
                    calibrationId = cid.GetString()?.Trim() ?? "";
                else if (root.TryGetProperty("handEye3DAssetId", out var hid) && hid.ValueKind == JsonValueKind.String)
                    calibrationId = hid.GetString()?.Trim() ?? "";
            }
            if (string.IsNullOrWhiteSpace(calibrationVersion))
            {
                if (root.TryGetProperty("calibrationVersion", out var cv))
                    calibrationVersion = cv.ValueKind == JsonValueKind.String ? (cv.GetString()?.Trim() ?? "") : cv.ToString();
                else if (root.TryGetProperty("handEye3DAssetVersion", out var hv))
                    calibrationVersion = hv.ValueKind == JsonValueKind.String ? (hv.GetString()?.Trim() ?? "") : hv.ToString();
            }
        }
        catch (JsonException)
        {
            // Ignore optional metadata parse failure
        }
    }
}
