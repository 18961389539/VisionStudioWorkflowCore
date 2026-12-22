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
