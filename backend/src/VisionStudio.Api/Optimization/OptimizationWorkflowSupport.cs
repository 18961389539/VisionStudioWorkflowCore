using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using VisionStudio.Optimization;

namespace VisionStudio.Api;

/// <summary>自动调参的基线工作流/参数辅助：读参数、生成候选范围、回写参数、离线回放采样。</summary>
public static class OptimizationWorkflowSupport
{
    private static readonly string[] CirclePreferredParameters = ["minContrast", "radialBand", "sigma", "caliperCount"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public static IReadOnlyDictionary<string, double> ReadNumericParameters(NodeDefinition node)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        if (node.Parameters is null) return values;
        foreach (var pair in node.Parameters)
        {
            if (TryReadNumber(pair.Value, out var number)) values[pair.Key] = number;
        }
        return values;
    }

    public static WorkflowDefinition WithNodeParameters(
        WorkflowDefinition workflow, string nodeId, IReadOnlyDictionary<string, double> parameters)
    {
        var nodes = workflow.Nodes.Select(node =>
        {
            if (!node.Id.Equals(nodeId, StringComparison.OrdinalIgnoreCase)) return node;
            var updated = node.Parameters is null
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(node.Parameters, StringComparer.Ordinal);
            foreach (var pair in parameters)
                updated[pair.Key] = JsonSerializer.SerializeToElement(pair.Value);
            return node with { Parameters = updated };
        }).ToArray();
        return workflow with { Nodes = nodes };
    }

    public static string SerializeWorkflow(WorkflowDefinition workflow) => JsonSerializer.Serialize(workflow, JsonOptions);

    public static WorkflowDefinition? DeserializeWorkflow(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<WorkflowDefinition>(json, JsonOptions); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// 由节点当前参数生成确定性搜索范围：
    /// 圆拟合类节点优先使用 minContrast/radialBand/sigma/caliperCount；
    /// 其余节点取当前数值参数（最多 4 个），围绕当前值 ±50% 并在目录 Min/Max 内裁剪。
    /// </summary>
    public static IReadOnlyList<ParameterRange> BuildRanges(
        NodeDefinition node,
        IReadOnlyDictionary<string, double> currentParameters,
        IReadOnlyList<string>? preferredParameters = null)
    {
        var catalog = BuiltInNodeCatalog.Items.FirstOrDefault(item =>
            item.Type.Equals(node.Type, StringComparison.OrdinalIgnoreCase));
        var descriptors = catalog?.Parameters.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, ParameterDescriptor>(StringComparer.OrdinalIgnoreCase);
        var preferred = preferredParameters is { Count: > 0 }
            ? preferredParameters
            : node.Type.Contains("circle", StringComparison.OrdinalIgnoreCase) &&
              node.Type.StartsWith("measure.", StringComparison.OrdinalIgnoreCase)
                ? CirclePreferredParameters
                : [];
        var names = preferred
            .Where(name => currentParameters.ContainsKey(name))
            .Concat(descriptors.Values
                .Where(descriptor => descriptor.Type == "number" && !descriptor.Internal && currentParameters.ContainsKey(descriptor.Name))
                .OrderBy(descriptor => descriptor.Name, StringComparer.Ordinal)
                .Select(descriptor => descriptor.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToArray();

        var ranges = new List<ParameterRange>(names.Length);
        foreach (var name in names)
        {
            var current = currentParameters[name];
            if (!double.IsFinite(current) || current < 0) continue;
            descriptors.TryGetValue(name, out var descriptor);
            var currentStep = descriptor?.Step is { } step && double.IsFinite(step) && step > 0 ? step : 0;
            var span = Math.Max(Math.Abs(current) * 0.5, currentStep * 2);
            if (span <= 0) span = 1;
            var min = descriptor?.Min is { } catalogMin && double.IsFinite(catalogMin) ? Math.Max(catalogMin, current - span) : current - span;
            var max = descriptor?.Max is { } catalogMax && double.IsFinite(catalogMax) ? Math.Min(catalogMax, current + span) : current + span;
            if (!(max > min))
            {
                min = current - Math.Max(span, 1);
                max = current + Math.Max(span, 1);
            }
            var stepSize = currentStep > 0 ? currentStep : Math.Round((max - min) / 4, 6);
            if (!(stepSize > 0)) stepSize = Math.Round((max - min) / 4, 6);
            if (!(stepSize > 0)) stepSize = 1;
            // 避免网格维度超过 20 个步进（候选采样会覆盖，但过密步进会丢失当前值的合法近邻）。
            var spanSteps = (max - min) / stepSize;
            if (spanSteps > 20) stepSize = Math.Round((max - min) / 20, 6);
            if (!(stepSize > 0)) stepSize = 1;
            ranges.Add(new ParameterRange(name, Math.Round(min, 6), Math.Round(max, 6), stepSize, current));
        }
        return ranges;
    }

    public static IReadOnlyList<string> CheckWorkflowSafety(WorkflowDefinition workflow)
    {
        var blockers = new List<string>();
        foreach (var node in workflow.Nodes)
        {
            if (BuiltInNodeTypes.Is(node, BuiltInNodeTypes.CameraSyncCapture))
            {
                blockers.Add($"节点 {node.Id} ({node.Type}) 为同步多相机采集，暂不支持离线自动调参。");
                continue;
            }
            if (node.Type.Equals("image.acquire", StringComparison.OrdinalIgnoreCase)) continue; // 离线回放由数据集输入替换采集节点
            var catalog = BuiltInNodeCatalog.Items.FirstOrDefault(item =>
                item.Type.Equals(node.Type, StringComparison.OrdinalIgnoreCase));
            var hasSideEffect = catalog?.Actions?.Any(action => action.Kind is
                NodeActionKind.DeviceWrite or NodeActionKind.RobotCommand or NodeActionKind.ExternalCall) == true
                || node.Type.StartsWith("device.", StringComparison.OrdinalIgnoreCase)
                || node.Type.StartsWith("robot.", StringComparison.OrdinalIgnoreCase)
                || node.Type.StartsWith("output.http", StringComparison.OrdinalIgnoreCase)
                || node.Type.StartsWith("output.notify", StringComparison.OrdinalIgnoreCase)
                || node.Type.StartsWith("output.database", StringComparison.OrdinalIgnoreCase);
            if (hasSideEffect)
                blockers.Add($"节点 {node.Id} ({node.Type}) 含设备或外部副作用，自动调参只允许离线计算节点。");
        }
        return blockers;
    }

    private static bool TryReadNumber(JsonElement element, out double value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetDouble(out value) && double.IsFinite(value);
            case JsonValueKind.String:
                return double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                    && double.IsFinite(value);
            default:
                value = 0;
                return false;
        }
    }
}

/// <summary>
/// 隔离离线回放采样器：把候选参数写回基线工作流节点，用数据集样本的已存回放输入或媒体图像执行；
/// persistTrace=false 不污染生产追溯，且启动前已拒绝含设备副作用的工作流。
/// </summary>
internal sealed class ReplayOptimizationSampleRunner(
    string sessionId,
    string nodeId,
    WorkflowDefinition baseWorkflow,
    OfflineReplayService replay,
    MediaLibraryService media) : IOptimizationSampleRunner
{
    public async Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
    {
        if (request.Item.SourceKind is not ("TRACE" or "MEDIA") || string.IsNullOrWhiteSpace(request.Item.SourceRef))
            throw new ApiValidationException($"Dataset item '{request.Item.ItemId}' is missing source kind/reference.");
        var candidateWorkflow = OptimizationWorkflowSupport.WithNodeParameters(baseWorkflow, nodeId, request.Parameters);
        var traceSource = $"Optimization:{sessionId}:{request.CandidateId}";
        OfflineReplayResult result;
        if (request.Item.SourceKind == "TRACE")
        {
            result = await replay.ExecuteAsync(
                request.Item.SourceRef,
                new OfflineReplayRequest(candidateWorkflow, new VisionRunOptions(DebugRunMode.Full) { CaptureReplayInput = false }),
                traceSource, ct, persistReplayInput: false, persistTrace: false);
        }
        else
        {
            var path = media.ResolveItemPath(request.Item.SourceRef);
            result = await replay.ExecuteImageAsync(
                request.Item.SourceRef, path, candidateWorkflow, traceSource,
                new VisionRunOptions(DebugRunMode.Full) { CaptureReplayInput = false },
                ct, persistReplayInput: false, persistTrace: false);
        }

        if (!result.Success)
            return new OptimizationSampleOutcome(
                request.Item.ItemId, request.Item.ExpectedDisposition, "ERROR", false,
                result.TotalDurationMs, Error: result.Error ?? result.HaltReason ?? "replay failed");

        var report = result.NodeReports.LastOrDefault(item =>
            item.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase));
        double? value = report is null ? null : ReadNumber(report.Summary, "value", "measuredValue");
        double? nominal = report is null ? null : ReadNumber(report.Summary, "nominal");
        string? unit = report is null ? null : ReadText(report.Summary, "unit");
        string? coordinateFrame = report is null ? null : (ReadText(report.Summary, "coordinateFrame") ?? ReadText(report.Summary, "frame"));
        var defectTypes = ExtractDetectedDefectTypes(result.NodeReports);
        var actualDisposition = VisionStudio.Abstractions.QualityDispositions.ToWireString(
            VisionStudio.Abstractions.QualityDispositions.Resolve(result.Success, result.QualityDisposition));
        return new OptimizationSampleOutcome(
            request.Item.ItemId,
            request.Item.ExpectedDisposition,
            actualDisposition,
            true,
            result.TotalDurationMs,
            value,
            nominal,
            defectTypes,
            MeasurementUnit: unit,
            CoordinateFrame: coordinateFrame);
    }

    /// <summary>
    /// 从节点报告中提取实际检出的缺陷类型：
    /// 明确区分“缺陷节点执行过”与“节点实际检出缺陷”——执行成功但 count=0 / found=false / passed=true 时，不计入缺陷覆盖。
    /// </summary>
    public static IReadOnlyList<string> ExtractDetectedDefectTypes(IReadOnlyList<NodeRunReport> nodeReports)
    {
        var detected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in nodeReports)
        {
            if (!item.Success || !item.NodeType.StartsWith("defect.", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!DidDetectDefect(item.Summary))
                continue;

            var explicitType = ReadText(item.Summary, "defectType") ?? ReadText(item.Summary, "className");
            if (!string.IsNullOrWhiteSpace(explicitType))
            {
                detected.Add(explicitType);
            }
            else if (item.Summary.TryGetValue("defectTypes", out var listRaw) && listRaw is IEnumerable<object?> list)
            {
                foreach (var entry in list)
                {
                    var text = entry?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text)) detected.Add(text);
                }
            }
            else
            {
                detected.Add(item.NodeType);
            }
        }
        return detected.ToArray();
    }

    private static bool DidDetectDefect(IReadOnlyDictionary<string, object?> summary)
    {
        if (summary.Count == 0) return false;
        var count = ReadNumber(summary, "defectCount", "count", "blobCount", "matchCount");
        if (count is not null) return count.Value > 0;

        var detectedFlag = ReadBoolean(summary, "detected", "found", "hasDefect", "isDefect");
        if (detectedFlag is not null) return detectedFlag.Value;

        var passedFlag = ReadBoolean(summary, "passed", "ok");
        if (passedFlag is not null) return !passedFlag.Value;

        return false;
    }

    private static bool? ReadBoolean(IReadOnlyDictionary<string, object?> summary, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!summary.TryGetValue(key, out var raw) || raw is null) continue;
            if (raw is bool b) return b;
            if (raw is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.True) return true;
                if (je.ValueKind == JsonValueKind.False) return false;
            }
            if (raw is string s && bool.TryParse(s, out var parsed)) return parsed;
        }
        return null;
    }

    private static double? ReadNumber(IReadOnlyDictionary<string, object?> summary, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!summary.TryGetValue(key, out var raw) || raw is null) continue;
            switch (raw)
            {
                case double number when double.IsFinite(number):
                    return number;
                case float single when float.IsFinite(single):
                    return single;
                case int integer:
                    return integer;
                case long integer:
                    return integer;
                case decimal decimalNumber:
                    return (double)decimalNumber;
                case string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed):
                    return parsed;
                case JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out var jsonNumber):
                    return jsonNumber;
            }
        }
        return null;
    }

    private static string? ReadText(IReadOnlyDictionary<string, object?> summary, string key)
    {
        if (!summary.TryGetValue(key, out var raw) || raw is null) return null;
        return raw switch
        {
            string text => text.Trim(),
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()?.Trim(),
            _ => Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim()
        };
    }
}
