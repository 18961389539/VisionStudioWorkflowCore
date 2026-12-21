using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class AdvancedJl
{
    internal sealed class OwnedOutputs : Dictionary<string, VisionValue>, IDisposable
    {
        internal bool Transferred { get; set; }
        public void Dispose()
        {
            if (Transferred) return;
            foreach (var owner in Values.Select(v => v.Value).OfType<IDisposable>().Distinct()) owner.Dispose();
        }
    }
    internal static double Number(NodeDefinition node, string name, double fallback, double min = -1e9, double max = 1e9)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || value < min || value > max)
            throw new InvalidOperationException($"{name} 必须在 {min}..{max} 范围内且为有限数值。");
        return value;
    }
    internal static int Integer(NodeDefinition node, string name, int fallback, int min = 0, int max = 100000)
    {
        var value = Number(node, name, fallback, min, max);
        if (value != Math.Truncate(value)) throw new InvalidOperationException($"{name} 必须为整数。");
        return (int)value;
    }
    internal static int OddInteger(NodeDefinition node, string name, int fallback, int min, int max)
    {
        var value = Integer(node, name, fallback, min, max);
        if (value % 2 == 0) throw new InvalidOperationException($"{name} 必须为 {min}..{max} 内的奇数，不会自动更改窗口尺寸。");
        return value;
    }
    internal static string Choice(NodeDefinition node, string name, string fallback, params string[] choices)
    {
        var value = node.GetString(name, fallback).Trim();
        if (!choices.Contains(value, StringComparer.Ordinal)) throw new InvalidOperationException($"{name}: {string.Join(" / ", choices)}。");
        return value;
    }
    internal static VisionValue Image(JlImage image) => VisionValue.Image(VisionImage.Own(JLVisionImages.ToMat(image)));
    internal static JlImage Source(NodeExecutionContext context, bool color = false)
    {
        var source = context.RequireImage("image");
        var image = JLVisionImages.FromMat(source.Mat);
        try
        {
            using var channels = image.CountChannels();
            if (color && channels.I != 3) throw new InvalidOperationException("此操作需要三通道彩色图像。");
            if (!color && channels.I == 3) { var gray = image.Rgb1ToGray(); image.Dispose(); return gray; }
            return image;
        }
        catch { image.Dispose(); throw; }
    }
    internal static string Json(object value) => JsonSerializer.Serialize(value);
    internal static NodeExecutorResult Result(NodeDefinition node, string operation, Dictionary<string, VisionValue> outputs)
    {
        if (!outputs.ContainsKey("diagnostics")) outputs["diagnostics"] = VisionValue.String(Json(new { operation, backend = "jlvision" }));
        var result = new NodeExecutorResult(outputs, new Dictionary<string, object?> { ["algorithmBackend"] = "jlvision", ["operator"] = operation });
        if (outputs is OwnedOutputs owned) owned.Transferred = true;
        return result;
    }
    internal static VisionPoint2D[] Points(JlTuple rows, JlTuple columns)
    {
        if (rows.Length != columns.Length || rows.Length > 2000000) throw new InvalidOperationException("原生点坐标数量无效或超出预算。");
        var points = Enumerable.Range(0, rows.Length).Select(i => new VisionPoint2D(columns[i].D, rows[i].D)).ToArray();
        if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) throw new InvalidOperationException("原生算法返回非有限坐标。");
        return points;
    }
    internal static double[] TupleNumbers(JlTuple tuple) => Enumerable.Range(0, tuple.Length).Select(i => tuple[i].D).ToArray();
    internal static JlTuple Tuple(string json, string name, bool mixed = false)
    {
        JsonElement[] values;
        try { values = JsonSerializer.Deserialize<JsonElement[]>(json) ?? []; }
        catch (JsonException ex) { throw new InvalidOperationException($"{name} 必须为 JSON 数组。", ex); }
        if (values.Length == 0 || values.Length > 10000) throw new InvalidOperationException($"{name} 不能为空，最多 10000 项。");
        return new JlTuple(values.Select(v => v.ValueKind == JsonValueKind.String && mixed ? (object)v.GetString()! :
            v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? (object)n :
            throw new InvalidOperationException($"{name} 含有无效元素。")).ToArray());
    }
}

public sealed class JLVisionFeatureExtractNode : IVisionNodeExecutor
{
    public string Type => "jlvision.featureExtract";

    private static readonly Dictionary<string,string[]> FeatureParameters = new(StringComparer.Ordinal)
    {
        ["linesGauss"]=["sigma","low","high","polarity","extractWidth","lineModel","completeJunctions","featureKind","subpixelMethod","gradientFilter","gradientAngleDeg","gradientToleranceDeg"],
        ["linesFacet"]=["low","high","maskSize","polarity","featureKind","subpixelMethod","gradientFilter","gradientAngleDeg","gradientToleranceDeg"],
        ["linesColor"]=["sigma","low","high","extractWidth","completeJunctions","featureKind","subpixelMethod","gradientFilter","gradientAngleDeg","gradientToleranceDeg"],
        ["edgesSubPix"]=["sigma","low","high","filter","featureKind","subpixelMethod","gradientFilter","gradientAngleDeg","gradientToleranceDeg"],
        ["edgesColorSubPix"]=["sigma","low","high","filter","featureKind","subpixelMethod","gradientFilter","gradientAngleDeg","gradientToleranceDeg"],
        ["pointsHarris"]=["sigma","sigmaSmooth","threshold","alpha","selectedIndex"],
        ["pointsFoerstner"]=["sigma","sigmaSmooth","sigmaPoints","threshold","shapeThreshold","selectedIndex"],
        ["detectEdgeSegments"]=["low","sobelSize","maxDistance","minLength","featureKind","subpixelMethod","gradientFilter","gradientAngleDeg","gradientToleranceDeg"]
    };

    private static void ValidateFeatureContract(NodeDefinition node,string operation)
    {
        var allowed=FeatureParameters[operation];
        var defaults=new Dictionary<string,double>{{"sigma",1},{"low",5},{"high",10},{"maskSize",5},{"sobelSize",3},{"sigmaSmooth",2},{"sigmaPoints",2},{"threshold",100},{"alpha",.04},{"shapeThreshold",.3},{"maxDistance",2},{"minLength",10},{"gradientAngleDeg",0},{"gradientToleranceDeg",30}};
        var irrelevant=defaults.Where(p=>!allowed.Contains(p.Key)&&node.GetDouble(p.Key,p.Value)!=p.Value).Select(p=>p.Key).ToArray();
        if(!allowed.Contains("filter")&&node.GetString("filter","canny")!="canny") irrelevant=[..irrelevant,"filter"];
        if(!allowed.Contains("extractWidth")&&!node.GetBool("extractWidth",true)) irrelevant=[..irrelevant,"extractWidth"];
        if(!allowed.Contains("completeJunctions")&&!node.GetBool("completeJunctions",true)) irrelevant=[..irrelevant,"completeJunctions"];
        if(!allowed.Contains("polarity")&&node.GetString("polarity","light")!="light") irrelevant=[..irrelevant,"polarity"];
        if(!allowed.Contains("lineModel")&&node.GetString("lineModel","bar-shaped")!="bar-shaped") irrelevant=[..irrelevant,"lineModel"];
        if(!allowed.Contains("featureKind")&&node.GetString("featureKind","auto")!="auto") irrelevant=[..irrelevant,"featureKind"];
        if(!allowed.Contains("subpixelMethod")&&node.GetString("subpixelMethod","native")!="native") irrelevant=[..irrelevant,"subpixelMethod"];
        if(!allowed.Contains("gradientFilter")&&node.GetString("gradientFilter","any")!="any") irrelevant=[..irrelevant,"gradientFilter"];
        // Only the two corner operators consume selectedIndex. Elsewhere zero is an
        // explicitly ignored default; any non-default selection is a contract error.
        if(!allowed.Contains("selectedIndex")&&AdvancedJl.Integer(node,"selectedIndex",0)!=0) irrelevant=[..irrelevant,"selectedIndex"];
        if(irrelevant.Length>0) throw new InvalidOperationException($"jlvision.featureExtract operator='{operation}' rejects irrelevant non-default parameters: {string.Join(",",irrelevant)}; effective: {string.Join(",",allowed)}.");
    }
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "linesGauss", "linesGauss", "linesFacet", "linesColor", "edgesSubPix", "edgesColorSubPix", "pointsHarris", "pointsFoerstner", "detectEdgeSegments");
        ValidateFeatureContract(node,operation);
        var sourceImage=context.RequireImage("image");
        var color=operation is "linesColor" or "edgesColorSubPix";
        if(color && sourceImage.Mat.Channels()!=3) throw new InvalidOperationException($"jlvision.featureExtract operator='{operation}' requires exactly 3 channels; actual={sourceImage.Mat.Channels()}.");
        if(!color && sourceImage.Mat.Channels()!=1) throw new InvalidOperationException($"jlvision.featureExtract operator='{operation}' requires a single-channel image; actual={sourceImage.Mat.Channels()}.");

        var is16Bit = sourceImage.Mat.Depth() is MatType.CV_16U or MatType.CV_16S;
        VisionRoi? roi = context.TryGetValue("roi", out var roiVal) ? roiVal.Require<VisionRoi>("roi") : null;
        var featureKind = node.GetString("featureKind", "auto").Trim().ToLowerInvariant();
        if (featureKind is not ("auto" or "edge" or "line" or "arc" or "centerline"))
            throw new InvalidOperationException("jlvision.featureExtract featureKind must be auto, edge, line, arc or centerline.");
        var subpixelMethod = node.GetString("subpixelMethod", "native").Trim().ToLowerInvariant();
        if (subpixelMethod is not ("native" or "parabolic" or "gaussian"))
            throw new InvalidOperationException("jlvision.featureExtract subpixelMethod must be native, parabolic or gaussian.");
        var gradientFilter = node.GetString("gradientFilter", "any").Trim().ToLowerInvariant();
        if (gradientFilter is not ("any" or "horizontal" or "vertical" or "custom"))
            throw new InvalidOperationException("jlvision.featureExtract gradientFilter must be any, horizontal, vertical or custom.");
        var gradientAngleDeg = AdvancedJl.Number(node, "gradientAngleDeg", 0, -180, 180);
        var gradientToleranceDeg = AdvancedJl.Number(node, "gradientToleranceDeg", 30, 1, 180);

        Mat? prepared8Bit = null;
        Mat? roiMask = null;
        Mat? floatSource = null;
        Mat? gradX = null;
        Mat? gradY = null;
        Mat? gradMag = null;
        JlImage? image = null;
        JlXLDCont? curves = null;
        try
        {
            var workingMat = sourceImage.Mat;
            if (is16Bit)
            {
                prepared8Bit = new Mat();
                if (sourceImage.Mat.Depth() == MatType.CV_16U)
                    sourceImage.Mat.ConvertTo(prepared8Bit, MatType.CV_8U, 255.0 / 65535.0);
                else
                    sourceImage.Mat.ConvertTo(prepared8Bit, MatType.CV_8U, 255.0 / 65535.0, 128.0);
                workingMat = prepared8Bit;
            }
            if (roi is not null)
            {
                roiMask = roi.BuildMask(workingMat.Size(), cancellationToken);
                var masked = new Mat(workingMat.Rows, workingMat.Cols, workingMat.Type(), Scalar.All(0));
                workingMat.CopyTo(masked, roiMask);
                prepared8Bit?.Dispose();
                prepared8Bit = masked;
                workingMat = prepared8Bit;
            }

            // Prepare float grayscale + Sobel gradients on original bit depth (including 16-bit) for SNR/uncertainty/residual/refinement
            floatSource = new Mat();
            if (sourceImage.Mat.Channels() == 3)
            {
                using var g8 = new Mat();
                Cv2.CvtColor(sourceImage.Mat, g8, ColorConversionCodes.BGR2GRAY);
                g8.ConvertTo(floatSource, MatType.CV_32F);
            }
            else
            {
                sourceImage.Mat.ConvertTo(floatSource, MatType.CV_32F, is16Bit ? (255.0 / 65535.0) : 1.0);
            }
            gradX = new Mat();
            gradY = new Mat();
            gradMag = new Mat();
            Cv2.Sobel(floatSource, gradX, MatType.CV_32F, 1, 0, 3);
            Cv2.Sobel(floatSource, gradY, MatType.CV_32F, 0, 1, 3);
            Cv2.Magnitude(gradX, gradY, gradMag);

            image = JLVisionImages.FromMat(workingMat);
            if (!color)
            {
                using var channels = image.CountChannels();
                if (channels.I == 3)
                {
                    var gray = image.Rgb1ToGray();
                    image.Dispose();
                    image = gray;
                }
            }
        var sigma = operation is "linesFacet" or "detectEdgeSegments" ? 1 : AdvancedJl.Number(node, "sigma", 1, .1, 100);
        var usesThresholds = operation is not ("pointsHarris" or "pointsFoerstner");
        var low = operation == "detectEdgeSegments" ? AdvancedJl.Integer(node, "low", 5, 0, 1000000000)
            : usesThresholds ? AdvancedJl.Number(node, "low", 5, 0, 1e9) : 0;
        var high = usesThresholds && operation != "detectEdgeSegments" ? AdvancedJl.Number(node, "high", 10, low, 1e9) : low;
        var points = new List<VisionPoint2D>();
        object? details = null;
        using var nativeSigma = new JlTuple(sigma); using var nativeLow = new JlTuple(low); using var nativeHigh = new JlTuple(high);
            var lightDark = node.GetString("polarity", "light");
            switch (operation)
            {
                case "linesGauss":
                    curves = image.LinesGauss(nativeSigma, nativeLow, nativeHigh, lightDark,
                        node.GetBool("extractWidth", true) ? "true" : "false", node.GetString("lineModel", "bar-shaped"), node.GetBool("completeJunctions", true) ? "true" : "false"); break;
                case "linesFacet": curves = image.LinesFacet(AdvancedJl.OddInteger(node, "maskSize", 5, 3, 39), nativeLow, nativeHigh, lightDark); break;
                case "linesColor": curves = image.LinesColor(nativeSigma, nativeLow, nativeHigh, node.GetBool("extractWidth", true) ? "true" : "false", node.GetBool("completeJunctions", true) ? "true" : "false"); break;
                case "edgesSubPix": curves = image.EdgesSubPix(node.GetString("filter", "canny"), sigma, nativeLow, nativeHigh); break;
                case "edgesColorSubPix": curves = image.EdgesColorSubPix(node.GetString("filter", "canny"), sigma, low, high); break;
                case "pointsHarris":
                    image.PointsHarris(sigma, AdvancedJl.Number(node, "sigmaSmooth", 2, .1, 100), AdvancedJl.Number(node, "alpha", .04, .001, .25),
                        AdvancedJl.Number(node, "threshold", 100, 0), out var rows, out var columns);
                    using (rows) using (columns) points.AddRange(AdvancedJl.Points(rows, columns)); break;
                case "pointsFoerstner":
                    image.PointsFoerstner(sigma, AdvancedJl.Number(node, "sigmaSmooth", 2, .1, 100), AdvancedJl.Number(node, "sigmaPoints", 2, .1, 100),
                        AdvancedJl.Number(node, "threshold", 100, 0), AdvancedJl.Number(node, "shapeThreshold", .3, 0, 1), "gauss", "true",
                        out var rj, out var cj, out var rrj, out var rcj, out var ccj, out var ra, out var ca, out var rra, out var rca, out var cca);
                    using (rj) using (cj) using (rrj) using (rcj) using (ccj) using (ra) using (ca) using (rra) using (rca) using (cca)
                    {
                        points.AddRange(AdvancedJl.Points(rj, cj)); points.AddRange(AdvancedJl.Points(ra, ca));
                        details = new
                        {
                            schemaVersion = 1, operatorName = "pointsFoerstner",
                            coordinateSystem = "image-pixels", unit = "px", covarianceOrder = new[] { "rr", "rc", "cc" },
                            covarianceLayout = "parallel-arrays", indexBase = 0,
                            pointOrder = "junctions-then-areas", junctionCount = rj.Length, areaCount = ra.Length,
                            covarianceJunctions = new[] { AdvancedJl.TupleNumbers(rrj), AdvancedJl.TupleNumbers(rcj), AdvancedJl.TupleNumbers(ccj) },
                            covarianceAreas = new[] { AdvancedJl.TupleNumbers(rra), AdvancedJl.TupleNumbers(rca), AdvancedJl.TupleNumbers(cca) }
                        };
                    }
                    break;
                case "detectEdgeSegments":
                    image.DetectEdgeSegments(AdvancedJl.OddInteger(node, "sobelSize", 3, 3, 31), (int)low, AdvancedJl.Integer(node, "maxDistance", 2, 0, 1000), AdvancedJl.Integer(node, "minLength", 10, 1),
                        out var br, out var bc, out var er, out var ec);
                    using (br) using (bc) using (er) using (ec)
                    {
                        var begin = AdvancedJl.Points(br, bc); var end = AdvancedJl.Points(er, ec);
                        if (begin.Length != end.Length) throw new InvalidOperationException("线段端点数量不一致。");
                        var segments = begin.Select((p, i) => JlContourCodec.Segment(i, p, end[i])).ToArray();
                        curves = JlContourCodec.ToNative(segments);
                    }
                    break;
            }
            var contours = curves is null ? [] : JlContourCodec.FromNative(curves, cancellationToken);

            // Optional ROI spatial filter so boundary artifacts at ROI mask edges are excluded
            if (roiMask is not null && curves is not null)
            {
                contours = contours.Where(c =>
                {
                    if (c.Points.Count == 0) return false;
                    var mid = c.Points[c.Points.Count / 2];
                    var ix = Math.Clamp((int)Math.Round(mid.X), 0, roiMask.Cols - 1);
                    var iy = Math.Clamp((int)Math.Round(mid.Y), 0, roiMask.Rows - 1);
                    return roiMask.At<byte>(iy, ix) > 0;
                }).Select((c, idx) => c with { Index = idx }).ToArray();
            }

            // Optional subpixel refinement (parabolic / gaussian)
            if (curves is not null && subpixelMethod != "native" && contours.Count > 0)
            {
                contours = RefineFeatureContours(contours, subpixelMethod, gradX, gradY, gradMag, cancellationToken);
            }

            // Compute per-candidate quality, SNR, positionUncertainty, fitResidual, gradientAngleDeg, polarity
            var noiseFloor = EstimateNoiseFloor(floatSource);
            var resolvedPolarity = operation is "linesGauss" or "linesFacet" ? lightDark : "both";
            var candidateMetrics = new List<FeatureCandidateMetric>(contours.Count);
            var filteredContours = new List<VisionContour>(contours.Count);
            foreach (var c in contours)
            {
                var metric = EvaluateFeatureCandidate(c, featureKind, operation, resolvedPolarity, gradX, gradY, gradMag, noiseFloor);
                if (gradientFilter != "any" && !MatchesGradientDirection(metric.GradientAngleDeg, gradientFilter, gradientAngleDeg, gradientToleranceDeg))
                    continue;
                var idx = filteredContours.Count;
                filteredContours.Add(c with
                {
                    Index = idx,
                    Quality = metric.EdgeQuality,
                    PixelOrSubpixel = ContourPrecision.Subpixel,
                    SourceImageSize = new VisionImageSize(sourceImage.Mat.Cols, sourceImage.Mat.Rows)
                });
                candidateMetrics.Add(metric with { Index = idx });
            }
            if (curves is not null)
                contours = filteredContours;

            var count = curves is null ? points.Count : contours.Count;
            var primaryMetric = candidateMetrics.OrderByDescending(m => m.EdgeQuality).FirstOrDefault();
            var outputs = new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours(contours),
                ["points"] = VisionValue.String(AdvancedJl.Json(new { schemaVersion=1, coordinateSystem="image-pixels", unit="px", precision="subpixel", points })),
                ["details"] = VisionValue.String(AdvancedJl.Json(details ?? new { })), ["count"] = VisionValue.Integer(count), ["found"] = VisionValue.Boolean(count > 0),
                ["positionUncertainty"] = VisionValue.Double(primaryMetric?.PositionUncertainty ?? 0d),
                ["edgeQuality"] = VisionValue.Double(primaryMetric?.EdgeQuality ?? (count > 0 ? 1d : 0d)),
                ["signalToNoise"] = VisionValue.Double(primaryMetric?.SignalToNoise ?? 0d),
                ["fitResidual"] = VisionValue.Double(primaryMetric?.FitResidual ?? 0d),
                ["polarity"] = VisionValue.String(primaryMetric?.Polarity ?? resolvedPolarity),
                ["candidateMetricsJson"] = VisionValue.String(AdvancedJl.Json(candidateMetrics)) };
            var selected = AdvancedJl.Integer(node, "selectedIndex", 0);
            var selectedIndexPolicy = curves is null ? "corner-selection" : selected == 0 ? "ignored-default" : "rejected-non-default";
            if (curves is null && selected >= points.Count)
                throw new InvalidOperationException($"jlvision.featureExtract.emptyCorners: operator='{operation}' selectedIndex={selected} is out of range; candidateCount={points.Count}. No point was emitted.");
            if (curves is null && points.Count > 0) outputs["point"] = VisionValue.Point(points[selected]);
            var detections = curves is null
                ? points.Select((p, i) => new VisionDetection(i, p.X, p.Y, 0, 0, 0, 0, 0, new(p.X, p.Y, 0), new(p.X, p.Y, 0, 0))).ToArray()
                : contours.Select((c, i) => new VisionDetection(i, c.BoundingBox.X, c.BoundingBox.Y, c.BoundingBox.Width, c.BoundingBox.Height, c.Area, c.Perimeter, c.Circularity, c.MinEnclosingCircle, c.BoundingBox)).ToArray();
            outputs["detections"] = VisionValue.Detections(detections);
            var parameterNames=new[]{"sigma","low","high","maskSize","sobelSize","polarity","extractWidth","completeJunctions","lineModel","filter","featureKind","subpixelMethod","gradientFilter","gradientAngleDeg","gradientToleranceDeg","sigmaSmooth","sigmaPoints","threshold","alpha","shapeThreshold","maxDistance","minLength","selectedIndex"};
            var effective=parameterNames.Where(name => FeatureParameters[operation]?.Contains(name) == true).ToDictionary(name=>name,name=>node.Parameters is not null && node.Parameters.TryGetValue(name,out var value)?(object?)value:null);
            outputs["diagnostics"]=VisionValue.String(CoordinateValidation.Diagnostics(Type,("operator",operation),("featureKind",featureKind),("subpixelMethod",subpixelMethod),("gradientFilter",gradientFilter),("is16Bit",is16Bit),("hasRoi",roi is not null),("effectiveParameters",effective),("channels",sourceImage.Mat.Channels()),("count",count),("pointsSchema","schemaVersion=1; image-pixels; px; subpixel"),("selectedIndexPolicy",selectedIndexPolicy),("selectedIndex",selected),("detailsSchema",operation=="pointsFoerstner"?"schemaVersion=1; covarianceOrder=[rr,rc,cc]; parallel-arrays; junctions-then-areas":null)));
            return ValueTask.FromResult(AdvancedJl.Result(node, operation, outputs));
        }
        finally
        {
            curves?.Dispose();
            image?.Dispose();
            gradMag?.Dispose();
            gradY?.Dispose();
            gradX?.Dispose();
            floatSource?.Dispose();
            roiMask?.Dispose();
            prepared8Bit?.Dispose();
        }
    }

    private sealed record FeatureCandidateMetric(
        int Index,
        string FeatureKind,
        string Polarity,
        double EdgeQuality,
        double SignalToNoise,
        double PositionUncertainty,
        double FitResidual,
        double GradientAngleDeg);

    private static double EstimateNoiseFloor(Mat floatSource)
    {
        using var lap = new Mat();
        Cv2.Laplacian(floatSource, lap, MatType.CV_32F);
        Cv2.MeanStdDev(lap, out _, out var stdDev);
        return Math.Max(0.5d, stdDev.Val0 / Math.Sqrt(20d));
    }

    private static IReadOnlyList<VisionContour> RefineFeatureContours(
        IReadOnlyList<VisionContour> contours,
        string method,
        Mat gradX,
        Mat gradY,
        Mat gradMag,
        CancellationToken ct)
    {
        var list = new List<VisionContour>(contours.Count);
        foreach (var c in contours)
        {
            ct.ThrowIfCancellationRequested();
            var refined = new VisionPoint2D[c.Points.Count];
            for (var i = 0; i < c.Points.Count; i++)
            {
                var p = c.Points[i];
                var ix = Math.Clamp((int)Math.Round(p.X), 1, Math.Max(1, gradMag.Cols - 2));
                var iy = Math.Clamp((int)Math.Round(p.Y), 1, Math.Max(1, gradMag.Rows - 2));
                if (gradMag.Cols < 3 || gradMag.Rows < 3) { refined[i] = p; continue; }
                var gx = gradX.At<float>(iy, ix);
                var gy = gradY.At<float>(iy, ix);
                var norm = Math.Sqrt(gx * gx + gy * gy);
                if (norm < 1e-3) { refined[i] = p; continue; }
                var nx = gx / norm;
                var ny = gy / norm;
                var m0 = Math.Max(1e-6, gradMag.At<float>(iy, ix));
                var xP = Math.Clamp((int)Math.Round(p.X + nx), 0, gradMag.Cols - 1);
                var yP = Math.Clamp((int)Math.Round(p.Y + ny), 0, gradMag.Rows - 1);
                var xM = Math.Clamp((int)Math.Round(p.X - nx), 0, gradMag.Cols - 1);
                var yM = Math.Clamp((int)Math.Round(p.Y - ny), 0, gradMag.Rows - 1);
                var mPlus = Math.Max(1e-6, gradMag.At<float>(yP, xP));
                var mMinus = Math.Max(1e-6, gradMag.At<float>(yM, xM));
                double offset;
                if (method == "gaussian")
                {
                    var l0 = Math.Log(m0);
                    var lp = Math.Log(mPlus);
                    var lm = Math.Log(mMinus);
                    var denom = 2d * (lm - 2d * l0 + lp);
                    offset = Math.Abs(denom) > 1e-6 ? Math.Clamp((lm - lp) / denom, -0.5d, 0.5d) : 0d;
                }
                else
                {
                    var denom = 2d * (mMinus - 2d * m0 + mPlus);
                    offset = Math.Abs(denom) > 1e-6 ? Math.Clamp((mMinus - mPlus) / denom, -0.5d, 0.5d) : 0d;
                }
                refined[i] = new VisionPoint2D(p.X + offset * nx, p.Y + offset * ny);
            }
            list.Add(c with { Points = refined, NativeSnapshot = null, PointCount = refined.Length });
        }
        return list;
    }

    private static FeatureCandidateMetric EvaluateFeatureCandidate(
        VisionContour c,
        string requestedKind,
        string operation,
        string polarity,
        Mat gradX,
        Mat gradY,
        Mat gradMag,
        double noiseFloor)
    {
        var effectiveKind = requestedKind != "auto"
            ? requestedKind
            : operation switch
            {
                "linesGauss" or "linesFacet" or "linesColor" => "centerline",
                "detectEdgeSegments" => "line",
                _ => "edge"
            };

        double sumMag = 0, sumGx = 0, sumGy = 0;
        var step = Math.Max(1, c.Points.Count / 128);
        var samples = 0;
        for (var i = 0; i < c.Points.Count; i += step)
        {
            var ix = Math.Clamp((int)Math.Round(c.Points[i].X), 0, gradMag.Cols - 1);
            var iy = Math.Clamp((int)Math.Round(c.Points[i].Y), 0, gradMag.Rows - 1);
            sumMag += gradMag.At<float>(iy, ix);
            sumGx += gradX.At<float>(iy, ix);
            sumGy += gradY.At<float>(iy, ix);
            samples++;
        }
        var meanMag = samples > 0 ? sumMag / samples : 0d;
        var quality = Math.Clamp(meanMag / (meanMag + 32d), 0d, 1d);
        var snr = noiseFloor > 1e-9 ? meanMag / noiseFloor : 0d;
        var uncertainty = meanMag > 1e-6 && c.Points.Count > 0
            ? Math.Clamp((noiseFloor / meanMag) / Math.Sqrt(Math.Max(1, c.Points.Count)), 1e-4, 10d)
            : 1d;
        var gradAngleDeg = Math.Atan2(sumGy, sumGx) * 180d / Math.PI;

        double fitResidual = 0d;
        if (c.Points.Count >= 3)
        {
            if (effectiveKind == "arc")
            {
                var cx = c.MinEnclosingCircle.X;
                var cy = c.MinEnclosingCircle.Y;
                var radii = c.Points.Select(p => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy))).ToArray();
                var meanR = radii.Average();
                fitResidual = Math.Sqrt(radii.Average(r => (r - meanR) * (r - meanR)));
            }
            else
            {
                var p0 = c.Points[0];
                var p1 = c.Points[^1];
                var dx = p1.X - p0.X;
                var dy = p1.Y - p0.Y;
                var len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 1e-9)
                {
                    fitResidual = Math.Sqrt(c.Points.Average(p =>
                    {
                        var d = Math.Abs(dx * (p.Y - p0.Y) - dy * (p.X - p0.X)) / len;
                        return d * d;
                    }));
                }
            }
        }

        return new FeatureCandidateMetric(c.Index, effectiveKind, polarity, quality, snr, uncertainty, fitResidual, gradAngleDeg);
    }

    private static bool MatchesGradientDirection(double angleDeg, string filter, double targetDeg, double tolDeg)
    {
        static double MinAngleDiff(double a, double b)
        {
            var d = Math.Abs(a - b) % 360d;
            return d > 180d ? 360d - d : d;
        }
        return filter switch
        {
            "horizontal" => Math.Min(MinAngleDiff(angleDeg, 0d), MinAngleDiff(angleDeg, 180d)) <= tolDeg,
            "vertical" => Math.Min(MinAngleDiff(angleDeg, 90d), MinAngleDiff(angleDeg, -90d)) <= tolDeg,
            "custom" => MinAngleDiff(angleDeg, targetDeg) <= tolDeg,
            _ => true
        };
    }
}


public sealed class JLVisionRegionAnalysisNode : IVisionNodeExecutor
{
    public string Type => "jlvision.regionAnalysis";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "distanceTransform", "distanceTransform", "closestPointTransform", "spatialRelation", "selectRegionSpatial", "findNeighbors", "splitSkeletonLines");
        var source = context.Require<VisionRegion>("region"); using var region = JLVisionRegions.ToNative(source);
        using var outputs = new AdvancedJl.OwnedOutputs(); object details = new { };
        var contours = (IReadOnlyList<VisionContour>)Array.Empty<VisionContour>(); var count = 0;
        var metric = node.GetString("metric", "euclidean"); var foreground = node.GetString("foreground", "true");
        var maxDistance = AdvancedJl.Integer(node, "maxDistance", 2, 0);
        var percent = AdvancedJl.Integer(node, "percent", 50, 0, 100);
        var imagePixelType = "not-applicable";
        int[] indexRange = [];
        if (operation is "distanceTransform" or "closestPointTransform")
        {
            if (operation == "distanceTransform")
            {
                using var distance = region.DistanceTransform(metric, foreground, source.Width, source.Height); outputs["image"] = AdvancedJl.Image(distance);
            }
            else
            {
                using var distance = region.ClosestPointTransform(out var closest, metric, foreground, "absolute", source.Width, source.Height);
                using (closest) using (var rows = closest.VectorFieldToReal(out var columns)) using (columns)
                {
                    outputs["image"] = AdvancedJl.Image(distance); outputs["closestRows"] = AdvancedJl.Image(rows); outputs["closestColumns"] = AdvancedJl.Image(columns);
                }
            }
            imagePixelType = outputs["image"].Require<VisionImage>("image").Mat.Depth() switch
            {
                MatType.CV_32F => "float32", MatType.CV_64F => "float64", MatType.CV_32S => "int32", MatType.CV_8U => "byte", _ => "native-real"
            };
            count = source.Components.Count;
        }
        else if (operation == "splitSkeletonLines")
        {
            region.SplitSkeletonLines(maxDistance, out var br, out var bc, out var er, out var ec);
            using (br) using (bc) using (er) using (ec)
            {
                var begin = AdvancedJl.Points(br, bc); var end = AdvancedJl.Points(er, ec);
                if (begin.Length != end.Length) throw new InvalidOperationException("骨架线段端点数量不一致。");
                contours = begin.Select((p, i) => JlContourCodec.Segment(i, p, end[i])).ToArray();
                count = contours.Count;
            }
            outputs["contours"] = VisionValue.Contours(contours);
        }
        else
        {
            var other = context.Require<VisionRegion>("region2");
            RegionNodeHelpers.ValidateCompatible(source, other, "jlvision.regionAnalysis");
            using var second = JLVisionRegions.ToNative(other);
            JlTuple? indices = null; JlTuple? indices2 = null; JlTuple? relation1 = null; JlTuple? relation2 = null;
            try
            {
                switch (operation)
                {
                    case "findNeighbors": indices = region.FindNeighbors(second, maxDistance, out indices2); break;
                    case "selectRegionSpatial": indices = region.SelectRegionSpatial(second, node.GetString("direction", "left"), out indices2); break;
                    case "spatialRelation": indices = region.SpatialRelation(second, percent, out indices2, out relation1, out relation2); break;
                }
                count = indices!.Length;
                var indexA = AdvancedJl.TupleNumbers(indices).Select(v => (int)v - 1).ToArray();
                var indexB = AdvancedJl.TupleNumbers(indices2!).Select(v => (int)v - 1).ToArray();
                // 原生返回 1 基索引；转成 0 基后必须落在对应区域的真实对象范围内。
                foreach (var index in indexA)
                    if (index < 0 || index >= source.Components.Count)
                        throw new InvalidOperationException(
                            $"jlvision.regionAnalysis.indexOutOfRange: relation references region A object {index}, but A has {source.Components.Count} object(s) (0-based).");
                foreach (var index in indexB)
                    if (index < 0 || index >= other.Components.Count)
                        throw new InvalidOperationException(
                            $"jlvision.regionAnalysis.indexOutOfRange: relation references region B object {index}, but B has {other.Components.Count} object(s) (0-based).");
                details = new
                {
                    schemaVersion = 1, indexBase = 0,
                    indexA,
                    indexB,
                    relationA = relation1 is null ? [] : Enumerable.Range(0, relation1.Length).Select(i => relation1[i].ToString()).ToArray(),
                    relationB = relation2 is null ? [] : Enumerable.Range(0, relation2.Length).Select(i => relation2[i].ToString()).ToArray()
                };
                var referenced = indexA.Concat(indexB).ToArray();
                indexRange = referenced.Length == 0 ? [] : [referenced.Min(), referenced.Max()];
            }
            finally { indices?.Dispose(); indices2?.Dispose(); relation1?.Dispose(); relation2?.Dispose(); }
            outputs["relations"] = VisionValue.String(AdvancedJl.Json(details));
        }
        outputs["count"] = VisionValue.Integer(count); outputs["found"] = VisionValue.Boolean(count > 0);
        var outputContract = operation is "distanceTransform" or "closestPointTransform"
            ? "image" + (operation == "closestPointTransform" ? "+closestRows+closestColumns" : "") + "; relations/contours omitted"
            : operation == "splitSkeletonLines" ? "contours in native segment order; image/relations omitted" : "relations with zero-based indices; image/contours omitted";
        var diagnostics = JsonSerializer.Serialize(new
        {
            node = Type, operation, backend = "jlvision", outputContract,
            coordinateSystem = source.CoordinateSystem, width = source.Width, height = source.Height,
            metric = operation is "distanceTransform" or "closestPointTransform" ? metric : null,
            distanceUnit = operation is "distanceTransform" or "closestPointTransform" ? "px" : null,
            imagePixelType = operation is "distanceTransform" or "closestPointTransform" ? imagePixelType : null,
            invalidValue = operation is "distanceTransform" or "closestPointTransform" ? 0 : (int?)null,
            zeroDistance = operation is "distanceTransform" or "closestPointTransform" ? "selected-domain boundary" : null,
            percent = operation == "spatialRelation" ? percent : (int?)null,
            percentDenominator = operation == "spatialRelation" ? "area of the region A object" : null,
            maxDistance = operation is "findNeighbors" or "splitSkeletonLines" ? maxDistance : (int?)null,
            maxDistanceUnit = operation is "findNeighbors" or "splitSkeletonLines" ? "px" : null,
            indexRange
        });
        outputs["diagnostics"] = VisionValue.String(diagnostics);
        var result = new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["algorithmBackend"] = "jlvision", ["operator"] = operation, ["outputContract"] = outputContract, ["diagnostics"] = diagnostics
        });
        if (outputs is AdvancedJl.OwnedOutputs owned) owned.Transferred = true;
        return ValueTask.FromResult(result);
    }
}

public sealed class JLVisionFitRectangleNode : IVisionNodeExecutor
{
    public string Type => "measure.fitRectangle";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = context.Require<IReadOnlyList<VisionContour>>("contours");
        var outputs = new Dictionary<string, VisionValue>();
        var rectangles = new List<VisionRectangle2D>();
        var modeRaw = (node.GetString("mode", "edgeFit") ?? "edgeFit").Trim().ToLowerInvariant();
        var mode = modeRaw switch
        {
            "" or "edgefit" or "edge-fit" or "edge_fit" => "edgeFit",
            "minarearect" or "min-area-rect" or "min_area_rect" or "minimumarearect" => "minAreaRect",
            _ => throw new InvalidOperationException("measure.fitRectangle mode must be edgeFit or minAreaRect.")
        };
        // 边缘拟合沿用原生 FitRectangle2ContourXld 的至少 5 点；最小外接矩形至少 3 个非重复点。
        var minimumFitPoints = mode == "minAreaRect" ? 3 : 5;
        var requestedMaxPoints = AdvancedJl.Integer(node, "maxPoints", -1, -1, 1000000);
        if (requestedMaxPoints > 0 && requestedMaxPoints < minimumFitPoints)
            throw new InvalidOperationException(
                $"measure.fitRectangle.maxPointsTooSmall: requested maxPoints={requestedMaxPoints}, but {mode} needs at least {minimumFitPoints} points. Use 0 or a value >= {minimumFitPoints}.");
        var usableContourCount = input.Count(contour => contour.Points.Count >= minimumFitPoints);
        if (input.Count > 0 && usableContourCount == 0)
        {
            var largest = input.Max(contour => contour.Points.Count);
            throw new InvalidOperationException(
                $"measure.fitRectangle.insufficientPoints: {input.Count} contour(s) supplied but none has at least {minimumFitPoints} points (largest={largest}).");
        }
        var algorithm = node.GetString("algorithm", "tukey");
        var minRectangularity = AdvancedJl.Number(node, "minRectangularity", 0, 0, 1);
        var maxClosureDistance = AdvancedJl.Number(node, "maxClosureDistance", 0, 0);
        var clipEndPoints = AdvancedJl.Integer(node, "clipEndPoints", 0);
        var fitIterations = AdvancedJl.Integer(node, "iterations", 5, 1, 1000);
        var clippingFactor = AdvancedJl.Number(node, "clippingFactor", 2, .01, 100);
        if (input.Count > 0 && mode == "minAreaRect")
        {
            foreach (var contour in input)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (contour.Points.Count < minimumFitPoints) continue;
                if (MinAreaRectangle(contour.Points) is { } minRectangle) rectangles.Add(minRectangle);
            }
        }
        else if (input.Count > 0)
        {
            using var contours = JlContourCodec.ToNative(input);
            contours.FitRectangle2ContourXld(algorithm, requestedMaxPoints,
                maxClosureDistance, clipEndPoints, fitIterations,
                clippingFactor, out JlTuple rows, out var columns, out var angles, out var lengths1, out var lengths2, out var orders);
            using (rows) using (columns) using (angles) using (lengths1) using (lengths2) using (orders)
                for (var i = 0; i < rows.Length; i++) rectangles.Add(new(columns[i].D, rows[i].D, 2 * lengths1[i].D, 2 * lengths2[i].D, -angles[i].D * 180 / Math.PI));
        }
        var index = AdvancedJl.Integer(node, "index", 0);
        // 原生返回数量与输入不一致时不能按列表位置绑定：部分退化轮廓会让后续矩形整体错位。
        var partialOutput = input.Count > 0 && rectangles.Count != input.Count;
        // 稳定选择：contourId 按上游 VisionContour.Index 查找，避免轮廓重排后 index 指向别的工件。
        var contourId = AdvancedJl.Integer(node, "contourId", -1, -1, int.MaxValue);
        var selectedIndex = partialOutput ? -1 : index;
        if (contourId >= 0)
        {
            selectedIndex = -1;
            for (var i = 0; i < input.Count; i++)
                if (input[i].Index == contourId) { selectedIndex = i; break; }
            if (selectedIndex < 0)
                throw new InvalidOperationException(
                    $"measure.fitRectangle.contourIdNotFound: no contour with Index={contourId} in the input list.");
        }
        if (partialOutput) selectedIndex = -1;
        var minEdgeCoverage = AdvancedJl.Number(node, "minEdgeCoverage", .5, 0, 1);
        var minInlierRatio = AdvancedJl.Number(node, "minInlierRatio", .5, 0, 1);
        var residualTolerance = AdvancedJl.Number(node, "residualTolerance", 2, 0, 1000000);
        outputs["found"] = VisionValue.Boolean(selectedIndex >= 0 && selectedIndex < rectangles.Count); outputs["count"] = VisionValue.Integer(rectangles.Count); outputs["rectangles"] = VisionValue.String(AdvancedJl.Json(rectangles));
        // 每个矩形携带来源轮廓 Index/列表位置、采样与拟合参数，重排后仍可追溯。
        outputs["rectanglesJson"] = VisionValue.String(AdvancedJl.Json(
            Enumerable.Range(0, input.Count).Select(i => new
            {
                listIndex = i,
                contourIndex = input[i].Index,
                pointCount = input[i].Points.Count,
                fitted = i < rectangles.Count,
                rectangle = i < rectangles.Count
                    ? new { x = rectangles[i].X, y = rectangles[i].Y, width = rectangles[i].Width, height = rectangles[i].Height, angleDeg = rectangles[i].AngleDeg }
                    : null,
                algorithm,
                mode,
                requestedMaxPoints,
                minRequiredPoints = minimumFitPoints,
                maxClosureDistance,
                clipEndPoints,
                iterations = fitIterations,
                clippingFactor
            }).ToArray()));
        outputs["requestedIndex"] = VisionValue.Integer(index);
        outputs["selectedIndex"] = VisionValue.Integer(selectedIndex);
        outputs["requestedContourId"] = VisionValue.Integer(contourId);
        outputs["selectedContourId"] = VisionValue.Integer(selectedIndex >= 0 && selectedIndex < input.Count ? input[selectedIndex].Index : -1);
        outputs["requestedMaxPoints"] = VisionValue.Integer(requestedMaxPoints);
        outputs["minRequiredPoints"] = VisionValue.Integer(minimumFitPoints);
        outputs["inputContourCount"] = VisionValue.Integer(input.Count);
        outputs["usableContourCount"] = VisionValue.Integer(usableContourCount);

        var edgeCoverage = new Dictionary<string, double> { ["left"] = 0, ["right"] = 0, ["top"] = 0, ["bottom"] = 0 };
        var edgeSupport = new Dictionary<string, int> { ["left"] = 0, ["right"] = 0, ["top"] = 0, ["bottom"] = 0 };
        var minimumCoverage = 0d;
        var residualRms = 0d;
        var residualMax = 0d;
        var inlierRatio = 0d;
        var evaluatedPointCount = 0;
        var usableForDimension = false;
        var contourArea = 0d;
        var rectangularity = 0d;
        var rectangularityPassed = minRectangularity <= 0;
        var isRectangleLike = false;
        var edgeGeometryValid = false;
        var edgeParallelismErrorDeg = 0d;
        var edgePerpendicularityErrorDeg = 0d;
        var edgeDirectionsJson = "[]";
        var underCoveredEdges = new List<string>();
        var missingCornerCount = 0;
        var missingCornersJson = "[]";
        var partialOcclusion = false;
        VisionPoint2D[] corners = [];
        if (selectedIndex >= 0 && selectedIndex < rectangles.Count && selectedIndex < input.Count)
        {
            var rectangle = rectangles[selectedIndex];
            var points = input[selectedIndex].Points;
            var angle = rectangle.AngleDeg * Math.PI / 180;
            var cos = Math.Cos(angle); var sin = Math.Sin(angle);
            var halfWidth = rectangle.Width / 2; var halfHeight = rectangle.Height / 2;
            VisionPoint2D LocalToImage(double lx, double ly) =>
                new(rectangle.X + cos * lx - sin * ly, rectangle.Y + sin * lx + cos * ly);
            corners =
            [
                LocalToImage(-halfWidth, -halfHeight), LocalToImage(halfWidth, -halfHeight),
                LocalToImage(halfWidth, halfHeight), LocalToImage(-halfWidth, halfHeight)
            ];
            var coverageAlong = new Dictionary<string, List<double>>
            {
                ["left"] = [], ["right"] = [], ["top"] = [], ["bottom"] = []
            };
            var edgePoints = new Dictionary<string, List<(double X, double Y)>>
            {
                ["left"] = [], ["right"] = [], ["top"] = [], ["bottom"] = []
            };
            var assigned = new Dictionary<string, int> { ["left"] = 0, ["right"] = 0, ["top"] = 0, ["bottom"] = 0 };
            var sumSquares = 0d; var inliers = 0;
            var areaSum = 0d;
            for (var i = 0; i < points.Count; i++)
            {
                var next = points[(i + 1) % points.Count];
                areaSum += points[i].X * next.Y - next.X * points[i].Y;
            }
            contourArea = Math.Abs(areaSum) / 2;
            foreach (var point in points)
            {
                var dx = point.X - rectangle.X; var dy = point.Y - rectangle.Y;
                var localX = cos * dx + sin * dy;
                var localY = -sin * dx + cos * dy;
                var toLeft = Math.Abs(localX + halfWidth); var toRight = Math.Abs(localX - halfWidth);
                var toTop = Math.Abs(localY + halfHeight); var toBottom = Math.Abs(localY - halfHeight);
                var residual = Math.Min(Math.Min(toLeft, toRight), Math.Min(toTop, toBottom));
                var edge = residual == toLeft ? "left" : residual == toRight ? "right" : residual == toTop ? "top" : "bottom";
                var along = edge is "left" or "right" ? localY : localX;
                coverageAlong[edge].Add(along);
                edgePoints[edge].Add((localX, localY));
                assigned[edge]++;
                sumSquares += residual * residual;
                residualMax = Math.Max(residualMax, residual);
                if (residual <= residualTolerance + 1e-9) inliers++;
            }
            evaluatedPointCount = points.Count;
            foreach (var edge in edgeCoverage.Keys.ToArray())
            {
                var extent = edge is "left" or "right" ? rectangle.Height : rectangle.Width;
                var along = coverageAlong[edge];
                if (assigned[edge] == 0 || extent <= 1e-12) { edgeCoverage[edge] = 0; continue; }
                // 5%..95% 分位跨度：单个离群点贴边不能把覆盖率从 0.6 虚增到 1.0。
                along.Sort();
                var low = along[Math.Min(along.Count - 1, (int)Math.Floor((along.Count - 1) * 0.05))];
                var high = along[Math.Min(along.Count - 1, (int)Math.Ceiling((along.Count - 1) * 0.95))];
                edgeCoverage[edge] = Math.Clamp((high - low) / extent, 0, 1);
            }
            minimumCoverage = edgeCoverage.Values.Min();
            foreach (var pair in assigned) edgeSupport[pair.Key] = pair.Value;
            residualRms = points.Count > 0 ? Math.Sqrt(sumSquares / points.Count) : 0;
            inlierRatio = points.Count > 0 ? inliers / (double)points.Count : 0;
            var rectangleArea = rectangle.Width * rectangle.Height;
            rectangularity = rectangleArea > 1e-12 ? Math.Clamp(contourArea / rectangleArea, 0, 1) : 0;
            rectangularityPassed = minRectangularity <= 0 || rectangularity + 1e-9 >= minRectangularity;

            var edgeOrder = new[] { "top", "right", "bottom", "left" };
            var edgeAngles = new Dictionary<string, double?>(StringComparer.Ordinal);
            var edgeDirectionEntries = new List<Dictionary<string, object?>>();
            foreach (var edge in edgeOrder)
            {
                var sample = edgePoints[edge];
                var fitted = FitEdgeDirectionDeg(sample);
                edgeAngles[edge] = fitted;
                var expected = edge is "top" or "bottom" ? 0d : 90d;
                var deviation = fitted is { } fittedAngle ? AxisDeviationDeg(fittedAngle, expected) : 0d;
                edgeDirectionEntries.Add(new Dictionary<string, object?>
                {
                    ["edge"] = edge,
                    ["pointCount"] = sample.Count,
                    ["valid"] = fitted.HasValue,
                    ["angleDeg"] = fitted is { } angleValue ? Math.Round(angleValue, 6) : null,
                    ["deviationDeg"] = fitted.HasValue ? Math.Round(deviation, 6) : null
                });
            }
            edgeGeometryValid = edgeOrder.All(edge => edgeAngles[edge].HasValue);
            double? parallelError = null;
            if (edgeAngles["top"] is { } topAngle && edgeAngles["bottom"] is { } bottomAngle)
                parallelError = AcuteAxisDifferenceDeg(topAngle, bottomAngle);
            if (edgeAngles["left"] is { } leftAngle && edgeAngles["right"] is { } rightAngle)
            {
                var difference = AcuteAxisDifferenceDeg(leftAngle, rightAngle);
                parallelError = parallelError is { } existingParallel ? Math.Max(existingParallel, difference) : difference;
            }
            edgeParallelismErrorDeg = parallelError ?? 0d;
            double? perpendicularError = null;
            foreach (var (firstEdge, secondEdge) in new[] { ("top", "left"), ("top", "right"), ("bottom", "left"), ("bottom", "right") })
            {
                if (edgeAngles[firstEdge] is not { } firstAngle || edgeAngles[secondEdge] is not { } secondAngle) continue;
                var difference = Math.Abs(90d - AcuteAxisDifferenceDeg(firstAngle, secondAngle));
                perpendicularError = perpendicularError is { } existingPerp ? Math.Max(existingPerp, difference) : difference;
            }
            edgePerpendicularityErrorDeg = perpendicularError ?? 0d;
            edgeDirectionsJson = AdvancedJl.Json(edgeDirectionEntries);

            var coverageThreshold = minEdgeCoverage > 0 ? minEdgeCoverage : 0.5;
            underCoveredEdges = edgeOrder.Where(edge => edgeCoverage[edge] < coverageThreshold - 1e-9).ToList();
            partialOcclusion = underCoveredEdges.Count > 0;
            var underSet = new HashSet<string>(underCoveredEdges, StringComparer.Ordinal);
            var cornerEdges = new[] { ("top", "left"), ("top", "right"), ("right", "bottom"), ("bottom", "left") };
            var missingCorners = new List<Dictionary<string, object?>>();
            for (var cornerIndex = 0; cornerIndex < cornerEdges.Length; cornerIndex++)
            {
                var (firstEdge, secondEdge) = cornerEdges[cornerIndex];
                if (!underSet.Contains(firstEdge) || !underSet.Contains(secondEdge)) continue;
                missingCorners.Add(new Dictionary<string, object?>
                {
                    ["corner"] = cornerIndex,
                    ["x"] = corners.Length > cornerIndex ? Math.Round(corners[cornerIndex].X, 6) : 0,
                    ["y"] = corners.Length > cornerIndex ? Math.Round(corners[cornerIndex].Y, 6) : 0
                });
            }
            missingCornerCount = missingCorners.Count;
            missingCornersJson = AdvancedJl.Json(missingCorners);
            usableForDimension = minimumCoverage >= minEdgeCoverage - 1e-9 && inlierRatio >= minInlierRatio - 1e-9 && rectangularityPassed;
            isRectangleLike = usableForDimension;
        }

        outputs["edgeCoverageJson"] = VisionValue.String(AdvancedJl.Json(edgeCoverage));
        outputs["edgeSupportJson"] = VisionValue.String(AdvancedJl.Json(edgeSupport));
        outputs["edgeCoverageRule"] = VisionValue.String("support-count + 5%..95% projected span");
        outputs["minEdgeCoverage"] = VisionValue.Double(minimumCoverage);
        outputs["residualRms"] = VisionValue.Double(residualRms);
        outputs["residualMax"] = VisionValue.Double(residualMax);
        outputs["inlierRatio"] = VisionValue.Double(inlierRatio);
        outputs["residualTolerancePx"] = VisionValue.Double(residualTolerance);
        outputs["evaluatedPointCount"] = VisionValue.Integer(evaluatedPointCount);
        outputs["usableForDimension"] = VisionValue.Boolean(usableForDimension);
        outputs["isRectangleLike"] = VisionValue.Boolean(isRectangleLike);
        outputs["rectangularity"] = VisionValue.Double(rectangularity);
        outputs["rectangularityPassed"] = VisionValue.Boolean(rectangularityPassed);
        outputs["minRectangularity"] = VisionValue.Double(minRectangularity);
        outputs["mode"] = VisionValue.String(mode);
        outputs["fitMethod"] = VisionValue.String(mode == "minAreaRect" ? "minAreaRect" : algorithm);
        outputs["robustFitApplied"] = VisionValue.Boolean(mode == "edgeFit" && algorithm is "tukey" or "huber");
        outputs["edgeGeometryValid"] = VisionValue.Boolean(edgeGeometryValid);
        outputs["edgeParallelismErrorDeg"] = VisionValue.Double(edgeParallelismErrorDeg);
        outputs["edgePerpendicularityErrorDeg"] = VisionValue.Double(edgePerpendicularityErrorDeg);
        outputs["edgeDirectionsJson"] = VisionValue.String(edgeDirectionsJson);
        outputs["underCoveredEdgesJson"] = VisionValue.String(AdvancedJl.Json(underCoveredEdges));
        outputs["missingCornerCount"] = VisionValue.Integer(missingCornerCount);
        outputs["missingCornersJson"] = VisionValue.String(missingCornersJson);
        outputs["partialOcclusion"] = VisionValue.Boolean(partialOcclusion);
        outputs["nativeRectangleCount"] = VisionValue.Integer(rectangles.Count);
        outputs["partialOutput"] = VisionValue.Boolean(partialOutput);
        outputs["bindingPolicy"] = VisionValue.String("list-position-only-when-native-count-equals-input");
        if (partialOutput) outputs["bindingReason"] = VisionValue.String("native-partial-output-unbound");
        if (selectedIndex >= 0 && selectedIndex < rectangles.Count)
        {
            var rectangle = rectangles[selectedIndex];
            var rectangleLength = Math.Max(rectangle.Width, rectangle.Height);
            var rectangleBreadth = Math.Min(rectangle.Width, rectangle.Height);
            var longSideAngle = NormalizeAngle180(rectangle.Height > rectangle.Width
                ? rectangle.AngleDeg + 90 : rectangle.AngleDeg);
            outputs["rectangle"] = VisionValue.Rectangle(rectangle);
            outputs["center"] = VisionValue.Point(new(rectangle.X, rectangle.Y));
            outputs["pose"] = VisionValue.Pose(new(rectangle.X, rectangle.Y, rectangle.AngleDeg));
            outputs["centerX"] = VisionValue.Double(rectangle.X);
            outputs["centerY"] = VisionValue.Double(rectangle.Y);
            outputs["width"] = VisionValue.Double(rectangle.Width);
            outputs["height"] = VisionValue.Double(rectangle.Height);
            outputs["length"] = VisionValue.Double(rectangleLength);
            outputs["breadth"] = VisionValue.Double(rectangleBreadth);
            outputs["aspectRatio"] = VisionValue.Double(rectangleBreadth > 1e-12 ? rectangleLength / rectangleBreadth : 0);
            outputs["angle"] = VisionValue.Double(longSideAngle);
            outputs["angleMod180"] = VisionValue.Double(longSideAngle);
            outputs["angleDirection"] = VisionValue.String("image-y-down; rectangle local +X rotated from image +X toward +Y (clockwise on screen); long-side angle normalized to [0,180)");
            if (corners.Length == 4)
            {
                outputs["corners"] = VisionValue.PointList(corners);
                outputs["cornerOrder"] = VisionValue.String("clockwise-in-image-coords from local (-w/2,-h/2): 0 top-left, 1 top-right, 2 bottom-right, 3 bottom-left");
                outputs["cornersJson"] = VisionValue.String(AdvancedJl.Json(
                    corners.Select((point, index) => new { index, x = Math.Round(point.X, 6), y = Math.Round(point.Y, 6) }).ToArray()));
            }
        }
        return ValueTask.FromResult(AdvancedJl.Result(node, mode == "minAreaRect" ? "minAreaRectangle" : "fitRectangle2ContourXld", outputs));
    }

    private static double NormalizeAngle180(double angle)
    {
        var value = angle % 180;
        if (value < 0) value += 180;
        return value;
    }

    private static double? FitEdgeDirectionDeg(List<(double X, double Y)> points)
    {
        if (points.Count < 2) return null;
        var meanX = 0d; var meanY = 0d;
        foreach (var point in points) { meanX += point.X; meanY += point.Y; }
        meanX /= points.Count; meanY /= points.Count;
        double sxx = 0, syy = 0, sxy = 0;
        foreach (var point in points)
        {
            var dx = point.X - meanX; var dy = point.Y - meanY;
            sxx += dx * dx; syy += dy * dy; sxy += dx * dy;
        }
        if (sxx + syy < 1e-12) return null;
        var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy) * 180 / Math.PI;
        return NormalizeAngle180(angle);
    }

    private static double AxisDeviationDeg(double angleDeg, double expectedDeg)
    {
        var difference = angleDeg - expectedDeg;
        difference %= 180;
        if (difference > 90) difference -= 180;
        if (difference <= -90) difference += 180;
        return Math.Abs(difference);
    }

    private static double AcuteAxisDifferenceDeg(double firstDeg, double secondDeg)
    {
        var difference = Math.Abs(AxisDeviationDeg(firstDeg, secondDeg));
        return Math.Min(difference, 90);
    }

    /// <summary>
    /// 纯托管最小外接矩形（凸包 + 旋转卡尺枚举凸包边方向，O(h²)），不依赖 JLVision/OpenCV 原生可用性。
    /// 输出 Width 为长边、Height 为短边、AngleDeg 为长边方向（图像 y 向下，[0,180)）。
    /// </summary>
    private static VisionRectangle2D? MinAreaRectangle(IReadOnlyList<VisionPoint2D> source)
    {
        var points = source.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y))
            .Select(p => (X: p.X, Y: p.Y)).Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (points.Length == 0) return null;
        if (points.Length == 1)
            return new VisionRectangle2D(points[0].X, points[0].Y, 0, 0, 0);
        double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<(double X, double Y)>();
        foreach (var point in points)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        var lowerCount = hull.Count + 1;
        for (var i = points.Length - 2; i >= 0; i--)
        {
            while (hull.Count >= lowerCount && Cross(hull[^2], hull[^1], points[i]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(points[i]);
        }
        hull.RemoveAt(hull.Count - 1);
        if (hull.Count == 1)
            return new VisionRectangle2D(hull[0].X, hull[0].Y, 0, 0, 0);
        if (hull.Count == 2)
        {
            var dx = hull[1].X - hull[0].X; var dy = hull[1].Y - hull[0].Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            var angle = NormalizeAngle180(Math.Atan2(dy, dx) * 180 / Math.PI);
            return new VisionRectangle2D((hull[0].X + hull[1].X) / 2, (hull[0].Y + hull[1].Y) / 2, length, 0, angle);
        }
        var bestArea = double.PositiveInfinity;
        var bestCenter = new VisionPoint2D(hull[0].X, hull[0].Y);
        var bestWidth = 0d; var bestHeight = 0d; var bestAngle = 0d;
        for (var edgeIndex = 0; edgeIndex < hull.Count; edgeIndex++)
        {
            var a = hull[edgeIndex]; var b = hull[(edgeIndex + 1) % hull.Count];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var edgeLength = Math.Sqrt(dx * dx + dy * dy);
            if (edgeLength < 1e-12) continue;
            var ux = dx / edgeLength; var uy = dy / edgeLength;
            var vx = -uy; var vy = ux;
            double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
            double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
            foreach (var point in hull)
            {
                var pu = point.X * ux + point.Y * uy;
                var pv = point.X * vx + point.Y * vy;
                if (pu < minU) minU = pu;
                if (pu > maxU) maxU = pu;
                if (pv < minV) minV = pv;
                if (pv > maxV) maxV = pv;
            }
            var width = maxU - minU; var height = maxV - minV;
            var area = width * height;
            if (area >= bestArea) continue;
            bestArea = area;
            var midU = (minU + maxU) / 2; var midV = (minV + maxV) / 2;
            bestCenter = new VisionPoint2D(ux * midU + vx * midV, uy * midU + vy * midV);
            var baseAngle = Math.Atan2(uy, ux) * 180 / Math.PI;
            if (width >= height) { bestWidth = width; bestHeight = height; bestAngle = NormalizeAngle180(baseAngle); }
            else { bestWidth = height; bestHeight = width; bestAngle = NormalizeAngle180(baseAngle + 90); }
        }
        return new VisionRectangle2D(bestCenter.X, bestCenter.Y, bestWidth, bestHeight, bestAngle);
    }
}

public sealed class JLVisionIntersectionsNode : IVisionNodeExecutor
{
    public string Type => "geometry.intersections";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "lineCircle", "lineCircle", "circles", "segments", "line");
        if (operation == "line") return ExecuteLine(node, context);
        JlTuple? rows = null; JlTuple? columns = null; JlTuple? overlapping = null;
        try
        {
            using var start = new JlTuple(0d); using var extent = new JlTuple(2 * Math.PI); using var order = new JlTuple("positive");
            if (operation == "circles")
            {
                var a = context.Require<VisionCircle>("circle"); var b = context.Require<VisionCircle>("circle2");
                Validate(a); Validate(b);
                using var ar = new JlTuple(a.Y); using var ac = new JlTuple(a.X); using var radiusA = new JlTuple(a.Radius);
                using var br = new JlTuple(b.Y); using var bc = new JlTuple(b.X); using var radiusB = new JlTuple(b.Radius);
                JlOperatorSet.IntersectionCircles(ar, ac, radiusA, start, extent, order, br, bc, radiusB, start, extent, order, out rows, out columns, out overlapping);
            }
            else
            {
                var a = context.Require<VisionLine2D>("line"); Validate(a);
                using var r1 = new JlTuple(a.Start.Y); using var c1 = new JlTuple(a.Start.X); using var r2 = new JlTuple(a.End.Y); using var c2 = new JlTuple(a.End.X);
                if (operation == "lineCircle")
                {
                    var b = context.Require<VisionCircle>("circle"); Validate(b);
                    using var br = new JlTuple(b.Y); using var bc = new JlTuple(b.X); using var radius = new JlTuple(b.Radius);
                    JlOperatorSet.IntersectionLineCircle(r1, c1, r2, c2, br, bc, radius, start, extent, order, out rows, out columns);
                }
                else
                {
                    var b = context.Require<VisionLine2D>("line2"); Validate(b);
                    using var r3 = new JlTuple(b.Start.Y); using var c3 = new JlTuple(b.Start.X); using var r4 = new JlTuple(b.End.Y); using var c4 = new JlTuple(b.End.X);
                    JlOperatorSet.IntersectionSegments(r1, c1, r2, c2, r3, c3, r4, c4, out rows, out columns, out overlapping);
                }
            }
            var points = AdvancedJl.Points(rows!, columns!).OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
            var selected = AdvancedJl.Integer(node, "index", 0);
            if (selected < 0)
                throw new InvalidOperationException($"geometry.intersections.indexOutOfRange: index {selected} must be >= 0.");
            // 零交点是合法结果（分离/相离），不能当作越界失败；只有存在交点时 index 才需要落在范围内。
            if (points.Length > 0 && selected >= points.Length)
                throw new InvalidOperationException($"geometry.intersections.indexOutOfRange: index {selected} is outside intersection count {points.Length}.");
            var isOverlapping = overlapping is { Length: > 0 } && overlapping[0].D != 0;
            var parallelSegments = false;
            if (operation == "segments")
            {
                var first = context.Require<VisionLine2D>("line"); var second = context.Require<VisionLine2D>("line2");
                var a1 = first.End.X - first.Start.X; var a2 = first.End.Y - first.Start.Y;
                var b1 = second.End.X - second.Start.X; var b2 = second.End.Y - second.Start.Y;
                parallelSegments = Math.Abs(a1 * b2 - a2 * b1) <= 1e-12 * Math.Max(1, Math.Sqrt((a1 * a1 + a2 * a2) * (b1 * b1 + b2 * b2)));
            }
            var intersectionType = ClassifyIntersection(operation, points, isOverlapping, parallelSegments);
            var outputs = new Dictionary<string, VisionValue> { ["points"] = VisionValue.String(AdvancedJl.Json(points)), ["count"] = VisionValue.Integer(points.Length),
                ["found"] = VisionValue.Boolean(points.Length > 0), ["overlapping"] = VisionValue.Boolean(isOverlapping),
                ["intersectionType"] = VisionValue.String(intersectionType) };
            if (selected < points.Length) outputs["point"] = VisionValue.Point(points[selected]);
            var result = AdvancedJl.Result(node, operation, outputs);
            var diagnostics = CoordinateValidation.Diagnostics(Type, ("operator", operation), ("intersectionType", intersectionType),
                ("count", points.Length), ("found", points.Length > 0), ("overlapping", isOverlapping), ("selectedIndex", selected),
                ("pointOrder", "x-ascending-then-y-ascending"));
            outputs["diagnostics"] = VisionValue.String(diagnostics);
            var summary = new Dictionary<string, object?>(result.Summary)
            {
                ["intersectionType"] = intersectionType,
                ["diagnostics"] = diagnostics
            };
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, result.Overlays));
        }
        finally { rows?.Dispose(); columns?.Dispose(); overlapping?.Dispose(); }
    }
    /// <summary>
    /// 直线-直线模式：吸收原 geometry.intersection 的尺度无关无限直线求交语义（端点参数、有限线段判定、
    /// 平行/重合显式失败）。错误码保持旧值，迁移后的历史流程失败归因不变。
    /// </summary>
    private static ValueTask<NodeExecutorResult> ExecuteLine(NodeDefinition node, NodeExecutionContext context)
    {
        var a = context.Require<VisionLine2D>("line");
        var b = context.Require<VisionLine2D>("line2");
        var lenA = CoordinateValidation.RequireLine(a, "line");
        var lenB = CoordinateValidation.RequireLine(b, "line2");
        var tolerance = node.GetDouble("parallelTolerance", 0.000001);
        if (!double.IsFinite(tolerance) || tolerance < 0 || tolerance > 0.1)
            throw new InvalidOperationException("geometry.intersections parallelTolerance must be a finite angle in degrees within [0, 0.1].");
        var endpointTolerance = node.GetDouble("endpointTolerance", 1e-6);
        if (!double.IsFinite(endpointTolerance) || endpointTolerance < 0 || endpointTolerance > 1e6)
            throw new InvalidOperationException("geometry.intersections endpointTolerance must be finite and non-negative.");
        var requireWithin = node.GetBool("requireWithinSegments", false);
        var ux = (a.End.X - a.Start.X) / lenA; var uy = (a.End.Y - a.Start.Y) / lenA;
        var vx = (b.End.X - b.Start.X) / lenB; var vy = (b.End.Y - b.Start.Y) / lenB;
        var denominator = ux * vy - uy * vx;
        // parallelTolerance is an angular tolerance. Comparing sin(angle) keeps the decision
        // invariant when either segment is scaled, unlike a raw determinant threshold.
        var parallelThreshold = Math.Sin(tolerance * Math.PI / 180d);
        var offsetX = CoordinateValidation.RequireFinite(b.Start.X - a.Start.X, "intersection.offsetX");
        var offsetY = CoordinateValidation.RequireFinite(b.Start.Y - a.Start.Y, "intersection.offsetY");
        if (Math.Abs(denominator) <= parallelThreshold)
        {
            var perpendicularDistance = Math.Abs(offsetX * -uy + offsetY * ux);
            if (perpendicularDistance <= endpointTolerance)
                throw new InvalidOperationException("geometry.intersection.coincident: lines are coincident; no unique intersection point exists.");
            throw new InvalidOperationException($"geometry.intersection.parallel: lines are parallel (angleDeg={Math.Abs(denominator) * 180 / Math.PI:0.######}, toleranceDeg={tolerance:0.######}).");
        }
        var alongA = CoordinateValidation.RequireFinite((offsetX * vy - offsetY * vx) / denominator, "intersection.alongA");
        var alongB = CoordinateValidation.RequireFinite((offsetX * uy - offsetY * ux) / denominator, "intersection.alongB");
        var x = CoordinateValidation.RequireFinite(double.FusedMultiplyAdd(alongA, ux, a.Start.X), "intersection.x");
        var y = CoordinateValidation.RequireFinite(double.FusedMultiplyAdd(alongA, uy, a.Start.Y), "intersection.y");
        var tA = CoordinateValidation.RequireFinite(alongA / lenA, "intersection.tA");
        var tB = CoordinateValidation.RequireFinite(alongB / lenB, "intersection.tB");
        var endpointDistanceA = Math.Min(
            double.Hypot(x - a.Start.X, y - a.Start.Y), double.Hypot(x - a.End.X, y - a.End.Y));
        var endpointDistanceB = Math.Min(
            double.Hypot(x - b.Start.X, y - b.Start.Y), double.Hypot(x - b.End.X, y - b.End.Y));
        var endpointDistance = Math.Min(endpointDistanceA, endpointDistanceB);
        var withinA = tA >= -endpointTolerance / lenA && tA <= 1 + endpointTolerance / lenA;
        var withinB = tB >= -endpointTolerance / lenB && tB <= 1 + endpointTolerance / lenB;
        var within = withinA && withinB;
        if (requireWithin && !within)
            throw new InvalidOperationException($"geometry.intersection.outsideSegments: intersection lies outside the finite segments (tA={tA:0.###}, tB={tB:0.###}, endpointTolerance={endpointTolerance:0.######}); disable requireWithinSegments for infinite lines.");
        var angle = VisionGeometryHelpers.NormalizeAngleDifference(a.AngleDeg, b.AngleDeg);
        var point = new VisionPoint2D(x, y);
        var intersectionType = endpointDistance <= endpointTolerance ? "endpoint" : within ? "withinSegments" : "infiniteLines";
        var selected = AdvancedJl.Integer(node, "index", 0);
        if (selected < 0)
            throw new InvalidOperationException($"geometry.intersections.indexOutOfRange: index {selected} must be >= 0.");
        if (selected > 0)
            throw new InvalidOperationException($"geometry.intersections.indexOutOfRange: index {selected} is outside intersection count 1.");
        var diag = CoordinateValidation.Diagnostics("geometry.intersections",
            ("operator", "line"), ("x", x), ("y", y), ("tA", tA), ("tB", tB), ("withinSegments", within),
            ("intersectionType", intersectionType), ("endpointDistanceA", endpointDistanceA),
            ("endpointDistanceB", endpointDistanceB), ("endpointDistance", endpointDistance),
            ("endpointTolerance", endpointTolerance), ("parallelToleranceDeg", tolerance), ("angleDeg", angle),
            ("lineALength", lenA), ("lineBLength", lenB));
        var points = new[] { point };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.Point(point),
            ["points"] = VisionValue.String(AdvancedJl.Json(points)),
            ["count"] = VisionValue.Integer(1),
            ["found"] = VisionValue.Boolean(true),
            ["overlapping"] = VisionValue.Boolean(false),
            ["x"] = VisionValue.Double(x),
            ["y"] = VisionValue.Double(y),
            ["tA"] = VisionValue.Double(tA),
            ["tB"] = VisionValue.Double(tB),
            ["withinSegments"] = VisionValue.Boolean(within),
            ["intersectionType"] = VisionValue.String(intersectionType),
            ["endpointDistanceA"] = VisionValue.Double(endpointDistanceA),
            ["endpointDistanceB"] = VisionValue.Double(endpointDistanceB),
            ["endpointDistance"] = VisionValue.Double(endpointDistance),
            ["angleDeg"] = VisionValue.Double(angle),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var result = AdvancedJl.Result(node, "line", outputs);
        var summary = new Dictionary<string, object?>(result.Summary)
        {
            ["x"] = Math.Round(x, 3), ["y"] = Math.Round(y, 3), ["tA"] = tA, ["tB"] = tB,
            ["withinSegments"] = within, ["intersectionType"] = intersectionType,
            ["endpointDistanceA"] = endpointDistanceA, ["endpointDistanceB"] = endpointDistanceB,
            ["endpointDistance"] = endpointDistance, ["diagnostics"] = diag
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary,
            [new VisionOverlay("intersection", VisionOverlayType.Point, X: x, Y: y, Stroke: "#eb2f96", StrokeWidth: 3)]));
    }

    private static string ClassifyIntersection(string operation, IReadOnlyList<VisionPoint2D> points, bool overlapping, bool parallelSegments)
    {
        if (overlapping) return operation == "circles" ? "coincident" : "collinearOverlap";
        return operation switch
        {
            "lineCircle" => points.Count switch { 0 => "separated", 1 => "tangent", _ => "intersecting" },
            "circles" => points.Count switch { 0 => "separated", 1 => "tangent", _ => "intersecting" },
            "segments" when points.Count == 0 => parallelSegments ? "parallel" : "disjoint",
            "segments" when points.Count == 1 => "endpointTouch",
            "segments" => "crossing",
            _ => "unknown"
        };
    }

    private static void Validate(VisionCircle circle)
    {
        if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y) || !double.IsFinite(circle.Radius) || circle.Radius <= 0) throw new InvalidOperationException("圆心必须有限，半径必须为正。");
    }
    private static void Validate(VisionLine2D line)
    {
        if (!double.IsFinite(line.Start.X) || !double.IsFinite(line.Start.Y) || !double.IsFinite(line.End.X) || !double.IsFinite(line.End.Y) || line.Length < 1e-9) throw new InvalidOperationException("线段需要两个不同的有限坐标点。");
    }
}
