using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.Engine;

namespace VisionStudio.AI.Workflow;

/// <summary>
/// 自然语言 → 候选检测流程（第二阶段）。
///
/// 本实现优先保证“可解释、可复现、可编译”：
/// - 不依赖大模型即可离线生成；模型只用于理解目标与润色说明（后续扩展点）；
/// - 生成结果必须由 API 层用现有 VisionWorkflowCompiler 编译通过后才可进入设计器；
/// - 生成过程中产生的假设（像素单位、示例公差、PLC 地址）全部显式返回，避免“看起来能用”。
/// </summary>
public sealed partial class NaturalLanguageWorkflowBuilder
{
    private static readonly Dictionary<char, int> ChineseDigits = new()
    {
        ['零'] = 0, ['一'] = 1, ['二'] = 2, ['两'] = 2, ['三'] = 3, ['四'] = 4,
        ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9
    };

    public WorkflowDraftResult Build(WorkflowDraftRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requirement = request.Requirement?.Trim() ?? string.Empty;
        if (requirement.Length == 0)
            throw new ArgumentException("需求描述不能为空。", nameof(request));

        var holeCount = Math.Clamp(request.HoleCount ?? ParseHoleCount(requirement), 1, 8);
        var inspectDiameter = !requirement.Contains("不测孔径", StringComparison.OrdinalIgnoreCase);
        var inspectSpacing = ContainsAny(requirement, "孔间距", "间距", "中心距");
        var writeToPlc = requirement.Contains("plc", StringComparison.OrdinalIgnoreCase);
        var workflowId = string.IsNullOrWhiteSpace(request.WorkflowId)
            ? $"ai-draft-{Guid.NewGuid():N}"[..20]
            : request.WorkflowId.Trim();
        var name = string.IsNullOrWhiteSpace(request.Name)
            ? $"AI 草案 · {holeCount} 孔尺寸检测"
            : request.Name.Trim();

        var nodes = new List<NodeDefinition>();
        var edges = new List<EdgeDefinition>();
        var steps = new List<string>();
        var assumptions = new List<WorkflowDraftAssumption>();
        var confirmations = new List<string>();

        // 1) 采集。
        var acquireId = "acquire";
        nodes.Add(Node(acquireId, "image.acquire", "相机采集", 60, 220, new Dictionary<string, object?>
        {
            ["cameraId"] = string.IsNullOrWhiteSpace(request.CameraId) ? "virtual-1" : request.CameraId.Trim(),
            ["timeoutMs"] = 1500,
            ["requireNonEmpty"] = true
        }));
        steps.Add("image.acquire 采集图像");
        assumptions.Add(new WorkflowDraftAssumption(
            "camera-default",
            string.IsNullOrWhiteSpace(request.CameraId)
                ? "未指定相机，草案使用虚拟相机 virtual-1；现场需替换为实际相机 ID。"
                : $"使用指定相机 {request.CameraId.Trim()}。"));
        steps.Add($"按 {holeCount} 个圆孔生成 measure.caliperCircle 节点");

        // 2) 圆孔拟合节点。默认 2x2/网格布局仅为占位，现场按实际工件坐标调整。
        var columns = (int)Math.Ceiling(Math.Sqrt(holeCount));
        var holeIds = new List<string>(holeCount);
        for (var index = 0; index < holeCount; index++)
        {
            var row = index / columns;
            var column = index % columns;
            var centerX = 320 + (column - (columns - 1) / 2.0) * 220;
            var centerY = 240 + (row - 0.5) * 180;
            var holeId = $"hole-{index + 1}";
            holeIds.Add(holeId);
            nodes.Add(Node(holeId, "measure.caliperCircle", $"圆孔 {index + 1}", 240 + column * 240, 80 + row * 180,
                new Dictionary<string, object?>
                {
                    ["centerX"] = Math.Round(centerX, 3),
                    ["centerY"] = Math.Round(centerY, 3),
                    ["radius"] = 100,
                    ["angleStartDeg"] = -180,
                    ["angleEndDeg"] = 180,
                    ["samplingMode"] = "count",
                    ["caliperCount"] = 72,
                    ["minValidCalipers"] = 8,
                    ["radialBand"] = 8,
                    ["minContrast"] = 8,
                    ["sigma"] = 1,
                    ["maxFitError"] = 1,
                    ["acceptanceMetric"] = "robust"
                }));
            edges.Add(Data($"e-image-{index + 1}", acquireId, "image", holeId, "image"));
        }
        assumptions.Add(new WorkflowDraftAssumption(
            "pixel-units",
            "圆拟合中心/半径目前是像素坐标占位值；批量投产前必须接入标定或坐标变换，改用实际工件坐标。"));
        assumptions.Add(new WorkflowDraftAssumption(
            "nominal-size",
            "名义半径 100px 与孔径公差 9.8~10.2（示例值）需替换为图纸尺寸；示例数值不代表真实产品。"));
        confirmations.Add("确认四个圆孔的 ROI/中心坐标与实际工件一致。");

        // 3) 孔径检查。
        var checkOutputs = new List<(string NodeId, string Port)>();
        if (inspectDiameter)
        {
            steps.Add("value.range 检查每个孔的孔径是否在公差内");
            for (var index = 0; index < holeIds.Count; index++)
            {
                var checkId = $"diameter-check-{index + 1}";
                nodes.Add(Node(checkId, "value.range", $"孔径判定 {index + 1}", 520, 80 + index * 150,
                    new Dictionary<string, object?>
                    {
                        ["min"] = 9.8,
                        ["max"] = 10.2,
                        ["boundPolicy"] = "inclusive"
                    }));
                edges.Add(Data($"e-radius-{index + 1}", holeIds[index], "radius", checkId, "value"));
                checkOutputs.Add((checkId, "pass"));
            }
            assumptions.Add(new WorkflowDraftAssumption(
                "diameter-tolerance",
                "孔径公差使用示例 9.8~10.2（单位随测量值）；现场需替换为图纸公差并确认像素/毫米换算。"));
            confirmations.Add("确认孔径公差与测量单位（px / mm）。");
        }

        // 4) 孔间距检查（相邻孔两两测量）。
        if (inspectSpacing && holeIds.Count >= 2)
        {
            steps.Add("measure.circleSpacing 测量相邻孔中心距并用 value.range 判超差");
            for (var index = 0; index < holeIds.Count - 1; index++)
            {
                var spacingId = $"spacing-{index + 1}";
                var spacingCheckId = $"spacing-check-{index + 1}";
                nodes.Add(Node(spacingId, "measure.circleSpacing", $"孔间距 {index + 1}-{index + 2}",
                    520, 320 + index * 160, new Dictionary<string, object?>
                    {
                        ["spacingMode"] = "pair",
                        ["zeroRadiusPolicy"] = "reject"
                    }));
                edges.Add(Data($"e-spacing-a-{index + 1}", holeIds[index], "circle", spacingId, "circleA"));
                edges.Add(Data($"e-spacing-b-{index + 1}", holeIds[index + 1], "circle", spacingId, "circleB"));
                nodes.Add(Node(spacingCheckId, "value.range", $"孔间距判定 {index + 1}-{index + 2}",
                    760, 320 + index * 160, new Dictionary<string, object?>
                    {
                        ["min"] = 40,
                        ["max"] = 60,
                        ["boundPolicy"] = "inclusive"
                    }));
                edges.Add(Data($"e-spacing-value-{index + 1}", spacingId, "centerDistance", spacingCheckId, "value"));
                checkOutputs.Add((spacingCheckId, "pass"));
            }
            assumptions.Add(new WorkflowDraftAssumption(
                "spacing-tolerance",
                "孔间距公差使用示例 40~60（单位随测量值）；需按图纸替换并确认坐标单位。"));
            confirmations.Add("确认孔间距公差与基准孔顺序。");
        }

        // 5) 合并所有布尔结论。
        var combined = CombineBooleans(nodes, edges, checkOutputs);
        steps.Add("logic.boolean 合并全部判定结果");

        // 6) 结果与可选 PLC 输出。
        nodes.Add(Node("result", "flow.result", "OK/NG 判定", 980, 120, new Dictionary<string, object?>
        {
            ["okLabel"] = "OK",
            ["ngLabel"] = "NG",
            ["sticky"] = true
        }));
        edges.Add(Data("e-result-pass", combined.NodeId, combined.Port, "result", "pass"));
        steps.Add("flow.result 写入 OK/NG 处置");

        if (writeToPlc)
        {
            nodes.Add(Node("plc-write", "device.writeTag", "结果写 PLC", 1180, 120, new Dictionary<string, object?>
            {
                ["deviceId"] = "plc-1",
                ["tagId"] = "visionResult",
                ["requireConfirmation"] = true,
                ["timeoutMs"] = 5000
            }));
            edges.Add(Data("e-plc-value", combined.NodeId, combined.Port, "plc-write", "value"));
            steps.Add("device.writeTag 将判定结果发送给 PLC（仅生成节点，不执行写入）");
            confirmations.Add("PLC 写入节点需工程师确认 deviceId / tagId，并明确该节点只能在生产审批后运行。");
            assumptions.Add(new WorkflowDraftAssumption(
                "plc-address",
                "PLC 设备与标签使用示例 plc-1 / visionResult；未确认前请保持节点停用或不运行整个流程。"));
        }

        AddControlChain(edges, nodes);
        var workflow = new WorkflowDefinition(workflowId, name, nodes, edges);
        ValidateAgainstCatalog(workflow);

        return new WorkflowDraftResult(
            DraftId: $"draft-{Guid.NewGuid():N}"[..14],
            WorkflowId: workflowId,
            Name: name,
            Workflow: workflow,
            Steps: steps,
            Assumptions: assumptions,
            RequiredConfirmations: confirmations,
            Validation: new WorkflowDraftValidation("PendingCompile", [], []),
            Rationale: "按“采集 → 多孔圆拟合 → 孔径/孔间距判定 → 布尔合并 → OK/NG → PLC”生成确定性骨架；"
                + "所有测量节点均使用现有内置节点类型，参数可在设计器中继续调整。");
    }

    private static (string NodeId, string Port) CombineBooleans(
        List<NodeDefinition> nodes,
        List<EdgeDefinition> edges,
        List<(string NodeId, string Port)> outputs)
    {
        if (outputs.Count == 0)
        {
            // 没有尺寸判定时至少给出一个恒真结果，避免生成无法编译的悬空流程。
            var source = nodes[^1].Id;
            nodes.Add(Node("result-pass", "logic.boolean", "结果占位", 760, 600,
                new Dictionary<string, object?> { ["op"] = "and" }));
            edges.Add(Data("e-pass-a", source, "found", "result-pass", "a"));
            edges.Add(Data("e-pass-b", source, "found", "result-pass", "b"));
            return ("result-pass", "result");
        }

        var current = outputs.ToList();
        var round = 0;
        while (current.Count > 1)
        {
            var next = new List<(string NodeId, string Port)>();
            for (var index = 0; index < current.Count; index += 2)
            {
                if (index + 1 >= current.Count)
                {
                    next.Add(current[index]);
                    continue;
                }
                var combineId = $"combine-{round + 1}-{index / 2 + 1}";
                nodes.Add(Node(combineId, "logic.boolean", $"判定合并 {round + 1}-{index / 2 + 1}",
                    980 + round * 180, 360 + index * 80, new Dictionary<string, object?> { ["op"] = "and" }));
                edges.Add(Data($"e-combine-a-{round}-{index}", current[index].NodeId, current[index].Port, combineId, "a"));
                edges.Add(Data($"e-combine-b-{round}-{index}", current[index + 1].NodeId, current[index + 1].Port, combineId, "b"));
                next.Add((combineId, "result"));
            }
            current = next;
            round++;
        }
        return current[0];
    }

    private static void AddControlChain(List<EdgeDefinition> edges, List<NodeDefinition> nodes)
    {
        for (var index = 0; index < nodes.Count - 1; index++)
        {
            edges.Add(new EdgeDefinition(
                $"e-control-{index + 1}",
                nodes[index].Id,
                "next",
                nodes[index + 1].Id,
                "exec",
                EdgeKinds.Control));
        }
    }

    private static NodeDefinition Node(
        string id,
        string type,
        string name,
        double x,
        double y,
        Dictionary<string, object?> parameters)
    {
        var catalog = BuiltInNodeCatalog.Items.FirstOrDefault(item =>
            item.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"内置节点目录不存在类型 '{type}'。");
        var declared = catalog.Parameters.Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = parameters.Keys.Where(key => !declared.Contains(key)).ToArray();
        if (unknown.Length > 0)
        {
            throw new InvalidOperationException(
                $"节点类型 '{type}' 不存在参数 {string.Join(", ", unknown)}；AI 草案生成已拒绝。");
        }

        var json = parameters.ToDictionary(
            pair => pair.Key,
            pair => JsonSerializer.SerializeToElement(pair.Value),
            StringComparer.Ordinal);
        return new NodeDefinition(id, type, name, new NodePosition(x, y), json);
    }

    private static EdgeDefinition Data(
        string id,
        string sourceNodeId,
        string sourcePort,
        string targetNodeId,
        string targetPort)
        => new(id, sourceNodeId, sourcePort, targetNodeId, targetPort, EdgeKinds.Data);

    private static void ValidateAgainstCatalog(WorkflowDefinition workflow)
    {
        var types = BuiltInNodeCatalog.Items.Select(item => item.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var node in workflow.Nodes)
        {
            if (!types.Contains(node.Type))
                throw new InvalidOperationException($"AI 草案包含未知节点类型 '{node.Type}'。");
        }
    }

    private static bool ContainsAny(string text, params string[] values)
        => values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

    private static int ParseHoleCount(string requirement)
    {
        var match = HoleCountPattern().Match(requirement);
        if (!match.Success) return 4;
        var token = match.Groups[1].Value;
        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
            return numeric;
        return ParseChineseNumber(token);
    }

    private static int ParseChineseNumber(string token)
    {
        if (token.Contains('十'))
        {
            var parts = token.Split('十', 2);
            var tens = parts[0].Length == 0 ? 1 : ChineseDigits.GetValueOrDefault(parts[0][0], 1);
            var ones = parts[1].Length == 0 ? 0 : ChineseDigits.GetValueOrDefault(parts[1][0], 0);
            return tens * 10 + ones;
        }
        return token.Length == 0 ? 4 : ChineseDigits.GetValueOrDefault(token[0], 4);
    }

    [GeneratedRegex(@"(?:检测|测量|识别|定位)?\s*([0-9]+|[一二两三四五六七八九十]+)\s*个?\s*(?:圆孔|孔|圆)")]
    private static partial Regex HoleCountPattern();
}