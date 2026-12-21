using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record DxfParsedEntity(
    string EntityType,
    string Layer,
    IReadOnlyList<VisionPoint2D> Points,
    bool IsClosed);

internal sealed record DxfParseResult(
    bool IsEmpty,
    string FileHash,
    string DxfVersion,
    string DetectedUnit,
    IReadOnlyList<DxfParsedEntity> Entities,
    IReadOnlyDictionary<string, int> UnsupportedEntityCounts,
    int DuplicateEntityCount,
    int TotalChunksRead);

internal static class DxfStreamingParser
{
    private sealed class RawEntity
    {
        public string Type { get; set; } = string.Empty;
        public string Layer { get; set; } = "0";
        public string BlockName { get; set; } = string.Empty;
        public List<(int Code, string Value)> Pairs { get; } = [];
    }

    private sealed class BlockDef
    {
        public string Name { get; set; } = string.Empty;
        public double BaseX { get; set; }
        public double BaseY { get; set; }
        public List<RawEntity> Entities { get; } = [];
    }

    public static DxfParseResult Parse(
        string path,
        HashSet<string>? layerFilter,
        bool expandBlocks,
        int splineSamplesPerSpan,
        double arcStepDeg,
        int chunkSize,
        CancellationToken ct)
    {
        var empty = true;
        var dxfVersion = "unknown";
        var detectedUnit = "unknown";
        var blocks = new Dictionary<string, BlockDef>(StringComparer.OrdinalIgnoreCase);
        var topEntities = new List<RawEntity>();
        var unsupportedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);

        var lineNumber = 0;
        var groupSeen = false;
        var commentSeen = false;
        var eofSeen = false;
        var currentGroup = 0;
        var pairsInChunk = 0;
        var totalChunks = 0;

        var currentSection = string.Empty;
        var awaitingSectionName = false;
        var headerVar = string.Empty;

        BlockDef? currentBlock = null;
        RawEntity? currentEntity = null;
        RawEntity? activePolyline = null;
        var inVertexList = false;

        void FlushEntity(RawEntity? ent)
        {
            if (ent is null || string.IsNullOrEmpty(ent.Type)) return;
            if (currentSection == "BLOCKS" && currentBlock is not null)
                currentBlock.Entities.Add(ent);
            else if (currentSection == "ENTITIES")
                topEntities.Add(ent);
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            sha.AppendData(bytes);

            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            empty = false;
            if (commentSeen) { commentSeen = false; continue; }

            if (!groupSeen)
            {
                if (!int.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out currentGroup) || currentGroup is < 0 or > 1071)
                    throw JLVisionDxfOperations.DxfCorrupt($"invalid group code at line {lineNumber}");
                if (currentGroup == 999) { commentSeen = true; continue; }
                groupSeen = true;
                if (currentGroup == 0 && eofSeen)
                    throw JLVisionDxfOperations.DxfCorrupt("content follows EOF");
            }
            else
            {
                groupSeen = false;
                var val = line.Trim();
                pairsInChunk++;
                if (pairsInChunk >= chunkSize)
                {
                    pairsInChunk = 0;
                    totalChunks++;
                    ct.ThrowIfCancellationRequested();
                }

                if (currentGroup == 0)
                {
                    if (val == "EOF")
                    {
                        FlushEntity(activePolyline);
                        activePolyline = null;
                        FlushEntity(currentEntity);
                        currentEntity = null;
                        eofSeen = true;
                        continue;
                    }
                    if (val == "SECTION")
                    {
                        awaitingSectionName = true;
                        continue;
                    }
                    if (val == "ENDSEC")
                    {
                        FlushEntity(activePolyline);
                        activePolyline = null;
                        FlushEntity(currentEntity);
                        currentEntity = null;
                        currentSection = string.Empty;
                        continue;
                    }

                    if (currentSection == "BLOCKS")
                    {
                        if (val == "BLOCK")
                        {
                            FlushEntity(activePolyline);
                            activePolyline = null;
                            FlushEntity(currentEntity);
                            currentEntity = null;
                            currentBlock = new BlockDef();
                            continue;
                        }
                        if (val == "ENDBLK")
                        {
                            FlushEntity(activePolyline);
                            activePolyline = null;
                            FlushEntity(currentEntity);
                            currentEntity = null;
                            if (currentBlock is not null && !string.IsNullOrWhiteSpace(currentBlock.Name))
                                blocks[currentBlock.Name] = currentBlock;
                            currentBlock = null;
                            continue;
                        }
                    }

                    if (currentSection is "ENTITIES" or "BLOCKS")
                    {
                        if (val == "VERTEX" && activePolyline is not null)
                        {
                            inVertexList = true;
                            activePolyline.Pairs.Add((0, "VERTEX"));
                            continue;
                        }
                        if (val == "SEQEND" && activePolyline is not null)
                        {
                            inVertexList = false;
                            FlushEntity(activePolyline);
                            activePolyline = null;
                            continue;
                        }

                        FlushEntity(currentEntity);
                        currentEntity = null;

                        if (val == "POLYLINE")
                        {
                            activePolyline = new RawEntity { Type = "POLYLINE" };
                            inVertexList = false;
                        }
                        else
                        {
                            currentEntity = new RawEntity { Type = val };
                        }
                    }
                }
                else
                {
                    if (awaitingSectionName && currentGroup == 2)
                    {
                        currentSection = val.ToUpperInvariant();
                        awaitingSectionName = false;
                        continue;
                    }

                    if (currentSection == "HEADER")
                    {
                        if (currentGroup == 9)
                        {
                            headerVar = val.ToUpperInvariant();
                        }
                        else if (headerVar == "$ACADVER" && currentGroup == 1)
                        {
                            dxfVersion = val;
                        }
                        else if (headerVar == "$INSUNITS" && currentGroup == 70 && int.TryParse(val, out var insUnits))
                        {
                            detectedUnit = insUnits switch
                            {
                                1 => "inch",
                                4 => "mm",
                                5 => "cm",
                                6 => "m",
                                13 => "um",
                                0 => "unitless",
                                _ => $"code-{insUnits}"
                            };
                        }
                    }
                    else if (currentSection == "BLOCKS" && currentBlock is not null && currentEntity is null && activePolyline is null)
                    {
                        if (currentGroup == 2) currentBlock.Name = val;
                        else if (currentGroup == 10 && TryDouble(val, out var bx)) currentBlock.BaseX = bx;
                        else if (currentGroup == 20 && TryDouble(val, out var by)) currentBlock.BaseY = by;
                    }
                    else
                    {
                        var target = inVertexList || activePolyline is not null ? activePolyline : currentEntity;
                        if (target is not null)
                        {
                            if (currentGroup == 8 && !inVertexList) target.Layer = val;
                            else if (currentGroup == 2 && target.Type == "INSERT") target.BlockName = val;
                            target.Pairs.Add((currentGroup, val));
                        }
                    }
                }
            }
        }

        if (groupSeen || commentSeen) throw JLVisionDxfOperations.DxfCorrupt("dangling group code");
        if (!empty && !eofSeen) throw JLVisionDxfOperations.DxfCorrupt("missing EOF record");
        if (pairsInChunk > 0) totalChunks++;

        var fileHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        if (empty)
            return new DxfParseResult(true, fileHash, dxfVersion, detectedUnit, [], unsupportedCounts, 0, totalChunks);

        var parsed = new List<DxfParsedEntity>();
        ExpandAndConvert(topEntities, blocks, layerFilter, expandBlocks, splineSamplesPerSpan, arcStepDeg,
            tx: 0, ty: 0, sx: 1, sy: 1, rotRad: 0, depth: 0, parsed, unsupportedCounts, ct);

        // Deduplicate identical entities
        var deduped = new List<DxfParsedEntity>(parsed.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var dupCount = 0;
        foreach (var ent in parsed)
        {
            if (ent.Points.Count < 2) continue;
            var p0 = ent.Points[0];
            var pMid = ent.Points[ent.Points.Count / 2];
            var pLast = ent.Points[^1];
            var sig = $"{ent.EntityType}|{ent.IsClosed}|{ent.Points.Count}|{Math.Round(p0.X, 4)},{Math.Round(p0.Y, 4)}|{Math.Round(pMid.X, 4)},{Math.Round(pMid.Y, 4)}|{Math.Round(pLast.X, 4)},{Math.Round(pLast.Y, 4)}";
            if (!seen.Add(sig))
            {
                dupCount++;
                continue;
            }
            deduped.Add(ent);
        }

        return new DxfParseResult(false, fileHash, dxfVersion, detectedUnit, deduped, unsupportedCounts, dupCount, totalChunks);
    }

    private static void ExpandAndConvert(
        List<RawEntity> rawEntities,
        Dictionary<string, BlockDef> blocks,
        HashSet<string>? layerFilter,
        bool expandBlocks,
        int splineSamplesPerSpan,
        double arcStepDeg,
        double tx,
        double ty,
        double sx,
        double sy,
        double rotRad,
        int depth,
        List<DxfParsedEntity> output,
        Dictionary<string, int> unsupportedCounts,
        CancellationToken ct)
    {
        if (depth > 8) return;
        var cosR = Math.Cos(rotRad);
        var sinR = Math.Sin(rotRad);
        VisionPoint2D Transform(double x, double y)
        {
            var lx = x * sx;
            var ly = y * sy;
            return new VisionPoint2D(tx + lx * cosR - ly * sinR, ty + lx * sinR + ly * cosR);
        }

        foreach (var raw in rawEntities)
        {
            ct.ThrowIfCancellationRequested();
            if (raw.Type == "INSERT")
            {
                if (!expandBlocks || !blocks.TryGetValue(raw.BlockName, out var block))
                {
                    if (!expandBlocks)
                        unsupportedCounts["INSERT"] = unsupportedCounts.GetValueOrDefault("INSERT") + 1;
                    continue;
                }
                double ix = 0, iy = 0, isx = 1, isy = 1, irot = 0;
                foreach (var (code, val) in raw.Pairs)
                {
                    if (code == 10 && TryDouble(val, out var v10)) ix = v10;
                    else if (code == 20 && TryDouble(val, out var v20)) iy = v20;
                    else if (code == 41 && TryDouble(val, out var v41)) isx = v41;
                    else if (code == 42 && TryDouble(val, out var v42)) isy = v42;
                    else if (code == 50 && TryDouble(val, out var v50)) irot = v50 * Math.PI / 180d;
                }
                var origin = Transform(ix - block.BaseX * isx, iy - block.BaseY * isy);
                ExpandAndConvert(block.Entities, blocks, layerFilter, expandBlocks, splineSamplesPerSpan, arcStepDeg,
                    origin.X, origin.Y, sx * isx, sy * isy, rotRad + irot, depth + 1, output, unsupportedCounts, ct);
                continue;
            }

            if (layerFilter is { Count: > 0 } && !layerFilter.Contains(raw.Layer))
                continue;

            switch (raw.Type)
            {
                case "LINE":
                {
                    double x1 = 0, y1 = 0, x2 = 0, y2 = 0;
                    foreach (var (code, val) in raw.Pairs)
                    {
                        if (code == 10 && TryDouble(val, out var v10)) x1 = v10;
                        else if (code == 20 && TryDouble(val, out var v20)) y1 = v20;
                        else if (code == 11 && TryDouble(val, out var v11)) x2 = v11;
                        else if (code == 21 && TryDouble(val, out var v21)) y2 = v21;
                    }
                    output.Add(new("LINE", raw.Layer, [Transform(x1, y1), Transform(x2, y2)], false));
                    break;
                }
                case "CIRCLE":
                {
                    double cx = 0, cy = 0, r = 0;
                    foreach (var (code, val) in raw.Pairs)
                    {
                        if (code == 10 && TryDouble(val, out var v10)) cx = v10;
                        else if (code == 20 && TryDouble(val, out var v20)) cy = v20;
                        else if (code == 40 && TryDouble(val, out var v40)) r = v40;
                    }
                    if (r > 1e-9)
                    {
                        var steps = Math.Clamp((int)Math.Ceiling(360d / arcStepDeg), 12, 2000);
                        var pts = new VisionPoint2D[steps];
                        for (var i = 0; i < steps; i++)
                        {
                            var a = 2d * Math.PI * i / steps;
                            pts[i] = Transform(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
                        }
                        output.Add(new("CIRCLE", raw.Layer, pts, true));
                    }
                    break;
                }
                case "ARC":
                {
                    double cx = 0, cy = 0, r = 0, a0 = 0, a1 = 360;
                    foreach (var (code, val) in raw.Pairs)
                    {
                        if (code == 10 && TryDouble(val, out var v10)) cx = v10;
                        else if (code == 20 && TryDouble(val, out var v20)) cy = v20;
                        else if (code == 40 && TryDouble(val, out var v40)) r = v40;
                        else if (code == 50 && TryDouble(val, out var v50)) a0 = v50;
                        else if (code == 51 && TryDouble(val, out var v51)) a1 = v51;
                    }
                    if (r > 1e-9)
                    {
                        var sweep = a1 - a0;
                        if (sweep <= 0d) sweep += 360d;
                        var steps = Math.Clamp((int)Math.Ceiling(sweep / arcStepDeg) + 1, 3, 2000);
                        var pts = new VisionPoint2D[steps];
                        for (var i = 0; i < steps; i++)
                        {
                            var a = (a0 + sweep * i / (steps - 1)) * Math.PI / 180d;
                            pts[i] = Transform(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
                        }
                        output.Add(new("ARC", raw.Layer, pts, false));
                    }
                    break;
                }
                case "LWPOLYLINE":
                case "POLYLINE":
                {
                    var flags = 0;
                    var verts = new List<(double X, double Y, double Bulge)>();
                    double? curX = null, curY = null;
                    double curBulge = 0;
                    foreach (var (code, val) in raw.Pairs)
                    {
                        if (code == 70 && int.TryParse(val, out var f)) flags = f;
                        else if (code == 10 && TryDouble(val, out var vx))
                        {
                            if (curX.HasValue && curY.HasValue)
                            {
                                verts.Add((curX.Value, curY.Value, curBulge));
                                curBulge = 0;
                            }
                            curX = vx;
                            curY = null;
                        }
                        else if (code == 20 && TryDouble(val, out var vy))
                        {
                            curY = vy;
                        }
                        else if (code == 42 && TryDouble(val, out var b))
                        {
                            curBulge = b;
                        }
                    }
                    if (curX.HasValue && curY.HasValue)
                        verts.Add((curX.Value, curY.Value, curBulge));

                    var isClosed = (flags & 1) != 0;
                    if (verts.Count >= 2)
                    {
                        var pts = new List<VisionPoint2D>();
                        var segCount = isClosed ? verts.Count : verts.Count - 1;
                        for (var i = 0; i < segCount; i++)
                        {
                            var v0 = verts[i];
                            var v1 = verts[(i + 1) % verts.Count];
                            pts.Add(Transform(v0.X, v0.Y));
                            if (Math.Abs(v0.Bulge) > 1e-6)
                            {
                                var theta = 4d * Math.Atan(Math.Abs(v0.Bulge));
                                var bulgeSteps = Math.Clamp((int)Math.Ceiling((theta * 180d / Math.PI) / arcStepDeg), 2, 128);
                                var dx = v1.X - v0.X;
                                var dy = v1.Y - v0.Y;
                                var chord = Math.Sqrt(dx * dx + dy * dy);
                                if (chord > 1e-9)
                                {
                                    var r = chord / (2d * Math.Sin(theta / 2d));
                                    var sagitta = v0.Bulge * chord / 2d;
                                    var mx = 0.5d * (v0.X + v1.X);
                                    var my = 0.5d * (v0.Y + v1.Y);
                                    var nx = -dy / chord;
                                    var ny = dx / chord;
                                    var hDist = Math.Sqrt(Math.Max(0d, r * r - (chord * chord / 4d))) * (v0.Bulge >= 0 ? 1d : -1d);
                                    var cx = mx + nx * (Math.Abs(v0.Bulge) <= 1 ? hDist : -hDist);
                                    var cy = my + ny * (Math.Abs(v0.Bulge) <= 1 ? hDist : -hDist);
                                    var startA = Math.Atan2(v0.Y - cy, v0.X - cx);
                                    var signedSweep = v0.Bulge >= 0 ? theta : -theta;
                                    for (var s = 1; s < bulgeSteps; s++)
                                    {
                                        var ang = startA + signedSweep * s / bulgeSteps;
                                        pts.Add(Transform(cx + r * Math.Cos(ang), cy + r * Math.Sin(ang)));
                                    }
                                }
                            }
                        }
                        if (!isClosed)
                            pts.Add(Transform(verts[^1].X, verts[^1].Y));
                        output.Add(new(raw.Type, raw.Layer, pts, isClosed));
                    }
                    break;
                }
                case "SPLINE":
                {
                    var flags = 0;
                    var degree = 3;
                    var knots = new List<double>();
                    var ctrlPts = new List<VisionPoint2D>();
                    var weights = new List<double>();
                    double? cx = null;
                    foreach (var (code, val) in raw.Pairs)
                    {
                        if (code == 70 && int.TryParse(val, out var f)) flags = f;
                        else if (code == 71 && int.TryParse(val, out var deg)) degree = Math.Clamp(deg, 1, 7);
                        else if (code == 40 && TryDouble(val, out var k)) knots.Add(k);
                        else if (code == 41 && TryDouble(val, out var w)) weights.Add(w);
                        else if (code == 10 && TryDouble(val, out var x)) cx = x;
                        else if (code == 20 && TryDouble(val, out var y) && cx.HasValue)
                        {
                            ctrlPts.Add(new VisionPoint2D(cx.Value, y));
                            cx = null;
                        }
                    }
                    var isClosed = (flags & 1) != 0;
                    if (ctrlPts.Count >= 2)
                    {
                        var evaluated = EvaluateBSpline(ctrlPts, knots, weights, degree, splineSamplesPerSpan);
                        var transformed = evaluated.Select(p => Transform(p.X, p.Y)).ToArray();
                        output.Add(new("SPLINE", raw.Layer, transformed, isClosed));
                    }
                    break;
                }
                default:
                {
                    unsupportedCounts[raw.Type] = unsupportedCounts.GetValueOrDefault(raw.Type) + 1;
                    break;
                }
            }
        }
    }

    private static List<VisionPoint2D> EvaluateBSpline(
        List<VisionPoint2D> ctrlPts,
        List<double> knots,
        List<double> weights,
        int degree,
        int samplesPerSpan)
    {
        var n = ctrlPts.Count;
        var p = Math.Min(degree, n - 1);
        if (knots.Count != n + p + 1)
        {
            // Fallback uniform clamped knot vector if malformed
            knots = new List<double>(n + p + 1);
            for (var i = 0; i < n + p + 1; i++)
            {
                if (i <= p) knots.Add(0d);
                else if (i >= n) knots.Add(n - p);
                else knots.Add(i - p);
            }
        }
        var hasWeights = weights.Count == n && weights.All(w => w > 0d);
        var uStart = knots[p];
        var uEnd = knots[n];
        if (uEnd <= uStart) return ctrlPts;

        var spanCount = Math.Max(1, n - p);
        var totalSamples = Math.Clamp(spanCount * samplesPerSpan, 8, 10000);
        var result = new List<VisionPoint2D>(totalSamples + 1);

        for (var s = 0; s <= totalSamples; s++)
        {
            var u = s == totalSamples ? uEnd - 1e-12 : uStart + (uEnd - uStart) * s / totalSamples;
            var span = FindKnotSpan(n, p, u, knots);
            var basis = BasisFunctions(span, u, p, knots);
            double x = 0, y = 0, wSum = 0;
            for (var j = 0; j <= p; j++)
            {
                var idx = Math.Clamp(span - p + j, 0, n - 1);
                var w = hasWeights ? weights[idx] : 1d;
                var bw = basis[j] * w;
                x += bw * ctrlPts[idx].X;
                y += bw * ctrlPts[idx].Y;
                wSum += bw;
            }
            if (wSum > 1e-12)
                result.Add(new VisionPoint2D(x / wSum, y / wSum));
        }
        return result;
    }

    private static int FindKnotSpan(int n, int p, double u, List<double> knots)
    {
        if (u >= knots[n]) return n - 1;
        if (u <= knots[p]) return p;
        var low = p;
        var high = n;
        var mid = (low + high) / 2;
        while (u < knots[mid] || u >= knots[mid + 1])
        {
            if (u < knots[mid]) high = mid;
            else low = mid;
            mid = (low + high) / 2;
        }
        return mid;
    }

    private static double[] BasisFunctions(int span, double u, int p, List<double> knots)
    {
        var N = new double[p + 1];
        var left = new double[p + 1];
        var right = new double[p + 1];
        N[0] = 1.0;
        for (var j = 1; j <= p; j++)
        {
            left[j] = u - knots[span + 1 - j];
            right[j] = knots[span + j] - u;
            var saved = 0.0;
            for (var r = 0; r < j; r++)
            {
                var denom = right[r + 1] + left[j - r];
                var temp = Math.Abs(denom) > 1e-12 ? N[r] / denom : 0d;
                N[r] = saved + right[r + 1] * temp;
                saved = left[j - r] * temp;
            }
            N[j] = saved;
        }
        return N;
    }

    private static bool TryDouble(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);
}
