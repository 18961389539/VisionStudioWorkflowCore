using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class SkeletonWidthNode : IVisionNodeExecutor
{
    public string Type => "measure.skeletonWidth";

    private sealed record SkeletonSample(
        int BranchId,
        double ArcLength,
        double X,
        double Y,
        double Nx,
        double Ny,
        double WidthPx,
        double WidthScaled,
        bool Valid,
        string? InvalidReason);

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var region = context.Require<VisionRegion>("region");
        if (region.Width <= 0 || region.Height <= 0 || region.Components.Count == 0)
            throw new InvalidOperationException("measure.skeletonWidth requires a non-empty region.");

        var grayImage = context.TryGetValue("image", out var imgVal) && imgVal.Value is VisionImage vi && !vi.Mat.Empty()
            ? vi : null;

        var scale = context.TryGetValue("scale", out var scVal) && scVal.Value is double scValD
            ? scValD
            : node.GetDouble("scale", 1.0);
        if (!double.IsFinite(scale) || scale <= 0)
            throw new InvalidOperationException("measure.skeletonWidth scale must be positive and finite.");

        var step = node.GetDouble("step", 1.0);
        if (!double.IsFinite(step) || step < 0.5 || step > 50.0)
            throw new InvalidOperationException("measure.skeletonWidth step must be in [0.5, 50].");

        var branchPolicy = node.GetString("branchPolicy", "excludeJunctions").Trim().ToLowerInvariant();
        if (branchPolicy is not ("excludejunctions" or "split" or "prune"))
            throw new InvalidOperationException("measure.skeletonWidth branchPolicy must be excludeJunctions, split, or prune.");

        var minWidth = node.GetDouble("minWidth", 0.0);
        var maxWidth = node.GetDouble("maxWidth", 0.0);
        if (!double.IsFinite(minWidth) || minWidth < 0 || !double.IsFinite(maxWidth) || maxWidth < 0 || (maxWidth > 0 && maxWidth < minWidth))
            throw new InvalidOperationException("measure.skeletonWidth minWidth/maxWidth must satisfy 0 <= minWidth <= maxWidth.");

        var endTrimPx = node.GetDouble("endTrimPx", 1.5);
        var junctionRadiusPx = node.GetDouble("junctionRadiusPx", 2.5);
        var subpixelRequested = node.GetBool("subpixelEdge", true);
        var hasGray = grayImage is not null;
        var subpixelRefined = hasGray && subpixelRequested;
        var measurementKind = subpixelRefined ? "grayscale-subpixel-normal" : "binary-geometric-estimate";

        var w = region.Width;
        var h = region.Height;
        var binary = RasterizeRegion(region, w, h);
        var skel = ThinZhangSuen(binary, w, h, cancellationToken);

        using var distMap = VisionStudio.Algorithms.OpenCv.Measurement.SkeletonWidthHelpers.BuildDistanceMap(binary, w, h);
        Mat? grayFloat = null;
        Mat? ownedGray = null;
        try
        {
            if (subpixelRefined && grayImage is not null)
            {
                grayFloat = PreprocessImageHelpers.ToGrayFloat32(grayImage.Mat, out _, out ownedGray, null);
            }

            // Extract skeleton graph: endpoints (deg==1), junctions (deg>=3), and paths
            var (paths, junctions) = ExtractSkeletonPaths(skel, w, h);

            var samples = new List<SkeletonSample>();
            var overlays = new List<VisionOverlay>();
            var outOfTolSegments = new List<object>();

            for (var bIdx = 0; bIdx < paths.Count; bIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = paths[bIdx];
                if (path.Count < 3) continue;

                // Compute cumulative arc length
                var arc = new double[path.Count];
                for (var i = 1; i < path.Count; i++)
                {
                    arc[i] = arc[i - 1] + Math.Sqrt(Math.Pow(path[i].X - path[i - 1].X, 2) + Math.Pow(path[i].Y - path[i - 1].Y, 2));
                }
                var totalLen = arc[^1];
                if (totalLen < 2.0) continue;

                var segStartArc = (double?)null;
                var segEndArc = 0.0;

                for (var s = 0.0; s <= totalLen + 1e-9; s += step)
                {
                    var targetArc = Math.Min(s, totalLen);
                    var idx = Array.BinarySearch(arc, targetArc);
                    if (idx < 0) idx = Math.Clamp(~idx, 0, path.Count - 1);

                    var pt = path[idx];
                    var nearEnd = targetArc < endTrimPx || (totalLen - targetArc) < endTrimPx;
                    var nearJunction = junctions.Any(j => Math.Sqrt(Math.Pow(pt.X - j.X, 2) + Math.Pow(pt.Y - j.Y, 2)) <= junctionRadiusPx);

                    // Local curve tangent via window around idx
                    var i0 = Math.Max(0, idx - 3);
                    var i1 = Math.Min(path.Count - 1, idx + 3);
                    double tx = path[i1].X - path[i0].X;
                    double ty = path[i1].Y - path[i0].Y;
                    var tLen = Math.Sqrt(tx * tx + ty * ty);
                    if (tLen < 1e-6)
                    {
                        samples.Add(new SkeletonSample(bIdx, targetArc, pt.X, pt.Y, 0, 0, 0, 0, false, "degenerate-tangent"));
                        continue;
                    }
                    tx /= tLen;
                    ty /= tLen;
                    var nx = -ty;
                    var ny = tx;

                    if (nearEnd)
                    {
                        samples.Add(new SkeletonSample(bIdx, targetArc, pt.X, pt.Y, nx, ny, 0, 0, false, "endpoint"));
                        CloseOutOfTolSegment(bIdx, ref segStartArc, segEndArc, outOfTolSegments);
                        continue;
                    }
                    if (nearJunction && branchPolicy != "split")
                    {
                        samples.Add(new SkeletonSample(bIdx, targetArc, pt.X, pt.Y, nx, ny, 0, 0, false, "junction"));
                        CloseOutOfTolSegment(bIdx, ref segStartArc, segEndArc, outOfTolSegments);
                        continue;
                    }

                    // Intersect normal with binary boundary (and check for holes / multi-crossings)
                    var dtRadius = distMap.At<float>((int)Math.Round(pt.Y), (int)Math.Round(pt.X));
                    var maxRay = Math.Max(16.0, dtRadius * 2.5 + 8.0);
                    var posHit = CastToBoundary(binary, w, h, pt.X, pt.Y, nx, ny, maxRay, out var posMulti);
                    var negHit = CastToBoundary(binary, w, h, pt.X, pt.Y, -nx, -ny, maxRay, out var negMulti);

                    if (!posHit.HasValue || !negHit.HasValue || posMulti || negMulti)
                    {
                        var reason = (posMulti || negMulti) ? "normal-crosses-hole" : "no-boundary-intersection";
                        samples.Add(new SkeletonSample(bIdx, targetArc, pt.X, pt.Y, nx, ny, 0, 0, false, reason));
                        CloseOutOfTolSegment(bIdx, ref segStartArc, segEndArc, outOfTolSegments);
                        continue;
                    }

                    double dPos = posHit.Value;
                    double dNeg = negHit.Value;

                    if (subpixelRefined && grayFloat is not null)
                    {
                        if (TryRefineSubpixelEdge(grayFloat, pt.X, pt.Y, nx, ny, dPos, out var refinedPos))
                            dPos = refinedPos;
                        if (TryRefineSubpixelEdge(grayFloat, pt.X, pt.Y, -nx, -ny, dNeg, out var refinedNeg))
                            dNeg = refinedNeg;
                    }

                    var widthPx = dPos + dNeg;
                    var widthScaled = widthPx * scale;
                    samples.Add(new SkeletonSample(bIdx, targetArc, pt.X, pt.Y, nx, ny, widthPx, widthScaled, true, null));

                    var inTol = (minWidth <= 0 || widthScaled >= minWidth) && (maxWidth <= 0 || widthScaled <= maxWidth);
                    if (!inTol)
                    {
                        segStartArc ??= targetArc;
                        segEndArc = targetArc;
                    }
                    else
                    {
                        CloseOutOfTolSegment(bIdx, ref segStartArc, segEndArc, outOfTolSegments);
                    }

                    if (overlays.Count < 256)
                    {
                        overlays.Add(new VisionOverlay(
                            Id: $"skel-n-{bIdx}-{overlays.Count}",
                            Type: VisionOverlayType.Line,
                            X: pt.X - nx * dNeg,
                            Y: pt.Y - ny * dNeg,
                            X2: pt.X + nx * dPos,
                            Y2: pt.Y + ny * dPos,
                            Stroke: inTol ? "#52c41a" : "#ff4d4f",
                            StrokeWidth: 1));
                    }
                }

                CloseOutOfTolSegment(bIdx, ref segStartArc, segEndArc, outOfTolSegments);
            }

            var validSamples = samples.Where(s => s.Valid).ToArray();
            var validRatio = samples.Count > 0 ? (double)validSamples.Length / samples.Count : 0.0;
            var narrowest = validSamples.Length > 0 ? validSamples.MinBy(s => s.WidthScaled) : null;
            var minW = narrowest?.WidthScaled ?? 0.0;
            var minPt = narrowest is not null ? new VisionPoint2D(narrowest.X, narrowest.Y) : new VisionPoint2D(0, 0);

            var widthProfileJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                measurementKind,
                subpixelRefined,
                scale,
                step,
                branchPolicy,
                validRatio,
                minWidth = minW,
                branchCount = paths.Count,
                samples
            });

            var outOfTolJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                items = outOfTolSegments
            });

            var diag = CoordinateValidation.Diagnostics(
                Type,
                ("measurementKind", measurementKind),
                ("subpixelRefined", subpixelRefined),
                ("validRatio", validRatio),
                ("sampleCount", samples.Count),
                ("validCount", validSamples.Length),
                ("minWidth", minW),
                ("branchCount", paths.Count),
                ("junctionCount", junctions.Count),
                ("outOfTolSegmentCount", outOfTolSegments.Count));

            var outputs = new Dictionary<string, VisionValue>
            {
                ["widthProfileJson"] = VisionValue.String(widthProfileJson),
                ["validRatio"] = VisionValue.Double(validRatio),
                ["minWidth"] = VisionValue.Double(minW),
                ["minWidthPoint"] = VisionValue.Point(minPt),
                ["outOfToleranceSegmentsJson"] = VisionValue.String(outOfTolJson),
                ["branchCount"] = VisionValue.Integer(paths.Count),
                ["measurementKind"] = VisionValue.String(measurementKind),
                ["diagnostics"] = VisionValue.String(diag)
            };

            var summary = new Dictionary<string, object?>
            {
                ["measurementKind"] = measurementKind,
                ["subpixelRefined"] = subpixelRefined,
                ["validRatio"] = validRatio,
                ["minWidth"] = minW,
                ["branchCount"] = paths.Count,
                ["outOfTolSegmentCount"] = outOfTolSegments.Count
            };

            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
        }
        finally
        {
            ownedGray?.Dispose();
        }
    }

    private static void CloseOutOfTolSegment(int branchId, ref double? startArc, double endArc, List<object> segments)
    {
        if (startArc.HasValue)
        {
            segments.Add(new { branchId, startArc = startArc.Value, endArc });
            startArc = null;
        }
    }

    private static byte[] RasterizeRegion(VisionRegion region, int w, int h)
    {
        var bin = new byte[w * h];
        foreach (var comp in region.Components)
        {
            foreach (var run in comp.Runs)
            {
                if (run.Row < 0 || run.Row >= h) continue;
                var c0 = Math.Max(0, run.StartColumn);
                var c1 = Math.Min(w - 1, run.EndColumn);
                var rowOffset = run.Row * w;
                for (var c = c0; c <= c1; c++) bin[rowOffset + c] = 1;
            }
        }
        return bin;
    }

    private static byte[] ThinZhangSuen(byte[] binary, int w, int h, CancellationToken ct)
    {
        var cur = (byte[])binary.Clone();
        var toClear = new List<int>();
        bool changed;
        do
        {
            ct.ThrowIfCancellationRequested();
            changed = false;
            for (var step = 0; step < 2; step++)
            {
                toClear.Clear();
                for (var y = 1; y < h - 1; y++)
                {
                    for (var x = 1; x < w - 1; x++)
                    {
                        var idx = y * w + x;
                        if (cur[idx] == 0) continue;
                        var p2 = cur[(y - 1) * w + x];
                        var p3 = cur[(y - 1) * w + (x + 1)];
                        var p4 = cur[y * w + (x + 1)];
                        var p5 = cur[(y + 1) * w + (x + 1)];
                        var p6 = cur[(y + 1) * w + x];
                        var p7 = cur[(y + 1) * w + (x - 1)];
                        var p8 = cur[y * w + (x - 1)];
                        var p9 = cur[(y - 1) * w + (x - 1)];

                        var b = p2 + p3 + p4 + p5 + p6 + p7 + p8 + p9;
                        if (b is < 2 or > 6) continue;

                        var a = (p2 == 0 && p3 == 1 ? 1 : 0) +
                                (p3 == 0 && p4 == 1 ? 1 : 0) +
                                (p4 == 0 && p5 == 1 ? 1 : 0) +
                                (p5 == 0 && p6 == 1 ? 1 : 0) +
                                (p6 == 0 && p7 == 1 ? 1 : 0) +
                                (p7 == 0 && p8 == 1 ? 1 : 0) +
                                (p8 == 0 && p9 == 1 ? 1 : 0) +
                                (p9 == 0 && p2 == 1 ? 1 : 0);
                        if (a != 1) continue;

                        if (step == 0)
                        {
                            if (p2 * p4 * p6 != 0 || p4 * p6 * p8 != 0) continue;
                        }
                        else
                        {
                            if (p2 * p4 * p8 != 0 || p2 * p6 * p8 != 0) continue;
                        }
                        toClear.Add(idx);
                    }
                }
                if (toClear.Count > 0)
                {
                    changed = true;
                    foreach (var idx in toClear) cur[idx] = 0;
                }
            }
        } while (changed);
        return cur;
    }

    private static (List<List<Point2d>> Paths, List<Point2d> Junctions) ExtractSkeletonPaths(byte[] skel, int w, int h)
    {
        var neighbors = new List<int>[w * h];
        var junctions = new List<Point2d>();
        var nodes = new HashSet<int>();

        for (var y = 1; y < h - 1; y++)
        {
            for (var x = 1; x < w - 1; x++)
            {
                var idx = y * w + x;
                if (skel[idx] == 0) continue;
                var list = new List<int>(4);
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        var nIdx = (y + dy) * w + (x + dx);
                        if (skel[nIdx] != 0) list.Add(nIdx);
                    }
                }
                neighbors[idx] = list;
                if (list.Count >= 3)
                {
                    junctions.Add(new Point2d(x, y));
                    nodes.Add(idx);
                }
                else if (list.Count == 1)
                {
                    nodes.Add(idx);
                }
            }
        }

        var visitedEdges = new HashSet<(int, int)>();
        var paths = new List<List<Point2d>>();

        void TraceFrom(int start, int firstNext)
        {
            var path = new List<Point2d> { new(start % w, start / w) };
            var prev = start;
            var cur = firstNext;
            visitedEdges.Add((Math.Min(prev, cur), Math.Max(prev, cur)));

            while (true)
            {
                path.Add(new Point2d(cur % w, cur / w));
                if (nodes.Contains(cur) || cur == start) break;
                var nexts = neighbors[cur];
                if (nexts is null) break;
                var next = nexts.FirstOrDefault(n => n != prev && !visitedEdges.Contains((Math.Min(cur, n), Math.Max(cur, n))));
                if (next == 0 && skel[0] == 0) break;
                visitedEdges.Add((Math.Min(cur, next), Math.Max(cur, next)));
                prev = cur;
                cur = next;
            }
            paths.Add(path);
        }

        foreach (var start in nodes)
        {
            var nexts = neighbors[start];
            if (nexts is null) continue;
            foreach (var n in nexts)
            {
                if (!visitedEdges.Contains((Math.Min(start, n), Math.Max(start, n))))
                    TraceFrom(start, n);
            }
        }

        return (paths, junctions);
    }

    private static double? CastToBoundary(byte[] bin, int w, int h, double x0, double y0, double dx, double dy, double maxDist, out bool multiCrossing)
    {
        multiCrossing = false;
        const double ds = 0.25;
        double? firstExit = null;
        var exited = false;

        for (var t = 0.0; t <= maxDist; t += ds)
        {
            var ix = (int)Math.Round(x0 + dx * t);
            var iy = (int)Math.Round(y0 + dy * t);
            var inside = ix >= 0 && ix < w && iy >= 0 && iy < h && bin[iy * w + ix] != 0;
            if (!exited && !inside)
            {
                firstExit = Math.Max(0.0, t - ds * 0.5);
                exited = true;
            }
            else if (exited && inside)
            {
                multiCrossing = true;
                break;
            }
        }
        return firstExit;
    }

    private static bool TryRefineSubpixelEdge(Mat grayFloat, double x0, double y0, double dx, double dy, double approxDist, out double refinedDist)
    {
        refinedDist = approxDist;
        var w = grayFloat.Cols;
        var h = grayFloat.Rows;
        var start = Math.Max(0.0, approxDist - 3.0);
        var end = approxDist + 3.0;
        const double step = 0.25;

        var samples = new List<(double T, double Val)>();
        for (var t = start; t <= end + 1e-9; t += step)
        {
            var sx = x0 + dx * t;
            var sy = y0 + dy * t;
            if (sx < 1 || sx >= w - 2 || sy < 1 || sy >= h - 2) continue;
            var val = SampleBilinear(grayFloat, sx, sy);
            samples.Add((t, val));
        }
        if (samples.Count < 5) return false;

        var grads = new double[samples.Count];
        var bestIdx = -1;
        var bestGrad = 0.0;
        for (var i = 1; i < samples.Count - 1; i++)
        {
            var g = Math.Abs(samples[i + 1].Val - samples[i - 1].Val);
            grads[i] = g;
            if (g > bestGrad)
            {
                bestGrad = g;
                bestIdx = i;
            }
        }
        if (bestIdx <= 1 || bestIdx >= samples.Count - 2 || bestGrad < 1e-3) return false;

        // Gradient-weighted centroid over +/- 1.0 px around peak eliminates tie-breaking bias on flat ramps.
        var wSum = 0.0;
        var wtSum = 0.0;
        var iStart = Math.Max(1, bestIdx - 4);
        var iEnd = Math.Min(samples.Count - 2, bestIdx + 4);
        for (var i = iStart; i <= iEnd; i++)
        {
            var g = grads[i];
            if (g < bestGrad * 0.25) continue;
            wSum += g;
            wtSum += g * samples[i].T;
        }
        if (wSum <= 1e-6) return false;
        refinedDist = wtSum / wSum;
        return true;
    }

    private static double SampleBilinear(Mat grayFloat, double x, double y)
    {
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var fx = x - x0;
        var fy = y - y0;
        var v00 = grayFloat.At<float>(y0, x0);
        var v10 = grayFloat.At<float>(y0, x0 + 1);
        var v01 = grayFloat.At<float>(y0 + 1, x0);
        var v11 = grayFloat.At<float>(y0 + 1, x0 + 1);
        return (v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy;
    }
}
