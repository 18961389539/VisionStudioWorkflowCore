using System.Globalization;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Dual / shared-board multi-camera extrinsics (PD-2): solve the rigid SE(3) transform that maps
/// coordinates from camera A into camera B from synchronized calibration-board observations.
/// Backend: OpenCV (SolvePnP / StereoCalibrate / pose average). JLVision in this package exposes
/// calibrate_cameras for intrinsics only — no stereo extrinsics or multi-cam hand-eye API to wire.
/// Supports pose-pair mode (targetToCamera 4x4 per camera) and points mode (object/image points +
/// intrinsics via SolvePnP or OpenCV StereoCalibrate). Summary always sets calibrationBackend=opencv.
/// Honest limits vs HALCON calibrate_cameras / Cognex multi-camera: no N-camera bundle adjustment,
/// no online live sync capture session, no distortion re-estimation in average mode, no stereo
/// rectification maps here (use image.undistort + custom remap), and no versioned dual-cam asset
/// store beyond exporting Transform3D / matrixJson for frame-tree use.
/// </summary>
public sealed class DualCameraExtrinsicsNode : IVisionNodeExecutor
{
    public string Type => "calibration.dualCameraExtrinsics";
    private const double Epsilon = 1e-9;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var pairsJson = context.TryGetValue("pairsJson", out var connected)
            ? connected.Require<string>("pairsJson")
            : node.GetString("pairsJson", "{}");
        DualCameraRequest request;
        try
        {
            request = JsonSerializer.Deserialize<DualCameraRequest>(pairsJson, JsonOpts)
                ?? throw new JsonException("empty payload");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid pairsJson: {ex.Message}", ex);
        }

        var inputMode = node.GetString("inputMode", "poses").Trim().ToLowerInvariant();
        if (inputMode is not ("poses" or "points"))
            throw new InvalidOperationException("inputMode must be poses or points.");
        var method = inputMode == "poses" ? "average" : node.GetString("method", "average").Trim().ToLowerInvariant();
        if (method is not ("average" or "stereocalibrate"))
            throw new InvalidOperationException("method must be average or stereoCalibrate.");
        var maxPoseOutlierRatio = node.GetDouble("maxPoseOutlierRatio", 0.34);
        if (!double.IsFinite(maxPoseOutlierRatio) || maxPoseOutlierRatio is < 0 or > 1)
            throw new InvalidOperationException("maxPoseOutlierRatio must be finite and between 0 and 1.");

        var pairs = request.Pairs ?? [];
        if (pairs.Count < 3) throw new InvalidOperationException("Dual-camera extrinsics require at least three synchronized board pairs.");
        if (pairs.Count > 500) throw new InvalidOperationException("Dual-camera extrinsics accept at most 500 pairs.");
        var intrinsicsVersion = string.IsNullOrWhiteSpace(request.IntrinsicsVersion)
            ? node.GetString("intrinsicsVersion", "unspecified").Trim()
            : request.IntrinsicsVersion.Trim();
        var cameraModelA = string.IsNullOrWhiteSpace(request.CameraModelA)
            ? node.GetString("cameraModelA", "unspecified").Trim()
            : request.CameraModelA.Trim();
        var cameraModelB = string.IsNullOrWhiteSpace(request.CameraModelB)
            ? node.GetString("cameraModelB", "unspecified").Trim()
            : request.CameraModelB.Trim();
        if (inputMode == "points" && method == "stereocalibrate")
        {
            if (request.ImageWidth is { } requestWidth && node.GetInt("imageWidth", 0) > 0 && requestWidth != node.GetInt("imageWidth", 0))
                throw new InvalidOperationException($"stereoCalibrate imageWidth conflict: pairsJson={requestWidth}, parameter={node.GetInt("imageWidth", 0)}.");
            if (request.ImageHeight is { } requestHeight && node.GetInt("imageHeight", 0) > 0 && requestHeight != node.GetInt("imageHeight", 0))
                throw new InvalidOperationException($"stereoCalibrate imageHeight conflict: pairsJson={requestHeight}, parameter={node.GetInt("imageHeight", 0)}.");
        }

        var rotationWeight = node.GetDouble("rotationWeight", 50);
        if (!double.IsFinite(rotationWeight) || rotationWeight is < 0.001 or > 1e6)
            throw new InvalidOperationException("rotationWeight must be finite and between 0.001 and 1000000 translation units per radian.");
        var heldOut = ParseIndexSet(node.GetString("heldOutPairIndices", ""), pairs.Count, "heldOutPairIndices");
        var excluded = ParseIndexSet(node.GetString("excludedPairIndices", ""), pairs.Count, "excludedPairIndices");
        if (heldOut.Overlaps(excluded))
            throw new InvalidOperationException("heldOutPairIndices and excludedPairIndices must not list the same pair.");
        var maxSyncTimeDelta = node.GetDouble("maxSyncTimeDelta", 0);
        if (!double.IsFinite(maxSyncTimeDelta) || maxSyncTimeDelta is < 0 or > 1e12)
            throw new InvalidOperationException("maxSyncTimeDelta must be finite and between 0 and 1e12 (0 only displays the time delta).");
        var maxFrameDelta = node.GetInt("maxFrameDelta", 0);
        if (maxFrameDelta is < 0 or > 1_000_000)
            throw new InvalidOperationException("maxFrameDelta must be an integer between 0 and 1000000.");
        var maxHeldOutReprojectionPx = node.GetDouble("maxHeldOutReprojectionPx", 0);
        if (!double.IsFinite(maxHeldOutReprojectionPx) || maxHeldOutReprojectionPx is < 0 or > 1000)
            throw new InvalidOperationException("maxHeldOutReprojectionPx must be finite and between 0 and 1000 (0 disables).");
        var maxHeldOutScaleDeviation = node.GetDouble("maxHeldOutScaleDeviation", 0);
        if (!double.IsFinite(maxHeldOutScaleDeviation) || maxHeldOutScaleDeviation is < 0 or > 10)
            throw new InvalidOperationException("maxHeldOutScaleDeviation must be finite and between 0 and 10 (0 disables).");
        var minSupportRatio = node.GetDouble("minSupportRatio", 0.5);
        if (!double.IsFinite(minSupportRatio) || minSupportRatio is <= 0 or > 1)
            throw new InvalidOperationException("minSupportRatio must be finite and between 0 and 1 (exclusive of 0).");
        var rejectMinoritySupport = node.GetBool("rejectMinoritySupport", false);
        if (maxHeldOutReprojectionPx > 0 && inputMode != "points")
            throw new InvalidOperationException("maxHeldOutReprojectionPx requires inputMode=points; pose pairs have no image points to reproject.");

        var fitIndices = Enumerable.Range(0, pairs.Count).Where(index => !heldOut.Contains(index) && !excluded.Contains(index)).ToArray();
        var beforeIndices = Enumerable.Range(0, pairs.Count).Where(index => !heldOut.Contains(index)).ToArray();
        if (fitIndices.Length < 3)
            throw new InvalidOperationException($"Dual-camera extrinsics need at least three pairs after held-out ({heldOut.Count}) and excluded ({excluded.Count}) indices; {fitIndices.Length} remain.");

        var observations = inputMode == "poses"
            ? BuildPoseObservations(pairs, cancellationToken)
            : BuildPointObservations(request, pairs, cancellationToken);

        FitResult? beforeFit = null;
        string? beforeError = null;
        if (excluded.Count > 0)
        {
            try { beforeFit = SolveSubset(request, pairs, observations, beforeIndices, inputMode, method, node, rotationWeight, maxPoseOutlierRatio, cancellationToken); }
            catch (Exception ex) when (ex is InvalidOperationException or OpenCVException)
            { beforeError = ex.Message; }
        }
        var fit = SolveSubset(request, pairs, observations, fitIndices, inputMode, method, node, rotationWeight, maxPoseOutlierRatio, cancellationToken);
        var solvePath = fit.SolvePath;
        var mean = fit.Mean;
        var residuals = fit.Residuals;
        var translationRms = residuals.TranslationRms;
        var rotationRmsDeg = residuals.RotationRmsDeg;
        var maxTranslationError = residuals.MaxTranslationError;
        var maxRotationErrorDeg = residuals.MaxRotationErrorDeg;
        var worstTranslationIndex = residuals.WorstTranslationIndex;
        var worstRotationIndex = residuals.WorstRotationIndex;
        var worstSampleIndex = residuals.WorstSampleIndex;
        if (new[] { translationRms, rotationRmsDeg, maxTranslationError, maxRotationErrorDeg }.Any(x => !double.IsFinite(x)))
            throw new InvalidOperationException("Dual-camera solve returned non-finite quality metrics.");

        var maxTranslationGate = node.GetDouble("maxTranslationError", 0);
        var maxRotationGate = node.GetDouble("maxRotationErrorDeg", 0);
        if (!double.IsFinite(maxTranslationGate) || maxTranslationGate is < 0 or > 1e6)
            throw new InvalidOperationException("maxTranslationError must be finite and between 0 and 1000000 (0 disables).");
        if (!double.IsFinite(maxRotationGate) || maxRotationGate is < 0 or > 180)
            throw new InvalidOperationException("maxRotationErrorDeg must be finite and between 0 and 180 (0 disables).");
        if (maxTranslationGate > 0 && maxTranslationError > maxTranslationGate)
            throw new InvalidOperationException($"Dual-camera pair {worstTranslationIndex} translation residual {maxTranslationError:0.####} exceeds maxTranslationError {maxTranslationGate:0.####}; remove or re-capture that pair.");
        if (maxRotationGate > 0 && maxRotationErrorDeg > maxRotationGate)
            throw new InvalidOperationException($"Dual-camera pair {worstRotationIndex} rotation residual {maxRotationErrorDeg:0.####} deg exceeds maxRotationErrorDeg {maxRotationGate:0.####}; remove or re-capture that pair.");

        var heldOutReport = BuildHeldOutReport(request, pairs, observations, heldOut, fitIndices.Length, mean, inputMode, cancellationToken);
        if (maxHeldOutReprojectionPx > 0 && heldOut.Count > 0)
        {
            if (heldOutReport.ReprojectionRms is not { } heldOutRms || !double.IsFinite(heldOutRms))
                throw new InvalidOperationException("maxHeldOutReprojectionPx is set, but the held-out pairs did not produce a finite dual-view reprojection RMS.");
            if (heldOutRms > maxHeldOutReprojectionPx)
                throw new InvalidOperationException($"Held-out dual-view reprojection RMS {heldOutRms:0.####} px exceeds maxHeldOutReprojectionPx {maxHeldOutReprojectionPx:0.####}; worstPairIndex={heldOutReport.WorstReprojectionIndex}.");
        }
        if (maxHeldOutScaleDeviation > 0 && heldOut.Count > 0)
        {
            if (heldOutReport.ScaleDeviation is not { } scale || !double.IsFinite(scale))
                throw new InvalidOperationException("maxHeldOutScaleDeviation is set, but the held-out pairs did not produce a finite scale deviation.");
            if (scale > maxHeldOutScaleDeviation)
                throw new InvalidOperationException($"Held-out scale deviation {scale:0.####} exceeds maxHeldOutScaleDeviation {maxHeldOutScaleDeviation:0.####}; worstPairIndex={heldOutReport.WorstScaleIndex}.");
        }

        var support = BuildSupportReport(observations, fitIndices, beforeIndices, mean, minSupportRatio, cancellationToken);
        if (rejectMinoritySupport && support.MinoritySupported)
            throw new InvalidOperationException($"Dual-camera solution is supported by only {support.SupportingPairCount}/{fitIndices.Length} pairs (support ratio {support.SupportRatio:0.0%} < minSupportRatio={minSupportRatio:0.0%}); supportingPairIndices=[{string.Join(",", support.SupportingPairIndices)}].");

        var pairDiagnostics = BuildPairDiagnostics(pairs, observations, mean, fit, heldOut, excluded, maxSyncTimeDelta, maxFrameDelta);
        var suspectedMismatchCount = pairDiagnostics.Count(item => item.SuspectedMismatch);
        var exclusionComparison = BuildExclusionComparison(excluded, beforeFit, beforeError, fit, observations, beforeIndices, fitIndices);

        // Stereo historically reports the single solution as inlier index 0. Average mode reports original pair indices.
        var poseOutlierIndices = method == "stereocalibrate" ? [] : fit.OutlierIndices;
        var inlierPairIndices = method == "stereocalibrate" ? new[] { 0 } : fit.InlierIndices;
        var removedPairCount = method == "stereocalibrate" ? 0 : fit.OutlierIndices.Length;
        var poseOutlierRatio = method == "stereocalibrate" ? 0 : fit.PoseOutlierRatio;
        var poseDistribution = fit.PoseDistribution;
        var sampleResiduals = residuals.Samples;

        var baseline = BaselineOf(mean);
        var sourceFrame = CoordinateValidation.RequireFrame(node.GetString("sourceFrame", "CameraA"), "sourceFrame");
        var targetFrame = CoordinateValidation.RequireFrame(node.GetString("targetFrame", "CameraB"), "targetFrame");
        if (sourceFrame.Equals(targetFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("sourceFrame and targetFrame must name different cameras.");
        var unit = CoordinateValidation.RequireUnit(node.GetString("unit", "mm"), "unit");
        var axisBaseline = BuildAxisBaseline(mean, unit, sourceFrame, targetFrame);
        var transform = new VisionTransform3D(sourceFrame, targetFrame, unit, [.. mean]);
        var matrixJson = JsonSerializer.Serialize(new
        {
            sourceFrame,
            targetFrame,
            unit,
            matrix = mean,
            baseline,
            axisBaseline,
            solvePath,
            pairCount = pairs.Count,
            intrinsicsVersion,
            cameraModelA,
            cameraModelB,
            imageWidth = method == "stereocalibrate" ? node.GetInt("imageWidth", request.ImageWidth ?? 0) : (int?)null,
            imageHeight = method == "stereocalibrate" ? node.GetInt("imageHeight", request.ImageHeight ?? 0) : (int?)null
        });

        var summary = new Dictionary<string, object?>
        {
            ["inputMode"] = inputMode,
            ["method"] = method,
            ["solvePath"] = solvePath,
            ["pairCount"] = pairs.Count,
            ["translationRms"] = translationRms,
            ["rotationRmsDeg"] = rotationRmsDeg,
            ["maxTranslationError"] = maxTranslationError,
            ["maxRotationErrorDeg"] = maxRotationErrorDeg,
            ["worstSampleIndex"] = worstSampleIndex,
            ["worstTranslationSampleIndex"] = worstTranslationIndex,
            ["worstRotationSampleIndex"] = worstRotationIndex,
            ["baseline"] = baseline,
            ["rotationWeight"] = rotationWeight,
            ["intrinsicsVersion"] = intrinsicsVersion,
            ["cameraModelA"] = cameraModelA,
            ["cameraModelB"] = cameraModelB,
            ["poseOutlierIndices"] = poseOutlierIndices,
            ["inlierPairIndices"] = inlierPairIndices,
            ["removedPairCount"] = removedPairCount,
            ["poseOutlierRatio"] = poseOutlierRatio,
            ["poseDistribution"] = poseDistribution,
            ["transform"] = transform,
            ["calibrationBackend"] = "opencv",
            ["algorithmBackend"] = "opencv",
            ["algorithmDetail"] = method == "stereocalibrate" ? "opencv-stereoCalibrate" : (inputMode == "points" ? "opencv-solvePnP+average" : "opencv-pose-average"),
            ["limits"] = "OpenCV backend (no JLVision stereo/hand-eye API in this package). No N-camera bundle; no live multi-cam capture session; average mode does not refine intrinsics; no stereo rectification maps.",
            ["heldOutPairCount"] = heldOut.Count,
            ["suspectedMismatchCount"] = suspectedMismatchCount,
            ["minoritySupported"] = support.MinoritySupported,
            ["supportingPairCount"] = support.SupportingPairCount
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["transform"] = VisionValue.Transform3D(transform),
            ["matrixJson"] = VisionValue.String(matrixJson),
            ["translationRms"] = VisionValue.Double(translationRms),
            ["rotationRmsDeg"] = VisionValue.Double(rotationRmsDeg),
            ["baseline"] = VisionValue.Double(baseline),
            ["maxTranslationError"] = VisionValue.Double(maxTranslationError),
            ["maxRotationErrorDeg"] = VisionValue.Double(maxRotationErrorDeg),
            ["worstSampleIndex"] = VisionValue.Integer(worstSampleIndex),
            ["worstTranslationSampleIndex"] = VisionValue.Integer(worstTranslationIndex),
            ["worstRotationSampleIndex"] = VisionValue.Integer(worstRotationIndex),
            ["pairCount"] = VisionValue.Integer(pairs.Count),
            ["outlierPairIndicesJson"] = VisionValue.String(JsonSerializer.Serialize(poseOutlierIndices)),
            ["inlierPairIndicesJson"] = VisionValue.String(JsonSerializer.Serialize(inlierPairIndices)),
            ["removedPairCount"] = VisionValue.Integer(removedPairCount),
            ["poseDistributionJson"] = VisionValue.String(JsonSerializer.Serialize(poseDistribution)),
            ["sampleResidualsJson"] = VisionValue.String(JsonSerializer.Serialize(sampleResiduals)),
            ["syncPairDiagnosticsJson"] = VisionValue.String(JsonSerializer.Serialize(pairDiagnostics.Select(item => item.Payload))),
            ["axisBaselineJson"] = VisionValue.String(JsonSerializer.Serialize(axisBaseline)),
            ["stereoHeldOutReportJson"] = VisionValue.String(JsonSerializer.Serialize(heldOutReport.Payload)),
            ["exclusionComparisonJson"] = VisionValue.String(JsonSerializer.Serialize(exclusionComparison)),
            ["supportReportJson"] = VisionValue.String(JsonSerializer.Serialize(support.Payload)),
            ["heldOutPairCount"] = VisionValue.Integer(heldOut.Count),
            ["minoritySupported"] = VisionValue.Boolean(support.MinoritySupported),
            ["supportingPairCount"] = VisionValue.Integer(support.SupportingPairCount)
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    private static object BuildPoseDistribution(IReadOnlyList<double[]> poses, double[] mean)
    {
        var translations = poses.Select(pose => Math.Sqrt(pose[3] * pose[3] + pose[7] * pose[7] + pose[11] * pose[11])).ToArray();
        var rotations = poses.Select(pose => RotationDistanceDeg(pose, mean)).ToArray();
        return new
        {
            pairCount = poses.Count,
            baselineMin = translations.Min(),
            baselineMax = translations.Max(),
            baselineMean = translations.Average(),
            rotationFromMeanMinDeg = rotations.Min(),
            rotationFromMeanMaxDeg = rotations.Max(),
            rotationFromMeanRmsDeg = Math.Sqrt(rotations.Average(value => value * value))
        };
    }

    private static int[] DetectPoseOutliers(IReadOnlyList<double[]> poses, double[] mean)
    {
        var translations = poses.Select(pose => TranslationDistance(pose, mean)).ToArray();
        var rotations = poses.Select(pose => RotationDistanceDeg(pose, mean)).ToArray();
        var translationMedian = Median(translations);
        var rotationMedian = Median(rotations);
        var translationThreshold = Math.Max(3 * translationMedian, 1e-6);
        var rotationThreshold = Math.Max(3 * rotationMedian, 0.01);
        return Enumerable.Range(0, poses.Count)
            .Where(index => translations[index] > translationThreshold || rotations[index] > rotationThreshold)
            .ToArray();
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.OrderBy(value => value).ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static Observation[] BuildPoseObservations(IReadOnlyList<DualCameraPair> pairs, CancellationToken ct)
    {
        var observations = new Observation[pairs.Count];
        for (var i = 0; i < pairs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pair = pairs[i] ?? throw new InvalidOperationException($"Pair {i} is null.");
            var a = RequireMatrix(pair.TargetToCameraA, $"pairs[{i}].targetToCameraA");
            var b = RequireMatrix(pair.TargetToCameraB, $"pairs[{i}].targetToCameraB");
            ValidateRigid(a, $"pairs[{i}].targetToCameraA");
            ValidateRigid(b, $"pairs[{i}].targetToCameraB");
            // P_camB = T_B * P_target; P_camA = T_A * P_target ⇒ T_A→B = T_B * inv(T_A)
            observations[i] = new Observation(i, Multiply(b, Inverse(a)), a, b);
        }
        return observations;
    }

    private static Observation[] BuildPointObservations(DualCameraRequest request, IReadOnlyList<DualCameraPair> pairs, CancellationToken ct)
    {
        var cameraA = RequireCameraMatrix(request.CameraMatrixA, "cameraMatrixA");
        var cameraB = RequireCameraMatrix(request.CameraMatrixB, "cameraMatrixB");
        var distA = RequireDistCoeffs(request.DistCoeffsA, "distCoeffsA");
        var distB = RequireDistCoeffs(request.DistCoeffsB, "distCoeffsB");
        var observations = new Observation[pairs.Count];
        for (var i = 0; i < pairs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pair = pairs[i] ?? throw new InvalidOperationException($"Pair {i} is null.");
            var objects = RequireObjectPoints(pair.ObjectPoints, i);
            var imageA = RequireImagePoints(pair.ImagePointsA, objects.Length, i, "A");
            var imageB = RequireImagePoints(pair.ImagePointsB, objects.Length, i, "B");
            var ta = SolvePnPMatrix(objects, imageA, cameraA, distA, i, "A");
            var tb = SolvePnPMatrix(objects, imageB, cameraB, distB, i, "B");
            observations[i] = new Observation(i, Multiply(tb, Inverse(ta)), ta, tb);
        }
        return observations;
    }

    private static FitResult SolveSubset(
        DualCameraRequest request,
        IReadOnlyList<DualCameraPair> pairs,
        IReadOnlyList<Observation> observations,
        IReadOnlyList<int> indices,
        string inputMode,
        string method,
        NodeDefinition node,
        double rotationWeight,
        double maxPoseOutlierRatio,
        CancellationToken ct)
    {
        var subset = indices.Select(index => observations[index]).ToArray();
        if (method == "stereocalibrate")
        {
            var stereo = SolveStereoCalibrate(request, pairs, indices, node, ct);
            ValidateRigid(stereo, "dual-camera solution");
            return new FitResult(
                stereo,
                "stereoCalibrate",
                [],
                indices.ToArray(),
                BuildPoseDistribution([stereo], stereo),
                BuildResiduals(subset, stereo, rotationWeight),
                0);
        }

        var relatives = subset.Select(item => item.Relative).ToArray();
        var preliminary = MeanRigid(relatives);
        var distribution = BuildPoseDistribution(relatives, preliminary);
        var removeOutliers = inputMode == "poses" && method == "average";
        var outlierLocal = removeOutliers ? DetectPoseOutliers(relatives, preliminary) : [];
        var outlierOriginal = outlierLocal.Select(index => subset[index].Index).ToArray();
        var ratio = relatives.Length == 0 ? 0 : (double)outlierOriginal.Length / relatives.Length;
        if (ratio > maxPoseOutlierRatio)
            throw new InvalidOperationException($"Pose-average outlier ratio {ratio:0.0%} exceeds maxPoseOutlierRatio={maxPoseOutlierRatio:0.0%}; outlierPairIndex=[{string.Join(",", outlierOriginal)}]. Remove or re-capture those pairs.");
        // 低于离群门限时不移除会让少量异常对继续拖动均值；这里先剔除再加权平均，
        // 并把实际参与求解的对号输出，便于追溯“为什么基线与上次不同”。
        var outlierSet = outlierOriginal.ToHashSet();
        var inliers = subset.Where(item => !outlierSet.Contains(item.Index)).Select(item => item.Relative).ToArray();
        if (inliers.Length == 0)
            throw new InvalidOperationException("Pose-average outlier rejection removed every pair.");
        var mean = outlierOriginal.Length > 0 ? MeanRigid(inliers) : preliminary;
        ValidateRigid(mean, "dual-camera solution");
        var inlierIndices = subset.Where(item => !outlierSet.Contains(item.Index)).Select(item => item.Index).ToArray();
        return new FitResult(
            mean,
            inputMode == "poses" ? "poses-average" : "points-pnp-average",
            outlierOriginal,
            inlierIndices,
            distribution,
            BuildResiduals(subset, mean, rotationWeight),
            ratio);
    }

    private static double[] SolveStereoCalibrate(DualCameraRequest request, IReadOnlyList<DualCameraPair> pairs, IReadOnlyList<int> indices, NodeDefinition node, CancellationToken ct)
    {
        var width = node.GetInt("imageWidth", request.ImageWidth ?? 0);
        var height = node.GetInt("imageHeight", request.ImageHeight ?? 0);
        if (width is < 16 or > 32768 || height is < 16 or > 32768)
            throw new InvalidOperationException("stereoCalibrate requires imageWidth/imageHeight (or pairsJson imageWidth/Height) between 16 and 32768.");

        var cameraA = RequireCameraMatrix(request.CameraMatrixA, "cameraMatrixA");
        var cameraB = RequireCameraMatrix(request.CameraMatrixB, "cameraMatrixB");
        var distA = RequireDistCoeffs(request.DistCoeffsA, "distCoeffsA");
        var distB = RequireDistCoeffs(request.DistCoeffsB, "distCoeffsB");

        var objectPoints = new List<Mat>();
        var imagePointsA = new List<Mat>();
        var imagePointsB = new List<Mat>();
        try
        {
            foreach (var i in indices)
            {
                ct.ThrowIfCancellationRequested();
                var pair = pairs[i] ?? throw new InvalidOperationException($"Pair {i} is null.");
                var objects = RequireObjectPoints(pair.ObjectPoints, i);
                var ia = RequireImagePoints(pair.ImagePointsA, objects.Length, i, "A");
                var ib = RequireImagePoints(pair.ImagePointsB, objects.Length, i, "B");
                objectPoints.Add(MatOfPoint3f(objects));
                imagePointsA.Add(MatOfPoint2f(ia));
                imagePointsB.Add(MatOfPoint2f(ib));
            }

            using var camMatA = MatFrom3x3(cameraA);
            using var camMatB = MatFrom3x3(cameraB);
            using var distMatA = MatFromDist(distA);
            using var distMatB = MatFromDist(distB);
            using var r = new Mat();
            using var t = new Mat();
            using var e = new Mat();
            using var f = new Mat();
            // Fix intrinsics: callers should solve each camera with calibration.cameraIntrinsics first.
            Cv2.StereoCalibrate(
                objectPoints, imagePointsA, imagePointsB,
                camMatA, distMatA, camMatB, distMatB,
                new Size(width, height),
                r, t, e, f,
                CalibrationFlags.FixIntrinsic);

            ct.ThrowIfCancellationRequested();
            if (r.Empty() || t.Empty())
                throw new InvalidOperationException("OpenCV StereoCalibrate returned an empty solution; check board coverage and pair count.");

            var matrix = Identity();
            for (var row = 0; row < 3; row++)
            for (var col = 0; col < 3; col++)
                matrix[row * 4 + col] = r.At<double>(row, col);
            matrix[3] = t.At<double>(0, 0);
            matrix[7] = t.Rows == 3 ? t.At<double>(1, 0) : t.At<double>(0, 1);
            matrix[11] = t.Rows == 3 ? t.At<double>(2, 0) : t.At<double>(0, 2);
            return matrix;
        }
        finally
        {
            foreach (var mat in objectPoints.Concat(imagePointsA).Concat(imagePointsB)) mat.Dispose();
        }
    }

    private static double[] SolvePnPMatrix(Point3f[] objects, Point2f[] image, double[] cameraMatrix, double[] dist, int pairIndex, string camera)
    {
        using var cameraMat = MatFrom3x3(cameraMatrix);
        using var distMat = MatFromDist(dist);
        using var rvec = new Mat();
        using var tvec = new Mat();
        using var objectMat = MatOfPoint3f(objects);
        using var imageMat = MatOfPoint2f(image);
        try { Cv2.SolvePnP(objectMat, imageMat, cameraMat, distMat, rvec, tvec); }
        catch (OpenCVException ex) { throw new InvalidOperationException($"SolvePnP failed for pair {pairIndex} camera {camera}: {ex.Message}", ex); }
        if (rvec.Empty() || tvec.Empty())
            throw new InvalidOperationException($"SolvePnP failed for pair {pairIndex} camera {camera}; check points and intrinsics.");
        using var rotation = new Mat();
        Cv2.Rodrigues(rvec, rotation);
        var matrix = Identity();
        for (var row = 0; row < 3; row++)
        for (var col = 0; col < 3; col++)
            matrix[row * 4 + col] = rotation.At<double>(row, col);
        matrix[3] = tvec.At<double>(0, 0);
        matrix[7] = tvec.At<double>(1, 0);
        matrix[11] = tvec.At<double>(2, 0);
        ValidateRigid(matrix, $"pair {pairIndex} camera {camera} PnP");
        return matrix;
    }

    private static Point3f[] RequireObjectPoints(List<List<double>>? points, int pairIndex)
    {
        if (points is null || points.Count < 6)
            throw new InvalidOperationException($"Pair {pairIndex} objectPoints require at least six [X,Y,Z] points.");
        if (points.Count > 5000)
            throw new InvalidOperationException($"Pair {pairIndex} exceeds 5000 object points.");
        if (points.Any(p => p is null || p.Count != 3 || p.Any(v => !double.IsFinite(v))))
            throw new InvalidOperationException($"Pair {pairIndex} objectPoints must be finite [X,Y,Z] arrays.");
        return points.Select(p => new Point3f((float)p[0], (float)p[1], (float)p[2])).ToArray();
    }

    private static Point2f[] RequireImagePoints(List<List<double>>? points, int expected, int pairIndex, string camera)
    {
        if (points is null || points.Count != expected)
            throw new InvalidOperationException($"Pair {pairIndex} imagePoints{camera} must match objectPoints count ({expected}).");
        if (points.Any(p => p is null || p.Count != 2 || p.Any(v => !double.IsFinite(v))))
            throw new InvalidOperationException($"Pair {pairIndex} imagePoints{camera} must be finite [u,v] arrays.");
        return points.Select(p => new Point2f((float)p[0], (float)p[1])).ToArray();
    }

    private static double[] RequireMatrix(double[]? matrix, string name)
    {
        if (matrix is not { Length: 16 } || matrix.Any(v => !double.IsFinite(v) || Math.Abs(v) > 1e9))
            throw new InvalidOperationException($"{name} must be a finite row-major 4x4 matrix.");
        return matrix;
    }

    private static double[] RequireCameraMatrix(double[]? matrix, string name)
    {
        if (matrix is not { Length: 9 } || matrix.Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException($"{name} must be a finite row-major 3x3 camera matrix.");
        if (matrix[0] <= 0 || matrix[4] <= 0)
            throw new InvalidOperationException($"{name} focal lengths (fx, fy) must be positive.");
        return matrix;
    }

    private static double[] RequireDistCoeffs(double[]? coeffs, string name)
    {
        if (coeffs is null) return [0, 0, 0, 0, 0];
        if (coeffs.Length is < 4 or > 14 || coeffs.Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException($"{name} must be 4..14 finite distortion coefficients (or omit for zeros).");
        return coeffs;
    }

    private static Mat MatFrom3x3(double[] m)
    {
        var mat = new Mat(3, 3, MatType.CV_64FC1);
        for (var i = 0; i < 9; i++) mat.Set(i / 3, i % 3, m[i]);
        return mat;
    }

    private static Mat MatFromDist(double[] d)
    {
        var mat = new Mat(d.Length, 1, MatType.CV_64FC1);
        for (var i = 0; i < d.Length; i++) mat.Set(i, 0, d[i]);
        return mat;
    }

    private static Mat MatOfPoint3f(Point3f[] points)
    {
        var mat = new Mat(points.Length, 1, MatType.CV_32FC3);
        for (var i = 0; i < points.Length; i++) mat.Set(i, 0, new Vec3f(points[i].X, points[i].Y, points[i].Z));
        return mat;
    }

    private static Mat MatOfPoint2f(Point2f[] points)
    {
        var mat = new Mat(points.Length, 1, MatType.CV_32FC2);
        for (var i = 0; i < points.Length; i++) mat.Set(i, 0, new Vec2f(points[i].X, points[i].Y));
        return mat;
    }

    private static void ValidateRigid(double[] t, string label)
    {
        if (Math.Abs(t[12]) > 1e-6 || Math.Abs(t[13]) > 1e-6 || Math.Abs(t[14]) > 1e-6 || Math.Abs(t[15] - 1) > 1e-6)
            throw new InvalidOperationException($"{label} must have homogeneous last row [0,0,0,1].");
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
        {
            var dot = 0d;
            for (var k = 0; k < 3; k++) dot += t[k * 4 + r] * t[k * 4 + c];
            if (Math.Abs(dot - (r == c ? 1 : 0)) > 1e-3)
                throw new InvalidOperationException($"{label} rotation must be orthonormal.");
        }
        var det = t[0] * (t[5] * t[10] - t[6] * t[9]) - t[1] * (t[4] * t[10] - t[6] * t[8]) + t[2] * (t[4] * t[9] - t[5] * t[8]);
        if (Math.Abs(det - 1) > 1e-3)
            throw new InvalidOperationException($"{label} rotation determinant must be +1; measured {det:0.####}.");
    }

    private static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
    private static double[] Inverse(double[] t)
    {
        var result = Identity();
        for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) result[r * 4 + c] = t[c * 4 + r];
        for (var r = 0; r < 3; r++) result[r * 4 + 3] = -(result[r * 4] * t[3] + result[r * 4 + 1] * t[7] + result[r * 4 + 2] * t[11]);
        return result;
    }
    private static double[] Multiply(double[] a, double[] b)
    {
        var result = Identity();
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++) result[r * 4 + c] = a[r * 4] * b[c] + a[r * 4 + 1] * b[4 + c] + a[r * 4 + 2] * b[8 + c];
            result[r * 4 + 3] = a[r * 4] * b[3] + a[r * 4 + 1] * b[7] + a[r * 4 + 2] * b[11] + a[r * 4 + 3];
        }
        return result;
    }
    private static double RotationAngle(double[] t) => Math.Acos(Math.Clamp((t[0] + t[5] + t[10] - 1) / 2, -1, 1));
    private static double TranslationDistance(double[] a, double[] b)
    {
        var x = a[3] - b[3]; var y = a[7] - b[7]; var z = a[11] - b[11];
        return Math.Sqrt(x * x + y * y + z * z);
    }
    private static double RotationDistanceDeg(double[] a, double[] b)
    {
        var relative = Multiply(InverseRotation(a), b);
        return RotationAngle(relative) * 180 / Math.PI;
    }
    private static double[] InverseRotation(double[] t)
    {
        var result = Identity();
        for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) result[r * 4 + c] = t[c * 4 + r];
        return result;
    }
    private static double[] MeanRigid(IReadOnlyList<double[]> poses)
    {
        var mean = Identity();
        for (var r = 0; r < 3; r++) mean[r * 4 + 3] = poses.Average(p => p[r * 4 + 3]);
        var reference = ToQuaternion(poses[0]);
        var sum = new double[4];
        foreach (var pose in poses)
        {
            var q = ToQuaternion(pose);
            if (Dot4(q, reference) < 0) for (var i = 0; i < 4; i++) q[i] = -q[i];
            for (var i = 0; i < 4; i++) sum[i] += q[i];
        }
        var norm = Math.Sqrt(sum.Sum(x => x * x));
        if (norm < Epsilon) return (double[])poses[0].Clone();
        for (var i = 0; i < 4; i++) sum[i] /= norm;
        var w = sum[0]; var x = sum[1]; var y = sum[2]; var z = sum[3];
        mean[0] = 1 - 2 * (y * y + z * z); mean[1] = 2 * (x * y - z * w); mean[2] = 2 * (x * z + y * w);
        mean[4] = 2 * (x * y + z * w); mean[5] = 1 - 2 * (x * x + z * z); mean[6] = 2 * (y * z - x * w);
        mean[8] = 2 * (x * z - y * w); mean[9] = 2 * (y * z + x * w); mean[10] = 1 - 2 * (x * x + y * y);
        return mean;
    }
    private static double[] ToQuaternion(double[] m)
    {
        var trace = m[0] + m[5] + m[10];
        double w, x, y, z;
        if (trace > 0)
        {
            var s = Math.Sqrt(trace + 1) * 2; w = 0.25 * s; x = (m[9] - m[6]) / s; y = (m[2] - m[8]) / s; z = (m[4] - m[1]) / s;
        }
        else if (m[0] > m[5] && m[0] > m[10])
        {
            var s = Math.Sqrt(1 + m[0] - m[5] - m[10]) * 2; w = (m[9] - m[6]) / s; x = 0.25 * s; y = (m[1] + m[4]) / s; z = (m[2] + m[8]) / s;
        }
        else if (m[5] > m[10])
        {
            var s = Math.Sqrt(1 + m[5] - m[0] - m[10]) * 2; w = (m[2] - m[8]) / s; x = (m[1] + m[4]) / s; y = 0.25 * s; z = (m[6] + m[9]) / s;
        }
        else
        {
            var s = Math.Sqrt(1 + m[10] - m[0] - m[5]) * 2; w = (m[4] - m[1]) / s; x = (m[2] + m[8]) / s; y = (m[6] + m[9]) / s; z = 0.25 * s;
        }
        var norm = Math.Sqrt(w * w + x * x + y * y + z * z);
        return [w / norm, x / norm, y / norm, z / norm];
    }
    private static double Dot4(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3];

    private static HashSet<int> ParseIndexSet(string text, int count, string name)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed is "[]") return [];
        int[] values;
        if (trimmed.StartsWith('['))
        {
            try { values = JsonSerializer.Deserialize<int[]>(trimmed, JsonOpts) ?? []; }
            catch (JsonException ex)
            { throw new InvalidOperationException($"{name} must be a JSON integer array or comma-separated indices.", ex); }
        }
        else
        {
            var parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            values = new int[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
                    throw new InvalidOperationException($"{name} contains '{parts[i]}', which is not an integer index.");
            }
        }
        var set = new HashSet<int>();
        foreach (var index in values)
        {
            if (index < 0 || index >= count)
                throw new InvalidOperationException($"{name} index {index} is outside 0..{count - 1}.");
            if (!set.Add(index))
                throw new InvalidOperationException($"{name} lists index {index} more than once.");
        }
        return set;
    }

    private static ResidualStats BuildResiduals(IReadOnlyList<Observation> subset, double[] mean, double rotationWeight)
    {
        var translationErrors = new double[subset.Count];
        var rotationErrors = new double[subset.Count];
        for (var i = 0; i < subset.Count; i++)
        {
            translationErrors[i] = TranslationDistance(subset[i].Relative, mean);
            rotationErrors[i] = RotationDistanceDeg(subset[i].Relative, mean);
        }
        var samples = subset.Select((item, local) => new
        {
            index = item.Index,
            translationError = translationErrors[local],
            rotationErrorDeg = rotationErrors[local],
            translation = new { x = item.Relative[3], y = item.Relative[7], z = item.Relative[11] }
        }).ToArray();
        int ArgMax(double[] values)
        {
            var best = 0;
            for (var i = 1; i < values.Length; i++)
                if (values[i] > values[best]) best = i;
            return best;
        }
        var worstTranslation = ArgMax(translationErrors);
        var worstRotation = ArgMax(rotationErrors);
        double Score(int index) => Math.Sqrt(
            translationErrors[index] * translationErrors[index]
            + Math.Pow(rotationErrors[index] * Math.PI / 180 * rotationWeight, 2));
        var worst = 0;
        for (var i = 1; i < subset.Count; i++)
            if (Score(i) > Score(worst)) worst = i;
        return new ResidualStats(
            samples,
            Math.Sqrt(translationErrors.Average(value => value * value)),
            Math.Sqrt(rotationErrors.Average(value => value * value)),
            translationErrors.Max(),
            rotationErrors.Max(),
            subset[worst].Index,
            subset[worstTranslation].Index,
            subset[worstRotation].Index);
    }

    private static double BaselineOf(double[] pose)
        => Math.Sqrt(pose[3] * pose[3] + pose[7] * pose[7] + pose[11] * pose[11]);

    private static object BoardPose(double[] pose) => new
    {
        x = pose[3],
        y = pose[7],
        z = pose[11],
        distance = BaselineOf(pose),
        rotationDeg = RotationAngle(pose) * 180 / Math.PI
    };

    private static object DescribeAxes(double[] pose)
    {
        var tx = pose[3];
        var ty = pose[7];
        var tz = pose[11];
        var baseline = Math.Sqrt(tx * tx + ty * ty + tz * tz);
        var defined = baseline > 1e-9;
        var (rx, ry, rz, degrees) = RotationAxis(pose);
        return new
        {
            baseline,
            translation = new { x = tx, y = ty, z = tz },
            axis = new { x = defined ? tx / baseline : 0, y = defined ? ty / baseline : 0, z = defined ? tz / baseline : 0 },
            axisDefined = defined,
            rotationAxis = new { x = rx, y = ry, z = rz },
            rotationDeg = degrees
        };
    }

    private static (double X, double Y, double Z, double Degrees) RotationAxis(double[] pose)
    {
        var degrees = RotationAngle(pose) * 180 / Math.PI;
        var rx = pose[9] - pose[6];
        var ry = pose[2] - pose[8];
        var rz = pose[4] - pose[1];
        var norm = Math.Sqrt(rx * rx + ry * ry + rz * rz);
        if (degrees < 1e-8 || norm < 1e-12) return (0, 0, 0, 0);
        return (rx / norm, ry / norm, rz / norm, degrees);
    }

    private static object BuildAxisBaseline(double[] mean, string unit, string sourceFrame, string targetFrame) => new
    {
        unit,
        sourceFrame,
        targetFrame,
        aToB = DescribeAxes(mean),
        bToA = DescribeAxes(Inverse(mean))
    };

    private static double? FiniteOptional(double? value, string name)
    {
        if (value is null) return null;
        if (!double.IsFinite(value.Value))
            throw new InvalidOperationException($"{name} must be finite.");
        return value;
    }

    private static PairRow[] BuildPairDiagnostics(
        IReadOnlyList<DualCameraPair> pairs,
        IReadOnlyList<Observation> observations,
        double[] mean,
        FitResult fit,
        HashSet<int> heldOut,
        HashSet<int> excluded,
        double maxSyncTimeDelta,
        int maxFrameDelta)
    {
        var fitIds = fit.InlierIndices.Concat(fit.OutlierIndices).Distinct().ToArray();
        var fitTranslation = fitIds.Select(index => TranslationDistance(observations[index].Relative, mean)).ToArray();
        var fitRotation = fitIds.Select(index => RotationDistanceDeg(observations[index].Relative, mean)).ToArray();
        var translationThreshold = Math.Max(3 * Median(fitTranslation), 1e-6);
        var rotationThreshold = Math.Max(3 * Median(fitRotation), 0.01);
        var outliers = fit.OutlierIndices.ToHashSet();
        var inverse = Inverse(mean);
        var rows = new PairRow[pairs.Count];
        for (var i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i] ?? throw new InvalidOperationException($"Pair {i} is null.");
            var observation = observations[i];
            var timestampA = FiniteOptional(pair.TimestampA, $"pairs[{i}].timestampA");
            var timestampB = FiniteOptional(pair.TimestampB, $"pairs[{i}].timestampB");
            double? timeDelta = timestampA is { } left && timestampB is { } right ? Math.Abs(left - right) : null;
            long? frameDelta = pair.FrameA is { } frameA && pair.FrameB is { } frameB
                ? (frameA > frameB ? frameA - frameB : frameB - frameA)
                : null;
            var translationError = TranslationDistance(observation.Relative, mean);
            var rotationErrorDeg = RotationDistanceDeg(observation.Relative, mean);
            var predictedA = Multiply(inverse, observation.PoseB);
            var reasons = new List<string>();
            if (timeDelta is { } delta && maxSyncTimeDelta > 0 && delta > maxSyncTimeDelta) reasons.Add("timeDelta");
            if (frameDelta is { } frames && frames > maxFrameDelta) reasons.Add("frameDelta");
            if (outliers.Contains(i) || translationError > translationThreshold || rotationErrorDeg > rotationThreshold)
                reasons.Add("poseOutlier");
            var role = heldOut.Contains(i) ? "heldOut"
                : excluded.Contains(i) ? "excluded"
                : outliers.Contains(i) ? "outlier"
                : "fit";
            var suspected = reasons.Count > 0;
            rows[i] = new PairRow(new
            {
                index = i,
                frameA = pair.FrameA,
                frameB = pair.FrameB,
                frameDelta,
                timestampA,
                timestampB,
                timeDelta,
                boardPoseA = BoardPose(observation.PoseA),
                boardPoseB = BoardPose(observation.PoseB),
                pairBaseline = BaselineOf(observation.Relative),
                translationError,
                rotationErrorDeg,
                boardDisagreementTranslation = TranslationDistance(predictedA, observation.PoseA),
                boardDisagreementRotationDeg = RotationDistanceDeg(predictedA, observation.PoseA),
                role,
                suspectedMismatch = suspected,
                mismatchReasons = reasons
            }, suspected);
        }
        return rows;
    }

    private static object BuildExclusionComparison(
        HashSet<int> excluded,
        FitResult? before,
        string? beforeError,
        FitResult after,
        IReadOnlyList<Observation> observations,
        IReadOnlyList<int> beforeIndices,
        IReadOnlyList<int> afterIndices)
    {
        if (excluded.Count == 0)
        {
            return new
            {
                applied = false,
                excludedPairIndices = Array.Empty<int>(),
                before = (object?)null,
                beforeError = (string?)null,
                after = (object?)null,
                baselineDelta = (double?)null,
                translationRmsDelta = (double?)null,
                rotationRmsDelta = (double?)null,
                rawBaselineBefore = (double?)null,
                rawBaselineAfter = (double?)null,
                rawBaselineDelta = (double?)null
            };
        }

        object Side(FitResult result, IReadOnlyList<int> indices) => new
        {
            baseline = BaselineOf(result.Mean),
            translationRms = result.Residuals.TranslationRms,
            rotationRmsDeg = result.Residuals.RotationRmsDeg,
            pairCount = indices.Count,
            inlierCount = result.InlierIndices.Length,
            removedPairCount = result.OutlierIndices.Length,
            rawBaseline = RawBaseline(observations, indices)
        };
        var afterSide = Side(after, afterIndices);
        var beforeSide = before is null ? null : Side(before, beforeIndices);
        var rawBefore = RawBaseline(observations, beforeIndices);
        var rawAfter = RawBaseline(observations, afterIndices);
        return new
        {
            applied = true,
            excludedPairIndices = excluded.OrderBy(index => index).ToArray(),
            before = beforeSide,
            beforeError,
            after = afterSide,
            baselineDelta = before is null ? (double?)null : BaselineOf(after.Mean) - BaselineOf(before.Mean),
            translationRmsDelta = before is null ? (double?)null : after.Residuals.TranslationRms - before.Residuals.TranslationRms,
            rotationRmsDelta = before is null ? (double?)null : after.Residuals.RotationRmsDeg - before.Residuals.RotationRmsDeg,
            rawBaselineBefore = rawBefore,
            rawBaselineAfter = rawAfter,
            rawBaselineDelta = rawAfter - rawBefore
        };
    }

    private static double RawBaseline(IReadOnlyList<Observation> observations, IReadOnlyList<int> indices)
        => BaselineOf(MeanRigid(indices.Select(index => observations[index].Relative).ToArray()));

    private static SupportReport BuildSupportReport(
        IReadOnlyList<Observation> observations,
        IReadOnlyList<int> fitIndices,
        IReadOnlyList<int> influenceIndices,
        double[] publishedMean,
        double minSupportRatio,
        CancellationToken ct)
    {
        var relatives = fitIndices.Select(index => observations[index].Relative).ToArray();
        var count = relatives.Length;
        var nearestTranslation = new double[count];
        var nearestRotation = new double[count];
        Array.Fill(nearestTranslation, double.PositiveInfinity);
        Array.Fill(nearestRotation, double.PositiveInfinity);
        var parent = Enumerable.Range(0, count).ToArray();
        int Find(int index)
        {
            while (parent[index] != index)
            {
                parent[index] = parent[parent[index]];
                index = parent[index];
            }
            return index;
        }
        void Union(int left, int right)
        {
            left = Find(left);
            right = Find(right);
            if (left != right) parent[right] = left;
        }
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (var j = i + 1; j < count; j++)
            {
                var translation = TranslationDistance(relatives[i], relatives[j]);
                var rotation = RotationDistanceDeg(relatives[i], relatives[j]);
                if (translation < nearestTranslation[i]) { nearestTranslation[i] = translation; nearestRotation[i] = rotation; }
                if (translation < nearestTranslation[j]) { nearestTranslation[j] = translation; nearestRotation[j] = rotation; }
            }
        }
        var translationThreshold = Math.Max(3 * Median(nearestTranslation.Select(value => double.IsFinite(value) ? value : 0).ToArray()), 1e-3);
        var rotationThreshold = Math.Max(3 * Median(nearestRotation.Select(value => double.IsFinite(value) ? value : 0).ToArray()), 0.05);
        for (var i = 0; i < count; i++)
        for (var j = i + 1; j < count; j++)
        {
            if (TranslationDistance(relatives[i], relatives[j]) <= translationThreshold
                && RotationDistanceDeg(relatives[i], relatives[j]) <= rotationThreshold)
                Union(i, j);
        }
        var groups = Enumerable.Range(0, count)
            .GroupBy(Find)
            .Select(group => group.OrderBy(index => index).ToArray())
            .OrderByDescending(group => group.Length)
            .ThenBy(group => group[0])
            .ToArray();
        var publishedBaseline = BaselineOf(publishedMean);
        var clusters = groups.Select((group, ordinal) =>
        {
            var members = group.Select(index => relatives[index]).ToArray();
            var clusterMean = MeanRigid(members);
            var translation = members.Select(pose => TranslationDistance(pose, clusterMean)).ToArray();
            var rotation = members.Select(pose => RotationDistanceDeg(pose, clusterMean)).ToArray();
            var baseline = BaselineOf(clusterMean);
            return new
            {
                majority = ordinal == 0,
                minoritySolution = ordinal > 0 && group.Length >= 3,
                pairCount = group.Length,
                pairIndices = group.Select(index => fitIndices[index]).OrderBy(index => index).ToArray(),
                baseline,
                internalTranslationRms = Math.Sqrt(translation.Average(value => value * value)),
                internalRotationRmsDeg = Math.Sqrt(rotation.Average(value => value * value)),
                baselineDeltaFromPublished = baseline - publishedBaseline
            };
        }).ToArray();
        var supporting = clusters[0].pairIndices;
        var ratio = (double)supporting.Length / count;
        var influenceRelatives = influenceIndices.Select(index => observations[index].Relative).ToArray();
        var rawMean = MeanRigid(influenceRelatives);
        var rawBaseline = BaselineOf(rawMean);
        var rawTranslation = influenceRelatives.Select(pose => TranslationDistance(pose, rawMean)).ToArray();
        var rawRotation = influenceRelatives.Select(pose => RotationDistanceDeg(pose, rawMean)).ToArray();
        var rawTranslationRms = Math.Sqrt(rawTranslation.Average(value => value * value));
        var rawRotationRms = Math.Sqrt(rawRotation.Average(value => value * value));
        var influences = new List<(int Index, double Baseline, double BaselineDelta, double TranslationRms, double TranslationRmsDelta, double RotationRms, double RotationRmsDelta)>();
        if (influenceRelatives.Length >= 4)
        {
            for (var i = 0; i < influenceRelatives.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var kept = influenceRelatives.Where((_, index) => index != i).ToArray();
                var mean = MeanRigid(kept);
                var translation = kept.Select(pose => TranslationDistance(pose, mean)).ToArray();
                var rotation = kept.Select(pose => RotationDistanceDeg(pose, mean)).ToArray();
                var baseline = BaselineOf(mean);
                var translationRms = Math.Sqrt(translation.Average(value => value * value));
                var rotationRms = Math.Sqrt(rotation.Average(value => value * value));
                influences.Add((influenceIndices[i], baseline, baseline - rawBaseline, translationRms, translationRms - rawTranslationRms, rotationRms, rotationRms - rawRotationRms));
            }
            influences.Sort((left, right) => Math.Abs(right.BaselineDelta).CompareTo(Math.Abs(left.BaselineDelta)));
        }
        var influencePayload = influences.Select(item => new
        {
            index = item.Index,
            baseline = item.Baseline,
            baselineDelta = item.BaselineDelta,
            translationRms = item.TranslationRms,
            translationRmsDelta = item.TranslationRmsDelta,
            rotationRmsDeg = item.RotationRms,
            rotationRmsDelta = item.RotationRmsDelta
        }).ToArray();
        var payload = new
        {
            basis = "relative-pose-average",
            fitPairCount = count,
            supportingPairIndices = supporting,
            supportingPairCount = supporting.Length,
            supportRatio = ratio,
            minSupportRatio,
            minoritySupported = ratio < minSupportRatio,
            ambiguousSupport = groups.Count(group => group.Length >= 3) >= 2,
            publishedBaseline,
            majorityBaseline = clusters[0].baseline,
            translationThreshold,
            rotationThresholdDeg = rotationThreshold,
            influenceNote = influenceRelatives.Length >= 4 ? null : "At least 4 candidate pairs are required to compare removing one pair.",
            clusters,
            influences = influencePayload
        };
        return new SupportReport(payload, ratio < minSupportRatio, supporting.Length, ratio, supporting);
    }

    private static HeldOutReport BuildHeldOutReport(
        DualCameraRequest request,
        IReadOnlyList<DualCameraPair> pairs,
        IReadOnlyList<Observation> observations,
        HashSet<int> heldOut,
        int trainPairCount,
        double[] mean,
        string inputMode,
        CancellationToken ct)
    {
        var indices = heldOut.OrderBy(index => index).ToArray();
        if (indices.Length == 0)
        {
            return new HeldOutReport(new
            {
                heldOutPairIndices = indices,
                heldOutPairCount = 0,
                trainPairCount,
                reprojectionAvailable = false,
                reprojectionRms = (double?)null,
                reprojectionRmsA = (double?)null,
                reprojectionRmsB = (double?)null,
                scaleDeviation = (double?)null,
                scaleDeviationMax = (double?)null,
                scaleBasis = "none",
                pairs = Array.Empty<object>()
            }, null, null, null, null);
        }

        double[]? cameraA = null;
        double[]? cameraB = null;
        double[]? distA = null;
        double[]? distB = null;
        var pointsMode = inputMode == "points";
        if (pointsMode)
        {
            cameraA = RequireCameraMatrix(request.CameraMatrixA, "cameraMatrixA");
            cameraB = RequireCameraMatrix(request.CameraMatrixB, "cameraMatrixB");
            distA = RequireDistCoeffs(request.DistCoeffsA, "distCoeffsA");
            distB = RequireDistCoeffs(request.DistCoeffsB, "distCoeffsB");
        }
        var fittedBaseline = BaselineOf(mean);
        var inverse = Inverse(mean);
        var pairPayloads = new List<object>();
        var dualViews = new List<double>();
        var rmsA = new List<double>();
        var rmsB = new List<double>();
        var scales = new List<double>();
        var triangulatedCount = 0;
        int? worstReprojectionIndex = null;
        double worstReprojection = double.NegativeInfinity;
        int? worstScaleIndex = null;
        double worstScale = double.NegativeInfinity;
        foreach (var index in indices)
        {
            ct.ThrowIfCancellationRequested();
            var observation = observations[index];
            var pairBaseline = BaselineOf(observation.Relative);
            double? baselineScale = fittedBaseline > 1e-9 ? Math.Abs(pairBaseline - fittedBaseline) / fittedBaseline : null;
            double? reprojectionA = null;
            double? reprojectionB = null;
            double? dualView = null;
            double? triangulated = null;
            string? triangulationError = null;
            if (pointsMode)
            {
                var pair = pairs[index] ?? throw new InvalidOperationException($"Pair {index} is null.");
                var objects = RequireObjectPoints(pair.ObjectPoints, index);
                var imageA = RequireImagePoints(pair.ImagePointsA, objects.Length, index, "A");
                var imageB = RequireImagePoints(pair.ImagePointsB, objects.Length, index, "B");
                reprojectionB = ProjectRms(objects, imageB, Multiply(mean, observation.PoseA), cameraB!, distB!);
                reprojectionA = ProjectRms(objects, imageA, Multiply(inverse, observation.PoseB), cameraA!, distA!);
                dualView = Math.Sqrt((reprojectionA.Value * reprojectionA.Value + reprojectionB.Value * reprojectionB.Value) / 2);
                dualViews.Add(dualView.Value);
                rmsA.Add(reprojectionA.Value);
                rmsB.Add(reprojectionB.Value);
                if (dualView > worstReprojection) { worstReprojection = dualView.Value; worstReprojectionIndex = index; }
                try { triangulated = TriangulatedScaleDeviation(objects, imageA, imageB, mean, cameraA!, distA!, cameraB!, distB!); }
                catch (Exception ex) when (ex is not OperationCanceledException) { triangulationError = ex.Message; }
            }
            var scale = triangulated ?? baselineScale;
            var basis = triangulated is not null ? "triangulated" : baselineScale is not null ? "baseline" : "none";
            if (triangulated is not null) triangulatedCount++;
            if (scale is { } finiteScale)
            {
                scales.Add(finiteScale);
                if (finiteScale > worstScale) { worstScale = finiteScale; worstScaleIndex = index; }
            }
            pairPayloads.Add(new
            {
                index,
                reprojectionAvailable = pointsMode,
                reprojectionRmsA = reprojectionA,
                reprojectionRmsB = reprojectionB,
                dualViewRms = dualView,
                triangulatedScaleDeviation = triangulated,
                baselineScaleDeviation = baselineScale,
                scaleDeviation = scale,
                scaleBasis = basis,
                triangulationError,
                pairBaseline,
                translationError = TranslationDistance(observation.Relative, mean),
                rotationErrorDeg = RotationDistanceDeg(observation.Relative, mean)
            });
        }
        double? Rms(List<double> values) => values.Count == 0 ? null : Math.Sqrt(values.Average(value => value * value));
        var scaleBasis = triangulatedCount == indices.Length ? "triangulated"
            : triangulatedCount > 0 ? "mixed"
            : scales.Count > 0 ? "baseline" : "none";
        return new HeldOutReport(new
        {
            heldOutPairIndices = indices,
            heldOutPairCount = indices.Length,
            trainPairCount,
            reprojectionAvailable = pointsMode,
            reprojectionRms = Rms(dualViews),
            reprojectionRmsA = Rms(rmsA),
            reprojectionRmsB = Rms(rmsB),
            scaleDeviation = Rms(scales),
            scaleDeviationMax = scales.Count == 0 ? (double?)null : scales.Max(),
            scaleBasis,
            pairs = pairPayloads
        }, Rms(dualViews), Rms(scales), worstReprojectionIndex, worstScaleIndex);
    }

    private static double ProjectRms(Point3f[] objects, Point2f[] observed, double[] pose, double[] camera, double[] distortion)
    {
        var rvec = RodriguesOf(pose);
        var tvec = new[] { pose[3], pose[7], pose[11] };
        var matrix = new double[3, 3];
        for (var row = 0; row < 3; row++)
        for (var col = 0; col < 3; col++)
            matrix[row, col] = camera[row * 3 + col];
        Cv2.ProjectPoints(objects, rvec, tvec, matrix, distortion, out Point2f[] projected, out _, 0);
        double sum = 0;
        for (var i = 0; i < observed.Length; i++)
        {
            var dx = projected[i].X - observed[i].X;
            var dy = projected[i].Y - observed[i].Y;
            sum += dx * dx + dy * dy;
        }
        return Math.Sqrt(sum / observed.Length);
    }

    private static double[] RodriguesOf(double[] pose)
    {
        using var rotation = new Mat(3, 3, MatType.CV_64FC1);
        for (var row = 0; row < 3; row++)
        for (var col = 0; col < 3; col++)
            rotation.Set(row, col, pose[row * 4 + col]);
        using var rvec = new Mat();
        Cv2.Rodrigues(rotation, rvec);
        return rvec.Rows == 3
            ? [rvec.At<double>(0, 0), rvec.At<double>(1, 0), rvec.At<double>(2, 0)]
            : [rvec.At<double>(0, 0), rvec.At<double>(0, 1), rvec.At<double>(0, 2)];
    }

    private static double TriangulatedScaleDeviation(
        Point3f[] objects,
        Point2f[] imageA,
        Point2f[] imageB,
        double[] aToB,
        double[] cameraA,
        double[] distA,
        double[] cameraB,
        double[] distB)
    {
        var normalizedA = Normalize(imageA, cameraA, distA);
        var normalizedB = Normalize(imageB, cameraB, distB);
        using var pointsA = new Mat(2, objects.Length, MatType.CV_64FC1);
        using var pointsB = new Mat(2, objects.Length, MatType.CV_64FC1);
        for (var i = 0; i < objects.Length; i++)
        {
            pointsA.Set(0, i, normalizedA[i].X);
            pointsA.Set(1, i, normalizedA[i].Y);
            pointsB.Set(0, i, normalizedB[i].X);
            pointsB.Set(1, i, normalizedB[i].Y);
        }
        using var projectionA = new Mat(3, 4, MatType.CV_64FC1, Scalar.All(0));
        projectionA.Set(0, 0, 1.0);
        projectionA.Set(1, 1, 1.0);
        projectionA.Set(2, 2, 1.0);
        using var projectionB = new Mat(3, 4, MatType.CV_64FC1);
        for (var row = 0; row < 3; row++)
        {
            for (var col = 0; col < 3; col++) projectionB.Set(row, col, aToB[row * 4 + col]);
            projectionB.Set(row, 3, aToB[row * 4 + 3]);
        }
        using var points4d = new Mat();
        Cv2.TriangulatePoints(projectionA, projectionB, pointsA, pointsB, points4d);
        var reconstructed = new Point3d[objects.Length];
        var rowsAreHomogeneous = points4d.Rows == 4;
        for (var i = 0; i < objects.Length; i++)
        {
            double x, y, z, w;
            if (rowsAreHomogeneous)
            {
                x = points4d.At<double>(0, i);
                y = points4d.At<double>(1, i);
                z = points4d.At<double>(2, i);
                w = points4d.At<double>(3, i);
            }
            else
            {
                x = points4d.At<double>(i, 0);
                y = points4d.At<double>(i, 1);
                z = points4d.At<double>(i, 2);
                w = points4d.At<double>(i, 3);
            }
            if (Math.Abs(w) < 1e-12) throw new InvalidOperationException("Triangulation returned a point at infinity.");
            reconstructed[i] = new Point3d(x / w, y / w, z / w);
        }
        var step = Math.Max(1, objects.Length / 12);
        var selected = new List<int>();
        for (var i = 0; i < objects.Length && selected.Count < 12; i += step) selected.Add(i);
        if (selected[^1] != objects.Length - 1) selected.Add(objects.Length - 1);
        double sum = 0;
        var samples = 0;
        for (var i = 0; i < selected.Count; i++)
        for (var j = i + 1; j < selected.Count; j++)
        {
            var left = selected[i];
            var right = selected[j];
            var objectDistance = Distance(objects[left], objects[right]);
            if (objectDistance < 1e-6) continue;
            var reconstructedDistance = Distance(reconstructed[left], reconstructed[right]);
            if (!double.IsFinite(reconstructedDistance)) continue;
            var relative = reconstructedDistance / objectDistance - 1;
            sum += relative * relative;
            samples++;
        }
        if (samples == 0) throw new InvalidOperationException("No finite point pairs were available for the scale check.");
        return Math.Sqrt(sum / samples);
    }

    private static Point2d[] Normalize(Point2f[] points, double[] camera, double[] distortion)
    {
        using var source = new Mat(points.Length, 1, MatType.CV_64FC2);
        for (var i = 0; i < points.Length; i++) source.Set(i, 0, new Vec2d(points[i].X, points[i].Y));
        using var destination = new Mat();
        using var cameraMat = MatFrom3x3(camera);
        using var distortionMat = MatFromDist(distortion);
        Cv2.UndistortPoints(source, destination, cameraMat, distortionMat);
        var normalized = new Point2d[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var point = destination.At<Vec2d>(i, 0);
            normalized[i] = new Point2d(point.Item0, point.Item1);
        }
        return normalized;
    }

    private static double Distance(Point3f left, Point3f right)
    {
        var x = left.X - right.X;
        var y = left.Y - right.Y;
        var z = left.Z - right.Z;
        return Math.Sqrt(x * x + y * y + z * z);
    }

    private static double Distance(Point3d left, Point3d right)
    {
        var x = left.X - right.X;
        var y = left.Y - right.Y;
        var z = left.Z - right.Z;
        return Math.Sqrt(x * x + y * y + z * z);
    }

    private readonly record struct Observation(int Index, double[] Relative, double[] PoseA, double[] PoseB);
    private sealed record ResidualStats(
        object Samples,
        double TranslationRms,
        double RotationRmsDeg,
        double MaxTranslationError,
        double MaxRotationErrorDeg,
        int WorstSampleIndex,
        int WorstTranslationIndex,
        int WorstRotationIndex);
    private sealed record FitResult(
        double[] Mean,
        string SolvePath,
        int[] OutlierIndices,
        int[] InlierIndices,
        object PoseDistribution,
        ResidualStats Residuals,
        double PoseOutlierRatio);
    private readonly record struct PairRow(object Payload, bool SuspectedMismatch);
    private sealed record HeldOutReport(object Payload, double? ReprojectionRms, double? ScaleDeviation, int? WorstReprojectionIndex, int? WorstScaleIndex);
    private sealed record SupportReport(object Payload, bool MinoritySupported, int SupportingPairCount, double SupportRatio, int[] SupportingPairIndices);

    private sealed record DualCameraRequest(
        List<DualCameraPair>? Pairs,
        double[]? CameraMatrixA = null,
        double[]? CameraMatrixB = null,
        double[]? DistCoeffsA = null,
        double[]? DistCoeffsB = null,
        int? ImageWidth = null,
        int? ImageHeight = null,
        string? IntrinsicsVersion = null,
        string? CameraModelA = null,
        string? CameraModelB = null);

    private sealed record DualCameraPair(
        double[]? TargetToCameraA = null,
        double[]? TargetToCameraB = null,
        List<List<double>>? ObjectPoints = null,
        List<List<double>>? ImagePointsA = null,
        List<List<double>>? ImagePointsB = null,
        double? TimestampA = null,
        double? TimestampB = null,
        long? FrameA = null,
        long? FrameB = null);
}
