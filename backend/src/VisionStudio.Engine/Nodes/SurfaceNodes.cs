using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class CenterlineNode() : SurfaceNode("feature.centerline");
public sealed class ContourRepairNode() : SurfaceNode("contour.repair");
public sealed class CircularMergeNode() : SurfaceNode("contour.mergeCircular");
public sealed class LinearMergeNode() : SurfaceNode("contour.mergeLinear");
public sealed class MaskedRepairNode() : SurfaceNode("image.inpaint");
public sealed class LocalTextureNode() : SurfaceNode("defect.localTexture");
public sealed class TextureEntropyNode() : SurfaceNode("measure.textureEntropy");
public sealed class MarkerSplitNode() : SurfaceNode("region.markerSplit");
public sealed class UnevenLightNode() : SurfaceNode("defect.unevenLight");

public abstract class SurfaceNode(string type) : IVisionNodeExecutor
{
    public string Type => type;

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var parameters = new Dictionary<string, double>();
        foreach (var item in SurfaceCatalog.Items.Single(x => x.Type == Type).Parameters.Where(x => x.Type == "number"))
        {
            var value = node.GetDouble(item.Name, Convert.ToDouble(item.DefaultValue));
            if (!double.IsFinite(value) || value < item.Min || value > item.Max ||
                (item.Step >= 1 && value != Math.Truncate(value)) || (item.Name == "window" && value % 2 != 1))
                throw new ArgumentOutOfRangeException(item.Name);
            parameters.Add(item.Name, value);
        }
        var run = new SurfaceRun(Type, parameters, node.GetBool("light", false), token);
        if (Type.StartsWith("contour.", StringComparison.Ordinal))
            return ValueTask.FromResult(run.Merge(context.Require<IReadOnlyList<VisionContour>>("contours")));

        var source = context.RequireImage("image").Mat;
        if (source.Empty() || source.Depth() != MatType.CV_8U || source.Channels() is not (1 or 3 or 4) ||
            source.Total() > 16_000_000 || Math.Min(source.Width, source.Height) < 3)
            throw new ArgumentException("Expected an 8-bit image, at least 3x3 and at most 16 MP.");
        using var gray = RecognitionImageHelpers.ToGray8(source);
        if (Type == "feature.centerline") return ValueTask.FromResult(run.Lines(gray));
        using var mask = new Mat();
        if (Type is "image.inpaint" or "region.markerSplit" or "measure.textureEntropy")
        {
            var raw = context.RequireImage(Type == "region.markerSplit" ? "markers" : "mask").Mat;
            if (raw.Size() != gray.Size() || raw.Type() != MatType.CV_8UC1)
                throw new ArgumentException("Provide a matching single-channel byte mask.");
            Cv2.Threshold(raw, mask, 0, 255, ThresholdTypes.Binary);
            int count = Cv2.CountNonZero(mask);
            if (count == 0 || (Type == "image.inpaint" && count == gray.Total()))
                throw new ArgumentException("Mask must select pixels and leave background for repair.");
            if (Type == "measure.textureEntropy") return ValueTask.FromResult(run.Texture(gray, mask, count));
        }
        return ValueTask.FromResult(run.Process(gray, mask));
    }
}

internal sealed partial class SurfaceRun(string type, Dictionary<string, double> p, bool light, CancellationToken token)
{
    private static bool Native => VisionAlgorithmRuntime.SupportsJLVision;
    private int Int(string name) => (int)p[name];
    private NodeExecutorResult Result(Dictionary<string, VisionValue> outputs) =>
        new(outputs, new Dictionary<string, object?> { ["algorithmBackend"] = Native ? "jlvision" :
            type.StartsWith("contour.", StringComparison.Ordinal) || type is "measure.textureEntropy" or "defect.localTexture" ? "managed" : "opencv" });

    internal NodeExecutorResult Texture(Mat gray, Mat mask, int count)
    {
        double entropy = 0;
        if (Native)
        {
            using var image = JLVisionImages.FromMat(gray);
            using var binary = JLVisionImages.FromMat(mask);
            using var region = binary.Threshold(1d, 255d);
            entropy = region.EntropyGray(image, out double _);
        }
        else
        {
            var bins = new int[256];
            int rows = gray.Rows, cols = gray.Cols;
            for (int y = 0; y < rows; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < cols; x++)
                    if (mask.At<byte>(y,x) != 0) bins[gray.At<byte>(y,x)]++;
            }
            foreach (int n in bins)
                if (n > 0) entropy -= (double)n / count * Math.Log2((double)n / count);
        }
        return Result(new() { ["entropy"] = VisionValue.Double(entropy), ["count"] = VisionValue.Integer(count) });
    }

    internal NodeExecutorResult Process(Mat gray, Mat mask)
    {
        int w = gray.Width, h = gray.Height;
        int size = p.ContainsKey("window") ? Int("window") : 1;
        if (size > Math.Min(w,h)) throw new ArgumentException("Window exceeds image dimensions.");
        using var result = new Mat();
        int? count = null;
        if (type == "region.markerSplit")
        {
            using var labels = new Mat();
            int seeds = Cv2.ConnectedComponents(mask, labels) - 1;
            if (seeds is < 2 or > 255) throw new ArgumentException("Supply 2 to 255 disconnected seed regions.");
            if (Native)
            {
                using var image = JLVisionImages.FromMat(gray);
                using var binary = JLVisionImages.FromMat(mask);
                using var region = binary.Threshold(1d, 255d);
                using var parts = region.Connection();
                using var basins = image.WatershedsMarker(parts);
                count = basins.CountObj();
                using var labeled = basins.RegionToLabel("byte", w, h);
                using var pixels = JLVisionImages.ToMat(labeled);
                pixels.CopyTo(result);
            }
            else
            {
                using var color = new Mat();
                Cv2.CvtColor(gray, color, ColorConversionCodes.GRAY2BGR);
                Cv2.Watershed(color, labels);
                labels.ConvertTo(result, MatType.CV_8UC1);
                var seen = new bool[256];
                for (int y = 0; y < h; y++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = 0; x < w; x++) seen[result.At<byte>(y,x)] = true;
                }
                count = seen.Skip(1).Count(v => v);
            }
            if (count != seeds) throw new InvalidOperationException("Watershed lost a seed. Move markers inside the image.");
        }
        else if (type == "image.inpaint")
        {
            if (Native)
            {
                using var image = JLVisionImages.FromMat(gray);
                using var binary = JLVisionImages.FromMat(mask);
                using var region = binary.Threshold(1d, 255d);
                using var repaired = image.HarmonicInterpolation(region, p["precision"]);
                using var mat = JLVisionImages.ToMat(repaired);
                mat.ConvertTo(result, MatType.CV_8UC1);
            }
            else Cv2.Inpaint(gray, mask, result, Int("radius"), InpaintTypes.Telea);
        }
        else
        {
            if (type == "defect.localTexture")
            {
                if (Native)
                {
                    using var image = JLVisionImages.FromMat(gray);
                    using var entropy = image.EntropyImage(size, size);
                    using var map = JLVisionImages.ToMat(entropy);
                    using var real = new Mat();
                    map.ConvertTo(real, MatType.CV_32FC1);
                    Cv2.Compare(real, Scalar.All(p["minEntropy"]), result, CmpTypes.LT);
                }
                else LocalEntropy(gray, result, size);
            }
            else if (Native)
            {
                using var image = JLVisionImages.FromMat(gray);
                using var mean = image.MeanImage(size, size);
                using var defects = image.DynThreshold(mean, p["contrast"], light ? "light" : "dark");
                using var binary = defects.RegionToBin(255, 0, w, h);
                using var mat = JLVisionImages.ToMat(binary);
                mat.CopyTo(result);
            }
            else
            {
                using var mean = new Mat();
                using var diff = new Mat();
                Cv2.Blur(gray, mean, new Size(size,size));
                Cv2.Subtract(light ? gray : mean, light ? mean : gray, diff);
                Cv2.Threshold(diff, result, Int("contrast") - 1, 255, ThresholdTypes.Binary);
            }
            count = Cv2.CountNonZero(result);
        }
        var outputs = new Dictionary<string, VisionValue>();
        if (count.HasValue) outputs["count"] = VisionValue.Integer(count.Value);
        outputs["image"] = VisionValue.Image(VisionImage.Own(result.Clone()));
        return Result(outputs);
    }

    private void LocalEntropy(Mat gray, Mat result, int size)
    {
        int r = size / 2, n = size * size, w = gray.Width, h = gray.Height;
        using var padded = new Mat();
        Cv2.CopyMakeBorder(gray, padded, r, r, r, r, BorderTypes.Reflect101);
        result.Create(h, w, MatType.CV_8UC1);
        var terms = Enumerable.Range(0, n + 1).Select(k => k == 0 ? 0 : -(double)k / n * Math.Log2((double)k / n)).ToArray();
        var bins = new int[256];
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(bins);
            double entropy = 0;
            void Update(byte value, int change)
            {
                int before = bins[value];
                bins[value] += change;
                entropy += terms[bins[value]] - terms[before];
            }
            for (int j = y; j < y + size; j++)
                for (int i = 0; i < size; i++) Update(padded.At<byte>(j,i), 1);
            for (int x = 0; x < w; x++)
            {
                result.Set(y, x, (byte)(entropy + 1e-10 < p["minEntropy"] ? 255 : 0));
                if (x == w - 1) break;
                for (int j = y; j < y + size; j++)
                {
                    Update(padded.At<byte>(j,x), -1);
                    Update(padded.At<byte>(j,x + size), 1);
                }
            }
        }
    }
}
