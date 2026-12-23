using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

/// <summary>
/// defect.scratch 的检测核心：背景去除、多尺度线增强、方向滤波、双阈值滞后连接、
/// 中心线与宽度测量、纹理抑制分类与严重度评分。几何量单位为像素；
/// depthProxy 明确是灰度/对比度代理值，不是物理深度。
/// </summary>
public static partial class ScratchDetection
{
    public sealed record Options
    {
        public double Sigma { get; init; } = 1.5;
        public double LowThreshold { get; init; } = 3;
        public double HighThreshold { get; init; } = 8;
        public double MinLength { get; init; } = 10;
        public double MinScratchWidth { get; init; } = 1;
        public double MaxScratchWidth { get; init; } = 12;
        public int ScaleCount { get; init; } = 4;
        public string Polarity { get; init; } = "both";
        public string OrientationMode { get; init; } = "full";
        public double OrientationStartDeg { get; init; }
        public double OrientationEndDeg { get; init; } = 180;
        public double OrientationStepDeg { get; init; } = 10;
        public string EnhanceMethod { get; init; } = "hessian";
        public int BackgroundKernel { get; init; } = 31;
        public bool ContrastNormalize { get; init; }
        public double SaturationThreshold { get; init; } = 250;
        public bool Hysteresis { get; init; } = true;
        public double BridgeGapPx { get; init; } = 5;
        public double DirectionToleranceDeg { get; init; } = 30;
        public double MinAspectRatio { get; init; } = 3;
        public double MinLinearity { get; init; } = 0.35;
        public double MinWidthStability { get; init; }
        public double MinConfidence { get; init; } = 0.25;
        public bool SuppressNonScratch { get; init; } = true;
        public double EdgeMarginPx { get; init; }
        public double CriticalRegionWeight { get; init; } = 1.5;
        public double MajorScore { get; init; } = 0.35;
        public double CriticalScore { get; init; } = 0.65;
        public double GuardBandRatio { get; init; } = 0.1;
        public bool SubpixelWidth { get; init; } = true;
        public double MinSpurLengthPx { get; init; } = 3;
        public double TextureDirectionDeg { get; init; } = -1;
        public double TextureDirectionToleranceDeg { get; init; } = 10;
        public double MaxStepEdgeRatio { get; init; }
        public int MaxDefects { get; init; } = 1000;
    }

    public sealed record Point(double X, double Y);

    public sealed class Measurement
    {
        public int ScratchId { get; set; }
        public string Classification { get; set; } = "unknown";
        public string Polarity { get; set; } = "dark";
        public Point StartPoint { get; set; } = new(0, 0);
        public Point EndPoint { get; set; } = new(0, 0);
        public Point CenterPoint { get; set; } = new(0, 0);
        public double Length { get; set; }
        public double MeanWidth { get; set; }
        public double MaxWidth { get; set; }
        public double Area { get; set; }
        public double DepthProxy { get; set; }
        public double OrientationDeg { get; set; }
        public double OrientationSpreadDeg { get; set; }
        public double DirectionConfidence { get; set; }
        public double Contrast { get; set; }
        public double Elongation { get; set; }
        public double Linearity { get; set; }
        public double FillRatio { get; set; }
        public double WidthStability { get; set; }
        public double Continuity { get; set; }
        public int BranchCount { get; set; }
        public double StepEdgeRatio { get; set; }
        public double Curvature { get; set; }
        public double Confidence { get; set; }
        public double SeverityScore { get; set; }
        public double ScratchScore { get; set; }
        public string Severity { get; set; } = "minor";
        public string Status { get; set; } = "fail";
        public bool InCriticalRegion { get; set; }
        public string SourceRegion { get; set; } = "normal";
        public double LengthUncertainty { get; set; }
        public double WidthUncertainty { get; set; }
        public double PositionUncertainty { get; set; }
        public double ContrastUncertainty { get; set; }
        public string RejectionReason { get; set; } = "";
        public double[] WidthProfile { get; set; } = [];
        public IReadOnlyList<Point> Centerline { get; set; } = [];
    }

    public sealed record DetectionResult(
        IReadOnlyList<Measurement> Accepted,
        IReadOnlyList<Measurement> AllCandidates,
        IReadOnlyList<Measurement> MeasuredCandidates,
        float[] ResponseMap,
        double MaxResponse,
        double SaturatedPixelRatio,
        long SaturatedPixelCount,
        string Verdict,
        int ConnectedComponentsBeforeBridge,
        int BridgedGapCount,
        double MaxContrast,
        byte[] BinaryMask,
        byte[] BridgedMask,
        int[] ComponentLabels,
        int ComponentCountAfterBridge,
        int WeakPixelCount,
        int StrongPixelCount,
        int HysteresisPixelCount,
        int MeasuredCandidateCount,
        int BelowMinLengthCount,
        IReadOnlyDictionary<string, int> RejectionCounts);

    public static DetectionResult Detect(
        byte[] pixels, int width, int height, Options options,
        bool[]? criticalMask = null, bool[]? excludedMask = null, CancellationToken cancellationToken = default)
        => Detect(pixels, width, height, options, criticalMask, excludedMask, null, cancellationToken);

    public static DetectionResult Detect(
        byte[] pixels, int width, int height, Options options,
        bool[]? criticalMask, bool[]? excludedMask, byte[]? referencePixels, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (width < 3 || height < 3 || pixels.Length != checked(width * height))
            throw new InvalidOperationException("Scratch detection requires a non-empty image with matching dimensions.");
        Validate(options);
        var length = pixels.Length;
        var source = new float[length];
        for (var i = 0; i < length; i++) source[i] = pixels[i];

        // 反光/过曝屏蔽：饱和像素不参与响应与连通，避免把高光边缘当成白划痕。
        var saturated = new bool[length];
        var saturationThreshold = options.SaturationThreshold > 0 ? options.SaturationThreshold : 256;
        long saturatedCount = 0;
        for (var i = 0; i < length; i++)
            if (source[i] >= saturationThreshold) { saturated[i] = true; saturatedCount++; }
        if (saturatedCount == 0) saturated = new bool[length];
        var saturatedRatio = length > 0 ? (double)saturatedCount / length : 0;

        var scales = BuildScales(options);
        var polarities = options.Polarity switch
        {
            "dark" => new[] { "dark" },
            "bright" => new[] { "bright" },
            _ => new[] { "dark", "bright" }
        };
        var combinedResponse = new float[length];
        var orientationMap = new double[length];
        var polarityMap = new byte[length];
        var darkResidual = new float[length];
        var brightResidual = new float[length];
        var orientationAllowed = BuildOrientationPredicate(options);

        if (options.EnhanceMethod == "referencediff" && (referencePixels is null || referencePixels.Length != length))
            throw new InvalidOperationException("defect.scratch enhanceMethod=referenceDiff requires a matching referenceImage.");

        foreach (var polarity in polarities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var residual = options.EnhanceMethod == "referencediff"
                ? BuildReferenceDifferenceResidual(source, referencePixels!, width, height, polarity, options, saturated, excludedMask, cancellationToken)
                : BuildResidual(source, width, height, polarity, options, saturated, excludedMask, cancellationToken);
            if (polarity == "dark") Array.Copy(residual, darkResidual, length);
            else Array.Copy(residual, brightResidual, length);
            var (response, orientation) = Enhance(residual, width, height, scales, options, orientationAllowed, cancellationToken);
            var polarityCode = (byte)(polarity == "dark" ? 1 : 2);
            for (var i = 0; i < length; i++)
            {
                if (response[i] <= combinedResponse[i]) continue;
                combinedResponse[i] = response[i];
                orientationMap[i] = orientation[i];
                polarityMap[i] = polarityCode;
            }
        }
        if (excludedMask is not null)
            for (var i = 0; i < length; i++) if (excludedMask[i]) combinedResponse[i] = 0;
        for (var i = 0; i < length; i++) if (saturated[i]) combinedResponse[i] = 0;

        var maxResponse = 0d;
        for (var i = 0; i < length; i++) if (combinedResponse[i] > maxResponse) maxResponse = combinedResponse[i];

        // 双阈值：弱阈值连通 + 强阈值种子（滞后连接），保留被噪声打断但存在强响应的长线。
        var strongThreshold = options.HighThreshold;
        var weakThreshold = options.Hysteresis ? Math.Min(options.LowThreshold, options.HighThreshold) : strongThreshold;
        var weakMask = new byte[length];
        var strongMask = new byte[length];
        var weakPixelCount = 0;
        var strongPixelCount = 0;
        for (var i = 0; i < length; i++)
        {
            if (combinedResponse[i] >= weakThreshold)
            {
                weakMask[i] = 255;
                weakPixelCount++;
            }
            if (combinedResponse[i] >= strongThreshold)
            {
                strongMask[i] = 255;
                strongPixelCount++;
            }
        }
        var hysteresisMask = HysteresisFilter(weakMask, strongMask, width, height, cancellationToken);
        var hysteresisPixelCount = 0;
        for (var i = 0; i < length; i++)
            if (hysteresisMask[i] != 0) hysteresisPixelCount++;
        var componentsBefore = CountComponents(hysteresisMask, width, height);
        var (mask, skeleton, gapCount) = BridgeGaps(hysteresisMask, width, height, options, cancellationToken);

        var labels = new int[length];
        var componentCount = LabelComponents(mask, labels, width, height);
        var componentPixels = new List<int>[componentCount];
        for (var c = 0; c < componentCount; c++) componentPixels[c] = [];
        for (var i = 0; i < length; i++) if (labels[i] > 0) componentPixels[labels[i] - 1].Add(i);
        var saturatedDilated = DilateBool(saturated, width, height, 2);

        var candidates = new List<Measurement>();
        for (var c = 0; c < componentCount; c++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (componentPixels[c].Count == 0) continue;
            AnalyzeComponent(componentPixels[c], labels, c + 1, pixels, width, height,
                combinedResponse, polarityMap, darkResidual, brightResidual,
                skeleton, saturated, saturatedDilated, criticalMask, options, candidates, cancellationToken);
            if (candidates.Count >= options.MaxDefects * 4) break;
        }
        foreach (var candidate in candidates) Finalize(candidate, options);

        var measuredCandidateCount = candidates.Count;
        var belowMinLengthCount = candidates.Count(item => item.Length < options.MinLength);
        foreach (var candidate in candidates)
            if (candidate.Length < options.MinLength)
                candidate.RejectionReason = "belowMinLength";
        var allCandidates = candidates.Where(item => item.Length >= options.MinLength).ToList();
        var rejectionCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (belowMinLengthCount > 0)
            rejectionCounts["belowMinLength"] = belowMinLengthCount;
        foreach (var candidate in allCandidates)
        {
            var acceptedByRule = !options.SuppressNonScratch ||
                candidate.Classification == "scratch" ||
                candidate.Classification == "unknown" && candidate.Confidence >= options.MinConfidence;
            if (acceptedByRule)
            {
                candidate.RejectionReason = "accepted";
                continue;
            }
            var reason = "classification:" + candidate.Classification;
            candidate.RejectionReason = reason;
            rejectionCounts[reason] = rejectionCounts.GetValueOrDefault(reason) + 1;
        }
        IEnumerable<Measurement> acceptedQuery = allCandidates;
        if (options.SuppressNonScratch)
            acceptedQuery = acceptedQuery.Where(item => item.Classification == "scratch" ||
                item.Classification == "unknown" && item.Confidence >= options.MinConfidence);
        var accepted = acceptedQuery
            .OrderByDescending(item => SeverityRank(item.Severity))
            .ThenByDescending(item => item.Length)
            .ThenBy(item => item.StartPoint.Y)
            .ThenBy(item => item.StartPoint.X)
            .Take(options.MaxDefects)
            .ToList();
        for (var i = 0; i < accepted.Count; i++) accepted[i].ScratchId = i;
        var maxContrast = accepted.Count > 0 ? accepted.Max(item => item.Contrast) : 0;

        var verdict = accepted.Any(item => item.Status == "fail") ? "fail"
            : accepted.Any(item => item.Status == "uncertain") ? "uncertain" : "pass";
        return new DetectionResult(
            accepted,
            allCandidates,
            candidates,
            combinedResponse,
            maxResponse,
            saturatedRatio,
            saturatedCount,
            verdict,
            componentsBefore,
            gapCount,
            maxContrast,
            hysteresisMask,
            mask,
            labels,
            componentCount,
            weakPixelCount,
            strongPixelCount,
            hysteresisPixelCount,
            measuredCandidateCount,
            belowMinLengthCount,
            rejectionCounts);
    }

    private static void Validate(Options options)
    {
        static void Positive(double value, string name)
        {
            if (!double.IsFinite(value) || value <= 0)
                throw new InvalidOperationException($"defect.scratch {name} must be finite and greater than zero.");
        }
        Positive(options.MinLength, "minLength");
        Positive(options.MinScratchWidth, "minScratchWidth");
        Positive(options.MaxScratchWidth, "maxScratchWidth");
        Positive(options.LowThreshold, "low");
        Positive(options.HighThreshold, "high");
        if (options.LowThreshold > options.HighThreshold)
            throw new InvalidOperationException("defect.scratch low must not exceed high.");
        if (options.MinScratchWidth > options.MaxScratchWidth)
            throw new InvalidOperationException("defect.scratch minScratchWidth must not exceed maxScratchWidth.");
        if (options.ScaleCount is < 1 or > 12)
            throw new InvalidOperationException("defect.scratch scaleCount must be within 1..12.");
        if (options.Polarity is not ("dark" or "bright" or "both"))
            throw new InvalidOperationException("defect.scratch polarity must be dark, bright or both.");
        if (options.OrientationMode is not ("full" or "range"))
            throw new InvalidOperationException("defect.scratch orientationMode must be full or range.");
        if (options.EnhanceMethod is not ("hessian" or "tophat" or "log" or "blackhat" or "gabor" or "morphological" or "referencediff"))
            throw new InvalidOperationException("defect.scratch enhanceMethod must be hessian, tophat, log, blackhat, gabor, morphological, or referenceDiff.");
        if (options.OrientationStepDeg is < 1 or > 90)
            throw new InvalidOperationException("defect.scratch orientationStepDeg must be within 1..90.");
        if (options.OrientationStartDeg is < 0 or > 180 || options.OrientationEndDeg is < 0 or > 180)
            throw new InvalidOperationException("defect.scratch orientation range must be within 0..180 degrees.");
        if (options.MajorScore < 0 || options.CriticalScore <= options.MajorScore || options.CriticalScore > 1.5)
            throw new InvalidOperationException("defect.scratch severity thresholds must satisfy 0 <= majorScore < criticalScore <= 1.5.");
        if (options.GuardBandRatio is < 0 or > 0.5)
            throw new InvalidOperationException("defect.scratch guardBandRatio must be within 0..0.5.");
        if (options.MinAspectRatio < 1)
            throw new InvalidOperationException("defect.scratch minAspectRatio must be >= 1.");
        if (options.MinLinearity is < 0 or > 1)
            throw new InvalidOperationException("defect.scratch minLinearity must be within 0..1.");
        if (options.MinWidthStability is < 0 or > 1)
            throw new InvalidOperationException("defect.scratch minWidthStability must be within 0..1.");
        if (options.MinConfidence is < 0 or > 1)
            throw new InvalidOperationException("defect.scratch minConfidence must be within 0..1.");
        if (options.BridgeGapPx < 0 || options.DirectionToleranceDeg is < 0 or > 90)
            throw new InvalidOperationException("defect.scratch bridge/direction parameters are out of range.");
        if (options.BackgroundKernel < 0 || options.EdgeMarginPx < 0 || options.CriticalRegionWeight < 0)
            throw new InvalidOperationException("defect.scratch background/edge/region parameters must be non-negative.");
        if (options.TextureDirectionDeg is < -1 or > 180 || options.TextureDirectionToleranceDeg is < 0 or > 90)
            throw new InvalidOperationException("defect.scratch texture direction parameters are out of range.");
        if (options.MaxDefects is < 1 or > 10_000)
            throw new InvalidOperationException("defect.scratch maxDefects must be within 1..10000.");
    }

    private static double[] BuildScales(Options options)
    {
        var count = Math.Max(1, options.ScaleCount);
        var result = new double[count];
        for (var i = 0; i < count; i++)
        {
            var t = count == 1 ? 0.5 : (double)i / (count - 1);
            var width = options.MinScratchWidth * Math.Pow(options.MaxScratchWidth / options.MinScratchWidth, t);
            // 高斯线宽与 sigma 的经验比例：sigma ≈ width / 2.3，下限 0.5 保证 1px 划痕仍有响应。
            result[i] = Math.Max(0.5, width / 2.3);
        }
        return result;
    }

    private static Func<double, bool> BuildOrientationPredicate(Options options)
    {
        if (options.OrientationMode == "full") return _ => true;
        var start = ((options.OrientationStartDeg % 180) + 180) % 180;
        var end = ((options.OrientationEndDeg % 180) + 180) % 180;
        if (options.OrientationEndDeg - options.OrientationStartDeg >= 180 || options.OrientationStartDeg == options.OrientationEndDeg)
            return _ => true;
        return angle =>
        {
            var a = ((angle % 180) + 180) % 180;
            return start <= end ? a >= start - 1e-6 && a <= end + 1e-6 : a >= start - 1e-6 || a <= end + 1e-6;
        };
    }

    private static (byte[] Mask, byte[] Skeleton, int GapCount) BridgeGaps(byte[] input, int width, int height,
        Options options, CancellationToken token)
    {
        var mask = (byte[])input.Clone();
        var skeleton = Skeletonize(mask, width, height);
        if (options.BridgeGapPx <= 0) return (mask, skeleton, 0);
        var labels = new int[mask.Length];
        LabelComponents(mask, labels, width, height);
        var endpoints = FindEndpoints(skeleton, width, height)
            .Select(point => (point.X, point.Y, Label: labels[point.Y * width + point.X]))
            .Where(item => item.Label > 0)
            .ToList();
        if (endpoints.Count < 2) return (mask, skeleton, 0);
        var directions = endpoints.Select(item => EndpointDirection(item.X, item.Y, skeleton, width, height)).ToArray();
        var used = new bool[endpoints.Count];
        var minAlignment = Math.Cos(options.DirectionToleranceDeg * Math.PI / 180.0);
        var gapCount = 0;
        for (var i = 0; i < endpoints.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (used[i]) continue;
            var best = -1; var bestDistance = double.MaxValue;
            for (var j = i + 1; j < endpoints.Count; j++)
            {
                if (used[j]) continue;
                if (endpoints[j].Label == endpoints[i].Label) continue;
                var vx = endpoints[j].X - endpoints[i].X; var vy = endpoints[j].Y - endpoints[i].Y;
                var distance = Math.Sqrt(vx * vx + vy * vy);
                if (distance > options.BridgeGapPx || distance < 1) continue;
                var ux = vx / distance; var uy = vy / distance;
                var dirA = directions[i]; var dirB = directions[j];
                // 断点连接需满足方向连续性：A 端朝外方向指向缺口并朝向 B；B 端朝外方向指向 A。
                var alignA = ux * dirA.X + uy * dirA.Y;
                var alignB = -(ux * dirB.X + uy * dirB.Y);
                if (alignA < minAlignment || alignB < minAlignment) continue;
                var cos = dirA.X * dirB.X + dirA.Y * dirB.Y;
                if (cos > -minAlignment) continue;
                if (distance < bestDistance) { best = j; bestDistance = distance; }
            }
            if (best < 0) continue;
            used[i] = true; used[best] = true;
            DrawMaskLine(mask, width, height, endpoints[i].X, endpoints[i].Y, endpoints[best].X, endpoints[best].Y);
            gapCount++;
        }
        if (gapCount > 0) skeleton = Skeletonize(mask, width, height);
        return (mask, skeleton, gapCount);
    }

    private static void Finalize(Measurement item, Options options)
    {
        var lengthScore = Math.Clamp(item.Length / Math.Max(1, options.MinLength * 5), 0, 1);
        var widthScore = Math.Clamp(item.MeanWidth / Math.Max(1, options.MaxScratchWidth * 0.5), 0, 1);
        var areaScore = Math.Clamp(Math.Sqrt(item.Area) / Math.Max(1, options.MinLength * 2), 0, 1);
        var contrastScore = Math.Clamp(item.Contrast / Math.Max(1, options.HighThreshold * 3), 0, 1);
        var score = 0.4 * lengthScore + 0.25 * widthScore + 0.15 * areaScore + 0.2 * contrastScore;
        if (item.InCriticalRegion) score *= options.CriticalRegionWeight;
        item.SeverityScore = Math.Clamp(score, 0, 1.5);
        item.Severity = item.SeverityScore >= options.CriticalScore ? "critical"
            : item.SeverityScore >= options.MajorScore ? "major" : "minor";
        var confidence = 0.35 * contrastScore + 0.25 * item.DirectionConfidence +
            0.2 * item.Linearity + 0.2 * item.WidthStability;
        item.Confidence = Math.Clamp(confidence, 0, 1);
        item.Continuity = Math.Clamp(item.Linearity * 0.6 + item.WidthStability * 0.4, 0, 1);
        item.ScratchScore = Math.Clamp(item.SeverityScore * 0.6 + item.Confidence * 0.4, 0, 1);
        var nearLength = item.Length <= options.MinLength * (1 + options.GuardBandRatio);
        var nearMajor = Math.Abs(item.SeverityScore - options.MajorScore) <= options.MajorScore * options.GuardBandRatio;
        var nearCritical = Math.Abs(item.SeverityScore - options.CriticalScore) <= options.CriticalScore * options.GuardBandRatio;
        item.Status = nearLength || nearMajor || nearCritical ? "uncertain" : "fail";
    }

    private static string Classify(Measurement item, Options options, bool touchEdge, int edgeDistance,
        bool hitReflection, bool inTextureDirection)
    {
        if (hitReflection) return "reflection";
        if (touchEdge || (options.EdgeMarginPx > 0 && edgeDistance < options.EdgeMarginPx)) return "edgeArtifact";
        if (options.MaxStepEdgeRatio > 0 && item.StepEdgeRatio > options.MaxStepEdgeRatio) return "seam";
        if (inTextureDirection) return "texture";
        var aspect = item.MeanWidth > 1e-9 ? item.Length / item.MeanWidth : item.Length;
        if (item.BranchCount >= 3 && item.Linearity < 0.55 && item.FillRatio < 0.35) return "fingerprint";
        if (item.BranchCount >= 2 && item.Curvature > 0.12 && aspect < 4.5) return "characterEdge";
        // 团状污渍的骨架常形成闭环或低方向一致性，不应仅因周长/宽度比被误判为纹理。
        if (item.FillRatio >= 0.35 && item.DirectionConfidence < 0.3 && item.Area >= 4) return "stain";
        if (item.FillRatio >= 0.35 && aspect < 2.0 && item.Area >= 4) return "stain";
        if (aspect >= options.MinAspectRatio && item.Linearity >= options.MinLinearity &&
            item.WidthStability >= options.MinWidthStability && item.DirectionConfidence >= 0.3)
            return "scratch";
        if (aspect >= options.MinAspectRatio) return "texture";
        return item.Area >= 4 ? "stain" : "unknown";
    }

    private static int SeverityRank(string severity) => severity switch { "critical" => 3, "major" => 2, _ => 1 };

    private static int MakeOdd(int value) => value % 2 == 0 ? value + 1 : value;

    private static double AngleDiff180(double a, double b)
    {
        var diff = ((a - b) % 180 + 180) % 180;
        if (diff > 90) diff -= 180;
        return diff;
    }
}
