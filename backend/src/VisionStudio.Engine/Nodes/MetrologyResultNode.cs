namespace VisionStudio.Engine.Nodes;

public sealed class MetrologyResultNode : IVisionNodeExecutor
{
    public string Type => "measure.metrologyResult";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var results = context.Require<IReadOnlyList<VisionMetrologyResult>>("results");
        var name = node.GetString("name", "").Trim();
        var index = node.GetDouble("index", 0);
        if (name.Length > 128)
            throw new InvalidOperationException("Metrology result object name must be at most 128 characters.");
        if (name.Length == 0 && (!double.IsFinite(index) || index < 0 || index > 511 || index != Math.Truncate(index)))
            throw new InvalidOperationException("Metrology result index must be an integer in 0..511.");
        if (results.Count > 512)
            throw new InvalidOperationException("Metrology result list must contain at most 512 objects.");
        VisionMetrologyResult? selected = null;
        var matchingNames = 0;
        var indices = new HashSet<int>();
        var normalizedNames = new Dictionary<string, int>(StringComparer.Ordinal);
        var conflicts = new List<object>();
        foreach (var item in results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is null)
                throw new InvalidOperationException("Metrology result list contains a null object.");
            if (item.Index is < 0 or > 511)
                throw new InvalidOperationException($"Metrology result object index {item.Index} must be in 0..511.");
            if (!indices.Add(item.Index))
                throw new InvalidOperationException($"Metrology result index {item.Index} is not unique; each authored object must have its own index.");

            // 名称契约只在按名字选择时生效；按 authored index 选择时重名不影响定位。
            var normalized = (item.Name ?? "").Trim();
            if (name.Length > 0)
            {
                if (normalized.Length == 0)
                    conflicts.Add(new { index = item.Index, name = item.Name, conflict = "blank-name" });
                else if (normalizedNames.TryGetValue(normalized, out var firstIndex))
                    conflicts.Add(new { index = item.Index, name = normalized, conflict = "duplicate-name", firstIndex });
                else
                    normalizedNames.Add(normalized, item.Index);
            }

            if (name.Length > 0 ? string.Equals(normalized, name, StringComparison.Ordinal) : item.Index == (int)index)
            {
                selected = item;
                matchingNames++;
            }
        }
        if (name.Length > 0 && matchingNames > 1)
            conflicts.Add(new { index = -1, name, conflict = "ambiguous-selection", matches = matchingNames });
        // 结果清单让 UI 在选择前就能显示名称、序号与几何摘要；名称歧义时不标记任何对象为 selected。
        var manifestJson = BuildManifest(results, name.Length == 0 || matchingNames == 1 ? selected : null);

        if (conflicts.Count > 0)
        {
            var conflictJson = System.Text.Json.JsonSerializer.Serialize(conflicts);
            var failDiag = CoordinateValidation.Diagnostics(Type,
                ("selector", name.Length > 0 ? "name" : "index"), ("found", false),
                ("status", "name-conflict"), ("reason", "authored-name-conflict"),
                ("count", results.Count), ("conflictCount", conflicts.Count), ("conflictsJson", conflictJson),
                ("requestedName", name), ("resultsJson", manifestJson));
            return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(false), ["count"] = VisionValue.Integer(results.Count),
                ["name"] = VisionValue.String(name), ["kind"] = VisionValue.String(""),
                ["authoredId"] = VisionValue.Integer(-1), ["status"] = VisionValue.String("name-conflict"),
                ["reason"] = VisionValue.String("authored-name-conflict"), ["geometryValid"] = VisionValue.Boolean(false),
                ["conflictsJson"] = VisionValue.String(conflictJson), ["resultsJson"] = VisionValue.String(manifestJson),
                ["diagnostics"] = VisionValue.String(failDiag)
            }, new Dictionary<string, object?>
            {
                ["found"] = false, ["status"] = "name-conflict", ["reason"] = "authored-name-conflict",
                ["conflictCount"] = conflicts.Count, ["conflictsJson"] = conflictJson,
                ["resultsJson"] = manifestJson, ["diagnostics"] = failDiag
            }));
        }

        var found = selected?.Found == true;
        if (found) ValidateGeometry(selected!);
        cancellationToken.ThrowIfCancellationRequested();
        var selectedIndex = selected?.Index ?? (name.Length > 0 ? -1 : (int)index);
        var status = found ? "found" : selected is null ? "not-found" : "not-measured";
        var reason = found ? "ok" : status == "not-found" ? "authored-object-not-found" : "measurement-failed";
        var diag = CoordinateValidation.Diagnostics(Type,
            ("selector", name.Length > 0 ? "name" : "index"), ("requestedName", name),
            ("requestedIndex", name.Length > 0 ? null : (object)(int)index),
            ("found", found), ("status", status), ("reason", reason),
            ("count", results.Count), ("selectedIndex", selectedIndex), ("selectedName", selected?.Name ?? name),
            ("kind", selected?.Kind), ("geometryValid", found),
            ("qualityStatus", selected?.QualityStatus), ("qualityKnown", selected?.QualityKnown),
            ("resultsJson", manifestJson));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found), ["count"] = VisionValue.Integer(results.Count),
            ["authoredId"] = VisionValue.Integer(selectedIndex), ["status"] = VisionValue.String(status),
            ["reason"] = VisionValue.String(reason), ["geometryValid"] = VisionValue.Boolean(found),
            ["name"] = VisionValue.String(selected?.Name ?? name), ["kind"] = VisionValue.String(selected?.Kind ?? ""),
            ["resultsJson"] = VisionValue.String(manifestJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (found)
        {
            if (selected!.Center is { } center) outputs["center"] = VisionValue.Point(center);
            if (selected.Circle is { } circle) { outputs["circle"] = VisionValue.Circle(circle); outputs["radius"] = VisionValue.Double(circle.Radius); }
            if (selected.Line is { } line) outputs["line"] = VisionValue.Line(line);
            if (selected.Rectangle is { } rectangle) outputs["rectangle"] = VisionValue.Rectangle(rectangle);
            if (selected.Pose is { } pose) outputs["pose"] = VisionValue.Pose(pose);
            if (selected.ResidualPx is { } residual) outputs["residual"] = VisionValue.Double(residual);
            // 质量证据随几何一起下传：ellipse/rectangle2 原生不给残差，下游必须能看到 unknown。
            outputs["qualityStatus"] = VisionValue.String(selected.QualityStatus ?? "unknown");
            outputs["qualityKnown"] = VisionValue.Boolean(selected.QualityKnown == true);
        }
        // 失败时任何几何端口都不赋值，geometryValid=false 明确告知下游不能沿用上一轮缓存。
        return ValueTask.FromResult(new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["found"] = found, ["name"] = selected?.Name ?? name, ["index"] = selectedIndex,
            ["authoredId"] = selectedIndex, ["status"] = status, ["reason"] = reason, ["geometryValid"] = found,
            ["kind"] = selected?.Kind, ["selector"] = name.Length > 0 ? "name" : "index",
            ["resultsJson"] = manifestJson, ["diagnostics"] = diag
        }));
    }

    /// <summary>结果清单：每个授权对象一行，含序号、名称、类型、状态与几何摘要，用于 UI 预览并支持按名/按序核对。</summary>
    private static string BuildManifest(IReadOnlyList<VisionMetrologyResult> results, VisionMetrologyResult? selected)
    {
        var items = new List<object>(results.Count);
        foreach (var item in results)
        {
            var geometry = new Dictionary<string, object?>(StringComparer.Ordinal);
            // 失败对象可能携带上一轮的陈旧/非有限几何：清单只预览成功对象，且非有限值写 null，
            // 不能让 JSON 序列化抢先抛错而掩盖真正的几何校验或 not-measured 语义。
            if (item.Found)
            {
                if (item.Center is { } center) geometry["center"] = new { x = Finite(center.X), y = Finite(center.Y) };
                if (item.Circle is { } circle) geometry["circle"] = new { x = Finite(circle.X), y = Finite(circle.Y), radius = Finite(circle.Radius) };
                if (item.Line is { } line)
                    geometry["line"] = new
                    {
                        start = new { x = Finite(line.Start.X), y = Finite(line.Start.Y) },
                        end = new { x = Finite(line.End.X), y = Finite(line.End.Y) }
                    };
                if (item.Rectangle is { } rectangle)
                    geometry["rectangle"] = new { x = Finite(rectangle.X), y = Finite(rectangle.Y), width = Finite(rectangle.Width), height = Finite(rectangle.Height), angleDeg = Finite(rectangle.AngleDeg) };
                if (item.Pose is { } pose) geometry["pose"] = new { x = Finite(pose.X), y = Finite(pose.Y), thetaDeg = Finite(pose.ThetaDeg) };
                if (item.ResidualPx is { } residual) geometry["residualPx"] = Finite(residual);
            }
            var failureReasons = FailureReasons(item);
            var manifestItem = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["index"] = item.Index,
                ["name"] = item.Name,
                ["kind"] = item.Kind,
                ["found"] = item.Found,
                ["status"] = item.Found ? "found" : "not-measured",
                ["selected"] = ReferenceEquals(item, selected),
                ["geometry"] = geometry.Count == 0 ? null : geometry,
                ["failureReasons"] = failureReasons
            };
            // Quality fields are emitted whenever supplied; absence means no evidence, not pass.
            if (item.QualityStatus is not null) manifestItem["qualityStatus"] = item.QualityStatus;
            if (item.QualityKnown is not null) manifestItem["qualityKnown"] = item.QualityKnown;
            items.Add(manifestItem);
        }
        return System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, results = items });
    }

    private static string[] FailureReasons(VisionMetrologyResult item)
    {
        var reasons = new List<string>();
        if (!item.Found)
        {
            reasons.Add("measurement-failed");
            var status = item.QualityStatus?.Trim().ToLowerInvariant();
            if (status is "add-failure" or "add-failed" or "addfailed") reasons.Add("add-failure");
        }
        if (item.QualityKnown == false || string.Equals(item.QualityStatus, "unknown", StringComparison.OrdinalIgnoreCase))
            reasons.Add("quality-unknown");
        if (string.Equals(item.QualityStatus, "residual-exceeded", StringComparison.OrdinalIgnoreCase))
            reasons.Add("residual-exceeded");
        if (item.QualityStatus is { Length: > 0 } qualityStatus
            && reasons.All(reason => reason != qualityStatus)
            && qualityStatus is not ("ok" or "passed" or "pass"))
            reasons.Add(qualityStatus);
        return reasons.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static double? Finite(double value) => double.IsFinite(value) ? value : null;

    private static void ValidateGeometry(VisionMetrologyResult result)
    {
        var prefix = $"Metrology result '{result.Name}' (index {result.Index})";
        if (result.Center is { } center) CoordinateValidation.RequireFinitePoint(center, prefix + ".center");
        if (result.Circle is { } circle)
        {
            CoordinateValidation.RequireFinitePoint(new VisionPoint2D(circle.X, circle.Y), prefix + ".circle.center");
            if (!double.IsFinite(circle.Radius) || circle.Radius <= 0)
                throw new InvalidOperationException($"{prefix} circle radius must be finite and positive.");
        }
        if (result.Line is { } line) CoordinateValidation.RequireLine(line, prefix + ".line");
        if (result.Rectangle is { } rectangle)
        {
            CoordinateValidation.RequireFinitePoint(new VisionPoint2D(rectangle.X, rectangle.Y), prefix + ".rectangle.center");
            CoordinateValidation.RequireFinite(rectangle.AngleDeg, prefix + ".rectangle.angleDeg");
            if (!double.IsFinite(rectangle.Width) || !double.IsFinite(rectangle.Height) || rectangle.Width <= 0 || rectangle.Height <= 0)
                throw new InvalidOperationException($"{prefix} rectangle dimensions must be finite and positive.");
        }
        if (result.Pose is { } pose)
        {
            CoordinateValidation.RequireFinitePoint(new VisionPoint2D(pose.X, pose.Y), prefix + ".pose.center");
            CoordinateValidation.RequireFinite(pose.ThetaDeg, prefix + ".pose.thetaDeg");
        }
        if (result.ResidualPx is { } residual && (!double.IsFinite(residual) || residual < 0))
            throw new InvalidOperationException($"{prefix} residual must be finite and non-negative.");
    }
}
