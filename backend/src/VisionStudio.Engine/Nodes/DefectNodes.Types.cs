using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class DefectNodeHelpers
{
    public static JlImage Gray(VisionImage source, bool real = false)
    {
        if (source.Mat.Depth() == MatType.CV_32F)
            for (var y = 0; y < source.Height; y++) for (var x = 0; x < source.Width; x++)
                if (!float.IsFinite(source.Mat.At<float>(y, x))) throw new InvalidOperationException("Defect processing requires finite image pixels.");
        using var native = JLVisionImages.FromMat(source.Mat);
        using var channels = native.CountChannels();
        using var gray = channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray();
        if (!real) return gray.CopyImage();
        // JLVision ConvertImageType("real") retains native image memory on repeated calls; convert through OpenCV instead.
        using var grayMat = JLVisionImages.ToMat(gray);
        using var realMat = new Mat();
        grayMat.ConvertTo(realMat, MatType.CV_32FC1);
        return JLVisionImages.FromMat(realMat);
    }

    public static void SameSize(VisionImage a, VisionImage b)
    {
        if (a.Width != b.Width || a.Height != b.Height) throw new InvalidOperationException("Image/reference dimensions must match; align images before comparing.");
    }

    public static void SameGrayDepth(VisionImage a, VisionImage b)
    {
        if (a.Mat.Depth() != b.Mat.Depth()) throw new InvalidOperationException("Image and reference grayscale intensity depths must match.");
    }

    public static JlRegion Domain(JlImage image, int width, int height, VisionRegion? domain, NodeExecutionContext context)
    {
        var result = image.GetDomain();
        try
        {
            VisionRegion? supplied = context.TryGetValue("region", out var value) ? value.Require<VisionRegion>("region") : null;
            foreach (var region in new[] { domain, supplied })
            {
                if (region is null) continue;
                if (region.Width != width || region.Height != height) throw new InvalidOperationException("Region/image dimensions must match.");
                using var native = JLVisionRegions.ToNative(region); using var union = native.Union1();
                var intersection = result.Intersection(union); result.Dispose(); result = intersection;
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static (double Mean, double Deviation, double Min, double Max) Statistics(JlImage image, JlRegion domain)
    {
        var mean = image.Intensity(domain, out double deviation);
        image.MinMaxGray(domain, 0d, out double min, out double max, out double _);
        if (!double.IsFinite(mean) || !double.IsFinite(deviation) || !double.IsFinite(min) || !double.IsFinite(max))
            throw new InvalidOperationException("Image arithmetic produced non-finite statistics.");
        return (mean, deviation, min, max);
    }

    public static NodeExecutorResult ImageResult(JlImage image, Dictionary<string, object?> summary)
        => new(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(JLVisionImages.ToMat(image))) }, summary);

    public static NodeExecutorResult ImageResult(Mat image, Dictionary<string, object?> summary)
        => new(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(image)) }, summary);

    public static void AttachByteStats(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, Mat mat, string nodeType, params (string Key, object? Value)[] extra)
    {
        if (mat.Empty()) throw new InvalidOperationException($"{nodeType} produced an empty image.");
        using var grayOwned = mat.Channels() == 1 ? null : new Mat();
        var gray = grayOwned ?? mat;
        if (grayOwned is not null)
        {
            var code = mat.Channels() switch
            {
                3 => ColorConversionCodes.BGR2GRAY,
                4 => ColorConversionCodes.BGRA2GRAY,
                _ => throw new InvalidOperationException($"{nodeType} expects 1, 3 or 4 channel output; received {mat.Channels()}.")
            };
            Cv2.CvtColor(mat, grayOwned, code);
        }
        Cv2.MinMaxLoc(gray, out double minIntensity, out double maxIntensity);
        Cv2.MeanStdDev(gray, out var meanScalar, out var stdScalar);
        var meanIntensity = meanScalar.Val0;
        var stdIntensity = stdScalar.Val0;
        var nonZeroCount = Cv2.CountNonZero(gray);
        outputs["meanIntensity"] = VisionValue.Double(meanIntensity);
        outputs["minIntensity"] = VisionValue.Double(minIntensity);
        outputs["maxIntensity"] = VisionValue.Double(maxIntensity);
        summary["meanIntensity"] = meanIntensity;
        summary["minIntensity"] = minIntensity;
        summary["maxIntensity"] = maxIntensity;
        summary["stdIntensity"] = stdIntensity;
        summary["nonZeroCount"] = nonZeroCount;
        var fields = new List<(string, object?)> { ("meanIntensity", meanIntensity), ("minIntensity", minIntensity), ("maxIntensity", maxIntensity), ("stdIntensity", stdIntensity), ("nonZeroCount", nonZeroCount), ("width", mat.Width), ("height", mat.Height) };
        fields.AddRange(extra);
        var diag = CoordinateValidation.Diagnostics(nodeType, fields.ToArray());
        outputs["diagnostics"] = VisionValue.String(diag);
        summary["diagnostics"] = diag;
    }

    public static double Positive(NodeDefinition node, string key, double fallback)
    {
        var value = node.GetDouble(key, fallback);
        if (!double.IsFinite(value) || value <= 0) throw new InvalidOperationException($"{key} must be finite and greater than zero.");
        return value;
    }
}
