using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 缺陷聚类（defect.cluster，2026-12-18 契约升级）。
///
/// 把挨在一起的斑点并成一个缺陷：聚类前 300 个斑点是 300 条 NG，聚类后是 2 条划痕，
/// 人工复判量差两个数量级。升级点：
/// 1) 多特征距离：位置 / 面积 / 颜色 / 纹理 / 形状（color/texture 走可选 featuresJson）；
/// 2) 三种算法：connected（连通域，默认，历史口径）/ dbscan / hierarchical；
/// 3) 防误合并：特征门限 + 面积比 + 同类要求，相邻独立缺陷不会被“距离近”强行并簇；
/// 4) 输出簇边界、簇内数量、簇间距、聚类前后数量变化。
///
/// 设计取舍：
/// - connected 模式仍用外接矩形间隙 ≤ linkDistance（不是圆心距），保证长划痕不被拆开；
///   新算法与多特征门限叠加在这一口径之上，旧配方默认行为不变。
/// - 合并面积/周长取成员之和，簇圆度只作粗筛；要精确轮廓请回 region/contour。
/// </summary>
public sealed class DefectClusterNode : IVisionNodeExecutor
{
    public string Type => "defect.cluster";

    private static readonly JsonSerializerOptions JsonText = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record FeatureVector(
        int Index,
        double CentroidX, double CentroidY,
        double X, double Y, double Width, double Height,
        double Area, double Aspect, double Circularity,
        double[]? Color, double[]? Texture);

    /// <summary>成对可合并判定（含 out 距离与拒绝原因），供三种聚类算法共用。</summary>
    private delegate bool LinkPredicate(int i, int j, out double distance, out string? rejectReason);

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        // 历史参数 linkDistancePx 保留；mergeDistancePx 为新名，两者取显式设置者，缺省 5。
        var linkDistance = node.GetDouble("linkDistancePx", node.GetDouble("mergeDistancePx", 5));
        if (!double.IsFinite(linkDistance) || linkDistance is < 0 or > 10000)
            throw new InvalidOperationException("defect.cluster linkDistancePx must be finite within 0..10000.");
        var mergeDistance = node.GetDouble("mergeDistancePx", linkDistance);
        if (!double.IsFinite(mergeDistance) || mergeDistance is < 0 or > 10000)
            throw new InvalidOperationException("defect.cluster mergeDistancePx must be finite within 0..10000.");

        var clusterMode = (node.GetString("clusterMode", "connected") ?? "connected").Trim().ToLowerInvariant();
        if (clusterMode is not ("connected" or "dbscan" or "hierarchical"))
            throw new InvalidOperationException("defect.cluster clusterMode must be connected, dbscan or hierarchical.");

        var distanceMetric = (node.GetString("distanceMetric", "boundingBoxGap") ?? "boundingBoxGap").Trim().ToLowerInvariant();
        if (distanceMetric is not ("boundingboxgap" or "centroid" or "hybrid"))
            throw new InvalidOperationException("defect.cluster distanceMetric must be boundingBoxGap, centroid or hybrid.");
        if (distanceMetric == "boundingboxgap") distanceMetric = "boundingBoxGap";

        // 多特征权重：0 表示该特征不参与距离；默认只用位置（与旧口径一致）。
        var positionWeight = node.GetDouble("positionWeight", 1.0);
        var areaWeight = node.GetDouble("areaWeight", 0.0);
        var colorWeight = node.GetDouble("colorWeight", 0.0);
        var textureWeight = node.GetDouble("textureWeight", 0.0);
        var shapeWeight = node.GetDouble("shapeWeight", 0.0);
        foreach (var (name, value) in new[] { ("positionWeight", positionWeight), ("areaWeight", areaWeight), ("colorWeight", colorWeight), ("textureWeight", textureWeight), ("shapeWeight", shapeWeight) })
            if (!double.IsFinite(value) || value is < 0 or > 10)
                throw new InvalidOperationException($"defect.cluster {name} must be within 0..10.");

        // 防误合并门限：任一启用特征超差即拒绝合并，即使几何距离很近。
        var maxAreaRatio = node.GetDouble("maxAreaRatio", 0);          // 0=关；例如 5 表示大面积/小面积 ≤5
        var colorTolerance = node.GetDouble("colorTolerance", 0);      // 0=关
        var textureTolerance = node.GetDouble("textureTolerance", 0);
        var shapeTolerance = node.GetDouble("shapeTolerance", 0);
        var requireSameClass = node.GetBool("requireSameClass", false);
        var minClusterSize = node.GetInt("minClusterSize", 1);
        var minClusterArea = node.GetDouble("minClusterArea", 0);
        if (minClusterSize is < 1 or > 10000)
            throw new InvalidOperationException("defect.cluster minClusterSize must be within 1..10000.");
        if (!double.IsFinite(minClusterArea) || minClusterArea < 0)
            throw new InvalidOperationException("defect.cluster minClusterArea must be >= 0.");

        var maxDetections = node.GetInt("maxDetections", 5000);
        if (maxDetections is < 1 or > 50000)
            throw new InvalidOperationException("defect.cluster maxDetections must be within 1..50000.");
        var maxCandidatePairs = node.GetInt("maxCandidatePairs", 1_000_000);
        if (maxCandidatePairs is < 1000 or > 100_000_000)
            throw new InvalidOperationException("defect.cluster maxCandidatePairs must be within 1000..100000000.");
        var maxMembers = node.GetInt("maxMembers", 0);
        var maxSpan = node.GetDouble("maxSpanPx", 0);
        var limitPolicy = (node.GetString("limitPolicy", "fail") ?? "fail").Trim().ToLowerInvariant();
        if (maxMembers is < 0 or > 50000) throw new InvalidOperationException("defect.cluster maxMembers must be within 0..50000 (0 = unbounded).");
        if (!double.IsFinite(maxSpan) || maxSpan is < 0 or > 1e9) throw new InvalidOperationException("defect.cluster maxSpanPx must be within 0..1e9 (0 = unbounded).");
        if (limitPolicy is not ("fail" or "split")) throw new InvalidOperationException("defect.cluster limitPolicy must be fail or split.");

        // DBSCAN / hierarchical 专属参数。
        var minPts = node.GetInt("minPts", 2);
        if (minPts is < 1 or > 100) throw new InvalidOperationException("defect.cluster minPts must be within 1..100.");
        var linkage = (node.GetString("linkage", "single") ?? "single").Trim().ToLowerInvariant();
        if (linkage is not ("single" or "complete" or "average"))
            throw new InvalidOperationException("defect.cluster linkage must be single, complete or average.");

        var input = context.Require<IReadOnlyList<VisionDetection>>("detections");
        if (input.Count > maxDetections)
            throw new InvalidOperationException(
                $"defect.cluster received {input.Count} detections above maxDetections={maxDetections}; cluster upstream or raise the limit.");

        var features = BuildFeatures(input, context, node);
        long candidatePairs = 0;
        long rejectedByGuard = 0;

        // 成对距离/可合并判定。
        bool CanLink(int i, int j, out double distance, out string? rejectReason)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++candidatePairs > maxCandidatePairs)
                throw new InvalidOperationException(
                    $"defect.cluster stage=candidate-pair-budget: inputCount={input.Count}, candidatePairs={candidatePairs}, maxCandidatePairs={maxCandidatePairs}, mergeDistancePx={mergeDistance}.");

            distance = PairDistance(features[i], features[j], distanceMetric);
            rejectReason = null;

            // 几何距离门限：connected/dbscan 用 mergeDistance；hierarchical 不在建树时卡距离，而在剪枝时卡。
            if ((clusterMode is "connected" or "dbscan") && distance > mergeDistance)
            {
                rejectReason = "distance-above-merge-distance";
                return false;
            }

            // 防误合并：相邻但特征差异大的独立缺陷不得并簇。
            if (maxAreaRatio > 0)
            {
                var ratio = Math.Max(features[i].Area, features[j].Area) / Math.Max(1e-9, Math.Min(features[i].Area, features[j].Area));
                if (ratio > maxAreaRatio)
                {
                    rejectedByGuard++;
                    rejectReason = $"area-ratio-exceeds-maxAreaRatio:{ratio:0.##}>{maxAreaRatio:0.##}";
                    return false;
                }
            }
            if (requireSameClass
                && input[i].ClassId is { } ci && input[j].ClassId is { } cj
                && ci != cj)
            {
                rejectedByGuard++;
                rejectReason = "class-mismatch";
                return false;
            }
            if (colorTolerance > 0 && features[i].Color is not null && features[j].Color is not null)
            {
                var d = VectorDistance(features[i].Color!, features[j].Color!);
                if (d > colorTolerance)
                {
                    rejectedByGuard++;
                    rejectReason = $"color-distance:{d:0.####}>{colorTolerance:0.####}";
                    return false;
                }
            }
            if (textureTolerance > 0 && features[i].Texture is not null && features[j].Texture is not null)
            {
                var d = VectorDistance(features[i].Texture!, features[j].Texture!);
                if (d > textureTolerance)
                {
                    rejectedByGuard++;
                    rejectReason = $"texture-distance:{d:0.####}>{textureTolerance:0.####}";
                    return false;
                }
            }
            if (shapeTolerance > 0)
            {
                var d = ShapeDistance(features[i], features[j]);
                if (d > shapeTolerance)
                {
                    rejectedByGuard++;
                    rejectReason = $"shape-distance:{d:0.####}>{shapeTolerance:0.####}";
                    return false;
                }
            }
            return true;
        }

        List<List<int>> boundedGroups = clusterMode switch
        {
            "dbscan" => ClusterDbscan(features, CanLink, minPts, cancellationToken),
            "hierarchical" => ClusterHierarchical(features, CanLink, mergeDistance, linkage, cancellationToken),
            _ => ClusterConnected(features, CanLink, linkDistance, distanceMetric, cancellationToken)
        };

        // minClusterSize / minClusterArea：过小的簇拆回单例（不静默丢弃）。
        var undersizedSplit = 0;
        var expanded = new List<List<int>>();
        foreach (var group in boundedGroups)
        {
            if (group.Count >= minClusterSize && (minClusterArea <= 0 || group.Sum(i => input[i].Area) >= minClusterArea))
            {
                expanded.Add(group);
                continue;
            }
            undersizedSplit++;
            foreach (var member in group) expanded.Add([member]);
        }
        boundedGroups = expanded;

        // maxMembers / maxSpan 上限（fail 或 split）。
        var splitCount = 0;
        var bounded2 = new List<List<int>>();
        foreach (var group in boundedGroups)
        {
            var groupMinX = group.Min(i => input[i].BoundingBox.X);
            var groupMinY = group.Min(i => input[i].BoundingBox.Y);
            var groupMaxX = group.Max(i => input[i].BoundingBox.X + input[i].BoundingBox.Width);
            var groupMaxY = group.Max(i => input[i].BoundingBox.Y + input[i].BoundingBox.Height);
            var oversized = maxMembers > 0 && group.Count > maxMembers
                || maxSpan > 0 && Math.Max(groupMaxX - groupMinX, groupMaxY - groupMinY) > maxSpan;
            if (!oversized) { bounded2.Add(group); continue; }
            if (limitPolicy == "fail")
                throw new InvalidOperationException($"defect.cluster cluster exceeds maxMembers={maxMembers} or maxSpanPx={maxSpan}; set limitPolicy=split to bound it.");
            splitCount++;
            var chunk = new List<int>();
            void Flush() { if (chunk.Count > 0) { bounded2.Add(chunk.OrderBy(i => i).ToList()); chunk = []; } }
            foreach (var member in group.OrderBy(i => input[i].BoundingBox.X).ThenBy(i => input[i].BoundingBox.Y).ThenBy(i => i))
            {
                if (maxSpan > 0 && Math.Max(input[member].Width, input[member].Height) > maxSpan)
                    throw new InvalidOperationException($"defect.cluster detection {member} alone exceeds maxSpanPx={maxSpan}.");
                chunk.Add(member);
                var minX = chunk.Min(i => input[i].BoundingBox.X);
                var minY = chunk.Min(i => input[i].BoundingBox.Y);
                var maxX = chunk.Max(i => input[i].BoundingBox.X + input[i].BoundingBox.Width);
                var maxY = chunk.Max(i => input[i].BoundingBox.Y + input[i].BoundingBox.Height);
                if (maxMembers > 0 && chunk.Count > maxMembers || maxSpan > 0 && Math.Max(maxX - minX, maxY - minY) > maxSpan)
                {
                    chunk.RemoveAt(chunk.Count - 1); Flush(); chunk.Add(member);
                }
            }
            Flush();
        }
        boundedGroups = bounded2;

        // 规范顺序：成员按源索引升序，簇按包围盒排序，保证输入置换后结果稳定。
        for (var i = 0; i < boundedGroups.Count; i++) boundedGroups[i] = boundedGroups[i].OrderBy(member => member).ToList();
        boundedGroups.Sort((left, right) =>
        {
            static (double X, double Y, double Right, double Bottom) Bounds(List<int> group, IReadOnlyList<VisionDetection> source)
                => (group.Min(i => source[i].BoundingBox.X), group.Min(i => source[i].BoundingBox.Y),
                    group.Max(i => source[i].BoundingBox.X + source[i].BoundingBox.Width),
                    group.Max(i => source[i].BoundingBox.Y + source[i].BoundingBox.Height));
            var a = Bounds(left, input); var b = Bounds(right, input);
            var compare = a.X.CompareTo(b.X);
            if (compare != 0) return compare;
            compare = a.Y.CompareTo(b.Y);
            if (compare != 0) return compare;
            compare = a.Right.CompareTo(b.Right);
            if (compare != 0) return compare;
            compare = a.Bottom.CompareTo(b.Bottom);
            return compare != 0 ? compare : left[0].CompareTo(right[0]);
        });

        var merged = new List<VisionDetection>(boundedGroups.Count);
        var clusterTrace = new List<object>();
        var memberCounts = new List<long>();
        var bounds = new List<object>();
        foreach (var members in boundedGroups)
        {
            var minX = members.Min(i => input[i].BoundingBox.X);
            var minY = members.Min(i => input[i].BoundingBox.Y);
            var maxX = members.Max(i => input[i].BoundingBox.X + input[i].BoundingBox.Width);
            var maxY = members.Max(i => input[i].BoundingBox.Y + input[i].BoundingBox.Height);
            var width = maxX - minX;
            var height = maxY - minY;
            var area = members.Sum(i => input[i].Area);
            var perimeter = members.Sum(i => input[i].Perimeter);
            var circularity = perimeter > 0 && area > 0 ? 4 * Math.PI * area / (perimeter * perimeter) : 0;
            var confidence = members.Max(i => input[i].Confidence ?? 0);
            var hasConfidence = members.Any(i => input[i].Confidence is not null);
            var classIds = members.Select(i => input[i].ClassId).Distinct().ToArray();
            var classId = classIds.Length == 1 ? classIds[0] : null;

            merged.Add(new VisionDetection(
                merged.Count, minX, minY, width, height, area, perimeter, circularity,
                new VisionCircle(minX + width / 2, minY + height / 2, Math.Sqrt(width * width + height * height) / 2),
                new VisionRectangle2D(minX, minY, width, height),
                hasConfidence ? confidence : null,
                classId));
            memberCounts.Add(members.Count);
            var boundary = new { x = minX, y = minY, width, height };
            bounds.Add(boundary);
            clusterTrace.Add(new
            {
                index = merged.Count - 1,
                memberCount = members.Count,
                memberIndices = members,
                memberClassIds = classIds,
                mixedClass = classIds.Length > 1,
                classId,
                boundingBox = boundary,
                area,
                perimeter
            });
        }

        // 簇间距：相邻簇包围盒间隙 + 质心距，最小/最大/均值。
        var interClusterGaps = new List<double>();
        var centroidDistances = new List<double>();
        for (var i = 0; i < merged.Count; i++)
        {
            for (var j = i + 1; j < merged.Count; j++)
            {
                interClusterGaps.Add(RectGap(merged[i], merged[j]));
                var dx = (merged[i].X + merged[i].Width / 2) - (merged[j].X + merged[j].Width / 2);
                var dy = (merged[i].Y + merged[i].Height / 2) - (merged[j].Y + merged[j].Height / 2);
                centroidDistances.Add(Math.Sqrt(dx * dx + dy * dy));
            }
        }
        var minInter = interClusterGaps.Count == 0 ? 0d : interClusterGaps.Min();
        var maxInter = interClusterGaps.Count == 0 ? 0d : interClusterGaps.Max();
        var meanInter = interClusterGaps.Count == 0 ? 0d : interClusterGaps.Average();

        var inputCount = input.Count;
        var outputCount = merged.Count;
        var countReduction = inputCount - outputCount;
        var largest = merged.Count == 0 ? 0d : merged.Max(d => d.Area);
        var meanMemberCount = memberCounts.Count == 0 ? 0d : memberCounts.Average();

        var clustersJson = JsonSerializer.Serialize(clusterTrace, JsonText);
        var memberCountsJson = JsonSerializer.Serialize(memberCounts, JsonText);
        var boundsJson = JsonSerializer.Serialize(bounds, JsonText);
        var interDistanceJson = JsonSerializer.Serialize(new
        {
            metric = "boundingBoxGap+centroid",
            pairCount = interClusterGaps.Count,
            minGap = minInter,
            maxGap = maxInter,
            meanGap = meanInter,
            minCentroidDistance = centroidDistances.Count == 0 ? 0d : centroidDistances.Min(),
            maxCentroidDistance = centroidDistances.Count == 0 ? 0d : centroidDistances.Max()
        }, JsonText);

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("inputCount", inputCount),
            ("outputCount", outputCount),
            ("clusterCount", outputCount),
            ("countReduction", countReduction),
            ("countChanged", inputCount != outputCount),
            ("clusterMode", clusterMode),
            ("distanceMetric", distanceMetric),
            ("mergeDistancePx", mergeDistance),
            ("linkDistancePx", linkDistance),
            ("positionWeight", positionWeight),
            ("areaWeight", areaWeight),
            ("colorWeight", colorWeight),
            ("textureWeight", textureWeight),
            ("shapeWeight", shapeWeight),
            ("maxAreaRatio", maxAreaRatio),
            ("requireSameClass", requireSameClass),
            ("minClusterSize", minClusterSize),
            ("minClusterArea", minClusterArea),
            ("undersizedSplitCount", undersizedSplit),
            ("rejectedByFeatureGuard", rejectedByGuard),
            ("minPts", minPts),
            ("linkage", linkage),
            ("largestArea", largest),
            ("meanMemberCount", meanMemberCount),
            ("minInterClusterGap", minInter),
            ("maxInterClusterGap", maxInter),
            ("meanInterClusterGap", meanInter),
            ("maxMembers", maxMembers),
            ("maxSpanPx", maxSpan),
            ("limitPolicy", limitPolicy),
            ("splitClusterCount", splitCount),
            ("candidatePairs", candidatePairs),
            ("maxCandidatePairs", maxCandidatePairs),
            ("ordering", "members=source-index; clusters=bounding-box/min-member"),
            ("clusters", clustersJson));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["detections"] = VisionValue.Detections(merged),
                ["count"] = VisionValue.Integer(outputCount),
                ["inputCount"] = VisionValue.Integer(inputCount),
                ["outputCount"] = VisionValue.Integer(outputCount),
                ["mergedCount"] = VisionValue.Integer(countReduction),
                ["countReduction"] = VisionValue.Integer(countReduction),
                ["countChanged"] = VisionValue.Boolean(inputCount != outputCount),
                ["memberCount"] = VisionValue.Integer(memberCounts.Sum()),
                ["meanMemberCount"] = VisionValue.Double(meanMemberCount),
                ["maxMemberCount"] = VisionValue.Integer(memberCounts.Count == 0 ? 0 : memberCounts.Max()),
                ["largestArea"] = VisionValue.Double(largest),
                ["minInterClusterDistance"] = VisionValue.Double(minInter),
                ["maxInterClusterDistance"] = VisionValue.Double(maxInter),
                ["meanInterClusterDistance"] = VisionValue.Double(meanInter),
                ["clustersJson"] = VisionValue.String(clustersJson),
                ["memberCountsJson"] = VisionValue.String(memberCountsJson),
                ["clusterBoundsJson"] = VisionValue.String(boundsJson),
                ["interClusterDistancesJson"] = VisionValue.String(interDistanceJson),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["inputCount"] = inputCount,
                ["outputCount"] = outputCount,
                ["clusterCount"] = outputCount,
                ["countReduction"] = countReduction,
                ["countChanged"] = inputCount != outputCount,
                ["mergedCount"] = countReduction,
                ["clusterMode"] = clusterMode,
                ["distanceMetric"] = distanceMetric,
                ["mergeDistancePx"] = mergeDistance,
                ["linkDistancePx"] = linkDistance,
                ["minClusterSize"] = minClusterSize,
                ["minClusterArea"] = minClusterArea,
                ["undersizedSplitCount"] = undersizedSplit,
                ["rejectedByFeatureGuard"] = rejectedByGuard,
                ["meanMemberCount"] = meanMemberCount,
                ["minInterClusterGap"] = minInter,
                ["maxInterClusterGap"] = maxInter,
                ["meanInterClusterGap"] = meanInter,
                ["maxMembers"] = maxMembers,
                ["maxSpanPx"] = maxSpan,
                ["limitPolicy"] = limitPolicy,
                ["splitClusterCount"] = splitCount,
                ["candidatePairs"] = candidatePairs,
                ["maxCandidatePairs"] = maxCandidatePairs,
                ["clustersJson"] = clustersJson,
                ["memberCountsJson"] = memberCountsJson,
                ["clusterBoundsJson"] = boundsJson,
                ["interClusterDistancesJson"] = interDistanceJson,
                ["diagnostics"] = diagnostics
            }));
    }

    private static List<FeatureVector> BuildFeatures(
        IReadOnlyList<VisionDetection> input, NodeExecutionContext context, NodeDefinition node)
    {
        Dictionary<int, (double[]? Color, double[]? Texture)> extras = [];
        string? featuresRaw = null;
        if (context.TryGetValue("featuresJson", out var port) && port.Value is string portText && !string.IsNullOrWhiteSpace(portText))
            featuresRaw = portText;
        else
        {
            var param = node.GetString("featuresJson", "") ?? "";
            if (!string.IsNullOrWhiteSpace(param)) featuresRaw = param;
        }
        if (!string.IsNullOrWhiteSpace(featuresRaw))
        {
            try
            {
                using var doc = JsonDocument.Parse(featuresRaw!);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (!item.TryGetProperty("detectionIndex", out var idxEl) || !idxEl.TryGetInt32(out var idx)) continue;
                    double[]? ReadVec(string name)
                    {
                        if (!item.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
                        return v.EnumerateArray().Select(e => e.GetDouble()).Where(double.IsFinite).ToArray();
                    }
                    extras[idx] = (ReadVec("color"), ReadVec("texture"));
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"defect.cluster featuresJson is invalid: {ex.Message}", ex);
            }
        }

        var features = new List<FeatureVector>(input.Count);
        for (var index = 0; index < input.Count; index++)
        {
            var d = input[index];
            var width = d.Width > 0 ? d.Width : d.BoundingBox.Width;
            var height = d.Height > 0 ? d.Height : d.BoundingBox.Height;
            var aspect = width > 0 && height > 0 ? Math.Max(width, height) / Math.Min(width, height) : 1.0;
            extras.TryGetValue(index, out var extra);
            features.Add(new FeatureVector(
                index,
                d.X + width / 2d,
                d.Y + height / 2d,
                d.X, d.Y, width, height,
                d.Area,
                aspect,
                d.Circularity,
                extra.Color,
                extra.Texture));
        }
        return features;
    }

    private static double PairDistance(FeatureVector a, FeatureVector b, string metric)
    {
        var gap = RectGapRaw(a, b);
        var centroid = Math.Sqrt((a.CentroidX - b.CentroidX) * (a.CentroidX - b.CentroidX)
            + (a.CentroidY - b.CentroidY) * (a.CentroidY - b.CentroidY));
        return metric switch
        {
            "centroid" => centroid,
            "hybrid" => 0.5 * gap + 0.5 * centroid,
            _ => gap
        };
    }

    private static double RectGapRaw(FeatureVector a, FeatureVector b)
    {
        // 真实外接矩形间隙（与历史 linkDistance 口径一致，长划痕不拆开）。
        var dx = Math.Max(0, Math.Max(a.X - (b.X + b.Width), b.X - (a.X + a.Width)));
        var dy = Math.Max(0, Math.Max(a.Y - (b.Y + b.Height), b.Y - (a.Y + a.Height)));
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double VectorDistance(double[] a, double[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        if (n == 0) return 0;
        double sum = 0;
        for (var i = 0; i < n; i++)
        {
            var d = a[i] - b[i];
            sum += d * d;
        }
        return Math.Sqrt(sum / n);
    }

    private static double ShapeDistance(FeatureVector a, FeatureVector b)
    {
        var aspectDelta = Math.Abs(Math.Log(Math.Max(a.Aspect, 1e-9) / Math.Max(b.Aspect, 1e-9)));
        var circDelta = Math.Abs(a.Circularity - b.Circularity);
        return 0.5 * aspectDelta + 0.5 * circDelta;
    }

    /// <summary>连通域聚类：x 扫描线 + union-find（历史口径，O(n log n + k)）。</summary>
    private static List<List<int>> ClusterConnected(
        List<FeatureVector> features,
        LinkPredicate canLink,
        double linkDistance,
        string distanceMetric,
        CancellationToken cancellationToken)
    {
        var input = features;
        var parent = new int[input.Count];
        for (var index = 0; index < parent.Length; index++) parent[index] = index;
        int Find(int index)
        {
            while (parent[index] != index) { parent[index] = parent[parent[index]]; index = parent[index]; }
            return index;
        }
        void Union(int left, int right)
        {
            var a = Find(left); var b = Find(right);
            if (a != b) parent[b] = a;
        }

        // centroid/hybrid 时扫描线剪枝条件放宽（按质心 X ± linkDistance）。
        var order = Enumerable.Range(0, input.Count)
            .OrderBy(index => input[index].CentroidX)
            .ThenBy(index => input[index].CentroidY)
            .ThenBy(index => index)
            .ToArray();
        for (var position = 0; position < order.Length; position++)
        {
            var index = order[position];
            var limit = input[index].CentroidX + linkDistance + Math.Sqrt(Math.Max(input[index].Area, 1));
            for (var next = position + 1; next < order.Length; next++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var other = order[next];
                if (input[other].CentroidX > limit) break;
                if (canLink(index, other, out _, out _)) Union(index, other);
            }
        }

        var groups = new Dictionary<int, List<int>>();
        for (var index = 0; index < input.Count; index++)
        {
            var root = Find(index);
            if (!groups.TryGetValue(root, out var list)) groups[root] = list = [];
            list.Add(index);
        }
        return groups.Values.ToList();
    }

    /// <summary>DBSCAN：核心点邻域扩张；minPts 以下为噪声并单独成簇（不静默丢弃）。</summary>
    private static List<List<int>> ClusterDbscan(
        List<FeatureVector> features,
        LinkPredicate canLink,
        int minPts,
        CancellationToken cancellationToken)
    {
        var n = features.Count;
        var labels = new int[n]; // 0=unvisited, -1=noise, >0=cluster id
        var clusterId = 0;
        var result = new List<List<int>>();

        List<int> RegionQuery(int p)
        {
            var neighbors = new List<int>();
            for (var q = 0; q < n; q++)
            {
                if (q == p) { neighbors.Add(q); continue; }
                if (canLink(p, q, out _, out _)) neighbors.Add(q);
            }
            return neighbors;
        }

        for (var p = 0; p < n; p++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (labels[p] != 0) continue;
            var neighbors = RegionQuery(p);
            if (neighbors.Count < minPts)
            {
                labels[p] = -1; // noise → 之后单独成簇
                continue;
            }
            clusterId++;
            labels[p] = clusterId;
            var queue = new Queue<int>(neighbors.Where(q => q != p));
            var members = new List<int> { p };
            while (queue.Count > 0)
            {
                var q = queue.Dequeue();
                if (labels[q] == -1) labels[q] = clusterId;
                if (labels[q] != 0) continue;
                labels[q] = clusterId;
                members.Add(q);
                var qNeighbors = RegionQuery(q);
                if (qNeighbors.Count >= minPts)
                    foreach (var r in qNeighbors)
                        if (labels[r] is 0 or -1) queue.Enqueue(r);
            }
            result.Add(members.OrderBy(i => i).ToList());
        }

        // 噪声点各自成簇，保证数量可追溯、不丢检测。
        for (var i = 0; i < n; i++)
            if (labels[i] == -1) result.Add([i]);
        return result;
    }

    /// <summary>层次聚类：single/complete/average 连接，按距离 ≤ mergeDistance 剪枝。</summary>
    private static List<List<int>> ClusterHierarchical(
        List<FeatureVector> features,
        LinkPredicate canLink,
        double mergeDistance,
        string linkage,
        CancellationToken cancellationToken)
    {
        var n = features.Count;
        if (n == 0) return [];
        var clusters = Enumerable.Range(0, n).Select(i => new List<int> { i }).ToList();
        var distance = new double[n, n];
        for (var i = 0; i < n; i++)
        {
            for (var j = i + 1; j < n; j++)
            {
                canLink(i, j, out var d, out _);
                distance[i, j] = distance[j, i] = d;
            }
        }

        while (clusters.Count > 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double best = double.PositiveInfinity;
            var bi = -1; var bj = -1;
            for (var i = 0; i < clusters.Count; i++)
            {
                for (var j = i + 1; j < clusters.Count; j++)
                {
                    var d = LinkageDistance(clusters[i], clusters[j], distance, linkage);
                    if (d < best) { best = d; bi = i; bj = j; }
                }
            }
            if (bi < 0 || best > mergeDistance) break; // 剪枝：再合并就超过距离门限
            clusters[bi].AddRange(clusters[bj]);
            clusters[bi].Sort();
            clusters.RemoveAt(bj);
        }
        return clusters;
    }

    private static double LinkageDistance(List<int> a, List<int> b, double[,] distance, string linkage)
    {
        double best = linkage == "complete" ? double.NegativeInfinity : double.PositiveInfinity;
        double sum = 0; var count = 0;
        foreach (var i in a)
        foreach (var j in b)
        {
            var d = distance[i, j];
            sum += d; count++;
            best = linkage switch
            {
                "complete" => Math.Max(best, d),
                "average" => best,
                _ => Math.Min(best, d)
            };
        }
        return linkage == "average" && count > 0 ? sum / count : best;
    }

    /// <summary>两个外接矩形之间的最短间隙（重叠时为 0）。</summary>
    private static double RectGap(VisionDetection left, VisionDetection right)
    {
        var dx = Math.Max(0, Math.Max(left.BoundingBox.X - (right.BoundingBox.X + right.BoundingBox.Width),
            right.BoundingBox.X - (left.BoundingBox.X + left.BoundingBox.Width)));
        var dy = Math.Max(0, Math.Max(left.BoundingBox.Y - (right.BoundingBox.Y + right.BoundingBox.Height),
            right.BoundingBox.Y - (left.BoundingBox.Y + left.BoundingBox.Height)));
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
