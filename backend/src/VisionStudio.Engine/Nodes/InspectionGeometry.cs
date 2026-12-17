using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed partial class InspectionRun
{
    private VisionPoint2D[] Points(string port)
    {
        var list = context.Require<IReadOnlyList<VisionPoint2D>>(port);
        if (list.Count is < 2 or > 16384 || list.Any(q => !(Math.Abs(q.X) <= 1e6 && Math.Abs(q.Y) <= 1e6)))
            throw new ArgumentException($"Expected 2..16384 finite image points on {port}.");
        return list.ToArray();
    }

    private static JlXLDCont Contour(VisionPoint2D[] points)
    {
        using var y = new JlTuple(points.Select(q => q.Y).ToArray());
        using var x = new JlTuple(points.Select(q => q.X).ToArray());
        return new JlXLDCont(y, x);
    }

    internal void Distance()
    {
        var reference = Points("reference");
        var points = Points("points");
        var limit = p["maxDistance"];
        if (p["tolerance"] >= limit) throw new ArgumentException("Tolerance must be below maxDistance.");
        double[] distances;
        if (Native)
        {
            var dx = reference.Max(q => q.X) - reference.Min(q => q.X) + 2 * limit;
            var dy = reference.Max(q => q.Y) - reference.Min(q => q.Y) + 2 * limit;
            if (dx * dy > 16_000_000) throw new ArgumentException("Distance field exceeds 16 MP.");
            using var target = Contour(reference);
            using var samples = Contour(points);
            using var field = new JlXLDDistTrans(target, "point_to_point", limit);
            using var measured = field.ApplyDistanceTransformXld(samples);
            using var data = measured.GetContourAttribXld("distance");
            distances = data.ToDArr();
            if (distances.Length != points.Length || distances.Any(x => x < 0 || !double.IsFinite(x)))
                throw new InvalidOperationException("Invalid native distance field result.");
            for (int i = 0; i < distances.Length; i++) distances[i] = Math.Min(limit, distances[i]);
        }
        else
        {
            // Spatial buckets bound the search to samples within the clipping radius.
            (int, int) Cell(VisionPoint2D q) => ((int)Math.Floor(q.X / limit), (int)Math.Floor(q.Y / limit));
            var buckets = reference.Distinct().ToLookup(Cell);
            distances = new double[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var q = points[i];
                var (x, y) = Cell(q);
                var d = limit * limit;
                for (int a = x - 1; a <= x + 1; a++)
                    for (int b = y - 1; b <= y + 1; b++)
                        foreach (var r in buckets[(a, b)])
                            d = Math.Min(d, (r.X - q.X) * (r.X - q.X) + (r.Y - q.Y) * (r.Y - q.Y));
                distances[i] = Math.Sqrt(d);
            }
        }
        Found(true);
        output["distances"] = VisionValue.NumberList(distances);
        output["meanDistance"] = VisionValue.Double(distances.Average());
        output["maxError"] = VisionValue.Double(distances.Max());
        output["passed"] = VisionValue.Boolean(distances.Max() <= p["tolerance"]);
    }

    internal void Quality(Mat gray)
    {
        var levels = Int("levels");
        if ((Math.Min(gray.Width, gray.Height) >> (levels - 1)) < 4)
            throw new ArgumentException("Too many pyramid levels for this image.");
        var ratios = new List<double>();
        if (Native)
        {
            using var image = JLVisionImages.FromMat(gray);
            using var pyramid = image.InspectShapeModel(out var regions, levels, Int("contrast"));
            using (regions)
                for (int i = 1; i <= regions.CountObj(); i++)
                {
                    using var region = regions.SelectObj(i);
                    using var level = pyramid.SelectObj(i);
                    level.GetImageSize(out int width, out int height);
                    ratios.Add(region.AreaCenter(out double _, out double _) / ((double)width * height));
                }
        }
        else
        {
            using var edges = new Mat();
            for (int i = 0; i < levels; i++)
            {
                token.ThrowIfCancellationRequested();
                using var level = new Mat();
                Cv2.Resize(gray, level, new Size(gray.Width >> i, gray.Height >> i), 0, 0, InterpolationFlags.Area);
                Cv2.Canny(level, edges, p["contrast"], 2 * p["contrast"]);
                ratios.Add(Cv2.CountNonZero(edges) / (double)level.Total());
            }
        }
        var usable = ratios.Count(r => r > 0 && r >= p["minCoverage"]);
        Found(usable > 0);
        output["coverage"] = VisionValue.NumberList(ratios);
        output["usableLevels"] = VisionValue.Integer(usable);
    }
}
