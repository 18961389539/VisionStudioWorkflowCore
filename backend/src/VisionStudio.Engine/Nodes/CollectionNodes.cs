using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class DetectionListInput
{
    public static int ReadIntegerParameter(NodeDefinition node, string name, int fallback, int minimum, int maximum = int.MaxValue)
    {
        if (node.Parameters is not null && node.Parameters.TryGetValue(name, out var raw) && raw.ValueKind != JsonValueKind.Number)
            throw new InvalidOperationException($"{node.Type} {name} must be an integer number.");
        return ResultFileWriter.Integer(node, name, fallback, minimum, maximum);
    }

    public static IReadOnlyList<VisionDetection> Read(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var source = context.Require<IReadOnlyList<VisionDetection>>("detections");
        foreach (var x in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!double.IsFinite(x.X) || !double.IsFinite(x.Y) || !double.IsFinite(x.Width) || !double.IsFinite(x.Height) ||
                !double.IsFinite(x.Area) || !double.IsFinite(x.Perimeter) || !double.IsFinite(x.Circularity) ||
                !double.IsFinite(x.Circle.X) || !double.IsFinite(x.Circle.Y) || !double.IsFinite(x.Circle.Radius) ||
                !double.IsFinite(x.BoundingBox.X) || !double.IsFinite(x.BoundingBox.Y) ||
                !double.IsFinite(x.BoundingBox.Width) || !double.IsFinite(x.BoundingBox.Height) || !double.IsFinite(x.BoundingBox.AngleDeg) ||
                x.Width < 0 || x.Height < 0 || x.Area < 0 || x.Perimeter < 0 || x.Circularity is < 0 or > 1 ||
                x.Circle.Radius < 0 || x.BoundingBox.Width < 0 || x.BoundingBox.Height < 0 ||
                x.Confidence is { } confidence && (!double.IsFinite(confidence) || confidence is < 0 or > 1))
                throw new InvalidOperationException("DetectionList contains non-finite geometry or measurement values.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return source;
    }
}

public sealed class DetectionFilterNode : IVisionNodeExecutor
{
    public string Type => "collection.detections.filter";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        var emptyPolicy = (node.GetString("emptyPolicy", "empty") ?? "empty").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail"))
            throw new InvalidOperationException(Type + " emptyPolicy must be empty or fail.");
        // 复制一次输入：既避免调用方在筛选过程中修改列表，也让取消在逐项复制时可见。
        var input = DetectionListInput.Read(context, cancellationToken);
        var items = new List<VisionDetection>(input.Count);
        foreach (var detection in input)
        {
            cancellationToken.ThrowIfCancellationRequested();
            items.Add(detection);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var minArea = node.GetDouble("minArea", 0); var maxArea=node.GetDouble("maxArea",0); var minCircularity=node.GetDouble("minCircularity",0); var maxCircularity=node.GetDouble("maxCircularity",1);
        var minConfidence=node.GetDouble("minConfidence",-1); var classId=DetectionListInput.ReadIntegerParameter(node,"classId",-1,-1);
        if (!double.IsFinite(minArea)||!double.IsFinite(maxArea)||!double.IsFinite(minCircularity)||!double.IsFinite(maxCircularity)||!double.IsFinite(minConfidence)||minArea<0||maxArea<0||minCircularity<0||maxCircularity>1||minCircularity>maxCircularity||maxArea>0&&minArea>maxArea||minConfidence is < -1 or > 1||classId < -1)
            throw new InvalidOperationException("Filter bounds must be finite and ordered: areas >= 0 (maxArea=0 means unlimited), circularity in [0,1].");
        // 重编号时用 SourceIndex 保留输入下标（链式筛选保留最初来源），下游可回溯原检测。
        var kept = new List<(VisionDetection Detection, int SourceIndex)>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var d = items[i];
            if (d.Area >= minArea && (maxArea <= 0 || d.Area <= maxArea) && d.Circularity >= minCircularity && d.Circularity <= maxCircularity &&
                (minConfidence < 0 || d.Confidence is { } confidence && confidence >= minConfidence) &&
                (classId < 0 || d.ClassId == classId))
                kept.Add((d, d.SourceIndex ?? i));
        }
        var filtered = kept.Select((item, i) => item.Detection with { Index = i, SourceIndex = item.SourceIndex }).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        if (filtered.Length == 0 && emptyPolicy == "fail")
            throw new InvalidOperationException("collection.detections.filter produced no detections and emptyPolicy=fail.");
        var sourceIndicesJson = JsonSerializer.Serialize(filtered.Select(d => d.SourceIndex));
        var diag=CoordinateValidation.Diagnostics(Type,("inputCount",items.Count),("keptCount",filtered.Length),("rejectedCount",items.Count-filtered.Length),("minArea",minArea),("maxArea",maxArea),("classId",classId),("emptyPolicy",emptyPolicy),("sourceIndexRule","input-order-preserved"));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"detections",VisionValue.Detections(filtered)},{"count",VisionValue.Integer(filtered.Length)},{"rejectedCount",VisionValue.Integer(items.Count-filtered.Length)},{"sourceIndicesJson",VisionValue.String(sourceIndicesJson)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"inputCount",items.Count},{"count",filtered.Length},{"rejectedCount",items.Count-filtered.Length},{"sourceIndicesJson",sourceIndicesJson},{"diagnostics",diag},{"minArea",minArea},{"maxArea",maxArea<=0?"unlimited":maxArea},{"minCircularity",minCircularity},{"maxCircularity",maxCircularity},{"minConfidence",minConfidence<0?"unlimited":minConfidence},{"classId",classId<0?"unlimited":classId}}));
    }
}

public sealed class DetectionSortNode : IVisionNodeExecutor
{
    public string Type => "collection.detections.sort";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var items = DetectionListInput.Read(context, cancellationToken);
        var keys = new[]
        {
            (node.GetString("sortBy", "area"), node.GetBool("descending", true), required: true),
            (node.GetString("sortBy2", "none"), node.GetBool("descending2", true), required: false),
            (node.GetString("sortBy3", "none"), node.GetBool("descending3", true), required: false)
        };
        var topN = DetectionListInput.ReadIntegerParameter(node, "topN", 0, 0);
        IOrderedEnumerable<VisionDetection>? ordered = null;
        foreach (var (name, descending, required) in keys)
        {
            var key = name.Trim().ToLowerInvariant();
            if (key is "none" or "")
            {
                if (required) throw new InvalidOperationException("sortBy must name a detection field.");
                continue;
            }
            if (key is not ("area" or "x" or "y" or "circularity" or "perimeter" or "width" or "height" or "confidence" or "classid"))
                throw new InvalidOperationException("sortBy must be area, x, y, circularity, perimeter, width, height, confidence, or classId.");
            ordered = ordered is null
                ? Order(items, key, descending, cancellationToken)
                : Then(ordered, key, descending, cancellationToken);
        }
        // 排序前记录输入下标，重编号后通过 SourceIndex 追溯；并列键数量用于解释"看起来随机"的顺序。
        var indexed = items.Select((detection, index) => (Detection: detection, SourceIndex: detection.SourceIndex ?? index)).ToArray();
        var ranked = indexed.Select((item, position) => (item.Detection, item.SourceIndex, Rank: keys[0].Item1.Trim().ToLowerInvariant() is "none" or "" ? 0 : Rank(item.Detection, keys[0].Item1.Trim().ToLowerInvariant(), cancellationToken).Value, Position: position)).ToArray();
        var primaryTieCount = ranked.GroupBy(item => item.Rank).Where(group => group.Count() > 1).Sum(group => group.Count());
        IEnumerable<(VisionDetection Detection, int SourceIndex)> selected;
        if (ordered is null) selected = indexed;
        else
        {
            // 重复值按键排队映射回各自输入下标，避免并列项丢失来源。
            var buckets = new Dictionary<VisionDetection, Queue<(VisionDetection Detection, int SourceIndex)>>();
            foreach (var item in indexed)
            {
                if (!buckets.TryGetValue(item.Detection, out var queue)) buckets[item.Detection] = queue = new Queue<(VisionDetection, int)>();
                queue.Enqueue(item);
            }
            var positions = new List<(VisionDetection Detection, int SourceIndex)>(items.Count);
            foreach (var detection in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                positions.Add(buckets[detection].Dequeue());
            }
            selected = positions;
        }
        if (topN > 0) selected = selected.Take(topN);
        // topN 只截断输出；inputCount/truncated 让下游知道"排完只剩这些"还是"被 topN 裁到这些"。
        var inputCount = items.Count;
        var truncated = topN > 0 && inputCount > topN;
        var result = selected.Select((item, index) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return item.Detection with { Index = index, SourceIndex = item.SourceIndex };
        }).ToArray();
        var sourceIndicesJson = JsonSerializer.Serialize(result.Select(d => d.SourceIndex));
        cancellationToken.ThrowIfCancellationRequested();
        var diag = CoordinateValidation.Diagnostics(Type, ("count", result.Length), ("inputCount", inputCount), ("truncated", truncated), ("sortBy", keys[0].Item1), ("descending", keys[0].Item2), ("empty", result.Length == 0), ("primaryTieCount", primaryTieCount), ("sourceIndexRule", "input-order-preserved"));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue> { ["detections"] = VisionValue.Detections(result), ["count"] = VisionValue.Integer(result.Length), ["inputCount"] = VisionValue.Integer(inputCount), ["truncated"] = VisionValue.Boolean(truncated), ["sourceIndicesJson"] = VisionValue.String(sourceIndicesJson), ["diagnostics"] = VisionValue.String(diag) },
            new Dictionary<string, object?>
            {
                ["count"] = result.Length,
                ["inputCount"] = inputCount,
                ["truncated"] = truncated,
                ["sourceIndicesJson"] = sourceIndicesJson,
                ["primaryTieCount"] = primaryTieCount,
                ["sortBy"] = keys[0].Item1,
                ["descending"] = keys[0].Item2,
                ["sortBy2"] = keys[1].Item1,
                ["sortBy3"] = keys[2].Item1,
                ["topN"] = topN,
                ["diagnostics"] = diag
            }));
    }

    private static IOrderedEnumerable<VisionDetection> Order(IReadOnlyList<VisionDetection> items, string key, bool descending, CancellationToken cancellationToken)
        => descending
            ? items.OrderBy(item => Rank(item, key, cancellationToken).Missing).ThenByDescending(item => Rank(item, key, cancellationToken).Value)
            : items.OrderBy(item => Rank(item, key, cancellationToken).Missing).ThenBy(item => Rank(item, key, cancellationToken).Value);

    private static IOrderedEnumerable<VisionDetection> Then(IOrderedEnumerable<VisionDetection> items, string key, bool descending, CancellationToken cancellationToken)
        => descending
            ? items.ThenBy(item => Rank(item, key, cancellationToken).Missing).ThenByDescending(item => Rank(item, key, cancellationToken).Value)
            : items.ThenBy(item => Rank(item, key, cancellationToken).Missing).ThenBy(item => Rank(item, key, cancellationToken).Value);

    private static (int Missing, double Value) Rank(VisionDetection item, string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return key switch
        {
        "area" => (0, item.Area),
        "x" => (0, item.X),
        "y" => (0, item.Y),
        "circularity" => (0, item.Circularity),
        "perimeter" => (0, item.Perimeter),
        "width" => (0, item.Width),
        "height" => (0, item.Height),
        "confidence" => item.Confidence is { } confidence ? (0, confidence) : (1, 0),
        "classid" => item.ClassId is { } classId ? (0, classId) : (1, 0),
        _ => throw new InvalidOperationException("sortBy must be area, x, y, circularity, perimeter, width, height, confidence, or classId.")
        };
    }
}

public sealed class DetectionAtIndexNode : IVisionNodeExecutor
{
    public string Type => "collection.detections.at";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var items=DetectionListInput.Read(context, cancellationToken);
        var indexFromInput = context.TryGetValue("index", out _);
        var index = indexFromInput ? ReadIndexInput(context) : DetectionListInput.ReadIntegerParameter(node, "index", 0, 0);
        var found = index < items.Count;
        var sourceIndex = -1;
        var hasConfidence = false;
        var hasClassId = false;
        var outputs=new Dictionary<string,VisionValue>
        {
            ["found"]=VisionValue.Boolean(found),
            ["index"]=VisionValue.Integer(index),
            ["listCount"]=VisionValue.Integer(items.Count),
            ["sourceIndex"]=VisionValue.Integer(-1),
            ["hasConfidence"]=VisionValue.Boolean(false),
            ["hasClassId"]=VisionValue.Boolean(false)
        };
        // 锚点契约：x/y 是上游 Detection.X/Y（不同生产者可能是质心或左上角），
        // 包围盒位置固定从 BoundingBox 取（左上角），几何中心固定从 Circle.X/Y 取。
        var xAnchor="unavailable"; var yAnchor="unavailable"; var centerAnchor="unavailable";
        if(found)
        {
            var d=items[index];
            // SourceIndex 由筛选/排序节点保留最初输入下标；未经过重排时回退到当前输入位置。
            sourceIndex = d.SourceIndex ?? index;
            hasConfidence = d.Confidence is not null;
            hasClassId = d.ClassId is not null;
            outputs["sourceIndex"]=VisionValue.Integer(sourceIndex);
            outputs["hasConfidence"]=VisionValue.Boolean(hasConfidence);
            outputs["hasClassId"]=VisionValue.Boolean(hasClassId);
            outputs["x"]=VisionValue.Double(d.X);outputs["y"]=VisionValue.Double(d.Y);outputs["width"]=VisionValue.Double(d.Width);outputs["height"]=VisionValue.Double(d.Height);outputs["area"]=VisionValue.Double(d.Area);outputs["perimeter"]=VisionValue.Double(d.Perimeter);outputs["circularity"]=VisionValue.Double(d.Circularity);outputs["center"]=VisionValue.Point(new(d.Circle.X,d.Circle.Y));outputs["centerX"]=VisionValue.Double(d.Circle.X);outputs["centerY"]=VisionValue.Double(d.Circle.Y);outputs["circle"]=VisionValue.Circle(d.Circle);outputs["rectangle"]=VisionValue.Rectangle(d.BoundingBox);outputs["boundingBoxX"]=VisionValue.Double(d.BoundingBox.X);outputs["boundingBoxY"]=VisionValue.Double(d.BoundingBox.Y);if(d.Confidence is{}confidence)outputs["confidence"]=VisionValue.Double(confidence);if(d.ClassId is{}classId)outputs["classId"]=VisionValue.Integer(classId);xAnchor="detection-x";yAnchor="detection-y";centerAnchor="circle-centre";
        }
        var diag=CoordinateValidation.Diagnostics(Type,("index",index),("indexSource",indexFromInput?"input":"parameter"),("found",found),("count",items.Count),("listCount",items.Count),("sourceIndex",sourceIndex),("hasConfidence",hasConfidence),("hasClassId",hasClassId),("xAnchor",xAnchor),("yAnchor",yAnchor),("centerAnchor",centerAnchor));
        outputs["diagnostics"]=VisionValue.String(diag);
        return ValueTask.FromResult(new NodeExecutorResult(outputs,new Dictionary<string,object?>
        {
            ["index"]=index,["indexSource"]=indexFromInput?"input":"parameter",["found"]=found,["count"]=items.Count,["listCount"]=items.Count,
            ["sourceIndex"]=sourceIndex,["hasConfidence"]=hasConfidence,["hasClassId"]=hasClassId,
            ["xAnchor"]=xAnchor,["yAnchor"]=yAnchor,["centerAnchor"]=centerAnchor,["diagnostics"]=diag
        }));
    }

    private static int ReadIndexInput(NodeExecutionContext context)
    {
        var raw = context.RequireNumber("index");
        if (!double.IsFinite(raw) || raw != Math.Truncate(raw))
            throw new InvalidOperationException("collection.detections.at index input must be a finite whole number.");
        if (raw < 0 || raw > int.MaxValue)
            throw new InvalidOperationException($"collection.detections.at index input must be within 0..{int.MaxValue}; got {raw:R}.");
        return (int)raw;
    }
}

public sealed class DetectionCountNode : IVisionNodeExecutor
{
    public string Type => "collection.detections.count";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        var emptyPolicy = (node.GetString("emptyPolicy", "zero") ?? "zero").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("zero" or "fail"))
            throw new InvalidOperationException(Type + " emptyPolicy must be zero or fail.");

var items=DetectionListInput.Read(context, cancellationToken);
        if (items.Count == 0 && emptyPolicy == "fail")
            throw new InvalidOperationException("collection.detections.count received an empty list and emptyPolicy=fail.");
        var diag=CoordinateValidation.Diagnostics(Type,("count",items.Count),("empty",items.Count==0),("emptyPolicy",emptyPolicy)); return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"count",VisionValue.Integer(items.Count)},{"isEmpty",VisionValue.Boolean(items.Count==0)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"count",items.Count},{"diagnostics",diag},{"emptyPolicy",emptyPolicy}}));
    }
}
