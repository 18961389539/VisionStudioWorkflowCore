using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;

namespace VisionStudio.AI.Workflow;

public sealed record GeneratedWorkflowCandidate(
    string PlanId,
    string Name,
    string PrimaryTuneNodeId,
    IReadOnlyList<string> Algorithms,
    WorkflowDefinition Workflow,
    bool Compiled,
    IReadOnlyList<string> CompileErrors);

/// <summary>
/// 复合检测工作流生成器：
/// 根据解析后的多检测目标、图像质量与推荐算法，生成可编译的离线检测工作流（含定位、多分支检测、逻辑合并与 OK/NG 判定），
/// 并强制通过编译器/结构校验。
/// </summary>
public sealed class CompositeWorkflowGenerator(
    Func<WorkflowDefinition, IReadOnlyList<string>>? workflowValidator = null)
{
    public IReadOnlyList<GeneratedWorkflowCandidate> GenerateCandidates(
        RequirementParseResult parsed,
        ImageQualityReport? quality,
        IReadOnlyList<AlgorithmRecommendation> recommendations,
        string cameraId,
        int maxCandidates = 3)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        var normalizedCamera = string.IsNullOrWhiteSpace(cameraId) ? "virtual-1" : cameraId.Trim();
        var timeoutMs = parsed.MaxCycleTimeMs is > 0
            ? Math.Max(200, (int)Math.Ceiling(parsed.MaxCycleTimeMs.Value * 2))
            : 1500;
        var needDenoise = quality is { AnalyzedCount: > 0 } && quality.Issues.Any(i => i.Contains("噪声") || i.Contains("清晰度"));

        var candidates = new List<GeneratedWorkflowCandidate>();

        // 方案 1：标准多目标复合检测（定位 + 各目标并行检测分支 + 逻辑与合并 + 结果）
        candidates.Add(BuildCompositeCandidate(
            planId: "COMP-A",
            name: "标准多目标复合检测方案",
            parsed: parsed,
            recommendations: recommendations,
            cameraId: normalizedCamera,
            timeoutMs: timeoutMs,
            includePreprocessFilter: needDenoise,
            strictMode: false));

        // 方案 2：高灵敏度方案（降低匹配阈值与边缘对比度，适合零漏检/低对比度场景）
        candidates.Add(BuildCompositeCandidate(
            planId: "COMP-B",
            name: "高灵敏度零漏检强化方案",
            parsed: parsed,
            recommendations: recommendations,
            cameraId: normalizedCamera,
            timeoutMs: timeoutMs,
            includePreprocessFilter: true,
            strictMode: true));

        // 方案 3：轻量高速方案（省去滤波与次要分支，优先保证 P99 节拍）
        candidates.Add(BuildCompositeCandidate(
            planId: "COMP-C",
            name: "轻量高速节拍优先方案",
            parsed: parsed,
            recommendations: recommendations,
            cameraId: normalizedCamera,
            timeoutMs: timeoutMs,
            includePreprocessFilter: false,
            strictMode: false,
            lightweight: true));

        return candidates.Take(Math.Clamp(maxCandidates, 1, 5)).ToArray();
    }

    private GeneratedWorkflowCandidate BuildCompositeCandidate(
        string planId,
        string name,
        RequirementParseResult parsed,
        IReadOnlyList<AlgorithmRecommendation> recommendations,
        string cameraId,
        int timeoutMs,
        bool includePreprocessFilter,
        bool strictMode,
        bool lightweight = false)
    {
        var nodes = new List<NodeDefinition>();
        var edges = new List<EdgeDefinition>();
        var algorithms = new List<string> { "image.acquire" };

        nodes.Add(Node("acquire", "image.acquire", "图像采集", 60, 200, new()
        {
            ["cameraId"] = cameraId,
            ["timeoutMs"] = timeoutMs,
            ["requireNonEmpty"] = true
        }));

        var imageSourceId = "acquire";
        var xCursor = 260.0;

        if (includePreprocessFilter)
        {
            algorithms.Add("image.filter");
            nodes.Add(Node("preprocess", "image.filter", "降噪增强", xCursor, 200, new()
            {
                ["operation"] = "gaussian",
                ["kernelSize"] = 3,
                ["sigma"] = 1.0
            }));
            edges.Add(Data("e-acq-pre", "acquire", "image", "preprocess", "image"));
            edges.Add(Control("c-acq-pre", "acquire", "next", "preprocess", "exec"));
            imageSourceId = "preprocess";
            xCursor += 200;
        }

        // 定位节点
        algorithms.Add("match.template");
        var minScore = strictMode ? 0.52 : 0.65;
        nodes.Add(Node("locate", "match.template", "基准模板定位", xCursor, 200, new()
        {
            ["angleMin"] = -parsed.AllowedRotationDeg,
            ["angleMax"] = parsed.AllowedRotationDeg,
            ["minScore"] = minScore
        }));
        edges.Add(Data("e-img-locate", imageSourceId, "image", "locate", "image"));
        edges.Add(Control("c-src-locate", imageSourceId, "next", "locate", "exec"));
        xCursor += 220;

        var inspectionTargets = parsed.Targets
            .Where(t => t.Category != InspectionTargetCategory.Localization)
            .ToList();
        if (lightweight && inspectionTargets.Count > 2)
            inspectionTargets = inspectionTargets.Take(2).ToList();

        var checkOutputs = new List<(string NodeId, string Port)>();
        var primaryTuneNodeId = "locate";
        var lastControlNodeId = "locate";

        for (var i = 0; i < inspectionTargets.Count; i++)
        {
            var target = inspectionTargets[i];
            var yPos = 80 + i * 160;
            var branchId = $"inspect-{i + 1}";

            if (target.Category is InspectionTargetCategory.AlignmentOrAngle or InspectionTargetCategory.Dimension or InspectionTargetCategory.HeightOr3D)
            {
                algorithms.Add("measure.caliperCircle");
                nodes.Add(Node(branchId, "measure.caliperCircle", target.Name, xCursor, yPos, new()
                {
                    ["centerX"] = 320,
                    ["centerY"] = 240,
                    ["radius"] = 60,
                    ["caliperCount"] = lightweight ? 36 : 72,
                    ["minContrast"] = strictMode ? 5 : 10,
                    ["sigma"] = 1.0,
                    ["maxFitError"] = strictMode ? 1.5 : 1.0
                }));
                edges.Add(Data($"e-img-{branchId}", imageSourceId, "image", branchId, "image"));
                edges.Add(Control($"c-{lastControlNodeId}-{branchId}", lastControlNodeId, "next", branchId, "exec"));

                var checkId = $"check-{i + 1}";
                algorithms.Add("value.range");
                nodes.Add(Node(checkId, "value.range", $"{target.Name}公差", xCursor + 220, yPos, new()
                {
                    ["min"] = 45.0,
                    ["max"] = 75.0,
                    ["boundPolicy"] = "inclusive"
                }));
                edges.Add(Data($"e-val-{branchId}", branchId, "radius", checkId, "value"));
                edges.Add(Control($"c-{branchId}-{checkId}", branchId, "next", checkId, "exec"));

                checkOutputs.Add((checkId, "pass"));
                lastControlNodeId = checkId;
                if (primaryTuneNodeId == "locate") primaryTuneNodeId = branchId;
            }
            else
            {
                algorithms.Add("image.threshold");
                nodes.Add(Node(branchId, "image.threshold", target.Name, xCursor, yPos, new()
                {
                    ["mode"] = "manual",
                    ["threshold"] = strictMode ? 65 : 85,
                    ["maxValue"] = 255
                }));
                edges.Add(Data($"e-img-{branchId}", imageSourceId, "image", branchId, "image"));
                edges.Add(Control($"c-{lastControlNodeId}-{branchId}", lastControlNodeId, "next", branchId, "exec"));

                var checkId = $"check-{i + 1}";
                algorithms.Add("value.range");
                nodes.Add(Node(checkId, "value.range", $"{target.Name}占比判定", xCursor + 220, yPos, new()
                {
                    ["min"] = 0.01,
                    ["max"] = 0.95,
                    ["boundPolicy"] = "inclusive"
                }));
                edges.Add(Data($"e-val-{branchId}", branchId, "foregroundRatio", checkId, "value"));
                edges.Add(Control($"c-{branchId}-{checkId}", branchId, "next", checkId, "exec"));

                checkOutputs.Add((checkId, "pass"));
                lastControlNodeId = checkId;
                if (primaryTuneNodeId == "locate") primaryTuneNodeId = branchId;
            }
        }

        // 合并判定输出
        var resultX = xCursor + 460;
        var finalPassSource = CombineBooleans(nodes, edges, checkOutputs, ref lastControlNodeId, resultX - 180);

        algorithms.Add("flow.result");
        nodes.Add(Node("result", "flow.result", "综合 OK/NG 判定", resultX, 200, new()
        {
            ["okLabel"] = "OK",
            ["ngLabel"] = "NG",
            ["reviewLabel"] = "REVIEW",
            ["sticky"] = true
        }));
        edges.Add(Data("e-final-pass", finalPassSource.NodeId, finalPassSource.Port, "result", "pass"));
        edges.Add(Control($"c-{lastControlNodeId}-result", lastControlNodeId, "next", "result", "exec"));

        var workflow = new WorkflowDefinition(
            Id: $"ai-{planId.ToLowerInvariant()}-{Guid.NewGuid():N}"[..18],
            Name: $"{name}（{parsed.Targets.Count - 1}项检测）",
            Nodes: nodes,
            Edges: edges);

        var errors = ValidateWorkflow(workflow);
        return new GeneratedWorkflowCandidate(
            PlanId: planId,
            Name: name,
            PrimaryTuneNodeId: primaryTuneNodeId,
            Algorithms: algorithms.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Workflow: workflow,
            Compiled: errors.Count == 0,
            CompileErrors: errors);
    }

    private IReadOnlyList<string> ValidateWorkflow(WorkflowDefinition workflow)
    {
        if (workflowValidator is not null)
            return workflowValidator(workflow);

        var errors = new List<string>();
        if (workflow.Nodes.Count == 0)
            errors.Add("工作流不能为空。");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in workflow.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
                errors.Add("存在空节点 ID。");
            else if (!ids.Add(node.Id))
                errors.Add($"节点 ID '{node.Id}' 重复。");
        }
        return errors;
    }

    private static (string NodeId, string Port) CombineBooleans(
        List<NodeDefinition> nodes,
        List<EdgeDefinition> edges,
        List<(string NodeId, string Port)> outputs,
        ref string lastControlNodeId,
        double startX)
    {
        if (outputs.Count == 0)
            return ("locate", "found");
        if (outputs.Count == 1)
            return outputs[0];

        var current = outputs.ToList();
        var round = 0;
        while (current.Count > 1)
        {
            var next = new List<(string NodeId, string Port)>();
            for (var i = 0; i < current.Count; i += 2)
            {
                if (i + 1 >= current.Count)
                {
                    next.Add(current[i]);
                    continue;
                }
                var combineId = $"combine-{round + 1}-{i / 2 + 1}";
                nodes.Add(Node(combineId, "logic.boolean", $"合并判定 {round + 1}-{i / 2 + 1}",
                    startX + round * 140, 180 + i * 60, new() { ["op"] = "and" }));
                edges.Add(Data($"e-cmb-a-{round}-{i}", current[i].NodeId, current[i].Port, combineId, "a"));
                edges.Add(Data($"e-cmb-b-{round}-{i}", current[i + 1].NodeId, current[i + 1].Port, combineId, "b"));
                edges.Add(Control($"c-{lastControlNodeId}-{combineId}", lastControlNodeId, "next", combineId, "exec"));
                lastControlNodeId = combineId;
                next.Add((combineId, "result"));
            }
            current = next;
            round++;
        }
        return current[0];
    }

    private static NodeDefinition Node(string id, string type, string name, double x, double y, Dictionary<string, object?> parameters)
    {
        var jsonParams = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in parameters)
            jsonParams[pair.Key] = JsonSerializer.SerializeToElement(pair.Value);
        return new NodeDefinition(id, type, name, new NodePosition(x, y), jsonParams);
    }

    private static EdgeDefinition Data(string id, string src, string srcPort, string dst, string dstPort)
        => new(id, src, srcPort, dst, dstPort, EdgeKinds.Data);

    private static EdgeDefinition Control(string id, string src, string srcPort, string dst, string dstPort)
        => new(id, src, srcPort, dst, dstPort, EdgeKinds.Control);
}
