using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// PnP 位姿（match.pose3d）：图像点 + 已知世界点 → 目标到相机的 SE(3)。
/// 这是 2D 检测与机器人抓取之间缺的那一环（ArUco 之外）。
/// </summary>
public sealed partial class PnpPoseNode : IVisionNodeExecutor
{
    public string Type => "match.pose3d";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var imagePoints = context.Require<IReadOnlyList<VisionPoint2D>>("imagePoints");
        foreach (var point in imagePoints)
        {
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidOperationException("match.pose3d imagePoints contains a non-finite coordinate.");
        }

        var objects = ParseObjectPoints(node.GetString("objectPointsJson", "[[0,0,0],[100,0,0],[100,60,0],[0,60,0]]"));
        if (objects.Length != imagePoints.Count)
            throw new InvalidOperationException(
                $"match.pose3d needs one object point per image point: object has {objects.Length}, image has {imagePoints.Count}. The correspondence order defines the pose.");
        if (objects.Length < 4)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                $"PnP needs at least 4 correspondences, got {objects.Length}", objects.Length, timer));
        }

        var calibration = ResolveCalibration(context, node);
        var camera = calibration.Camera;
        var distortion = calibration.Distortion;

        var solverName = (node.GetString("solver", "iterative") ?? "iterative").Trim().ToLowerInvariant();
        var ransacMethodName = (node.GetString("ransacMethod", "epnp") ?? "epnp").Trim().ToLowerInvariant();
        var solver = ParsePoseSolver(solverName, out var solverIsRansac);
        var ransacMethod = ParsePoseSolver(ransacMethodName, out var ransacMethodIsRansac);
        if (ransacMethodIsRansac)
            throw new InvalidOperationException("match.pose3d ransacMethod must be epnp, p3p, ap3p, iterative, sqpnp, ippe or ippe-square.");
        if (solverIsRansac) solver = ransacMethod;
        var useRansac = solverIsRansac || node.GetBool("useRansac", false);
        var ransacThresholdPx = node.GetDouble("ransacThresholdPx", 4);
        if (!double.IsFinite(ransacThresholdPx) || ransacThresholdPx is < 0.05 or > 1000)
            throw new InvalidOperationException("match.pose3d ransacThresholdPx must be within 0.05..1000.");
        var ransacMaxIterations = node.GetInt("ransacMaxIterations", 1000);
        if (ransacMaxIterations is < 10 or > 20000)
            throw new InvalidOperationException("match.pose3d ransacMaxIterations must be within 10..20000.");
        var ransacConfidence = node.GetDouble("ransacConfidence", 0.99);
        if (!double.IsFinite(ransacConfidence) || ransacConfidence is < 0.5 or > 0.9999)
            throw new InvalidOperationException("match.pose3d ransacConfidence must be within 0.5..0.9999.");
        var minInliers = node.GetInt("minInliers", 4);
        if (minInliers < 4)
            throw new InvalidOperationException("match.pose3d minInliers must be at least 4.");
        var minInlierRatio = node.GetDouble("minInlierRatio", 0.2);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1)
            throw new InvalidOperationException("match.pose3d minInlierRatio must be within 0..1 (0 disables the gate).");

        var useGuess = node.GetBool("useExtrinsicGuess", false);
        var guessRvec = ParseNumberGrid(node.GetString("guessRvecJson", "[0,0,0]"), "guessRvecJson");
        var guessTvec = ParseNumberGrid(node.GetString("guessTvecJson", "[0,0,1000]"), "guessTvecJson");
        if (guessRvec.Length != 3 || guessTvec.Length != 3)
            throw new InvalidOperationException("match.pose3d guessRvecJson / guessTvecJson must each contain 3 numbers.");

        var unit = CoordinateValidation.RequireUnit(
            node.GetString("unit", "mm"), "match.pose3d unit", "mm", "cm", "m", "um", "in");
        var objectFrame = CoordinateValidation.RequireFrame(node.GetString("objectFrame", "object"), "match.pose3d objectFrame");
        var cameraFrame = CoordinateValidation.RequireFrame(node.GetString("cameraFrame", "camera"), "match.pose3d cameraFrame");
        var robotBaseFrame = CoordinateValidation.RequireFrame(node.GetString("robotBaseFrame", "robot_base"), "match.pose3d robotBaseFrame");
        var toolFrameRaw = node.GetString("toolFrame", "").Trim();
        var toolFrame = toolFrameRaw.Length == 0 ? objectFrame : CoordinateValidation.RequireFrame(toolFrameRaw, "match.pose3d toolFrame");
        if (string.Equals(objectFrame, cameraFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("match.pose3d objectFrame and cameraFrame must be different coordinate frames.");
        var coordinateSystemConfirmed = node.GetBool("coordinateSystemConfirmed", false);
        if (!coordinateSystemConfirmed)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                "coordinate system/unit correspondence is not confirmed; object unit and object/camera frames must be commissioned before pose output",
                objects.Length, timer));
        }
        var allowUnverifiedPose = node.GetBool("allowUnverifiedPose", false);
        var maxRms = node.GetDouble("maxReprojectionRms", 2);
        if (!double.IsFinite(maxRms) || maxRms is < 0 or > 1000)
            throw new InvalidOperationException("match.pose3d maxReprojectionRms must be within 0..1000 (0 requires allowUnverifiedPose=true).");
        if (maxRms <= 0 && !allowUnverifiedPose)
            throw new InvalidOperationException("match.pose3d maxReprojectionRms=0 disables the correspondence gate; set a positive threshold or explicitly allow an unverified pose.");

        var holdoutCountParam = node.GetInt("holdoutCount", 0);
        if (holdoutCountParam is < 0 or > 10000)
            throw new InvalidOperationException("match.pose3d holdoutCount must be within 0..10000.");
        var holdoutFraction = node.GetDouble("holdoutFraction", 0);
        if (!double.IsFinite(holdoutFraction) || holdoutFraction is < 0 or > 0.9)
            throw new InvalidOperationException("match.pose3d holdoutFraction must be within 0..0.9.");
        var maxHoldoutRms = node.GetDouble("maxHoldoutRms", 0);
        if (!double.IsFinite(maxHoldoutRms) || maxHoldoutRms is < 0 or > 1000)
            throw new InvalidOperationException("match.pose3d maxHoldoutRms must be within 0..1000 (0 reuses maxReprojectionRms).");
        var requireNonCoplanar = node.GetBool("requireNonCoplanar", false);
        var rejectAmbiguousPlanar = node.GetBool("rejectAmbiguousPlanar", false);
        var qualityGate = maxRms <= 0 ? "disabled" : "enforced";

        var totalCount = objects.Length;
        var holdoutCount = holdoutCountParam > 0
            ? holdoutCountParam
            : holdoutFraction > 0 ? (int)Math.Ceiling(totalCount * holdoutFraction) : 0;
        if (holdoutCount > 0 && totalCount - holdoutCount < 4)
            throw new InvalidOperationException(
                $"match.pose3d holdout leaves fewer than 4 training correspondences (total={totalCount}, holdout={holdoutCount}).");
        var trainingCount = totalCount - holdoutCount;
        var trainingObjects = trainingCount == totalCount ? objects : objects.Take(trainingCount).ToArray();
        var trainingImages = trainingCount == totalCount ? imagePoints : imagePoints.Take(trainingCount).ToArray();

        ValidateDistribution(objects, imagePoints);
        if (holdoutCount > 0) ValidateDistribution(trainingObjects, trainingImages);

        var planarity = ComputePlanarity(objects);
        var baseMetrics = BasePoseMetrics(totalCount, trainingCount, calibration, objectFrame, cameraFrame, robotBaseFrame, toolFrame,
            solverName, useRansac, ransacMethodName, planarity, maxRms, maxHoldoutRms, minInliers, minInlierRatio,
            coordinateSystemConfirmed, allowUnverifiedPose, requireNonCoplanar, rejectAmbiguousPlanar, qualityGate);
        if (requireNonCoplanar && planarity.Planar)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                "object points are coplanar (planar point set); requireNonCoplanar=true demands a non-coplanar 3D distribution",
                timer, baseMetrics));
        }

        var effectiveSolver = solver;
        if (effectiveSolver == SolvePnPMethod.Iterative && trainingObjects.Length < 6)
        {
            if (holdoutCount > 0)
            {
                effectiveSolver = SolvePnPMethod.EPNP;
            }
            else
            {
                // ITERATIVE 内部先用 DLT 求初值，少于 6 点会抛出难懂的断言；提前给出可操作的提示。
                throw new InvalidOperationException(
                    $"match.pose3d iterative solver needs at least 6 points (got {trainingObjects.Length}) because OpenCV seeds it with DLT; use solver=ippe for a planar target or solver=ap3p for exactly 4.");
            }
        }

        var solution = MatchingGeometryAlgorithms.Pose(trainingObjects, trainingImages, camera, distortion,
            effectiveSolver, useGuess, guessRvec, guessTvec, useRansac, ransacMethod, ransacMaxIterations, ransacThresholdPx, ransacConfidence);
        if (solution is null)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail("PnP solver did not converge (degenerate or collinear object points)", timer, baseMetrics));
        }
        var (matrix, rvecValues, rx, ry, rz, _, _, _, _, _, _, _, _, _, _, _) = solution;
        var x = matrix[3];
        var y = matrix[7];
        var z = matrix[11];
        var tvecValues = new[] { x, y, z };
        var allProjected = MatchingGeometryAlgorithms.ProjectPoints(objects, camera, distortion, rvecValues, tvecValues);
        var residuals = new double[totalCount];
        var residualDx = new double[totalCount];
        var residualDy = new double[totalCount];
        for (var index = 0; index < totalCount; index++)
        {
            residualDx[index] = allProjected[index].X - imagePoints[index].X;
            residualDy[index] = allProjected[index].Y - imagePoints[index].Y;
            residuals[index] = Math.Sqrt(residualDx[index] * residualDx[index] + residualDy[index] * residualDy[index]);
        }
        var inlierMask = new byte[totalCount];
        if (useRansac)
        {
            for (var index = 0; index < totalCount; index++)
                inlierMask[index] = residuals[index] <= ransacThresholdPx + 1e-6 ? (byte)1 : (byte)0;
        }
        else
        {
            Array.Fill(inlierMask, (byte)1);
        }
        var inlierCount = inlierMask.Count(value => value != 0);
        var inlierRatio = totalCount > 0 ? (double)inlierCount / totalCount : 0;
        var inlierSumSquares = 0d;
        var inlierMax = 0d;
        for (var index = 0; index < totalCount; index++)
        {
            if (inlierMask[index] == 0) continue;
            inlierSumSquares += residuals[index] * residuals[index];
            if (residuals[index] > inlierMax) inlierMax = residuals[index];
        }
        var inlierRms = inlierCount > 0 ? Math.Sqrt(inlierSumSquares / inlierCount) : 0;
        var allRms = Math.Sqrt(residuals.Sum(error => error * error) / totalCount);
        var allMax = residuals.Length > 0 ? residuals.Max() : 0;
        var qualityRms = useRansac ? inlierRms : allRms;
        var qualityMax = useRansac ? inlierMax : allMax;
        var outlierIndices = useRansac
            ? Enumerable.Range(0, totalCount).Where(index => inlierMask[index] == 0).ToArray()
            : maxRms <= 0 ? Array.Empty<int>() : residuals.Select((error, index) => (error, index))
                .Where(item => item.error > maxRms + 1e-9).Select(item => item.index).ToArray();

        var holdoutErrors = holdoutCount > 0 ? residuals.Skip(trainingCount).ToArray() : Array.Empty<double>();
        var holdoutRms = holdoutErrors.Length > 0 ? Math.Sqrt(holdoutErrors.Sum(error => error * error) / holdoutErrors.Length) : 0;
        var holdoutMax = holdoutErrors.Length > 0 ? holdoutErrors.Max() : 0;
        var holdoutThreshold = maxHoldoutRms > 0 ? maxHoldoutRms : maxRms;
        var holdoutGateEnabled = holdoutCount > 0 && holdoutThreshold > 0;
        var holdoutPassed = !holdoutGateEnabled || holdoutRms <= holdoutThreshold + 1e-9;

        var depths = new double[totalCount];
        for (var index = 0; index < totalCount; index++)
        {
            depths[index] = matrix[8] * objects[index].X + matrix[9] * objects[index].Y + matrix[10] * objects[index].Z + matrix[11];
        }
        var positiveDepthCount = depths.Count(depth => depth > 0);
        var positiveDepthRatio = totalCount > 0 ? (double)positiveDepthCount / totalCount : 0;
        var minCameraDepth = depths.Min();
        var maxCameraDepth = depths.Max();
        var depthRange = maxCameraDepth - minCameraDepth;
        var rotationDeterminant = matrix[0] * (matrix[5] * matrix[10] - matrix[6] * matrix[9])
            - matrix[1] * (matrix[4] * matrix[10] - matrix[6] * matrix[8])
            + matrix[2] * (matrix[4] * matrix[9] - matrix[5] * matrix[8]);
        var cheiralityOk = double.IsFinite(rotationDeterminant) && rotationDeterminant > 1e-9
            && double.IsFinite(minCameraDepth) && minCameraDepth > 0;
        var withinGate = maxRms <= 0 || qualityRms <= maxRms;

        var uncertainty = MatchingGeometryAlgorithms.EstimatePoseUncertainty(
            objects, imagePoints, camera, distortion, rvecValues, tvecValues, inlierMask);
        var ambiguity = planarity.Planar
            ? MatchingGeometryAlgorithms.EvaluatePlanarAmbiguity(objects, imagePoints, camera, distortion, rvecValues, tvecValues, qualityRms)
            : null;
        var poseAmbiguous = ambiguity?.Ambiguous ?? false;

        var residualsJson = JsonSerializer.Serialize(residuals.Select(value => Math.Round(value, 6)).ToArray());
        var pointResidualsJson = JsonSerializer.Serialize(Enumerable.Range(0, totalCount).Select(index => new
        {
            index,
            errorPx = Math.Round(residuals[index], 6),
            dxPx = Math.Round(residualDx[index], 6),
            dyPx = Math.Round(residualDy[index], 6),
            inlier = inlierMask[index] != 0,
            depth = Math.Round(depths[index], 6)
        }).ToArray());
        var inlierMaskJson = JsonSerializer.Serialize(inlierMask.Select(value => value != 0 ? 1 : 0).ToArray());

        var metrics = new PoseMetrics
        {
            PointCount = totalCount,
            TrainingPointCount = trainingCount,
            InlierCount = inlierCount,
            InlierRatio = inlierRatio,
            InlierMaskJson = inlierMaskJson,
            ResidualsJson = residualsJson,
            PointResidualsJson = pointResidualsJson,
            ReprojectionRms = qualityRms,
            MaxReprojectionError = qualityMax,
            AllReprojectionRms = allRms,
            AllMaxReprojectionError = allMax,
            PositiveDepthCount = positiveDepthCount,
            PositiveDepthRatio = positiveDepthRatio,
            MinDepth = minCameraDepth,
            MaxDepth = maxCameraDepth,
            DepthRange = depthRange,
            RotationDeterminant = rotationDeterminant,
            CheiralityPassed = cheiralityOk,
            TranslationUncertainty = uncertainty.TranslationUncertainty,
            RotationUncertainty = uncertainty.RotationUncertaintyDeg,
            TranslationStdJson = JsonSerializer.Serialize(uncertainty.TranslationStd.Select(value => Math.Round(value, 10)).ToArray()),
            RotationStdJson = JsonSerializer.Serialize(uncertainty.RotationStdRad.Select(value => Math.Round(value, 10)).ToArray()),
            PoseUncertaintyJson = JsonSerializer.Serialize(new
            {
                translationStd = uncertainty.TranslationStd.Select(value => Math.Round(value, 10)).ToArray(),
                rotationStdRad = uncertainty.RotationStdRad.Select(value => Math.Round(value, 10)).ToArray(),
                translationUncertainty = Math.Round(uncertainty.TranslationUncertainty, 10),
                rotationUncertaintyDeg = Math.Round(uncertainty.RotationUncertaintyDeg, 10),
                reprojStdPx = Math.Round(uncertainty.ReprojStdPx, 10),
                inlierCount = uncertainty.InlierCount,
                dof = uncertainty.Dof
            }),
            CalibrationAssetId = calibration.Binding.Asset,
            CalibrationVersion = calibration.Binding.Version,
            CalibrationStatus = calibration.Binding.Status,
            CalibrationHash = calibration.Hash,
            CameraIntrinsicsVersion = calibration.IntrinsicsVersion,
            CalibrationLensModel = calibration.LensModel,
            CameraFrame = cameraFrame,
            ObjectFrame = objectFrame,
            RobotBaseFrame = robotBaseFrame,
            ToolFrame = toolFrame,
            PlanarPointSet = planarity.Planar,
            NonCoplanar = !planarity.Planar,
            PlanarityRms = planarity.Rms,
            PlanarityRatio = planarity.Ratio,
            PoseAmbiguous = poseAmbiguous,
            AlternativeSolutionCount = ambiguity?.AlternativeSolutionCount ?? 0,
            SecondBestReprojectionRms = ambiguity?.SecondBestRms ?? 0,
            PlanarAmbiguityRatio = ambiguity?.AmbiguityRatio ?? 0,
            PlanarAmbiguityRotationDeg = ambiguity?.RotationDifferenceDeg ?? 0,
            HoldoutEnabled = holdoutCount > 0,
            HoldoutCount = holdoutCount,
            HoldoutIndicesJson = JsonSerializer.Serialize(Enumerable.Range(trainingCount, holdoutCount).ToArray()),
            HoldoutRms = holdoutRms,
            HoldoutMaxError = holdoutMax,
            HoldoutPassed = holdoutPassed,
            UsedRansac = useRansac,
            Solver = solverName,
            RansacMethod = ransacMethodName,
            MaxReprojectionRms = maxRms,
            MaxHoldoutRms = maxHoldoutRms,
            MinInliers = minInliers,
            MinInlierRatio = minInlierRatio,
            QualityGate = qualityGate,
            CoordinateSystemConfirmed = coordinateSystemConfirmed,
            AllowUnverifiedPose = allowUnverifiedPose,
            RequireNonCoplanar = requireNonCoplanar,
            RejectAmbiguousPlanar = rejectAmbiguousPlanar,
            OutlierIndices = outlierIndices
        };

        if (inlierCount < minInliers)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail($"only {inlierCount} inliers survived (minInliers={minInliers})", timer, metrics));
        }
        if (minInlierRatio > 0 && inlierRatio + 1e-12 < minInlierRatio)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"inlier ratio {inlierRatio:0.####} is below minInlierRatio={minInlierRatio:0.####}",
                timer, metrics));
        }
        if (!holdoutPassed)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"holdout validation RMS {holdoutRms:0.####} px exceeds threshold {holdoutThreshold:0.####} px; held-out points disagree with the fitted pose",
                timer, metrics));
        }
        if (!withinGate)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"reprojection RMS {qualityRms:0.####} px exceeds maxReprojectionRms={maxRms} px (max error {qualityMax:0.####} px); correspondence order/unit/frame is unsafe",
                timer, metrics));
        }
        if (!cheiralityOk)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"PnP pose rejected by cheirality/direction check: minCameraDepth={minCameraDepth:0.####} {unit}, rotationDeterminant={rotationDeterminant:0.######}; object points must lie in front of the camera and the rotation must be right-handed",
                timer, metrics));
        }
        if (poseAmbiguous && rejectAmbiguousPlanar)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"planar pose ambiguity: alternative solution RMS {ambiguity!.SecondBestRms:0.####} px is within tolerance of chosen RMS {qualityRms:0.####} px (rotation difference {ambiguity.RotationDifferenceDeg:0.##} deg); add non-coplanar points or disable rejectAmbiguousPlanar",
                timer, metrics));
        }

        var pose = new VisionTransform3D(objectFrame, cameraFrame, unit, [.. matrix]);
        var diagnostics = BuildPoseDiagnostics(metrics, timer, true, null, x, y, z, rx, ry, rz);
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["pose"] = VisionValue.Transform3D(pose),
            ["x"] = VisionValue.Double(x),
            ["y"] = VisionValue.Double(y),
            ["z"] = VisionValue.Double(z),
            ["rxDeg"] = VisionValue.Double(rx),
            ["ryDeg"] = VisionValue.Double(ry),
            ["rzDeg"] = VisionValue.Double(rz),
            ["eulerOrder"] = VisionValue.String("ZYX"),
            ["eulerConvention"] = VisionValue.String("intrinsic"),
            ["eulerComposition"] = VisionValue.String(VisionRotation3D.Composition("ZYX", "intrinsic")),
            ["rvecJson"] = VisionValue.String(JsonSerializer.Serialize(new[]
            {
                Math.Round(rvecValues[0], 8), Math.Round(rvecValues[1], 8), Math.Round(rvecValues[2], 8)
            })),
            ["tvecJson"] = VisionValue.String(JsonSerializer.Serialize(new[]
            {
                Math.Round(x, 6), Math.Round(y, 6), Math.Round(z, 6)
            })),
            ["pointCount"] = VisionValue.Integer(totalCount),
            ["found"] = VisionValue.Boolean(true),
            ["qualityGatePassed"] = VisionValue.Boolean(withinGate),
            ["qualityGate"] = VisionValue.String(qualityGate),
            ["outlierIndices"] = VisionValue.String(JsonSerializer.Serialize(outlierIndices)),
            ["coordinateSystemConfirmed"] = VisionValue.Boolean(coordinateSystemConfirmed),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        AddPoseOutputs(outputs, metrics);

        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["solver"] = solverName, ["pointCount"] = totalCount, ["unit"] = unit,
            ["x"] = Math.Round(x, 5), ["y"] = Math.Round(y, 5), ["z"] = Math.Round(z, 5),
            ["rxDeg"] = Math.Round(rx, 4), ["ryDeg"] = Math.Round(ry, 4), ["rzDeg"] = Math.Round(rz, 4),
            ["eulerOrder"] = "ZYX", ["eulerConvention"] = "intrinsic",
            ["eulerComposition"] = VisionRotation3D.Composition("ZYX", "intrinsic"),
            ["withinGate"] = withinGate,
            ["qualityGate"] = qualityGate, ["maxReprojectionRms"] = maxRms, ["outlierIndices"] = outlierIndices,
            ["coordinateSystemConfirmed"] = coordinateSystemConfirmed,
            ["allowUnverifiedPose"] = allowUnverifiedPose,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
        };
        AddPoseSummary(summary, metrics);
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    private static void ValidateDistribution(Point3f[] objects, IReadOnlyList<VisionPoint2D> imagePoints)
    {
        var objectScale = Math.Max(1e-6,
            Math.Max(objects.Max(p => p.X) - objects.Min(p => p.X),
                Math.Max(objects.Max(p => p.Y) - objects.Min(p => p.Y),
                    objects.Max(p => p.Z) - objects.Min(p => p.Z))));
        var objectTolerance = objectScale * 1e-7;
        var objectKeys = new HashSet<(long, long, long)>();
        foreach (var point in objects)
        {
            if (!objectKeys.Add((Quantize(point.X, objectTolerance), Quantize(point.Y, objectTolerance), Quantize(point.Z, objectTolerance))))
                throw new InvalidOperationException("match.pose3d objectPointsJson contains duplicate or near-duplicate points.");
        }
        if (objectKeys.Count < 4)
            throw new InvalidOperationException("match.pose3d needs at least four distinct object points.");

        var imageScale = Math.Max(1e-6,
            Math.Max(imagePoints.Max(p => p.X) - imagePoints.Min(p => p.X),
                imagePoints.Max(p => p.Y) - imagePoints.Min(p => p.Y)));
        var imageTolerance = imageScale * 1e-7;
        var imageKeys = new HashSet<(long, long)>();
        foreach (var point in imagePoints)
        {
            if (!imageKeys.Add((Quantize(point.X, imageTolerance), Quantize(point.Y, imageTolerance))))
                throw new InvalidOperationException("match.pose3d imagePoints contains duplicate or near-duplicate points.");
        }
        if (imageKeys.Count < 4)
            throw new InvalidOperationException("match.pose3d needs at least four distinct image points.");

        if (IsCollinear3D(objects, objectTolerance))
            throw new InvalidOperationException("match.pose3d object points are collinear or nearly collinear; pose is degenerate.");
        if (IsCollinear2D(imagePoints, imageTolerance))
            throw new InvalidOperationException("match.pose3d image points are collinear or nearly collinear; pose is degenerate.");
    }

    private static bool IsCollinear3D(Point3f[] points, double tolerance)
    {
        var origin = points[0];
        var direction = new double[3];
        var farthest = 0d;
        for (var index = 1; index < points.Length; index++)
        {
            var dx = points[index].X - origin.X;
            var dy = points[index].Y - origin.Y;
            var dz = points[index].Z - origin.Z;
            var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (length <= farthest) continue;
            farthest = length;
            direction = [dx / length, dy / length, dz / length];
        }
        if (farthest <= tolerance) return true;
        for (var index = 1; index < points.Length; index++)
        {
            var dx = points[index].X - origin.X;
            var dy = points[index].Y - origin.Y;
            var dz = points[index].Z - origin.Z;
            var crossX = dy * direction[2] - dz * direction[1];
            var crossY = dz * direction[0] - dx * direction[2];
            var crossZ = dx * direction[1] - dy * direction[0];
            if (Math.Sqrt(crossX * crossX + crossY * crossY + crossZ * crossZ) > tolerance) return false;
        }
        return true;
    }

    private static bool IsCollinear2D(IReadOnlyList<VisionPoint2D> points, double tolerance)
    {
        var origin = points[0];
        var direction = new double[2];
        var farthest = 0d;
        for (var index = 1; index < points.Count; index++)
        {
            var dx = points[index].X - origin.X;
            var dy = points[index].Y - origin.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length <= farthest) continue;
            farthest = length;
            direction = [dx / length, dy / length];
        }
        if (farthest <= tolerance) return true;
        for (var index = 1; index < points.Count; index++)
        {
            var dx = points[index].X - origin.X;
            var dy = points[index].Y - origin.Y;
            if (Math.Abs(dx * direction[1] - dy * direction[0]) > tolerance) return false;
        }
        return true;
    }

    private static long Quantize(double value, double tolerance)
        => (long)Math.Round(value / tolerance, MidpointRounding.AwayFromZero);

    private static double[] ParseNumberGrid(string? json, string parameter)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException($"match.pose3d {parameter} is required.");
        try
        {
            var values = JsonSerializer.Deserialize<double[]>(json);
            if (values is null)
                throw new InvalidOperationException($"match.pose3d {parameter} must be a JSON array of numbers.");
            if (values.Any(value => !double.IsFinite(value)))
                throw new InvalidOperationException($"match.pose3d {parameter} contains a non-finite number.");
            return values;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"match.pose3d {parameter} is not valid JSON: {exception.Message}", exception);
        }
    }

    private static Point3f[] ParseObjectPoints(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("match.pose3d objectPointsJson is required.");
        double[][]? rows;
        try
        {
            rows = JsonSerializer.Deserialize<double[][]>(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"match.pose3d objectPointsJson is not valid JSON: {exception.Message}", exception);
        }
        if (rows is null || rows.Length == 0)
            throw new InvalidOperationException("match.pose3d objectPointsJson must contain at least one point.");
        if (rows.Length > 10000)
            throw new InvalidOperationException("match.pose3d objectPointsJson budget exceeded (max 10000 points).");

        var result = new Point3f[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            if (row is null || row.Length != 3)
                throw new InvalidOperationException($"match.pose3d objectPointsJson row {index} must contain exactly 3 numbers (x,y,z).");
            if (row.Any(value => !double.IsFinite(value) || Math.Abs(value) > 1e9))
                throw new InvalidOperationException($"match.pose3d objectPointsJson row {index} contains a non-finite or out-of-range coordinate.");
            result[index] = new Point3f((float)row[0], (float)row[1], (float)row[2]);
        }
        return result;
    }

    private sealed record PoseCalibration(
        double[] Camera, double[] Distortion, CalibrationBinding Binding, string Hash, string LensModel, string IntrinsicsVersion);

    private sealed record PlanarityMetrics(bool Planar, double Rms, double Ratio, double Scale);

    private sealed class PoseMetrics
    {
        public int PointCount { get; init; }
        public int TrainingPointCount { get; init; }
        public int InlierCount { get; init; }
        public double InlierRatio { get; init; }
        public string InlierMaskJson { get; init; } = "[]";
        public string ResidualsJson { get; init; } = "[]";
        public string PointResidualsJson { get; init; } = "[]";
        public double ReprojectionRms { get; init; }
        public double MaxReprojectionError { get; init; }
        public double AllReprojectionRms { get; init; }
        public double AllMaxReprojectionError { get; init; }
        public int PositiveDepthCount { get; init; }
        public double PositiveDepthRatio { get; init; }
        public double MinDepth { get; init; }
        public double MaxDepth { get; init; }
        public double DepthRange { get; init; }
        public double RotationDeterminant { get; init; }
        public bool CheiralityPassed { get; init; }
        public double TranslationUncertainty { get; init; }
        public double RotationUncertainty { get; init; }
        public string TranslationStdJson { get; init; } = "[]";
        public string RotationStdJson { get; init; } = "[]";
        public string PoseUncertaintyJson { get; init; } = "{}";
        public string CalibrationAssetId { get; init; } = "";
        public string CalibrationVersion { get; init; } = "";
        public string CalibrationStatus { get; init; } = "unbound";
        public string CalibrationHash { get; init; } = "";
        public string CameraIntrinsicsVersion { get; init; } = "";
        public string CalibrationLensModel { get; init; } = "brown_conrady";
        public string CameraFrame { get; init; } = "camera";
        public string ObjectFrame { get; init; } = "object";
        public string RobotBaseFrame { get; init; } = "robot_base";
        public string ToolFrame { get; init; } = "object";
        public bool PlanarPointSet { get; init; }
        public bool NonCoplanar { get; init; }
        public double PlanarityRms { get; init; }
        public double PlanarityRatio { get; init; }
        public bool PoseAmbiguous { get; init; }
        public int AlternativeSolutionCount { get; init; }
        public double SecondBestReprojectionRms { get; init; }
        public double PlanarAmbiguityRatio { get; init; }
        public double PlanarAmbiguityRotationDeg { get; init; }
        public bool HoldoutEnabled { get; init; }
        public int HoldoutCount { get; init; }
        public string HoldoutIndicesJson { get; init; } = "[]";
        public double HoldoutRms { get; init; }
        public double HoldoutMaxError { get; init; }
        public bool HoldoutPassed { get; init; } = true;
        public bool UsedRansac { get; init; }
        public string Solver { get; init; } = "iterative";
        public string RansacMethod { get; init; } = "epnp";
        public double MaxReprojectionRms { get; init; }
        public double MaxHoldoutRms { get; init; }
        public int MinInliers { get; init; }
        public double MinInlierRatio { get; init; }
        public string QualityGate { get; init; } = "enforced";
        public bool CoordinateSystemConfirmed { get; init; }
        public bool AllowUnverifiedPose { get; init; }
        public bool RequireNonCoplanar { get; init; }
        public bool RejectAmbiguousPlanar { get; init; }
        public int[] OutlierIndices { get; init; } = [];
    }

    private static PoseCalibration ResolveCalibration(NodeExecutionContext context, NodeDefinition node)
    {
        var json = context.TryGetValue("calibrationJson", out var calibrationValue)
            ? calibrationValue.Require<string>("calibrationJson").Trim()
            : node.GetString("calibrationJson", "{}").Trim();
        var pinnedAsset = node.GetString("calibrationAsset", "").Trim();
        var pinnedVersion = node.GetString("calibrationVersion", "").Trim();
        if ((pinnedAsset.Length == 0) != (pinnedVersion.Length == 0))
            throw new InvalidOperationException(
                "match.pose3d.calibrationAssetIncomplete: calibrationAsset and calibrationVersion must be provided together so a calibration version cannot be silently ignored.");
        if (!string.IsNullOrWhiteSpace(json) && json != "{}")
        {
            var loaded = TransformPointCalibration.Load(json);
            var binding = TransformPointCalibration.ResolveBinding(loaded, pinnedAsset, pinnedVersion);
            if (loaded.LensModel is not (null or "brown_conrady"))
                throw new InvalidOperationException(
                    $"match.pose3d calibrationJson lens model '{loaded.LensModel}' is not supported for PnP; use a Brown-Conrady perspective model.");
            var modelCamera = loaded.Model.CameraMatrix.SelectMany(row => row).ToArray();
            var modelDistortion = loaded.Model.DistCoeffs.ToArray();
            var version = binding.Version.Length > 0 ? binding.Version : "inline-" + loaded.Hash[..12];
            return new PoseCalibration(modelCamera, modelDistortion, binding, loaded.Hash, loaded.LensModel ?? "brown_conrady", version);
        }

        var camera = ParseNumberGrid(node.GetString("cameraMatrixJson", "[1000,0,640,0,1000,360,0,0,1]"), "cameraMatrixJson");
        if (camera.Length != 9)
            throw new InvalidOperationException("match.pose3d cameraMatrixJson must contain exactly 9 numbers (row-major 3x3).");
        if (camera[0] <= 0 || camera[4] <= 0 || Math.Abs(camera[8]) < 1e-12)
            throw new InvalidOperationException("match.pose3d cameraMatrixJson must have positive fx/fy and a non-zero homogeneous scale.");
        var distortion = ParseNumberGrid(node.GetString("distortionJson", "[]"), "distortionJson");
        // OpenCV accepts 0, 4 (k1,k2,p1,p2), 5 (+k3), 8 (+k4..k6), 12 (+p3,s1..s4) or 14 (+tauX,tauY).
        if (distortion.Length is not (0 or 4 or 5 or 8 or 12 or 14))
            throw new InvalidOperationException(
                $"match.pose3d distortionJson must contain 0, 4, 5, 8, 12 or 14 numbers; got {distortion.Length}.");
        var inlineBinding = new CalibrationBinding(pinnedAsset, pinnedVersion, pinnedAsset.Length == 0 ? "unbound" : "bound");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { camera, distortion })))).ToLowerInvariant();
        var intrinsicsVersion = inlineBinding.Version.Length > 0 ? inlineBinding.Version : "inline-" + hash[..12];
        return new PoseCalibration(camera, distortion, inlineBinding, hash, "brown_conrady", intrinsicsVersion);
    }

    private static SolvePnPMethod ParsePoseSolver(string name, out bool isRansac)
    {
        isRansac = false;
        switch (name)
        {
            case "iterative": return SolvePnPMethod.Iterative;
            case "p3p": return SolvePnPMethod.P3P;
            case "ap3p": return SolvePnPMethod.AP3P;
            case "epnp": return SolvePnPMethod.EPNP;
            case "sqpnp": return SolvePnPMethod.SQPNP;
            case "ippe": return SolvePnPMethod.IPPE;
            case "ippe-square" or "ippesquare": return SolvePnPMethod.IPPESquare;
            case "ransac" or "ransac-pnp" or "pnp-ransac":
                isRansac = true;
                return SolvePnPMethod.EPNP;
            default:
                throw new InvalidOperationException(
                    "match.pose3d solver must be iterative, p3p, ap3p, epnp, sqpnp, ippe, ippe-square, ransac or ransac-pnp.");
        }
    }

    private static PlanarityMetrics ComputePlanarity(Point3f[] objects)
    {
        var count = objects.Length;
        if (count == 0) return new PlanarityMetrics(true, 0, 0, 0);
        double meanX = 0, meanY = 0, meanZ = 0;
        foreach (var point in objects) { meanX += point.X; meanY += point.Y; meanZ += point.Z; }
        meanX /= count; meanY /= count; meanZ /= count;
        double sxx = 0, syy = 0, szz = 0, sxy = 0, sxz = 0, syz = 0;
        foreach (var point in objects)
        {
            var dx = point.X - meanX;
            var dy = point.Y - meanY;
            var dz = point.Z - meanZ;
            sxx += dx * dx; syy += dy * dy; szz += dz * dz;
            sxy += dx * dy; sxz += dx * dz; syz += dy * dz;
        }
        var matrix = new double[3, 3];
        matrix[0, 0] = sxx; matrix[0, 1] = matrix[1, 0] = sxy; matrix[0, 2] = matrix[2, 0] = sxz;
        matrix[1, 1] = syy; matrix[1, 2] = matrix[2, 1] = syz; matrix[2, 2] = szz;
        for (var iteration = 0; iteration < 50; iteration++)
        {
            var p = 0; var q = 1; var maxOffDiagonal = Math.Abs(matrix[0, 1]);
            if (Math.Abs(matrix[0, 2]) > maxOffDiagonal) { p = 0; q = 2; maxOffDiagonal = Math.Abs(matrix[0, 2]); }
            if (Math.Abs(matrix[1, 2]) > maxOffDiagonal) { p = 1; q = 2; maxOffDiagonal = Math.Abs(matrix[1, 2]); }
            if (maxOffDiagonal < 1e-15) break;
            var angle = 0.5 * Math.Atan2(2 * matrix[p, q], matrix[q, q] - matrix[p, p]);
            var cosine = Math.Cos(angle);
            var sine = Math.Sin(angle);
            var app = matrix[p, p];
            var aqq = matrix[q, q];
            var apq = matrix[p, q];
            matrix[p, p] = cosine * cosine * app - 2 * sine * cosine * apq + sine * sine * aqq;
            matrix[q, q] = sine * sine * app + 2 * sine * cosine * apq + cosine * cosine * aqq;
            matrix[p, q] = matrix[q, p] = 0;
            for (var k = 0; k < 3; k++)
            {
                if (k == p || k == q) continue;
                var akp = matrix[k, p];
                var akq = matrix[k, q];
                matrix[k, p] = matrix[p, k] = cosine * akp - sine * akq;
                matrix[k, q] = matrix[q, k] = sine * akp + cosine * akq;
            }
        }
        var minEigen = Math.Max(0, Math.Min(matrix[0, 0], Math.Min(matrix[1, 1], matrix[2, 2])));
        var rms = Math.Sqrt(minEigen / count);
        var scale = Math.Max(1e-9, Math.Max(
            objects.Max(point => point.X) - objects.Min(point => point.X),
            Math.Max(objects.Max(point => point.Y) - objects.Min(point => point.Y),
                objects.Max(point => point.Z) - objects.Min(point => point.Z))));
        var ratio = rms / scale;
        var planar = rms <= Math.Max(scale * 1e-5, 1e-6);
        return new PlanarityMetrics(planar, rms, ratio, scale);
    }

    private static PoseMetrics BasePoseMetrics(
        int pointCount, int trainingPointCount, PoseCalibration calibration,
        string objectFrame, string cameraFrame, string robotBaseFrame, string toolFrame,
        string solver, bool usedRansac, string ransacMethod, PlanarityMetrics planarity,
        double maxRms, double maxHoldoutRms, int minInliers, double minInlierRatio,
        bool coordinateSystemConfirmed, bool allowUnverifiedPose, bool requireNonCoplanar,
        bool rejectAmbiguousPlanar, string qualityGate)
        => new()
        {
            PointCount = pointCount,
            TrainingPointCount = trainingPointCount,
            InlierMaskJson = JsonSerializer.Serialize(new int[pointCount]),
            ResidualsJson = "[]",
            PointResidualsJson = "[]",
            CalibrationAssetId = calibration.Binding.Asset,
            CalibrationVersion = calibration.Binding.Version,
            CalibrationStatus = calibration.Binding.Status,
            CalibrationHash = calibration.Hash,
            CameraIntrinsicsVersion = calibration.IntrinsicsVersion,
            CalibrationLensModel = calibration.LensModel,
            CameraFrame = cameraFrame,
            ObjectFrame = objectFrame,
            RobotBaseFrame = robotBaseFrame,
            ToolFrame = toolFrame,
            PlanarPointSet = planarity.Planar,
            NonCoplanar = !planarity.Planar,
            PlanarityRms = planarity.Rms,
            PlanarityRatio = planarity.Ratio,
            HoldoutEnabled = trainingPointCount != pointCount,
            HoldoutCount = pointCount - trainingPointCount,
            HoldoutIndicesJson = JsonSerializer.Serialize(Enumerable.Range(trainingPointCount, pointCount - trainingPointCount).ToArray()),
            HoldoutPassed = true,
            UsedRansac = usedRansac,
            Solver = solver,
            RansacMethod = ransacMethod,
            MaxReprojectionRms = maxRms,
            MaxHoldoutRms = maxHoldoutRms,
            MinInliers = minInliers,
            MinInlierRatio = minInlierRatio,
            QualityGate = qualityGate,
            CoordinateSystemConfirmed = coordinateSystemConfirmed,
            AllowUnverifiedPose = allowUnverifiedPose,
            RequireNonCoplanar = requireNonCoplanar,
            RejectAmbiguousPlanar = rejectAmbiguousPlanar
        };
}
