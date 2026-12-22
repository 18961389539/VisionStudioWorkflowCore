namespace VisionStudio.Optimization;

public sealed record RoiBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);

    public bool IsWithinBounds(int imageWidth, int imageHeight, RoiBox? validRegion = null)
    {
        if (Width <= 0 || Height <= 0) return false;
        if (X < 0 || Y < 0 || Right > imageWidth || Bottom > imageHeight) return false;
        if (validRegion is not null)
        {
            if (X < validRegion.X || Y < validRegion.Y || Right > validRegion.Right || Bottom > validRegion.Bottom)
                return false;
        }
        return true;
    }

    public double IntersectionArea(RoiBox other)
    {
        var x1 = Math.Max(X, other.X);
        var y1 = Math.Max(Y, other.Y);
        var x2 = Math.Min(Right, other.Right);
        var y2 = Math.Min(Bottom, other.Bottom);
        return x2 > x1 && y2 > y1 ? (x2 - x1) * (y2 - y1) : 0;
    }

    public double OverlapRatioOfSelf(RoiBox other)
        => Area > 0 ? IntersectionArea(other) / Area : 0;
}

public enum CaliperDirection
{
    Horizontal,
    Vertical,
    RadialInward,
    RadialOutward
}

public sealed record RoiDatasetSample(
    string SampleId,
    RoiBox TargetRegion,
    IReadOnlyList<RoiBox>? GlareZones = null,
    IReadOnlyList<RoiBox>? DistractorEdgeZones = null,
    double EdgeContrast = 0.85,
    double DominantEdgeAngleDeg = 0.0,
    double ShiftX = 0.0,
    double ShiftY = 0.0,
    bool IsCircularTarget = false);

public sealed record RoiCandidateEvaluation(
    string CandidateId,
    RoiBox Roi,
    CaliperDirection RecommendedCaliperDirection,
    double RecommendedSearchWidthPx,
    RoiBox RecommendedTemplateRegion,
    bool OutOfBounds,
    bool EligibleForRecommendation,
    double TargetCoverage,
    double BackgroundInterference,
    double EdgeQuality,
    double PositionTolerance,
    double DetectionSuccessRate,
    double MeasurementRepeatability,
    double AverageCycleTimeMs,
    double Score,
    IReadOnlyList<string> Notes)
{
    /// <summary>桥接现有优化框架，可直接参与 Pareto 前沿与排序。</summary>
    public OptimizationTrial ToOptimizationTrial(int sampleCount)
    {
        var successCount = (int)Math.Round(DetectionSuccessRate * sampleCount);
        var failCount = Math.Max(0, sampleCount - successCount);
        return new OptimizationTrial(
            CandidateId: CandidateId,
            FalseNegatives: failCount / 2,
            FalsePositives: failCount - failCount / 2,
            TruePositives: successCount / 2,
            TrueNegatives: successCount - successCount / 2,
            MeasurementStdDevPx: MeasurementRepeatability,
            CycleTimeMs: AverageCycleTimeMs,
            P95CycleTimeMs: AverageCycleTimeMs * 1.15,
            P99CycleTimeMs: AverageCycleTimeMs * 1.25,
            PositiveSamples: (successCount / 2) + (failCount / 2),
            NegativeSamples: (successCount - successCount / 2) + (failCount - failCount / 2),
            ValidationSampleCount: sampleCount);
    }
}

public sealed record RoiOptimizationRequest(
    int ImageWidth,
    int ImageHeight,
    IReadOnlyList<RoiDatasetSample> Samples,
    RoiBox? ValidRegion = null,
    IReadOnlyList<RoiBox>? ExplicitCandidates = null,
    double MinTargetCoverage = 0.85,
    double MaxBackgroundInterference = 0.25);

public sealed record RoiOptimizationResult(
    RoiCandidateEvaluation? Recommended,
    IReadOnlyList<RoiCandidateEvaluation> Candidates,
    IReadOnlyList<string> ParetoFrontCandidateIds,
    string Summary);

/// <summary>
/// AI 自动寻找最优 ROI 引擎：
/// - 自动基于全数据集目标包围盒、位移漂移、反光区与干扰边缘生成候选 ROI；
/// - 检测 ROI 是否超出图像/有效区域边界；
/// - 推荐卡尺方向、搜索宽度与稳定模板区域；
/// - 基于目标覆盖率、背景干扰、边缘质量、位置容忍度、检测成功率、测量重复性与耗时综合评分，并接入 Pareto 前沿。
/// </summary>
public static class RoiOptimizationService
{
    public static RoiOptimizationResult Optimize(RoiOptimizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ImageWidth <= 0 || request.ImageHeight <= 0)
            throw new ArgumentException("ImageWidth and ImageHeight must be positive.");
        if (request.Samples is not { Count: > 0 })
            throw new ArgumentException("At least one RoiDatasetSample is required.");

        var samples = request.Samples;
        var candidates = BuildCandidates(request);
        var evaluations = new List<RoiCandidateEvaluation>(candidates.Count);

        for (var i = 0; i < candidates.Count; i++)
        {
            evaluations.Add(EvaluateCandidate($"roi-{i + 1:D3}", candidates[i], request));
        }

        var usable = evaluations.Where(e => e.EligibleForRecommendation).ToArray();
        var paretoIds = ParetoFrontSelector.Select(
            usable.Select(e => new ParetoPoint(
                e.CandidateId,
                1.0 - e.DetectionSuccessRate,
                e.BackgroundInterference,
                e.AverageCycleTimeMs,
                e.MeasurementRepeatability)));

        var recommended = evaluations
            .Where(e => e.EligibleForRecommendation)
            .OrderByDescending(e => e.Score)
            .ThenBy(e => e.CandidateId, StringComparer.Ordinal)
            .FirstOrDefault();

        var summary = recommended is null
            ? $"未能找到满足边界与约束（覆盖率>={request.MinTargetCoverage:P0}、干扰<={request.MaxBackgroundInterference:P0}）的最优 ROI（共评估 {evaluations.Count} 个候选）。"
            : $"推荐 {recommended.CandidateId}：ROI=({recommended.Roi.X:0.#},{recommended.Roi.Y:0.#},{recommended.Roi.Width:0.#},{recommended.Roi.Height:0.#})，"
              + $"卡尺方向={recommended.RecommendedCaliperDirection}，搜索宽度={recommended.RecommendedSearchWidthPx:0.#}px，"
              + $"覆盖率={recommended.TargetCoverage:P1}，干扰={recommended.BackgroundInterference:P1}，稳定性={recommended.PositionTolerance:P1}，综合评分={recommended.Score:0.###}。";

        return new RoiOptimizationResult(
            recommended,
            evaluations.OrderByDescending(e => e.EligibleForRecommendation).ThenByDescending(e => e.Score).ToArray(),
            paretoIds,
            summary);
    }

    private static List<RoiBox> BuildCandidates(RoiOptimizationRequest request)
    {
        var list = new List<RoiBox>();
        if (request.ExplicitCandidates is { Count: > 0 })
            list.AddRange(request.ExplicitCandidates);

        var samples = request.Samples;
        var minX = samples.Min(s => s.TargetRegion.X);
        var minY = samples.Min(s => s.TargetRegion.Y);
        var maxR = samples.Max(s => s.TargetRegion.Right);
        var maxB = samples.Max(s => s.TargetRegion.Bottom);
        var unionBox = new RoiBox(minX, minY, maxR - minX, maxB - minY);

        var maxShiftX = samples.Max(s => Math.Abs(s.ShiftX));
        var maxShiftY = samples.Max(s => Math.Abs(s.ShiftY));
        var margins = new[] { 0.0, Math.Max(8.0, Math.Max(maxShiftX, maxShiftY) + 6.0), 20.0, 40.0 };
        foreach (var margin in margins)
        {
            var x = Math.Max(0, unionBox.X - margin);
            var y = Math.Max(0, unionBox.Y - margin);
            var r = Math.Min(request.ImageWidth, unionBox.Right + margin);
            var b = Math.Min(request.ImageHeight, unionBox.Bottom + margin);
            list.Add(new RoiBox(x, y, Math.Max(1, r - x), Math.Max(1, b - y)));
        }

        // 若存在反光或干扰区域，生成向安全方向裁剪后的候选 ROI（自动避开反光与干扰边缘）
        var hazards = samples
            .SelectMany(s => (s.GlareZones ?? []).Concat(s.DistractorEdgeZones ?? []))
            .ToArray();
        foreach (var hazard in hazards.Take(8))
        {
            // 尝试在干扰区左/右/上/下裁剪出安全子区域
            if (hazard.X > unionBox.X && hazard.X < unionBox.Right)
                list.Add(new RoiBox(unionBox.X, unionBox.Y, Math.Max(1, hazard.X - unionBox.X - 2), unionBox.Height));
            if (hazard.Right > unionBox.X && hazard.Right < unionBox.Right)
                list.Add(new RoiBox(hazard.Right + 2, unionBox.Y, Math.Max(1, unionBox.Right - hazard.Right - 2), unionBox.Height));
            if (hazard.Y > unionBox.Y && hazard.Y < unionBox.Bottom)
                list.Add(new RoiBox(unionBox.X, unionBox.Y, unionBox.Width, Math.Max(1, hazard.Y - unionBox.Y - 2)));
            if (hazard.Bottom > unionBox.Y && hazard.Bottom < unionBox.Bottom)
                list.Add(new RoiBox(unionBox.X, hazard.Bottom + 2, unionBox.Width, Math.Max(1, unionBox.Bottom - hazard.Bottom - 2)));
        }

        return list
            .Where(b => b.Width > 0 && b.Height > 0)
            .DistinctBy(b => (Math.Round(b.X, 1), Math.Round(b.Y, 1), Math.Round(b.Width, 1), Math.Round(b.Height, 1)))
            .ToList();
    }

    private static RoiCandidateEvaluation EvaluateCandidate(string id, RoiBox roi, RoiOptimizationRequest request)
    {
        var outOfBounds = !roi.IsWithinBounds(request.ImageWidth, request.ImageHeight, request.ValidRegion);
        var samples = request.Samples;

        double sumCoverage = 0, sumGlare = 0, sumDistractor = 0, sumEdge = 0, sumTolerance = 0;
        var successCount = 0;
        var areaVariations = new List<double>(samples.Count);

        foreach (var sample in samples)
        {
            var target = sample.TargetRegion;
            var coverage = target.Area > 0 ? roi.IntersectionArea(target) / target.Area : 0;
            sumCoverage += coverage;

            var glareOverlap = (sample.GlareZones ?? []).Sum(g => roi.OverlapRatioOfSelf(g));
            var distractorOverlap = (sample.DistractorEdgeZones ?? []).Sum(d => roi.OverlapRatioOfSelf(d));
            glareOverlap = Math.Min(1.0, glareOverlap);
            distractorOverlap = Math.Min(1.0, distractorOverlap);
            sumGlare += glareOverlap;
            sumDistractor += distractorOverlap;

            var edgeQuality = Math.Clamp(sample.EdgeContrast * (1.0 - distractorOverlap * 0.7) * (1.0 - glareOverlap * 0.5), 0, 1);
            sumEdge += edgeQuality;

            // 位移容忍度：目标按样本 Shift 偏移后仍被 ROI 覆盖的比例
            var shifted = new RoiBox(target.X + sample.ShiftX, target.Y + sample.ShiftY, target.Width, target.Height);
            var tol = shifted.Area > 0 ? roi.IntersectionArea(shifted) / shifted.Area : 0;
            sumTolerance += tol;

            var sampleSucceeded = !outOfBounds && coverage >= request.MinTargetCoverage && glareOverlap + distractorOverlap <= request.MaxBackgroundInterference;
            if (sampleSucceeded) successCount++;
            areaVariations.Add(coverage * 100.0);
        }

        var n = samples.Count;
        var avgCoverage = sumCoverage / n;
        var avgInterference = Math.Min(1.0, (sumGlare + sumDistractor) / n);
        var avgEdge = sumEdge / n;
        var avgTolerance = sumTolerance / n;
        var successRate = (double)successCount / n;
        var repeatability = StdDev(areaVariations);
        var avgCycleMs = 2.0 + roi.Area / 50_000.0;

        var caliperDirection = RecommendCaliperDirection(samples, roi);
        var maxShift = samples.Max(s => Math.Max(Math.Abs(s.ShiftX), Math.Abs(s.ShiftY)));
        var searchWidth = Math.Max(12.0, Math.Ceiling((maxShift + 8.0) * 2.0));
        var templateRegion = RecommendTemplateRegion(roi, samples);

        var eligible = !outOfBounds
            && avgCoverage >= request.MinTargetCoverage
            && avgInterference <= request.MaxBackgroundInterference;

        var score = outOfBounds
            ? 0.0
            : (avgCoverage * 0.25)
              + ((1.0 - avgInterference) * 0.20)
              + (avgEdge * 0.15)
              + (avgTolerance * 0.15)
              + (successRate * 0.15)
              + (Math.Max(0, 1.0 - repeatability / 20.0) * 0.05)
              + (Math.Max(0, 1.0 - avgCycleMs / 50.0) * 0.05);

        var notes = new List<string>();
        if (outOfBounds) notes.Add("ROI 超出图像或有效区域边界，禁止推荐。");
        if (avgCoverage < request.MinTargetCoverage) notes.Add($"目标覆盖率 {avgCoverage:P1} 低于要求 {request.MinTargetCoverage:P1}。");
        if (avgInterference > request.MaxBackgroundInterference) notes.Add($"背景干扰 {avgInterference:P1} 超过上限 {request.MaxBackgroundInterference:P1}。");

        return new RoiCandidateEvaluation(
            CandidateId: id,
            Roi: roi,
            RecommendedCaliperDirection: caliperDirection,
            RecommendedSearchWidthPx: searchWidth,
            RecommendedTemplateRegion: templateRegion,
            OutOfBounds: outOfBounds,
            EligibleForRecommendation: eligible,
            TargetCoverage: avgCoverage,
            BackgroundInterference: avgInterference,
            EdgeQuality: avgEdge,
            PositionTolerance: avgTolerance,
            DetectionSuccessRate: successRate,
            MeasurementRepeatability: repeatability,
            AverageCycleTimeMs: avgCycleMs,
            Score: Math.Round(score, 4),
            Notes: notes);
    }

    private static CaliperDirection RecommendCaliperDirection(IReadOnlyList<RoiDatasetSample> samples, RoiBox roi)
    {
        if (samples.Any(s => s.IsCircularTarget))
            return CaliperDirection.RadialInward;
        var avgAngle = samples.Average(s => Math.Abs(s.DominantEdgeAngleDeg % 180.0));
        return (avgAngle >= 45.0 && avgAngle <= 135.0) ? CaliperDirection.Horizontal : CaliperDirection.Vertical;
    }

    private static RoiBox RecommendTemplateRegion(RoiBox roi, IReadOnlyList<RoiDatasetSample> samples)
    {
        // 在 ROI 内部取中心 70% 稳定特征区作为推荐模板区域
        var insetX = roi.Width * 0.15;
        var insetY = roi.Height * 0.15;
        return new RoiBox(
            Math.Round(roi.X + insetX, 1),
            Math.Round(roi.Y + insetY, 1),
            Math.Round(Math.Max(4, roi.Width * 0.70), 1),
            Math.Round(Math.Max(4, roi.Height * 0.70), 1));
    }

    private static double StdDev(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return 0;
        var mean = values.Average();
        var sum = values.Sum(v => (v - mean) * (v - mean));
        return Math.Sqrt(sum / (values.Count - 1));
    }
}
