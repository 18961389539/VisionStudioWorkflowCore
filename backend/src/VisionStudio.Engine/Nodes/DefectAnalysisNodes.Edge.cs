using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 边缘缺陷（defect.edgeDefect）：把实际边缘投影到参考边的法线上，输出缺口、崩边和毛刺。
/// 默认 referenceMode=nominal，直线/圆、偏差门限和区段合并与原配方一致。
/// </summary>
public sealed class EdgeDefectNode : IVisionNodeExecutor
{
    public string Type => "defect.edgeDefect";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var samples = context.Require<IReadOnlyList<VisionPoint2D>>("samples");
        if (samples.Count > 20000)
            throw new InvalidOperationException("defect.edgeDefect sample budget exceeded (max 20000 points).");
        for (var index = 0; index < samples.Count; index++)
            if (!double.IsFinite(samples[index].X) || !double.IsFinite(samples[index].Y))
                throw new InvalidOperationException($"defect.edgeDefect sample {index} is not finite ({samples[index].X},{samples[index].Y}); no defects were produced.");
        if (samples.Count < 3)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing($"edge defects need at least 3 samples, got {samples.Count}", timer));
        }

        var options = ReadOptions(node);
        var nominal = ReadNominal(context, options.ReferenceMode);
        var referenceSamples = ReadPoints(context, "referenceSamples", options.ReferenceMode);
        var supportSamples = ReadOptionalPoints(context, "supportSamples");
        var previous = ReadOptionalNumbers(context, "previousDeviations");
        var scales = ReadOptionalNumbers(context, "scaleProfile");
        if (previous is not null && previous.Count != samples.Count)
            throw new InvalidOperationException("defect.edgeDefect previousDeviations length must equal the sample count.");
        if (options.ReferenceMode is "goldenImage" or "previousFrame" or "cad" && referenceSamples is null)
            throw new InvalidOperationException($"defect.edgeDefect referenceMode={options.ReferenceMode} requires referenceSamples.");
        if (options.ReferenceMode == "fittedGeometry" && options.FittedShape == "polyline" && referenceSamples is null)
            throw new InvalidOperationException("defect.edgeDefect fittedShape=polyline requires referenceSamples.");
        if (referenceSamples is { Count: < 2 })
            throw new InvalidOperationException("defect.edgeDefect referenceSamples must contain at least 2 finite points.");

        var canvasWidth = options.CanvasWidth;
        var canvasHeight = options.CanvasHeight;
        var outsideCanvas = 0;
        if (canvasWidth > 0)
            for (var index = 0; index < samples.Count; index++)
                if (samples[index].X < 0 || samples[index].Y < 0 || samples[index].X >= canvasWidth || samples[index].Y >= canvasHeight)
                    outsideCanvas++;

        VisionRoi? roi = context.TryGetValue("roi", out var roiValue) ? roiValue.Require<VisionRoi>("roi") : null;
        var priorHits = 0;
        if (context.TryGetValue("priorHits", out var priorValue))
        {
            var prior = priorValue.Require<long>("priorHits");
            if (prior < 0 || prior > 100000)
                throw new InvalidOperationException("defect.edgeDefect priorHits must be within 0..100000.");
            priorHits = (int)prior;
        }

        EdgeDefectAlgorithms.Result analyzed;
        VisionImage preview;
        if (context.TryGetValue("image", out var imageValue))
        {
            var image = imageValue.Require<VisionImage>("image");
            var gray = ToGray8(image.Mat, out var owned);
            try
            {
                if (options.ExtractEdge && (gray.Empty() || gray.Width < 2 || gray.Height < 2))
                    throw new InvalidOperationException("defect.edgeDefect extractEdge requires an image with at least 2x2 pixels.");
                analyzed = EdgeDefectAlgorithms.Analyze(BuildRequest(samples, options, nominal, referenceSamples, supportSamples, previous, scales, outsideCanvas, roi, priorHits, gray, options.SaturationLevel, cancellationToken));
            }
            finally { if (owned) gray.Dispose(); }
        }
        else
        {
            if (options.ExtractEdge)
                throw new InvalidOperationException("defect.edgeDefect extractEdge requires the image port.");
            analyzed = EdgeDefectAlgorithms.Analyze(BuildRequest(samples, options, nominal, referenceSamples, supportSamples, previous, scales, outsideCanvas, roi, priorHits, null, options.SaturationLevel, cancellationToken));
        }
        preview = options.EmitPreview ? RenderPreview(analyzed, options, canvasWidth, canvasHeight) : Placeholder();
        timer.Stop();
        return ValueTask.FromResult(Package(analyzed, options, samples.Count, canvasWidth, canvasHeight, timer, preview));
    }

    private static EdgeDefectAlgorithms.Request BuildRequest(
        IReadOnlyList<VisionPoint2D> samples, Options options, Nominal nominal,
        IReadOnlyList<VisionPoint2D>? referenceSamples, IReadOnlyList<VisionPoint2D>? supportSamples,
        IReadOnlyList<double>? previous, IReadOnlyList<double>? scales, int outsideCanvas, VisionRoi? roi,
        int priorHits, Mat? gray, double saturation, CancellationToken cancellationToken)
    {
        var pixels = gray;
        EdgeDefectAlgorithms.EdgeGraySampler? sampler = pixels is null ? null : (double x, double y, out double value, out bool hot) =>
        {
            hot = false;
            if (!SampleBilinear(pixels!, x, y, out value)) return false;
            hot = value >= saturation;
            return true;
        };
        return new EdgeDefectAlgorithms.Request
        {
            Samples = samples,
            ReferenceMode = options.ReferenceMode,
            FittedShape = options.FittedShape,
            NominalLine = nominal.Line,
            NominalCircle = nominal.Circle,
            ReferenceSamples = referenceSamples,
            SupportSamples = supportSamples,
            PreviousDeviations = previous,
            Scales = scales,
            Scale = options.Scale,
            Closed = options.Closed,
            Polarity = options.Polarity,
            MaxDeviation = options.MaxDeviation,
            ExitDeviation = options.ExitDeviation,
            MinSegmentLength = options.MinSegmentLength,
            MergeGap = options.MergeGap,
            MaxSampleJump = options.MaxSampleJump,
            MinDefectDepth = options.MinDefectDepth,
            MinDefectLength = options.MinDefectLength,
            MaxDefectWidth = options.MaxDefectWidth,
            MinDefectArea = options.MinDefectArea,
            MinDefectContinuity = options.MinDefectContinuity,
            MinConsecutivePoints = options.MinConsecutivePoints,
            MinDefectCount = options.MinDefectCount,
            MaxDefectCount = options.MaxDefectCount,
            GuardBand = options.GuardBand,
            MajorDepth = options.MajorDepth,
            CriticalDepth = options.CriticalDepth,
            CriticalArcStart = options.CriticalArcStart,
            CriticalArcEnd = options.CriticalArcEnd,
            SortBy = options.SortBy,
            ExtractEdge = options.ExtractEdge,
            SuppressLighting = options.SuppressLighting,
            EdgeDetector = options.EdgeDetector,
            EdgePolarity = options.EdgePolarity,
            SearchRadius = options.SearchRadius,
            ContrastThreshold = options.ContrastThreshold,
            SaturationLevel = options.SaturationLevel,
            RequireEdgeQuality = options.RequireEdgeQuality,
            MinEdgeQuality = options.MinEdgeQuality,
            MaxOutsideRatio = options.MaxOutsideRatio,
            SamplesOutsideCanvas = outsideCanvas,
            InsideRoi = roi is null ? null : (x, y) => Contains(roi, x, y),
            ConfirmationFrames = options.ConfirmationFrames,
            PriorHits = priorHits,
            SupportOverlap = options.SupportOverlap,
            SampleGray = sampler,
            CancellationToken = cancellationToken
        };
    }

    private readonly record struct Nominal(VisionLine2D? Line, VisionCircle? Circle);

    private readonly record struct Options(
        string ReferenceMode, string FittedShape, string Polarity, double MaxDeviation, double ExitDeviation,
        double MinSegmentLength, double MergeGap, double MaxSampleJump, bool Closed,
        double MinDefectDepth, double MinDefectLength, double MaxDefectWidth, double MinDefectArea, double MinDefectContinuity,
        int MinConsecutivePoints, int MinDefectCount, int MaxDefectCount, double GuardBand,
        double MajorDepth, double CriticalDepth, double CriticalArcStart, double CriticalArcEnd, string SortBy,
        bool ExtractEdge, bool SuppressLighting, string EdgeDetector, string EdgePolarity, int SearchRadius,
        double ContrastThreshold, double SaturationLevel, bool RequireEdgeQuality, double MinEdgeQuality, double MaxOutsideRatio,
        string MeasurementUnit, double Scale, string CalibrationId, string CalibrationVersion,
        int CanvasWidth, int CanvasHeight, int ConfirmationFrames, double SupportOverlap, bool EmitPreview,
        double EdgeDirectionDeg, double EdgeDirectionToleranceDeg);

    private static Options ReadOptions(NodeDefinition node)
    {
        var mode = Normalize(node.GetString("referenceMode", "nominal"), "nominal",
            ["nominal", "goldenimage", "fittedgeometry", "previousframe", "cad", "polyline"],
            "defect.edgeDefect referenceMode must be nominal, polyline, goldenImage, fittedGeometry, previousFrame or cad.");
        mode = mode switch
        {
            "goldenimage" => "goldenImage",
            "fittedgeometry" => "fittedGeometry",
            "previousframe" => "previousFrame",
            _ => mode
        };
        var shape = Normalize(node.GetString("fittedShape", "auto"), "auto",
            ["auto", "line", "circle", "ellipse", "polyline"],
            "defect.edgeDefect fittedShape must be auto, line, circle, ellipse or polyline.");
        var polarity = Normalize(node.GetString("polarity", "both"), "both", ["both", "excess", "short"],
            "defect.edgeDefect polarity must be both, excess or short.");
        var maxDeviation = RequireFinite(node, "maxDeviation", 0.5, 0, true, "defect.edgeDefect maxDeviation must be > 0.");
        var exitDeviation = RequireFinite(node, "exitDeviation", 0, 0, false, "defect.edgeDefect exitDeviation must be >= 0 (0 uses maxDeviation).");
        var minLength = RequireFinite(node, "minSegmentLength", 5, 0, false, "defect.edgeDefect minSegmentLength must be >= 0.");
        var mergeGap = RequireFinite(node, "mergeGapPx", 2, 0, false, "defect.edgeDefect mergeGapPx must be >= 0.");
        var maxJump = RequireFinite(node, "maxSampleJumpPx", 0, 0, false, "defect.edgeDefect maxSampleJumpPx must be >= 0 (0 disables the jump gate).");
        var canvasWidth = node.GetInt("canvasWidth", 0);
        var canvasHeight = node.GetInt("canvasHeight", 0);
        if (canvasWidth is < 0 or > 32768 || canvasHeight is < 0 or > 32768 || (canvasWidth == 0) != (canvasHeight == 0))
            throw new InvalidOperationException("defect.edgeDefect canvasWidth and canvasHeight must both be 0 (sample extents) or both positive within 1..32768.");
        var unit = Normalize(node.GetString("measurementUnit", "px"), "px", ["px", "mm", "um"],
            "defect.edgeDefect measurementUnit must be px, mm or um.");
        var scale = RequireFinite(node, "scale", 1, 0, true, "defect.edgeDefect scale must be > 0.");
        var sortBy = Normalize(node.GetString("sortBy", "position"), "position",
            ["position", "severity", "length", "depth", "confidence"],
            "defect.edgeDefect sortBy must be position, severity, length, depth or confidence.");
        var detector = Normalize(node.GetString("edgeDetector", "gradientPeak"), "gradientpeak",
            ["gradientpeak", "sobel", "scharr", "canny", "subpixel", "profilefit"],
            "defect.edgeDefect edgeDetector must be gradientPeak, sobel, scharr, canny, subpixel or profileFit.");
        var edgePolarity = Normalize(node.GetString("edgePolarity", "any"), "any",
            ["any", "darktobright", "brighttodark"],
            "defect.edgeDefect edgePolarity must be any, darkToBright or brightToDark.");
        var search = node.GetInt("searchRadiusPx", 8);
        if (search is < 1 or > 64) throw new InvalidOperationException("defect.edgeDefect searchRadiusPx must be within 1..64.");
        var consecutive = node.GetInt("minConsecutivePoints", 1);
        if (consecutive < 1) throw new InvalidOperationException("defect.edgeDefect minConsecutivePoints must be >= 1.");
        var confirmation = node.GetInt("confirmationFrames", 1);
        if (confirmation is < 1 or > 100) throw new InvalidOperationException("defect.edgeDefect confirmationFrames must be within 1..100.");
        var saturation = RequireFinite(node, "saturationLevel", 250, 0, false, "defect.edgeDefect saturationLevel must be within 0..255.");
        if (saturation > 255) throw new InvalidOperationException("defect.edgeDefect saturationLevel must be within 0..255.");
        return new Options(mode, shape, polarity, maxDeviation, exitDeviation, minLength, mergeGap, maxJump, node.GetBool("closedContour", false),
            RequireNonNegative(node, "minDefectDepth"), RequireNonNegative(node, "minDefectLength"), RequireNonNegative(node, "maxDefectWidth"),
            RequireNonNegative(node, "minDefectArea"), RequireUnit(node, "minDefectContinuity"), consecutive,
            RequireCount(node, "minDefectCount"), RequireCount(node, "maxDefectCount"), RequireNonNegative(node, "guardBand"),
            RequireNonNegative(node, "majorDepth"), RequireNonNegative(node, "criticalDepth"),
            node.GetDouble("criticalArcStart", 0), node.GetDouble("criticalArcEnd", 0), sortBy,
            node.GetBool("extractEdge", false), node.GetBool("suppressLighting", false), detector, edgePolarity, search,
            RequireNonNegative(node, "contrastThreshold"), saturation, node.GetBool("requireEdgeQuality", false),
            RequireUnit(node, "minEdgeQuality", 0.35), RequireUnit(node, "maxOutsideRatio", 1),
            unit, scale, node.GetString("calibrationId", "") ?? "", node.GetString("calibrationVersion", "") ?? "",
            canvasWidth, canvasHeight, confirmation, RequireUnit(node, "supportOverlap", 0.5), node.GetBool("emitPreview", false),
            node.GetDouble("edgeDirectionDeg", -1), node.GetDouble("edgeDirectionToleranceDeg", 25));
    }

    private static Nominal ReadNominal(NodeExecutionContext context, string mode)
    {
        var hasLine = context.TryGetValue("nominalLine", out var lineValue);
        var hasCircle = context.TryGetValue("nominalCircle", out var circleValue);
        if (mode != "nominal")
        {
            VisionLine2D? line = hasLine ? lineValue.Require<VisionLine2D>("nominalLine") : null;
            VisionCircle? circle = hasCircle ? circleValue.Require<VisionCircle>("nominalCircle") : null;
            return new Nominal(line, circle);
        }
        if (hasLine == hasCircle)
            throw new InvalidOperationException("defect.edgeDefect requires exactly one nominal: nominalLine or nominalCircle.");
        if (hasLine)
        {
            var line = lineValue.Require<VisionLine2D>("nominalLine");
            if (!double.IsFinite(line.Start.X) || !double.IsFinite(line.Start.Y) || !double.IsFinite(line.End.X) || !double.IsFinite(line.End.Y))
                throw new InvalidOperationException("defect.edgeDefect nominalLine coordinates must be finite.");
            var dx = line.End.X - line.Start.X;
            var dy = line.End.Y - line.Start.Y;
            if (dx * dx + dy * dy < 1e-18) throw new InvalidOperationException("defect.edgeDefect nominalLine must have non-zero length.");
            return new Nominal(line, null);
        }
        var nominalCircle = circleValue.Require<VisionCircle>("nominalCircle");
        if (!double.IsFinite(nominalCircle.X) || !double.IsFinite(nominalCircle.Y) || !double.IsFinite(nominalCircle.Radius))
            throw new InvalidOperationException("defect.edgeDefect nominalCircle must have finite centre and radius.");
        if (nominalCircle.Radius <= 0) throw new InvalidOperationException("defect.edgeDefect nominalCircle radius must be positive.");
        return new Nominal(null, nominalCircle);
    }

    private static IReadOnlyList<VisionPoint2D>? ReadPoints(NodeExecutionContext context, string port, string mode)
    {
        if (!context.TryGetValue(port, out var value)) return null;
        var points = value.Require<IReadOnlyList<VisionPoint2D>>(port);
        if (points.Count > 20000) throw new InvalidOperationException($"defect.edgeDefect {port} budget exceeded (max 20000 points).");
        for (var i = 0; i < points.Count; i++)
            if (!double.IsFinite(points[i].X) || !double.IsFinite(points[i].Y))
                throw new InvalidOperationException($"defect.edgeDefect {port} point {i} is not finite.");
        return mode == "nominal" ? null : points;
    }

    private static IReadOnlyList<VisionPoint2D>? ReadOptionalPoints(NodeExecutionContext context, string port)
    {
        if (!context.TryGetValue(port, out var value)) return null;
        var points = value.Require<IReadOnlyList<VisionPoint2D>>(port);
        if (points.Count > 20000) throw new InvalidOperationException($"defect.edgeDefect {port} budget exceeded (max 20000 points).");
        return points;
    }

    private static IReadOnlyList<double>? ReadOptionalNumbers(NodeExecutionContext context, string port)
    {
        if (!context.TryGetValue(port, out var value)) return null;
        var numbers = value.Require<IReadOnlyList<double>>(port);
        if (numbers.Count > 20000) throw new InvalidOperationException($"defect.edgeDefect {port} budget exceeded (max 20000 values).");
        return numbers;
    }

    private static NodeExecutorResult Package(EdgeDefectAlgorithms.Result result, Options options, int sampleCount,
        int canvasWidth, int canvasHeight, Stopwatch timer, VisionImage preview)
    {
        var detections = new List<VisionDetection>(result.Confirmed.Count);
        var segments = new List<object>(result.Confirmed.Count);
        foreach (var item in result.Confirmed)
        {
            var width = Math.Max(1, item.MaxX - item.MinX);
            var height = Math.Max(1, item.MaxY - item.MinY);
            var box = new VisionRectangle2D(item.MinX, item.MinY, width, height);
            detections.Add(new VisionDetection(item.Index, item.CenterX, item.CenterY, width, height, item.Area, item.Length, 0,
                new VisionCircle(item.CenterX, item.CenterY, Math.Max(width, height) / 2), box, item.Confidence, ClassId(item.Classification)));
            segments.Add(new
            {
                index = item.Index, defectId = item.DefectId, startIndex = item.StartIndex, endIndex = item.EndIndex,
                wrappedClosedSeam = item.Wrapped, classification = item.Classification,
                defectType = item.Classification,
                // 起止位置
                start = new { x = Math.Round(item.StartX, 3), y = Math.Round(item.StartY, 3) },
                end = new { x = Math.Round(item.EndX, 3), y = Math.Round(item.EndY, 3) },
                // 类型专用量
                chipDepth = item.Classification == "chip" || item.Depth < 0 ? Math.Round(Math.Abs(item.Depth), 4) : 0,
                burrHeight = item.Classification == "burr" || item.Depth > 0 ? Math.Round(Math.Abs(item.Depth), 4) : 0,
                notchLength = item.Classification == "notch" ? Math.Round(item.Length, 3) : 0,
                length = Math.Round(item.Length, 3), area = Math.Round(item.Area, 3), depth = Math.Round(item.Depth, 4),
                maxDepth = Math.Round(item.AbsoluteDepth, 4),
                x = Math.Round(item.CenterX, 3), y = Math.Round(item.CenterY, 3)
            });
        }
        var defectsJson = JsonSerializer.Serialize(new
        {
            algorithmVersion = result.AlgorithmVersion,
            measurementUnit = options.MeasurementUnit,
            calibrationId = options.CalibrationId,
            calibrationVersion = options.CalibrationVersion,
            scaleUsed = options.Scale,
            referenceMode = result.ReferenceMode,
            referenceShape = result.ReferenceShape,
            normalConvention = result.NormalConvention,
            defects = result.Defects.Select(Describe).ToArray()
        });
        var profile = result.Trace;
        var profileJson = JsonSerializer.Serialize(new
        {
            count = profile.Actual.Length,
            signedDeviation = Round(profile.SignedDeviation),
            absoluteDeviation = Round(profile.AbsoluteDeviation),
            normalX = Round(profile.NormalX), normalY = Round(profile.NormalY),
            referenceX = Round(profile.ReferenceX), referenceY = Round(profile.ReferenceY),
            actualX = Round(profile.Actual.Select(point => point.X).ToArray()),
            actualY = Round(profile.Actual.Select(point => point.Y).ToArray()),
            valid = profile.Valid, uncertain = profile.Uncertain,
            actualCurvature = Round(profile.ActualCurvature), referenceCurvature = Round(profile.ReferenceCurvature)
        });
        var anomalies = new List<int>();
        for (var i = 0; i < profile.AbsoluteDeviation.Length && anomalies.Count < 256; i++)
            if (profile.Valid[i] && profile.AbsoluteDeviation[i] > options.MaxDeviation) anomalies.Add(i);
        var evidenceJson = JsonSerializer.Serialize(new
        {
            algorithmVersion = result.AlgorithmVersion,
            reference = new
            {
                referenceMode = result.ReferenceMode, referenceShape = result.ReferenceShape,
                normalConvention = result.NormalConvention, valid = result.ReferenceValid, reason = result.Reason
            },
            calibration = new
            {
                measurementUnit = options.MeasurementUnit, calibrationId = options.CalibrationId,
                calibrationVersion = options.CalibrationVersion, scaleUsed = options.Scale
            },
            quality = new
            {
                edgeQuality = result.EdgeQuality, validSampleRatio = result.ValidSampleRatio,
                contrastScore = result.ContrastScore, contrastKnown = result.ContrastKnown,
                polarityConsistency = result.PolarityConsistency, polarityKnown = result.PolarityKnown,
                referenceFitError = result.ReferenceFitError, frameConsistency = result.FrameConsistency,
                consistencyKnown = result.ConsistencyKnown
            },
            parameters = new
            {
                maxDeviation = options.MaxDeviation, polarity = options.Polarity,
                minSegmentLength = options.MinSegmentLength, mergeGap = options.MergeGap, exitDeviation = options.ExitDeviation,
                minDefectDepth = options.MinDefectDepth, minDefectLength = options.MinDefectLength,
                maxDefectWidth = options.MaxDefectWidth, minDefectArea = options.MinDefectArea,
                guardBand = options.GuardBand, extractEdge = options.ExtractEdge, edgeDetector = options.EdgeDetector,
                suppressLighting = options.SuppressLighting, confirmationFrames = options.ConfirmationFrames
            },
            anomalyIndices = anomalies,
            defectRegions = result.Defects.Select(item => new { item.DefectId, item.StartIndex, item.EndIndex, item.Status, item.Classification }).ToArray(),
            sampleCount
        });
        var sampleDiagnosticsJson = JsonSerializer.Serialize(result.SampleDiagnostics);
        var diagnostics = CoordinateValidation.Diagnostics(
            "defect.edgeDefect", ("count", detections.Count), ("samples", sampleCount),
            ("maxDeviation", options.MaxDeviation), ("exitDeviation", options.ExitDeviation), ("polarity", options.Polarity),
            ("closedContour", options.Closed), ("fitResidual", result.FitResidual), ("sampleDiagnostics", sampleDiagnosticsJson),
            ("minSegmentLength", options.MinSegmentLength), ("mergeGapPx", options.MergeGap),
            ("maxDepth", result.MaxDepth), ("totalLength", result.TotalLength),
            ("areaDefinition", "trapezoidal-deviation-area"), ("lengthDefinition", "sampled-arc-length"),
            ("canvas", canvasWidth > 0 ? $"{canvasWidth}x{canvasHeight}" : "sample-extents"),
            ("samplesOutsideCanvasCount", result.SamplesOutsideCanvas), ("sampleJumpCount", result.SampleJumpCount),
            ("nominal", result.ReferenceShape), ("nominalType", result.ReferenceShape),
            ("referenceMode", result.ReferenceMode), ("referenceFitError", result.ReferenceFitError),
            ("edgeQuality", result.EdgeQuality), ("judgment", result.Judgment), ("guardBandStatus", result.GuardBandStatus),
            ("measurementUnit", options.MeasurementUnit), ("scaleUsed", options.Scale),
            ("calibrationId", options.CalibrationId), ("calibrationVersion", options.CalibrationVersion),
            ("algorithmVersion", result.AlgorithmVersion), ("reason", result.Reason),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        var overlays = BuildOverlays(result, options.MaxDeviation / options.Scale);
        var typeCounts = result.Confirmed
            .GroupBy(i => i.Classification)
            .ToDictionary(g => g.Key, g => g.Count());
        var maxArea = result.Confirmed.Count == 0 ? 0 : result.Confirmed.Max(i => i.Area);
        var maxDepth = result.MaxDepth;
        // 边缘方向约束：缺陷切向须落在 edgeDirectionDeg ± tolerance 内；-1 关闭。
        var directionRejected = 0;
        var confirmed = result.Confirmed;
        if (options.EdgeDirectionDeg >= 0)
        {
            var tol = options.EdgeDirectionToleranceDeg <= 0 ? 25 : options.EdgeDirectionToleranceDeg;
            var kept = new List<EdgeDefectAlgorithms.DefectItem>();
            foreach (var item in confirmed)
            {
                var dx = item.EndX - item.StartX;
                var dy = item.EndY - item.StartY;
                var angle = Math.Atan2(dy, dx) * 180 / Math.PI;
                var delta = Math.Abs(((angle - options.EdgeDirectionDeg) % 180 + 180) % 180);
                if (delta > tol && delta < 180 - tol) { directionRejected++; continue; }
                kept.Add(item);
            }
            confirmed = kept;
        }
        return new NodeExecutorResult(
            Outputs(detections, result, options, segments, sampleDiagnosticsJson, defectsJson, profileJson, evidenceJson, diagnostics, preview),
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["count"] = detections.Count, ["maxDepth"] = Math.Round(maxDepth, 4),
                ["maxArea"] = Math.Round(maxArea, 3),
                ["typeCounts"] = typeCounts,
                ["directionRejectedCount"] = directionRejected,
                ["edgeDirectionDeg"] = options.EdgeDirectionDeg,
                ["totalLength"] = Math.Round(result.TotalLength, 3), ["nominal"] = result.ReferenceShape,
                ["fitResidual"] = result.FitResidual, ["sampleDiagnosticsJson"] = sampleDiagnosticsJson,
                ["canvas"] = canvasWidth > 0 ? $"{canvasWidth}x{canvasHeight}" : "sample-extents",
                ["samplesOutsideCanvasCount"] = result.SamplesOutsideCanvas,
                ["samplesOutsideRoiCount"] = result.SamplesOutsideRoi,
                ["exitDeviation"] = options.ExitDeviation, ["closedContour"] = options.Closed,
                ["referenceMode"] = result.ReferenceMode, ["referenceFitError"] = result.ReferenceFitError,
                ["edgeQuality"] = result.EdgeQuality, ["judgment"] = result.Judgment,
                ["measurementUnit"] = options.MeasurementUnit, ["scaleUsed"] = options.Scale,
                ["calibrationId"] = options.CalibrationId, ["calibrationVersion"] = options.CalibrationVersion,
                ["algorithmVersion"] = result.AlgorithmVersion,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }, overlays);
    }

    private static Dictionary<string, VisionValue> Outputs(
        List<VisionDetection> detections, EdgeDefectAlgorithms.Result result, Options options, List<object> segments,
        string sampleDiagnosticsJson, string defectsJson, string profileJson, string evidenceJson, string diagnostics, VisionImage preview) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["detections"] = VisionValue.Detections(detections.ToArray()),
            ["count"] = VisionValue.Integer(detections.Count),
            ["maxDepth"] = VisionValue.Double(result.MaxDepth),
            ["maxArea"] = VisionValue.Double(result.Confirmed.Count == 0 ? 0 : result.Confirmed.Max(i => i.Area)),
            ["totalLength"] = VisionValue.Double(result.TotalLength),
            ["segmentsJson"] = VisionValue.String(JsonSerializer.Serialize(segments)),
            ["defectType"] = VisionValue.String(result.Confirmed.Count == 0 ? "none" : result.Confirmed[0].Classification),
            ["sampleDiagnosticsJson"] = VisionValue.String(sampleDiagnosticsJson),
            ["defectsJson"] = VisionValue.String(defectsJson),
            ["profileJson"] = VisionValue.String(profileJson),
            ["edgeProfileJson"] = VisionValue.String(profileJson),
            ["edgeQuality"] = VisionValue.Double(result.EdgeQuality),
            ["validSampleRatio"] = VisionValue.Double(result.ValidSampleRatio),
            ["contrastScore"] = VisionValue.Double(result.ContrastScore),
            ["polarityConsistency"] = VisionValue.Double(result.PolarityConsistency),
            ["referenceFitError"] = VisionValue.Double(result.ReferenceFitError),
            ["severity"] = VisionValue.String(result.Severity),
            ["judgment"] = VisionValue.String(result.Judgment),
            ["guardBandStatus"] = VisionValue.String(result.GuardBandStatus),
            ["measurementUnit"] = VisionValue.String(options.MeasurementUnit),
            ["calibrationId"] = VisionValue.String(options.CalibrationId),
            ["calibrationVersion"] = VisionValue.String(options.CalibrationVersion),
            ["scaleUsed"] = VisionValue.Double(options.Scale),
            ["frameConsistency"] = VisionValue.Double(result.FrameConsistency),
            ["candidateCount"] = VisionValue.Integer(result.CandidateCount),
            ["confirmedCount"] = VisionValue.Integer(result.ConfirmedCount),
            ["evidenceJson"] = VisionValue.String(evidenceJson),
            ["overlay"] = VisionValue.Image(preview),
            ["found"] = VisionValue.Boolean(detections.Count > 0),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };

    private static object Describe(EdgeDefectAlgorithms.DefectItem item) => new
    {
        defectId = item.DefectId,
        classification = item.Classification,
        startPosition = new { x = Round(item.StartX), y = Round(item.StartY) },
        endPosition = new { x = Round(item.EndX), y = Round(item.EndY) },
        centerPosition = new { x = Round(item.CenterX), y = Round(item.CenterY) },
        referencePosition = new { x = Round(item.ReferenceX), y = Round(item.ReferenceY) },
        actualPosition = new { x = Round(item.ActualX), y = Round(item.ActualY) },
        normalDirection = new { x = Round(item.NormalX), y = Round(item.NormalY) },
        length = Round(item.Length), width = Round(item.Width), depth = Round(item.Depth), area = Round(item.Area),
        peakDeviation = Round(item.PeakDeviation), meanDeviation = Round(item.MeanDeviation),
        signedDeviation = Round(item.Depth), absoluteDeviation = Round(item.AbsoluteDepth),
        severity = item.Severity, severityScore = Round(item.SeverityScore), confidence = Round(item.Confidence),
        continuity = Round(item.Continuity), actualCurvature = Round(item.ActualCurvature),
        referenceCurvature = Round(item.ReferenceCurvature), curvatureDelta = Round(item.CurvatureDelta),
        cornerRadiusChange = Round(item.CornerRadiusChange), chamferLength = Round(item.ChamferLength), filletCut = Round(item.FilletCut),
        deviationUncertainty = Round(item.DeviationUncertainty), lengthUncertainty = Round(item.LengthUncertainty),
        depthUncertainty = Round(item.DepthUncertainty), confidenceInterval = Round(item.ConfidenceInterval),
        guardBandStatus = item.GuardBandStatus, status = item.Status,
        startIndex = item.StartIndex, endIndex = item.EndIndex, wrappedClosedSeam = item.Wrapped,
        mixedPolarity = item.MixedPolarity, chipPeak = Round(item.ChipPeak), burrPeak = Round(item.BurrPeak)
    };

    private static List<VisionOverlay> BuildOverlays(EdgeDefectAlgorithms.Result result, double tolerance)
    {
        var overlays = new List<VisionOverlay>();
        var trace = result.Trace;
        if (trace.Actual.Length == 0) return overlays;
        var stride = Math.Max(1, trace.Actual.Length / 800);
        overlays.Add(new VisionOverlay("edge-reference", VisionOverlayType.Polyline, Points: Polyline(trace.ReferenceX, trace.ReferenceY, stride), Stroke: "#8c8c8c", StrokeWidth: 1.5));
        overlays.Add(new VisionOverlay("edge-actual", VisionOverlayType.Polyline, Points: trace.Actual.Where((_, index) => index % stride == 0).Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray(), Stroke: "#1677ff", StrokeWidth: 1.5));
        overlays.Add(new VisionOverlay("edge-tolerance-plus", VisionOverlayType.Polyline, Points: Offset(trace, tolerance, stride), Stroke: "#faad14", StrokeWidth: 1));
        overlays.Add(new VisionOverlay("edge-tolerance-minus", VisionOverlayType.Polyline, Points: Offset(trace, -tolerance, stride), Stroke: "#faad14", StrokeWidth: 1));
        foreach (var item in result.Confirmed)
        {
            var colour = item.Severity switch { "critical" => "#ff4d4f", "major" => "#fa8c16", _ => "#fadb14" };
            overlays.Add(new VisionOverlay($"edge-defect-{item.DefectId}", VisionOverlayType.Line,
                X: item.ReferenceX, Y: item.ReferenceY, X2: item.ActualX, Y2: item.ActualY, Stroke: colour, StrokeWidth: item.AbsoluteDepth >= result.MaxDepth && result.MaxDepth > 0 ? 3 : 2,
                Label: item.DefectId.ToString()));
            overlays.Add(new VisionOverlay($"edge-defect-label-{item.DefectId}", VisionOverlayType.Text,
                X: item.ActualX, Y: item.ActualY, Label: $"{item.DefectId}:{item.Classification}", Stroke: colour));
        }
        return overlays;
    }

    private static VisionImage RenderPreview(EdgeDefectAlgorithms.Result result, Options options, int canvasWidth, int canvasHeight)
    {
        var trace = result.Trace;
        if (trace.Actual.Length == 0) return Placeholder();
        double minX = trace.Actual.Min(point => point.X), minY = trace.Actual.Min(point => point.Y);
        double maxX = trace.Actual.Max(point => point.X), maxY = trace.Actual.Max(point => point.Y);
        foreach (var x in trace.ReferenceX) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); }
        foreach (var y in trace.ReferenceY) { minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
        if (canvasWidth > 0) { minX = 0; minY = 0; maxX = canvasWidth; maxY = canvasHeight; }
        var span = Math.Max(1, Math.Max(maxX - minX, maxY - minY));
        var scale = Math.Min(8, 480 / span);
        var width = Math.Clamp((int)Math.Ceiling((maxX - minX) * scale) + 16, 32, 960);
        var height = Math.Clamp((int)Math.Ceiling((maxY - minY) * scale) + 16, 32, 960);
        var image = new Mat(height, width, MatType.CV_8UC3, new Scalar(24, 24, 24));
        Point Map(double x, double y) => new((int)Math.Round((x - minX) * scale + 8), (int)Math.Round((y - minY) * scale + 8));
        var stride = Math.Max(1, trace.Actual.Length / 800);
        Draw(image, trace.ReferenceX, trace.ReferenceY, stride, Map, new Scalar(140, 140, 140));
        var actual = new Point[(trace.Actual.Length + stride - 1) / stride];
        var cursor = 0;
        for (var i = 0; i < trace.Actual.Length; i += stride) actual[cursor++] = Map(trace.Actual[i].X, trace.Actual[i].Y);
        if (cursor > 1) Cv2.Polylines(image, [actual[..cursor]], options.Closed, new Scalar(255, 120, 40), 1, LineTypes.AntiAlias);
        foreach (var item in result.Confirmed)
        {
            var colour = item.Severity switch { "critical" => new Scalar(60, 60, 230), "major" => new Scalar(40, 140, 250), _ => new Scalar(40, 220, 250) };
            Cv2.Line(image, Map(item.ReferenceX, item.ReferenceY), Map(item.ActualX, item.ActualY), colour, 2, LineTypes.AntiAlias);
            Cv2.PutText(image, item.DefectId.ToString(), Map(item.ActualX, item.ActualY), HersheyFonts.HersheySimplex, 0.4, colour, 1, LineTypes.AntiAlias);
        }
        return VisionImage.Own(image);
    }

    private static void Draw(Mat image, double[] xs, double[] ys, int stride, Func<double, double, Point> map, Scalar colour)
    {
        if (xs.Length < 2) return;
        var points = new Point[(xs.Length + stride - 1) / stride];
        var cursor = 0;
        for (var i = 0; i < xs.Length; i += stride) points[cursor++] = map(xs[i], ys[i]);
        if (cursor > 1) Cv2.Polylines(image, [points[..cursor]], false, colour, 1, LineTypes.AntiAlias);
    }

    private static VisionOverlayPoint[] Polyline(double[] xs, double[] ys, int stride)
    {
        var points = new List<VisionOverlayPoint>();
        for (var i = 0; i < xs.Length; i += stride) points.Add(new VisionOverlayPoint(xs[i], ys[i]));
        return points.ToArray();
    }

    private static VisionOverlayPoint[] Offset(EdgeDefectAlgorithms.Profile trace, double distance, int stride)
    {
        var points = new List<VisionOverlayPoint>();
        for (var i = 0; i < trace.ReferenceX.Length; i += stride)
            points.Add(new VisionOverlayPoint(trace.ReferenceX[i] + trace.NormalX[i] * distance, trace.ReferenceY[i] + trace.NormalY[i] * distance));
        return points.ToArray();
    }

    private static NodeExecutorResult Missing(string reason, Stopwatch timer)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "defect.edgeDefect", ("found", false), ("reason", reason), ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        var empty = new EdgeDefectAlgorithms.Result { Reason = reason, Judgment = "uncertain", GuardBandStatus = "uncertain" };
        var options = new Options("nominal", "auto", "both", 0.5, 0, 5, 2, 0, false, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, "position",
            false, false, "gradientPeak", "any", 8, 0, 250, false, 0.35, 1, "px", 1, "", "", 0, 0, 1, 0.5, false, -1, 25);
        return new NodeExecutorResult(
            Outputs([], empty, options, [], "[]", """{"defects":[]}""", """{"count":0}""", """{"reason":"insufficient-samples"}""", diagnostics, Placeholder()),
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["reason"] = reason, ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            });
    }

    private static VisionImage Placeholder() => VisionImage.Own(new Mat(1, 1, MatType.CV_8UC3, Scalar.All(0)));

    private static int ClassId(string classification) => classification switch
    {
        "chip" => 1,           // 崩缺
        "burr" => 2,           // 毛刺
        "notch" => 3,          // 缺口
        "crack" => 4,          // 裂纹
        "roughEdge" => 5,      // 粗糙边
        // 旧类名兼容映射
        "dent" => 3,
        "protrusion" => 2,
        "missingEdge" => 3,
        _ => 0
    };

    private static Mat ToGray8(Mat source, out bool owned)
    {
        owned = false;
        Mat gray = source;
        if (source.Channels() != 1)
        {
            gray = new Mat();
            JLVisionOperators.CvtColor(source, gray, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            owned = true;
        }
        if (gray.Depth() == MatType.CV_8U) return gray;
        var eight = new Mat();
        var scale = gray.Depth() == MatType.CV_16U ? 255.0 / 65535.0 : 1.0;
        gray.ConvertTo(eight, MatType.CV_8U, scale);
        if (owned) gray.Dispose();
        owned = true;
        return eight;
    }

    private static bool SampleBilinear(Mat gray, double x, double y, out double value)
    {
        value = 0;
        if (x < 0 || y < 0 || x >= gray.Width - 1 || y >= gray.Height - 1) return false;
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var tx = x - x0;
        var ty = y - y0;
        double v00 = gray.At<byte>(y0, x0);
        double v10 = gray.At<byte>(y0, x0 + 1);
        double v01 = gray.At<byte>(y0 + 1, x0);
        double v11 = gray.At<byte>(y0 + 1, x0 + 1);
        value = v00 * (1 - tx) * (1 - ty) + v10 * tx * (1 - ty) + v01 * (1 - tx) * ty + v11 * tx * ty;
        return true;
    }

    private static bool Contains(VisionRoi roi, double x, double y)
    {
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
                return roi.X is not null && roi.Y is not null && roi.Width is not null && roi.Height is not null
                    && x >= roi.X && y >= roi.Y && x < roi.X + roi.Width && y < roi.Y + roi.Height;
            case VisionRoiType.Circle:
                if (roi.X is null || roi.Y is null || roi.Radius is null) return false;
                var dx = x - roi.X.Value; var dy = y - roi.Y.Value;
                return dx * dx + dy * dy <= roi.Radius.Value * roi.Radius.Value;
            case VisionRoiType.Polygon:
                var inside = false;
                var points = roi.Points ?? [];
                for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
                {
                    var a = points[i]; var b = points[j];
                    if ((a.Y > y) != (b.Y > y) && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y + 1e-12) + a.X) inside = !inside;
                }
                return inside;
            default:
                return true;
        }
    }

    private static string Normalize(string? value, string fallback, string[] allowed, string message)
    {
        var text = (value ?? fallback).Trim().ToLowerInvariant();
        if (!allowed.Contains(text)) throw new InvalidOperationException(message);
        return text;
    }

    private static double RequireFinite(NodeDefinition node, string name, double fallback, double minimum, bool exclusive, string message)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || (exclusive ? value <= minimum : value < minimum))
            throw new InvalidOperationException(message);
        return value;
    }

    private static double RequireNonNegative(NodeDefinition node, string name)
    {
        var value = node.GetDouble(name, 0);
        if (!double.IsFinite(value) || value < 0)
            throw new InvalidOperationException($"defect.edgeDefect {name} must be >= 0.");
        return value;
    }

    private static double RequireUnit(NodeDefinition node, string name, double fallback = 0)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || value < 0 || value > 1)
            throw new InvalidOperationException($"defect.edgeDefect {name} must be within 0..1.");
        return value;
    }

    private static int RequireCount(NodeDefinition node, string name)
    {
        var value = node.GetInt(name, 0);
        if (value < 0) throw new InvalidOperationException($"defect.edgeDefect {name} must be >= 0.");
        return value;
    }

    private static double Round(double value) => Math.Round(value, 6);
    private static double[] Round(double[] values) => values.Select(Round).ToArray();
}
