using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed partial class SurfaceRun
{
    private NodeExecutorResult Curves(IReadOnlyList<VisionContour> contours) =>
        Result(new() { ["contours"] = VisionValue.Contours(contours), ["count"] = VisionValue.Integer(contours.Count) });

    internal NodeExecutorResult Lines(Mat gray)
    {
        if (Native)
        {
            using var image = JLVisionImages.FromMat(gray);
            using var lines = image.LinesFacet(5, p["contrast"] / 2, p["contrast"], light ? "light" : "dark");
            return Curves(JlContourCodec.FromNative(lines, token));
        }
        // Track a ridge across its long axis. A weighted centroid gives fractional pixel positions.
        using var binary = new Mat();
        double background = Cv2.Mean(gray).Val0;
        Cv2.Threshold(gray, binary, background + (light ? 1 : -1) * p["contrast"], 255,
            light ? ThresholdTypes.Binary : ThresholdTypes.BinaryInv);
        using var labels = new Mat();
        int n = Cv2.ConnectedComponents(binary, labels) - 1;
        if (n > 10000) throw new ArgumentException("Too many line candidates.");
        int w = gray.Width, h = gray.Height;
        var bounds = Enumerable.Repeat((x0:w, y0:h, x1:-1, y1:-1), n + 1).ToArray();
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int id = labels.At<int>(y,x);
                if (id == 0) continue;
                var b = bounds[id];
                bounds[id] = (Math.Min(b.x0,x), Math.Min(b.y0,y), Math.Max(b.x1,x), Math.Max(b.y1,y));
            }
        }
        var paths = new List<VisionContour>();
        long budget = 32_000_000;
        for (int id = 1; id <= n; id++)
        {
            var (x0,y0,x1,y1) = bounds[id];
            budget -= (long)(x1-x0+1)*(y1-y0+1);
            if (budget < 0) throw new InvalidOperationException("Reduce the number of overlapping line candidates.");
            bool horizontal = x1-x0 >= y1-y0;
            var points = new List<VisionPoint2D>();
            for (int a = horizontal ? x0 : y0; a <= (horizontal ? x1 : y1); a++)
            {
                token.ThrowIfCancellationRequested();
                double sum = 0, weight = 0;
                for (int b = horizontal ? y0 : x0; b <= (horizontal ? y1 : x1); b++)
                {
                    var (x,y) = horizontal ? (a,b) : (b,a);
                    if (labels.At<int>(y,x) != id) continue;
                    double t = Math.Abs(gray.At<byte>(y,x) - background);
                    sum += b * t;
                    weight += t;
                }
                if (weight > 0) points.Add(horizontal ? new(a,sum/weight) : new(sum/weight,a));
            }
            if (points.Count >= 2) paths.Add(PathOf(points, paths.Count));
        }
        return Curves(paths);
    }

    internal NodeExecutorResult Merge(IReadOnlyList<VisionContour> contours)
    {
        if (contours.Count == 0) return Curves([]);
        if (contours.Count > 512 || contours.Sum(c => (long)c.Points.Count) > 200000 ||
            contours.Any(c => c.Closed || c.Points.Count < 2 || c.Unit != "px" || c.CoordinateFrame != contours[0].CoordinateFrame ||
                c.Points.Any(q => !(Math.Abs(q.X) <= 1e7 && Math.Abs(q.Y) <= 1e7))))
            throw new ArgumentException("Expected up to 512 open pixel contours in one frame and at most 200000 valid points.");
        double gap = p["gap"];
        if (Native)
        {
            using var input = JlContourCodec.ToNative(contours);
            using var merged = type switch
            {
                "contour.mergeLinear" => input.UnionCollinearContoursXld(gap, 1, p["shift"], p["angle"] * Math.PI / 180, "attr_keep"),
                "contour.mergeCircular" => input.UnionCocircularContoursXld(0.5, 0.1, 0.5, gap, p["radiusTolerance"], p["centerTolerance"], "false", 1),
                _ => input.UnionAdjacentContoursXld(gap, 1, "attr_keep")
            };
            return Curves(JlContourCodec.FromNative(merged, token).Select(c => c with { CoordinateFrame = contours[0].CoordinateFrame }).ToArray());
        }
        if (contours.Any(c => c.Attributes?.Count > 0))
            throw new ArgumentException("Portable merging requires plain contours without native attributes.");
        var remaining = contours.Select(c => c.Points.ToList()).ToList();
        var result = new List<VisionContour>();
        while (remaining.Count > 0)
        {
            var path = remaining[0];
            remaining.RemoveAt(0);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int next = -1;
                bool reverse = false, prepend = false;
                double best = gap;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var other = remaining[i];
                    for (int k = 0; k < 4; k++)
                    {
                        bool front = (k & 1) != 0, end = (k & 2) != 0;
                        double distance = Dist(front ? path[0] : path[^1], end ? other[^1] : other[0]);
                        if (distance > best || !Compatible(path, other)) continue;
                        best = distance; next = i; reverse = front != end; prepend = front;
                    }
                }
                if (next < 0) break;
                var piece = remaining[next];
                remaining.RemoveAt(next);
                if (reverse) piece.Reverse();
                if (prepend) path.InsertRange(0, piece); else path.AddRange(piece);
            }
            result.Add(PathOf(path, result.Count) with { CoordinateFrame = contours[0].CoordinateFrame });
        }
        return Curves(result);
    }

    private static double Dist(VisionPoint2D a, VisionPoint2D b) => double.Hypot(a.X-b.X,a.Y-b.Y);

    private bool Compatible(List<VisionPoint2D> a, List<VisionPoint2D> b)
    {
        if (type == "contour.repair") return true;
        if (type == "contour.mergeCircular")
        {
            if (Circle(a) is not { } ca || Circle(b) is not { } cb) return false;
            return Math.Abs(ca.Radius-cb.Radius) <= p["radiusTolerance"] &&
                double.Hypot(ca.X-cb.X,ca.Y-cb.Y) <= p["centerTolerance"];
        }
        double dx = a[^1].X-a[0].X, dy = a[^1].Y-a[0].Y;
        double length = Dist(a[0],a[^1]), other = Dist(b[0],b[^1]);
        if (length == 0 || other == 0) return false;
        double cross = dx*(b[^1].Y-b[0].Y)-dy*(b[^1].X-b[0].X);
        double Offset(VisionPoint2D q) => Math.Abs(dx*(q.Y-a[0].Y)-dy*(q.X-a[0].X))/length;
        return Math.Abs(cross) <= Math.Sin(p["angle"]*Math.PI/180)*length*other &&
            Offset(b[0]) <= p["shift"] && Offset(b[^1]) <= p["shift"];
    }

    private static VisionCircle? Circle(List<VisionPoint2D> points)
    {
        if (points.Count < 3) return null;
        var a = points[0]; var b = points[points.Count/2]; var c = points[^1];
        double u=b.X-a.X, v=b.Y-a.Y, s=c.X-a.X, t=c.Y-a.Y;
        double d=2*(u*t-v*s);
        if (Math.Abs(d)<1e-8) return null;
        double x=((u*u+v*v)*t-(s*s+t*t)*v)/d, y=((s*s+t*t)*u-(u*u+v*v)*s)/d;
        return new(a.X+x,a.Y+y,double.Hypot(x,y));
    }

    private static VisionContour PathOf(List<VisionPoint2D> points, int index)
    {
        double length = 0;
        for (int i = 1; i < points.Count; i++) length += Dist(points[i-1],points[i]);
        double x=points.Min(q=>q.X), y=points.Min(q=>q.Y);
        Cv2.MinEnclosingCircle(points.Select(q=>new Point2f((float)q.X,(float)q.Y)), out Point2f center, out float radius);
        return new(index,points,-1,false,0,length,0,new(x,y,points.Max(q=>q.X)-x,points.Max(q=>q.Y)-y),
            new(center.X,center.Y,radius)) { Closed=false };
    }
}
