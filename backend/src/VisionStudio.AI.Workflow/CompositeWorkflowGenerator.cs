using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;

namespace VisionStudio.AI.Workflow;

public sealed record RequirementCoverageItem(
    string TargetId,
    string TargetName,
    InspectionTargetCategory Category,
    string Algorithm,
    bool Covered,
    string Status,
    string? MissingReason = null);

public sealed record GeneratedWorkflowCandidate(
    string PlanId,
    string Name,
    string PrimaryTuneNodeId,
    IReadOnlyList<string> Algorithms,
    WorkflowDefinition Workflow,
    bool Compiled,
    IReadOnlyList<string> CompileErrors,
    IReadOnlyList<RequirementCoverageItem>? RequirementCoverage = null,
    bool AllRequirementsCovered = true,
    IReadOnlyList<string>? CoverageWarnings = null);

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
        var hasDepthChannel = quality?.SampleMetrics.Any(m => m.HasDepthChannel) ?? false;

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
            strictMode: false,
            hasDepthChannel: hasDepthChannel));

        // 方案 2：高灵敏度方案（降低匹配阈值与边缘对比度，适合零漏检/低对比度场景）
        candidates.Add(BuildCompositeCandidate(
            planId: "COMP-B",
            name: "高灵敏度零漏检强化方案",
            parsed: parsed,
            recommendations: recommendations,
            cameraId: normalizedCamera,
            timeoutMs: timeoutMs,
            includePreprocessFilter: true,
            strictMode: true,
            hasDepthChannel: hasDepthChannel));

        // 方案 3：轻量高速方案（省去滤波并降低采样点数，但保留全部必检目标，不丢弃任何检测需求）
        candidates.Add(BuildCompositeCandidate(
            planId: "COMP-C",
            name: "轻量高速节拍优先方案",
            parsed: parsed,
            recommendations: recommendations,
            cameraId: normalizedCamera,
            timeoutMs: timeoutMs,
            includePreprocessFilter: false,
            strictMode: false,
            hasDepthChannel: hasDepthChannel,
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
        bool hasDepthChannel,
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

        var coverage = new List<RequirementCoverageItem>();
        foreach (var locTarget in parsed.Targets.Where(t => t.Category == InspectionTargetCategory.Localization))
        {
            coverage.Add(new RequirementCoverageItem(
                locTarget.TargetId,
                locTarget.Name,
                locTarget.Category,
                "match.template",
                Covered: true,
                Status: "已完成"));
        }

        var coverageWarnings = new List<string>();
        var checkOutputs = new List<(string NodeId, string Port)>();
        var primaryTuneNodeId = "locate";
        var lastControlNodeId = "locate";
        var diameterMultiplierCreated = false;

        for (var i = 0; i < inspectionTargets.Count; i++)
        {
            var target = inspectionTargets[i];
            var yPos = 80 + i * 160;
            var branchId = $"inspect-{i + 1}";
            var checkId = $"check-{i + 1}";

            switch (target.Category)
            {
                case InspectionTargetCategory.Dimension:
                {
                    var isDiameter = ContainsAny(target.Name, "直径", "孔径", "diameter")
                        || target.DefectKeywords.Any(k => ContainsAny(k, "直径", "孔径", "diameter"));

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
                    lastControlNodeId = branchId;

                    var valueSourceId = branchId;
                    if (isDiameter)
                    {
                        if (!diameterMultiplierCreated)
                        {
                            algorithms.Add("value.number");
                            nodes.Add(Node("diameter-factor", "value.number", "直径换算系数 (×2)", xCursor, 20, new()
                            {
                                ["value"] = 2.0
                            }));
                            edges.Add(Control($"c-{lastControlNodeId}-diameter-factor", lastControlNodeId, "next", "diameter-factor", "exec"));
                            lastControlNodeId = "diameter-factor";
                            diameterMultiplierCreated = true;
                        }

                        var diameterId = $"diameter-{i + 1}";
                        algorithms.Add("value.arithmetic");
                        nodes.Add(Node(diameterId, "value.arithmetic", $"{target.Name}直径换算", xCursor + 160, yPos, new()
                        {
                            ["op"] = "multiply"
                        }));
                        edges.Add(Data($"e-rad-{branchId}", branchId, "radius", diameterId, "a"));
                        edges.Add(Data($"e-fac-{branchId}", "diameter-factor", "value", diameterId, "b"));
                        edges.Add(Control($"c-{lastControlNodeId}-{diameterId}", lastControlNodeId, "next", diameterId, "exec"));
                        lastControlNodeId = diameterId;
                        valueSourceId = diameterId;
                    }

                    algorithms.Add("value.range");
                    nodes.Add(Node(checkId, "value.range", $"{target.Name}公差", xCursor + 340, yPos, new()
                    {
                        ["min"] = isDiameter ? 9.8 : 45.0,
                        ["max"] = isDiameter ? 10.2 : 75.0,
                        ["boundPolicy"] = "inclusive"
                    }));
                    edges.Add(Data($"e-val-{branchId}", valueSourceId, isDiameter ? "result" : "radius", checkId, "value"));
                    edges.Add(Control($"c-{lastControlNodeId}-{checkId}", lastControlNodeId, "next", checkId, "exec"));

                    checkOutputs.Add((checkId, "pass"));
                    lastControlNodeId = checkId;
                    if (primaryTuneNodeId == "locate") primaryTuneNodeId = branchId;
                    coverage.Add(new RequirementCoverageItem(
                        target.TargetId,
                        target.Name,
                        target.Category,
                        isDiameter ? "measure.caliperCircle + value.arithmetic(×2) + value.range" : "measure.caliperCircle + value.range",
                        Covered: true,
                        Status: "已完成"));
                    break;
                }

                case InspectionTargetCategory.HeightOr3D:
                {
                    if (!hasDepthChannel)
                    {
                        var reason = $"缺少深度图，必检要求“{target.Name}”无法通过 3D 测量实现。";
                        coverageWarnings.Add(reason);
                        coverage.Add(new RequirementCoverageItem(
                            target.TargetId,
                            target.Name,
                            target.Category,
                            "3D 测量",
                            Covered: false,
                            Status: "缺少深度图",
                            MissingReason: reason));
                        break;
                    }

                    algorithms.Add("image.depthScale");
                    nodes.Add(Node(branchId, "image.depthScale", target.Name, xCursor, yPos, new()
                    {
                        ["inputBits"] = 16,
                        ["outputBits"] = "16"
                    }));
                    edges.Add(Data($"e-img-{branchId}", imageSourceId, "image", branchId, "image"));
                    edges.Add(Control($"c-{lastControlNodeId}-{branchId}", lastControlNodeId, "next", branchId, "exec"));

                    algorithms.Add("value.range");
                    nodes.Add(Node(checkId, "value.range", $"{target.Name}高度公差", xCursor + 220, yPos, new()
                    {
                        ["min"] = 0.0,
                        ["max"] = 100.0,
                        ["boundPolicy"] = "inclusive"
                    }));
                    edges.Add(Data($"e-val-{branchId}", branchId, "medianDepth", checkId, "value"));
                    edges.Add(Control($"c-{branchId}-{checkId}", branchId, "next", checkId, "exec"));

                    checkOutputs.Add((checkId, "pass"));
                    lastControlNodeId = checkId;
                    if (primaryTuneNodeId == "locate") primaryTuneNodeId = branchId;
                    coverage.Add(new RequirementCoverageItem(
                        target.TargetId,
                        target.Name,
                        target.Category,
                        "image.depthScale + value.range",
                        Covered: true,
                        Status: "已完成"));
                    break;
                }

                case InspectionTargetCategory.OcrOrCode:
                {
                    algorithms.Add("recognition.ocr");
                    nodes.Add(Node(branchId, "recognition.ocr", target.Name, xCursor, yPos, new()
                    {
                        ["minConfidence"] = strictMode ? 0.65 : 0.75
                    }));
                    edges.Add(Data($"e-img-{branchId}", imageSourceId, "image", branchId, "image"));
                    edges.Add(Control($"c-{lastControlNodeId}-{branchId}", lastControlNodeId, "next", branchId, "exec"));

                    checkOutputs.Add((branchId, "constraintPassed"));
                    lastControlNodeId = branchId;
                    if (primaryTuneNodeId == "locate") primaryTuneNodeId = branchId;
                    coverage.Add(new RequirementCoverageItem(
                        target.TargetId,
                        target.Name,
                        target.Category,
                        "recognition.ocr",
                        Covered: true,
                        Status: "已完成"));
                    break;
                }

                case InspectionTargetCategory.MissingComponent:
                {
                    var thresholdId = $"thresh-{i + 1}";
                    algorithms.Add("image.threshold");
                    nodes.Add(Node(thresholdId, "image.threshold", $"{target.Name}阈值分割", xCursor, yPos, new()
                    {
                        ["mode"] = "manual",
                        ["threshold"] = strictMode ? 65 : 85,
                        ["maxValue"] = 255
                    }));
                    edges.Add(Data($"e-img-{thresholdId}", imageSourceId, "image", thresholdId, "image"));
                    edges.Add(Control($"c-{lastControlNodeId}-{thresholdId}", lastControlNodeId, "next", thresholdId, "exec"));

                    algorithms.Add("region.connectedComponents");
                    nodes.Add(Node(branchId, "region.connectedComponents", $"{target.Name}连通域计数", xCursor + 180, yPos, new()
                    {
                        ["connectivity"] = "8",
                        ["minArea"] = strictMode ? 20 : 40
                    }));
                    edges.Add(Data($"e-th-{branchId}", thresholdId, "image", branchId, "image"));
                    edges.Add(Control($"c-{thresholdId}-{branchId}", thresholdId, "next", branchId, "exec"));

                    algorithms.Add("value.range");
                    nodes.Add(Node(checkId, "value.range", $"{target.Name}数量判定", xCursor + 360, yPos, new()
                    {
                        ["min"] = 1.0,
                        ["max"] = 256.0,
                        ["boundPolicy"] = "inclusive"
                    }));
                    edges.Add(Data($"e-val-{branchId}", branchId, "componentCount", checkId, "value"));
                    edges.Add(Control($"c-{branchId}-{checkId}", branchId, "next", checkId, "exec"));

                    checkOutputs.Add((checkId, "pass"));
                    lastControlNodeId = checkId;
                    if (primaryTuneNodeId == "locate") primaryTuneNodeId = thresholdId;
                    coverage.Add(new RequirementCoverageItem(
                        target.TargetId,
                        target.Name,
                        target.Category,
                        "image.threshold + region.connectedComponents + value.range",
                        Covered: true,
                        Status: "已完成"));
                    break;
                }

                case InspectionTargetCategory.AlignmentOrAngle:
                {
                    algorithms.Add("measure.caliperLine");
                    nodes.Add(Node(branchId, "measure.caliperLine", target.Name, xCursor, yPos, new()
                    {
                        ["caliperCount"] = lightweight ? 12 : 24,
                        ["minContrast"] = strictMode ? 5 : 10
                    }));
                    edges.Add(Data($"e-img-{branchId}", imageSourceId, "image", branchId, "image"));
                    edges.Add(Control($"c-{lastControlNodeId}-{branchId}", lastControlNodeId, "next", branchId, "exec"));

                    algorithms.Add("value.range");
                    nodes.Add(Node(checkId, "value.range", $"{target.Name}方向角覆盖", xCursor + 220, yPos, new()
                    {
                        ["min"] = 0.5,
                        ["max"] = 1.0,
                        ["boundPolicy"] = "inclusive"
                    }));
                    edges.Add(Data($"e-val-{branchId}", branchId, "axialCoverageRatio", checkId, "value"));
                    edges.Add(Control($"c-{branchId}-{checkId}", branchId, "next", checkId, "exec"));

                    checkOutputs.Add((checkId, "pass"));
                    lastControlNodeId = checkId;
                    if (primaryTuneNodeId == "locate") primaryTuneNodeId = branchId;
                    coverage.Add(new RequirementCoverageItem(
                        target.TargetId,
                        target.Name,
                        target.Category,
                        "measure.caliperLine + value.range",
                        Covered: true,
                        Status: "已完成"));
                    break;
                }

                case InspectionTargetCategory.SurfaceDefect:
                {
                    var isScratch = ContainsAny(target.Name, "划痕", "scratch")
                        || target.DefectKeywords.Any(k => ContainsAny(k, "划痕", "scratch"));
                    if (isScratch)
                    {
                        algorithms.Add("defect.scratch");
                        nodes.Add(Node(branchId, "defect.scratch", target.Name, xCursor, yPos, new()
                        {
                            ["low"] = strictMode ? 2.5 : 3.5,
                            ["high"] = strictMode ? 6.0 : 8.0,
                            ["minLength"] = 10
                        }));
                        edges.Add(Data($"e-img-{branchId}", imageSourceId, "image", branchId, "image"));
                        edges.Add(Control($"c-{lastControlNodeId}-{branchId}", lastControlNodeId, "next", branchId, "exec"));

                        algorithms.Add("value.range");
                        nodes.Add(Node(checkId, "value.range", $"{target.Name}划痕数判定", xCursor + 220, yPos, new()
                        {
                            ["min"] = 0.0,
                            ["max"] = 0.0,
                            ["boundPolicy"] = "inclusive"
                        }));
                        edges.Add(Data($"e-val-{branchId}", branchId, "count", checkId, "value"));
                        edges.Add(Control($"c-{branchId}-{checkId}", branchId, "next", checkId, "exec"));

                        checkOutputs.Add((checkId, "pass"));
                        lastControlNodeId = checkId;
                        if (primaryTuneNodeId == "locate") primaryTuneNodeId = branchId;
                        coverage.Add(new RequirementCoverageItem(
                            target.TargetId,
                            target.Name,
                            target.Category,
                            "defect.scratch + value.range",
                            Covered: true,
                            Status: "已完成"));
                    }
                    else
                    {
                        algorithms.Add("defect.referenceCompare");
                        nodes.Add(Node(branchId, "defect.referenceCompare", target.Name, xCursor, yPos, new()
                        {
                            ["threshold"] = strictMode ? 65 : 85
                        }));
                        edges.Add(Data($"e-img-{branchId}", imageSourceId, "image", branchId, "image"));
                        edges.Add(Control($"c-{lastControlNodeId}-{branchId}", lastControlNodeId, "next", branchId, "exec"));

                        checkOutputs.Add((branchId, "pass"));
                        lastControlNodeId = branchId;
                        if (primaryTuneNodeId == "locate") primaryTuneNodeId = branchId;
                        coverage.Add(new RequirementCoverageItem(
                            target.TargetId,
                            target.Name,
                            target.Category,
                            "defect.referenceCompare",
                            Covered: true,
                            Status: "已完成"));
                    }
                    break;
                }

                default:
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
                    coverage.Add(new RequirementCoverageItem(
                        target.TargetId,
                        target.Name,
                        target.Category,
                        "image.threshold + value.range",
                        Covered: true,
                        Status: "已完成"));
                    break;
                }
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
        var allCovered = coverage.All(c => c.Covered);
        return new GeneratedWorkflowCandidate(
            PlanId: planId,
            Name: name,
            PrimaryTuneNodeId: primaryTuneNodeId,
            Algorithms: algorithms.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Workflow: workflow,
            Compiled: errors.Count == 0,
            CompileErrors: errors,
            RequirementCoverage: coverage,
            AllRequirementsCovered: allCovered,
            CoverageWarnings: coverageWarnings);
    }

    private static bool ContainsAny(string text, params string[] keywords)
        => keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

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
