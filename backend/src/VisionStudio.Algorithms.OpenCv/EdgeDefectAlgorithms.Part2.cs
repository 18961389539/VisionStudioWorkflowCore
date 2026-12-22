namespace VisionStudio.Algorithms;

public static partial class EdgeDefectAlgorithms
{

    private static List<SampleDiagnostic> BuildJumpDiagnostics(double[] sampleArc, Request request)
    {
        var diagnostics = new List<SampleDiagnostic>();
        var count = sampleArc.Length;
        var start = request.Closed ? 0 : 1;
        for (var index = start; index < count; index++)
        {
            var previous = index == 0 ? count - 1 : index - 1;
            var length = sampleArc[index];
            if (length <= 1e-9 || request.MaxSampleJump > 0 && length > request.MaxSampleJump)
                diagnostics.Add(new SampleDiagnostic(index, previous, length, length <= 1e-9 ? "duplicate-or-zero-length" : "jump"));
        }
        return diagnostics;
    }

    private readonly struct CurvatureSet(double[] actual, double[] reference)
    {
        public double[] Actual { get; } = actual;
        public double[] Reference { get; } = reference;
    }

    private static CurvatureSet BuildCurvature(VisionPoint2D[] actual, Projection trace, bool closed)
    {
        var count = actual.Length;
        var actualK = new double[count];
        var referenceK = new double[count];
        for (var i = 0; i < count; i++)
        {
            var previous = i - 1;
            var next = i + 1;
            if (closed) { previous = Mod(previous, count); next = Mod(next, count); }
            else if (previous < 0 || next >= count) continue;
            actualK[i] = Curvature(actual[previous], actual[i], actual[next]);
            referenceK[i] = Curvature(new VisionPoint2D(trace.RefX[previous], trace.RefY[previous]),
                new VisionPoint2D(trace.RefX[i], trace.RefY[i]), new VisionPoint2D(trace.RefX[next], trace.RefY[next]));
        }
        return new CurvatureSet(actualK, referenceK);
    }

    private static double Curvature(VisionPoint2D a, VisionPoint2D b, VisionPoint2D c)
    {
        var abx = b.X - a.X; var aby = b.Y - a.Y;
        var bcx = c.X - b.X; var bcy = c.Y - b.Y;
        var acx = c.X - a.X; var acy = c.Y - a.Y;
        var ab = Math.Sqrt(abx * abx + aby * aby);
        var bc = Math.Sqrt(bcx * bcx + bcy * bcy);
        var ac = Math.Sqrt(acx * acx + acy * acy);
        var product = ab * bc * ac;
        if (product < 1e-12) return 0;
        return 2 * (abx * bcy - aby * bcx) / product;
    }

    private readonly struct Uncertainty(double deviation, double length)
    {
        public double Deviation { get; } = deviation;
        public double Length { get; } = length;
    }

    private static Uncertainty EstimateUncertainty(Projection trace, double[] unitArc, Request request)
    {
        var healthy = new List<double>();
        for (var i = 0; i < trace.Signed.Length; i++)
            if (trace.Valid[i] && trace.Absolute[i] <= request.MaxDeviation) healthy.Add(trace.Signed[i]);
        double sigma;
        if (healthy.Count >= 3)
        {
            var median = Median(healthy);
            sigma = 1.4826 * Median(healthy.Select(value => Math.Abs(value - median)).ToArray());
        }
        else sigma = trace.Absolute.Length == 0 ? 0 : trace.Absolute.Average();
        if (!double.IsFinite(sigma) || sigma < 0) sigma = 0;
        var steps = unitArc.Where(value => value > 1e-9).ToArray();
        var length = steps.Length == 0 ? 0 : Median(steps);
        return new Uncertainty(sigma, length);
    }

    private static bool[]? ProjectSupport(Request request, ReferenceModel reference, CancellationToken token)
    {
        if (request.SupportSamples is not { Count: >= 3 }) return null;
        var points = request.SupportSamples.ToArray();
        var projection = Project(reference, points, token);
        var over = new bool[points.Length];
        for (var i = 0; i < points.Length; i++)
            over[i] = projection.Valid[i] && IsOver(projection.Signed[i] * request.Scale, request);
        return over;
    }

    private readonly struct Measured(List<DefectItem> items, int byLength, int byDepth, int byWidth, int byArea, int byContinuity, int bySamples)
    {
        public List<DefectItem> Items { get; } = items;
        public int ByLength { get; } = byLength;
        public int ByDepth { get; } = byDepth;
        public int ByWidth { get; } = byWidth;
        public int ByArea { get; } = byArea;
        public int ByContinuity { get; } = byContinuity;
        public int BySamples { get; } = bySamples;
    }

    private static List<(int Start, int End)> Segment(Projection trace, double[] arc, Request request)
    {
        var exit = request.ExitDeviation > 0 ? request.ExitDeviation : request.MaxDeviation;
        var runs = new List<(int Start, int End)>();
        int? start = null;
        for (var index = 0; index < trace.Signed.Length; index++)
        {
            var stay = trace.Valid[index] && IsStay(trace.Signed[index], request, exit);
            var over = trace.Valid[index] && IsOver(trace.Signed[index], request);
            if (start is not null && !stay) { runs.Add((start.Value, index - 1)); start = null; }
            if (start is null && over) start = index;
        }
        if (start is not null) runs.Add((start.Value, trace.Signed.Length - 1));
        runs = runs.Where(run => RunLength(run, trace.Signed.Length) >= Math.Max(1, request.MinConsecutivePoints)).ToList();

        var merged = new List<(int Start, int End)>();
        foreach (var run in runs)
        {
            if (merged.Count == 0) { merged.Add(run); continue; }
            var previous = merged[^1];
            double gap = 0;
            for (var index = previous.End + 1; index <= run.Start; index++) gap += arc[index];
            if (gap <= request.MergeGap) merged[^1] = (previous.Start, run.End);
            else merged.Add(run);
        }
        if (request.Closed && merged.Count > 1)
        {
            var first = merged[0];
            var last = merged[^1];
            if (first.Start == 0 && last.End == trace.Signed.Length - 1 && arc[0] <= request.MergeGap)
            {
                merged[0] = (last.Start, first.End);
                merged.RemoveAt(merged.Count - 1);
            }
        }
        return merged;
    }

    private static Measured Measure(List<(int Start, int End)> segments, Projection trace, ArcSet arcs, CurvatureSet curvature,
        Request request, Uncertainty uncertainty, bool[]? support)
    {
        var items = new List<DefectItem>();
        int byLength = 0, byDepth = 0, byWidth = 0, byArea = 0, byContinuity = 0, bySamples = 0;
        var totalArc = Math.Max(1e-9, arcs.Prefix[^1]);
        foreach (var segment in segments)
        {
            var wrapped = segment.Start > segment.End;
            var samples = RunLength(segment, trace.Signed.Length);
            if (samples < request.MinConsecutivePoints) { bySamples++; continue; }
            double length = 0, gap = 0, area = 0, signedSum = 0, depth = 0;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            double chip = 0, burr = 0;
            var peakIndex = segment.Start;
            var previous = -1;
            double actualK = 0, referenceK = 0;
            var jumps = 0;
            for (var position = 0; position < samples; position++)
            {
                var index = (segment.Start + position) % trace.Signed.Length;
                length += arcs.UnitArc[index];
                if (!IsOver(trace.Signed[index], request) || !trace.Valid[index]) gap += arcs.UnitArc[index];
                if (previous >= 0) area += (trace.Absolute[previous] + trace.Absolute[index]) * 0.5 * arcs.UnitArc[index];
                previous = index;
                signedSum += trace.Signed[index];
                if (trace.Absolute[index] > Math.Abs(depth)) { depth = trace.Signed[index]; peakIndex = index; }
                if (trace.Signed[index] < chip) chip = trace.Signed[index];
                if (trace.Signed[index] > burr) burr = trace.Signed[index];
                actualK += curvature.Actual[index];
                referenceK += curvature.Reference[index];
                minX = Math.Min(minX, trace.Actual[index].X);
                minY = Math.Min(minY, trace.Actual[index].Y);
                maxX = Math.Max(maxX, trace.Actual[index].X);
                maxY = Math.Max(maxY, trace.Actual[index].Y);
                if (arcs.SampleArc[index] > 1e-9 && request.MaxSampleJump > 0 && arcs.SampleArc[index] > request.MaxSampleJump) jumps++;
            }
            var continuity = length > 1e-9 ? Math.Clamp(1 - gap / length, 0, 1) : 1;
            var start = trace.Actual[segment.Start];
            var end = trace.Actual[segment.End];
            var width = Distance(start, end) * AverageScale(request, segment.Start, segment.End, trace.Signed.Length);
            var mean = signedSum / samples;
            var absolute = Math.Abs(depth);
            if (request.MinDefectLength > 0 && length < request.MinDefectLength || length < request.MinSegmentLength) { byLength++; continue; }
            if (request.MinDefectDepth > 0 && absolute < request.MinDefectDepth) { byDepth++; continue; }
            if (request.MaxDefectWidth > 0 && width > request.MaxDefectWidth) { byWidth++; continue; }
            if (request.MinDefectArea > 0 && area < request.MinDefectArea) { byArea++; continue; }
            if (request.MinDefectContinuity > 0 && continuity < request.MinDefectContinuity) { byContinuity++; continue; }

            actualK /= samples; referenceK /= samples;
            var segmentScale = AverageScale(request, segment.Start, segment.End, trace.Signed.Length);
            if (segmentScale > 1e-12) { actualK /= segmentScale; referenceK /= segmentScale; }
            var deltaK = actualK - referenceK;
            var radiusChange = Math.Abs(actualK) > 1e-4 && Math.Abs(referenceK) > 1e-4
                ? 1 / Math.Abs(actualK) - 1 / Math.Abs(referenceK) : 0;
            var chamfer = Math.Abs(referenceK) > 1e-3 && Math.Abs(referenceK) > 2 * Math.Abs(actualK) ? length : 0;
            var mixed = chip < -request.MaxDeviation && burr > request.MaxDeviation;
            var classification = Classify(depth, length, continuity, jumps, mixed, chip, burr, request.MaxDeviation);
            var centerArc = arcs.Prefix[peakIndex];
            var severity = ScoreSeverity(absolute, length, centerArc, request);
            var confidence = ScoreConfidence(absolute, continuity, request);
            var guard = request.GuardBand <= 0 || absolute >= request.MaxDeviation + request.GuardBand ? "fail" : "uncertain";
            var agrees = SupportAgrees(segment, trace.Signed.Length, arcs.Prefix, totalArc, support, request.SupportOverlap);
            var confirmed = request.PriorHits + 1 >= Math.Max(1, request.ConfirmationFrames) && agrees;
            items.Add(new DefectItem
            {
                StartIndex = segment.Start, EndIndex = segment.End, Wrapped = wrapped, Classification = classification,
                MixedPolarity = mixed, ChipPeak = chip, BurrPeak = burr, Length = length, Width = width, Depth = depth,
                AbsoluteDepth = absolute, Area = area, MeanDeviation = mean, PeakDeviation = depth,
                StartX = start.X, StartY = start.Y, EndX = end.X, EndY = end.Y,
                CenterX = (minX + maxX) / 2, CenterY = (minY + maxY) / 2,
                ReferenceX = trace.RefX[peakIndex], ReferenceY = trace.RefY[peakIndex],
                ActualX = trace.Actual[peakIndex].X, ActualY = trace.Actual[peakIndex].Y,
                NormalX = trace.Nx[peakIndex], NormalY = trace.Ny[peakIndex],
                SeverityScore = severity.Score, Severity = severity.Level, Confidence = confirmed ? confidence : confidence * 0.5,
                Continuity = continuity, ActualCurvature = actualK, ReferenceCurvature = referenceK, CurvatureDelta = deltaK,
                CornerRadiusChange = radiusChange, ChamferLength = chamfer, FilletCut = mean,
                DeviationUncertainty = uncertainty.Deviation, LengthUncertainty = uncertainty.Length,
                DepthUncertainty = uncertainty.Deviation, ConfidenceInterval = 1.96 * uncertainty.Deviation,
                GuardBandStatus = guard, Status = confirmed ? "confirmed" : "candidate",
                MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, CenterArc = centerArc
            });
        }
        return new Measured(items, byLength, byDepth, byWidth, byArea, byContinuity, bySamples);
    }

    private static bool SupportAgrees((int Start, int End) segment, int count, double[] prefix, double total, bool[]? support, double overlap)
    {
        if (support is null) return true;
        var samples = RunLength(segment, count);
        if (samples == 0 || support.Length == 0) return false;
        var hits = 0;
        for (var position = 0; position < samples; position++)
        {
            var index = (segment.Start + position) % count;
            var fraction = Math.Clamp(prefix[index] / total, 0, 1);
            var supportIndex = (int)Math.Round(fraction * (support.Length - 1));
            if (support[Math.Clamp(supportIndex, 0, support.Length - 1)]) hits++;
        }
        return hits / (double)samples >= overlap;
    }

    /// <summary>
    /// 边缘缺陷五分类（2026-12-18）：chip 崩缺 / burr 毛刺 / notch 缺口 / crack 裂纹 /
    /// roughEdge 粗糙边。避免把所有边缘异常归为同一类。
    /// chip=负向深而短；burr=正向高而短；notch=负向长条；crack=细长深裂缝；
    /// roughEdge=低连续性锯齿。
    /// </summary>
    private static string Classify(double peak, double length, double continuity, int jumps,
        bool mixed, double chip, double burr, double threshold)
    {
        if (mixed && Math.Abs(Math.Abs(chip) - burr) <= 0.2 * Math.Max(Math.Abs(chip), burr)) return "unknown";
        // 粗糙边：锯齿/低连续性，深度相对阈值不大。
        if (continuity < 0.55 || jumps >= 2 && Math.Abs(peak) < 2 * threshold)
            return "roughEdge";
        if (peak < 0)
        {
            // 负向（材料缺失）：很短的局部压痕记 dent，其余记 chip（向下游保留稳定旧类名）。
            var depth = Math.Abs(peak);
            if (length <= depth * 2.5) return "dent";
            return "chip";
        }
        if (peak > 0)
        {
            // 正向（材料突出）：短凸起为 burr，长条凸起为 protrusion。
            if (length <= Math.Abs(peak) * 2.5) return "burr";
            return "protrusion";
        }
        return "unknown";
    }

    private readonly struct SeverityScore(string level, double score)
    {
        public string Level { get; } = level;
        public double Score { get; } = score;
    }

    private static SeverityScore ScoreSeverity(double absolute, double length, double centerArc, Request request)
    {
        var major = request.MajorDepth > 0 ? request.MajorDepth : 2 * request.MaxDeviation;
        var critical = request.CriticalDepth > 0 ? request.CriticalDepth : 4 * request.MaxDeviation;
        if (critical < major) critical = major;
        var level = absolute >= critical ? "critical" : absolute >= major ? "major" : "minor";
        var inZone = request.CriticalArcEnd > request.CriticalArcStart
            && centerArc >= request.CriticalArcStart && centerArc < request.CriticalArcEnd;
        if (inZone && level == "minor") level = "major";
        if (inZone && absolute >= major) level = "critical";
        var depthTerm = Math.Clamp(absolute / Math.Max(critical, 1e-9), 0, 1);
        var lengthTerm = Math.Clamp(length / Math.Max(10 * request.MaxDeviation, 1e-9), 0, 1);
        var score = Math.Clamp(0.65 * depthTerm + 0.35 * lengthTerm, 0, 1);
        if (level == "critical") score = Math.Max(score, 0.75);
        if (level == "major") score = Math.Max(score, 0.45);
        return new SeverityScore(level, score);
    }

    private static double ScoreConfidence(double absolute, double continuity, Request request)
    {
        var margin = Math.Clamp((absolute - request.MaxDeviation) / Math.Max(request.MaxDeviation, 1e-9), 0, 1);
        return Math.Clamp(0.45 + 0.35 * margin + 0.2 * continuity, 0, 1);
    }

    private static List<DefectItem> SortDefects(List<DefectItem> items, string sortBy)
    {
        if (sortBy == "position") return items;
        IEnumerable<DefectItem> ordered = sortBy switch
        {
            "severity" => items.OrderByDescending(item => item.SeverityScore).ThenByDescending(item => item.AbsoluteDepth),
            "length" => items.OrderByDescending(item => item.Length),
            "depth" => items.OrderByDescending(item => item.AbsoluteDepth),
            "confidence" => items.OrderByDescending(item => item.Confidence),
            _ => items
        };
        return ordered.ToList();
    }

    private static void AssignIds(List<DefectItem> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            items[i] = new DefectItem
            {
                DefectId = i + 1, Index = i, StartIndex = items[i].StartIndex, EndIndex = items[i].EndIndex, Wrapped = items[i].Wrapped,
                Classification = items[i].Classification, MixedPolarity = items[i].MixedPolarity, ChipPeak = items[i].ChipPeak, BurrPeak = items[i].BurrPeak,
                Length = items[i].Length, Width = items[i].Width, Depth = items[i].Depth, AbsoluteDepth = items[i].AbsoluteDepth, Area = items[i].Area,
                MeanDeviation = items[i].MeanDeviation, PeakDeviation = items[i].PeakDeviation, StartX = items[i].StartX, StartY = items[i].StartY,
                EndX = items[i].EndX, EndY = items[i].EndY, CenterX = items[i].CenterX, CenterY = items[i].CenterY,
                ReferenceX = items[i].ReferenceX, ReferenceY = items[i].ReferenceY, ActualX = items[i].ActualX, ActualY = items[i].ActualY,
                NormalX = items[i].NormalX, NormalY = items[i].NormalY, SeverityScore = items[i].SeverityScore, Severity = items[i].Severity,
                Confidence = items[i].Confidence, Continuity = items[i].Continuity, ActualCurvature = items[i].ActualCurvature,
                ReferenceCurvature = items[i].ReferenceCurvature, CurvatureDelta = items[i].CurvatureDelta, CornerRadiusChange = items[i].CornerRadiusChange,
                ChamferLength = items[i].ChamferLength, FilletCut = items[i].FilletCut, DeviationUncertainty = items[i].DeviationUncertainty,
                LengthUncertainty = items[i].LengthUncertainty, DepthUncertainty = items[i].DepthUncertainty, ConfidenceInterval = items[i].ConfidenceInterval,
                GuardBandStatus = items[i].GuardBandStatus, Status = items[i].Status, MinX = items[i].MinX, MinY = items[i].MinY,
                MaxX = items[i].MaxX, MaxY = items[i].MaxY, CenterArc = items[i].CenterArc
            };
        }
    }

    private readonly struct QualityScore(double score, double validRatio, double contrast, bool contrastKnown, double polarity, bool polarityKnown,
        double frameConsistency, bool consistencyKnown, int outsideRoi, bool outsideExceeded)
    {
        public double Score { get; } = score;
        public double ValidRatio { get; } = validRatio;
        public double Contrast { get; } = contrast;
        public bool ContrastKnown { get; } = contrastKnown;
        public double Polarity { get; } = polarity;
        public bool PolarityKnown { get; } = polarityKnown;
        public double FrameConsistency { get; } = frameConsistency;
        public bool ConsistencyKnown { get; } = consistencyKnown;
        public int OutsideRoi { get; } = outsideRoi;
        public bool OutsideExceeded { get; } = outsideExceeded;
    }

    private static QualityScore ScoreQuality(Request request, ReferenceModel reference, Projection trace, ProbeHit[] probes, int jumps, double fitError)
    {
        var count = Math.Max(1, trace.Valid.Length);
        var valid = 0;
        var outsideRoi = 0;
        for (var i = 0; i < trace.Valid.Length; i++)
        {
            if (trace.Valid[i]) valid++;
            if (request.InsideRoi is not null && !request.InsideRoi(trace.Actual[i].X, trace.Actual[i].Y)) outsideRoi++;
        }
        var validRatio = valid / (double)count;
        var outsideRatio = Math.Max(request.SamplesOutsideCanvas, outsideRoi) / (double)count;
        var exceeded = outsideRatio > request.MaxOutsideRatio;
        var continuity = 1 - jumps / (double)count;
        var referenceScore = Math.Clamp(1 - fitError / Math.Max(request.MaxDeviation * 4, 1e-6), 0, 1);
        double contrast = 0;
        var contrastKnown = false;
        double polarity = 1;
        var polarityKnown = false;
        if (probes.Length == trace.Valid.Length && probes.Any(probe => probe.Defined))
        {
            var contrasts = probes.Where(probe => probe.Defined).Select(probe => probe.Contrast).ToArray();
            contrast = Math.Clamp(contrasts.Average() / 64d, 0, 1);
            contrastKnown = true;
            var signs = probes.Where(probe => probe.Defined && Math.Abs(probe.Polarity) > 1e-6).Select(probe => Math.Sign(probe.Polarity)).ToArray();
            if (signs.Length > 0)
            {
                var dominant = signs.Sum() >= 0 ? 1 : -1;
                polarity = signs.Count(sign => sign == dominant) / (double)signs.Length;
                polarityKnown = true;
            }
        }
        var consistency = 1d;
        var consistencyKnown = false;
        if (request.PreviousDeviations is { Count: > 0 } previous && previous.Count == trace.Signed.Length)
        {
            var agree = 0;
            for (var i = 0; i < previous.Count; i++)
            {
                var bothIn = trace.Absolute[i] <= request.MaxDeviation && Math.Abs(previous[i]) <= request.MaxDeviation;
                var close = Math.Abs(trace.Signed[i] - previous[i]) <= request.MaxDeviation;
                if (bothIn || close) agree++;
            }
            consistency = agree / (double)previous.Count;
            consistencyKnown = true;
        }
        var contrastTerm = contrastKnown ? contrast : 1;
        var polarityTerm = polarityKnown ? polarity : 1;
        var score = 0.3 * validRatio + 0.2 * continuity + 0.25 * referenceScore + 0.15 * polarityTerm + 0.1 * contrastTerm;
        if (!reference.Valid) score = 0;
        if (exceeded) score *= 0.5;
        return new QualityScore(Math.Clamp(score, 0, 1), validRatio, contrast, contrastKnown, polarity, polarityKnown, consistency, consistencyKnown, outsideRoi, exceeded);
    }

    private readonly struct JudgmentResult(string judgment, string guard, string reason)
    {
        public string Judgment { get; } = judgment;
        public string Guard { get; } = guard;
        public string Reason { get; } = reason;
    }

    private static JudgmentResult Judge(Request request, ReferenceModel reference, QualityScore quality, List<DefectItem> all, DefectItem[] confirmed)
    {
        if (!reference.Valid) return new JudgmentResult("uncertain", "uncertain", reference.Reason);
        if (request.RequireEdgeQuality && quality.Score < request.MinEdgeQuality)
            return new JudgmentResult("uncertain", "uncertain", "low-edge-quality");
        if (quality.OutsideExceeded && request.RequireEdgeQuality)
            return new JudgmentResult("uncertain", "uncertain", "roi-out-of-range");
        var guard = confirmed.Any(item => item.GuardBandStatus == "fail") ? "fail"
            : confirmed.Length > 0 || all.Any(item => item.Status == "candidate") ? "uncertain" : "pass";
        if (all.Count > 0 && confirmed.Length == 0)
            return new JudgmentResult("uncertain", "uncertain", "awaiting-confirmation");
        if (confirmed.Length == 0)
        {
            var lowContrast = quality.ContrastKnown && quality.ValidRatio < 0.5 && quality.Contrast < 0.25;
            return new JudgmentResult(lowContrast || quality.OutsideExceeded ? "uncertain" : "pass", lowContrast ? "uncertain" : "pass", lowContrast ? "low-contrast" : "ok");
        }
        if (request.MinDefectCount > 0 && confirmed.Length < request.MinDefectCount)
            return new JudgmentResult("uncertain", guard, "below-min-count");
        if (confirmed.All(item => item.GuardBandStatus == "uncertain"))
            return new JudgmentResult("uncertain", "uncertain", "guard-band");
        if (request.MaxDefectCount > 0 && confirmed.Length > request.MaxDefectCount)
            return new JudgmentResult("fail", "fail", "above-max-count");
        return new JudgmentResult("fail", "fail", "defect");
    }

    private static string WorstSeverity(IReadOnlyList<DefectItem> items)
    {
        if (items.Any(item => item.Severity == "critical")) return "critical";
        if (items.Any(item => item.Severity == "major")) return "major";
        return items.Count == 0 ? "none" : "minor";
    }

    private static double ReferenceError(Projection trace, double maxDeviation)
    {
        var inliers = new List<double>();
        for (var i = 0; i < trace.Signed.Length; i++)
            if (trace.Valid[i] && trace.Absolute[i] <= maxDeviation) inliers.Add(trace.Signed[i]);
        if (inliers.Count >= 3)
        {
            double sum = 0;
            foreach (var value in inliers) sum += value * value;
            return Math.Sqrt(sum / inliers.Count);
        }
        return trace.Absolute.Length == 0 ? 0 : trace.Absolute.Average();
    }

    private static Profile ToProfile(Projection trace) => new()
    {
        Actual = trace.Actual,
        SignedDeviation = trace.Signed,
        AbsoluteDeviation = trace.Absolute,
        NormalX = trace.Nx,
        NormalY = trace.Ny,
        ReferenceX = trace.RefX,
        ReferenceY = trace.RefY,
        ActualCurvature = trace.ActualCurvature,
        ReferenceCurvature = trace.ReferenceCurvature,
        Valid = trace.Valid,
        Uncertain = trace.Uncertain,
        Arc = trace.Arc,
        ArcPrefix = trace.ArcPrefix
    };

    private static double[] ResolveScales(Request request, int count)
    {
        if (request.Scales is not { Count: > 0 }) return Enumerable.Repeat(request.Scale, count).ToArray();
        if (request.Scales.Count != count)
            throw new InvalidOperationException("defect.edgeDefect scaleProfile length must equal the sample count.");
        var scales = request.Scales.ToArray();
        for (var i = 0; i < scales.Length; i++)
            if (!double.IsFinite(scales[i]) || scales[i] <= 0)
                throw new InvalidOperationException($"defect.edgeDefect scaleProfile[{i}] must be finite and > 0.");
        return scales;
    }

    private static void ApplyScale(Projection trace, double[] scales)
    {
        for (var i = 0; i < trace.Signed.Length; i++)
        {
            trace.Signed[i] *= scales[i];
            trace.Absolute[i] = Math.Abs(trace.Signed[i]);
        }
    }

    private static double CloudSpan(IReadOnlyList<VisionPoint2D> points)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var point in points)
        {
            minX = Math.Min(minX, point.X); minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X); maxY = Math.Max(maxY, point.Y);
        }
        var dx = maxX - minX; var dy = maxY - minY;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static VisionPoint2D[] ClosePolyline(IReadOnlyList<VisionPoint2D> points, bool closed)
    {
        if (!closed || points.Count == 0 || EndsMeet(points)) return points.ToArray();
        var copy = new VisionPoint2D[points.Count + 1];
        for (var i = 0; i < points.Count; i++) copy[i] = points[i];
        copy[^1] = points[0];
        return copy;
    }

    private static bool IsOver(double deviation, Request request) => request.Polarity switch
    {
        "excess" => deviation > request.MaxDeviation,
        "short" => deviation < -request.MaxDeviation,
        _ => Math.Abs(deviation) > request.MaxDeviation
    };

    private static bool IsStay(double deviation, Request request, double exit) => request.Polarity switch
    {
        "excess" => deviation > exit,
        "short" => deviation < -exit,
        _ => Math.Abs(deviation) > exit
    };

    private static int RunLength((int Start, int End) run, int count) =>
        run.Start > run.End ? run.End - run.Start + count + 1 : run.End - run.Start + 1;

    private static double AverageScale(Request request, int start, int end, int count)
    {
        if (request.Scales is null) return request.Scale;
        var samples = RunLength((start, end), count);
        double sum = 0;
        for (var position = 0; position < samples; position++) sum += request.Scales[(start + position) % count];
        return sum / Math.Max(1, samples);
    }

    private static bool EndsMeet(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 3) return false;
        return Distance(points[0], points[^1]) <= 1e-6;
    }

    private static bool LeftIsOutward(IReadOnlyList<VisionPoint2D> points, bool closed)
    {
        if (!closed) return true;
        double area = 0;
        for (var i = 0; i < points.Count; i++)
        {
            var next = points[(i + 1) % points.Count];
            area += points[i].X * next.Y - next.X * points[i].Y;
        }
        return area < 0;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0;
        var ordered = values.OrderBy(value => value).ToArray();
        var mid = ordered.Length / 2;
        return ordered.Length % 2 == 1 ? ordered[mid] : 0.5 * (ordered[mid - 1] + ordered[mid]);
    }

    private static double Distance(VisionPoint2D a, VisionPoint2D b)
    {
        var dx = a.X - b.X; var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DistanceSquared(double x1, double y1, double x2, double y2)
    {
        var dx = x1 - x2; var dy = y1 - y2;
        return dx * dx + dy * dy;
    }

    private static int Mod(int value, int length)
    {
        var result = value % length;
        return result < 0 ? result + length : result;
    }
}
