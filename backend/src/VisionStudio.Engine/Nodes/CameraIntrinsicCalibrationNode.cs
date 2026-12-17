using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

// CameraIntrinsicCalibrationNode 从 CalibrationAdvancedNodes.cs 拆出（保持单文件在尺寸预算内）。
public sealed class CameraIntrinsicCalibrationNode : IVisionNodeExecutor
{
    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public string Type => "calibration.cameraIntrinsics";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var json = context.TryGetValue("calibrationDataJson", out var connectedViews)
            ? connectedViews.Require<string>("calibrationDataJson")
            : node.GetString("calibrationDataJson", "{}");
        CameraCalibrationRequest request;
        try { request = JsonSerializer.Deserialize<CameraCalibrationRequest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new JsonException("empty payload"); }
        catch (JsonException ex) { throw new InvalidOperationException($"Invalid calibrationDataJson: {ex.Message}", ex); }
        var cameraModel = node.GetString("cameraModel", "pinhole").Trim().ToLowerInvariant();
        if (cameraModel is not ("pinhole" or "fisheye" or "telecentric")) throw new InvalidOperationException("cameraModel must be pinhole, fisheye, or telecentric.");
        var telecentricMagnification = node.GetDouble("telecentricMagnification", 0.2);
        var telecentricPixelSizeUm = node.GetDouble("telecentricPixelSizeUm", 3.45);
        var telecentricParameterSource = node.GetString("telecentricParameterSource", "datasheet").Trim();
        var maxTelecentricDriftPercent = node.GetDouble("maxTelecentricDriftPercent", 25);
        if (telecentricParameterSource.Length is < 1 or > 128)
            throw new InvalidOperationException("telecentricParameterSource must be 1..128 characters.");
        if (!double.IsFinite(maxTelecentricDriftPercent) || maxTelecentricDriftPercent is < 0 or > 1000)
            throw new InvalidOperationException("maxTelecentricDriftPercent must be finite and between 0 and 1000 (0 disables).");
        if (cameraModel == "telecentric" && (!double.IsFinite(telecentricMagnification) || telecentricMagnification is < 0.001 or > 10))
            throw new InvalidOperationException("telecentricMagnification must be finite and between 0.001 and 10.");
        if (cameraModel == "telecentric" && (!double.IsFinite(telecentricPixelSizeUm) || telecentricPixelSizeUm is < 0.1 or > 100))
            throw new InvalidOperationException("telecentricPixelSizeUm must be finite and between 0.1 and 100.");
        if (request.ImageWidth is < 16 or > 32768 || request.ImageHeight is < 16 or > 32768) throw new InvalidOperationException("ImageWidth and ImageHeight must each be between 16 and 32768 pixels.");
        if (request.Views is null || request.Views.Count < 3) throw new InvalidOperationException("Intrinsic calibration requires at least three views; use varied board orientations and positions.");
        if (request.Views.Count > 500) throw new InvalidOperationException("Intrinsic calibration accepts at most 500 views.");
        var objects = new List<IEnumerable<Point3f>>(); var images = new List<IEnumerable<Point2f>>();
        var totalPointCount = 0;
        foreach (var (view, index) in request.Views.Select((v, i) => (v, i)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (view is null || view.ObjectPoints is null || view.ImagePoints is null || view.ObjectPoints.Count < 6 || view.ObjectPoints.Count != view.ImagePoints.Count)
                throw new InvalidOperationException($"View {index} must have matching object/image point arrays with at least six points.");
            if (view.ImageWidth is { } viewWidth && viewWidth != request.ImageWidth)
                throw new InvalidOperationException($"View {index} imageWidth {viewWidth} does not match request imageWidth {request.ImageWidth}.");
            if (view.ImageHeight is { } viewHeight && viewHeight != request.ImageHeight)
                throw new InvalidOperationException($"View {index} imageHeight {viewHeight} does not match request imageHeight {request.ImageHeight}.");
            if (view.ObjectPoints.Count > 5000) throw new InvalidOperationException($"View {index} exceeds the 5000-point limit.");
            totalPointCount = checked(totalPointCount + view.ObjectPoints.Count);
            if (totalPointCount > 100000) throw new InvalidOperationException("Intrinsic calibration accepts at most 100000 total correspondence points.");
            if (view.ObjectPoints.Any(p => p is null || p.Count != 3 || p.Any(v => !double.IsFinite(v) || !float.IsFinite((float)(v * 0.001)))) || view.ImagePoints.Any(p => p is null || p.Count != 2 || p.Any(v => !double.IsFinite(v))))
                throw new InvalidOperationException($"View {index} points must be finite [X,Y,Z] and [u,v] arrays.");
            var ip = view.ImagePoints.Select(p => new Point2f((float)p[0], (float)p[1])).ToArray();
            if (ip.Any(p => p.X < 0 || p.Y < 0 || p.X >= request.ImageWidth || p.Y >= request.ImageHeight)) throw new InvalidOperationException($"View {index} contains image points outside the declared image size.");
            var mx=ip.Average(p=>(double)p.X); var my=ip.Average(p=>(double)p.Y);
            var xx=ip.Sum(p=>Math.Pow(p.X-mx,2)); var yy=ip.Sum(p=>Math.Pow(p.Y-my,2)); var xy=ip.Sum(p=>(p.X-mx)*(p.Y-my));
            if (xx*yy-xy*xy < request.ImageWidth * request.ImageHeight * 1e-5) throw new InvalidOperationException($"View {index} image points are degenerate or nearly collinear.");
            objects.Add(view.ObjectPoints.Select(p => new Point3f((float)p[0], (float)p[1], (float)p[2])).ToArray());
            images.Add(ip);
        }
        // Per-view quality reporting before trusting the model: point coverage plus,
        // for planar boards, a homography reprojection error per view. A single bad
        // view (mis-detected corners) is the most common cause of a poor calibration,
        // and a global RMS alone hides it.
        var coverageGridColumns = node.GetInt("coverageGridColumns", 12);
        var coverageGridRows = node.GetInt("coverageGridRows", 9);
        if (coverageGridColumns is < 2 or > 128 || coverageGridRows is < 2 or > 128)
            throw new InvalidOperationException("coverageGridColumns and coverageGridRows must each be between 2 and 128.");
        var zoneEdgeRatio = node.GetDouble("zoneEdgeRatio", 0.6);
        if (!double.IsFinite(zoneEdgeRatio) || zoneEdgeRatio is < 0.05 or > 1)
            throw new InvalidOperationException("zoneEdgeRatio must be finite and between 0.05 and 1.");
        var maxHeldOutEdgeRms = node.GetDouble("maxHeldOutEdgeRms", 0);
        if (!double.IsFinite(maxHeldOutEdgeRms) || maxHeldOutEdgeRms is < 0 or > 100)
            throw new InvalidOperationException("maxHeldOutEdgeRms must be finite and between 0 and 100 (0 disables the held-out edge gate).");
        var heldOutIndices = CameraIntrinsicsInsights.ParseHeldOutViewIndices(node.GetString("heldOutViewIndices", ""), request.Views.Count);
        var compareCandidates = node.GetBool("compareCandidates", false);
        CameraWorkingProfile? workingProfile = null;
        var workingProfileJson = node.GetString("workingProfileJson", "").Trim();
        if (workingProfileJson.Length > 0)
        {
            try { workingProfile = JsonSerializer.Deserialize<CameraWorkingProfile>(workingProfileJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new JsonException("empty profile"); }
            catch (JsonException ex) { throw new InvalidOperationException($"Invalid workingProfileJson: {ex.Message}", ex); }
            CameraWorkingProfileRules.RequireValid(workingProfile, request.ImageWidth, request.ImageHeight, CameraWorkingProfileRules.ExpectedLensType(cameraModel));
        }
        var coverageReport = CameraIntrinsicsInsights.BuildCoverageReport(request, coverageGridColumns, coverageGridRows);
        var coverageJson = JsonSerializer.Serialize(coverageReport, CamelJson);
        var heldOutSet = heldOutIndices.ToHashSet();
        var fitRequest = heldOutIndices.Length == 0
            ? request
            : new CameraCalibrationRequest(request.ImageWidth, request.ImageHeight, request.Views.Where((_, i) => !heldOutSet.Contains(i)).ToList());
        var viewStats = request.Views.Select((view, index) =>
        {
            var stat = CalibrationViewAnalysis.Analyze(view.ObjectPoints, view.ImagePoints, request.ImageWidth, request.ImageHeight);
            return new { index, pointCount = stat.PointCount, coverageX = Math.Round(stat.CoverageX, 4), coverageY = Math.Round(stat.CoverageY, 4), reprojectionRms = stat.ReprojectionRms, reprojectionMax = stat.ReprojectionMax };
        }).ToArray();
        var maxViewRms = node.GetDouble("maxViewRms", 0);
        if (!double.IsFinite(maxViewRms) || maxViewRms is < 0 or > 100) throw new InvalidOperationException("maxViewRms must be finite and between 0 and 100 (0 disables the per-view gate).");
        if (maxViewRms > 0 && (cameraModel is "pinhole" or "telecentric"))
        {
            var bad = viewStats.FirstOrDefault(v => v.reprojectionRms is not null && v.reprojectionRms > maxViewRms);
            if (bad is not null) throw new InvalidOperationException($"Calibration view {bad.index} has planar reprojection RMS {bad.reprojectionRms:0.###} px above maxViewRms {maxViewRms:0.###}; check that view's detected points.");
        }
        CameraCalibrationModel model;
        FisheyeCalibrationResult? fisheyeResult = null;
        try
        {
            if (cameraModel == "fisheye")
            {
                fisheyeResult = JLVisionCalibration.CalibrateFisheye(fitRequest, cancellationToken);
                model = fisheyeResult.Model;
            }
            else model = JLVisionCalibration.Calibrate(fitRequest, cancellationToken,
                cameraModel == "telecentric" ? "area_scan_telecentric_polynomial" : "area_scan_polynomial",
                telecentricMagnification, telecentricPixelSizeUm);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw new InvalidOperationException($"{(cameraModel == "fisheye" ? "OpenCV fisheye" : "JLVision")} intrinsic calibration failed: {ex.Message}", ex); }
        string? telecentricReportJson = null;
        if (cameraModel == "telecentric")
        {
            var parameters = model.NativeCameraParameters ?? throw new InvalidOperationException("Telecentric calibration returned no native camera parameters.");
            var calibratedMagnification = parameters[0];
            var calibratedPixelSizeUm = parameters[6] * 1e6;
            var magnificationDriftPercent = Math.Abs(calibratedMagnification - telecentricMagnification) / telecentricMagnification * 100d;
            var pixelSizeDriftPercent = Math.Abs(calibratedPixelSizeUm - telecentricPixelSizeUm) / telecentricPixelSizeUm * 100d;
            if (!double.IsFinite(calibratedMagnification) || !double.IsFinite(calibratedPixelSizeUm) ||
                calibratedMagnification is < 0.001 or > 10 || calibratedPixelSizeUm is < 0.1 or > 100)
                throw new InvalidOperationException($"Telecentric calibration produced implausible magnification/pixel size ({calibratedMagnification:0.###}, {calibratedPixelSizeUm:0.###} um).");
            if (maxTelecentricDriftPercent > 0 && (magnificationDriftPercent > maxTelecentricDriftPercent || pixelSizeDriftPercent > maxTelecentricDriftPercent))
                throw new InvalidOperationException($"Telecentric parameters drifted beyond maxTelecentricDriftPercent={maxTelecentricDriftPercent:0.###}% (magnification {magnificationDriftPercent:0.###}%, pixel size {pixelSizeDriftPercent:0.###}%). Verify the datasheet source and view geometry.");
            telecentricReportJson = JsonSerializer.Serialize(new
            {
                source = telecentricParameterSource,
                before = new { magnification = telecentricMagnification, pixelSizeUm = telecentricPixelSizeUm },
                after = new { magnification = calibratedMagnification, pixelSizeUm = calibratedPixelSizeUm },
                magnificationDriftPercent,
                pixelSizeDriftPercent,
                maxTelecentricDriftPercent
            });
        }
        var rms = model.Rms;
        // 原生返回值可能带 NaN/Inf 或荒谬焦距；这类模型一旦写进 calibrationJson，
        // 下游畸变校正会把整幅图映射到图外，且错误归因很难回溯到标定节点。
        if (!double.IsFinite(rms)
            || model.CameraMatrix is not { Length: 3 }
            || model.CameraMatrix.Any(row => row is not { Length: 3 } || row.Any(value => !double.IsFinite(value)))
            || model.DistCoeffs is null || model.DistCoeffs.Any(value => !double.IsFinite(value))
            || model.NativeCameraParameters is { } nativeParameters && nativeParameters.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("calibration.cameraIntrinsics.invalidModel: the calibration result contains NaN/Inf in RMS, camera matrix, distortion coefficients or native parameters.");
        var calibratedFx = model.CameraMatrix[0][0];
        var calibratedFy = model.CameraMatrix[1][1];
        var calibratedCx = model.CameraMatrix[0][2];
        var calibratedCy = model.CameraMatrix[1][2];
        var principalToleranceX = Math.Max(2.0 * request.ImageWidth, 16);
        var principalToleranceY = Math.Max(2.0 * request.ImageHeight, 16);
        if (calibratedFx is <= 0 or > 1e7 || calibratedFy is <= 0 or > 1e7
            || !double.IsFinite(calibratedCx) || !double.IsFinite(calibratedCy)
            || Math.Abs(calibratedCx) > principalToleranceX || Math.Abs(calibratedCy) > principalToleranceY)
            throw new InvalidOperationException(
                $"calibration.cameraIntrinsics.invalidModel: implausible intrinsics fx={calibratedFx:0.###}, fy={calibratedFy:0.###}, cx={calibratedCx:0.###}, cy={calibratedCy:0.###} for a {request.ImageWidth}x{request.ImageHeight} image. Verify the board geometry and view coverage.");
        var maxRms = node.GetDouble("maxRms", 0);
        if (!double.IsFinite(maxRms) || maxRms is < 0 or > 1000) throw new InvalidOperationException("maxRms must be finite and between 0 and 1000 (0 disables the model gate).");
        if (maxRms > 0 && rms > maxRms) throw new InvalidOperationException($"Intrinsic calibration RMS {rms:0.###} exceeds maxRms {maxRms:0.###}; collect better-distributed views or remove the worst view (see viewStats).");
        if (workingProfile is not null)
        {
            CameraWorkingProfileRules.RequireValid(workingProfile, request.ImageWidth, request.ImageHeight, CameraWorkingProfileRules.ExpectedLensType(model));
            model = model with { WorkingProfile = workingProfile };
        }
        var resultJson = JsonSerializer.Serialize(model);
        var nativePolynomialDistortionActive = CameraWorkingProfileRules.IsNativePolynomialDistortionActive(model);
        var telecentricModelActive = CameraWorkingProfileRules.IsTelecentricModel(model);
        // Fuller per-view reprojection through the fitted camera matrix itself:
        // recover each planar view's pose from K^-1 H and reproject (homography alone
        // absorbs pose error, so this is the stricter, model-based number).
        var fx = model.CameraMatrix[0][0]; var fy = model.CameraMatrix[1][1];
        var cx = model.CameraMatrix[0][2]; var cy = model.CameraMatrix[1][2];
        var fitIndexByOriginal = new Dictionary<int, int>();
        for (var i = 0; i < request.Views.Count; i++) if (!heldOutSet.Contains(i)) fitIndexByOriginal[i] = fitIndexByOriginal.Count;
        var fullViewStats = request.Views.Select((view, index) =>
        {
            var heldOut = heldOutSet.Contains(index);
            var pose = fisheyeResult is null && !nativePolynomialDistortionActive && !telecentricModelActive
                ? CalibrationViewAnalysis.AnalyzeWithCamera(view.ObjectPoints, view.ImagePoints, request.ImageWidth, request.ImageHeight, fx, fy, cx, cy, model.DistCoeffs)
                : null;
            var homography = viewStats[index];
            double? fittedRms = null, fittedMax = null;
            if (fisheyeResult is not null)
            {
                if (!heldOut && fitIndexByOriginal.TryGetValue(index, out var fitIndex) && fitIndex < fisheyeResult.ViewErrors.Count)
                {
                    fittedRms = fisheyeResult.ViewErrors[fitIndex].Rms; fittedMax = fisheyeResult.ViewErrors[fitIndex].Max;
                }
                else if (heldOut && CameraIntrinsicsInsights.FisheyeReprojectionErrors(view, model) is { Length: > 0 } heldOutErrors)
                {
                    fittedRms = Math.Sqrt(heldOutErrors.Average(e => e * e)); fittedMax = heldOutErrors.Max();
                }
            }
            else
            {
                fittedRms = pose?.ReprojectionRms == homography.reprojectionRms ? null : pose?.ReprojectionRms;
                fittedMax = pose?.ReprojectionRms == homography.reprojectionRms ? null : pose?.ReprojectionMax;
            }
            return new
            {
                homography.index, homography.pointCount, homography.coverageX, homography.coverageY,
                homographyRms = homography.reprojectionRms, homographyMax = homography.reprojectionMax,
                poseReprojectionRms = fittedRms,
                poseReprojectionMax = fittedMax,
                heldOut
            };
        }).ToArray();
        var fitViewStats = fullViewStats.Where(v => !v.heldOut).ToArray();
        var worstView = cameraModel == "fisheye"
            ? fitViewStats.Where(v => v.poseReprojectionRms is not null).OrderByDescending(v => v.poseReprojectionRms!.Value).FirstOrDefault()
            : fitViewStats.Where(v => v.homographyRms is not null).OrderByDescending(v => v.homographyRms!.Value).FirstOrDefault();
        var worstViewRms = worstView is null ? 0 : cameraModel == "fisheye" ? worstView.poseReprojectionRms!.Value : worstView.homographyRms!.Value;
        var worstViewIndex = worstView is null ? (int?)null : worstView.index;
        var worstPoseViewRms = fitViewStats.Where(v => v.poseReprojectionRms is not null).Select(v => v.poseReprojectionRms!.Value).DefaultIfEmpty(0).Max();
        var worstPoseViewIndex = fitViewStats.Where(v => v.poseReprojectionRms is not null).OrderByDescending(v => v.poseReprojectionRms!.Value).Select(v => (int?)v.index).FirstOrDefault();
        var poseRmsValues = fitViewStats.Where(v => v.poseReprojectionRms is not null).Select(v => v.poseReprojectionRms!.Value).OrderBy(v => v).ToArray();
        var medianPoseRms = poseRmsValues.Length == 0 ? 0d : poseRmsValues.Length % 2 == 1 ? poseRmsValues[poseRmsValues.Length / 2] : (poseRmsValues[poseRmsValues.Length / 2 - 1] + poseRmsValues[poseRmsValues.Length / 2]) / 2d;
        var fisheyeModelActive = model.LensModel == "opencv_fisheye";
        var maxPoseViewRms = node.GetDouble("maxPoseViewRms", 0);
        if (!double.IsFinite(maxPoseViewRms) || maxPoseViewRms is < 0 or > 100) throw new InvalidOperationException("maxPoseViewRms must be finite and between 0 and 100 (0 disables the fitted-model per-view gate).");
        if (maxPoseViewRms > 0 && (nativePolynomialDistortionActive || telecentricModelActive))
            throw new InvalidOperationException("maxPoseViewRms cannot accurately score the selected native camera model. Use maxViewRms and maxRms or disable this gate.");
        if (maxPoseViewRms > 0)
        {
            var bad = fitViewStats.FirstOrDefault(v => v.poseReprojectionRms is not null && v.poseReprojectionRms > maxPoseViewRms);
            if (bad is not null) throw new InvalidOperationException($"Calibration view {bad.index} has fitted-model reprojection RMS {bad.poseReprojectionRms:0.###} px above maxPoseViewRms {maxPoseViewRms:0.###}; check or disable that view.");
        }
        if (cameraModel == "fisheye" && maxViewRms > 0)
        {
            var bad = fitViewStats.FirstOrDefault(v => v.poseReprojectionRms is not null && v.poseReprojectionRms > maxViewRms);
            if (bad is not null) throw new InvalidOperationException($"Calibration view {bad.index} has fitted fisheye reprojection RMS {bad.poseReprojectionRms:0.###} px above maxViewRms {maxViewRms:0.###}; check or disable that view.");
        }
        // Outlier view: pose RMS more than 3x the median (and above 0.5 px) - the view
        // to inspect/remove first, as mature calibrators flag suspect views.
        var outlierViewIndex = !nativePolynomialDistortionActive && !telecentricModelActive && medianPoseRms > 0 && worstPoseViewRms > Math.Max(0.5, 3 * medianPoseRms) ? worstPoseViewIndex : null;
        string? heldOutReportJson = null; double? heldOutRms = null, heldOutCenterRms = null, heldOutEdgeRms = null; int? heldOutWorstViewIndex = null;
        if (heldOutIndices.Length > 0)
        {
            var heldOutEntries = new List<object>();
            var heldOutEvaluations = new List<ViewZoneEvaluation>();
            foreach (var index in heldOutIndices)
            {
                var evaluation = CameraIntrinsicsInsights.EvaluateViewZones(request.Views[index], model, index, zoneEdgeRatio);
                if (evaluation is null)
                {
                    heldOutEntries.Add(new { index, available = false, method = "unavailable", reason = "Could not estimate a pose or homography for this held-out view." });
                    continue;
                }
                heldOutEvaluations.Add(evaluation);
                heldOutEntries.Add(new
                {
                    index, available = true, method = evaluation.Method, pointCount = evaluation.PointCount,
                    overallRms = Math.Round(evaluation.Zones.OverallRms, 6), overallMax = Math.Round(evaluation.Zones.OverallMax, 6),
                    center = new { rms = RoundNullable(evaluation.Zones.CenterRms), max = RoundNullable(evaluation.Zones.CenterMax), count = evaluation.Zones.CenterCount },
                    edge = new { rms = RoundNullable(evaluation.Zones.EdgeRms), max = RoundNullable(evaluation.Zones.EdgeMax), count = evaluation.Zones.EdgeCount }
                });
            }
            var combined = CameraIntrinsicsInsights.CombineZones(heldOutEvaluations.Select(e => e.Zones).ToArray());
            heldOutRms = Math.Round(combined.OverallRms, 6);
            heldOutCenterRms = combined.CenterRms is null ? null : Math.Round(combined.CenterRms.Value, 6);
            heldOutEdgeRms = combined.EdgeRms is null ? null : Math.Round(combined.EdgeRms.Value, 6);
            var worstHeldOut = heldOutEvaluations.OrderByDescending(e => e.Zones.EdgeRms ?? -1).FirstOrDefault();
            heldOutWorstViewIndex = worstHeldOut?.Index;
            heldOutReportJson = JsonSerializer.Serialize(new
            {
                heldOutViewIndices = heldOutIndices, trainingViewCount = fitRequest.Views.Count, heldOutViewCount = heldOutIndices.Length,
                edgeRatio = zoneEdgeRatio,
                aggregate = new
                {
                    overallRms = heldOutRms, center = new { rms = heldOutCenterRms, count = combined.CenterCount },
                    edge = new { rms = heldOutEdgeRms, count = combined.EdgeCount },
                    edgeToCenterRatio = heldOutCenterRms is > 0 && heldOutEdgeRms is { } er ? Math.Round(er / heldOutCenterRms.Value, 4) : (double?)null,
                    worstEdgeViewIndex = heldOutWorstViewIndex,
                    worstEdgeRms = heldOutEvaluations.Count == 0 ? (double?)null : Math.Round(heldOutEvaluations.Max(e => e.Zones.EdgeRms ?? 0), 6)
                },
                views = heldOutEntries,
                note = "Held-out views are excluded from model fitting; residuals use the fitted model with per-view pose/homography and are split into center and edge zones by normalized sensor distance."
            }, CamelJson);
            if (maxHeldOutEdgeRms > 0 && heldOutEdgeRms is { } edgeRms && edgeRms > maxHeldOutEdgeRms)
                throw new InvalidOperationException($"Held-out edge-zone reprojection RMS {edgeRms:0.###} px exceeds maxHeldOutEdgeRms {maxHeldOutEdgeRms:0.###}; inspect held-out views or improve edge coverage before trusting the model.");
        }
        string? candidateComparisonJson = null;
        if (compareCandidates)
        {
            var candidates = new List<object>();
            foreach (var candidate in new[] { "pinhole", "fisheye", "telecentric" })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var candidateModel = candidate == "fisheye"
                        ? JLVisionCalibration.CalibrateFisheye(fitRequest, cancellationToken).Model
                        : JLVisionCalibration.Calibrate(fitRequest, cancellationToken,
                            candidate == "telecentric" ? "area_scan_telecentric_polynomial" : "area_scan_polynomial",
                            telecentricMagnification, telecentricPixelSizeUm);
                    var fitEvaluations = new List<ViewZoneEvaluation>();
                    for (var i = 0; i < fitRequest.Views.Count; i++)
                    {
                        var evaluation = CameraIntrinsicsInsights.EvaluateViewZones(fitRequest.Views[i], candidateModel, i, zoneEdgeRatio);
                        if (evaluation is not null) fitEvaluations.Add(evaluation);
                    }
                    var zones = CameraIntrinsicsInsights.CombineZones(fitEvaluations.Select(e => e.Zones).ToArray());
                    double? candidateHeldOutOverall = null, candidateHeldOutCenter = null, candidateHeldOutEdge = null;
                    if (heldOutIndices.Length > 0)
                    {
                        var heldOutZones = new List<ZoneResidual>();
                        foreach (var index in heldOutIndices)
                        {
                            var evaluation = CameraIntrinsicsInsights.EvaluateViewZones(request.Views[index], candidateModel, index, zoneEdgeRatio);
                            if (evaluation is not null) heldOutZones.Add(evaluation.Zones);
                        }
                        if (heldOutZones.Count > 0)
                        {
                            var heldOutCombined = CameraIntrinsicsInsights.CombineZones(heldOutZones);
                            candidateHeldOutOverall = Math.Round(heldOutCombined.OverallRms, 6);
                            candidateHeldOutCenter = heldOutCombined.CenterRms is null ? null : Math.Round(heldOutCombined.CenterRms.Value, 6);
                            candidateHeldOutEdge = heldOutCombined.EdgeRms is null ? null : Math.Round(heldOutCombined.EdgeRms.Value, 6);
                        }
                    }
                    candidates.Add(new
                    {
                        cameraModel = candidate, available = true, selected = candidate == cameraModel,
                        rms = Math.Round(candidateModel.Rms, 6), viewCount = fitRequest.Views.Count, evaluatedViewCount = fitEvaluations.Count,
                        worstViewRms = fitEvaluations.Count == 0 ? 0d : Math.Round(fitEvaluations.Max(e => e.Zones.OverallRms), 6),
                        overall = new { rms = Math.Round(zones.OverallRms, 6), max = Math.Round(zones.OverallMax, 6) },
                        center = new { rms = RoundNullable(zones.CenterRms), max = RoundNullable(zones.CenterMax), count = zones.CenterCount },
                        edge = new { rms = RoundNullable(zones.EdgeRms), max = RoundNullable(zones.EdgeMax), count = zones.EdgeCount },
                        heldOutOverallRms = candidateHeldOutOverall, heldOutCenterRms = candidateHeldOutCenter, heldOutEdgeRms = candidateHeldOutEdge,
                        fovCoverageRatio = CameraIntrinsicsInsights.EstimateFovCoverage(candidateModel),
                        sensorCornerCoverageRatio = coverageReport.CoveredRatio,
                        lensModel = candidateModel.LensModel ?? candidateModel.NativeCameraType ?? "brown_conrady"
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    candidates.Add(new { cameraModel = candidate, available = false, selected = candidate == cameraModel, error = ex.Message });
                }
            }
            candidateComparisonJson = JsonSerializer.Serialize(new
            {
                selectedCameraModel = cameraModel, autoSwitched = false,
                note = "Report-only comparison of pinhole, fisheye and telecentric candidates by error and field coverage. The configured cameraModel output is never replaced automatically.",
                edgeRatio = zoneEdgeRatio, coverageGrid = new { columns = coverageGridColumns, rows = coverageGridRows },
                candidates
            }, CamelJson);
        }
        var outputs = new Dictionary<string, VisionValue>
        {
            ["calibrationJson"] = VisionValue.String(resultJson), ["rms"] = VisionValue.Double(rms),
            ["viewStats"] = VisionValue.String(JsonSerializer.Serialize(fullViewStats)),
            ["coverageHeatmapJson"] = VisionValue.String(coverageJson),
            ["meanCoverageX"] = VisionValue.Double(viewStats.Average(v => v.coverageX)),
            ["meanCoverageY"] = VisionValue.Double(viewStats.Average(v => v.coverageY)),
            ["nativePolynomialDistortionActive"] = VisionValue.Boolean(nativePolynomialDistortionActive),
            ["fisheyeModelActive"] = VisionValue.Boolean(fisheyeModelActive),
            ["telecentricModelActive"] = VisionValue.Boolean(telecentricModelActive)
        };
        if (fitViewStats.Any(v => v.homographyRms is not null || v.poseReprojectionRms is not null)) outputs["worstViewRms"] = VisionValue.Double(worstViewRms);
        if (worstViewIndex is not null) outputs["worstViewIndex"] = VisionValue.Integer(worstViewIndex.Value);
        if (worstPoseViewRms > 0) outputs["worstPoseViewRms"] = VisionValue.Double(worstPoseViewRms);
        if (worstPoseViewIndex is not null) outputs["worstPoseViewIndex"] = VisionValue.Integer(worstPoseViewIndex.Value);
        if (outlierViewIndex is not null) outputs["outlierViewIndex"] = VisionValue.Integer(outlierViewIndex.Value);
        if (telecentricReportJson is not null) outputs["telecentricReportJson"] = VisionValue.String(telecentricReportJson);
        if (heldOutReportJson is not null)
        {
            outputs["heldOutReportJson"] = VisionValue.String(heldOutReportJson);
            if (heldOutRms is not null) outputs["heldOutRms"] = VisionValue.Double(heldOutRms.Value);
            if (heldOutCenterRms is not null) outputs["heldOutCenterRms"] = VisionValue.Double(heldOutCenterRms.Value);
            if (heldOutEdgeRms is not null) outputs["heldOutEdgeRms"] = VisionValue.Double(heldOutEdgeRms.Value);
        }
        if (candidateComparisonJson is not null) outputs["candidateComparisonJson"] = VisionValue.String(candidateComparisonJson);
        if (workingProfile is not null) outputs["workingProfileJson"] = VisionValue.String(JsonSerializer.Serialize(workingProfile, CamelJson));
        var diag = CoordinateValidation.Diagnostics(Type,
            ("views", request.Views.Count), ("rms", rms), ("cameraModel", cameraModel),
            ("imageWidth", request.ImageWidth), ("imageHeight", request.ImageHeight),
            ("telecentricParameterSource", cameraModel == "telecentric" ? telecentricParameterSource : null),
            ("telecentricReportJson", telecentricReportJson),
            ("worstViewRms", worstViewRms), ("worstPoseViewRms", worstPoseViewRms),
            ("medianPoseRms", medianPoseRms), ("outlierViewIndex", outlierViewIndex),
            ("meanCoverageX", viewStats.Average(v => v.coverageX)), ("meanCoverageY", viewStats.Average(v => v.coverageY)),
            ("nativePolynomialDistortionActive", nativePolynomialDistortionActive),
            ("fisheyeModelActive", fisheyeModelActive), ("telecentricModelActive", telecentricModelActive),
            ("coverageGridColumns", coverageGridColumns), ("coverageGridRows", coverageGridRows),
            ("coveredCellRatio", coverageReport.CoveredRatio), ("edgeCoverageRatio", coverageReport.EdgeCoverageRatio),
            ("edgeBlindCellCount", coverageReport.EdgeBlindCells.Length),
            ("heldOutViewIndices", heldOutIndices), ("heldOutRms", heldOutRms), ("heldOutEdgeRms", heldOutEdgeRms),
            ("compareCandidates", compareCandidates),
            ("workingProfileRecorded", workingProfile is not null));
        outputs["diagnostics"] = VisionValue.String(diag);
        return ValueTask.FromResult(new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["diagnostics"] = diag, ["views"] = request.Views.Count, ["imageSize"] = $"{request.ImageWidth}x{request.ImageHeight}", ["rms"] = rms, ["cameraModel"] = cameraModel,
            ["telecentricMagnification"] = cameraModel == "telecentric" ? telecentricMagnification : null, ["telecentricPixelSizeUm"] = cameraModel == "telecentric" ? telecentricPixelSizeUm : null,
            ["telecentricParameterSource"] = cameraModel == "telecentric" ? telecentricParameterSource : null, ["telecentricReportJson"] = telecentricReportJson,
            ["maxTelecentricDriftPercent"] = cameraModel == "telecentric" ? maxTelecentricDriftPercent : null, ["maxViewRms"] = maxViewRms, ["maxPoseViewRms"] = maxPoseViewRms, ["maxRms"] = maxRms,
            ["worstViewRms"] = worstViewRms, ["worstPoseViewRms"] = worstPoseViewRms, ["worstPoseViewIndex"] = worstPoseViewIndex, ["medianPoseRms"] = medianPoseRms, ["outlierViewIndex"] = outlierViewIndex,
            ["nativePolynomialDistortionActive"] = nativePolynomialDistortionActive, ["fisheyeModelActive"] = fisheyeModelActive, ["telecentricModelActive"] = telecentricModelActive,
            ["poseRmsModel"] = telecentricModelActive ? "not available for telecentric projection model" : nativePolynomialDistortionActive ? "not available for native polynomial distortion" : fisheyeModelActive ? "OpenCV fisheye fitted model" : "pinhole",
            ["meanCoverageX"] = viewStats.Average(v => v.coverageX), ["meanCoverageY"] = viewStats.Average(v => v.coverageY),
            ["model"] = model.LensModel ?? model.NativeCameraType ?? "brown_conrady", ["algorithmBackend"] = fisheyeModelActive ? "opencv" : "jlvision", ["calibrationBackend"] = fisheyeModelActive ? "opencv" : "jlvision",
            ["coverageHeatmapJson"] = coverageJson, ["coverageGridColumns"] = coverageGridColumns, ["coverageGridRows"] = coverageGridRows,
            ["coveredCellRatio"] = coverageReport.CoveredRatio, ["edgeCoverageRatio"] = coverageReport.EdgeCoverageRatio, ["edgeBlindCellCount"] = coverageReport.EdgeBlindCells.Length,
            ["heldOutViewIndices"] = heldOutIndices, ["heldOutReportJson"] = heldOutReportJson, ["heldOutRms"] = heldOutRms, ["heldOutCenterRms"] = heldOutCenterRms, ["heldOutEdgeRms"] = heldOutEdgeRms, ["heldOutWorstViewIndex"] = heldOutWorstViewIndex,
            ["maxHeldOutEdgeRms"] = maxHeldOutEdgeRms, ["zoneEdgeRatio"] = zoneEdgeRatio,
            ["compareCandidates"] = compareCandidates, ["candidateComparisonJson"] = candidateComparisonJson,
            ["workingProfile"] = workingProfile, ["workingProfileJson"] = workingProfile is null ? null : JsonSerializer.Serialize(workingProfile, CamelJson)
        }));
    }

    private static double? RoundNullable(double? value) => value is null ? null : Math.Round(value.Value, 6);
}
