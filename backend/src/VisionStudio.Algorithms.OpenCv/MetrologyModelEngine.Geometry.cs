namespace VisionStudio.Algorithms;

public static partial class MetrologyModelEngine
{
    private static GraphDoc BuildGraph(ModelDoc model, Dictionary<string, Feature> features, List<MetrologyIssue> issues)
    {
        var graph = new GraphDoc();
        var edges = new List<(string From, string To)>();
        void Link(string? from, string to)
        {
            if (string.IsNullOrWhiteSpace(from)) return;
            edges.Add((from, to));
            graph.Edges.Add(new Dictionary<string, string> { ["from"] = from, ["to"] = to });
        }

        string NodeId(string id) =>
            model.Constructions.Any(item => string.Equals(item.Id, id, StringComparison.Ordinal))
                ? "construct:" + id
                : "feature:" + id;

        foreach (var construction in model.Constructions)
        {
            var node = "construct:" + construction.Id;
            Link(string.IsNullOrWhiteSpace(construction.A) ? null : NodeId(construction.A), node);
            Link(string.IsNullOrWhiteSpace(construction.B) ? null : NodeId(construction.B), node);
            if (construction.A is null)
                issues.Add(new MetrologyIssue("disconnected-input", "error", $"构造 {construction.Id} 缺少输入。", construction.Id));
        }
        foreach (var datum in model.Datums)
        {
            Link(string.IsNullOrWhiteSpace(datum.FeatureId) ? null : NodeId(datum.FeatureId), "datum:" + datum.Id);
            Link("datum:" + datum.Id, "frame");
            if (!features.ContainsKey(datum.FeatureId) && model.Constructions.All(item => item.Id != datum.FeatureId))
                issues.Add(new MetrologyIssue("missing-feature", "error", $"基准 {datum.Id} 引用了不存在的特征 {datum.FeatureId}。", datum.Id));
        }
        foreach (var item in model.Items)
        {
            var node = "item:" + item.Name;
            if (string.IsNullOrWhiteSpace(item.Name))
                issues.Add(new MetrologyIssue("disconnected-input", "error", "计量项缺少名称。", "item"));
            Link(item.FeatureId is null ? null : NodeId(item.FeatureId), node);
            Link(item.FeatureBId is null ? null : NodeId(item.FeatureBId), node);
            foreach (var datum in item.DatumIds) Link("datum:" + datum, node);
            if (NeedsDatum(item.Kind)) Link("frame", node);
            if (item.FeatureId is { } featureId && !features.ContainsKey(featureId) && model.Constructions.All(construction => construction.Id != featureId))
            {
                issues.Add(new MetrologyIssue("missing-feature", "error", $"计量项 {item.Name} 引用了不存在的特征 {featureId}。", item.Name));
                graph.Unreachable.Add(item.Name);
            }
        }

        var nodes = edges.SelectMany(edge => new[] { edge.From, edge.To }).Distinct(StringComparer.Ordinal).ToList();
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var order = new List<string>();
        void Visit(string node)
        {
            if (visited.Contains(node) || !visiting.Add(node))
            {
                if (!visited.Contains(node)) graph.Cycles.Add(node);
                return;
            }
            foreach (var edge in edges.Where(edge => edge.To == node)) Visit(edge.From);
            visiting.Remove(node);
            visited.Add(node);
            order.Add(node);
        }
        foreach (var node in nodes) Visit(node);
        graph.Order = order;
        if (graph.Cycles.Count > 0)
            issues.Add(new MetrologyIssue("cycle-dependency", "error", "计量依赖存在循环：" + string.Join(", ", graph.Cycles.Distinct()), "graph"));
        foreach (var item in model.Items)
        {
            var node = "item:" + item.Name;
            var blocked = graph.Cycles.Contains(node) || graph.Edges.Any(edge => edge["to"] == node && graph.Cycles.Contains(edge["from"]));
            if (blocked && !graph.Unreachable.Contains(item.Name)) graph.Unreachable.Add(item.Name);
        }
        if (graph.Unreachable.Count > 0)
            issues.Add(new MetrologyIssue("unreachable-item", "error", "以下计量项无法从输入算到：" + string.Join(", ", graph.Unreachable), "graph"));
        graph.DatumOrder = model.Datums
            .OrderBy(datum => datum.Priority switch { "A" => 0, "B" => 1, "C" => 2, _ => 3 })
            .ThenBy(datum => datum.Id, StringComparer.Ordinal)
            .Select(datum => datum.Id)
            .ToList();
        return graph;
    }

    private static HashSet<string> DirtySet(GraphDoc graph, IReadOnlyList<string>? changed)
    {
        if (changed is null || changed.Count == 0) return new HashSet<string>(graph.Order, StringComparer.Ordinal) { "frame" };
        var dirty = new HashSet<string>(changed.Select(id => id.StartsWith("feature:", StringComparison.Ordinal) ? id : "feature:" + id), StringComparer.Ordinal);
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var edge in graph.Edges)
                if (dirty.Contains(edge["from"]) && dirty.Add(edge["to"])) grew = true;
        }
        return dirty;
    }

    private static void ConstructFeatures(
        ModelDoc model, Dictionary<string, Feature> features, GraphDoc graph, HashSet<string> dirty,
        CacheBucket? cache, List<MetrologyIssue> issues)
    {
        foreach (var construction in model.Constructions.OrderBy(item => graph.Order.IndexOf("construct:" + item.Id)))
        {
            if (graph.Cycles.Contains("construct:" + construction.Id)) continue;
            if (cache is not null && !dirty.Contains("construct:" + construction.Id) && cache.Features.TryGetValue(construction.Id, out var cached))
            {
                cached.Derived = true;
                features[construction.Id] = cached;
                continue;
            }
            if (!features.TryGetValue(construction.A ?? "", out var a) || a.Blocked)
            {
                issues.Add(new MetrologyIssue("missing-feature", "error", $"构造 {construction.Id} 的输入 {construction.A} 不可用。", construction.Id));
                continue;
            }
            features.TryGetValue(construction.B ?? "", out var b);
            var derived = Construct(construction, a, b, features, issues);
            if (derived is null)
            {
                issues.Add(new MetrologyIssue("construction-failed", "error", $"构造 {construction.Id}（{construction.Op}）没有得到几何。", construction.Id));
                continue;
            }
            derived.Id = construction.Id;
            derived.Derived = true;
            derived.FrameId ??= a.FrameId;
            derived.FrameFamily ??= a.FrameFamily;
            derived.Unit ??= a.Unit;
            derived.Handedness ??= a.Handedness;
            derived.PartId ??= a.PartId;
            derived.QualityPassed = a.QualityPassed != false && b?.QualityPassed != false;
            derived.SourceIds = construction.B is null ? [a.Id] : [a.Id, b?.Id ?? construction.B];
            var uncertainties = new[] { a.Uncertainty ?? a.FitError ?? 0, b?.Uncertainty ?? b?.FitError ?? 0 };
            derived.Uncertainty = Math.Sqrt(uncertainties.Sum(value => value * value));
            features[construction.Id] = derived;
        }
    }

    private static Feature? Construct(ConstructDef construction, Feature a, Feature? b, Dictionary<string, Feature> features, List<MetrologyIssue> issues)
    {
        switch (construction.Op)
        {
            case "linefrompoints":
                if (!IsPoint(a) || b is null || !IsPoint(b)) return TypeFailure(issues, construction.Id, "两点构造直线需要两个点。");
                return new Feature { Kind = "line", X = a.X, Y = a.Y, X2 = b.X, Y2 = b.Y };
            case "intersection":
            case "lineintersection":
                if (!IsLine(a) || b is null || !IsLine(b) || !Segment(a, out var a1, out var a2) || !Segment(b, out var b1, out var b2))
                    return TypeFailure(issues, construction.Id, "两线求交需要两条直线。");
                return Intersect(a1, a2, b1, b2, out var hit) ? new Feature { Kind = "point", X = hit.X, Y = hit.Y } : null;
            case "pointlinedistance":
                if (!IsPoint(a) || b is null || !IsLine(b) || a.X is not double px || a.Y is not double py || !Segment(b, out var lineStart, out var lineEnd))
                    return TypeFailure(issues, construction.Id, "点到线距离需要一个点和一条直线。");
                var foot = Project(lineStart, lineEnd, px, py);
                return new Feature { Kind = "scalar", Value = Distance(px, py, foot.X, foot.Y), X = foot.X, Y = foot.Y };
            case "circlecenterdistance":
                if (a.Kind != "circle" || b is null || b.Kind != "circle" || a.X is not double ax || a.Y is not double ay || b.X is not double bx || b.Y is not double by)
                    return TypeFailure(issues, construction.Id, "两圆中心距需要两个圆。");
                return new Feature { Kind = "scalar", Value = Distance(ax, ay, bx, by), X = (ax + bx) / 2, Y = (ay + by) / 2 };
            case "circlelineintersection":
                if (a.Kind != "circle" || b is null || !IsLine(b) || a.X is not double cx || a.Y is not double cy || a.Radius is not double radius || !Segment(b, out var start, out var end))
                    return TypeFailure(issues, construction.Id, "圆与线交点需要一个圆和一条直线。");
                return CircleLineHits(cx, cy, radius, start, end).FirstOrDefault();
            case "parallelline":
                if (!IsLine(a) || !Segment(a, out var origin, out var far)) return TypeFailure(issues, construction.Id, "平行线需要一条直线。");
                var offset = construction.Distance ?? (b is not null && b.X is double sx && b.Y is double sy ? SignedDistance(origin, far, sx, sy) : 0);
                var normal = UnitNormal(origin, far);
                return new Feature { Kind = "line", X = origin.X + normal.X * offset, Y = origin.Y + normal.Y * offset, X2 = far.X + normal.X * offset, Y2 = far.Y + normal.Y * offset };
            case "perpendicularline":
                if (!IsLine(a) || !Segment(a, out var baseStart, out var baseEnd)) return TypeFailure(issues, construction.Id, "垂线需要一条直线。");
                var through = b is not null && b.X is double tx && b.Y is double ty ? (tx, ty) : Midpoint(baseStart, baseEnd);
                var direction = UnitNormal(baseStart, baseEnd);
                var span = Distance(baseStart.X, baseStart.Y, baseEnd.X, baseEnd.Y);
                return new Feature { Kind = "line", X = through.Item1, Y = through.Item2, X2 = through.Item1 + direction.X * span, Y2 = through.Item2 + direction.Y * span };
            case "midline":
            case "symmetryaxis":
                if (IsLine(a) && b is not null && IsLine(b) && Segment(a, out var s1, out var e1) && Segment(b, out var s2, out var e2))
                {
                    var mid1 = Midpoint(s1, e1);
                    var mid2 = Midpoint(s2, e2);
                    var directionA = Unit(e1.X - s1.X, e1.Y - s1.Y);
                    var directionB = Unit(e2.X - s2.X, e2.Y - s2.Y);
                    if (directionA.X * directionB.X + directionA.Y * directionB.Y < 0) directionB = (-directionB.X, -directionB.Y);
                    var directionM = Unit(directionA.X + directionB.X, directionA.Y + directionB.Y);
                    var center = ((mid1.X + mid2.X) / 2, (mid1.Y + mid2.Y) / 2);
                    return new Feature { Kind = "line", X = center.Item1, Y = center.Item2, X2 = center.Item1 + directionM.X, Y2 = center.Item2 + directionM.Y };
                }
                if (construction.Op == "symmetryaxis" && IsPoint(a) && b is not null && IsPoint(b) && a.X is double x1 && a.Y is double y1 && b.X is double x2 && b.Y is double y2)
                {
                    var mid = ((x1 + x2) / 2, (y1 + y2) / 2);
                    var perpendicular = Unit(-(y2 - y1), x2 - x1);
                    return new Feature { Kind = "line", X = mid.Item1, Y = mid.Item2, X2 = mid.Item1 + perpendicular.X, Y2 = mid.Item2 + perpendicular.Y };
                }
                return TypeFailure(issues, construction.Id, "中线或对称轴需要两条直线，或对称轴的两个点。");
            case "projectpoint":
                if (!IsPoint(a) || b is null || !IsLine(b) || a.X is not double qx || a.Y is not double qy || !Segment(b, out var p1, out var p2))
                    return TypeFailure(issues, construction.Id, "投影点需要一个点和一条直线。");
                var projected = Project(p1, p2, qx, qy);
                return new Feature { Kind = "point", X = projected.X, Y = projected.Y };
            case "alignframe":
                if (a.X is not double fx || a.Y is not double fy) return TypeFailure(issues, construction.Id, "坐标系对齐需要带原点的特征。");
                if (!features.Values.Any(feature => feature.Kind == "frame") && b is null)
                    return new Feature { Kind = "frame", X = fx, Y = fy, AngleDeg = a.AngleDeg ?? Angle(a) };
                return new Feature { Kind = "frame", X = fx, Y = fy, AngleDeg = a.AngleDeg ?? Angle(a) };
            default:
                issues.Add(new MetrologyIssue("type-mismatch", "error", $"不支持的构造 {construction.Op}。", construction.Id));
                return null;
        }
    }

    private static Feature? TypeFailure(List<MetrologyIssue> issues, string subject, string message)
    {
        issues.Add(new MetrologyIssue("type-mismatch", "error", message, subject));
        return null;
    }

    private static FramePose? EstablishDatums(
        ModelDoc model, Dictionary<string, Feature> features, MetrologyEvaluationRequest request,
        List<MetrologyIssue> issues, out Dictionary<string, object?> diagnostics, out string status, out List<string> remaining)
    {
        var frame = new FramePose();
        if (model.Datums.Count == 0)
        {
            status = "unconstrained";
            remaining = ["tx", "ty", "theta"];
            diagnostics = DatumDocument(frame, status, remaining, "没有基准，模型未约束。");
            return null;
        }

        var unstable = false;
        foreach (var datum in model.Datums.OrderBy(item => item.Priority switch { "A" => 0, "B" => 1, "C" => 2, _ => 3 }))
        {
            if (datum.Priority is not ("A" or "B" or "C"))
                issues.Add(new MetrologyIssue("type-mismatch", "error", $"基准 {datum.Id} 的优先级必须是 A、B 或 C。", datum.Id));
            if (!features.TryGetValue(datum.FeatureId, out var feature) || feature.Blocked)
            {
                unstable = true;
                issues.Add(new MetrologyIssue("unstable-datum", "error", $"基准 {datum.Id} 的特征 {datum.FeatureId} 不可用。", datum.Id));
                frame.Datums.Add(DatumRow(datum, [], false));
                continue;
            }
            if (feature.Unstable) unstable = true;
            if (!KindMatches(datum.Kind, feature.Kind))
            {
                issues.Add(new MetrologyIssue("type-mismatch", "error", $"基准 {datum.Id} 需要 {datum.Kind}，特征 {feature.Id} 是 {feature.Kind}。", datum.Id));
                frame.Datums.Add(DatumRow(datum, [], false));
                continue;
            }
            var applied = ApplyDatum(frame, datum, feature, request.MaxFitError, issues);
            frame.Datums.Add(DatumRow(datum, applied, true));
        }

        remaining = frame.Free.OrderBy(name => name, StringComparer.Ordinal).ToList();
        status = frame.OverConstrained ? "over-constrained"
            : unstable ? "unstable"
            : remaining.Count == 0 ? "fully-constrained"
            : remaining.Count == 3 ? "unconstrained"
            : "partial";
        diagnostics = DatumDocument(frame, status, remaining, frame.OverConstrained ? "后序基准与已建立的坐标系冲突。" : "平面内 tx/ty/theta 三自由度。");
        return frame.HasOrigin || frame.HasAngle ? frame : null;
    }

    private static List<string> ApplyDatum(FramePose frame, DatumDef datum, Feature feature, double maxFitError, List<MetrologyIssue> issues)
    {
        var applied = new List<string>();
        var pointLike = datum.Kind is "point" or "circle";
        var lineLike = datum.Kind is "line" or "axis" or "plane";
        if (pointLike && feature.X is double x && feature.Y is double y)
        {
            if (!frame.HasOrigin)
            {
                frame.OriginX = x;
                frame.OriginY = y;
                frame.HasOrigin = true;
                Take(frame, applied, "tx", "ty");
            }
            else if (frame.Free.Contains("tx") && frame.HasAngle)
            {
                var local = ToLocal(frame, x, y);
                frame.OriginX += Math.Cos(Radians(frame.AngleDeg)) * local.X;
                frame.OriginY += Math.Sin(Radians(frame.AngleDeg)) * local.X;
                frame.Free.Remove("tx");
                applied.Add("tx");
            }
            else
            {
                var gap = Distance(frame.OriginX, frame.OriginY, x, y);
                if (gap > Math.Max(1e-6, maxFitError)) frame.OverConstrained = true;
                else issues.Add(new MetrologyIssue("redundant-datum", "warning", $"基准 {datum.Id} 与已有原点一致。", datum.Id));
            }
        }
        else if (lineLike && Segment(feature, out var start, out var end))
        {
            var angle = Degrees(Math.Atan2(end.Y - start.Y, end.X - start.X));
            if (datum.FlipAxis) angle = Degrees(Radians(angle) + Math.PI);
            if (!frame.HasAngle)
            {
                frame.AngleDeg = angle;
                frame.HasAngle = true;
                Take(frame, applied, "theta", "ty");
                if (!frame.HasOrigin)
                {
                    var mid = Midpoint(start, end);
                    frame.OriginX = mid.X;
                    frame.OriginY = mid.Y;
                    frame.HasOrigin = true;
                }
            }
            else
            {
                var delta = Math.Abs(Normalize180(angle - frame.AngleDeg));
                var folded = Math.Min(delta, Math.Abs(180 - delta));
                if (folded > 0.01) frame.OverConstrained = true;
                else issues.Add(new MetrologyIssue("redundant-datum", "warning", $"基准 {datum.Id} 与已有方向一致。", datum.Id));
            }
        }
        else if (datum.Kind == "frame" && feature.X is double fx && feature.Y is double fy)
        {
            var angle = feature.AngleDeg ?? 0;
            if ((!frame.HasOrigin && !frame.HasAngle) || (!frame.HasOrigin && !frame.HasAngle))
            {
                frame.OriginX = fx;
                frame.OriginY = fy;
                frame.AngleDeg = angle;
                frame.HasOrigin = true;
                frame.HasAngle = true;
                Take(frame, applied, "tx", "ty", "theta");
            }
            else if (Distance(frame.OriginX, frame.OriginY, fx, fy) > Math.Max(1e-6, maxFitError)
                     || Math.Abs(Normalize180((feature.AngleDeg ?? frame.AngleDeg) - frame.AngleDeg)) > 0.01)
                frame.OverConstrained = true;
        }
        if (datum.Kind == "plane")
            issues.Add(new MetrologyIssue("planar-scope", "warning", $"基准 {datum.Id} 的平面按截线处理，不是三维基准平面。", datum.Id));
        return applied;
    }

    private static void Take(FramePose frame, List<string> applied, params string[] names)
    {
        foreach (var name in names)
            if (frame.Free.Remove(name)) applied.Add(name);
    }

    private static Dictionary<string, object?> DatumDocument(FramePose frame, string status, List<string> remaining, string note) => new()
    {
        ["datumStatus"] = status,
        ["remainingDegreesOfFreedom"] = remaining.Count,
        ["remaining"] = remaining,
        ["constrained"] = new[] { "tx", "ty", "theta" }.Except(remaining).ToArray(),
        ["coordinateFrame"] = frame.HasOrigin || frame.HasAngle
            ? new Dictionary<string, object?>
            {
                ["originX"] = Round(frame.OriginX), ["originY"] = Round(frame.OriginY),
                ["angleDeg"] = Round(frame.AngleDeg), ["hasOrigin"] = frame.HasOrigin, ["hasAngle"] = frame.HasAngle
            }
            : null,
        ["datums"] = frame.Datums,
        ["spatialScope"] = "planar",
        ["note"] = note
    };

    private static Dictionary<string, object?> DatumRow(DatumDef datum, List<string> constraints, bool stable) => new()
    {
        ["id"] = datum.Id,
        ["priority"] = datum.Priority,
        ["kind"] = datum.Kind,
        ["featureId"] = datum.FeatureId,
        ["constraintDirection"] = datum.ConstraintDirection,
        ["constraints"] = constraints,
        ["stable"] = stable
    };

    private static bool KindMatches(string datumKind, string featureKind) => datumKind switch
    {
        "point" => featureKind == "point",
        "line" => featureKind == "line",
        "circle" => featureKind == "circle",
        "axis" => featureKind is "axis" or "line",
        "plane" => featureKind is "plane" or "line",
        "frame" => featureKind == "frame",
        _ => false
    };

    private static bool NeedsDatum(string kind) => kind is "position" or "parallelism" or "perpendicularity"
        or "coaxiality" or "concentricity" or "circularrunout" or "totalrunout" or "datumreference";

    private static (double X, double Y) ToLocal(FramePose frame, double x, double y)
    {
        var radians = Radians(frame.AngleDeg);
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var dx = x - frame.OriginX;
        var dy = y - frame.OriginY;
        return (cos * dx + sin * dy, -sin * dx + cos * dy);
    }

    private static bool IsPoint(Feature feature) => feature.Kind is "point" or "frame";
    private static bool IsLine(Feature feature) => feature.Kind is "line" or "axis" or "plane";

    private static bool Segment(Feature feature, out (double X, double Y) start, out (double X, double Y) end)
    {
        start = default;
        end = default;
        if (feature.X is not double x || feature.Y is not double y || feature.X2 is not double x2 || feature.Y2 is not double y2) return false;
        if (Distance(x, y, x2, y2) < 1e-12) return false;
        start = (x, y);
        end = (x2, y2);
        return true;
    }

    private static double? Length(Feature feature) =>
        feature.X is double x && feature.Y is double y && feature.X2 is double x2 && feature.Y2 is double y2
            ? Distance(x, y, x2, y2) : null;

    private static double Angle(Feature feature) =>
        feature.X is double x && feature.Y is double y && feature.X2 is double x2 && feature.Y2 is double y2
            ? Degrees(Math.Atan2(y2 - y, x2 - x)) : 0;

    private static double Distance(double x1, double y1, double x2, double y2) => Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
    private static double Radians(double degrees) => degrees * Math.PI / 180.0;
    private static double Degrees(double radians) => radians * 180.0 / Math.PI;
    private static double Normalize180(double degrees)
    {
        var value = degrees % 360.0;
        if (value <= -180) value += 360;
        if (value > 180) value -= 360;
        return value;
    }

    private static (double X, double Y) Unit(double x, double y)
    {
        var length = Math.Sqrt(x * x + y * y);
        return length < 1e-12 ? (1, 0) : (x / length, y / length);
    }

    private static (double X, double Y) UnitNormal((double X, double Y) start, (double X, double Y) end) =>
        Unit(-(end.Y - start.Y), end.X - start.X);

    private static (double X, double Y) Midpoint((double X, double Y) start, (double X, double Y) end) =>
        ((start.X + end.X) / 2, (start.Y + end.Y) / 2);

    private static (double X, double Y) Project((double X, double Y) start, (double X, double Y) end, double x, double y)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var length2 = dx * dx + dy * dy;
        var t = length2 < 1e-18 ? 0 : ((x - start.X) * dx + (y - start.Y) * dy) / length2;
        return (start.X + t * dx, start.Y + t * dy);
    }

    private static double SignedDistance((double X, double Y) start, (double X, double Y) end, double x, double y)
    {
        var length = Distance(start.X, start.Y, end.X, end.Y);
        return ((end.X - start.X) * (y - start.Y) - (end.Y - start.Y) * (x - start.X)) / length;
    }

    private static bool Intersect((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d, out (double X, double Y) hit)
    {
        var denominator = (a.X - b.X) * (c.Y - d.Y) - (a.Y - b.Y) * (c.X - d.X);
        if (Math.Abs(denominator) < 1e-12) { hit = default; return false; }
        var t = ((a.X - c.X) * (c.Y - d.Y) - (a.Y - c.Y) * (c.X - d.X)) / denominator;
        hit = (a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));
        return true;
    }

    private static IEnumerable<Feature> CircleLineHits(double cx, double cy, double radius, (double X, double Y) start, (double X, double Y) end)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var fx = start.X - cx;
        var fy = start.Y - cy;
        var a = dx * dx + dy * dy;
        var b = 2 * (fx * dx + fy * dy);
        var c = fx * fx + fy * fy - radius * radius;
        var discriminant = b * b - 4 * a * c;
        if (discriminant < 0 || a < 1e-18) yield break;
        foreach (var sign in discriminant == 0 ? new[] { 0d } : new[] { -1d, 1d })
        {
            var t = (-b + sign * Math.Sqrt(discriminant)) / (2 * a);
            yield return new Feature { Kind = "point", X = start.X + t * dx, Y = start.Y + t * dy };
        }
    }

    private static void AlignConstructedFrames(ModelDoc model, Dictionary<string, Feature> features, FramePose frame)
    {
        foreach (var construction in model.Constructions.Where(item => item.Op == "alignframe"))
        {
            if (!features.TryGetValue(construction.A ?? "", out var source) || source.X is not double x || source.Y is not double y)
                continue;
            var local = ToLocal(frame, x, y);
            if (!features.TryGetValue(construction.Id, out var aligned))
            {
                aligned = new Feature { Id = construction.Id, SourceIds = [source.Id] };
                features[construction.Id] = aligned;
            }
            aligned.Kind = "frame";
            aligned.Derived = true;
            aligned.X = local.X;
            aligned.Y = local.Y;
            aligned.AngleDeg = Normalize180((source.AngleDeg ?? 0) - frame.AngleDeg);
            aligned.FrameId = "datum";
            aligned.Unit ??= source.Unit;
        }
    }

    private static MetrologyItemResult MarkReused(MetrologyItemResult previous)
    {
        var diagnostics = new Dictionary<string, object?>(previous.Diagnostics, StringComparer.Ordinal) { ["reused"] = true };
        return previous with { Diagnostics = diagnostics };
    }

    private static List<VisionStudio.Abstractions.VisionOverlay> BuildOverlays(List<InstanceOutcome> outcomes)
    {
        var overlays = new List<VisionStudio.Abstractions.VisionOverlay>();
        foreach (var outcome in outcomes)
        {
            foreach (var feature in outcome.Features)
            {
                var failed = outcome.Items.Any(item => item.SourceFeatures.Contains(feature.Id) && item.QualityPassed == false);
                var stroke = failed ? "#ff4d4f" : "#52c41a";
                var id = outcome.InstanceId + "-" + feature.Id;
                if (feature.Kind == "circle" && feature.X is double cx && feature.Y is double cy && feature.Radius is double radius)
                    overlays.Add(new(id, VisionStudio.Abstractions.VisionOverlayType.Circle, Label: feature.Id, X: cx, Y: cy, Radius: radius, Stroke: stroke));
                else if (feature.Kind is "line" or "axis" or "plane" && feature.X is double x && feature.Y is double y && feature.X2 is double x2 && feature.Y2 is double y2)
                    overlays.Add(new(id, VisionStudio.Abstractions.VisionOverlayType.Line, Label: feature.Id, X: x, Y: y, X2: x2, Y2: y2, Stroke: stroke));
                else if (feature.X is double px && feature.Y is double py)
                    overlays.Add(new(id, VisionStudio.Abstractions.VisionOverlayType.Point, Label: feature.Id, X: px, Y: py, Stroke: stroke));
            }
        }
        return overlays;
    }
}
