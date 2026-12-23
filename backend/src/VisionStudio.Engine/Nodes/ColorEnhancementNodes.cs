using System.Diagnostics;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ColorDifferenceNode : IVisionNodeExecutor
{
    public string Type => "measure.colorDifference";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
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
                    ColorEnhancementNodeAlgorithms.WarpPerspective(image.Mat, warped, homography, source.Width, source.Height);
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
