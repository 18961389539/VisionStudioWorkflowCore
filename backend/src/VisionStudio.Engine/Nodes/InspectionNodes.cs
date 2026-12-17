using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class FuzzyCaliperNode() : InspectionNode("measure.fuzzyCaliper");
public sealed class FuzzyEdgeNode() : InspectionNode("measure.fuzzyEdge");
public sealed class GrayProjectionNode() : InspectionNode("measure.grayProjection");
public sealed class GridRectificationNode() : InspectionNode("calibration.gridRectification");
public sealed class TemplateQualityNode() : InspectionNode("match.modelQuality");
public sealed class ContourDistanceMatchNode() : InspectionNode("match.contourDistance");
public sealed class GlueBeadNode() : InspectionNode("defect.glueBead");
public sealed class ScratchInspectionNode() : InspectionNode("defect.scratch");

public abstract class InspectionNode(string type) : IVisionNodeExecutor
{
    public string Type => type;

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var values = new Dictionary<string, double>();
        foreach (var p in InspectionCatalog.Items.Single(x => x.Type == Type).Parameters.Where(p => p.Type == "number"))
        {
            var v = node.GetDouble(p.Name, Convert.ToDouble(p.DefaultValue));
            if (!double.IsFinite(v) || v < p.Min || v > p.Max || (p.Step == 1 && v != Math.Truncate(v)))
                throw new ArgumentOutOfRangeException(p.Name);
            values.Add(p.Name, v);
        }
        var run = new InspectionRun(context, values, cancellationToken);
        if (Type == "match.contourDistance") run.Distance();
        else
        {
            var image = context.RequireImage("image").Mat;
            if (image.Empty() || image.Depth() != MatType.CV_8U || image.Channels() is not (1 or 3 or 4)
                || image.Total() > 16_000_000)
                throw new ArgumentException("Expected an 8-bit gray, BGR or BGRA image up to 16 MP.");
            using var gray = RecognitionImageHelpers.ToGray8(image);
            switch (Type)
            {
                case "calibration.gridRectification": run.Grid(gray, image); break;
                case "match.modelQuality": run.Quality(gray); break;
                case "defect.glueBead": run.Glue(gray, node.GetBool("closed", false)); break;
                case "defect.scratch": run.Scratches(gray, node); break;
                default: run.Scan(gray, Type); break;
            }
        }
        return ValueTask.FromResult(run.Result());
    }
}

// All resources and output buffers belong to one invocation, never to the singleton executor.
internal sealed partial class InspectionRun(NodeExecutionContext context, Dictionary<string, double> p, CancellationToken token)
{
    private readonly Dictionary<string, VisionValue> output = [];
    private readonly Dictionary<string, object?> summaryExtra = [];
    private readonly List<VisionOverlay> overlays = [];
    private static bool Native => VisionAlgorithmRuntime.SupportsJLVision;
    private int Int(string key) => (int)p[key];
    private void Found(bool found) => output["found"] = VisionValue.Boolean(found);
    private void Image(Mat mat) => output["image"] = VisionValue.Image(VisionImage.Own(mat.Clone()));
    internal NodeExecutorResult Result()
    {
        var summary = new Dictionary<string, object?>
        {
            ["algorithmBackend"] = summaryExtra.TryGetValue("algorithmBackend", out var backend)
                ? backend
                : Native ? "jlvision" : output.ContainsKey("distances") ? "managed" : "opencv",
            ["found"] = output["found"].Value
        };
        foreach (var pair in summaryExtra) summary[pair.Key] = pair.Value;
        return new(output, summary, overlays);
    }

    private record struct Edge(double X, double Amplitude, double Score);
    internal void Scan(Mat gray, string type)
    {
        var row = Int("row") == -1 ? gray.Rows / 2 : Int("row");
        var h = Int("halfHeight");
        if (gray.Cols < 7 || row < h || row + h >= gray.Rows)
            throw new ArgumentException("Scan band must fit inside the image (minimum width 7).");
        var projection = type == "measure.grayProjection";
        var pair = type == "measure.fuzzyCaliper";
        var best = (-1d, default(Edge), default(Edge));
        void Consider(Edge a, Edge b)
        {
            var expected = pair ? p["expectedWidth"] : p["expectedX"];
            var error = Math.Abs((pair ? b.X - a.X : a.X) - expected);
            var weight = expected == (pair ? 0 : -1) ? 1 : Math.Max(0, 1 - error / p["tolerance"]);
            var score = Math.Min(a.Score, b.Score) * weight;
            if (score > 0 && score >= p["minScore"] && score > best.Item1) best = (score, a, b);
        }
        void Profile(double[] data)
        {
            Found(data.Length > 0);
            output["profile"] = VisionValue.NumberList(data);
            output["startX"] = VisionValue.Double(1);
        }
        if (Native)
        {
            using var img = JLVisionImages.FromMat(gray);
            using var m = new JlMeasure();
            m.GenMeasureRectangle2(row, (gray.Cols - 1) / 2d, 0, (gray.Cols - 3) / 2d, h, gray.Cols, gray.Rows, "nearest_neighbor");
            if (projection)
            {
                using var profile = m.MeasureProjection(img);
                Profile(profile.ToDArr());
                return;
            }
            if (pair)
            {
                m.FuzzyMeasurePairs(img, 1, p["threshold"], 0, "all", out var r, out var x, out var a,
                    out var r2, out var x2, out var b, out var cy, out var cx, out var scores, out var widths, out var gaps);
                using (r) using (x) using (a) using (r2) using (x2) using (b)
                using (cy) using (cx) using (scores) using (widths) using (gaps)
                    for (int i = 0; i < scores.Length; i++)
                        Consider(new(x[i].D, a[i].D, scores[i].D), new(x2[i].D, b[i].D, scores[i].D));
            }
            else
            {
                m.FuzzyMeasurePos(img, 1, p["threshold"], 0, "all", out var r, out var x, out var a, out var scores, out var distances);
                using (r) using (x) using (a) using (scores) using (distances)
                    for (int i = 0; i < scores.Length; i++)
                    {
                        var edge = new Edge(x[i].D, a[i].D, scores[i].D);
                        Consider(edge, edge);
                    }
            }
        }
        else
        {
            var profile = new double[gray.Cols - 2];
            for (int y = row - h; y <= row + h; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < profile.Length; i++) profile[i] += gray.At<byte>(y, i + 1);
            }
            for (int i = 0; i < profile.Length; i++) profile[i] /= 2 * h + 1;
            if (projection) { Profile(profile); return; }
            Edge? previous = null;
            for (int i = 1; i < profile.Length; i++)
            {
                var delta = profile[i] - profile[i - 1];
                if (Math.Abs(delta) < p["threshold"]) continue;
                var edge = new Edge(i + .5, delta, Math.Abs(delta) / 255);
                if (!pair) Consider(edge, edge);
                else if (previous is Edge first && first.Amplitude * delta < 0) Consider(first, edge);
                previous = edge;
            }
        }
        var (score, left, right) = best;
        Found(score >= 0);
        output["score"] = VisionValue.Double(Math.Max(0, score));
        if (pair)
        {
            output["width"] = VisionValue.Double(right.X - left.X);
            output["leftX"] = VisionValue.Double(left.X);
            output["rightX"] = VisionValue.Double(right.X);
        }
        else
        {
            output["x"] = VisionValue.Double(left.X);
            output["amplitude"] = VisionValue.Double(left.Amplitude);
        }
    }
}
