using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine;

/// <summary>
/// 节点类型兼容层：处理目录整理后的旧类型迁移。
///
/// 目录里不再收录这些旧类型，但旧流程仍会引用它们。本层在编译/校验入口把旧类型改写成规范类型
/// 并补齐参数，使旧文档无需人工改动即可继续运行；新目录只暴露规范入口，避免同一实现存在两份
/// 目录条目和两份参数表。
///
/// 大多数规则只做「类型 + 参数」改写，不改边（旧/新节点端口一致）。拆分规则例外：
/// jlvision.dxf 按 operator 改写为 jlvision.dxfImport / jlvision.dxfExport，且新节点收缩了
/// 旧模式从不使用的端口（导入不再声明 contours 输入、导出不再声明 importSummary 输出），
/// 因此 Normalize 会同步剪掉指向这些已移除端口的边，避免编译器对不存在的端口报错。
/// jlvision.worldPlane 同样按 operator 拆成四个独立节点；其中 applyMap 旧版的三路映射输入
/// （mapRows/mapColumns/mapInfo）被收拢成一条 mapRef 引用边，指向生成节点迁移后的 mapRef 输出，
/// 其余指向已移除端口的边一并剪掉。
/// 合并规则也可能改名输入端口：geometry.intersection 的 lineA/lineB 并入
/// geometry.intersections(operator=line) 的 line/line2，Normalize 会同步改写这些目标端口；
/// flow.ifBoolean 并入 flow.if(mode=boolean) 则端口保持一致，无需改边。
/// </summary>
public static class NodeTypeMigration
{
    /// <summary>
    /// 按旧参数取值选择目标类型，例如 jlvision.dxf 按 operator 分流到导入/导出节点。
    /// <see cref="DefaultTarget"/> 为 null 表示「部分分流」：取值不在 <see cref="Targets"/> 时保持
    /// 原类型不迁移（imageOp/regionOp/contourOp 的生成器分流用，类型本身没有废弃）。
    /// <see cref="RemoveSelector"/> 控制分支参数是否删除：新节点不再声明它时删（dxf），
    /// 新节点仍用同名参数时保留（imageGen 的 operator 仍是下拉选项）。
    /// </summary>
    private sealed record BranchRule(
        string Parameter,
        IReadOnlyDictionary<string, string> Targets,
        string? DefaultTarget,
        bool RemoveSelector = true);

    /// <summary>
    /// 一条迁移规则：目标类型 + 需要补齐的参数（已存在的同名参数不覆盖）。
    /// <paramref name="Remap"/> 用于“旧参数取值 → 新参数”的映射，例如 image.grayscale 的
    /// mode(luminance/average/max) → image.channel 的 channel(gray/average/max)。
    /// </summary>
    private sealed record Rule(
        string Target,
        (string Key, string Value)[] Parameters,
        (string From, string To, IReadOnlyDictionary<string, string> Values)? Remap = null,
        BranchRule? Branch = null);

    /// <summary>旧类型 → 规范类型 + 参数改写规则。</summary>
    private static readonly Dictionary<string, Rule> Rules =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["contour.repair"] = new("contour.merge", [("mode", "repair")]),
            ["contour.mergeLinear"] = new("contour.merge", [("mode", "linear")]),
            ["contour.mergeCircular"] = new("contour.merge", [("mode", "circular")]),
            ["image.blur.gaussian"] = new("image.filter", [("method", "gaussian")]),
            ["image.blur.median"] = new("image.filter", [("method", "median")]),
            ["image.bilateral"] = new("image.filter", [("method", "bilateral")]),
            ["image.topHat"] = new("image.morphology", [("operation", "whiteTopHat")]),
            ["image.bottomHat"] = new("image.morphology", [("operation", "blackBottomHat")]),
            ["image.morphGradient"] = new("image.morphology", [("operation", "gradient")]),
            ["region.fromThreshold"] = new("region.fromRange", [("mode", "gray")]),
            ["region.fromColorRange"] = new("region.fromRange", [("mode", "color")]),
            ["measure.perpendicularity"] = new("measure.parallelism", [("mode", "perpendicular")]),
            ["geometry.intersection"] = new("geometry.intersections", [("operator", "line")]),
            ["flow.ifBoolean"] = new("flow.if", [("mode", "boolean")]),
            ["image.threshold.adaptive"] = new("image.threshold", [("mode", "adaptive")]),
            ["image.threshold.otsu"] = new("image.threshold", [("mode", "otsu")]),
            ["text.match"] = new("text.validate", []),
            ["text.regex"] = new("text.validate", [("mode", "regex"), ("emptyInputPolicy", "fail"), ("countMatches", "true")]),
            ["measure.blob"] = new("measure.blobs", [("mode", "largest")]),
            ["image.grayscale"] = new("image.channel", [], ("mode", "channel", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["luminance"] = "gray", ["bt601"] = "gray", ["gray"] = "gray",
                ["average"] = "average", ["mean"] = "average", ["max"] = "max"
            })),
            ["jlvision.dxf"] = new("jlvision.dxfImport", [],
                Branch: new("operator", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["write"] = "jlvision.dxfExport"
                }, "jlvision.dxfImport")),
            ["jlvision.worldPlane"] = new("jlvision.worldPlaneDirect", [],
                Branch: new("operator", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["map"] = "jlvision.worldPlaneMap",
                    ["applyMap"] = "jlvision.worldPlaneApply",
                    ["contour"] = "jlvision.worldPlaneContour"
                }, "jlvision.worldPlaneDirect")),
            // 生成器拆分（P2）：按 operator 部分分流，其余算子保持原类型；分流目标仍声明 operator，
            // 分支参数保留。分流表从算子表的 IgnoresInput 动态生成，加/删生成器不需要改这里。
            ["jlvision.imageOp"] = new("jlvision.imageOp", [],
                Branch: new("operator",
                    JlImageOperations.All.Where(p => p.Value.IgnoresInput).ToDictionary(p => p.Key, _ => "jlvision.imageGen", StringComparer.Ordinal),
                    DefaultTarget: null, RemoveSelector: false)),
            ["jlvision.regionOp"] = new("jlvision.regionOp", [],
                Branch: new("operator",
                    JlRegionOperations.All.Where(p => p.Value.IgnoresInput).ToDictionary(p => p.Key, _ => "jlvision.regionGen", StringComparer.Ordinal),
                    DefaultTarget: null, RemoveSelector: false)),
            ["jlvision.contourOp"] = new("jlvision.contourOp", [],
                Branch: new("operator",
                    JlContourOperations.All.Where(p => p.Value.IgnoresInput).ToDictionary(p => p.Key, _ => "jlvision.contourGen", StringComparer.Ordinal),
                    DefaultTarget: null, RemoveSelector: false))
        };

    /// <summary>旧类型 → 规范类型；不是旧类型时返回 null。按参数分流到多个目标的旧类型返回默认目标；
    /// 部分分流规则（DefaultTarget=null，类型本身未废弃）返回 null。</summary>
    public static string? CanonicalType(string? type) =>
        type is not null && Rules.TryGetValue(type, out var rule) && rule.Branch is not { DefaultTarget: null }
            ? rule.Target
            : null;

    /// <summary>旧类型 → 它的替代类型（含已合并但端口不兼容、仍需单独告警的类型）。</summary>
    public static IReadOnlyDictionary<string, string> ReplacementMap { get; } =
        Rules.Where(pair => pair.Value.Branch is not { DefaultTarget: null })
            .ToDictionary(pair => pair.Key, pair => pair.Value.Target, StringComparer.OrdinalIgnoreCase);

    /// <summary>按需改写单个节点；不是旧类型时返回 false。</summary>
    public static bool TryMigrate(NodeDefinition node, out NodeDefinition migrated)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.Type is null || !Rules.TryGetValue(node.Type, out var rule))
        {
            migrated = node;
            return false;
        }

        var parameters = node.Parameters is null
            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(node.Parameters, StringComparer.Ordinal);
        // 取值映射先于补齐：旧文档里 mode=average 应变成 channel=average，而不是被默认值覆盖。
        if (rule.Remap is { } remap
            && parameters.TryGetValue(remap.From, out var source)
            && source.ValueKind == JsonValueKind.String
            && source.GetString() is { } text
            && remap.Values.TryGetValue(text.Trim(), out var mapped))
        {
            parameters.Remove(remap.From);
            parameters.TryAdd(remap.To, JsonSerializer.SerializeToElement(mapped));
        }
        var target = rule.Target;
        if (rule.Branch is { } branch)
        {
            string? branchTarget = null;
            var matched = parameters.TryGetValue(branch.Parameter, out var selector)
                && selector.ValueKind == JsonValueKind.String
                && selector.GetString() is { } selected
                && branch.Targets.TryGetValue(selected.Trim(), out branchTarget);
            if (matched && branchTarget is not null)
            {
                target = branchTarget;
                if (branch.RemoveSelector) parameters.Remove(branch.Parameter);
            }
            else if (branch.DefaultTarget is null)
            {
                // 部分分流（生成器拆分）：取值不在这条规则的分流表里，节点保持原类型不迁移。
                migrated = node;
                return false;
            }
            else
            {
                target = branch.DefaultTarget;
                if (branch.RemoveSelector) parameters.Remove(branch.Parameter);
            }
        }
        foreach (var (key, value) in rule.Parameters)
            parameters.TryAdd(key, JsonSerializer.SerializeToElement(value));

        migrated = node with { Type = target, Parameters = parameters };
        return true;
    }

    /// <summary>
    /// 改写整份流程；没有旧类型时原样返回同一实例。
    /// <paramref name="recordTelemetry"/> 为 true 时，每个被改写的节点计入编译期弃用计数。
    /// 批量迁移写回文档时传 false，避免把一次清理记成仍在编译旧类型。
    /// </summary>
    public static WorkflowDefinition Normalize(WorkflowDefinition workflow, bool recordTelemetry = true)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        // 先探测再分配：绝大多数文档没有旧类型，这条热路径（每次编译计划 key）不应为
        // 一份不变图构造新列表。旧类型只在迁移时才付出第二次遍历的代价。
        var changed = false;
        for (var index = 0; index < workflow.Nodes.Count; index++)
        {
            if (!TryMigrate(workflow.Nodes[index], out _)) continue;
            changed = true;
            break;
        }
        if (!changed) return workflow;
        if (recordTelemetry) LegacyNodeDeprecation.Observe(workflow, LegacyNodeStage.Compile);

        var nodes = new List<NodeDefinition>(workflow.Nodes.Count);
        var migratedTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var legacyTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in workflow.Nodes)
        {
            if (TryMigrate(node, out var migrated))
            {
                nodes.Add(migrated);
                migratedTypes[node.Id] = migrated.Type;
                legacyTypes[node.Id] = node.Type;
            }
            else nodes.Add(node);
        }

        // 拆分后的节点不再声明旧模式从不使用的端口；编译器对不存在的端口直接报错，这里同步剪边。
        // worldPlane applyMap 的三路映射输入收拢成一条 mapRef 引用边（放在第一条旧边原位置）。
        var edges = workflow.Edges;
        if (migratedTypes.Count > 0)
        {
            var kept = new List<EdgeDefinition>(workflow.Edges.Count);
            var collapsedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var edgesChanged = false;
            foreach (var edge in workflow.Edges)
            {
                if (TryRewriteMigratedPort(edge, legacyTypes, migratedTypes, out var rewritten))
                {
                    kept.Add(rewritten);
                    edgesChanged = true;
                    continue;
                }
                if (!IsRemovedPortEdge(edge, migratedTypes))
                {
                    kept.Add(edge);
                    continue;
                }
                edgesChanged = true;
                if (migratedTypes.TryGetValue(edge.TargetNodeId, out var targetType)
                    && string.Equals(targetType, "jlvision.worldPlaneApply", StringComparison.OrdinalIgnoreCase)
                    && IsLegacyPlaneMapPort(edge.TargetPort)
                    && migratedTypes.TryGetValue(edge.SourceNodeId, out var sourceType)
                    && string.Equals(sourceType, "jlvision.worldPlaneMap", StringComparison.OrdinalIgnoreCase)
                    && collapsedTargets.Add(edge.TargetNodeId))
                    kept.Add(new EdgeDefinition(edge.Id, edge.SourceNodeId, "mapRef", edge.TargetNodeId, "mapRef", edge.Kind));
            }
            if (edgesChanged) edges = kept;
        }
        return workflow with { Nodes = nodes, Edges = edges };
    }

    private static bool IsLegacyPlaneMapPort(string port) =>
        IsOneOf(port, "mapRows", "mapColumns", "mapInfo");

    /// <summary>
    /// 合并后端口改名的旧边改写：geometry.intersection 的 lineA/lineB 并入
    /// geometry.intersections 的 line/line2（两端口数据类型相同，仅改名）。
    /// </summary>
    private static bool TryRewriteMigratedPort(EdgeDefinition edge, IReadOnlyDictionary<string, string> legacyTypes,
        IReadOnlyDictionary<string, string> migratedTypes, out EdgeDefinition rewritten)
    {
        rewritten = edge;
        if (!legacyTypes.TryGetValue(edge.TargetNodeId, out var legacyType)
            || !string.Equals(legacyType, "geometry.intersection", StringComparison.OrdinalIgnoreCase)
            || !migratedTypes.TryGetValue(edge.TargetNodeId, out var targetType)
            || !string.Equals(targetType, "geometry.intersections", StringComparison.OrdinalIgnoreCase))
            return false;
        var port = edge.TargetPort.ToLowerInvariant() switch
        {
            "linea" => "line",
            "lineb" => "line2",
            _ => null
        };
        if (port is null) return false;
        rewritten = edge with { TargetPort = port };
        return true;
    }

    private static bool IsRemovedPortEdge(EdgeDefinition edge, IReadOnlyDictionary<string, string> migratedTypes)
    {
        if (migratedTypes.TryGetValue(edge.TargetNodeId, out var targetType))
        {
            if (string.Equals(targetType, "jlvision.dxfImport", StringComparison.OrdinalIgnoreCase)
                && edge.TargetPort.Equals("contours", StringComparison.OrdinalIgnoreCase)) return true;
            if (IsRemovedPlaneInput(targetType, edge.TargetPort)) return true;
            if (IsRemovedGeneratorInput(targetType, edge.TargetPort)) return true;
        }
        if (migratedTypes.TryGetValue(edge.SourceNodeId, out var sourceType))
        {
            if (string.Equals(sourceType, "jlvision.dxfExport", StringComparison.OrdinalIgnoreCase)
                && edge.SourcePort.Equals("importSummary", StringComparison.OrdinalIgnoreCase)) return true;
            if (IsRemovedPlaneOutput(sourceType, edge.SourcePort)) return true;
            if (IsRemovedGeneratorOutput(sourceType, edge.SourcePort)) return true;
        }
        return false;
    }

    /// <summary>生成器节点没有数据输入口：指向它们的输入边在迁移后剪掉（旧万能节点时代的残留连线）。</summary>
    private static bool IsRemovedGeneratorInput(string type, string port) => type.ToLowerInvariant() switch
    {
        "jlvision.imagegen" => IsOneOf(port, "image", "image2", "image3"),
        "jlvision.regiongen" => IsOneOf(port, "region", "region2", "image"),
        "jlvision.contourgen" => IsOneOf(port, "contour", "contour2", "region"),
        _ => false
    };

    /// <summary>imageGen 不输出 transform（生成器没有空间变换）：旧生成器节点从 transform 连出的边剪掉。</summary>
    private static bool IsRemovedGeneratorOutput(string type, string port) => type.ToLowerInvariant() switch
    {
        "jlvision.imagegen" => IsOneOf(port, "transform"),
        _ => false
    };

    private static bool IsRemovedPlaneInput(string type, string port) => type.ToLowerInvariant() switch
    {
        "jlvision.worldplanedirect" => IsOneOf(port, "contours", "mapRows", "mapColumns", "mapInfo"),
        "jlvision.worldplanemap" => IsOneOf(port, "contours", "mapRows", "mapColumns", "mapInfo"),
        "jlvision.worldplaneapply" => IsOneOf(port, "contours", "worldPose", "mapRows", "mapColumns", "mapInfo"),
        "jlvision.worldplanecontour" => IsOneOf(port, "image", "mapRows", "mapColumns", "mapInfo"),
        _ => false
    };

    private static bool IsRemovedPlaneOutput(string type, string port) => type.ToLowerInvariant() switch
    {
        "jlvision.worldplanedirect" => IsOneOf(port, "mapRows", "mapColumns", "mapInfo", "contours"),
        "jlvision.worldplanemap" => IsOneOf(port, "image", "validMask", "validPixelCount", "invalidPixelCount", "contours"),
        "jlvision.worldplaneapply" => IsOneOf(port, "mapRows", "mapColumns", "contours"),
        "jlvision.worldplanecontour" => IsOneOf(port, "image", "mapRows", "mapColumns", "mapInfo", "validMask", "validPixelCount", "invalidPixelCount"),
        _ => false
    };

    private static bool IsOneOf(string value, params string[] expected) =>
        expected.Any(item => value.Equals(item, StringComparison.OrdinalIgnoreCase));
}
