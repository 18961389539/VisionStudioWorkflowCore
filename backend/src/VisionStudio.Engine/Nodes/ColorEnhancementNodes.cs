using System.Diagnostics;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal sealed class ColorChannels(JlImage first, JlImage second, JlImage third, string names) : IDisposable
{
    public JlImage First { get; } = first;
    public JlImage Second { get; } = second;
    public JlImage Third { get; } = third;
    public string Names { get; } = names;
    public void Dispose() { First.Dispose(); Second.Dispose(); Third.Dispose(); }

    public static void Validate(VisionImage source)
    {
        if (source.Mat.Empty() || source.Mat.Depth() != MatType.CV_8U || source.Mat.Channels() is not (1 or 3 or 4))
            throw new InvalidOperationException("Color and enhancement nodes require a nonempty 8-bit grayscale or BGR(A) image.");
    }

    public static ColorChannels Create(VisionImage source, string space, string channelOrder = "bgr")
    {
        Validate(source);
        space = space.Trim().ToLowerInvariant();
        if (space is not ("rgb" or "hsv" or "lab")) throw new InvalidOperationException("Color space must be rgb, hsv or lab.");
        var order = channelOrder.Trim().ToLowerInvariant();
        if (order is not ("bgr" or "rgb")) throw new InvalidOperationException("Channel order must be bgr or rgb.");
        using var native = JLVisionImages.FromMat(source.Mat);
        using var count = native.CountChannels();
        using var native1 = count.I == 1 ? native.CopyImage() : native.AccessChannel(1);
        using var native2 = count.I == 1 ? native.CopyImage() : native.AccessChannel(2);
        using var native3 = count.I == 1 ? native.CopyImage() : native.AccessChannel(3);
        var redByte = order == "rgb" ? native3 : native1;
        var greenByte = native2;
        var blueByte = order == "rgb" ? native1 : native3;
        using var r = Normalize(redByte); using var g = Normalize(greenByte); using var b = Normalize(blueByte);
        if (space == "rgb") return new(r.CopyImage(), g.CopyImage(), b.CopyImage(), "R(0..1),G(0..1),B(0..1)");
        if (space == "lab")
        {
            // Native CIELAB conversion expects linear RGB. Camera byte buffers are
            // interpreted as sRGB, so decode its piecewise transfer function first.
            using var linearR = DecodeSrgb(r, source.Width, source.Height);
            using var linearG = DecodeSrgb(g, source.Width, source.Height);
            using var linearB = DecodeSrgb(b, source.Width, source.Height);
            var l = linearR.TransFromRgb(linearG, linearB, out var a, out var labB, "cielab");
            return new(l, a, labB, "L*(0..100,D65),a*,b*");
        }
        using var first = r.TransFromRgb(g, b, out var second, out var third, "hsv");
        try
        {
            return new(first.ScaleImage(180 / Math.PI, 0d), second, third, "H(0..360deg),S(0..1),V(0..1)");
        }
        catch { second.Dispose(); third.Dispose(); throw; }
    }

    private static JlImage Normalize(JlImage input)
    {
        using var real = input.ConvertImageType("real");
        return real.ScaleImage(1d / 255, 0d);
    }

    private static JlImage DecodeSrgb(JlImage channel, int width, int height)
    {
        using var low = channel.ScaleImage(1d / 12.92, 0d);
        using var shifted = channel.ScaleImage(1d / 1.055, .055 / 1.055); using var high = shifted.PowImage(2.4);
        using var lowRegion = channel.Threshold(0d, .04045); using var byteMask = lowRegion.RegionToBin(1, 0, width, height);
        using var mask = byteMask.ConvertImageType("real"); using var inverse = mask.ScaleImage(-1d, 1d);
        using var lowPart = low.MultImage(mask, 1d, 0d); using var highPart = high.MultImage(inverse, 1d, 0d);
        return lowPart.AddImage(highPart, 1d, 0d);
    }

    public static JlImage Gray(VisionImage source)
    {
        Validate(source);
        using var native = JLVisionImages.FromMat(source.Mat); using var channels = native.CountChannels();
        return channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray();
    }

    public static int Window(NodeDefinition node, int fallback)
    {
        var size = node.GetInt("windowSize", fallback);
        if (size is < 3 or > 255 || size % 2 == 0) throw new InvalidOperationException("Window size must be an odd integer in 3..255.");
        return size;
    }
}

public sealed class ImageColorConvertNode : IVisionNodeExecutor
{
    public string Type => "image.colorConvert";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var space = node.GetString("space", "hsv").Trim().ToLowerInvariant();
        var channelOrder = node.GetString("channelOrder", "bgr").Trim().ToLowerInvariant();
        var inputColorSpace = node.GetString("inputColorSpace", "srgb").Trim().ToLowerInvariant();
        if (inputColorSpace is not ("srgb" or "linear"))
            throw new InvalidOperationException("image.colorConvert inputColorSpace must be srgb or linear.");
        if (inputColorSpace == "linear" && space is "hsv" or "lab")
            throw new InvalidOperationException("image.colorConvert HSV/Lab conversion requires sRGB input; select rgb for normalized linear values or encode to sRGB first.");
        var source = context.RequireImage("image");
        using var channels = ColorChannels.Create(source, space, channelOrder);
        var outputs = new Dictionary<string, VisionValue>();
        try
        {
            foreach (var (key, value) in new[] { ("channel1", channels.First), ("channel2", channels.Second), ("channel3", channels.Third) })
            {
                cancellationToken.ThrowIfCancellationRequested();
                outputs[key] = VisionValue.Image(VisionImage.Own(JLVisionImages.ToMat(value)));
            }
            outputs["channelNames"] = VisionValue.String(channels.Names);
            var diag = CoordinateValidation.Diagnostics(Type, ("space", space), ("channelOrder", channelOrder), ("channelNames", channels.Names),
                ("inputColorSpace", inputColorSpace), ("assumedSrgb", inputColorSpace == "srgb"),
                ("inputDepth", source.Mat.Depth().ToString()), ("inputChannels", source.Mat.Channels()),
                ("alphaIgnored", source.Mat.Channels() == 4), ("channelOrderIgnoredForGray", source.Mat.Channels() == 1),
                ("transferFunction", space == "lab" && inputColorSpace == "srgb" ? "sRGB EOTF then D65 Lab" : "none"));
            outputs["diagnostics"] = VisionValue.String(diag);
            return ValueTask.FromResult(new NodeExecutorResult(outputs, new Dictionary<string, object?> { ["space"] = space, ["channelOrder"] = channelOrder, ["channelNames"] = channels.Names, ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag }));
        }
        catch { foreach (var output in outputs.Values) (output.Value as IDisposable)?.Dispose(); throw; }
    }
}

internal static class RegionFromColorRangeCore
{
    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, string nodeType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(nodeType + " requires a node definition.");
        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "empty"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("region.fromColorRange emptyPolicy must be empty or fail");
        var (source, scoped) = RegionNodeHelpers.Source(context);
        var space = node.GetString("space", "hsv").Trim().ToLowerInvariant();
        var min = new[] { node.GetDouble("min1", 0), node.GetDouble("min2", 0), node.GetDouble("min3", .5) };
        var max = new[] { node.GetDouble("max1", 360), node.GetDouble("max2", 1), node.GetDouble("max3", 1) };
        var lower = space == "lab" ? new[] { 0d, -200, -200 } : new[] { 0d, 0, 0 };
        var upper = space switch { "lab" => new[] { 100d, 200, 200 }, "rgb" => new[] { 1d, 1, 1 }, _ => new[] { 360d, 1, 1 } };
        for (var i = 0; i < 3; i++)
            if (!double.IsFinite(min[i]) || !double.IsFinite(max[i]) || min[i] < lower[i] || max[i] < lower[i] || min[i] > upper[i] || max[i] > upper[i] || min[i] > max[i] && (space != "hsv" || i != 0))
                throw new InvalidOperationException("Color bounds must fit the selected color space and be ordered (HSV hue may wrap).");
        using var channels = ColorChannels.Create(source, space);
        using var domain = DefectNodeHelpers.Domain(channels.First, source.Width, source.Height, scoped, context);
        using var first = channels.First.ReduceDomain(domain);
        using var range1 = min[0] <= max[0] ? first.Threshold(min[0], max[0]) : WrappedHue(first, min[0], max[0]);
        using var range2 = channels.Second.Threshold(min[1], max[1]); using var range3 = channels.Third.Threshold(min[2], max[2]);
        using var both = range1.Intersection(range2); using var selected = both.Intersection(range3);
        var result = RegionNodeHelpers.Result(JLVisionRegions.FromNative(selected, source.Width, source.Height, cancellationToken), cancellationToken);
        var found = result.Outputs.TryGetValue("found", out var foundValue) && foundValue.Value is true;
        if (!found && emptyPolicy == "fail")
        {
            foreach (var output in result.Outputs.Values) (output.Value as IDisposable)?.Dispose();
            throw new InvalidOperationException("region.fromColorRange produced no pixels and emptyPolicy=fail.");
        }
        return (result with { Summary = new Dictionary<string, object?>(result.Summary) { ["space"] = space, ["emptyPolicy"] = emptyPolicy, ["algorithmBackend"] = "jlvision" } });
    }
    private static JlRegion WrappedHue(JlImage image, double min, double max)
    {
        using var high = image.Threshold(min, 360d); using var low = image.Threshold(0d, max);
        return high.Union2(low);
    }
}

public sealed class ColorDifferenceNode : IVisionNodeExecutor
{
    public string Type => "measure.colorDifference";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (source, scoped) = RegionNodeHelpers.Source(context);
        // 度量在参考校验之前确定：失败诊断也要报告实际请求的公式，而不是固定写 CIE76。
        var metricName = CoordinateValidation.RequireNonEmpty(node.GetString("metric", "CIE76"), "metric").Trim().ToUpperInvariant() switch
        {
            "CIE76" => "CIE76",
            "CIEDE2000" => "CIEDE2000",
            _ => throw new InvalidOperationException("measure.colorDifference metric must be CIE76 or CIEDE2000.")
        };
        using var current = ColorChannels.Create(source, "lab");
        var hasReference = context.TryGetValue("reference", out var referenceValue);
        var registrationEvidence = "constant-reference";
        VisionImage? constant = null; ColorChannels? reference = null;
        try
        {
            if (hasReference)
            {
                var image = referenceValue.Require<VisionImage>("reference"); DefectNodeHelpers.SameSize(source, image);
                var registered = node.GetBool("referenceRegistered", false);
                var residual = node.GetDouble("registrationResidualPx", 0);
                var maxResidual = node.GetDouble("maxRegistrationResidualPx", .5);
                if (!double.IsFinite(residual) || residual < 0 || !double.IsFinite(maxResidual) || maxResidual < 0)
                    throw new InvalidOperationException("Color difference registration residual must be finite and non-negative.");
                // 同尺寸不代表已配准：参考图与当前图声明了不同坐标帧时，布尔标记不能覆盖这个冲突。
                var frameMismatch = !string.IsNullOrWhiteSpace(image.CoordinateFrame)
                    && !string.IsNullOrWhiteSpace(source.CoordinateFrame)
                    && !string.Equals(image.CoordinateFrame, source.CoordinateFrame, StringComparison.OrdinalIgnoreCase);
                // 真实变换证据：registrationTransform 是把参考图映射进当前帧的单应。
                // referenceRegistered + 手填残差只是声明，不构成配准证据；声明帧冲突时，
                // 只有帧段一致的变换（reference 帧 -> current 帧）才能消解冲突。
                VisionTransform2D? registrationTransform = null;
                if (context.TryGetValue("registrationTransform", out var transformValue))
                {
                    registrationTransform = transformValue.Require<VisionTransform2D>("registrationTransform");
                    CoordinateValidation.ValidateTransform(registrationTransform, "measure.colorDifference.registrationTransform");
                }
                var sameFrame = !string.IsNullOrWhiteSpace(image.CoordinateFrame)
                    && string.Equals(image.CoordinateFrame, source.CoordinateFrame, StringComparison.OrdinalIgnoreCase);
                var transformBridgesFrames = registrationTransform is not null
                    && (string.IsNullOrWhiteSpace(image.CoordinateFrame)
                        || string.Equals(registrationTransform.SourceFrame, image.CoordinateFrame, StringComparison.OrdinalIgnoreCase))
                    && (string.IsNullOrWhiteSpace(source.CoordinateFrame)
                        || string.Equals(registrationTransform.TargetFrame, source.CoordinateFrame, StringComparison.OrdinalIgnoreCase));
                var transformEvidence = registrationTransform is not null && (!frameMismatch || transformBridgesFrames);
                registrationEvidence = transformEvidence ? "transform-evidence"
                    : frameMismatch ? "frame-mismatch"
                    : sameFrame ? "same-coordinate-frame"
                    : "declared-registration";
                if (frameMismatch && !transformEvidence || registrationEvidence == "declared-registration" || !registered || residual > maxResidual)
                {
                    var reason = frameMismatch && !transformEvidence ? "reference-frame-mismatch"
                        : registrationEvidence == "declared-registration" ? "registration-evidence-required"
                        : !registered ? "reference-not-registered" : "registration-residual-exceeds-tolerance";
                    var failureDiag = CoordinateValidation.Diagnostics(Type, ("found", false), ("reason", reason),
                        ("referenceFrame", image.CoordinateFrame), ("currentFrame", source.CoordinateFrame),
                        ("registrationEvidence", registrationEvidence),
                        ("registrationTransform", registrationTransform is null ? "none" : $"{registrationTransform.SourceFrame}->{registrationTransform.TargetFrame}"),
                        ("registrationResidualPx", residual), ("maxRegistrationResidualPx", maxResidual),
                        ("alignmentValid", false), ("metric", metricName),
                        ("whitePoint", "D65"), ("observer", "CIE 1931 2-degree"),
                        ("referenceSource", "image"));
                    return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
                    {
                        ["found"] = VisionValue.Boolean(false), ["alignmentValid"] = VisionValue.Boolean(false),
                        ["image"] = VisionValue.Image(source.CloneOwned()), ["diagnostics"] = VisionValue.String(failureDiag)
                    }, new Dictionary<string, object?> { ["found"] = false, ["reason"] = reason, ["alignmentValid"] = false,
                        ["referenceFrame"] = image.CoordinateFrame, ["currentFrame"] = source.CoordinateFrame,
                        ["registrationEvidence"] = registrationEvidence,
                        ["registrationResidualPx"] = residual, ["diagnostics"] = failureDiag }));
                }
                if (transformEvidence)
                {
                    // 真实变换路径：用单应把参考图重采样进当前帧，配准不只是声明而是真正执行。
                    using var homography = Mat.WrapPixelData(3, 3, MatType.CV_64FC1, registrationTransform!.Matrix);
                    using var warped = new Mat();
                    Cv2.WarpPerspective(image.Mat, warped, homography, new Size(source.Width, source.Height));
                    using var warpedImage = VisionImage.Borrow(warped);
                    reference = ColorChannels.Create(warpedImage, "lab");
                }
                else reference = ColorChannels.Create(image, "lab");
            }
            else
            {
                var red = node.GetDouble("referenceRed", 255); var green = node.GetDouble("referenceGreen", 255); var blue = node.GetDouble("referenceBlue", 255);
                if (new[] { red, green, blue }.Any(v => !double.IsFinite(v) || v is < 0 or > 255 || v != Math.Truncate(v)))
                    throw new InvalidOperationException("Reference sRGB channels must be integers in 0..255.");
                constant = VisionImage.Own(new Mat(1, 1, MatType.CV_8UC3, new Scalar(blue, green, red)));
                reference = ColorChannels.Create(constant, "lab");
            }
            using var distance = metricName == "CIEDE2000"
                ? Ciede2000Distance(current, reference, source.Width, source.Height, hasReference, cancellationToken)
                : Cie76Distance(current, reference, hasReference);
            using var domain = DefectNodeHelpers.Domain(distance, source.Width, source.Height, scoped, context);
            var differenceRegion = JLVisionRegions.FromNative(domain, source.Width, source.Height, cancellationToken);
            var differenceArea = JLVisionRegions.PixelArea(differenceRegion);

            var threshold = node.GetDouble("deltaEThreshold", 0);
            if (!double.IsFinite(threshold) || threshold is < 0 or > 1000)
                throw new InvalidOperationException("measure.colorDifference deltaEThreshold must be finite within 0..1000 (0 disables the gate).");
            var thresholdEnabled = threshold > 0;
            VisionRegion? defectRegion = null; double defectArea = 0;
            if (thresholdEnabled)
            {
                using var above = distance.Threshold(threshold, 1e9);
                using var clipped = above.Intersection(domain);
                defectRegion = JLVisionRegions.FromNative(clipped, source.Width, source.Height, cancellationToken);
                defectArea = JLVisionRegions.PixelArea(defectRegion);
            }
            // region/area 是下游一直用的“结果区域”：开启阈值后指向超差区域，未开启时保持完整差异区域。
            var selectedRegion = defectRegion ?? differenceRegion;
            var area = thresholdEnabled ? defectArea : differenceArea;
            var found = differenceArea > 0;
            var withinTolerance = thresholdEnabled && defectArea == 0;
            var evaluationState = !thresholdEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";
            var evaluationReason = !found ? "empty-domain" : !thresholdEnabled ? "not-evaluated" : withinTolerance ? "ok" : "above-threshold";

            using var distanceImage = VisionImage.Own(JLVisionImages.ToMat(distance));
            var (p50, p90, p95, p99, overflow, histogramSamples, nonFiniteSamples, overflowSaturated) = Percentiles(distanceImage.Mat, differenceRegion, cancellationToken);

            var outputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(found), ["area"] = VisionValue.Double(area),
                ["alignmentValid"] = VisionValue.Boolean(true), ["region"] = VisionValue.Region(selectedRegion),
                ["differenceRegion"] = VisionValue.Region(differenceRegion), ["differenceArea"] = VisionValue.Double(differenceArea),
                ["thresholdEnabled"] = VisionValue.Boolean(thresholdEnabled), ["deltaEThreshold"] = VisionValue.Double(threshold),
                ["withinTolerance"] = VisionValue.Boolean(withinTolerance), ["evaluationState"] = VisionValue.String(evaluationState),
                ["reason"] = VisionValue.String(evaluationReason),
                ["metric"] = VisionValue.String(metricName),
                ["whitePoint"] = VisionValue.String("D65"), ["observer"] = VisionValue.String("CIE 1931 2-degree"),
                ["srgbConversion"] = VisionValue.String("sRGB EOTF -> linear RGB -> XYZ(D65) -> CIELAB"),
                ["referenceSource"] = VisionValue.String(hasReference ? "image" : "srgb-constant"),
                ["p50DeltaE"] = VisionValue.Double(p50), ["p90DeltaE"] = VisionValue.Double(p90),
                ["p95DeltaE"] = VisionValue.Double(p95), ["p99DeltaE"] = VisionValue.Double(p99)
            };
            if (defectRegion is not null)
            {
                outputs["defectRegion"] = VisionValue.Region(defectRegion);
                outputs["defectArea"] = VisionValue.Double(defectArea);
            }
            var summary = new Dictionary<string, object?>
            {
                ["found"] = found, ["area"] = area, ["differenceArea"] = differenceArea, ["defectArea"] = thresholdEnabled ? defectArea : null,
                ["thresholdEnabled"] = thresholdEnabled, ["deltaEThreshold"] = threshold, ["withinTolerance"] = withinTolerance,
                ["evaluationState"] = evaluationState, ["reason"] = evaluationReason,
                ["metric"] = metricName, ["whitePoint"] = "D65", ["observer"] = "CIE 1931 2-degree",
                ["srgbConversion"] = "sRGB EOTF -> linear RGB -> XYZ(D65) -> CIELAB",
                ["referenceSource"] = hasReference ? "image" : "srgb-constant", ["algorithmBackend"] = "jlvision",
                ["registrationEvidence"] = registrationEvidence
            };
            if (found)
            {
                var stats = DefectNodeHelpers.Statistics(distance, domain);
                outputs["deltaE"] = VisionValue.Double(stats.Mean); outputs["maxDeltaE"] = VisionValue.Double(stats.Max); outputs["stdDev"] = VisionValue.Double(stats.Deviation);
                summary["deltaE"] = stats.Mean; summary["maxDeltaE"] = stats.Max; summary["stdDev"] = stats.Deviation;
                // 全零差异是“参考与当前一致”的明确状态，不是缺测；下游需要能区分 0 差异与空域。
                var allZeroDifference = stats.Max <= 0;
                outputs["allZeroDifference"] = VisionValue.Boolean(allZeroDifference);
                outputs["differenceState"] = VisionValue.String(allZeroDifference ? "zero" : "non-zero");
                summary["allZeroDifference"] = allZeroDifference;
                summary["differenceState"] = allZeroDifference ? "zero" : "non-zero";
            }
            else
            {
                outputs["differenceState"] = VisionValue.String("empty-domain");
                summary["differenceState"] = "empty-domain";
            }
            summary["percentileDefinition"] = "histogram-upper-bin-bound";
            summary["percentileBinWidth"] = 0.25;
            summary["percentileOverflowThreshold"] = 100;
            summary["percentileOverflowSaturatedCount"] = overflowSaturated;
            summary["percentileOverflowDefinition"] = "1.0-resolution bins in [100,300); values >= 300 saturate at 300";
            summary["histogramSampleCount"] = histogramSamples;
            summary["nonFiniteSampleCount"] = nonFiniteSamples;
            summary["differencePixelCount"] = differenceArea;
            summary["histogramCoverageComplete"] = histogramSamples + nonFiniteSamples >= differenceArea;
            outputs["percentileDefinition"] = VisionValue.String("histogram-upper-bin-bound");
            outputs["percentileOverflowSaturatedCount"] = VisionValue.Integer(overflowSaturated);
            outputs["histogramSampleCount"] = VisionValue.Integer((int)Math.Min(int.MaxValue, histogramSamples));
            outputs["nonFiniteSampleCount"] = VisionValue.Integer((int)Math.Min(int.MaxValue, nonFiniteSamples));
            summary["p50DeltaE"] = p50; summary["p90DeltaE"] = p90; summary["p95DeltaE"] = p95; summary["p99DeltaE"] = p99;
            summary["clippedDeltaECount"] = overflow;
            var colorDiag = CoordinateValidation.Diagnostics(Type, ("found", found), ("area", area), ("metric", metricName),
                ("whitePoint", "D65"), ("observer", "CIE 1931 2-degree"),
                ("srgbConversion", "sRGB EOTF -> linear RGB -> XYZ(D65) -> CIELAB"),
                ("referenceSource", hasReference ? "image" : "srgb-constant"), ("registrationEvidence", registrationEvidence), ("alignmentValid", true),
                ("registrationTransformApplied", registrationEvidence == "transform-evidence"),
                ("referenceFrame", hasReference ? referenceValue!.Require<VisionImage>("reference").CoordinateFrame : "constant"),
                ("currentFrame", source.CoordinateFrame),
                ("registrationResidualPx", hasReference ? node.GetDouble("registrationResidualPx", 0) : 0), ("width", source.Width), ("height", source.Height),
                ("differenceArea", differenceArea), ("defectArea", thresholdEnabled ? defectArea : null),
                ("thresholdEnabled", thresholdEnabled), ("deltaEThreshold", threshold), ("withinTolerance", withinTolerance),
                ("evaluationState", evaluationState), ("reason", evaluationReason),
                ("p50DeltaE", p50), ("p95DeltaE", p95), ("p99DeltaE", p99), ("clippedDeltaECount", overflow),
                ("percentileDefinition", "histogram-upper-bin-bound"),
                ("percentileOverflowDefinition", "1.0-resolution bins in [100,300); values >= 300 saturate at 300"),
                ("percentileOverflowSaturatedCount", overflowSaturated), ("histogramSampleCount", histogramSamples),
                ("nonFiniteSampleCount", nonFiniteSamples), ("differencePixelCount", differenceArea),
                ("histogramCoverageComplete", histogramSamples + nonFiniteSamples >= differenceArea),
                ("deltaE", summary.GetValueOrDefault("deltaE")), ("maxDeltaE", summary.GetValueOrDefault("maxDeltaE")),
                ("allZeroDifference", summary.GetValueOrDefault("allZeroDifference")));
            outputs["diagnostics"] = VisionValue.String(colorDiag); summary["diagnostics"] = colorDiag;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                outputs["image"] = VisionValue.Image(distanceImage.CloneOwned());
                outputs["domainImage"] = VisionValue.DomainImage(new VisionDomainImage(distanceImage.CloneOwned(), selectedRegion));
                return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
            }
            catch { foreach (var value in outputs.Values) (value.Value as IDisposable)?.Dispose(); throw; }
        }
        finally { reference?.Dispose(); constant?.Dispose(); }
    }
    /// <summary>在差异区域的像素上建 0.25 ΔE 直方图；>100 的极值单独计数，避免截断后分位数失真。</summary>
    private static (double P50, double P90, double P95, double P99, long Overflow, long Samples, long NonFinite, long OverflowSaturated) Percentiles(Mat mat, VisionRegion region, CancellationToken cancellationToken)
    {
        using var single = new Mat();
        mat.ConvertTo(single, MatType.CV_32F);
        var rows = single.AsRows<float>();
        const double binWidth = 0.25; const int bins = 400;      // [0,100)
        const int overflowBins = 200;                            // [100,300)，1.0 分辨率
        var histogram = new long[bins];
        var overflowHistogram = new long[overflowBins];
        long overflow = 0;
        long overflowSaturated = 0;
        long nonFinite = 0;
        foreach (var component in region.Components)
        {
            foreach (var run in component.Runs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var column = run.StartColumn; column <= run.EndColumn; column++)
                {
                    var value = rows[run.Row][column];
                    if (!float.IsFinite(value)) { nonFinite++; continue; }
                    if (value >= 100)
                    {
                        // >100 的极值不再全部塞进同一个桶：1.0 分辨率保证 p99 不会一律报 100，
                        // 只有 >=300 才退化为饱和计数（单独报，提示分位被下界化）。
                        overflow++;
                        var index = (int)(value - 100);
                        if (index >= overflowBins) { index = overflowBins - 1; overflowSaturated++; }
                        overflowHistogram[index]++;
                    }
                    else histogram[(int)(value / binWidth)]++;
                }
            }
        }
        // 总样本数必须把 [100,300) 的溢出区算进来，否则分位会按偏小的分母计算而整体偏低。
        var total = histogram.Sum() + overflow;
        double At(double fraction)
        {
            if (total == 0) return 0;
            var target = (long)Math.Ceiling(fraction * total);
            long cumulative = 0;
            for (var index = 0; index < bins; index++)
            {
                cumulative += histogram[index];
                // 返回桶上界：样本值落在 [lower, upper)，对外声明的是不低估该分位的上界。
                if (cumulative >= target) return (index + 1) * binWidth;
            }
            for (var index = 0; index < overflowBins; index++)
            {
                cumulative += overflowHistogram[index];
                if (cumulative >= target) return 100 + index + 1;
            }
            return 100 + overflowBins;
        }
        return (At(.5), At(.9), At(.95), At(.99), overflow, total, nonFinite, overflowSaturated);
    }

    /// <summary>CIE76：逐像素 Lab 欧氏距离，保持历史输出、阈值与分位数口径不变。</summary>
    private static JlImage Cie76Distance(ColorChannels current, ColorChannels reference, bool image)
    {
        using var d1 = Difference(current.First, reference.First, image);
        using var d2 = Difference(current.Second, reference.Second, image);
        using var d3 = Difference(current.Third, reference.Third, image);
        using var s1 = d1.MultImage(d1, 1d, 0d); using var s2 = d2.MultImage(d2, 1d, 0d); using var s3 = d3.MultImage(d3, 1d, 0d);
        using var sum12 = s1.AddImage(s2, 1d, 0d); using var sum = sum12.AddImage(s3, 1d, 0d);
        return sum.SqrtImage();
    }

    /// <summary>逐像素 CIEDE2000（kL=kC=kH=1，D65/2°）；常量参考色只读取一次，图像参考逐像素配对。</summary>
    private static JlImage Ciede2000Distance(ColorChannels current, ColorChannels reference, int width, int height, bool hasReference, CancellationToken cancellationToken)
    {
        using var currentL = JLVisionImages.ToMat(current.First);
        using var currentA = JLVisionImages.ToMat(current.Second);
        using var currentB = JLVisionImages.ToMat(current.Third);
        using var referenceL = JLVisionImages.ToMat(reference.First);
        using var referenceA = JLVisionImages.ToMat(reference.Second);
        using var referenceB = JLVisionImages.ToMat(reference.Third);
        var currentLRows = currentL.AsRows<float>();
        var currentARows = currentA.AsRows<float>();
        var currentBRows = currentB.AsRows<float>();
        var referenceLRows = referenceL.AsRows<float>();
        var referenceARows = referenceA.AsRows<float>();
        var referenceBRows = referenceB.AsRows<float>();
        var values = new float[checked(width * height)];
        if (hasReference)
        {
            for (var row = 0; row < height; row++)
            {
                if ((row & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                var currentLRow = currentLRows[row]; var currentARow = currentARows[row]; var currentBRow = currentBRows[row];
                var referenceLRow = referenceLRows[row]; var referenceARow = referenceARows[row]; var referenceBRow = referenceBRows[row];
                for (var column = 0; column < width; column++)
                    values[row * width + column] = (float)Ciede2000(
                        currentLRow[column], currentARow[column], currentBRow[column],
                        referenceLRow[column], referenceARow[column], referenceBRow[column]);
            }
        }
        else
        {
            var referenceLValue = referenceLRows[0][0];
            var referenceAValue = referenceARows[0][0];
            var referenceBValue = referenceBRows[0][0];
            for (var row = 0; row < height; row++)
            {
                if ((row & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                var currentLRow = currentLRows[row]; var currentARow = currentARows[row]; var currentBRow = currentBRows[row];
                for (var column = 0; column < width; column++)
                    values[row * width + column] = (float)Ciede2000(
                        currentLRow[column], currentARow[column], currentBRow[column],
                        referenceLValue, referenceAValue, referenceBValue);
            }
        }
        using var mat = Mat.WrapPixelData(height, width, MatType.CV_32FC1, values);
        return JLVisionImages.FromMat(mat);
    }

    /// <summary>CIEDE2000 色差（kL=kC=kH=1，Sharma 2005 公式口径）。</summary>
    private static double Ciede2000(double l1, double a1, double b1, double l2, double a2, double b2)
    {
        const double pow25To7 = 6103515625d;
        var c1 = Math.Sqrt(a1 * a1 + b1 * b1);
        var c2 = Math.Sqrt(a2 * a2 + b2 * b2);
        var cBar = (c1 + c2) / 2;
        var cBar7 = Pow7(cBar);
        var g = .5 * (1 - Math.Sqrt(cBar7 / (cBar7 + pow25To7)));
        var a1Prime = (1 + g) * a1;
        var a2Prime = (1 + g) * a2;
        var c1Prime = Math.Sqrt(a1Prime * a1Prime + b1 * b1);
        var c2Prime = Math.Sqrt(a2Prime * a2Prime + b2 * b2);
        var h1Prime = HueAngle(b1, a1Prime);
        var h2Prime = HueAngle(b2, a2Prime);
        var deltaLPrime = l2 - l1;
        var deltaCPrime = c2Prime - c1Prime;
        double deltaHPrime;
        if (c1Prime * c2Prime == 0) deltaHPrime = 0;
        else
        {
            var hueDifference = h2Prime - h1Prime;
            if (hueDifference > 180) hueDifference -= 360;
            else if (hueDifference < -180) hueDifference += 360;
            deltaHPrime = 2 * Math.Sqrt(c1Prime * c2Prime) * Math.Sin(hueDifference * Math.PI / 360);
        }
        var lBarPrime = (l1 + l2) / 2;
        var cBarPrime = (c1Prime + c2Prime) / 2;
        double hBarPrime;
        if (c1Prime * c2Prime == 0) hBarPrime = h1Prime + h2Prime;
        else
        {
            var hueSum = h1Prime + h2Prime;
            hBarPrime = Math.Abs(h1Prime - h2Prime) <= 180 ? hueSum / 2 : hueSum < 360 ? (hueSum + 360) / 2 : (hueSum - 360) / 2;
        }
        var hBarRadians = hBarPrime * Math.PI / 180;
        var t = 1 - .17 * Math.Cos(hBarRadians - Math.PI / 6) + .24 * Math.Cos(2 * hBarRadians)
            + .32 * Math.Cos(3 * hBarRadians + Math.PI / 30) - .20 * Math.Cos(4 * hBarRadians - 63 * Math.PI / 180);
        var deltaTheta = 30 * Math.Exp(-Math.Pow((hBarPrime - 275) / 25, 2));
        var cBarPrime7 = Pow7(cBarPrime);
        var rC = 2 * Math.Sqrt(cBarPrime7 / (cBarPrime7 + pow25To7));
        var lOffset = lBarPrime - 50;
        var sL = 1 + .015 * lOffset * lOffset / Math.Sqrt(20 + lOffset * lOffset);
        var sC = 1 + .045 * cBarPrime;
        var sH = 1 + .015 * cBarPrime * t;
        var rT = -Math.Sin(2 * deltaTheta * Math.PI / 180) * rC;
        var lTerm = deltaLPrime / sL;
        var cTerm = deltaCPrime / sC;
        var hTerm = deltaHPrime / sH;
        return Math.Sqrt(lTerm * lTerm + cTerm * cTerm + hTerm * hTerm + rT * cTerm * hTerm);
    }

    private static double HueAngle(double b, double aPrime)
    {
        if (aPrime == 0 && b == 0) return 0;
        var degrees = Math.Atan2(b, aPrime) * 180 / Math.PI;
        return degrees < 0 ? degrees + 360 : degrees;
    }

    private static double Pow7(double value) { var cube = value * value * value; return cube * cube * value; }

    private static JlImage Difference(JlImage current, JlImage reference, bool image)
    {
        if (image) return current.SubImage(reference, 1d, 0d);
        using var pixel = reference.GetGrayval(0, 0);
        return current.ScaleImage(1d, -pixel.D);
    }
}

public sealed class ContrastNormalizeNode : IVisionNodeExecutor
{
    public string Type => "image.contrastNormalize";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var tail = node.GetDouble("tailPercent", 0); var low = node.GetDouble("outputMin", 0); var high = node.GetDouble("outputMax", 255);
        if (!double.IsFinite(tail) || tail is < 0 or >= 50 || !double.IsFinite(low) || !double.IsFinite(high) || low < 0 || high > 255 || low > high || low != Math.Truncate(low) || high != Math.Truncate(high))
            throw new InvalidOperationException("Tail percent must satisfy 0 <= tailPercent < 50 and output bounds must be ordered integers within 0..255.");
        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "passthrough"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("passthrough" or "fail"))
            throw new InvalidOperationException("image.contrastNormalize emptyPolicy must be passthrough or fail.");
        var source = context.RequireImage("image");
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, source.Mat);
        var started = Stopwatch.StartNew();
        var reportQualityDelta = node.GetBool("reportQualityDelta", false);
        var qualityBefore = reportQualityDelta
            ? PreprocessP1Diagnostics.MeasureQuality(source.Mat, null, cancellationToken)
            : (PreprocessP1Diagnostics.QualitySnapshot?)null;
        using var gray = ColorChannels.Gray(source); using var domain = gray.GetDomain();
        gray.MinMaxGray(domain, tail, out double min, out double max, out double _);
        var rangeCollapsed = max <= min;
        if (rangeCollapsed && emptyPolicy == "fail")
            throw new InvalidOperationException("image.contrastNormalize found a uniform image (zero contrast) and emptyPolicy=fail.");
        var scaleUsed = rangeCollapsed ? 0d : (high - low) / (max - min);
        var offsetUsed = rangeCollapsed ? low : low - min * scaleUsed;
        using var real = gray.ConvertImageType("real");
        using var stretched = rangeCollapsed ? real.CopyImage() : real.ScaleImage(scaleUsed, offsetUsed);
        using var lo = real.ScaleImage(0d, low); using var hi = real.ScaleImage(0d, high);
        using var lower = rangeCollapsed ? (low == high ? lo.CopyImage() : stretched.CopyImage()) : stretched.MaxImage(lo);
        using var clamped = rangeCollapsed ? (low == high ? hi.CopyImage() : lower.CopyImage()) : lower.MinImage(hi);
        using var output = clamped.ConvertImageType("byte"); cancellationToken.ThrowIfCancellationRequested();
        using var outputMat = JLVisionImages.ToMat(output);
        var saturation = PreprocessP1Diagnostics.ByteSaturation(outputMat, 255);
        var qualityFields = qualityBefore is { } before
            ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                PreprocessP1Diagnostics.MeasureQuality(outputMat, null, cancellationToken), "full image")
            : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
        var diag = PreprocessP1Diagnostics.Diagnostics(Type, "contrastNormalize",
            [
                .. PreprocessP1Diagnostics.DepthFields(source.Mat, outputMat, null, 1d),
                .. qualityFields,
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("inputMin", min), ("inputMax", max), ("rangeCollapsed", rangeCollapsed),
                ("tailPercent", tail), ("outputMin", low), ("outputMax", high), ("emptyPolicy", emptyPolicy),
                ("scaleUsed", scaleUsed), ("offsetUsed", offsetUsed),
                ("zeroContrastStrategy", rangeCollapsed ? (low == high ? "constant-outputMin" : "passthrough") : "linear-stretch"),
                ("saturatedLowPixels", saturation.Low), ("saturatedHighPixels", saturation.High), ("saturatedRatio", saturation.Ratio)
            ]);
        var result = DefectNodeHelpers.ImageResult(output, new() { ["inputMin"] = min, ["inputMax"] = max, ["rangeCollapsed"] = max <= min, ["tailPercent"] = tail, ["emptyPolicy"] = emptyPolicy, ["diagnostics"] = diag });
        var outputs = new Dictionary<string, VisionValue>(result.Outputs)
        {
            ["inputMin"] = VisionValue.Double(min),
            ["inputMax"] = VisionValue.Double(max),
            ["scaleUsed"] = VisionValue.Double(scaleUsed),
            ["offsetUsed"] = VisionValue.Double(offsetUsed),
            ["saturatedPixelCount"] = VisionValue.Integer(saturation.Low + saturation.High),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var owned = outputs["image"].Require<VisionImage>("image");
        var meanIntensity = JLVisionOperators.Mean(owned.Mat);
        outputs["meanIntensity"] = VisionValue.Double(meanIntensity);
        var summary = new Dictionary<string, object?>(result.Summary) { ["meanIntensity"] = meanIntensity };
        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }
}

public sealed class IlluminationNormalizeNode : IVisionNodeExecutor
{
    public string Type => "image.illuminationNormalize";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var window = ColorChannels.Window(node, 51); var target = node.GetDouble("targetMean", 128); var minimum = node.GetDouble("minBackground", 1);
        if (!double.IsFinite(target) || target is < 0 or > 255 || !double.IsFinite(minimum) || minimum is <= 0 or > 255)
            throw new InvalidOperationException("Target gray must be 0..255 and minimum background must be positive and <=255.");
        var source = context.RequireImage("image");
        if (source.Mat.Empty()) throw new InvalidOperationException("image.illuminationNormalize requires a non-empty image.");
        if (source.Mat.Width < 1 || source.Mat.Height < 1)
            throw new InvalidOperationException("image.illuminationNormalize image dimensions must be positive.");
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, source.Mat);
        var windowPolicy = node.GetString("windowPolicy", "clamp").Trim().ToLowerInvariant();
        if (windowPolicy is not ("clamp" or "error"))
            throw new InvalidOperationException("image.illuminationNormalize windowPolicy must be clamp or error.");
        var borderName = node.GetString("borderMode", "reflect").Trim().ToLowerInvariant();
        var border = borderName switch
        {
            "reflect" => BorderTypes.Reflect,
            "replicate" => BorderTypes.Replicate,
            "constant" => BorderTypes.Constant,
            _ => throw new InvalidOperationException("image.illuminationNormalize borderMode must be reflect, replicate or constant.")
        };
        var requestedWindow = window;
        if (window > source.Mat.Width || window > source.Mat.Height)
        {
            if (windowPolicy == "error")
                throw new InvalidOperationException($"image.illuminationNormalize windowSize={window} exceeds image {source.Mat.Width}x{source.Mat.Height}; reduce it or select clamp.");
            window = Math.Min(requestedWindow, Math.Min(source.Mat.Width, source.Mat.Height) | 1);
            if (window > Math.Min(source.Mat.Width, source.Mat.Height)) window -= 2;
            window = Math.Max(1, window);
        }
        using var grayNative = ColorChannels.Gray(source);
        var started = Stopwatch.StartNew();
        var reportQualityDelta = node.GetBool("reportQualityDelta", false);
        var qualityBefore = reportQualityDelta
            ? PreprocessP1Diagnostics.MeasureQuality(source.Mat, null, cancellationToken)
            : (PreprocessP1Diagnostics.QualitySnapshot?)null;
        using var gray = JLVisionImages.ToMat(grayNative);
        using var gray32 = new Mat(); gray.ConvertTo(gray32, MatType.CV_32F);
        using var mean = new Mat();
        Cv2.BoxFilter(gray32, mean, MatType.CV_32F, new Size(window, window), new Point(-1, -1), normalize: true, borderType: border);
        using var floor = new Mat(); Cv2.Max(mean, Scalar.All(minimum), floor);
        using var floorHits = new Mat(); Cv2.Compare(mean, Scalar.All(minimum), floorHits, CmpTypes.LE);
        var floorHitCount = Cv2.CountNonZero(floorHits);
        using var normalized = new Mat(); Cv2.Divide(gray32, floor, normalized, target, 0);
        using var output = new Mat(); normalized.ConvertTo(output, MatType.CV_8U);
        cancellationToken.ThrowIfCancellationRequested();
        using var outputNative = JLVisionImages.FromMat(output);
        var result = DefectNodeHelpers.ImageResult(outputNative, new() { ["windowSize"] = window, ["requestedWindowSize"] = requestedWindow, ["targetMean"] = target, ["minBackground"] = minimum, ["borderMode"] = borderName, ["windowPolicy"] = windowPolicy });
        var outputs = new Dictionary<string, VisionValue>(result.Outputs);
        var summary = new Dictionary<string, object?>(result.Summary);
        var owned = outputs["image"].Require<VisionImage>("image");
        var saturation = PreprocessP1Diagnostics.ByteSaturation(owned.Mat, 255);
        var qualityFields = qualityBefore is { } before
            ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                PreprocessP1Diagnostics.MeasureQuality(owned.Mat, null, cancellationToken), "full image")
            : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
        DefectNodeHelpers.AttachByteStats(outputs, summary, owned.Mat, Type,
            [
                ("schemaVersion", PreprocessP1Diagnostics.SchemaVersion),
                ("algorithm", "illuminationNormalize"),
                .. PreprocessP1Diagnostics.DepthFields(source.Mat, owned.Mat, null, 1d),
                .. qualityFields,
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("windowSize", window), ("requestedWindowSize", requestedWindow), ("targetMean", target),
                ("minBackground", minimum), ("borderMode", borderName), ("windowPolicy", windowPolicy),
                ("floorHitCount", floorHitCount), ("floorHitRatio", floorHitCount / (double)gray.Total()),
                ("clippedLowPixels", saturation.Low), ("clippedHighPixels", saturation.High), ("clippedRatio", saturation.Ratio),
                ("targetMeanZeroSemantics", target == 0 ? "all output pixels are zero" : "division target")
            ]);
        if (!outputs.ContainsKey("diagnostics"))
            throw new InvalidOperationException("image.illuminationNormalize diagnostics missing.");
        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }
}

public sealed class ImageSharpenNode : IVisionNodeExecutor
{
    public string Type => "image.sharpen";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var window = ColorChannels.Window(node, 5); var amount = node.GetDouble("amount", 1);
        if (!double.IsFinite(amount) || amount is < 0 or > 10) throw new InvalidOperationException("Sharpen amount must be finite in 0..10.");
        var maxOvershoot = node.GetDouble("maxOvershoot", 0);
        if (!double.IsFinite(maxOvershoot) || maxOvershoot < 0 || maxOvershoot > 255)
            throw new InvalidOperationException("Sharpen maxOvershoot must be finite in 0..255 (0 disables the cap).");
        var source = context.RequireImage("image");
        if (source.Mat.Empty()) throw new InvalidOperationException("image.sharpen requires a non-empty image.");
        if (source.Mat.Width < 1 || source.Mat.Height < 1)
            throw new InvalidOperationException("image.sharpen image dimensions must be positive.");
        PreprocessP1Diagnostics.RequirePixelBudget(node, Type, source.Mat);
        var started = Stopwatch.StartNew();
        var reportQualityDelta = node.GetBool("reportQualityDelta", false);
        var qualityBefore = reportQualityDelta
            ? PreprocessP1Diagnostics.MeasureQuality(source.Mat, null, cancellationToken)
            : (PreprocessP1Diagnostics.QualitySnapshot?)null;
        using var grayNative = ColorChannels.Gray(source);
        using var gray = JLVisionImages.ToMat(grayNative);
        using var gray32 = new Mat(); gray.ConvertTo(gray32, MatType.CV_32F);
        using var mean = new Mat();
        Cv2.BoxFilter(gray32, mean, MatType.CV_32F, new Size(window, window), new Point(-1, -1), normalize: true, borderType: BorderTypes.Reflect);
        using var detail = new Mat(); Cv2.Subtract(gray32, mean, detail);
        using var absDetail = new Mat(); Cv2.Absdiff(detail, Scalar.All(0), absDetail);
        Cv2.MinMaxLoc(absDetail, out double _, out var maxDetail);
        var meanDetail = Cv2.Mean(absDetail).Val0;
        var amountUsed = maxOvershoot > 0 && maxDetail > 1e-12 ? Math.Min(amount, maxOvershoot / maxDetail) : amount;
        using var weighted = new Mat(); detail.ConvertTo(weighted, MatType.CV_32F, amountUsed, 0);
        using var sharpened = new Mat(); Cv2.Add(gray32, weighted, sharpened);
        using var output = new Mat(); sharpened.ConvertTo(output, MatType.CV_8U);
        cancellationToken.ThrowIfCancellationRequested();
        using var outputNative = JLVisionImages.FromMat(output);
        var result = DefectNodeHelpers.ImageResult(outputNative, new() { ["windowSize"] = window, ["amount"] = amount, ["amountUsed"] = amountUsed, ["maxOvershoot"] = maxOvershoot });
        var outputs = new Dictionary<string, VisionValue>(result.Outputs);
        var summary = new Dictionary<string, object?>(result.Summary);
        var owned = outputs["image"].Require<VisionImage>("image");
        var saturation = PreprocessP1Diagnostics.ByteSaturation(owned.Mat, 255);
        var colorConverted = source.Mat.Channels() != 1;
        var qualityFields = qualityBefore is { } before
            ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                PreprocessP1Diagnostics.MeasureQuality(owned.Mat, null, cancellationToken), "full image")
            : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
        DefectNodeHelpers.AttachByteStats(outputs, summary, owned.Mat, Type,
            [
                ("schemaVersion", PreprocessP1Diagnostics.SchemaVersion),
                ("algorithm", "sharpen"),
                .. PreprocessP1Diagnostics.DepthFields(source.Mat, owned.Mat, null, 1d),
                .. qualityFields,
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("windowSize", window), ("amount", amount), ("amountUsed", amountUsed), ("maxOvershoot", maxOvershoot),
                ("maxDetail", maxDetail), ("meanDetail", meanDetail),
                ("clippedLowPixels", saturation.Low), ("clippedHighPixels", saturation.High), ("clippedRatio", saturation.Ratio),
                ("colorConverted", colorConverted),
                ("noiseAmplificationWarning", amountUsed > 1 || saturation.Ratio > .01)
            ]);
        outputs["colorConverted"] = VisionValue.Boolean(colorConverted);
        outputs["clippedPixelCount"] = VisionValue.Integer(saturation.Low + saturation.High);
        summary["colorConverted"] = colorConverted;
        if (!outputs.ContainsKey("diagnostics"))
            throw new InvalidOperationException("image.sharpen diagnostics missing.");
        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }
}
