using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class FeatureMatchingAlgorithms
{
    /// <summary>叠加图最多画多少个内点，避免大图 + 数千内点时绘制成本失控。</summary>
    private const int MaxOverlayInliers = 200;

    /// <summary>规范化后的节点参数，避免在主流程里到处 GetDouble。</summary>
    internal sealed record Options(
        string Detector,
        int MaxFeatures,
        double ContrastThreshold,
        double MatchRatio,
        string TransformType,
        double RansacReprojThresholdPx,
        int MinMatches,
        int MinInliers,
        double MinInlierRatio,
        double MaxReprojErrorPx,
        double AngleRangeDeg,
        double ScaleMinPercent,
        double ScaleMaxPercent,
        int PyramidLevels,
        double MinScore,
        VisionRoi? SceneRoi,
        VisionRoi? TemplateRoi,
        int MinFeatures = 0,
        bool CrossCheck = false,
        int RansacMaxIterations = 2000,
        double RansacConfidence = 0.99);

    /// <summary>一次匹配的全部标量结果，便于先判定再统一组装输出。</summary>
    internal sealed record MatchOutcome(
        bool Found,
        string Reason,
        int MatchCount,
        int InlierCount,
        double InlierRatio,
        double ReprojRmsPx,
        int SceneKeypointCount,
        int TemplateKeypointCount,
        double X,
        double Y,
        double AngleDeg,
        double Scale,
        double ScaleX,
        double ScaleY,
        VisionPoint2D Center,
        double[] Matrix,
        IReadOnlyList<VisionPoint2D> InlierScenePoints,
        IReadOnlyList<VisionPoint2D> InlierTemplatePoints,
        VisionRectangle2D BoundingBox,
        double RotatedArea,
        double RotatedPerimeter,
        IReadOnlyList<VisionPoint2D> Quad,
        string DescriptorType = "float32-l2",
        int CandidateMatchCount = 0,
        double Repeatability = 0d)
    {
        /// <summary>是否估出了可用变换。false 时下游几何端口整体不输出，避免 NaN 进 JSON。</summary>
        public bool HasGeometry => InlierCount > 0;
    }

    /// <summary>描述子类型标签：SIFT 浮点 L2，ORB/AKAZE 二进制 Hamming。</summary>
    internal static string DescriptorTypeName(string detector)
        => detector is "orb" or "akaze" ? "binary-hamming" : "float32-l2";

    /// <summary>检查检测器产出的描述子深度/通道是否与匹配范数一致。</summary>
    internal static bool MatchesDescriptorType(Mat descriptors, string detector, out string actual)
    {
        if (descriptors.Empty())
        {
            actual = "empty";
            return true;
        }
        var expectedDepth = detector is "orb" or "akaze" ? MatType.CV_8U : MatType.CV_32F;
        actual = $"{descriptors.Depth()}-{descriptors.Channels()}ch";
        return descriptors.Depth() == expectedDepth && descriptors.Channels() == 1;
    }

    private static NormTypes DescriptorNorm(string detector)
        => detector is "orb" or "akaze" ? NormTypes.Hamming : NormTypes.L2;

    /// <summary>统一转 8 位单通道：8 位彩色走灰度转换，16 位按 1/257 压缩，其余一律拒绝。</summary>
    internal static Mat ToGray8(Mat source, string role)
    {
        if (source.Empty())
            throw new InvalidOperationException($"match.feature requires a non-empty {role} image.");

        using var scaled = new Mat();
        var working = source;
        if (source.Depth() == MatType.CV_16U)
        {
            source.ConvertTo(scaled, MatType.CV_8U, 1d / 257d);
            working = scaled;
        }
        else if (source.Depth() != MatType.CV_8U)
        {
            throw new InvalidOperationException(
                $"match.feature supports 8-bit or 16-bit {role} images; received {source.Depth()}.");
        }

        var gray = new Mat();
        try
        {
            switch (working.Channels())
            {
                case 1:
                    working.CopyTo(gray);
                    break;
                case 3:
                    Cv2.CvtColor(working, gray, ColorConversionCodes.BGR2GRAY);
                    break;
                case 4:
                    Cv2.CvtColor(working, gray, ColorConversionCodes.BGRA2GRAY);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"match.feature supports 1, 3, or 4 channel {role} images; received {working.Channels()}.");
            }
            return gray;
        }
        catch { gray.Dispose(); throw; }
    }

    internal static Feature2D CreateDetector(Options options)
    {
        if (options.Detector == "orb")
        {
            // ORB：nfeatures / scaleFactor / nlevels / edgeThreshold / firstLevel / WTA_K / score / patchSize / fastThreshold
            var orbLevels = options.PyramidLevels > 0 ? options.PyramidLevels : 8;
            return ORB.Create(options.MaxFeatures, 1.2f, orbLevels, 31, 0, 2, ORBScoreType.Harris, 31, 20);
        }
        if (options.Detector == "akaze")
        {
            // AKAZE：MLDB 二进制描述子（Hamming），阈值按 SIFT 对比度门限等比例映射。
            var octaves = options.PyramidLevels > 0 ? Math.Clamp(options.PyramidLevels, 1, 8) : 4;
            var threshold = (float)Math.Clamp(options.ContrastThreshold * 0.025, 0.0001, 0.1);
            return OpenCvSharp.XFeatures2D.AKAZE.Create(AKAZEDescriptorType.MLDB, 0, 3, threshold,
                octaves, 4, KAZEDiffusivityType.DiffPmG2);
        }
        // SIFT：nfeatures / nOctaveLayers / contrastThreshold / edgeThreshold / sigma
        var octaveLayers = options.PyramidLevels > 0 ? Math.Clamp(options.PyramidLevels, 1, 8) : 3;
        return SIFT.Create(options.MaxFeatures, octaveLayers, options.ContrastThreshold, 10, 1.6);
    }

    internal static void Detect(Feature2D detector, Mat gray, Mat? mask, Mat descriptors,
        out KeyPoint[] keypoints, string role)
    {
        using var emptyMask = mask is null ? new Mat() : null;
        detector.DetectAndCompute(gray, mask ?? emptyMask!, out keypoints, descriptors, false);
        if (keypoints.Length != descriptors.Rows && !descriptors.Empty())
            throw new InvalidOperationException(
                $"match.feature {role} descriptors ({descriptors.Rows}) do not match keypoint count ({keypoints.Length}).");
    }

    internal static MatchOutcome Match(
        Options options, Mat sceneGray, Mat templateGray,
        Mat sceneDescriptors, Mat templateDescriptors,
        KeyPoint[] sceneKeypoints, KeyPoint[] templateKeypoints,
        CancellationToken cancellationToken)
    {
        var descriptorType = DescriptorTypeName(options.Detector);
        var empty = new MatchOutcome(false, "no-scene-keypoints", 0, 0, 0, 0,
            sceneKeypoints.Length, templateKeypoints.Length, double.NaN, double.NaN, 0, 1, 1, 1,
            new VisionPoint2D(double.NaN, double.NaN), Identity3x3(), [], [], default, 0, 0, [],
            descriptorType, 0, 0);

        if (sceneDescriptors.Empty())
            return empty with { Reason = "feature-insufficient:no-scene-keypoints" };

        // Lowe ratio test + 可选交叉验证，构造模板→场景候选匹配。
        var (templatePoints, scenePoints) = BuildMatchPairs(options, sceneDescriptors, templateDescriptors,
            sceneKeypoints, templateKeypoints, cancellationToken);

        var matchCount = templatePoints.Count;
        if (matchCount < options.MinMatches)
            return empty with { Reason = "ratio-test-failed", MatchCount = matchCount, CandidateMatchCount = matchCount };

        using var from = Mat.FromArray(templatePoints);
        using var to = Mat.FromArray(scenePoints);
        // Mat 同时能隐式转成 InputArray 与 IEnumerable<Point2d>，显式声明 InputArray 消除 FindHomography 的重载二义性。
        InputArray fromPoints = from;
        InputArray toPoints = to;
        using var inlierMask = new Mat();
        Mat? model = null;
        try
        {
            model = options.TransformType switch
            {
                "homography" => Cv2.FindHomography(fromPoints, toPoints, HomographyMethods.Ransac,
                    options.RansacReprojThresholdPx, inlierMask, options.RansacMaxIterations, options.RansacConfidence),
                "affine" => Cv2.EstimateAffine2D(fromPoints, toPoints, inlierMask, RobustEstimationAlgorithms.RANSAC,
                    options.RansacReprojThresholdPx, (ulong)options.RansacMaxIterations, options.RansacConfidence, 10),
                _ => Cv2.EstimateAffinePartial2D(fromPoints, toPoints, inlierMask, RobustEstimationAlgorithms.RANSAC,
                    options.RansacReprojThresholdPx, (ulong)options.RansacMaxIterations, options.RansacConfidence, 10)
            };
            if (model is null || model.Empty())
                return empty with { Reason = "transform-failed", MatchCount = matchCount, CandidateMatchCount = matchCount };

            var matrix = ReadMatrix(model);
            if (matrix is null)
                return empty with { Reason = "transform-degenerate", MatchCount = matchCount, CandidateMatchCount = matchCount };
            var m = matrix;

            var inlierScene = new List<VisionPoint2D>(matchCount);
            var inlierTemplate = new List<VisionPoint2D>(matchCount);
            var squaredError = 0d;
            for (var index = 0; index < matchCount; index++)
            {
                if (inlierMask.Empty() || inlierMask.At<byte>(index, 0) == 0) continue;
                var tp = templatePoints[index];
                var sp = scenePoints[index];
                inlierTemplate.Add(new VisionPoint2D(tp.X, tp.Y));
                inlierScene.Add(new VisionPoint2D(sp.X, sp.Y));
                var mapped = MapPoint(m, tp.X, tp.Y);
                var dx = mapped.X - sp.X;
                var dy = mapped.Y - sp.Y;
                squaredError += dx * dx + dy * dy;
            }

            var inlierCount = inlierScene.Count;
            var inlierRatio = matchCount == 0 ? 0 : inlierCount / (double)matchCount;
            var rms = inlierCount == 0 ? 0 : Math.Sqrt(squaredError / inlierCount);

            // 旋转与缩放在模板中心处取局部雅可比：单应变换下不同位置的角度/尺度本就不同，
            // 用中心点的局部值最符合"把模板 ROI 搬过去"的用途。
            var cx = templateGray.Width / 2.0;
            var cy = templateGray.Height / 2.0;
            var center = MapPoint(m, cx, cy);
            var alongX = MapPoint(m, cx + 1, cy);
            var alongY = MapPoint(m, cx, cy + 1);
            var scaleX = Math.Sqrt(Square(alongX.X - center.X) + Square(alongX.Y - center.Y));
            var scaleY = Math.Sqrt(Square(alongY.X - center.X) + Square(alongY.Y - center.Y));
            var angle = Math.Atan2(alongX.Y - center.Y, alongX.X - center.X) * 180.0 / Math.PI;
            var scale = Math.Sqrt(Math.Max(scaleX * scaleY, 1e-12));

            if (!double.IsFinite(center.X) || !double.IsFinite(center.Y) || !double.IsFinite(angle) || !double.IsFinite(scale))
                return empty with { Reason = "transform-degenerate", MatchCount = matchCount, InlierCount = inlierCount, CandidateMatchCount = matchCount };

            var corners = new[]
            {
                MapPoint(m, 0, 0), MapPoint(m, templateGray.Width, 0),
                MapPoint(m, templateGray.Width, templateGray.Height), MapPoint(m, 0, templateGray.Height)
            };
            if (corners.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                return empty with { Reason = "transform-degenerate", MatchCount = matchCount, InlierCount = inlierCount, CandidateMatchCount = matchCount };

            var minX = corners.Min(point => point.X);
            var minY = corners.Min(point => point.Y);
            var maxX = corners.Max(point => point.X);
            var maxY = corners.Max(point => point.Y);
            var area = PolygonArea(corners);
            var perimeter = PolygonPerimeter(corners);
            var normalizedAngle = NormalizeAngle(angle);
            var repeatability = ComputeRepeatability(options, m, sceneKeypoints, templateKeypoints);

            var outcome = new MatchOutcome(true, "none", matchCount, inlierCount, inlierRatio, rms,
                sceneKeypoints.Length, templateKeypoints.Length,
                center.X, center.Y, normalizedAngle, scale, scaleX, scaleY, center, m,
                inlierScene, inlierTemplate,
                new VisionRectangle2D(minX, minY, maxX - minX, maxY - minY), area, perimeter, corners,
                descriptorType, matchCount, repeatability);

            // 判定门限：先看内点数量/比例，再看角度与尺度是否落在工艺允许窗口内。
            if (inlierCount < options.MinInliers)
                return outcome with { Found = false, Reason = "ransac-unreliable:too-few-inliers" };
            if (inlierRatio < options.MinInlierRatio)
                return outcome with { Found = false, Reason = "ransac-unreliable:inlier-ratio-low" };
            if (options.MinScore > 0 && inlierRatio < options.MinScore - 1e-9)
                return outcome with { Found = false, Reason = "score-below-threshold" };
            if (options.MaxReprojErrorPx > 0 && rms > options.MaxReprojErrorPx + 1e-9)
                return outcome with { Found = false, Reason = "ransac-unreliable:reproj-error-high" };
            if (options.AngleRangeDeg < 180 && Math.Abs(normalizedAngle) > options.AngleRangeDeg + 1e-9)
                return outcome with { Found = false, Reason = "angle-out-of-range" };
            var scalePercent = scale * 100.0;
            if (scalePercent < options.ScaleMinPercent - 1e-9 || scalePercent > options.ScaleMaxPercent + 1e-9)
                return outcome with { Found = false, Reason = "scale-out-of-range" };

            return outcome;
        }
        finally
        {
            model?.Dispose();
        }
    }

    /// <summary>多目标匹配结果：Primary 保持单目标口径（首个接受目标，否则首个尝试/空结果）；Targets 按内点数降序。</summary>
    internal sealed record MultiMatchOutcome(
        MatchOutcome Primary,
        IReadOnlyList<MatchOutcome> Targets,
        int MatchCount,
        int SceneKeypointCount,
        int TemplateKeypointCount,
        int RejectedAttempts);

    /// <summary>
    /// 多假设 RANSAC（2026-12-18 · match.feature 多目标）：反复"估一致变换 → 收内点 → 从匹配池剔除内点"，
    /// 直到没有足够匹配、假设被门限拒绝或达到 maxTargets。maxTargets=1 直接走既有单目标路径，行为不变。
    /// 门限失败会终止搜索（角度/尺度窗配错时后续假设同样过不了），首个失败尝试按单目标口径回报 reason 与几何。
    /// </summary>
    internal static MultiMatchOutcome MatchMulti(
        Options options, Mat sceneGray, Mat templateGray,
        Mat sceneDescriptors, Mat templateDescriptors,
        KeyPoint[] sceneKeypoints, KeyPoint[] templateKeypoints,
        int maxTargets, CancellationToken cancellationToken)
    {
        if (maxTargets is < 1 or > 20)
            throw new InvalidOperationException("match.feature maxTargets must be within 1..20.");
        if (maxTargets == 1)
        {
            // 单目标走既有实现，保证 maxTargets=1 与历史行为逐字节一致。
            var single = Match(options, sceneGray, templateGray, sceneDescriptors, templateDescriptors,
                sceneKeypoints, templateKeypoints, cancellationToken);
            return new MultiMatchOutcome(single, single.Found ? new List<MatchOutcome> { single } : new List<MatchOutcome>(), single.MatchCount,
                single.SceneKeypointCount, single.TemplateKeypointCount, single.Found ? 0 : 1);
        }

        if (sceneDescriptors.Empty())
        {
            var empty = EmptyOutcome(options, "feature-insufficient:no-scene-keypoints", 0, sceneKeypoints.Length, templateKeypoints.Length);
            return new MultiMatchOutcome(empty, [], 0, sceneKeypoints.Length, templateKeypoints.Length, 0);
        }

        // 复用单目标路径的匹配对构造：KNN + Lowe ratio test + 可选交叉验证。
        var (templatePoints, scenePoints) = BuildMatchPairs(options, sceneDescriptors, templateDescriptors,
            sceneKeypoints, templateKeypoints, cancellationToken);
        var matchCount = templatePoints.Count;
        if (matchCount < options.MinMatches)
        {
            var empty = EmptyOutcome(options, "ratio-test-failed", matchCount, sceneKeypoints.Length, templateKeypoints.Length);
            return new MultiMatchOutcome(empty, [], matchCount, sceneKeypoints.Length, templateKeypoints.Length, 0);
        }

        var targets = new List<MatchOutcome>();
        MatchOutcome? firstAttempt = null;
        var rejected = 0;
        var remaining = Enumerable.Range(0, matchCount).ToList();
        while (targets.Count < maxTargets && remaining.Count >= options.MinMatches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (outcome, inlierIndices) = FitTarget(options, templateGray, templatePoints, scenePoints, remaining,
                matchCount, sceneKeypoints, templateKeypoints, cancellationToken);
            firstAttempt ??= outcome;
            if (!outcome.Found)
            {
                rejected++;
                break;
            }
            targets.Add(outcome);
            var consumed = inlierIndices.ToHashSet();
            remaining.RemoveAll(consumed.Contains);
        }

        var ordered = targets.OrderByDescending(target => target.InlierCount).ToList();
        var primary = ordered.Count > 0 ? ordered[0] : firstAttempt ?? EmptyOutcome(options, "no-scene-keypoints", matchCount, sceneKeypoints.Length, templateKeypoints.Length);
        return new MultiMatchOutcome(primary, ordered, matchCount, sceneKeypoints.Length, templateKeypoints.Length, rejected);
    }

    private static MatchOutcome EmptyOutcome(Options options, string reason, int matchCount, int sceneKeypointCount, int templateKeypointCount)
        => new(false, reason, matchCount, 0, 0, 0,
            sceneKeypointCount, templateKeypointCount, double.NaN, double.NaN, 0, 1, 1, 1,
            new VisionPoint2D(double.NaN, double.NaN), Identity3x3(), [], [], default, 0, 0, [],
            DescriptorTypeName(options.Detector), matchCount, 0);

    /// <summary>KNN + Lowe ratio test + 可选交叉验证构造模板→场景匹配对。</summary>
    private static (List<Point2d> TemplatePoints, List<Point2d> ScenePoints) BuildMatchPairs(
        Options options, Mat sceneDescriptors, Mat templateDescriptors,
        KeyPoint[] sceneKeypoints, KeyPoint[] templateKeypoints,
        CancellationToken cancellationToken)
    {
        var norm = DescriptorNorm(options.Detector);
        using DescriptorMatcher matcher = new BFMatcher(norm, false);
        matcher.Add([templateDescriptors]);
        cancellationToken.ThrowIfCancellationRequested();
        var knn = matcher.KnnMatch(sceneDescriptors, 2, null, false);
        cancellationToken.ThrowIfCancellationRequested();

        // 交叉验证：模板→场景反向最近邻必须指回同一个场景点，过滤单向误配。
        int[]? reverseBest = null;
        if (options.CrossCheck && !templateDescriptors.Empty())
        {
            reverseBest = new int[templateKeypoints.Length];
            Array.Fill(reverseBest, -1);
            using DescriptorMatcher reverseMatcher = new BFMatcher(norm, false);
            reverseMatcher.Add([sceneDescriptors]);
            var reverse = reverseMatcher.KnnMatch(templateDescriptors, 1, null, false);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var row in reverse)
            {
                if (row.Length == 0) continue;
                var best = row[0];
                if (best.QueryIdx >= 0 && best.QueryIdx < reverseBest.Length && best.TrainIdx >= 0)
                    reverseBest[best.QueryIdx] = best.TrainIdx;
            }
        }

        var templatePoints = new List<Point2d>(knn.Length);
        var scenePoints = new List<Point2d>(knn.Length);
        foreach (var row in knn)
        {
            if (row.Length == 0) continue;
            var best = row[0];
            if (options.MatchRatio > 0 && row.Length > 1 && best.Distance >= options.MatchRatio * row[1].Distance)
                continue; // Lowe ratio test：最近邻明显优于次近邻才算可靠
            if (best.QueryIdx < 0 || best.QueryIdx >= sceneKeypoints.Length) continue;
            if (best.TrainIdx < 0 || best.TrainIdx >= templateKeypoints.Length) continue;
            if (reverseBest is not null && reverseBest[best.TrainIdx] != best.QueryIdx) continue;
            templatePoints.Add(new Point2d(templateKeypoints[best.TrainIdx].Pt.X, templateKeypoints[best.TrainIdx].Pt.Y));
            scenePoints.Add(new Point2d(sceneKeypoints[best.QueryIdx].Pt.X, sceneKeypoints[best.QueryIdx].Pt.Y));
        }
        return (templatePoints, scenePoints);
    }

    /// <summary>
    /// 在给定匹配对子集上估一次一致变换并打门限。返回结果与命中的配对下标（相对原始匹配列表），
    /// 供多目标循环从池里剔除内点。门限失败保留几何（HasGeometry），与单目标口径一致。
    /// </summary>
    private static (MatchOutcome Outcome, List<int> InlierIndices) FitTarget(
        Options options, Mat templateGray,
        List<Point2d> templatePoints, List<Point2d> scenePoints, List<int> indices,
        int matchCount, KeyPoint[] sceneKeypoints, KeyPoint[] templateKeypoints,
        CancellationToken cancellationToken)
    {
        var descriptorType = DescriptorTypeName(options.Detector);
        var empty = EmptyOutcome(options, "transform-failed", matchCount, sceneKeypoints.Length, templateKeypoints.Length);
        var subsetTemplate = new List<Point2d>(indices.Count);
        var subsetScene = new List<Point2d>(indices.Count);
        foreach (var index in indices)
        {
            subsetTemplate.Add(templatePoints[index]);
            subsetScene.Add(scenePoints[index]);
        }

        using var from = Mat.FromArray(subsetTemplate);
        using var to = Mat.FromArray(subsetScene);
        InputArray fromPoints = from;
        InputArray toPoints = to;
        using var inlierMask = new Mat();
        Mat? model = null;
        try
        {
            model = options.TransformType switch
            {
                "homography" => Cv2.FindHomography(fromPoints, toPoints, HomographyMethods.Ransac,
                    options.RansacReprojThresholdPx, inlierMask, options.RansacMaxIterations, options.RansacConfidence),
                "affine" => Cv2.EstimateAffine2D(fromPoints, toPoints, inlierMask, RobustEstimationAlgorithms.RANSAC,
                    options.RansacReprojThresholdPx, (ulong)options.RansacMaxIterations, options.RansacConfidence, 10),
                _ => Cv2.EstimateAffinePartial2D(fromPoints, toPoints, inlierMask, RobustEstimationAlgorithms.RANSAC,
                    options.RansacReprojThresholdPx, (ulong)options.RansacMaxIterations, options.RansacConfidence, 10)
            };
            if (model is null || model.Empty())
                return (empty, []);

            var matrix = ReadMatrix(model);
            if (matrix is null)
                return (empty with { Reason = "transform-degenerate" }, []);
            var m = matrix;

            var inlierScene = new List<VisionPoint2D>(subsetScene.Count);
            var inlierTemplate = new List<VisionPoint2D>(subsetScene.Count);
            var inlierIndices = new List<int>(subsetScene.Count);
            var squaredError = 0d;
            for (var index = 0; index < subsetScene.Count; index++)
            {
                if (inlierMask.Empty() || inlierMask.At<byte>(index, 0) == 0) continue;
                var tp = subsetTemplate[index];
                var sp = subsetScene[index];
                inlierTemplate.Add(new VisionPoint2D(tp.X, tp.Y));
                inlierScene.Add(new VisionPoint2D(sp.X, sp.Y));
                inlierIndices.Add(indices[index]);
                var mapped = MapPoint(m, tp.X, tp.Y);
                var dx = mapped.X - sp.X;
                var dy = mapped.Y - sp.Y;
                squaredError += dx * dx + dy * dy;
            }

            var inlierCount = inlierScene.Count;
            var inlierRatio = subsetScene.Count == 0 ? 0 : inlierCount / (double)subsetScene.Count;
            var rms = inlierCount == 0 ? 0 : Math.Sqrt(squaredError / inlierCount);

            // 旋转与缩放在模板中心处取局部雅可比，用中心点的局部值最符合搬运模板 ROI 的用途。
            var cx = templateGray.Width / 2.0;
            var cy = templateGray.Height / 2.0;
            var center = MapPoint(m, cx, cy);
            var alongX = MapPoint(m, cx + 1, cy);
            var alongY = MapPoint(m, cx, cy + 1);
            var scaleX = Math.Sqrt(Square(alongX.X - center.X) + Square(alongX.Y - center.Y));
            var scaleY = Math.Sqrt(Square(alongY.X - center.X) + Square(alongY.Y - center.Y));
            var angle = Math.Atan2(alongX.Y - center.Y, alongX.X - center.X) * 180.0 / Math.PI;
            var scale = Math.Sqrt(Math.Max(scaleX * scaleY, 1e-12));

            if (!double.IsFinite(center.X) || !double.IsFinite(center.Y) || !double.IsFinite(angle) || !double.IsFinite(scale))
                return (empty with { Reason = "transform-degenerate", InlierCount = inlierCount }, []);

            var corners = new[]
            {
                MapPoint(m, 0, 0), MapPoint(m, templateGray.Width, 0),
                MapPoint(m, templateGray.Width, templateGray.Height), MapPoint(m, 0, templateGray.Height)
            };
            if (corners.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                return (empty with { Reason = "transform-degenerate", InlierCount = inlierCount }, []);

            var minX = corners.Min(point => point.X);
            var minY = corners.Min(point => point.Y);
            var maxX = corners.Max(point => point.X);
            var maxY = corners.Max(point => point.Y);
            var area = PolygonArea(corners);
            var perimeter = PolygonPerimeter(corners);
            var normalizedAngle = NormalizeAngle(angle);
            var repeatability = ComputeRepeatability(options, m, sceneKeypoints, templateKeypoints);

            var outcome = new MatchOutcome(true, "none", matchCount, inlierCount, inlierRatio, rms,
                sceneKeypoints.Length, templateKeypoints.Length,
                center.X, center.Y, normalizedAngle, scale, scaleX, scaleY, center, m,
                inlierScene, inlierTemplate,
                new VisionRectangle2D(minX, minY, maxX - minX, maxY - minY), area, perimeter, corners,
                descriptorType, matchCount, repeatability);

            if (inlierCount < options.MinInliers)
                return (outcome with { Found = false, Reason = "ransac-unreliable:too-few-inliers" }, []);
            if (inlierRatio < options.MinInlierRatio)
                return (outcome with { Found = false, Reason = "ransac-unreliable:inlier-ratio-low" }, []);
            if (options.MinScore > 0 && inlierRatio < options.MinScore - 1e-9)
                return (outcome with { Found = false, Reason = "score-below-threshold" }, []);
            if (options.MaxReprojErrorPx > 0 && rms > options.MaxReprojErrorPx + 1e-9)
                return (outcome with { Found = false, Reason = "ransac-unreliable:reproj-error-high" }, []);
            if (options.AngleRangeDeg < 180 && Math.Abs(normalizedAngle) > options.AngleRangeDeg + 1e-9)
                return (outcome with { Found = false, Reason = "angle-out-of-range" }, []);
            var scalePercent = scale * 100.0;
            if (scalePercent < options.ScaleMinPercent - 1e-9 || scalePercent > options.ScaleMaxPercent + 1e-9)
                return (outcome with { Found = false, Reason = "scale-out-of-range" }, []);

            return (outcome, inlierIndices);
        }
        finally
        {
            model?.Dispose();
        }
    }

    /// <summary>
    /// 几何重复率：模板关键点经估计变换投影后，在场景关键点集合的阈值邻域内存在对应点的比例。
    /// 与匹配内点比例互补，用于衡量特征点本身的可重复性（0..1）。
    /// </summary>
    internal static double ComputeRepeatability(Options options, double[] matrix,
        KeyPoint[] sceneKeypoints, KeyPoint[] templateKeypoints)
    {
        if (sceneKeypoints.Length == 0 || templateKeypoints.Length == 0) return 0d;
        var threshold = Math.Max(options.RansacReprojThresholdPx, 0.5);
        var cellSize = Math.Max(threshold, 1e-6);
        (long, long) Cell(double x, double y) => ((long)Math.Floor(x / cellSize), (long)Math.Floor(y / cellSize));
        var lookup = sceneKeypoints.ToLookup(kp => Cell(kp.Pt.X, kp.Pt.Y));
        var thresholdSquared = threshold * threshold;
        var repeatable = 0;
        foreach (var keypoint in templateKeypoints)
        {
            var mapped = MapPoint(matrix, keypoint.Pt.X, keypoint.Pt.Y);
            if (!double.IsFinite(mapped.X) || !double.IsFinite(mapped.Y)) continue;
            var (cx, cy) = Cell(mapped.X, mapped.Y);
            var found = false;
            for (long dx = -1; dx <= 1 && !found; dx++)
                for (long dy = -1; dy <= 1 && !found; dy++)
                    foreach (var scene in lookup[(cx + dx, cy + dy)])
                    {
                        var ddx = scene.Pt.X - mapped.X;
                        var ddy = scene.Pt.Y - mapped.Y;
                        if (ddx * ddx + ddy * ddy <= thresholdSquared) { found = true; break; }
                    }
            if (found) repeatable++;
        }
        return repeatable / (double)templateKeypoints.Length;
    }

    /// <summary>把 2x3 仿射补成 3x3 单应，保证下游只有一种矩阵形状。</summary>
    private static double[]? ReadMatrix(Mat model)
    {
        var values = new double[9];
        values[6] = 0;
        values[7] = 0;
        values[8] = 1;
        if (model.Rows == 2 && model.Cols == 3)
        {
            for (var row = 0; row < 2; row++)
                for (var column = 0; column < 3; column++)
                    values[row * 3 + column] = model.At<double>(row, column);
        }
        else if (model.Rows == 3 && model.Cols == 3)
        {
            for (var row = 0; row < 3; row++)
                for (var column = 0; column < 3; column++)
                    values[row * 3 + column] = model.At<double>(row, column);
        }
        else
        {
            return null;
        }

        return values.Any(value => !double.IsFinite(value)) ? null : values;
    }

    private static VisionPoint2D MapPoint(double[] matrix, double x, double y)
    {
        var denominator = matrix[6] * x + matrix[7] * y + matrix[8];
        if (Math.Abs(denominator) < 1e-12)
            return new VisionPoint2D(double.NaN, double.NaN);
        return new VisionPoint2D(
            (matrix[0] * x + matrix[1] * y + matrix[2]) / denominator,
            (matrix[3] * x + matrix[4] * y + matrix[5]) / denominator);
    }

    private static double[] Identity3x3() => [1, 0, 0, 0, 1, 0, 0, 0, 1];

    private static double Square(double value) => value * value;

    private static double NormalizeAngle(double degrees)
    {
        var normalized = degrees % 360.0;
        if (normalized <= -180.0) normalized += 360.0;
        if (normalized > 180.0) normalized -= 360.0;
        return normalized;
    }

    private static double PolygonArea(IReadOnlyList<VisionPoint2D> points)
    {
        var sum = 0d;
        for (var index = 0; index < points.Count; index++)
        {
            var next = (index + 1) % points.Count;
            sum += points[index].X * points[next].Y - points[next].X * points[index].Y;
        }
        return Math.Abs(sum) / 2;
    }

    private static double PolygonPerimeter(IReadOnlyList<VisionPoint2D> points)
    {
        var sum = 0d;
        for (var index = 0; index < points.Count; index++)
        {
            var next = (index + 1) % points.Count;
            sum += Math.Sqrt(Square(points[next].X - points[index].X) + Square(points[next].Y - points[index].Y));
        }
        return sum;
    }

    /// <summary>叠加图：每个目标的内点（绿点）+ 模板投影四边形（绿框）+ 中心十字（黄）+ 判定文本。</summary>
    internal static VisionImage BuildOverlayImage(Mat scene, MatchOutcome outcome, CancellationToken cancellationToken)
        => BuildOverlayImage(scene, [outcome], cancellationToken);

    /// <summary>多目标叠加图（2026-12-18）：逐目标画内点/四边形/中心，多个目标时标签带序号。</summary>
    internal static VisionImage BuildOverlayImage(Mat scene, IReadOnlyList<MatchOutcome> outcomes, CancellationToken cancellationToken,
        IReadOnlyList<KeyPoint>? sceneKeypoints = null, IReadOnlyList<KeyPoint>? templateKeypoints = null)
    {
        Mat? overlay = new Mat();
        using var displaySource = new Mat();
        var display = scene;
        if (scene.Depth() == MatType.CV_16U)
        {
            // 叠加层必须画在 8 位图上：PutText/Polylines 不接受 16U。
            scene.ConvertTo(displaySource, MatType.CV_8U, 1d / 257d);
            display = displaySource;
        }
        try
        {
            switch (display.Channels())
            {
                case 1: Cv2.CvtColor(display, overlay, ColorConversionCodes.GRAY2BGR); break;
                case 4: Cv2.CvtColor(display, overlay, ColorConversionCodes.BGRA2BGR); break;
                default: display.CopyTo(overlay); break;
            }

            // 特征点可视化：场景关键点（蓝）与各目标投影后的模板关键点（青），内点（绿）最后绘制保证可见。
            if (sceneKeypoints is not null)
            {
                var drawnSceneKeypoints = 0;
                foreach (var keypoint in sceneKeypoints)
                {
                    if (drawnSceneKeypoints++ >= 800) break;
                    if (!double.IsFinite(keypoint.Pt.X) || !double.IsFinite(keypoint.Pt.Y)) continue;
                    Cv2.Circle(overlay, new Point((int)Math.Round(keypoint.Pt.X), (int)Math.Round(keypoint.Pt.Y)),
                        1, new Scalar(255, 170, 0), -1);
                }
            }
            for (var targetIndex = 0; targetIndex < outcomes.Count; targetIndex++)
            {
                var outcome = outcomes[targetIndex];
                if (templateKeypoints is not null && outcome.HasGeometry)
                {
                    var drawnTemplateKeypoints = 0;
                    foreach (var keypoint in templateKeypoints)
                    {
                        if (drawnTemplateKeypoints++ >= 300) break;
                        var mapped = MapPoint(outcome.Matrix, keypoint.Pt.X, keypoint.Pt.Y);
                        if (!double.IsFinite(mapped.X) || !double.IsFinite(mapped.Y)) continue;
                        Cv2.Circle(overlay, new Point((int)Math.Round(mapped.X), (int)Math.Round(mapped.Y)),
                            1, new Scalar(255, 255, 0), -1);
                    }
                }
                var drawn = 0;
                foreach (var point in outcome.InlierScenePoints)
                {
                    if (drawn++ >= MaxOverlayInliers) break;
                    if (drawn % 32 == 0) cancellationToken.ThrowIfCancellationRequested();
                    if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) continue;
                    Cv2.Circle(overlay, new Point((int)Math.Round(point.X), (int)Math.Round(point.Y)), 2, Scalar.LimeGreen, -1);
                }

                if (!outcome.HasGeometry || outcome.Quad.Count < 4) continue;
                // 画真实投影四边形（不是外接矩形）：旋转来料用外接框会看不出真实朝向。
                var quad = outcome.Quad
                    .Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y)))
                    .ToArray();
                Cv2.Polylines(overlay, new[] { quad }, true, Scalar.LimeGreen, 2);
                if (double.IsFinite(outcome.Center.X) && double.IsFinite(outcome.Center.Y))
                {
                    var cx = (int)Math.Round(outcome.Center.X);
                    var cy = (int)Math.Round(outcome.Center.Y);
                    Cv2.DrawMarker(overlay, new Point(cx, cy), Scalar.Yellow, MarkerTypes.Cross, 12, 1);
                    var prefix = outcomes.Count > 1 ? $"#{targetIndex} " : "";
                    var label = FormattableString.Invariant(
                        $"{prefix}{(outcome.Found ? "OK" : "NG")} inl={outcome.InlierCount}/{outcome.MatchCount} a={outcome.AngleDeg:0.0} s={outcome.Scale:0.000} rep={outcome.Repeatability:0.00}");
                    Cv2.PutText(overlay, label, new Point(Math.Max(0, cx - 90), Math.Max(12, cy - 12)),
                        HersheyFonts.HersheySimplex, 0.5, Scalar.Yellow, 1);
                }
            }

            var image = VisionImage.Own(overlay);
            overlay = null;
            return image;
        }
        catch
        {
            overlay?.Dispose();
            throw;
        }
    }
}
