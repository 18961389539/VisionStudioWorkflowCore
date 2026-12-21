namespace VisionStudio.Algorithms;

/// <summary>
/// 边缘缺陷度量：把有序边缘点投影到参考边上，用法向有符号距离找出缺口、崩边和毛刺。
/// 参考边可以是名义直线/圆、稳健拟合、黄金轮廓、上一帧或 CAD 折线。
/// 距离和长度在调用方给出的测量单位中比较；点坐标保持样本坐标系。
/// </summary>
public static class EdgeDefectAlgorithms
{
    public const string Version = "edge-defect-2";

    public delegate bool EdgeGraySampler(double x, double y, out double gray, out bool saturated);

    public sealed record Request
    {
        public required IReadOnlyList<VisionPoint2D> Samples { get; init; }
        public string ReferenceMode { get; init; } = "nominal";
        public string FittedShape { get; init; } = "auto";
        public VisionLine2D? NominalLine { get; init; }
        public VisionCircle? NominalCircle { get; init; }
        public IReadOnlyList<VisionPoint2D>? ReferenceSamples { get; init; }
        public IReadOnlyList<VisionPoint2D>? SupportSamples { get; init; }
        public IReadOnlyList<double>? PreviousDeviations { get; init; }
        public IReadOnlyList<double>? Scales { get; init; }
        public double Scale { get; init; } = 1;
        public bool Closed { get; init; }
        public string Polarity { get; init; } = "both";
        public double MaxDeviation { get; init; } = 0.5;
        public double ExitDeviation { get; init; }
        public double MinSegmentLength { get; init; } = 5;
        public double MergeGap { get; init; } = 2;
        public double MaxSampleJump { get; init; }
        public double MinDefectDepth { get; init; }
        public double MinDefectLength { get; init; }
        public double MaxDefectWidth { get; init; }
        public double MinDefectArea { get; init; }
        public double MinDefectContinuity { get; init; }
        public int MinConsecutivePoints { get; init; } = 1;
        public int MinDefectCount { get; init; }
        public int MaxDefectCount { get; init; }
        public double GuardBand { get; init; }
        public double MajorDepth { get; init; }
        public double CriticalDepth { get; init; }
        public double CriticalArcStart { get; init; }
        public double CriticalArcEnd { get; init; }
        public string SortBy { get; init; } = "position";
        public bool ExtractEdge { get; init; }
        public bool SuppressLighting { get; init; }
        public string EdgeDetector { get; init; } = "gradientPeak";
        public string EdgePolarity { get; init; } = "any";
        public int SearchRadius { get; init; } = 8;
        public double ContrastThreshold { get; init; }
        public double SaturationLevel { get; init; } = 250;
        public bool RequireEdgeQuality { get; init; }
        public double MinEdgeQuality { get; init; } = 0.35;
        public double MaxOutsideRatio { get; init; } = 1;
        public int SamplesOutsideCanvas { get; init; }
        public Func<double, double, bool>? InsideRoi { get; init; }
        public int ConfirmationFrames { get; init; } = 1;
        public int PriorHits { get; init; }
        public double SupportOverlap { get; init; } = 0.5;
        public EdgeGraySampler? SampleGray { get; init; }
        public CancellationToken CancellationToken { get; init; }
    }

    public sealed record SampleDiagnostic(int Index, int PreviousIndex, double Length, string Issue);

    public sealed class DefectItem
    {
        public int DefectId { get; init; }
        public int Index { get; init; }
        public int StartIndex { get; init; }
        public int EndIndex { get; init; }
        public bool Wrapped { get; init; }
        public string Classification { get; init; } = "unknown";
        public bool MixedPolarity { get; init; }
        public double ChipPeak { get; init; }
        public double BurrPeak { get; init; }
        public double Length { get; init; }
        public double Width { get; init; }
        public double Depth { get; init; }
        public double AbsoluteDepth { get; init; }
        public double Area { get; init; }
        public double MeanDeviation { get; init; }
        public double PeakDeviation { get; init; }
        public double StartX { get; init; }
        public double StartY { get; init; }
        public double EndX { get; init; }
        public double EndY { get; init; }
        public double CenterX { get; init; }
        public double CenterY { get; init; }
        public double ReferenceX { get; init; }
        public double ReferenceY { get; init; }
        public double ActualX { get; init; }
        public double ActualY { get; init; }
        public double NormalX { get; init; }
        public double NormalY { get; init; }
        public double SeverityScore { get; init; }
        public string Severity { get; init; } = "minor";
        public double Confidence { get; init; }
        public double Continuity { get; init; }
        public double ActualCurvature { get; init; }
        public double ReferenceCurvature { get; init; }
        public double CurvatureDelta { get; init; }
        public double CornerRadiusChange { get; init; }
        public double ChamferLength { get; init; }
        public double FilletCut { get; init; }
        public double DeviationUncertainty { get; init; }
        public double LengthUncertainty { get; init; }
        public double DepthUncertainty { get; init; }
        public double ConfidenceInterval { get; init; }
        public string GuardBandStatus { get; init; } = "fail";
        public string Status { get; init; } = "confirmed";
        public double MinX { get; init; }
        public double MinY { get; init; }
        public double MaxX { get; init; }
        public double MaxY { get; init; }
        public double CenterArc { get; init; }
    }

    public sealed class Profile
    {
        public VisionPoint2D[] Actual { get; init; } = [];
        public double[] SignedDeviation { get; init; } = [];
        public double[] AbsoluteDeviation { get; init; } = [];
        public double[] NormalX { get; init; } = [];
        public double[] NormalY { get; init; } = [];
        public double[] ReferenceX { get; init; } = [];
        public double[] ReferenceY { get; init; } = [];
        public double[] ActualCurvature { get; init; } = [];
        public double[] ReferenceCurvature { get; init; } = [];
        public bool[] Valid { get; init; } = [];
        public bool[] Uncertain { get; init; } = [];
        public double[] Arc { get; init; } = [];
        public double[] ArcPrefix { get; init; } = [];
    }

    public sealed class Result
    {
        public bool ReferenceValid { get; init; }
        public string Reason { get; init; } = "ok";
        public string ReferenceMode { get; init; } = "nominal";
        public string ReferenceShape { get; init; } = "line";
        public string NormalConvention { get; init; } = "left-of-travel";
        public double ReferenceFitError { get; init; }
        public double FitResidual { get; init; }
        public double EdgeQuality { get; init; }
        public double ValidSampleRatio { get; init; }
        public double ContrastScore { get; init; }
        public bool ContrastKnown { get; init; }
        public double PolarityConsistency { get; init; }
        public bool PolarityKnown { get; init; }
        public double FrameConsistency { get; init; } = 1;
        public bool ConsistencyKnown { get; init; }
        public string Judgment { get; init; } = "pass";
        public string GuardBandStatus { get; init; } = "pass";
        public string Severity { get; init; } = "none";
        public int SamplesOutsideCanvas { get; init; }
        public int SamplesOutsideRoi { get; init; }
        public bool OutsideRatioExceeded { get; init; }
        public int FilteredByLength { get; init; }
        public int FilteredByDepth { get; init; }
        public int FilteredByWidth { get; init; }
        public int FilteredByArea { get; init; }
        public int FilteredByContinuity { get; init; }
        public int FilteredBySamples { get; init; }
        public IReadOnlyList<DefectItem> Defects { get; init; } = [];
        public IReadOnlyList<DefectItem> Confirmed { get; init; } = [];
        public int CandidateCount { get; init; }
        public int ConfirmedCount { get; init; }
        public double MaxDepth { get; init; }
        public double TotalLength { get; init; }
        public Profile Trace { get; init; } = new();
        public IReadOnlyList<SampleDiagnostic> SampleDiagnostics { get; init; } = [];
        public double DeviationUncertainty { get; init; }
        public double LengthUncertainty { get; init; }
        public int SampleJumpCount { get; init; }
        public string AlgorithmVersion { get; init; } = Version;
    }

    public static Result Analyze(Request request)
    {
        var token = request.CancellationToken;
        token.ThrowIfCancellationRequested();
        var source = request.Samples;
        var count = source.Count;
        var scales = ResolveScales(request, count);
        var reference = ResolveReference(request, source, token);
        if (!reference.Valid)
            return Failed(request, reference, source);

        var actual = new VisionPoint2D[count];
        for (var i = 0; i < count; i++) actual[i] = source[i];
        var seed = Project(reference, actual, token);
        ProbeEdges(request, reference, seed, actual, out var probes, token);
        var trace = Project(reference, actual, token);
        ApplyProbeFlags(request, probes, trace);
        ApplyScale(trace, scales);
        ApplyRoiFlags(request, trace);

        var arcs = BuildArcs(actual, scales, request.Closed);
        var diagnostics = BuildJumpDiagnostics(arcs.SampleArc, request);
        var curvature = BuildCurvature(actual, trace, request.Closed);
        trace.ActualCurvature = curvature.Actual;
        trace.ReferenceCurvature = curvature.Reference;
        trace.Arc = arcs.UnitArc;
        trace.ArcPrefix = arcs.Prefix;

        var uncertainty = EstimateUncertainty(trace, arcs.UnitArc, request);
        var support = ProjectSupport(request, reference, token);
        var segments = Segment(trace, arcs.UnitArc, request);
        var measured = Measure(segments, trace, arcs, curvature, request, uncertainty, support);
        var ordered = SortDefects(measured.Items, request.SortBy);
        AssignIds(ordered);
        var quality = ScoreQuality(request, reference, trace, probes, diagnostics.Count, uncertainty.Deviation);
        var confirmed = ordered.Where(item => item.Status == "confirmed").ToArray();
        var judgment = Judge(request, reference, quality, ordered, confirmed);
        if (judgment.Reason is "low-edge-quality" or "roi-out-of-range") confirmed = [];

        double residual = 0;
        for (var i = 0; i < count; i++) residual += trace.Absolute[i];
        residual /= Math.Max(1, count);

        return new Result
        {
            ReferenceValid = true,
            Reason = judgment.Reason,
            ReferenceMode = reference.Mode,
            ReferenceShape = reference.Shape,
            NormalConvention = reference.NormalConvention,
            ReferenceFitError = ReferenceError(trace, request.MaxDeviation),
            FitResidual = residual,
            EdgeQuality = quality.Score,
            ValidSampleRatio = quality.ValidRatio,
            ContrastScore = quality.Contrast,
            ContrastKnown = quality.ContrastKnown,
            PolarityConsistency = quality.Polarity,
            PolarityKnown = quality.PolarityKnown,
            FrameConsistency = quality.FrameConsistency,
            ConsistencyKnown = quality.ConsistencyKnown,
            Judgment = judgment.Judgment,
            GuardBandStatus = judgment.Guard,
            Severity = WorstSeverity(confirmed),
            SamplesOutsideCanvas = request.SamplesOutsideCanvas,
            SamplesOutsideRoi = quality.OutsideRoi,
            OutsideRatioExceeded = quality.OutsideExceeded,
            FilteredByLength = measured.ByLength,
            FilteredByDepth = measured.ByDepth,
            FilteredByWidth = measured.ByWidth,
            FilteredByArea = measured.ByArea,
            FilteredByContinuity = measured.ByContinuity,
            FilteredBySamples = measured.BySamples,
            Defects = ordered,
            Confirmed = confirmed,
            CandidateCount = ordered.Count(item => item.Status == "candidate"),
            ConfirmedCount = confirmed.Length,
            MaxDepth = confirmed.Length == 0 ? 0 : confirmed.Max(item => item.AbsoluteDepth),
            TotalLength = confirmed.Sum(item => item.Length),
            Trace = ToProfile(trace),
            SampleDiagnostics = diagnostics,
            DeviationUncertainty = uncertainty.Deviation,
            LengthUncertainty = uncertainty.Length,
            SampleJumpCount = diagnostics.Count,
            AlgorithmVersion = Version
        };
    }

    private static Result Failed(Request request, ReferenceModel reference, IReadOnlyList<VisionPoint2D> source)
    {
        var actual = source.ToArray();
        return new Result
        {
            ReferenceValid = false,
            Reason = reference.Reason,
            ReferenceMode = reference.Mode,
            ReferenceShape = reference.Shape,
            NormalConvention = reference.NormalConvention,
            Judgment = "uncertain",
            GuardBandStatus = "uncertain",
            SamplesOutsideCanvas = request.SamplesOutsideCanvas,
            Trace = new Profile
            {
                Actual = actual,
                SignedDeviation = new double[actual.Length],
                AbsoluteDeviation = new double[actual.Length],
                NormalX = new double[actual.Length],
                NormalY = new double[actual.Length],
                ReferenceX = actual.Select(point => point.X).ToArray(),
                ReferenceY = actual.Select(point => point.Y).ToArray(),
                ActualCurvature = new double[actual.Length],
                ReferenceCurvature = new double[actual.Length],
                Valid = new bool[actual.Length],
                Uncertain = Enumerable.Repeat(true, actual.Length).ToArray(),
                Arc = new double[actual.Length],
                ArcPrefix = new double[actual.Length]
            },
            AlgorithmVersion = Version
        };
    }

    private sealed class ReferenceModel
    {
        public bool Valid { get; init; }
        public string Reason { get; init; } = "ok";
        public string Mode { get; init; } = "nominal";
        public string Shape { get; init; } = "line";
        public string NormalConvention { get; init; } = "left-of-travel";
        public double OriginX { get; init; }
        public double OriginY { get; init; }
        public double TangentX { get; init; } = 1;
        public double TangentY { get; init; }
        public double CircleX { get; init; }
        public double CircleY { get; init; }
        public double Radius { get; init; }
        public EllipseGeometry? Ellipse { get; init; }
        public VisionPoint2D[] Polyline { get; init; } = [];
        public bool ClosedPolyline { get; init; }
        public bool LeftIsOutward { get; init; } = true;
        public bool IndexAligned { get; init; }
        public double FitError { get; init; }
        public int SampleCount { get; init; }
    }

    private static ReferenceModel ResolveReference(Request request, IReadOnlyList<VisionPoint2D> samples, CancellationToken token)
    {
        var mode = request.ReferenceMode;
        if (mode == "nominal")
        {
            if (request.NominalLine is { } line)
            {
                var dx = line.End.X - line.Start.X;
                var dy = line.End.Y - line.Start.Y;
                var length = Math.Sqrt(dx * dx + dy * dy);
                return new ReferenceModel
                {
                    Valid = true, Mode = mode, Shape = "line", NormalConvention = "left-of-travel",
                    OriginX = line.Start.X, OriginY = line.Start.Y, TangentX = dx / length, TangentY = dy / length
                };
            }
            var circle = request.NominalCircle!.Value;
            return new ReferenceModel
            {
                Valid = true, Mode = mode, Shape = "circle", NormalConvention = "outward",
                CircleX = circle.X, CircleY = circle.Y, Radius = circle.Radius
            };
        }

        if (mode is "goldenImage" or "previousFrame" or "cad")
        {
            var polyline = request.ReferenceSamples!;
            var closed = request.Closed || EndsMeet(polyline);
            var points = ClosePolyline(polyline, closed);
            return new ReferenceModel
            {
                Valid = true, Mode = mode, Shape = "polyline",
                NormalConvention = closed ? "outward" : "left-of-travel",
                Polyline = points, ClosedPolyline = closed,
                LeftIsOutward = !closed || LeftIsOutward(points, closed),
                IndexAligned = mode == "previousFrame"
            };
        }

        return FitReference(request, samples, token);
    }

    private static ReferenceModel FitReference(Request request, IReadOnlyList<VisionPoint2D> samples, CancellationToken token)
    {
        var shape = request.FittedShape;
        if (shape == "polyline")
        {
            var closed = request.Closed || EndsMeet(request.ReferenceSamples ?? samples);
            var polyline = ClosePolyline(request.ReferenceSamples ?? samples, closed);
            return new ReferenceModel
            {
                Valid = polyline.Length >= 2, Reason = polyline.Length >= 2 ? "ok" : "reference-too-short",
                Mode = "fittedGeometry", Shape = "polyline",
                NormalConvention = closed ? "outward" : "left-of-travel",
                Polyline = polyline, ClosedPolyline = closed,
                LeftIsOutward = !closed || LeftIsOutward(polyline, closed)
            };
        }

        var fitSource = request.ReferenceSamples is { Count: >= 3 } reference ? reference : samples;
        var span = CloudSpan(fitSource);
        var line = shape is "auto" or "line" ? TryFitLine(fitSource, samples, token) : null;
        var circle = shape is "auto" or "circle" ? TryFitCircle(fitSource, token) : null;
        var ellipse = shape == "ellipse" ? TryFitEllipse(fitSource, token) : null;
        if (shape == "line") return line ?? InvalidFit("fittedGeometry", "line");
        if (shape == "circle") return circle ?? InvalidFit("fittedGeometry", "circle");
        if (shape == "ellipse") return ellipse ?? InvalidFit("fittedGeometry", "ellipse");
        if (line is not null && circle is not null)
        {
            if (circle.Radius > Math.Max(span, 1) * 5) return line;
            if (line.FitError <= Math.Max(span * 0.02, 0.75) && line.FitError <= circle.FitError * 1.25) return line;
            return circle.FitError <= line.FitError ? circle : line;
        }
        return line ?? circle ?? TryFitEllipse(fitSource, token) ?? InvalidFit("fittedGeometry", "auto");
    }

    private static ReferenceModel? TryFitLine(IReadOnlyList<VisionPoint2D> points, IReadOnlyList<VisionPoint2D> travelSource, CancellationToken token)
    {
        try
        {
            var fit = LineFittingMethods.Fit(points, new LineFittingMethods.Options(Method: "tukey"), token);
            var ux = fit.DirectionX;
            var uy = fit.DirectionY;
            var travelX = travelSource[^1].X - travelSource[0].X;
            var travelY = travelSource[^1].Y - travelSource[0].Y;
            if (travelX * ux + travelY * uy < 0) { ux = -ux; uy = -uy; }
            return new ReferenceModel
            {
                Valid = true, Mode = "fittedGeometry", Shape = "line", NormalConvention = "left-of-travel",
                OriginX = fit.CenterX, OriginY = fit.CenterY, TangentX = ux, TangentY = uy,
                FitError = fit.RmsError
            };
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static ReferenceModel? TryFitCircle(IReadOnlyList<VisionPoint2D> points, CancellationToken token)
    {
        try
        {
            var fit = CircleFitting.Fit(
                points.Select(point => new CircleFitting.CirclePoint(point.X, point.Y)).ToArray(),
                new CircleFitting.CircleFitOptions { FitMethod = "taubin", OutlierMethod = "tukey" },
                token);
            if (!fit.FitFound || !(fit.Circle.Radius > 1e-6) || !double.IsFinite(fit.Circle.Radius)) return null;
            return new ReferenceModel
            {
                Valid = true, Mode = "fittedGeometry", Shape = "circle", NormalConvention = "outward",
                CircleX = fit.Circle.X, CircleY = fit.Circle.Y, Radius = fit.Circle.Radius, FitError = fit.RmsError
            };
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static ReferenceModel? TryFitEllipse(IReadOnlyList<VisionPoint2D> points, CancellationToken token)
    {
        var fit = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(FitMethod: "huber", Loss: "huber"), token);
        if (!fit.Fitted || fit.Geometry is not { } geometry) return null;
        if (!(geometry.SemiMajor > 1e-6) || !(geometry.SemiMinor > 1e-6)) return null;
        return new ReferenceModel
        {
            Valid = true, Mode = "fittedGeometry", Shape = "ellipse", NormalConvention = "outward",
            Ellipse = geometry, FitError = fit.RmsError
        };
    }

    private static ReferenceModel InvalidFit(string mode, string shape) => new()
    {
        Valid = false, Reason = "reference-fit-failed", Mode = mode, Shape = shape
    };

    private sealed class Projection
    {
        public required VisionPoint2D[] Actual { get; init; }
        public required double[] Signed { get; init; }
        public required double[] Absolute { get; init; }
        public required double[] Nx { get; init; }
        public required double[] Ny { get; init; }
        public required double[] RefX { get; init; }
        public required double[] RefY { get; init; }
        public required bool[] Valid { get; init; }
        public required bool[] Uncertain { get; init; }
        public double[] ActualCurvature { get; set; } = [];
        public double[] ReferenceCurvature { get; set; } = [];
        public double[] Arc { get; set; } = [];
        public double[] ArcPrefix { get; set; } = [];
    }

    private static Projection Project(ReferenceModel reference, VisionPoint2D[] actual, CancellationToken token)
    {
        var count = actual.Length;
        var signed = new double[count];
        var absolute = new double[count];
        var nx = new double[count];
        var ny = new double[count];
        var refX = new double[count];
        var refY = new double[count];
        var valid = new bool[count];
        var hint = 0;
        for (var i = 0; i < count; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            ProjectPoint(reference, actual[i], i, count, ref hint, out signed[i], out nx[i], out ny[i], out refX[i], out refY[i], out valid[i]);
            absolute[i] = Math.Abs(signed[i]);
        }
        return new Projection
        {
            Actual = actual, Signed = signed, Absolute = absolute, Nx = nx, Ny = ny,
            RefX = refX, RefY = refY, Valid = valid, Uncertain = new bool[count]
        };
    }

    private static void ProjectPoint(ReferenceModel reference, VisionPoint2D point, int index, int sampleCount, ref int hint,
        out double signed, out double nx, out double ny, out double refX, out double refY, out bool valid)
    {
        valid = true;
        switch (reference.Shape)
        {
            case "line":
            {
                nx = -reference.TangentY;
                ny = reference.TangentX;
                signed = (point.X - reference.OriginX) * nx + (point.Y - reference.OriginY) * ny;
                refX = point.X - signed * nx;
                refY = point.Y - signed * ny;
                return;
            }
            case "circle":
            {
                var dx = point.X - reference.CircleX;
                var dy = point.Y - reference.CircleY;
                var radius = Math.Sqrt(dx * dx + dy * dy);
                if (radius < 1e-9)
                {
                    nx = 1; ny = 0; signed = -reference.Radius; refX = reference.CircleX + reference.Radius; refY = reference.CircleY; valid = false;
                    return;
                }
                nx = dx / radius; ny = dy / radius;
                signed = radius - reference.Radius;
                refX = reference.CircleX + nx * reference.Radius;
                refY = reference.CircleY + ny * reference.Radius;
                return;
            }
            case "ellipse":
                ProjectEllipse(reference.Ellipse!, point, out signed, out nx, out ny, out refX, out refY);
                return;
            default:
                if (reference.IndexAligned) ProjectAligned(reference, point, index, sampleCount, out signed, out nx, out ny, out refX, out refY, out valid);
                else ProjectPolyline(reference, point, ref hint, out signed, out nx, out ny, out refX, out refY, out valid);
                return;
        }
    }

    private static void ProjectEllipse(EllipseGeometry ellipse, VisionPoint2D point,
        out double signed, out double nx, out double ny, out double refX, out double refY)
    {
        var theta = ellipse.AngleDeg * Math.PI / 180;
        var ct = Math.Cos(theta);
        var st = Math.Sin(theta);
        var dx = point.X - ellipse.CenterX;
        var dy = point.Y - ellipse.CenterY;
        var lx = ct * dx + st * dy;
        var ly = -st * dx + ct * dy;
        var a = ellipse.SemiMajor;
        var b = ellipse.SemiMinor;
        var best = 0d;
        var bestDistance = double.MaxValue;
        for (var step = 0; step < 72; step++)
        {
            var phi = step * Math.PI * 2 / 72;
            var distance = DistanceSquared(lx, ly, a * Math.Cos(phi), b * Math.Sin(phi));
            if (distance < bestDistance) { bestDistance = distance; best = phi; }
        }
        for (var iteration = 0; iteration < 8; iteration++)
        {
            var cos = Math.Cos(best);
            var sin = Math.Sin(best);
            var ex = a * cos;
            var ey = b * sin;
            var tx = -a * sin;
            var ty = b * cos;
            var t2x = -a * cos;
            var t2y = -b * sin;
            var rx = lx - ex;
            var ry = ly - ey;
            var derivative = rx * tx + ry * ty;
            var second = rx * t2x + ry * t2y - (tx * tx + ty * ty);
            if (Math.Abs(second) < 1e-12) break;
            best -= Math.Clamp(derivative / second, -0.5, 0.5);
        }
        var footX = a * Math.Cos(best);
        var footY = b * Math.Sin(best);
        var worldX = ellipse.CenterX + ct * footX - st * footY;
        var worldY = ellipse.CenterY + st * footX + ct * footY;
        var ndx = point.X - worldX;
        var ndy = point.Y - worldY;
        var length = Math.Sqrt(ndx * ndx + ndy * ndy);
        var outside = (lx / a) * (lx / a) + (ly / b) * (ly / b) > 1;
        if (length < 1e-9)
        {
            nx = ct * Math.Cos(best) / Math.Max(1e-9, Math.Abs(Math.Cos(best)) + Math.Abs(Math.Sin(best)));
            ny = 0; signed = 0; refX = worldX; refY = worldY;
            return;
        }
        nx = ndx / length; ny = ndy / length;
        if (!outside) { nx = -nx; ny = -ny; }
        signed = outside ? length : -length;
        refX = worldX; refY = worldY;
    }

    private static void ProjectPolyline(ReferenceModel reference, VisionPoint2D point, ref int hint,
        out double signed, out double nx, out double ny, out double refX, out double refY, out bool valid)
    {
        var polyline = reference.Polyline;
        var segments = polyline.Length - 1;
        if (segments < 1) { signed = 0; nx = 0; ny = 1; refX = point.X; refY = point.Y; valid = false; return; }
        var best = double.MaxValue;
        var bestIndex = Math.Clamp(hint, 0, segments - 1);
        var bestT = 0d;
        if (segments <= 1500) SearchWindow(polyline, point, 0, segments, false, ref best, ref bestIndex, ref bestT);
        else
        {
            SearchWindow(polyline, point, hint, 32, reference.ClosedPolyline, ref best, ref bestIndex, ref bestT);
            var stride = Math.Max(1, segments / 64);
            for (var index = 0; index < segments; index += stride)
                ConsiderSegment(polyline, point, index, ref best, ref bestIndex, ref bestT);
            SearchWindow(polyline, point, bestIndex, stride, reference.ClosedPolyline, ref best, ref bestIndex, ref bestT);
        }
        hint = bestIndex;
        var a = polyline[bestIndex];
        var b = polyline[bestIndex + 1];
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-12) { signed = 0; nx = 0; ny = 1; refX = a.X; refY = a.Y; valid = false; return; }
        nx = -dy / length; ny = dx / length;
        refX = a.X + bestT * dx; refY = a.Y + bestT * dy;
        signed = (point.X - refX) * nx + (point.Y - refY) * ny;
        if (reference.ClosedPolyline && !reference.LeftIsOutward) { signed = -signed; nx = -nx; ny = -ny; }
        valid = true;
    }

    private static void SearchWindow(VisionPoint2D[] polyline, VisionPoint2D point, int center, int window, bool closed,
        ref double best, ref int bestIndex, ref double bestT)
    {
        var segments = polyline.Length - 1;
        var start = closed ? center - window : Math.Max(0, center - window);
        var end = closed ? center + window : Math.Min(segments - 1, center + window);
        for (var cursor = start; cursor <= end; cursor++)
            ConsiderSegment(polyline, point, closed ? Mod(cursor, segments) : cursor, ref best, ref bestIndex, ref bestT);
    }

    private static void ConsiderSegment(VisionPoint2D[] polyline, VisionPoint2D point, int index,
        ref double best, ref int bestIndex, ref double bestT)
    {
        var a = polyline[index];
        var b = polyline[index + 1];
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var length2 = dx * dx + dy * dy;
        var t = length2 < 1e-18 ? 0 : Math.Clamp(((point.X - a.X) * dx + (point.Y - a.Y) * dy) / length2, 0, 1);
        var distance = DistanceSquared(point.X, point.Y, a.X + t * dx, a.Y + t * dy);
        if (distance < best) { best = distance; bestIndex = index; bestT = t; }
    }

    private static void ProjectAligned(ReferenceModel reference, VisionPoint2D point, int index, int sampleCount,
        out double signed, out double nx, out double ny, out double refX, out double refY, out bool valid)
    {
        var polyline = reference.Polyline;
        if (polyline.Length == 0) { signed = 0; nx = 0; ny = 1; refX = point.X; refY = point.Y; valid = false; return; }
        var mapped = sampleCount <= 1 || polyline.Length == 1
            ? 0
            : (int)Math.Round(index * (polyline.Length - 1d) / (sampleCount - 1));
        mapped = Math.Clamp(mapped, 0, polyline.Length - 1);
        var previous = polyline[Math.Max(0, mapped - 1)];
        var next = polyline[Math.Min(polyline.Length - 1, mapped + 1)];
        var dx = next.X - previous.X;
        var dy = next.Y - previous.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-12) { nx = 0; ny = 1; }
        else { nx = -dy / length; ny = dx / length; }
        var foot = polyline[Math.Clamp(mapped, 0, polyline.Length - 1)];
        refX = foot.X; refY = foot.Y;
        signed = (point.X - refX) * nx + (point.Y - refY) * ny;
        if (reference.ClosedPolyline && !reference.LeftIsOutward) { signed = -signed; nx = -nx; ny = -ny; }
        valid = true;
    }

    private readonly struct ProbeHit(bool defined, double contrast, double polarity, bool saturated, bool refined, double offset)
    {
        public bool Defined { get; } = defined;
        public double Contrast { get; } = contrast;
        public double Polarity { get; } = polarity;
        public bool Saturated { get; } = saturated;
        public bool Refined { get; } = refined;
        public double Offset { get; } = offset;
    }

    private static void ProbeEdges(Request request, ReferenceModel reference, Projection seed, VisionPoint2D[] actual,
        out ProbeHit[] probes, CancellationToken token)
    {
        probes = new ProbeHit[actual.Length];
        if (request.SampleGray is null) return;
        if (!request.ExtractEdge && !request.SuppressLighting && !NeedsQualityProbe(request)) return;
        var radius = request.ExtractEdge ? Math.Clamp(request.SearchRadius, 1, 64) : 3;
        for (var i = 0; i < actual.Length; i++)
        {
            if ((i & 63) == 0) token.ThrowIfCancellationRequested();
            var origin = request.ExtractEdge ? actual[i] : seed.Actual[i];
            probes[i] = ProbeOne(request, origin, seed.Nx[i], seed.Ny[i], radius);
            if (!request.ExtractEdge || !probes[i].Refined) continue;
            actual[i] = new VisionPoint2D(origin.X + probes[i].Offset * seed.Nx[i], origin.Y + probes[i].Offset * seed.Ny[i]);
        }
    }

    private static bool NeedsQualityProbe(Request request) => request.SampleGray is not null;

    private static ProbeHit ProbeOne(Request request, VisionPoint2D origin, double nx, double ny, int radius)
    {
        var sampler = request.SampleGray!;
        var count = radius * 2 + 1;
        var gray = new double[count];
        var defined = new bool[count];
        var saturated = new bool[count];
        var definedCount = 0;
        var saturatedCount = 0;
        for (var step = -radius; step <= radius; step++)
        {
            var index = step + radius;
            if (!sampler(origin.X + step * nx, origin.Y + step * ny, out var value, out var hot)) continue;
            gray[index] = value;
            defined[index] = true;
            definedCount++;
            if (hot || value >= request.SaturationLevel) { saturated[index] = true; saturatedCount++; }
        }
        if (definedCount < Math.Min(count, 3)) return default;
        var hit = EdgeProfileLocator.Locate(gray, defined, saturated, request.EdgeDetector, request.EdgePolarity,
            request.SuppressLighting, request.ContrastThreshold, request.SaturationLevel);
        var mostlySaturated = saturatedCount * 2 >= definedCount;
        if (request.SuppressLighting && (hit.Saturated || mostlySaturated))
            return new ProbeHit(true, hit.Contrast, hit.Polarity, true, false, 0);
        if (request.ContrastThreshold > 0 && hit.Contrast < request.ContrastThreshold)
            return new ProbeHit(true, hit.Contrast, hit.Polarity, hit.Saturated, false, 0);
        return new ProbeHit(true, hit.Contrast, hit.Polarity, hit.Saturated, hit.Found, hit.Offset);
    }

    private static void ApplyProbeFlags(Request request, ProbeHit[] probes, Projection trace)
    {
        if (probes.Length == 0 || request.SampleGray is null) return;
        for (var i = 0; i < trace.Valid.Length; i++)
        {
            if (!probes[i].Defined && request.ExtractEdge) { trace.Valid[i] = false; trace.Uncertain[i] = true; continue; }
            var reject = request.ExtractEdge && !probes[i].Refined;
            reject |= request.SuppressLighting && (probes[i].Saturated || (request.ContrastThreshold > 0 && probes[i].Contrast < request.ContrastThreshold));
            if (!reject) continue;
            trace.Valid[i] = false;
            trace.Uncertain[i] = true;
        }
    }

    private static void ApplyRoiFlags(Request request, Projection trace)
    {
        if (request.InsideRoi is null) return;
        for (var i = 0; i < trace.Actual.Length; i++)
        {
            if (request.InsideRoi(trace.Actual[i].X, trace.Actual[i].Y)) continue;
            trace.Uncertain[i] = true;
        }
    }

    private readonly struct ArcSet(double[] sampleArc, double[] unitArc, double[] prefix)
    {
        public double[] SampleArc { get; } = sampleArc;
        public double[] UnitArc { get; } = unitArc;
        public double[] Prefix { get; } = prefix;
    }

    private static ArcSet BuildArcs(VisionPoint2D[] points, double[] scales, bool closed)
    {
        var count = points.Length;
        var sample = new double[count];
        var unit = new double[count];
        for (var i = 1; i < count; i++)
        {
            sample[i] = Distance(points[i], points[i - 1]);
            unit[i] = sample[i] * 0.5 * (scales[i] + scales[i - 1]);
        }
        if (closed && count > 1)
        {
            sample[0] = Distance(points[0], points[^1]);
            unit[0] = sample[0] * 0.5 * (scales[0] + scales[^1]);
        }
        var prefix = new double[count];
        double sum = 0;
        for (var i = 0; i < count; i++) { sum += unit[i]; prefix[i] = sum; }
        return new ArcSet(sample, unit, prefix);
    }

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
            // 负向（材料缺失）
            if (Math.Abs(peak) >= 2 * threshold && length <= Math.Abs(peak) * 3)
                return "chip";           // 崩缺：深、短
            if (length > Math.Abs(peak) * 8)
                return "crack";          // 裂纹：极细长
            if (length > Math.Abs(peak) * 3)
                return "notch";          // 缺口：中长条
            return "chip";
        }
        if (peak > 0)
        {
            // 正向（材料突出）
            if (length <= Math.Abs(peak) * 6) return "burr";   // 毛刺：高、相对短
            return "burr";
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

/// <summary>沿参考法线的一维边缘定位。灰度已经按法线采样，偏移 0 位于种子点。</summary>
internal static class EdgeProfileLocator
{
    internal readonly struct Hit(bool found, double offset, double contrast, double polarity, bool saturated)
    {
        public bool Found { get; } = found;
        public double Offset { get; } = offset;
        public double Contrast { get; } = contrast;
        public double Polarity { get; } = polarity;
        public bool Saturated { get; } = saturated;
    }

    public static Hit Locate(double[] gray, bool[] defined, bool[] saturated, string method, string polarity,
        bool suppressLighting, double contrastThreshold, double saturationLevel)
    {
        method = method.ToLowerInvariant();
        polarity = polarity.ToLowerInvariant();
        var count = gray.Length;
        var radius = count / 2;
        var values = (double[])gray.Clone();
        if (suppressLighting)
        {
            InpaintSaturated(values, defined, saturated);
            RemoveBackground(values, defined, saturated);
        }
        var gradient = Gradient(values, defined, method);
        if (suppressLighting) Normalize(gradient, values, defined);
        var score = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (!defined[i] || saturated[i] && suppressLighting) continue;
            score[i] = polarity switch
            {
                "darktobright" => gradient[i],
                "brighttodark" => -gradient[i],
                _ => Math.Abs(gradient[i])
            };
        }
        if (method == "canny") SuppressNonMaximum(score);
        var peak = ArgMax(score);
        if (peak < 0 || score[peak] <= 1e-6) return new Hit(false, 0, ContrastAt(values, defined, radius), 0, saturated[radius]);
        double offset = peak - radius;
        if (method is "subpixel" or "gradientpeak") offset += Subpixel(score, peak);
        if (method == "profilefit")
        {
            var fitted = FitLogistic(values, defined, polarity);
            if (!fitted.Found) return new Hit(false, 0, ContrastAt(values, defined, radius), 0, false);
            offset = fitted.Offset;
            peak = Math.Clamp((int)Math.Round(offset + radius, MidpointRounding.AwayFromZero), 0, count - 1);
        }
        var contrast = ContrastAt(values, defined, peak);
        var sign = gradient[Math.Clamp(peak, 0, count - 1)];
        var hot = saturated[Math.Clamp(peak, 0, count - 1)];
        var found = contrastThreshold <= 0 || contrast >= contrastThreshold;
        if (hot && suppressLighting) found = false;
        return new Hit(found, offset, contrast, sign, hot);
    }

    private static void InpaintSaturated(double[] values, bool[] defined, bool[] saturated)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (!saturated[i] || !defined[i]) continue;
            double? left = null;
            double? right = null;
            for (var j = i - 1; j >= 0; j--) if (defined[j] && !saturated[j]) { left = values[j]; break; }
            for (var j = i + 1; j < values.Length; j++) if (defined[j] && !saturated[j]) { right = values[j]; break; }
            values[i] = left is not null && right is not null ? 0.5 * (left.Value + right.Value) : left ?? right ?? values[i];
        }
    }

    private static void RemoveBackground(double[] values, bool[] defined, bool[] saturated)
    {
        double sumT = 0, sumV = 0, sumTT = 0, sumTV = 0;
        var count = 0;
        var quarter = Math.Max(1, values.Length / 5);
        for (var i = 0; i < values.Length; i++)
        {
            if (!defined[i] || saturated[i]) continue;
            if (i >= quarter && i < values.Length - quarter) continue;
            sumT += i; sumV += values[i]; sumTT += i * (double)i; sumTV += i * values[i];
            count++;
        }
        if (count < 2) return;
        double left = 0, right = 0;
        var leftCount = 0;
        var rightCount = 0;
        for (var i = 0; i < quarter; i++)
        {
            if (!defined[i] || saturated[i]) continue;
            left += values[i];
            leftCount++;
        }
        for (var i = values.Length - quarter; i < values.Length; i++)
        {
            if (!defined[i] || saturated[i]) continue;
            right += values[i];
            rightCount++;
        }
        // 剖面两端已经是不同材质时，连线会把真正的边缘当成背景减掉。
        if (leftCount > 0 && rightCount > 0 && Math.Abs(left / leftCount - right / rightCount) > 20) return;
        var denom = count * sumTT - sumT * sumT;
        if (Math.Abs(denom) < 1e-9) return;
        var slope = (count * sumTV - sumT * sumV) / denom;
        var intercept = (sumV - slope * sumT) / count;
        for (var i = 0; i < values.Length; i++) if (defined[i]) values[i] -= intercept + slope * i;
    }

    private static double[] Gradient(double[] values, bool[] defined, string method)
    {
        var gradient = new double[values.Length];
        if (method == "canny") values = Smooth(values, defined);
        for (var i = 1; i < values.Length - 1; i++)
        {
            if (!defined[i] || !defined[i - 1] || !defined[i + 1]) continue;
            gradient[i] = method == "scharr" && i >= 3 && i < values.Length - 3 && defined[i - 3] && defined[i - 2] && defined[i + 2] && defined[i + 3]
                ? (-3 * values[i - 3] - 10 * values[i - 2] - 3 * values[i - 1] + 3 * values[i + 1] + 10 * values[i + 2] + 3 * values[i + 3]) / 32d
                : (values[i + 1] - values[i - 1]) * 0.5;
        }
        return gradient;
    }

    private static double[] Smooth(double[] values, bool[] defined)
    {
        var smoothed = (double[])values.Clone();
        for (var i = 1; i < values.Length - 1; i++)
        {
            if (!defined[i] || !defined[i - 1] || !defined[i + 1]) continue;
            smoothed[i] = (values[i - 1] + 2 * values[i] + values[i + 1]) / 4d;
        }
        return smoothed;
    }

    private static void Normalize(double[] gradient, double[] values, bool[] defined)
    {
        for (var i = 2; i < gradient.Length - 2; i++)
        {
            if (!defined[i]) continue;
            double sum = 0, sum2 = 0; var count = 0;
            for (var k = i - 2; k <= i + 2; k++)
            {
                if (!defined[k]) continue;
                sum += values[k]; sum2 += values[k] * values[k]; count++;
            }
            if (count < 3) continue;
            var variance = Math.Max(0, sum2 / count - Math.Pow(sum / count, 2));
            gradient[i] /= Math.Max(1, Math.Sqrt(variance));
        }
    }

    private static void SuppressNonMaximum(double[] score)
    {
        var copy = (double[])score.Clone();
        for (var i = 1; i < score.Length - 1; i++)
            if (copy[i] < copy[i - 1] || copy[i] < copy[i + 1]) score[i] = 0;
        var high = score.Max() * 0.5;
        if (high <= 0) return;
        var keep = new bool[score.Length];
        for (var i = 0; i < score.Length; i++) keep[i] = score[i] >= high;
        for (var i = 1; i < score.Length - 1; i++)
            if (score[i] >= high * 0.4 && (keep[i - 1] || keep[i + 1])) keep[i] = true;
        for (var i = 0; i < score.Length; i++) if (!keep[i]) score[i] = 0;
    }

    private static int ArgMax(double[] score)
    {
        var best = -1;
        var bestValue = 0d;
        for (var i = 0; i < score.Length; i++)
            if (score[i] > bestValue) { bestValue = score[i]; best = i; }
        return best;
    }

    private static double Subpixel(double[] score, int peak)
    {
        if (peak <= 0 || peak >= score.Length - 1) return 0;
        var y0 = score[peak - 1];
        var y1 = score[peak];
        var y2 = score[peak + 1];
        var denom = y0 - 2 * y1 + y2;
        if (Math.Abs(denom) < 1e-9) return 0;
        return Math.Clamp(0.5 * (y0 - y2) / denom, -1, 1);
    }

    private static Hit FitLogistic(double[] values, bool[] defined, string polarity)
    {
        var best = double.MaxValue;
        var bestOffset = 0d;
        var bestSign = 0d;
        var bestContrast = 0d;
        for (var i = 2; i < values.Length - 2; i++)
        {
            double low = 0, high = 0; var lowCount = 0; var highCount = 0;
            for (var k = 0; k < values.Length; k++)
            {
                if (!defined[k]) continue;
                if (k < i - 1) { low += values[k]; lowCount++; }
                else if (k > i + 1) { high += values[k]; highCount++; }
            }
            if (lowCount == 0 || highCount == 0) continue;
            low /= lowCount; high /= highCount;
            var sign = high - low;
            if (polarity == "darktobright" && sign <= 0) continue;
            if (polarity == "brighttodark" && sign >= 0) continue;
            double error = 0;
            for (var k = 0; k < values.Length; k++)
            {
                if (!defined[k]) continue;
                var model = low + (high - low) / (1 + Math.Exp(-(k - i) / 1.25));
                var delta = values[k] - model;
                error += delta * delta;
            }
            if (error < best) { best = error; bestOffset = i - values.Length / 2d; bestSign = sign; bestContrast = Math.Abs(sign); }
        }
        return best < double.MaxValue / 2 ? new Hit(true, bestOffset, bestContrast, bestSign, false) : default;
    }

    private static double ContrastAt(double[] values, bool[] defined, int center)
    {
        double left = 0, right = 0; var leftCount = 0; var rightCount = 0;
        for (var k = Math.Max(0, center - 3); k <= Math.Min(values.Length - 1, center + 3); k++)
        {
            if (!defined[k] || k == center) continue;
            if (k < center) { left += values[k]; leftCount++; }
            else { right += values[k]; rightCount++; }
        }
        if (leftCount == 0 || rightCount == 0) return 0;
        return Math.Abs(right / rightCount - left / leftCount);
    }
}
