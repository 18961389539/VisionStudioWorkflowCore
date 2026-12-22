using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Algorithms.OpenCv.Surface;

namespace VisionStudio.Engine.Nodes;

public sealed class DeformationFieldNode : IVisionNodeExecutor
{
    public string Type => "defect.deformationField";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var image = context.RequireImage("image");
        var reference = context.RequireImage("reference");
        if (image.Mat.Empty() || reference.Mat.Empty())
            throw new InvalidOperationException("defect.deformationField requires non-empty image and reference.");
        if (image.Width != reference.Width || image.Height != reference.Height)
            throw new InvalidOperationException("defect.deformationField requires image and reference of identical dimensions.");

        var gridStep = node.GetInt("gridStep", 8);
        var windowSize = node.GetInt("windowSize", 21);
        var maxShift = node.GetInt("maxShift", 8);
        var minTexture = node.GetDouble("minTexture", 5.0);
        var maxFbError = node.GetDouble("maxForwardBackwardError", 1.0);
        var minNccScore = node.GetDouble("minNccScore", 0.4);
        var defThresh = node.GetDouble("deformationThresholdPx", 1.0);

        double[]? initialTransform = null;
        if (context.TryGetValue("initialTransform", out var txVal) && txVal.Value is VisionTransform2D tx)
        {
            initialTransform = [tx.H00, tx.H01, tx.H02, tx.H10, tx.H11, tx.H12];
        }

        Mat? maskMat = null;
        Mat? imgFloat = null;
        Mat? refFloat = null;
        Mat? imgOwned = null;
        Mat? refOwned = null;
        try
        {
            imgFloat = PreprocessImageHelpers.ToGrayFloat32(image.Mat, out _, out imgOwned, null);
            refFloat = PreprocessImageHelpers.ToGrayFloat32(reference.Mat, out _, out refOwned, null);

            if (context.TryGetValue("mask", out var maskVal) && maskVal.Value is VisionImage mi && !mi.Mat.Empty())
            {
                if (mi.Width != image.Width || mi.Height != image.Height)
                    throw new InvalidOperationException("defect.deformationField mask dimensions must match image.");
                maskMat = RecognitionImageHelpers.ToGray8(mi.Mat);
            }

            using var res = DisplacementField.Compute(
                imgFloat,
                refFloat,
                maskMat,
                initialTransform,
                gridStep,
                windowSize,
                maxShift,
                minTexture,
                maxFbError,
                minNccScore,
                cancellationToken);

            // Build deformationRegion where validMask != 0 and hypot(dx, dy) > defThresh
            var w = image.Width;
            var h = image.Height;
            var defBytes = new byte[w * h];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    if (res.ValidMask.At<byte>(y, x) == 0) continue;
                    var mag = Math.Sqrt(Math.Pow(res.DxMap.At<float>(y, x), 2) + Math.Pow(res.DyMap.At<float>(y, x), 2));
                    if (mag > defThresh) defBytes[y * w + x] = 255;
                }
            }
            var defRegion = ImageDifferenceMetrics.RegionFromMask(defBytes, w, h);

            using var baseGray8 = RecognitionImageHelpers.ToGray8(image.Mat);
            using var overlayMat = DisplacementField.RenderOverlay(baseGray8, res.ValidMask, res.DxMap, res.DyMap, gridStep, defThresh);

            var validRatio = res.TotalGridCount > 0 ? (double)res.ValidGridCount / res.TotalGridCount : 0.0;
            var diag = CoordinateValidation.Diagnostics(
                Type,
                ("gridStep", gridStep),
                ("windowSize", windowSize),
                ("maxShift", maxShift),
                ("validGridCount", res.ValidGridCount),
                ("totalGridCount", res.TotalGridCount),
                ("validGridRatio", validRatio),
                ("maxDisplacement", res.MaxDisplacement),
                ("p95Displacement", res.P95Displacement),
                ("planeOnly", true));

            var outputs = new Dictionary<string, VisionValue>
            {
                ["dxMap"] = VisionValue.Image(VisionImage.Own(res.DxMap.Clone())),
                ["dyMap"] = VisionValue.Image(VisionImage.Own(res.DyMap.Clone())),
                ["validMask"] = VisionValue.Image(VisionImage.Own(res.ValidMask.Clone())),
                ["confidenceMap"] = VisionValue.Image(VisionImage.Own(res.ConfidenceMap.Clone())),
                ["maxDisplacement"] = VisionValue.Double(res.MaxDisplacement),
                ["p95Displacement"] = VisionValue.Double(res.P95Displacement),
                ["deformationRegion"] = VisionValue.Region(defRegion),
                ["overlayImage"] = VisionValue.Image(VisionImage.Own(overlayMat.Clone())),
                ["diagnostics"] = VisionValue.String(diag)
            };

            var summary = new Dictionary<string, object?>
            {
                ["maxDisplacement"] = res.MaxDisplacement,
                ["p95Displacement"] = res.P95Displacement,
                ["validGridCount"] = res.ValidGridCount,
                ["totalGridCount"] = res.TotalGridCount,
                ["validGridRatio"] = validRatio
            };

            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        finally
        {
            maskMat?.Dispose();
            imgOwned?.Dispose();
            refOwned?.Dispose();
        }
    }
}
