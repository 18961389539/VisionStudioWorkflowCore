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
        double background = SurfaceDetectionAlgorithms.MeanVal0(gray);
        SurfaceDetectionAlgorithms.ThresholdBinary(gray, binary, background + (light ? 1 : -1) * p["contrast"], 255, !light);
        using var labels = new Mat();
        int n = SurfaceDetectionAlgorithms.CountComponents(binary, labels);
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

    internal NodeExecutorResult Merge(IReadOnlyList<VisionContour> contours, bool rejectSelfIntersection = true)
    {
        if (contours.Count == 0)
        {
            return Result(new()
            {
                ["contours"] = VisionValue.Contours([]),
                ["count"] = VisionValue.Integer(0),
                ["inputCount"] = VisionValue.Integer(0),
                ["mergeCount"] = VisionValue.Integer(0),
                ["pointsBefore"] = VisionValue.Integer(0),
                ["pointsAfter"] = VisionValue.Integer(0),
                ["pointDelta"] = VisionValue.Integer(0),
                ["lengthBefore"] = VisionValue.Double(0d),
                ["lengthAfter"] = VisionValue.Double(0d),
                ["lengthDelta"] = VisionValue.Double(0d),
                ["selfIntersectingCount"] = VisionValue.Integer(0),
                ["holeRelationshipChanged"] = VisionValue.Boolean(false),
                ["mergeGroupsJson"] = VisionValue.String("[]"),
                ["diagnostics"] = VisionValue.String(CoordinateValidation.Diagnostics(type, ("inputCount", 0), ("count", 0), ("mode", mode)))
            });
        }
        if (contours.Count > 512 || contours.Sum(c => (long)c.Points.Count) > 200000 ||
            contours.Any(c => c.Closed || c.Points.Count < 2 || c.Unit != "px" || c.CoordinateFrame != contours[0].CoordinateFrame ||
                c.Points.Any(q => !(Math.Abs(q.X) <= 1e7 && Math.Abs(q.Y) <= 1e7))))
            throw new ArgumentException("Expected up to 512 open pixel contours in one frame and at most 200000 valid points.");

        var pointsBefore = contours.Sum(c => c.Points.Count);
        var lengthBefore = contours.Sum(c => PolylineLength(c.Points));
        var hadHoleOrParent = contours.Any(c => c.IsHole || c.ParentIndex >= 0);

        double gap = p["gap"];
        var hasNativeAttributes = contours.Any(c => c.Attributes?.Count > 0);
        if (Native && (hasNativeAttributes || (!rejectSelfIntersection && mode is "repair" or "linear" or "circular")))
        {
            using var input = JlContourCodec.ToNative(contours);
            using var merged = mode switch
            {
                "linear" => input.UnionCollinearContoursXld(gap, 1, p["shift"], p["angle"] * Math.PI / 180, "attr_keep"),
                "circular" => input.UnionCocircularContoursXld(0.5, 0.1, 0.5, gap, p["radiusTolerance"], p["centerTolerance"], "false", 1),
                _ => input.UnionAdjacentContoursXld(gap, 1, "attr_keep")
            };
            var nativeResult = JlContourCodec.FromNative(merged, token).Select(c => c with { CoordinateFrame = contours[0].CoordinateFrame }).ToArray();
            var pointsAfterNative = nativeResult.Sum(c => c.Points.Count);
            var lengthAfterNative = nativeResult.Sum(c => PolylineLength(c.Points));
            var selfIntNative = nativeResult.Count(c => ContourCanonicalizer.FindSelfIntersection(c.Points, c.IsClosed, token) is not null);
            var holeChangedNative = hadHoleOrParent && nativeResult.Length != contours.Count;
            var diagNative = CoordinateValidation.Diagnostics(type,
                ("mode", mode), ("inputCount", contours.Count), ("count", nativeResult.Length),
                ("pointsBefore", pointsBefore), ("pointsAfter", pointsAfterNative),
                ("lengthBefore", lengthBefore), ("lengthAfter", lengthAfterNative),
                ("selfIntersectingCount", selfIntNative), ("holeRelationshipChanged", holeChangedNative));
            return Result(new()
            {
                ["contours"] = VisionValue.Contours(nativeResult),
                ["count"] = VisionValue.Integer(nativeResult.Length),
                ["inputCount"] = VisionValue.Integer(contours.Count),
                ["mergeCount"] = VisionValue.Integer(Math.Max(0, contours.Count - nativeResult.Length)),
                ["pointsBefore"] = VisionValue.Integer(pointsBefore),
                ["pointsAfter"] = VisionValue.Integer(pointsAfterNative),
                ["pointDelta"] = VisionValue.Integer(pointsAfterNative - pointsBefore),
                ["lengthBefore"] = VisionValue.Double(lengthBefore),
                ["lengthAfter"] = VisionValue.Double(lengthAfterNative),
                ["lengthDelta"] = VisionValue.Double(lengthAfterNative - lengthBefore),
                ["selfIntersectingCount"] = VisionValue.Integer(selfIntNative),
                ["holeRelationshipChanged"] = VisionValue.Boolean(holeChangedNative),
                ["mergeGroupsJson"] = VisionValue.String("[]"),
                ["diagnostics"] = VisionValue.String(diagNative)
            });
        }
        if (contours.Any(c => c.Attributes?.Count > 0))
            throw new ArgumentException("Portable merging requires plain contours without native attributes.");

        var remaining = contours.Select((c, idx) => (
            Points: c.Points.ToList(),
            SourceIds: new List<string> { c.ContourId },
            SourceIndices: new List<int> { idx },
            LengthBefore: PolylineLength(c.Points),
            PointsBefore: c.Points.Count,
            HasHoleRef: c.IsHole || c.ParentIndex >= 0)).ToList();

        var result = new List<VisionContour>();
        var groups = new List<object>();
        var rejectedSelfIntersections = 0;
        var holeRelationshipChanged = false;

        while (remaining.Count > 0)
        {
            var current = remaining[0];
            remaining.RemoveAt(0);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int next = -1;
                bool reverse = false, prepend = false;
                double best = gap;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var other = remaining[i].Points;
                    for (int k = 0; k < 4; k++)
                    {
                        bool front = (k & 1) != 0, end = (k & 2) != 0;
                        double distance = Dist(front ? current.Points[0] : current.Points[^1], end ? other[^1] : other[0]);
                        if (distance > best || !CompatibleEndpoint(current.Points, other, front, end)) continue;

                        if (rejectSelfIntersection)
                        {
                            var candidate = BuildJoined(current.Points, other, front, front != end);
                            if (ContourCanonicalizer.FindSelfIntersection(candidate, isClosed: false, token) is not null)
                            {
                                rejectedSelfIntersections++;
                                continue;
                            }
                        }

                        best = distance; next = i; reverse = front != end; prepend = front;
                    }
                }
                if (next < 0) break;
                var piece = remaining[next];
                remaining.RemoveAt(next);
                if (piece.HasHoleRef || current.HasHoleRef) holeRelationshipChanged = true;
                var piecePoints = piece.Points;
                if (reverse) piecePoints.Reverse();
                if (prepend) current.Points.InsertRange(0, piecePoints); else current.Points.AddRange(piecePoints);
                current.SourceIds.AddRange(piece.SourceIds);
                current.SourceIndices.AddRange(piece.SourceIndices);
                current.LengthBefore += piece.LengthBefore;
                current.PointsBefore += piece.PointsBefore;
                current.HasHoleRef |= piece.HasHoleRef;
            }

            var outContour = PathOf(current.Points, result.Count) with
            {
                ContourId = $"merge-{result.Count}",
                SourceId = string.Join("+", current.SourceIds),
                CoordinateFrame = contours[0].CoordinateFrame,
                PixelOrSubpixel = contours.Any(c => c.PixelOrSubpixel == ContourPrecision.Subpixel)
                    ? ContourPrecision.Subpixel
                    : ContourPrecision.Pixel
            };
            outContour = ContourCanonicalizer.Canonicalize(outContour, outContour.SourceId, outContour.PixelOrSubpixel, null, token);
            var selfInt = ContourCanonicalizer.FindSelfIntersection(outContour.Points, isClosed: false, token) is not null;
            result.Add(outContour);
            groups.Add(new
            {
                outputIndex = outContour.Index,
                outputContourId = outContour.ContourId,
                sourceContourIds = current.SourceIds,
                sourceIndices = current.SourceIndices,
                mode,
                pointCountBefore = current.PointsBefore,
                pointCountAfter = outContour.Points.Count,
                lengthBefore = current.LengthBefore,
                lengthAfter = outContour.Perimeter,
                selfIntersecting = selfInt
            });
        }

        var pointsAfter = result.Sum(c => c.Points.Count);
        var lengthAfter = result.Sum(c => c.Perimeter);
        var selfIntersectingCount = result.Count(c => ContourCanonicalizer.FindSelfIntersection(c.Points, isClosed: false, token) is not null);
        var mergeCount = Math.Max(0, contours.Count - result.Count);
        var mergeGroupsJson = System.Text.Json.JsonSerializer.Serialize(groups);
        var diagnostics = CoordinateValidation.Diagnostics(type,
            ("mode", mode), ("inputCount", contours.Count), ("count", result.Count), ("mergeCount", mergeCount),
            ("pointsBefore", pointsBefore), ("pointsAfter", pointsAfter), ("pointDelta", pointsAfter - pointsBefore),
            ("lengthBefore", lengthBefore), ("lengthAfter", lengthAfter), ("lengthDelta", lengthAfter - lengthBefore),
            ("rejectSelfIntersection", rejectSelfIntersection), ("rejectedSelfIntersections", rejectedSelfIntersections),
            ("selfIntersectingCount", selfIntersectingCount), ("holeRelationshipChanged", holeRelationshipChanged));

        return Result(new()
        {
            ["contours"] = VisionValue.Contours(result),
            ["count"] = VisionValue.Integer(result.Count),
            ["inputCount"] = VisionValue.Integer(contours.Count),
            ["mergeCount"] = VisionValue.Integer(mergeCount),
            ["pointsBefore"] = VisionValue.Integer(pointsBefore),
            ["pointsAfter"] = VisionValue.Integer(pointsAfter),
            ["pointDelta"] = VisionValue.Integer(pointsAfter - pointsBefore),
            ["lengthBefore"] = VisionValue.Double(lengthBefore),
            ["lengthAfter"] = VisionValue.Double(lengthAfter),
            ["lengthDelta"] = VisionValue.Double(lengthAfter - lengthBefore),
            ["selfIntersectingCount"] = VisionValue.Integer(selfIntersectingCount),
            ["holeRelationshipChanged"] = VisionValue.Boolean(holeRelationshipChanged),
            ["mergeGroupsJson"] = VisionValue.String(mergeGroupsJson),
            ["diagnostics"] = VisionValue.String(diagnostics)
        });
    }

    private static List<VisionPoint2D> BuildJoined(List<VisionPoint2D> path, List<VisionPoint2D> other, bool prepend, bool reverse)
    {
        var piece = reverse ? other.AsEnumerable().Reverse().ToList() : new List<VisionPoint2D>(other);
        var joined = new List<VisionPoint2D>(path.Count + piece.Count);
        if (prepend)
        {
            joined.AddRange(piece);
            joined.AddRange(path);
        }
        else
        {
            joined.AddRange(path);
            joined.AddRange(piece);
        }
        return joined;
    }

    private static double PolylineLength(IReadOnlyList<VisionPoint2D> points)
    {
        double length = 0;
        for (int i = 1; i < points.Count; i++)
            length += Dist(points[i - 1], points[i]);
        return length;
    }

    private static double Dist(VisionPoint2D a, VisionPoint2D b) => double.Hypot(a.X - b.X, a.Y - b.Y);

    private bool CompatibleEndpoint(List<VisionPoint2D> a, List<VisionPoint2D> b, bool frontA, bool endB)
    {
        if (mode == "repair") return true;
        if (mode is "directional" or "curvature")
        {
            var ta = EndpointTangent(a, atStart: frontA, outgoing: true);
            var tb = EndpointTangent(b, atStart: !endB, outgoing: false);
            var dot = Math.Clamp(ta.X * tb.X + ta.Y * tb.Y, -1d, 1d);
            var angleDeg = Math.Acos(dot) * 180d / Math.PI;
            if (angleDeg > p["maxEndpointAngleDeg"]) return false;
            if (mode == "directional") return true;

            var ka = EndpointCurvature(a, atStart: frontA);
            var kb = EndpointCurvature(b, atStart: !endB);
            return Math.Abs(ka - kb) <= p["curvatureTolerance"];
        }
        return Compatible(a, b);
    }

    private static VisionPoint2D EndpointTangent(List<VisionPoint2D> pts, bool atStart, bool outgoing)
    {
        double dx, dy;
        if (atStart)
        {
            dx = outgoing ? pts[0].X - pts[1].X : pts[1].X - pts[0].X;
            dy = outgoing ? pts[0].Y - pts[1].Y : pts[1].Y - pts[0].Y;
        }
        else
        {
            dx = outgoing ? pts[^1].X - pts[^2].X : pts[^2].X - pts[^1].X;
            dy = outgoing ? pts[^1].Y - pts[^2].Y : pts[^2].Y - pts[^1].Y;
        }
        var len = Math.Sqrt(dx * dx + dy * dy);
        return len > 1e-12 ? new(dx / len, dy / len) : new(1, 0);
    }

    private static double EndpointCurvature(List<VisionPoint2D> pts, bool atStart)
    {
        if (pts.Count < 3) return 0d;
        var p0 = atStart ? pts[0] : pts[^3];
        var p1 = atStart ? pts[1] : pts[^2];
        var p2 = atStart ? pts[2] : pts[^1];
        var a = Dist(p0, p1);
        var b = Dist(p1, p2);
        var c = Dist(p0, p2);
        var denom = a * b * c;
        if (denom <= 1e-12) return 0d;
        var twiceArea = Math.Abs((p1.X - p0.X) * (p2.Y - p0.Y) - (p1.Y - p0.Y) * (p2.X - p0.X));
        return (2d * twiceArea) / denom;
    }

    private bool Compatible(List<VisionPoint2D> a, List<VisionPoint2D> b)
    {
        if (mode == "repair") return true;
        if (mode == "circular")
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
        SurfaceDetectionAlgorithms.MinEnclosingCircle(points.Select(q=>new Point2f((float)q.X,(float)q.Y)), out Point2f center, out float radius);
        return new(index,points,-1,false,0,length,0,new(x,y,points.Max(q=>q.X)-x,points.Max(q=>q.Y)-y),
            new(center.X,center.Y,radius)) { Closed=false };
    }
}
