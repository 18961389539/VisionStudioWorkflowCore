namespace VisionStudio.Algorithms;

/// <summary>
/// 边缘缺陷度量：把有序边缘点投影到参考边上，用法向有符号距离找出缺口、崩边和毛刺。
/// 参考边可以是名义直线/圆、稳健拟合、黄金轮廓、上一帧或 CAD 折线。
/// 距离和长度在调用方给出的测量单位中比较；点坐标保持样本坐标系。
/// </summary>
public static partial class EdgeDefectAlgorithms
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

        if (mode is "goldenImage" or "previousFrame" or "cad" or "polyline")
        {
            var polyline = request.ReferenceSamples ?? samples;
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
}
