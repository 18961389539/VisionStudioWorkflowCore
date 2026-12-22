using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>生成器节点：XLD 轮廓生成（genCircle/genEllipse/…）与参数化/测试轮廓生成。</summary>
public sealed class JLVisionContourGenNode : IVisionNodeExecutor
{
    public string Type => "jlvision.contourGen";

    private static readonly HashSet<string> ManagedGenerators = new(StringComparer.Ordinal)
    {
        "genLine", "genArc", "genPolygon", "genSpiral", "genParametric", "genSamplePoints", "genTestShape"
    };

    private readonly JLVisionContourOpNode inner = new();

    public async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = node.GetString("operator", "genCircle").Trim();
        var angleUnit = node.GetString("angleUnit", "rad").Trim().ToLowerInvariant();
        if (angleUnit is not ("rad" or "deg"))
            throw new InvalidOperationException("jlvision.contourGen angleUnit must be rad or deg.");
        var samplingMode = node.GetString("samplingMode", "auto").Trim().ToLowerInvariant();
        if (samplingMode is not ("auto" or "spacing" or "count"))
            throw new InvalidOperationException("jlvision.contourGen samplingMode must be auto, spacing or count.");
        var samplingSpacing = node.GetDouble("samplingSpacing", 2d);
        if (!double.IsFinite(samplingSpacing) || samplingSpacing <= 0d)
            throw new InvalidOperationException("jlvision.contourGen samplingSpacing must be finite and > 0.");
        var sampleCount = node.GetInt("sampleCount", 64);
        if (sampleCount is < 2 or > 20000)
            throw new InvalidOperationException("jlvision.contourGen sampleCount must be within 2..20000.");
        var seed = node.GetInt("seed", 42);
        var noiseSigma = node.GetDouble("noiseSigma", 0d);
        if (!double.IsFinite(noiseSigma) || noiseSigma < 0d)
            throw new InvalidOperationException("jlvision.contourGen noiseSigma must be finite and >= 0.");

        var coordinateFrame = node.GetString("coordinateFrame", "ImagePixel").Trim();
        var unit = node.GetString("unit", "px").Trim();
        if (string.IsNullOrWhiteSpace(coordinateFrame) || string.IsNullOrWhiteSpace(unit))
            throw new InvalidOperationException("jlvision.contourGen coordinateFrame and unit must be non-empty.");

        if (!ManagedGenerators.Contains(key))
        {
            if (!JlContourOperations.Resolve(key).IgnoresInput)
                throw new InvalidOperationException($"jlvision.contourGen operator '{key}' is not a generator; use jlvision.contourOp instead.");

            var nativeResult = await inner.ExecuteAsync(context, node, cancellationToken);
            var nativeContours = nativeResult.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
            var firstNative = nativeContours.FirstOrDefault();
            var nativeStart = firstNative is { Points.Count: > 0 } ? firstNative.Points[0] : default;
            var nativeEnd = firstNative is { Points.Count: > 0 } ? firstNative.Points[^1] : default;
            var nativeSelfInt = nativeContours.Any(c => ContourCanonicalizer.FindSelfIntersection(c.Points, c.IsClosed, cancellationToken) is not null);
            var nativeParamsJson = JsonSerializer.Serialize(new
            {
                @operator = key,
                angleUnit,
                samplingMode,
                samplingSpacing,
                sampleCount,
                seed,
                noiseSigma,
                coordinateFrame,
                unit
            });
            var outputs = new Dictionary<string, VisionValue>(nativeResult.Outputs)
            {
                ["startPoint"] = VisionValue.Point(nativeStart),
                ["endPoint"] = VisionValue.Point(nativeEnd),
                ["isClosed"] = VisionValue.Boolean(firstNative?.IsClosed ?? true),
                ["isSelfIntersecting"] = VisionValue.Boolean(nativeSelfInt),
                ["generationParamsJson"] = VisionValue.String(nativeParamsJson)
            };
            return new NodeExecutorResult(outputs, nativeResult.Summary, nativeResult.Overlays);
        }

        double ToRad(double v) => angleUnit == "deg" ? v * Math.PI / 180d : v;

        var row = node.GetDouble("row", 0d);
        var column = node.GetDouble("column", 0d);
        var size = node.GetDouble("size", 5d);
        var length1 = node.GetDouble("length1", 10d);
        var phi = ToRad(node.GetDouble("phi", 0d));
        if (!double.IsFinite(row) || !double.IsFinite(column) || !double.IsFinite(size) || size < 0d || !double.IsFinite(length1) || length1 < 0d || !double.IsFinite(phi))
            throw new InvalidOperationException("jlvision.contourGen coordinates and sizes must be finite and nonnegative.");

        var hasExplicitClosed = node.Parameters is not null && node.Parameters.ContainsKey("closed");
        var closed = hasExplicitClosed
            ? node.GetBool("closed", true)
            : key is not ("genLine" or "genArc" or "genSpiral");

        if (closed && samplingMode == "count" && sampleCount < 3)
            throw new InvalidOperationException("jlvision.contourGen closed contour requires sampleCount >= 3.");

        var generatedPolys = new List<(VisionPoint2D[] Points, bool IsHole, int ParentIndex, bool Closed)>();

        switch (key)
        {
            case "genLine":
            {
                var endRow = node.GetDouble("endRow", 0d);
                var endCol = node.GetDouble("endColumn", 50d);
                if (!double.IsFinite(endRow) || !double.IsFinite(endCol))
                    throw new InvalidOperationException("jlvision.contourGen genLine end coordinates must be finite.");
                var len = Math.Sqrt((endCol - column) * (endCol - column) + (endRow - row) * (endRow - row));
                if (len <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genLine requires distinct start and end points (degenerate zero-length line).");
                var n = samplingMode switch
                {
                    "count" => sampleCount,
                    "spacing" => Math.Clamp((int)Math.Ceiling(len / samplingSpacing) + 1, 2, 20000),
                    _ => 2
                };
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = n > 1 ? i / (double)(n - 1) : 0d;
                    pts[i] = new VisionPoint2D(column + t * (endCol - column), row + t * (endRow - row));
                }
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genArc":
            {
                if (size <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genArc requires size (radius) > 0.");
                var a0 = ToRad(node.GetDouble("startAngle", 0d));
                var a1 = ToRad(node.GetDouble("endAngle", Math.PI));
                if (!double.IsFinite(a0) || !double.IsFinite(a1) || Math.Abs(a1 - a0) <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genArc requires non-zero angular sweep (startAngle != endAngle).");
                var arcLen = size * Math.Abs(a1 - a0);
                var n = samplingMode switch
                {
                    "count" => sampleCount,
                    "spacing" => Math.Clamp((int)Math.Ceiling(arcLen / samplingSpacing) + 1, 3, 20000),
                    _ => Math.Clamp((int)Math.Ceiling(arcLen / 2d) + 1, 16, 20000)
                };
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = n > 1 ? i / (double)(n - 1) : 0d;
                    var ang = a0 + t * (a1 - a0) + phi;
                    pts[i] = new VisionPoint2D(column + size * Math.Cos(ang), row + size * Math.Sin(ang));
                }
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genPolygon":
            {
                if (size <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genPolygon requires size (radius) > 0.");
                var sides = node.GetInt("sides", 6);
                if (sides is < 3 or > 1000)
                    throw new InvalidOperationException("jlvision.contourGen genPolygon sides must be within 3..1000.");
                var vertices = new VisionPoint2D[sides];
                for (var i = 0; i < sides; i++)
                {
                    var ang = phi + 2d * Math.PI * i / sides;
                    vertices[i] = new VisionPoint2D(column + size * Math.Cos(ang), row + size * Math.Sin(ang));
                }
                var pts = ApplySampling(vertices, closed, samplingMode, samplingSpacing, sampleCount);
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genSpiral":
            {
                var turns = node.GetDouble("turns", 3d);
                if (!double.IsFinite(turns) || turns <= 0d)
                    throw new InvalidOperationException("jlvision.contourGen genSpiral turns must be finite and > 0.");
                if (size <= 1e-9 && length1 <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genSpiral requires positive radius (size or length1 > 0).");
                var a0 = ToRad(node.GetDouble("startAngle", 0d));
                var sweep = 2d * Math.PI * turns;
                var approxLen = 0.5d * (size + length1) * sweep;
                var n = samplingMode switch
                {
                    "count" => sampleCount,
                    "spacing" => Math.Clamp((int)Math.Ceiling(approxLen / samplingSpacing) + 1, 8, 20000),
                    _ => Math.Clamp((int)Math.Ceiling(turns * 48d) + 1, 24, 20000)
                };
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = n > 1 ? i / (double)(n - 1) : 0d;
                    var r = size + t * (length1 - size);
                    var ang = a0 + phi + t * sweep;
                    pts[i] = new VisionPoint2D(column + r * Math.Cos(ang), row + r * Math.Sin(ang));
                }
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genParametric":
            {
                if (size <= 1e-9 || length1 <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genParametric requires size > 0 and length1 > 0.");
                var pType = node.GetString("parametricType", "lissajous").Trim().ToLowerInvariant();
                if (pType is not ("lissajous" or "rose" or "sine"))
                    throw new InvalidOperationException("jlvision.contourGen parametricType must be lissajous, rose or sine.");
                var freqX = node.GetDouble("freqX", 3d);
                var freqY = node.GetDouble("freqY", 2d);
                if (!double.IsFinite(freqX) || freqX <= 0d || !double.IsFinite(freqY) || freqY <= 0d)
                    throw new InvalidOperationException("jlvision.contourGen freqX and freqY must be finite and > 0.");
                var n = samplingMode == "count" ? sampleCount : 128;
                var cosP = Math.Cos(phi);
                var sinP = Math.Sin(phi);
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = (closed || pType != "sine")
                        ? 2d * Math.PI * i / n
                        : 2d * Math.PI * i / Math.Max(1, n - 1);
                    double lx, ly;
                    if (pType == "lissajous")
                    {
                        lx = size * Math.Sin(freqX * t);
                        ly = length1 * Math.Sin(freqY * t);
                    }
                    else if (pType == "rose")
                    {
                        var r = size * Math.Cos(freqX * t);
                        lx = r * Math.Cos(t);
                        ly = r * Math.Sin(t);
                    }
                    else
                    {
                        lx = (t / (2d * Math.PI) - 0.5d) * 2d * size;
                        ly = length1 * Math.Sin(freqX * t);
                    }
                    pts[i] = new VisionPoint2D(column + lx * cosP - ly * sinP, row + lx * sinP + ly * cosP);
                }
                if (samplingMode == "spacing")
                    pts = ApplySampling(pts, closed && pType != "sine", "spacing", samplingSpacing, sampleCount);
                generatedPolys.Add((pts, false, -1, closed && pType != "sine"));
                break;
            }
            case "genSamplePoints":
            {
                if (size <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genSamplePoints requires size > 0.");
                var n = samplingMode == "count"
                    ? sampleCount
                    : samplingMode == "spacing"
                        ? Math.Clamp((int)Math.Ceiling(2d * Math.PI * size / samplingSpacing), 3, 20000)
                        : 64;
                var rx = size;
                var ry = length1 > 1e-9 ? length1 : size;
                var rng = new Random(seed);
                var cosP = Math.Cos(phi);
                var sinP = Math.Sin(phi);
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = 2d * Math.PI * i / n;
                    var jitter = noiseSigma > 0d ? NextGaussian(rng) * noiseSigma : 0d;
                    var lx = (rx + jitter) * Math.Cos(t);
                    var ly = (ry + jitter) * Math.Sin(t);
                    pts[i] = new VisionPoint2D(column + lx * cosP - ly * sinP, row + lx * sinP + ly * cosP);
                }
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genTestShape":
            {
                if (size <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genTestShape requires size > 0.");
                var pattern = node.GetString("testPattern", "notchedSquare").Trim();
                switch (pattern)
                {
                    case "notchedSquare":
                    {
                        var h = size;
                        var pts = new VisionPoint2D[]
                        {
                            new(column - h, row - h),
                            new(column - h * 0.3, row - h),
                            new(column, row - h * 0.6),
                            new(column + h * 0.3, row - h),
                            new(column + h, row - h),
                            new(column + h, row + h),
                            new(column - h, row + h)
                        };
                        generatedPolys.Add((ApplySampling(pts, closed, samplingMode, samplingSpacing, sampleCount), false, -1, closed));
                        break;
                    }
                    case "chamferedRect":
                    {
                        var hw = size;
                        var hh = length1 > 1e-9 ? length1 : size * 0.6;
                        var c = Math.Min(hw, hh) * 0.25;
                        var pts = new VisionPoint2D[]
                        {
                            new(column - hw + c, row - hh),
                            new(column + hw - c, row - hh),
                            new(column + hw, row - hh + c),
                            new(column + hw, row + hh - c),
                            new(column + hw - c, row + hh),
                            new(column - hw + c, row + hh),
                            new(column - hw, row + hh - c),
                            new(column - hw, row - hh + c)
                        };
                        generatedPolys.Add((ApplySampling(pts, closed, samplingMode, samplingSpacing, sampleCount), false, -1, closed));
                        break;
                    }
                    case "gear":
                    {
                        var teeth = 12;
                        var n = teeth * 4;
                        var pts = new VisionPoint2D[n];
                        var rInner = size * 0.8;
                        var rOuter = size;
                        for (var i = 0; i < n; i++)
                        {
                            var r = (i % 4 is 1 or 2) ? rOuter : rInner;
                            var ang = phi + 2d * Math.PI * i / n;
                            pts[i] = new VisionPoint2D(column + r * Math.Cos(ang), row + r * Math.Sin(ang));
                        }
                        generatedPolys.Add((ApplySampling(pts, closed, samplingMode, samplingSpacing, sampleCount), false, -1, closed));
                        break;
                    }
                    case "bowTie":
                    {
                        var h = size;
                        var pts = new VisionPoint2D[]
                        {
                            new(column - h, row - h),
                            new(column + h, row + h),
                            new(column + h, row - h),
                            new(column - h, row + h)
                        };
                        generatedPolys.Add((pts, false, -1, closed));
                        break;
                    }
                    case "concentricRing":
                    {
                        var rOuter = size;
                        var rInner = length1 > 1e-9 && length1 < size ? length1 : size * 0.5;
                        var n = samplingMode == "count" ? sampleCount : 48;
                        var outerPts = Enumerable.Range(0, n)
                            .Select(i => 2d * Math.PI * i / n)
                            .Select(a => new VisionPoint2D(column + rOuter * Math.Cos(a), row + rOuter * Math.Sin(a)))
                            .ToArray();
                        var innerPts = Enumerable.Range(0, n)
                            .Select(i => -2d * Math.PI * i / n)
                            .Select(a => new VisionPoint2D(column + rInner * Math.Cos(a), row + rInner * Math.Sin(a)))
                            .ToArray();
                        generatedPolys.Add((outerPts, false, -1, true));
                        generatedPolys.Add((innerPts, true, 0, true));
                        break;
                    }
                    default:
                        throw new InvalidOperationException("jlvision.contourGen testPattern must be notchedSquare, chamferedRect, gear, bowTie or concentricRing.");
                }
                break;
            }
        }

        if (noiseSigma > 0d && key != "genSamplePoints")
        {
            var rng = new Random(seed);
            for (var pIdx = 0; pIdx < generatedPolys.Count; pIdx++)
            {
                var poly = generatedPolys[pIdx];
                var noisy = poly.Points
                    .Select(pt => new VisionPoint2D(pt.X + NextGaussian(rng) * noiseSigma, pt.Y + NextGaussian(rng) * noiseSigma))
                    .ToArray();
                generatedPolys[pIdx] = (noisy, poly.IsHole, poly.ParentIndex, poly.Closed);
            }
        }

        var contours = new List<VisionContour>(generatedPolys.Count);
        for (var i = 0; i < generatedPolys.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (pts, isHole, parentIndex, isClosed) = generatedPolys[i];
            var perimeter = 0d;
            for (var k = 1; k < pts.Length; k++)
                perimeter += Math.Sqrt((pts[k].X - pts[k - 1].X) * (pts[k].X - pts[k - 1].X) + (pts[k].Y - pts[k - 1].Y) * (pts[k].Y - pts[k - 1].Y));
            if (isClosed && pts.Length > 2)
                perimeter += Math.Sqrt((pts[0].X - pts[^1].X) * (pts[0].X - pts[^1].X) + (pts[0].Y - pts[^1].Y) * (pts[0].Y - pts[^1].Y));
            var area = isClosed && pts.Length >= 3 ? Math.Abs(ContourCanonicalizer.ComputeSignedArea(pts)) : 0d;
            var minX = pts.Min(p => p.X);
            var minY = pts.Min(p => p.Y);
            var maxX = pts.Max(p => p.X);
            var maxY = pts.Max(p => p.Y);
            var rawContour = new VisionContour(
                i,
                pts,
                parentIndex,
                isHole,
                area,
                perimeter,
                perimeter > 1e-9 ? Math.Min(1d, 4d * Math.PI * area / (perimeter * perimeter)) : 0d,
                new VisionRectangle2D(minX, minY, maxX - minX, maxY - minY),
                new VisionCircle((minX + maxX) / 2d, (minY + maxY) / 2d, Math.Max(maxX - minX, maxY - minY) / 2d))
            {
                ContourId = $"{node.Id}:contour-{i}",
                ParentId = parentIndex >= 0 ? $"{node.Id}:contour-{parentIndex}" : null,
                SourceId = node.Id,
                Closed = isClosed,
                IsClosed = isClosed,
                CoordinateFrame = coordinateFrame,
                Unit = unit,
                PixelOrSubpixel = ContourPrecision.Subpixel
            };
            contours.Add(ContourCanonicalizer.Canonicalize(rawContour, node.Id, ContourPrecision.Subpixel, cancellationToken: cancellationToken));
        }

        var first = contours[0];
        var isSelfIntersecting = contours.Any(c => ContourCanonicalizer.FindSelfIntersection(c.Points, c.IsClosed, cancellationToken) is not null);
        var totalPoints = contours.Sum(c => c.Points.Count);
        var generationParamsJson = JsonSerializer.Serialize(new
        {
            @operator = key,
            row,
            column,
            size,
            length1,
            phiRad = phi,
            angleUnit,
            closed = first.IsClosed,
            samplingMode,
            samplingSpacing,
            sampleCount,
            seed,
            noiseSigma,
            coordinateFrame,
            unit
        });
        var diagnostics = CoordinateValidation.Diagnostics(Type,
            ("operator", key), ("count", contours.Count), ("pointCount", totalPoints),
            ("closed", first.IsClosed), ("angleUnit", angleUnit), ("samplingMode", samplingMode),
            ("seed", seed), ("noiseSigma", noiseSigma), ("isSelfIntersecting", isSelfIntersecting),
            ("coordinateFrame", coordinateFrame), ("unit", unit));

        var overlayMat = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(0));
        var overlayImage = VisionImage.Own(overlayMat);
        var overlays = contours.Select((c, idx) => new VisionOverlay(
            $"gen-{idx}",
            VisionOverlayType.Contour,
            Points: (c.IsClosed ? c.Points.Append(c.Points[0]) : c.Points).Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray())).ToArray();

        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours(contours),
                ["overlay"] = VisionValue.Image(overlayImage),
                ["count"] = VisionValue.Integer(contours.Count),
                ["pointCount"] = VisionValue.Integer(totalPoints),
                ["operator"] = VisionValue.String(key),
                ["startPoint"] = VisionValue.Point(first.Points[0]),
                ["endPoint"] = VisionValue.Point(first.Points[^1]),
                ["isClosed"] = VisionValue.Boolean(first.IsClosed),
                ["isSelfIntersecting"] = VisionValue.Boolean(isSelfIntersecting),
                ["generationParamsJson"] = VisionValue.String(generationParamsJson),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["operator"] = key,
                ["count"] = contours.Count,
                ["pointCount"] = totalPoints,
                ["closed"] = first.IsClosed,
                ["isSelfIntersecting"] = isSelfIntersecting,
                ["coordinateFrame"] = coordinateFrame,
                ["unit"] = unit,
                ["algorithmBackend"] = "managed",
                ["diagnostics"] = diagnostics
            },
            overlays);
    }

    private static double NextGaussian(Random rng)
    {
        var u1 = Math.Max(1e-12, 1d - rng.NextDouble());
        var u2 = 1d - rng.NextDouble();
        return Math.Sqrt(-2d * Math.Log(u1)) * Math.Sin(2d * Math.PI * u2);
    }

    private static VisionPoint2D[] ApplySampling(VisionPoint2D[] points, bool closed, string samplingMode, double spacing, int targetCount)
    {
        if (samplingMode == "auto" || points.Length < 2) return points;
        var segPts = closed ? points.Append(points[0]).ToArray() : points;
        var cum = new double[segPts.Length];
        for (var i = 1; i < segPts.Length; i++)
            cum[i] = cum[i - 1] + Math.Sqrt((segPts[i].X - segPts[i - 1].X) * (segPts[i].X - segPts[i - 1].X) + (segPts[i].Y - segPts[i - 1].Y) * (segPts[i].Y - segPts[i - 1].Y));
        var total = cum[^1];
        if (total <= 1e-12) return points;

        var count = samplingMode == "count"
            ? targetCount
            : Math.Clamp((int)Math.Ceiling(total / spacing) + (closed ? 0 : 1), closed ? 3 : 2, 20000);
        var result = new VisionPoint2D[count];
        var segIdx = 0;
        var denom = closed ? count : Math.Max(1, count - 1);
        for (var i = 0; i < count; i++)
        {
            var s = total * i / denom;
            while (segIdx + 1 < cum.Length - 1 && cum[segIdx + 1] < s)
                segIdx++;
            var segLen = cum[segIdx + 1] - cum[segIdx];
            var t = segLen > 1e-12 ? Math.Clamp((s - cum[segIdx]) / segLen, 0d, 1d) : 0d;
            result[i] = new VisionPoint2D(segPts[segIdx].X + t * (segPts[segIdx + 1].X - segPts[segIdx].X),
                segPts[segIdx].Y + t * (segPts[segIdx + 1].Y - segPts[segIdx].Y));
        }
        return result;
    }
}
