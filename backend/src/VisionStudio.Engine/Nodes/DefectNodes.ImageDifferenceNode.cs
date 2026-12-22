using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ImageDifferenceNode : IVisionNodeExecutor
{
    public string Type => "image.difference";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.Require<VisionImage>("image"); var reference = context.Require<VisionImage>("reference");
        DefectNodeHelpers.SameSize(source, reference);
        var scale = node.GetDouble("scale", 1);
        if (!double.IsFinite(scale) || scale <= 0 || scale > 1000) throw new InvalidOperationException("Difference scale must be finite, greater than zero, and at most 1000.");
        var threshold = node.GetDouble("threshold", 0);
        if (!double.IsFinite(threshold) || threshold < 0) throw new InvalidOperationException("Difference threshold must be finite and non-negative.");
        using var image = DefectNodeHelpers.Gray(source, true); using var baseline = DefectNodeHelpers.Gray(reference, true);

        // 多参考图：reference2/3/4 取平均，抑制单张参考的噪声与偶然缺陷。
        var extraRefs = new List<JlImage>();
        try
        {
            foreach (var port in new[] { "reference2", "reference3", "reference4" })
            {
                if (!context.TryGetValue(port, out var val)) continue;
                var extra = val.Require<VisionImage>(port);
                DefectNodeHelpers.SameSize(source, extra);
                extraRefs.Add(DefectNodeHelpers.Gray(extra, true));
            }
            JlImage aggregate = baseline;
            if (extraRefs.Count > 0)
            {
                using var acc = new Mat(source.Height, source.Width, MatType.CV_32FC1, Scalar.All(0));
                using (var baseMat = JLVisionImages.ToMat(baseline))
                {
                    DefectNodeAlgorithms.AccumulateFloat32(acc, baseMat);
                }
                foreach (var r in extraRefs)
                {
                    using var rm = JLVisionImages.ToMat(r);
                    DefectNodeAlgorithms.AccumulateFloat32(acc, rm);
                }
                DefectNodeAlgorithms.ScaleInPlace(acc, 1.0 / (extraRefs.Count + 1));
                aggregate = JLVisionImages.FromMat(acc);
            }

            // 亮度对齐：均值/标准差匹配，抑制整体曝光漂移误判。
            var brightnessAlign = node.GetBool("brightnessAlign", false);
            if (brightnessAlign)
            {
                using var refMat = JLVisionImages.ToMat(aggregate);
                using var srcMat = JLVisionImages.ToMat(image);
                using var aligned = DefectNodeAlgorithms.AlignBrightness(srcMat, refMat);
                aggregate = JLVisionImages.FromMat(aligned);
            }

            var registrationTolerance = node.GetInt("registrationTolerance", 0);
            if (registrationTolerance is < 0 or > 25) throw new InvalidOperationException("registrationTolerance must be between 0 and 25 pixels.");
            var maxRegistrationError = node.GetDouble("maxRegistrationError", 0);
            if (!double.IsFinite(maxRegistrationError) || maxRegistrationError < 0 || maxRegistrationError > 65535)
                throw new InvalidOperationException("maxRegistrationError must be finite and between 0 and 65535.");
            if (maxRegistrationError > 0 && registrationTolerance == 0)
                throw new InvalidOperationException("maxRegistrationError requires registrationTolerance greater than zero.");
            // 位移容差：轻微位移不判为缺陷。
            var displacementTolerance = node.GetDouble("displacementTolerancePx", 0);
            if (!double.IsFinite(displacementTolerance) || displacementTolerance < 0 || displacementTolerance > 10)
                throw new InvalidOperationException("displacementTolerancePx must be within 0..10.");

            VisionImage? alignedReference = null;
            var shiftX = 0d; var shiftY = 0d; double? registrationError = null;
            if (registrationTolerance > 0)
            {
                var sourceValues = ReferenceCompareNode.GrayValues(image); var referenceValues = ReferenceCompareNode.GrayValues(aggregate);
                var shift = ReferenceAlignment.SearchShift(sourceValues, referenceValues, source.Width, source.Height, registrationTolerance, cancellationToken: cancellationToken);
                shiftX = shift.ShiftX; shiftY = shift.ShiftY; registrationError = shift.MeanAbsoluteDifference;
                if (maxRegistrationError > 0 && registrationError > maxRegistrationError)
                    throw new InvalidOperationException($"Image difference alignment error {registrationError:F3} exceeds maxRegistrationError {maxRegistrationError:F3}.");
                // 位移在容差内：视为无位移，避免轻微偏移被误判为缺陷。
                if (displacementTolerance > 0 && Math.Abs(shiftX) <= displacementTolerance && Math.Abs(shiftY) <= displacementTolerance)
                {
                    shiftX = 0; shiftY = 0;
                }
                else
                {
                    var alignedValues = ReferenceAlignment.WarpTranslate(referenceValues, sourceValues, source.Width, source.Height, shiftX, shiftY, cancellationToken);
                    using var alignedMat = new Mat(source.Height, source.Width, MatType.CV_32FC1);
                    alignedMat.SetArray(alignedValues);
                    alignedReference = VisionImage.Own(alignedMat.Clone());
                }
            }
            using var alignedReferenceOwner = alignedReference;
            using var alignedBaseline = alignedReference is null ? null : DefectNodeHelpers.Gray(alignedReference, true);
            var comparisonBaseline = alignedBaseline ?? aggregate;
            var offset = node.GetDouble("offset", 0);
            if (!double.IsFinite(offset) || offset < -255 || offset > 255) throw new InvalidOperationException("Difference offset must be finite and in -255..255.");
            var outputType = node.GetString("outputType", "real").Trim().ToLowerInvariant();
            if (outputType is not ("real" or "byte")) throw new InvalidOperationException("outputType must be real or byte.");
            var mode = node.GetString("mode", node.GetString("diffMode", "absolute")).Trim().ToLowerInvariant();
            using var rawDifference = mode switch
            {
                "absolute" => image.AbsDiffImage(comparisonBaseline, 1d),
                "signed" => image.SubImage(comparisonBaseline, 1d, 0d),
                "normalized" => Normalized(image, comparisonBaseline),
                _ => throw new InvalidOperationException("Difference mode must be absolute, signed, or normalized.")
            };
            using var scaledDifference = rawDifference.ScaleImage(scale, offset);
            using var rawDomain = scaledDifference.GetDomain();
            var rawStats = DefectNodeHelpers.Statistics(scaledDifference, rawDomain);
            var valueDomain = node.GetString("valueDomain", "output") ?? "output";
            if (valueDomain is not ("raw" or "output")) throw new InvalidOperationException("valueDomain must be raw or output.");
            using var difference = scaledDifference.ConvertImageType(outputType);
            using var domain = difference.GetDomain(); var stats = valueDomain == "raw" ? rawStats : DefectNodeHelpers.Statistics(difference, domain);
            cancellationToken.ThrowIfCancellationRequested();

            // Mask：只在有效区做阈值统计。
            VisionImage? maskImage = context.TryGetValue("mask", out var maskVal) && maskVal.Value is VisionImage mi ? mi : null;

            // 形态学后处理
            var morphOpen = node.GetInt("morphologyOpen", 0);
            var morphClose = node.GetInt("morphologyClose", 0);
            if (morphOpen is < 0 or > 15 || morphClose is < 0 or > 15)
                throw new InvalidOperationException("morphologyOpen/morphologyClose must be within 0..15.");

            var outputs = new Dictionary<string, VisionValue>();
            var summary = new Dictionary<string, object?>
            {
                ["mode"] = mode, ["scale"] = scale, ["meanDifference"] = stats.Mean, ["stdDevDifference"] = stats.Deviation,
                ["minDifference"] = stats.Min, ["maxDifference"] = stats.Max, ["outputType"] = outputType, ["offset"] = offset,
                ["valueDomain"] = valueDomain, ["rawMean"] = rawStats.Mean, ["rawStdDev"] = rawStats.Deviation,
                ["rawMin"] = rawStats.Min, ["rawMax"] = rawStats.Max,
                ["registrationTolerance"] = registrationTolerance, ["shiftX"] = shiftX, ["shiftY"] = shiftY,
                ["registrationError"] = registrationError, ["maxRegistrationError"] = maxRegistrationError,
                ["brightnessAlign"] = brightnessAlign, ["extraReferenceCount"] = extraRefs.Count,
                ["displacementTolerancePx"] = displacementTolerance
            };
            double? aboveFraction = null;
            VisionRegion? changedRegion = null;
            long changedPixels = 0;
            if (threshold > 0)
            {
                using var diffMat = JLVisionImages.ToMat(valueDomain == "raw" ? scaledDifference : difference);
                using var floatDifference = new Mat();
                diffMat.ConvertTo(floatDifference, MatType.CV_32FC1);
                floatDifference.GetArray(out float[] pixels);
                var above = pixels.Count(v => Math.Abs(v) >= threshold);
                aboveFraction = pixels.Length == 0 ? 0 : (double)above / pixels.Length;
                summary["threshold"] = threshold; summary["aboveThresholdFraction"] = aboveFraction;
                var mask = pixels.Select(v => Math.Abs(v) >= threshold ? (byte)255 : (byte)0).ToArray();
                // 形态学后处理
                using var maskMat = new Mat(source.Height, source.Width, MatType.CV_8UC1);
                maskMat.SetArray(mask);
                if (morphOpen >= 3)
                    DefectNodeAlgorithms.MorphologyRect(maskMat, MorphTypes.Open, morphOpen);
                if (morphClose >= 3)
                    DefectNodeAlgorithms.MorphologyRect(maskMat, MorphTypes.Close, morphClose);
                // 应用 mask：清零 mask 外的差异
                if (maskImage is not null)
                {
                    using var maskGray = RecognitionImageHelpers.ToGray8(maskImage.Mat);
                    DefectNodeAlgorithms.BitwiseAndInPlace(maskMat, maskGray);
                }
                maskMat.GetArray(out byte[] processed);
                changedPixels = processed.Count(v => v > 0);
                changedRegion = ImageDifferenceMetrics.RegionFromMask(processed, source.Width, source.Height);
                summary["changedPixelCount"] = changedPixels;
                summary["changedComponents"] = changedRegion.Components.Count;
                summary["differenceArea"] = changedPixels;
                summary["differenceIntensity"] = Math.Round(rawStats.Max, 4);
            }
            double unalignedSimilarity;
            double similarity;
            using (var currentGray = RecognitionImageHelpers.ToGray8(source.Mat))
            using (var referenceGray = RecognitionImageHelpers.ToGray8(reference.Mat))
            {
                currentGray.GetArray(out byte[] currentBytes);
                referenceGray.GetArray(out byte[] referenceBytes);
                unalignedSimilarity = ImageDifferenceMetrics.GlobalSsim(currentBytes, referenceBytes);
                if (alignedReference is not null)
                {
                    using var alignedGray = RecognitionImageHelpers.ToGray8(alignedReference.Mat);
                    alignedGray.GetArray(out byte[] alignedBytes);
                    similarity = ImageDifferenceMetrics.GlobalSsim(currentBytes, alignedBytes);
                }
                else similarity = unalignedSimilarity;
            }
            var similaritySource = alignedReference is null ? "input-reference" : "aligned-reference";
            summary["similarity"] = similarity;
            summary["unalignedSimilarity"] = unalignedSimilarity;
            summary["similaritySource"] = similaritySource;
            var result = DefectNodeHelpers.ImageResult(difference, summary);
            foreach (var (key, value) in new Dictionary<string, VisionValue>
            {
                ["mean"] = VisionValue.Double(stats.Mean), ["stdDev"] = VisionValue.Double(stats.Deviation),
                ["min"] = VisionValue.Double(stats.Min), ["max"] = VisionValue.Double(stats.Max),
                ["rawMean"] = VisionValue.Double(rawStats.Mean), ["rawStdDev"] = VisionValue.Double(rawStats.Deviation),
                ["rawMin"] = VisionValue.Double(rawStats.Min), ["rawMax"] = VisionValue.Double(rawStats.Max),
                ["differenceIntensity"] = VisionValue.Double(Math.Round(rawStats.Max, 4))
            }) outputs[key] = value;
            if (aboveFraction is not null) outputs["aboveThresholdFraction"] = VisionValue.Double(aboveFraction.Value);
            outputs["similarity"] = VisionValue.Double(similarity);
            outputs["unalignedSimilarity"] = VisionValue.Double(unalignedSimilarity);
            outputs["registrationError"] = VisionValue.Double(registrationError ?? 0);
            outputs["shiftX"] = VisionValue.Double(shiftX);
            outputs["shiftY"] = VisionValue.Double(shiftY);
            if (changedRegion is not null)
            {
                outputs["region"] = VisionValue.Region(changedRegion);
                outputs["changedPixelCount"] = VisionValue.Integer(changedPixels);
                outputs["differenceArea"] = VisionValue.Integer(changedPixels);
            }
            var diag = NodeCompletionGuards.BuildDiagnostics(Type, NodeCompletionGuards.DiagnosticsLevel(node), 0, 1, ("outputType", outputType), ("offset", offset), ("legacyClipIgnored", node.Parameters?.ContainsKey("clip") == true), ("mode", mode), ("scale", scale), ("threshold", threshold),
                ("valueDomain", valueDomain), ("rawMean", rawStats.Mean), ("rawStdDev", rawStats.Deviation), ("rawMin", rawStats.Min), ("rawMax", rawStats.Max),
                ("registrationTolerance", registrationTolerance), ("shiftX", shiftX), ("shiftY", shiftY), ("registrationError", registrationError),
                ("brightnessAlign", brightnessAlign), ("extraReferenceCount", extraRefs.Count), ("displacementTolerancePx", displacementTolerance),
                ("morphologyOpen", morphOpen), ("morphologyClose", morphClose), ("maskApplied", maskImage is not null),
                ("differenceArea", changedPixels), ("differenceIntensity", rawStats.Max),
                ("mean", stats.Mean), ("stdDev", stats.Deviation), ("min", stats.Min), ("max", stats.Max),
                ("similarity", similarity), ("unalignedSimilarity", unalignedSimilarity), ("similaritySource", similaritySource), ("aboveThresholdFraction", aboveFraction), ("changedPixelCount", changedPixels),
                ("width", source.Width), ("height", source.Height));
            outputs["diagnostics"] = VisionValue.String(diag);
            summary["diagnostics"] = diag;
            var merged = new Dictionary<string, VisionValue>(result.Outputs);
            foreach (var pair in outputs) merged[pair.Key] = pair.Value;
            return ValueTask.FromResult(result with { Outputs = merged, Summary = summary });
        }
        finally
        {
            foreach (var r in extraRefs) r.Dispose();
        }
    }

    private static JlImage Normalized(JlImage image, JlImage baseline)
    {
        using var diff = image.SubImage(baseline, 1d, 0d);
        using var sum = image.AddImage(baseline, 1d, 1e-6);
        return diff.DivImage(sum, 1d, 0d);
    }
}
