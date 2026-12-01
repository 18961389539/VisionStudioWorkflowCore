namespace VisionStudio.Engine;

/// <summary>
/// Output-contract helpers that do not rewrite the catalog.
///
/// The catalog used to be post-processed here by three rules: an <c>Unimplemented</c> list that stripped ports no
/// executor ever emitted (coordinate.distance's frame/unit/coincident, geometry.angle's degrees/radians/quadrant,
/// flow.parallel's branchCount/joined, …), an <c>OverlayProducers</c> whitelist that decided which nodes may publish an
/// <c>overlay</c> image port, and a per-node patch that weakened required flags. All three made the source catalog
/// disagree with /api/catalog and all three went stale (flow.loopEnd's ports were already gone; 118 nodes declared an
/// overlay port they never produced; 38 declared a <c>preview</c> port nothing emits). Every dead declaration has been
/// removed from its own catalog, region.toDetections really emits emitted/truncated/totalArea, image.colorConvert
/// declares channel2/channel3 optional itself, and only the 16 overlay-image producers declare <c>overlay</c>.
/// The catalog is now published exactly as written: a declared output must be produced, and a produced output must be
/// declared. <c>NodeOutputContractTests</c> enforces that.
/// </summary>
internal static class NodeOutputContracts
{
    /// <summary>Transfer a newly owned resource to the result only after construction and cancellation checks succeed.</summary>
    internal static NodeExecutorResult CreateOwnedResult(IDisposable owner, Func<NodeExecutorResult> create, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = create();
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            try { owner.Dispose(); } catch { /* preserve the original construction error or cancellation */ }
            throw;
        }
    }

    internal static NodeExecutorResult Telemetry(NodeDefinition node, NodeCatalogItem catalog, NodeExecutorResult result, double elapsedMs)
    {
        if (catalog.PluginId != "builtin") return result;

        // 只有目录声明的派生端口确实缺失时才复制输出字典（2026-12-01）：旧实现每个内置节点
        // 每帧都无条件 ToDictionary 全量复制 + 一次 LINQ 枚举，即使执行器已经返回了全部端口。
        Dictionary<string, VisionValue>? filled = null;
        foreach (var port in catalog.Outputs)
        {
            if (port.Name is not ("warningCount" or "attemptCount" or "elapsedMs" or "diagnostics")) continue;
            if (HasPort(filled ?? (IReadOnlyDictionary<string, VisionValue>)result.Outputs, port.Name)) continue;

            var value = port.Name switch
            {
                "warningCount" => VisionValue.Integer(Count("warningCount", 0)),
                "attemptCount" => VisionValue.Integer(Count("attemptCount", Count("attempts", 1))),
                "elapsedMs" => VisionValue.Double(elapsedMs),
                _ => VisionValue.String(result.Summary.TryGetValue("diagnostics", out var diagnostic) && diagnostic is string text
                    ? text : System.Text.Json.JsonSerializer.Serialize(new { node = node.Type, valid = true, elapsedMs }))
            };
            filled ??= new Dictionary<string, VisionValue>(result.Outputs, StringComparer.OrdinalIgnoreCase);
            filled[port.Name] = value;
        }
        return filled is null ? result : result with { Outputs = filled };

        // 旧实现先把输出复制成 OrdinalIgnoreCase 字典再判存在；这里保持同一口径，
        // 避免大小写不同但语义相同的端口被重复补一遍。
        static bool HasPort(IReadOnlyDictionary<string, VisionValue> outputs, string name)
        {
            if (outputs.ContainsKey(name)) return true;
            foreach (var key in outputs.Keys)
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        long Count(string key, long fallback)
        {
            if (!result.Summary.TryGetValue(key, out var value) || value is null) return fallback;
            if (value is System.Text.Json.JsonElement json && json.TryGetInt64(out var integer)) return Math.Max(0, integer);
            return long.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out var count) ? Math.Max(0, count) : fallback;
        }
    }
}
