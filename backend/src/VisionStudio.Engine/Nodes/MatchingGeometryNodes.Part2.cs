using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed partial class PnpPoseNode
{

    private static void AddPoseOutputs(Dictionary<string, VisionValue> outputs, PoseMetrics m)
    {
        outputs["pointCount"] = VisionValue.Integer(m.PointCount);
        outputs["trainingPointCount"] = VisionValue.Integer(m.TrainingPointCount);
        outputs["inlierCount"] = VisionValue.Integer(m.InlierCount);
        outputs["inlierRatio"] = VisionValue.Double(m.InlierRatio);
        outputs["inlierMask"] = VisionValue.String(m.InlierMaskJson);
        outputs["inlierMaskJson"] = VisionValue.String(m.InlierMaskJson);
        outputs["residualsJson"] = VisionValue.String(m.ResidualsJson);
        outputs["pointResidualsJson"] = VisionValue.String(m.PointResidualsJson);
        outputs["reprojectionRms"] = VisionValue.Double(m.ReprojectionRms);
        outputs["reprojectionError"] = VisionValue.Double(m.ReprojectionRms);
        outputs["maxReprojectionError"] = VisionValue.Double(m.MaxReprojectionError);
        outputs["maxError"] = VisionValue.Double(m.MaxReprojectionError);
        outputs["allReprojectionRms"] = VisionValue.Double(m.AllReprojectionRms);
        outputs["allMaxReprojectionError"] = VisionValue.Double(m.AllMaxReprojectionError);
        outputs["positiveDepthCount"] = VisionValue.Integer(m.PositiveDepthCount);
        outputs["positiveDepthRatio"] = VisionValue.Double(m.PositiveDepthRatio);
        outputs["depthMin"] = VisionValue.Double(m.MinDepth);
        outputs["depthMax"] = VisionValue.Double(m.MaxDepth);
        outputs["depthRange"] = VisionValue.Double(m.DepthRange);
        outputs["rotationDeterminant"] = VisionValue.Double(m.RotationDeterminant);
        outputs["cheiralityPassed"] = VisionValue.Boolean(m.CheiralityPassed);
        outputs["translationUncertainty"] = VisionValue.Double(m.TranslationUncertainty);
        outputs["rotationUncertainty"] = VisionValue.Double(m.RotationUncertainty);
        outputs["rotationUncertaintyDeg"] = VisionValue.Double(m.RotationUncertainty);
        outputs["translationUncertaintyJson"] = VisionValue.String(m.TranslationStdJson);
        outputs["rotationUncertaintyJson"] = VisionValue.String(m.RotationStdJson);
        outputs["translationStdJson"] = VisionValue.String(m.TranslationStdJson);
        outputs["rotationStdJson"] = VisionValue.String(m.RotationStdJson);
        outputs["poseUncertaintyJson"] = VisionValue.String(m.PoseUncertaintyJson);
        outputs["calibrationAssetId"] = VisionValue.String(m.CalibrationAssetId);
        outputs["calibrationAsset"] = VisionValue.String(m.CalibrationAssetId);
        outputs["calibrationVersion"] = VisionValue.String(m.CalibrationVersion);
        outputs["calibrationStatus"] = VisionValue.String(m.CalibrationStatus);
        outputs["calibrationHash"] = VisionValue.String(m.CalibrationHash);
        outputs["cameraIntrinsicsVersion"] = VisionValue.String(m.CameraIntrinsicsVersion);
        outputs["calibrationLensModel"] = VisionValue.String(m.CalibrationLensModel);
        outputs["cameraFrame"] = VisionValue.String(m.CameraFrame);
        outputs["objectFrame"] = VisionValue.String(m.ObjectFrame);
        outputs["robotBaseFrame"] = VisionValue.String(m.RobotBaseFrame);
        outputs["baseFrame"] = VisionValue.String(m.RobotBaseFrame);
        outputs["toolFrame"] = VisionValue.String(m.ToolFrame);
        outputs["cameraAxisConvention"] = VisionValue.String("opencv-optical: +X right, +Y down, +Z forward");
        outputs["robotAxisConvention"] = VisionValue.String("right-handed (axes declared by robotBaseFrame/toolFrame)");
        outputs["frameConventionJson"] = VisionValue.String(JsonSerializer.Serialize(new
        {
            cameraFrame = m.CameraFrame,
            objectFrame = m.ObjectFrame,
            robotBaseFrame = m.RobotBaseFrame,
            toolFrame = m.ToolFrame,
            cameraAxisConvention = "opencv-optical: +X right, +Y down, +Z forward",
            robotAxisConvention = "right-handed"
        }));
        outputs["planarPointSet"] = VisionValue.Boolean(m.PlanarPointSet);
        outputs["coplanar"] = VisionValue.Boolean(m.PlanarPointSet);
        outputs["nonCoplanar"] = VisionValue.Boolean(m.NonCoplanar);
        outputs["planarityRms"] = VisionValue.Double(m.PlanarityRms);
        outputs["planarityRatio"] = VisionValue.Double(m.PlanarityRatio);
        outputs["poseAmbiguous"] = VisionValue.Boolean(m.PoseAmbiguous);
        outputs["planarPoseAmbiguous"] = VisionValue.Boolean(m.PoseAmbiguous);
        outputs["alternativeSolutionCount"] = VisionValue.Integer(m.AlternativeSolutionCount);
        outputs["secondBestReprojectionRms"] = VisionValue.Double(m.SecondBestReprojectionRms);
        outputs["planarAmbiguityRatio"] = VisionValue.Double(m.PlanarAmbiguityRatio);
        outputs["planarAmbiguityRotationDeg"] = VisionValue.Double(m.PlanarAmbiguityRotationDeg);
        outputs["holdoutEnabled"] = VisionValue.Boolean(m.HoldoutEnabled);
        outputs["holdoutCount"] = VisionValue.Integer(m.HoldoutCount);
        outputs["holdoutIndices"] = VisionValue.String(m.HoldoutIndicesJson);
        outputs["holdoutRms"] = VisionValue.Double(m.HoldoutRms);
        outputs["holdoutMaxError"] = VisionValue.Double(m.HoldoutMaxError);
        outputs["holdoutPassed"] = VisionValue.Boolean(m.HoldoutPassed);
        outputs["solver"] = VisionValue.String(m.Solver);
        outputs["useRansac"] = VisionValue.Boolean(m.UsedRansac);
        outputs["ransacMethod"] = VisionValue.String(m.RansacMethod);
    }

    private static void AddPoseSummary(Dictionary<string, object?> summary, PoseMetrics m)
    {
        summary["solver"] = m.Solver;
        summary["usedRansac"] = m.UsedRansac;
        summary["ransacMethod"] = m.RansacMethod;
        summary["pointCount"] = m.PointCount;
        summary["trainingPointCount"] = m.TrainingPointCount;
        summary["inlierCount"] = m.InlierCount;
        summary["inlierRatio"] = Math.Round(m.InlierRatio, 6);
        summary["inlierMask"] = m.InlierMaskJson;
        summary["residualsJson"] = m.ResidualsJson;
        summary["pointResidualsJson"] = m.PointResidualsJson;
        summary["reprojectionRms"] = Math.Round(m.ReprojectionRms, 5);
        summary["reprojectionError"] = Math.Round(m.ReprojectionRms, 5);
        summary["maxReprojectionError"] = Math.Round(m.MaxReprojectionError, 5);
        summary["maxError"] = Math.Round(m.MaxReprojectionError, 5);
        summary["allReprojectionRms"] = Math.Round(m.AllReprojectionRms, 5);
        summary["allMaxReprojectionError"] = Math.Round(m.AllMaxReprojectionError, 5);
        summary["positiveDepthCount"] = m.PositiveDepthCount;
        summary["positiveDepthRatio"] = Math.Round(m.PositiveDepthRatio, 6);
        summary["depthMin"] = Math.Round(m.MinDepth, 5);
        summary["depthMax"] = Math.Round(m.MaxDepth, 5);
        summary["depthRange"] = Math.Round(m.DepthRange, 5);
        summary["rotationDeterminant"] = m.RotationDeterminant;
        summary["cheiralityPassed"] = m.CheiralityPassed;
        summary["translationUncertainty"] = Math.Round(m.TranslationUncertainty, 8);
        summary["rotationUncertainty"] = Math.Round(m.RotationUncertainty, 8);
        summary["translationUncertaintyJson"] = m.TranslationStdJson;
        summary["rotationUncertaintyJson"] = m.RotationStdJson;
        summary["poseUncertaintyJson"] = m.PoseUncertaintyJson;
        summary["calibrationAssetId"] = m.CalibrationAssetId;
        summary["calibrationVersion"] = m.CalibrationVersion;
        summary["calibrationStatus"] = m.CalibrationStatus;
        summary["calibrationHash"] = m.CalibrationHash;
        summary["cameraIntrinsicsVersion"] = m.CameraIntrinsicsVersion;
        summary["calibrationLensModel"] = m.CalibrationLensModel;
        summary["cameraFrame"] = m.CameraFrame;
        summary["objectFrame"] = m.ObjectFrame;
        summary["robotBaseFrame"] = m.RobotBaseFrame;
        summary["toolFrame"] = m.ToolFrame;
        summary["cameraAxisConvention"] = "opencv-optical: +X right, +Y down, +Z forward";
        summary["robotAxisConvention"] = "right-handed";
        summary["planarPointSet"] = m.PlanarPointSet;
        summary["coplanar"] = m.PlanarPointSet;
        summary["nonCoplanar"] = m.NonCoplanar;
        summary["planarityRms"] = Math.Round(m.PlanarityRms, 8);
        summary["planarityRatio"] = Math.Round(m.PlanarityRatio, 10);
        summary["poseAmbiguous"] = m.PoseAmbiguous;
        summary["alternativeSolutionCount"] = m.AlternativeSolutionCount;
        summary["secondBestReprojectionRms"] = Math.Round(m.SecondBestReprojectionRms, 5);
        summary["planarAmbiguityRatio"] = Math.Round(m.PlanarAmbiguityRatio, 6);
        summary["planarAmbiguityRotationDeg"] = Math.Round(m.PlanarAmbiguityRotationDeg, 4);
        summary["holdoutEnabled"] = m.HoldoutEnabled;
        summary["holdoutCount"] = m.HoldoutCount;
        summary["holdoutIndices"] = m.HoldoutIndicesJson;
        summary["holdoutRms"] = Math.Round(m.HoldoutRms, 5);
        summary["holdoutMaxError"] = Math.Round(m.HoldoutMaxError, 5);
        summary["holdoutPassed"] = m.HoldoutPassed;
        summary["maxReprojectionRms"] = m.MaxReprojectionRms;
        summary["maxHoldoutRms"] = m.MaxHoldoutRms;
        summary["qualityGate"] = m.QualityGate;
        summary["outlierIndices"] = m.OutlierIndices;
        summary["coordinateSystemConfirmed"] = m.CoordinateSystemConfirmed;
        summary["allowUnverifiedPose"] = m.AllowUnverifiedPose;
        summary["algorithmBackend"] = "opencv";
    }

    private string BuildPoseDiagnostics(
        PoseMetrics m, Stopwatch timer, bool found, string? reason,
        double? x, double? y, double? z, double? rx, double? ry, double? rz)
        => CoordinateValidation.Diagnostics(
            Type, ("found", found), ("reason", reason), ("solver", m.Solver),
            ("usedRansac", m.UsedRansac), ("ransacMethod", m.RansacMethod),
            ("pointCount", m.PointCount), ("trainingPointCount", m.TrainingPointCount),
            ("inlierCount", m.InlierCount), ("inlierRatio", m.InlierRatio), ("inlierMask", m.InlierMaskJson),
            ("residualsJson", m.ResidualsJson), ("pointResidualsJson", m.PointResidualsJson),
            ("reprojectionRms", m.ReprojectionRms), ("reprojectionError", m.ReprojectionRms),
            ("maxReprojectionError", m.MaxReprojectionError), ("maxError", m.MaxReprojectionError),
            ("allReprojectionRms", m.AllReprojectionRms), ("allMaxReprojectionError", m.AllMaxReprojectionError),
            ("positiveDepthCount", m.PositiveDepthCount), ("positiveDepthRatio", m.PositiveDepthRatio),
            ("minCameraDepth", m.MinDepth), ("depthMin", m.MinDepth), ("depthMax", m.MaxDepth), ("depthRange", m.DepthRange),
            ("rotationDeterminant", m.RotationDeterminant), ("cheiralityPassed", m.CheiralityPassed),
            ("translationUncertainty", m.TranslationUncertainty), ("rotationUncertainty", m.RotationUncertainty),
            ("translationUncertaintyJson", m.TranslationStdJson), ("rotationUncertaintyJson", m.RotationStdJson),
            ("poseUncertaintyJson", m.PoseUncertaintyJson),
            ("calibrationAssetId", m.CalibrationAssetId), ("calibrationVersion", m.CalibrationVersion),
            ("calibrationStatus", m.CalibrationStatus), ("calibrationHash", m.CalibrationHash),
            ("cameraIntrinsicsVersion", m.CameraIntrinsicsVersion), ("calibrationLensModel", m.CalibrationLensModel),
            ("cameraFrame", m.CameraFrame), ("objectFrame", m.ObjectFrame), ("robotBaseFrame", m.RobotBaseFrame),
            ("toolFrame", m.ToolFrame), ("cameraAxisConvention", "opencv-optical: +X right, +Y down, +Z forward"),
            ("robotAxisConvention", "right-handed"),
            ("planarPointSet", m.PlanarPointSet), ("coplanar", m.PlanarPointSet), ("nonCoplanar", m.NonCoplanar),
            ("planarityRms", m.PlanarityRms), ("planarityRatio", m.PlanarityRatio),
            ("poseAmbiguous", m.PoseAmbiguous), ("alternativeSolutionCount", m.AlternativeSolutionCount),
            ("secondBestReprojectionRms", m.SecondBestReprojectionRms), ("planarAmbiguityRatio", m.PlanarAmbiguityRatio),
            ("planarAmbiguityRotationDeg", m.PlanarAmbiguityRotationDeg),
            ("holdoutEnabled", m.HoldoutEnabled), ("holdoutCount", m.HoldoutCount), ("holdoutIndices", m.HoldoutIndicesJson),
            ("holdoutRms", m.HoldoutRms), ("holdoutMaxError", m.HoldoutMaxError), ("holdoutPassed", m.HoldoutPassed),
            ("x", x), ("y", y), ("z", z), ("rxDeg", rx), ("ryDeg", ry), ("rzDeg", rz),
            ("eulerOrder", "ZYX"), ("eulerConvention", "intrinsic"),
            ("eulerComposition", VisionRotation3D.Composition("ZYX", "intrinsic")), ("angleUnit", "deg"),
            ("qualityGatePassed", m.QualityGate == "disabled" || m.ReprojectionRms <= m.MaxReprojectionRms + 1e-9),
            ("qualityGate", m.QualityGate), ("maxReprojectionRms", m.MaxReprojectionRms),
            ("maxHoldoutRms", m.MaxHoldoutRms), ("minInliers", m.MinInliers), ("minInlierRatio", m.MinInlierRatio),
            ("outlierIndices", m.OutlierIndices), ("coordinateSystemConfirmed", m.CoordinateSystemConfirmed),
            ("allowUnverifiedPose", m.AllowUnverifiedPose), ("requireNonCoplanar", m.RequireNonCoplanar),
            ("rejectAmbiguousPlanar", m.RejectAmbiguousPlanar), ("elapsedMs", timer.Elapsed.TotalMilliseconds));

    private NodeExecutorResult Fail(string reason, Stopwatch timer, PoseMetrics metrics)
    {
        var diagnostics = BuildPoseDiagnostics(metrics, timer, false, reason, null, null, null, null, null, null);
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(false),
            ["pointCount"] = VisionValue.Integer(metrics.PointCount),
            ["qualityGatePassed"] = VisionValue.Boolean(false),
            ["qualityGate"] = VisionValue.String(metrics.QualityGate),
            ["outlierIndices"] = VisionValue.String(JsonSerializer.Serialize(metrics.OutlierIndices)),
            ["coordinateSystemConfirmed"] = VisionValue.Boolean(metrics.CoordinateSystemConfirmed),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        AddPoseOutputs(outputs, metrics);
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = false, ["reason"] = reason, ["solver"] = metrics.Solver,
            ["pointCount"] = metrics.PointCount, ["reprojectionRms"] = Math.Round(metrics.ReprojectionRms, 5),
            ["maxError"] = Math.Round(metrics.MaxReprojectionError, 5),
            ["qualityGate"] = metrics.QualityGate, ["qualityGatePassed"] = false,
            ["outlierIndices"] = metrics.OutlierIndices,
            ["coordinateSystemConfirmed"] = metrics.CoordinateSystemConfirmed,
            ["allowUnverifiedPose"] = metrics.AllowUnverifiedPose,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
        };
        AddPoseSummary(summary, metrics);
        return new NodeExecutorResult(outputs, summary);
    }

    private static NodeExecutorResult Missing(string reason, int pointCount, Stopwatch timer,
        double? reprojectionRms = null, double? maxError = null, string qualityGate = "enforced", IReadOnlyList<int>? outlierIndices = null)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "match.pose3d", ("found", false), ("reason", reason), ("pointCount", pointCount),
            ("reprojectionRms", reprojectionRms), ("maxError", maxError), ("qualityGatePassed", false),
            ("qualityGate", qualityGate), ("outlierIndices", outlierIndices ?? Array.Empty<int>()),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(false),
            ["pointCount"] = VisionValue.Integer(pointCount),
            ["qualityGatePassed"] = VisionValue.Boolean(false),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (reprojectionRms is { } rms) outputs["reprojectionRms"] = VisionValue.Double(rms);
        if (maxError is { } error) outputs["maxError"] = VisionValue.Double(error);
        outputs["qualityGate"] = VisionValue.String(qualityGate);
        outputs["outlierIndices"] = VisionValue.String(JsonSerializer.Serialize(outlierIndices ?? Array.Empty<int>()));
        return new NodeExecutorResult(outputs,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["reason"] = reason, ["pointCount"] = pointCount,
                ["reprojectionRms"] = reprojectionRms, ["maxError"] = maxError,
                ["qualityGate"] = qualityGate, ["outlierIndices"] = outlierIndices ?? Array.Empty<int>(),
                ["qualityGatePassed"] = false,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            });
    }
}
