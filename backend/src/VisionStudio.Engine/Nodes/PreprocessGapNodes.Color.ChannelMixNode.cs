using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ChannelMixNode : IVisionNodeExecutor
{
    public string Type => "image.channelMix";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedDepths: [MatType.CV_8U, MatType.CV_16U, MatType.CV_32F], AllowRoi: false, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var rawSourceMat = ctx.SourceMat;
        var channelCount = rawSourceMat.Channels();
        if (channelCount is < 1 or > 4)
            throw new InvalidOperationException($"image.channelMix supports 1..4 channel images; received {channelCount}.");

        var nonFinitePolicy = node.GetString("nonFinitePolicy", "report").Trim().ToLowerInvariant();
        Mat? sanitizedSource = null;
        if (nonFinitePolicy == "zero" && ctx.NonFinitePixelCount > 0)
            sanitizedSource = PreprocessContract.SanitizeNonFinite(rawSourceMat, out _);
        var sourceMat = sanitizedSource ?? rawSourceMat;

        try
        {
            var clipPolicy = node.GetString("clipPolicy", "saturate").Trim().ToLowerInvariant();
            if (clipPolicy is not ("saturate" or "fail" or "unbounded"))
                throw new InvalidOperationException("image.channelMix clipPolicy must be saturate, fail or unbounded.");

            var targetDepth = ctx.OutputBitDepthSetting switch
            {
                "auto" => clipPolicy == "unbounded" ? MatType.CV_32F : sourceMat.Depth(),
                "8" => MatType.CV_8U,
                "16" => MatType.CV_16U,
                "32f" or "32" => MatType.CV_32F,
                _ => throw new InvalidOperationException($"image.channelMix outputBitDepth '{ctx.OutputBitDepthSetting}' is unsupported.")
            };
            if (clipPolicy == "unbounded" && targetDepth != MatType.CV_32F)
                throw new InvalidOperationException("image.channelMix clipPolicy=unbounded requires outputBitDepth=auto or 32f.");

            var normalize = node.GetBool("normalize", true);
            var normalizeEpsilon = node.GetDouble("normalizeEpsilon", 1e-9);
            if (!double.IsFinite(normalizeEpsilon) || normalizeEpsilon <= 0)
                throw new InvalidOperationException("image.channelMix normalizeEpsilon must be finite and > 0.");

            var offset = node.GetDouble("offset", 0);
            if (!double.IsFinite(offset)) throw new InvalidOperationException("image.channelMix offset must be finite.");
            if (!float.IsFinite((float)offset))
                throw new InvalidOperationException(
                    $"image.channelMix offset = {offset:R} is not representable as a finite float32 value; keep |offset| <= {float.MaxValue:R}.");

            var matrixJson = node.GetString("matrixJson", "").Trim();
            double[][] matrix;
            double[] offsets;
            if (matrixJson.Length > 0)
            {
                (matrix, offsets) = ParseMixMatrix(matrixJson, channelCount, offset);
            }
            else
            {
                var weights = new[]
                {
                    node.GetDouble("weight1", .114), node.GetDouble("weight2", .587),
                    node.GetDouble("weight3", .299), node.GetDouble("weight4", 0)
                };
                for (var i = 0; i < channelCount; i++)
                {
                    if (!double.IsFinite(weights[i])) throw new InvalidOperationException($"image.channelMix weight{i + 1} must be finite.");
                    if (!float.IsFinite((float)weights[i]))
                        throw new InvalidOperationException(
                            $"image.channelMix weight{i + 1} = {weights[i]:R} is not representable as a finite float32 value; keep |weight| <= {float.MaxValue:R}.");
                }
                matrix = [weights.Take(channelCount).ToArray()];
                offsets = [offset];
            }

            var outChannels = matrix.Length;
            var normalizationFactors = new double[outChannels];
            for (var r = 0; r < outChannels; r++)
            {
                if (matrix[r].All(w => Math.Abs(w) < 1e-12))
                    throw new InvalidOperationException($"image.channelMix row {r} weights are all zero; a mix needs at least one nonzero weight.");
                if (normalize)
                {
                    var sum = matrix[r].Sum();
                    if (Math.Abs(sum) < normalizeEpsilon)
                        throw new InvalidOperationException($"image.channelMix weights sum to {sum:R}, below normalizeEpsilon={normalizeEpsilon:R}; set normalize=false for an explicitly signed mix.");
                    normalizationFactors[r] = sum;
                    for (var c = 0; c < channelCount; c++)
                        matrix[r][c] /= sum;
                }
                else
                {
                    normalizationFactors[r] = 1d;
                }
            }

            var used = matrix[0];
            var normalizationFactor = normalizationFactors[0];

            Mat? output = null;
            try
            {
                output = PreprocessEnhancementAlgorithms.MixChannelsMatrix(
                    sourceMat, matrix, offsets, targetDepth,
                    out var overflowPixels, out var underflowPixels, out var clippedPixels);
                if (clipPolicy == "fail" && clippedPixels > 0)
                {
                    output.Dispose();
                    output = null;
                    throw new InvalidOperationException(
                        $"{Type}.overflow: {clippedPixels} pixel(s) clipped ({overflowPixels} overflow, {underflowPixels} underflow) for target depth {PreprocessP1Diagnostics.DepthName(targetDepth)}.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                var image = VisionImage.Own(output);
                output = null;
                var outColorSpace = outChannels switch
                {
                    1 => "gray",
                    3 => "srgb",
                    4 => "bgra",
                    _ => "unknown"
                };

                return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
                {
                    var payload = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        channelOrder = channelCount == 4 ? "BGRA" : channelCount == 3 ? "BGR" : "gray",
                        channels = channelCount,
                        outputChannels = outChannels,
                        channelIndices = Enumerable.Range(0, channelCount).ToArray(),
                        weights = used.Select(w => Math.Round(w, 6)).ToArray(),
                        matrix = matrix.Select(row => row.Select(w => Math.Round(w, 6)).ToArray()).ToArray(),
                        offsets = offsets.Select(o => Math.Round(o, 6)).ToArray(),
                        normalizationFactor,
                        normalizationFactors,
                        normalize,
                        normalizeEpsilon,
                        offset,
                        clipPolicy,
                        alphaWeight = channelCount == 4 ? (double?)used[3] : null,
                        outputAlpha = outChannels == 4 ? "mixed" : "opaque gray"
                    });
                    var mixMatrixJson = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        inputChannels = channelCount,
                        outputChannels = outChannels,
                        matrix = matrix.Select(row => row.Select(w => Math.Round(w, 6)).ToArray()).ToArray(),
                        offsets = offsets.Select(o => Math.Round(o, 6)).ToArray(),
                        normalize,
                        clipPolicy
                    });
                    var saturation = PreprocessP1Diagnostics.Saturation(image.Mat);
                    var diagnostics = CoordinateValidation.Diagnostics(Type,
                        ("channels", channelCount),
                        ("inputChannels", channelCount),
                        ("outputChannels", outChannels),
                        ("channelOrder", channelCount == 4 ? "BGRA" : channelCount == 3 ? "BGR" : "gray"),
                        ("channelIndices", Enumerable.Range(0, channelCount).ToArray()),
                        ("weight4Meaning", channelCount == 4 ? "alpha" : "unused"),
                        ("normalize", normalize),
                        ("normalizeEpsilon", normalizeEpsilon),
                        ("normalizationFactor", normalizationFactor),
                        ("offset", offset),
                        ("clipPolicy", clipPolicy),
                        ("overflowPixelCount", overflowPixels),
                        ("underflowPixelCount", underflowPixels),
                        ("clippedPixelCount", clippedPixels),
                        ("saturatedLowPixels", saturation.Low),
                        ("saturatedHighPixels", saturation.High),
                        ("saturatedRatio", saturation.Ratio),
                        ("saturationDomain", saturation.Domain),
                        ("weights", string.Join(",", used.Select(w => w.ToString("0.####")))));
                    return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                        new Dictionary<string, VisionValue>
                        {
                            ["image"] = VisionValue.Image(image),
                            ["channels"] = VisionValue.Integer(channelCount),
                            ["inputChannels"] = VisionValue.Integer(channelCount),
                            ["outputChannels"] = VisionValue.Integer(outChannels),
                            ["weightsJson"] = VisionValue.String(payload),
                            ["mixMatrixJson"] = VisionValue.String(mixMatrixJson),
                            ["overflowPixelCount"] = VisionValue.Integer(overflowPixels),
                            ["clippedPixelCount"] = VisionValue.Integer(clippedPixels),
                            ["diagnostics"] = VisionValue.String(diagnostics)
                        },
                        new Dictionary<string, object?>
                        {
                            ["channels"] = channelCount, ["inputChannels"] = channelCount, ["outputChannels"] = outChannels,
                            ["normalize"] = normalize, ["offset"] = offset, ["clipPolicy"] = clipPolicy,
                            ["normalizationFactor"] = normalizationFactor,
                            ["overflowPixelCount"] = overflowPixels, ["underflowPixelCount"] = underflowPixels,
                            ["clippedPixelCount"] = clippedPixels, ["saturatedRatio"] = saturation.Ratio,
                            ["weightsJson"] = payload, ["mixMatrixJson"] = mixMatrixJson,
                            ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                        }), outputImage: image, outputColorSpace: outColorSpace, algorithmBackend: "opencv");
                }, cancellationToken));
            }
            finally
            {
                output?.Dispose();
            }
        }
        finally
        {
            sanitizedSource?.Dispose();
        }
    }

    private static (double[][] Matrix, double[] Offsets) ParseMixMatrix(string json, int inputChannels, double defaultOffset)
    {
        double[][]? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize<double[][]>(json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException($"image.channelMix matrixJson is invalid JSON: {ex.Message}", ex);
        }

        if (parsed is null || parsed.Length is < 1 or > 4)
            throw new InvalidOperationException("image.channelMix matrixJson must be a non-empty 2D array with 1..4 output rows.");

        var matrix = new double[parsed.Length][];
        var offsets = new double[parsed.Length];
        for (var r = 0; r < parsed.Length; r++)
        {
            var row = parsed[r];
            if (row is null || (row.Length != inputChannels && row.Length != inputChannels + 1))
                throw new InvalidOperationException(
                    $"image.channelMix matrixJson row {r} must have {inputChannels} weights (or {inputChannels + 1} with trailing bias); got {row?.Length ?? 0}.");
            matrix[r] = new double[inputChannels];
            for (var c = 0; c < inputChannels; c++)
            {
                if (!double.IsFinite(row[c]) || !float.IsFinite((float)row[c]))
                    throw new InvalidOperationException($"image.channelMix matrixJson[{r}][{c}] must be a finite float32-representable number.");
                matrix[r][c] = row[c];
            }
            var rowOffset = row.Length == inputChannels + 1 ? row[inputChannels] : defaultOffset;
            if (!double.IsFinite(rowOffset) || !float.IsFinite((float)rowOffset))
                throw new InvalidOperationException($"image.channelMix matrixJson row {r} bias must be a finite float32-representable number.");
            offsets[r] = rowOffset;
        }
        return (matrix, offsets);
    }
}
