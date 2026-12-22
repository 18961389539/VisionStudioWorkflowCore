using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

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
            floatSource = JlVisionFeatureExtractAlgorithms.ToFloatSource(sourceImage.Mat, is16Bit);
            gradX = new Mat();
            gradY = new Mat();
            gradMag = new Mat();
            JlVisionFeatureExtractAlgorithms.ComputeGradients(floatSource, gradX, gradY, gradMag);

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
            var noiseFloor = JlVisionFeatureExtractAlgorithms.EstimateNoiseFloor(floatSource);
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
