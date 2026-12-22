using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class DepthScaleNode : IVisionNodeExecutor
{
    public string Type => "image.depthScale";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedDepths: [MatType.CV_8U, MatType.CV_16U, MatType.CV_32F], AllowRoi: false, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;
        var sourceBits = sourceMat.Depth() switch
        {
            MatType.CV_8U => 8,
            MatType.CV_16U => 16,
            MatType.CV_32F => 32,
            _ => throw new InvalidOperationException($"image.depthScale supports 8U, 16U and 32F images; received depth {sourceMat.Depth()}.")
        };

        var inputBits = node.GetInt("inputBits", 0);
        if (inputBits == 0) inputBits = sourceBits;
        if (sourceBits == 32)
        {
            if (inputBits != 32)
                throw new InvalidOperationException("image.depthScale inputBits must be 0 or 32 for 32-bit float input.");
        }
        else
        {
            if (inputBits is < 8 or > 16)
                throw new InvalidOperationException("image.depthScale inputBits must be 0 or within 8..16.");
            if (inputBits > 8 && sourceBits != 16)
                throw new InvalidOperationException($"image.depthScale inputBits={inputBits} requires a 16-bit container; the image is {sourceBits}-bit.");
        }

        var alignment = node.GetString("alignment", "low").Trim().ToLowerInvariant();
        if (alignment is not ("low" or "high"))
            throw new InvalidOperationException("image.depthScale alignment must be low or high.");
        if (alignment == "high" && sourceBits != 16)
            throw new InvalidOperationException("image.depthScale alignment=high requires a 16-bit container.");
        var rightShift = alignment == "high" ? sourceBits - inputBits : 0;
        var effectiveInputMax = sourceBits == 32 ? 1.0 : ((1 << inputBits) - 1) << rightShift;

        var outputBitsStr = node.GetString("outputBits", "8").Trim().ToLowerInvariant();
        var targetBits = outputBitsStr switch
        {
            "8" => 8,
            "16" => 16,
            "32f" or "32" => 32,
            _ => throw new InvalidOperationException($"image.depthScale outputBits '{outputBitsStr}' is not supported (8 | 16 | 32f).")
        };

        var inputUnit = node.GetString("inputUnit", "raw").Trim().ToLowerInvariant();
        if (inputUnit is not ("raw" or "mm" or "m"))
            throw new InvalidOperationException("image.depthScale inputUnit must be raw, mm or m.");
        var outputUnitRaw = node.GetString("outputUnit", "auto").Trim().ToLowerInvariant();
        if (outputUnitRaw is not ("auto" or "raw" or "mm" or "m"))
            throw new InvalidOperationException("image.depthScale outputUnit must be auto, raw, mm or m.");
        var resolvedOutputUnit = outputUnitRaw == "auto" ? inputUnit : outputUnitRaw;
        var depthScaleToMm = node.GetDouble("depthScaleToMm", 1.0);
        if (!double.IsFinite(depthScaleToMm) || depthScaleToMm <= 0)
            throw new InvalidOperationException("image.depthScale depthScaleToMm must be finite and > 0.");

        var invalidDepthValue = node.GetDouble("invalidDepthValue", 0);
        if (!double.IsFinite(invalidDepthValue))
            throw new InvalidOperationException("image.depthScale invalidDepthValue must be finite.");
        var ignoreInvalidDepth = node.GetBool("ignoreInvalidDepth", false);

        var minDepthClip = node.GetDouble("minDepthClip", 0);
        var maxDepthClip = node.GetDouble("maxDepthClip", 0);
        if (!double.IsFinite(minDepthClip) || !double.IsFinite(maxDepthClip))
            throw new InvalidOperationException("image.depthScale minDepthClip/maxDepthClip must be finite.");
        var depthClipMode = node.GetString("depthClipMode", "clamp").Trim().ToLowerInvariant();
        if (depthClipMode is not ("clamp" or "invalidate"))
            throw new InvalidOperationException("image.depthScale depthClipMode must be clamp or invalidate.");
        var minConfidence = node.GetDouble("minConfidence", 0);
        if (!double.IsFinite(minConfidence) || minConfidence < 0)
            throw new InvalidOperationException("image.depthScale minConfidence must be finite and >= 0.");

        float[]? confidenceVals = null;
        if (context.TryGetValue("confidence", out var confVal))
        {
            var confMat = confVal.Require<VisionImage>("confidence").Mat;
            if (confMat.Empty() || confMat.Size() != sourceMat.Size() || confMat.Channels() != 1)
                throw new InvalidOperationException(
                    $"image.depthScale confidence must be a non-empty single-channel image matching {sourceMat.Width}x{sourceMat.Height}.");
            using var conf32 = confMat.Depth() == MatType.CV_32F ? null : new Mat();
            if (conf32 is not null) confMat.ConvertTo(conf32, MatType.CV_32F);
            var cSrc = conf32 ?? confMat;
            using var cCont = cSrc.IsContinuous() ? null : cSrc.Clone();
            (cCont ?? cSrc).GetArray(out confidenceVals);
        }

        var scale = node.GetDouble("scale", 0);
        var offset = node.GetDouble("offset", 0);
        if (!double.IsFinite(offset)) throw new InvalidOperationException("image.depthScale offset must be finite.");
        if (!double.IsFinite(scale) || scale < 0) throw new InvalidOperationException("image.depthScale scale must be finite and >= 0 (0=auto).");
        var overflowPolicy = ResultFileWriter.Choice(node, "overflowPolicy", "fail", "fail", "saturate");

        var unitScale = ComputeUnitConversionFactor(inputUnit, resolvedOutputUnit, depthScaleToMm);
        var autoScale = (inputUnit != resolvedOutputUnit || inputUnit != "raw")
            ? unitScale
            : (sourceBits == 32 || targetBits == 32)
                ? 1.0
                : ((1 << targetBits) - 1.0) / ((1 << inputBits) - 1.0);
        if (scale <= 0) scale = autoScale;

        var targetMax = targetBits == 32 ? double.PositiveInfinity : (1 << targetBits) - 1;
        var containerScale = scale / (1 << rightShift);
        var channels = sourceMat.Channels();
        var sampleCount = (long)sourceMat.Width * sourceMat.Height;

        using var src32 = sourceMat.Depth() == MatType.CV_32F ? null : new Mat();
        if (src32 is not null) sourceMat.ConvertTo(src32, MatType.CV_32F);
        var fSrc = src32 ?? sourceMat;
        using var fCont = fSrc.IsContinuous() ? null : fSrc.Clone();
        var flatSrc = fCont ?? fSrc;
        using var flatView = channels == 1 ? null : flatSrc.Reshape(1);
        (flatView ?? flatSrc).GetArray(out float[] rawValues);

        var outFloat = new float[rawValues.Length];
        var validDepthSamples = new List<double>((int)Math.Min(sampleCount, int.MaxValue));
        long overflowPixels = 0;
        double maxClipAmount = 0;
        long validDepthPixels = 0;
        var hasClipRange = maxDepthClip > minDepthClip;

        for (var p = 0; p < sampleCount; p++)
        {
            if ((p & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var lowConf = confidenceVals is not null && minConfidence > 0 && confidenceVals[p] < minConfidence;
            var pixelClipped = false;
            var pixelValid = !lowConf;

            for (var ch = 0; ch < channels; ch++)
            {
                var idx = p * channels + ch;
                var raw = rawValues[idx] / (double)(1 << rightShift);
                var isInvalid = !double.IsFinite(raw) || (ignoreInvalidDepth && Math.Abs(raw - invalidDepthValue) <= 1e-12);
                if (lowConf || isInvalid)
                {
                    pixelValid = false;
                    outFloat[idx] = targetBits == 32 && !double.IsFinite(raw) && !ignoreInvalidDepth ? float.NaN : (float)invalidDepthValue;
                    continue;
                }

                var mapped = raw * scale + offset;
                if (hasClipRange)
                {
                    if (mapped < minDepthClip || mapped > maxDepthClip)
                    {
                        if (depthClipMode == "invalidate")
                        {
                            pixelValid = false;
                            outFloat[idx] = (float)invalidDepthValue;
                            continue;
                        }
                        mapped = Math.Clamp(mapped, minDepthClip, maxDepthClip);
                    }
                }

                if (targetBits != 32)
                {
                    var clip = Math.Max(0d, Math.Max(-mapped, mapped - targetMax));
                    if (clip > 0)
                    {
                        pixelClipped = true;
                        maxClipAmount = Math.Max(maxClipAmount, clip);
                    }
                }
                outFloat[idx] = (float)mapped;
                if (ch == 0 && pixelValid) validDepthSamples.Add(mapped);
            }

            if (pixelValid) validDepthPixels++;
            if (pixelClipped) overflowPixels++;
        }

        var overflowRatio = sampleCount == 0 ? 0 : (double)overflowPixels / sampleCount;
        if (overflowPolicy == "fail" && overflowPixels > 0)
            throw new InvalidOperationException(
                $"image.depthScale would clip {overflowPixels} pixels (ratio {overflowRatio:P2}, max clip {maxClipAmount:0.####}, {inputBits}->{targetBits} bits); set overflowPolicy=saturate to acknowledge the loss.");

        var validDepthRatio = sampleCount == 0 ? 0d : (double)validDepthPixels / sampleCount;
        double minDepth = 0, maxDepth = 0, medianDepth = 0;
        if (validDepthSamples.Count > 0)
        {
            validDepthSamples.Sort();
            minDepth = validDepthSamples[0];
            maxDepth = validDepthSamples[^1];
            var mid = validDepthSamples.Count / 2;
            medianDepth = validDepthSamples.Count % 2 == 1
                ? validDepthSamples[mid]
                : 0.5 * (validDepthSamples[mid - 1] + validDepthSamples[mid]);
        }

        Mat? output = null;
        try
        {
            using var out32Mat = new Mat(sourceMat.Rows, sourceMat.Cols, MatType.CV_32FC(channels));
            using var outFlat = channels == 1 ? null : out32Mat.Reshape(1);
            (outFlat ?? out32Mat).SetArray(outFloat);
            if (targetBits == 32)
            {
                output = out32Mat.Clone();
            }
            else
            {
                output = new Mat();
                out32Mat.ConvertTo(output, targetBits == 8 ? MatType.CV_8U : MatType.CV_16U);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var image = VisionImage.Own(output);
            output = null;
            image.InheritMetadataFrom(source);
            var updatedMeta = new Dictionary<string, string>(image.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["depthUnit"] = resolvedOutputUnit,
                ["depthScaleToMm"] = depthScaleToMm.ToString("G12", System.Globalization.CultureInfo.InvariantCulture)
            };
            image.SetMetadata(updatedMeta);

            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var diagnostics = CoordinateValidation.Diagnostics(Type, ("inputBits", inputBits),
                    ("outputBits", targetBits), ("containerBits", sourceBits), ("alignment", alignment),
                    ("rightShift", rightShift), ("effectiveInputMax", effectiveInputMax),
                    ("inputUnit", inputUnit), ("outputUnit", resolvedOutputUnit), ("depthUnit", resolvedOutputUnit),
                    ("depthScaleToMm", depthScaleToMm),
                    ("ignoreInvalidDepth", ignoreInvalidDepth), ("invalidDepthValue", invalidDepthValue),
                    ("validDepthPixels", validDepthPixels), ("validDepthRatio", validDepthRatio),
                    ("minDepth", minDepth), ("maxDepth", maxDepth), ("medianDepth", medianDepth),
                    ("minDepthClip", minDepthClip), ("maxDepthClip", maxDepthClip), ("depthClipMode", depthClipMode),
                    ("logicalScale", scale), ("scaleUsed", containerScale), ("offsetUsed", offset),
                    ("autoScale", autoScale), ("channels", image.Mat.Channels()),
                    ("overflowPolicy", overflowPolicy), ("overflowPixelCount", overflowPixels),
                    ("overflowRatio", overflowRatio), ("maxClipAmount", maxClipAmount),
                    ("overflowCheck", "all mappings; pixel counted once when any channel clips"),
                    ("downscale", targetBits < inputBits));
                return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(image),
                        ["inputBits"] = VisionValue.Integer(inputBits),
                        ["outputBits"] = VisionValue.Integer(targetBits),
                        ["scaleUsed"] = VisionValue.Double(containerScale),
                        ["offsetUsed"] = VisionValue.Double(offset),
                        ["overflowPolicy"] = VisionValue.String(overflowPolicy),
                        ["overflowPixelCount"] = VisionValue.Integer(overflowPixels),
                        ["overflowRatio"] = VisionValue.Double(overflowRatio),
                        ["maxClipAmount"] = VisionValue.Double(maxClipAmount),
                        ["depthUnit"] = VisionValue.String(resolvedOutputUnit),
                        ["validDepthRatio"] = VisionValue.Double(validDepthRatio),
                        ["minDepth"] = VisionValue.Double(minDepth),
                        ["maxDepth"] = VisionValue.Double(maxDepth),
                        ["medianDepth"] = VisionValue.Double(medianDepth),
                        ["diagnostics"] = VisionValue.String(diagnostics)
                    },
                    new Dictionary<string, object?>
                    {
                        ["inputBits"] = inputBits, ["outputBits"] = targetBits, ["scaleUsed"] = containerScale,
                        ["offsetUsed"] = offset, ["autoScale"] = autoScale, ["alignment"] = alignment,
                        ["rightShift"] = rightShift, ["effectiveInputMax"] = effectiveInputMax,
                        ["inputUnit"] = inputUnit, ["outputUnit"] = resolvedOutputUnit, ["depthUnit"] = resolvedOutputUnit,
                        ["validDepthRatio"] = validDepthRatio, ["minDepth"] = minDepth, ["maxDepth"] = maxDepth, ["medianDepth"] = medianDepth,
                        ["channels"] = image.Mat.Channels(), ["overflowPolicy"] = overflowPolicy,
                        ["overflowPixelCount"] = overflowPixels, ["overflowRatio"] = overflowRatio,
                        ["maxClipAmount"] = maxClipAmount, ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = diagnostics
                    }), outputImage: image, algorithmBackend: "opencv");
            }, cancellationToken));
        }
        finally
        {
            output?.Dispose();
        }
    }

    private static double ComputeUnitConversionFactor(string inputUnit, string outputUnit, double depthScaleToMm)
    {
        if (inputUnit == outputUnit) return 1.0;
        var toMm = inputUnit switch
        {
            "raw" => depthScaleToMm,
            "mm" => 1.0,
            "m" => 1000.0,
            _ => 1.0
        };
        var fromMm = outputUnit switch
        {
            "raw" => 1.0 / depthScaleToMm,
            "mm" => 1.0,
            "m" => 0.001,
            _ => 1.0
        };
        return toMm * fromMm;
    }
}
