using System.Reflection;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using Xunit;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 已合并节点（2026-10-28 批）的类型迁移契约。
///
/// 目录里只保留规范节点，旧类型仅作为别名执行器存在；这两个不变量一旦破坏，
/// 旧流程会在加载时报 "Node type '...' is not registered"，所以在单元层面锁住。
/// </summary>
public sealed class NodeTypeMigrationTests
{
    private static readonly (string Legacy, string Canonical, string Parameter, string Value)[] Rules =
    [
        ("contour.repair", "contour.merge", "mode", "repair"),
        ("contour.mergeLinear", "contour.merge", "mode", "linear"),
        ("contour.mergeCircular", "contour.merge", "mode", "circular"),
        ("image.blur.gaussian", "image.filter", "method", "gaussian"),
        ("image.blur.median", "image.filter", "method", "median"),
        ("image.bilateral", "image.filter", "method", "bilateral"),
        ("image.topHat", "image.morphology", "operation", "whiteTopHat"),
        ("image.bottomHat", "image.morphology", "operation", "blackBottomHat"),
        ("image.morphGradient", "image.morphology", "operation", "gradient"),
        ("region.fromThreshold", "region.fromRange", "mode", "gray"),
        ("measure.perpendicularity", "measure.parallelism", "mode", "perpendicular"),
        ("geometry.intersection", "geometry.intersections", "operator", "line"),
        ("flow.ifBoolean", "flow.if", "mode", "boolean")
    ];

    [Fact]
    public void EveryLegacyTypeMapsToACanonicalCatalogEntry()
    {
        var catalogTypes = BuiltInNodeCatalog.Items.Select(item => item.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (legacy, canonical, _, _) in Rules)
        {
            Assert.Equal(canonical, NodeTypeMigration.CanonicalType(legacy));
            Assert.Contains(canonical, catalogTypes);
            // 旧类型必须已经离开目录，否则工具箱会重新出现重复入口。
            Assert.DoesNotContain(legacy, catalogTypes);
        }
    }

    [Fact]
    public void NormalizeRewritesTypeAndFillsTheMergedParameter()
    {
        foreach (var (legacy, canonical, parameter, value) in Rules)
        {
            var workflow = Workflow(legacy, """{"kernelSize":7}""");
            var normalized = NodeTypeMigration.Normalize(workflow);
            var node = Assert.Single(normalized.Nodes);
            Assert.Equal(canonical, node.Type);
            Assert.Equal(value, node.Parameters![parameter].GetString());
            // 旧文档自己的参数必须原样保留。
            Assert.Equal(7, node.Parameters["kernelSize"].GetInt32());
        }
    }

    [Fact]
    public void NormalizeKeepsAnExplicitParameterValue()
    {
        // 旧文档若已显式写了目标参数，迁移不得覆盖用户选择。
        var workflow = Workflow("image.blur.median", """{"method":"gaussian","kernelSize":5}""");
        var node = Assert.Single(NodeTypeMigration.Normalize(workflow).Nodes);
        Assert.Equal("image.filter", node.Type);
        Assert.Equal("gaussian", node.Parameters!["method"].GetString());
    }

    [Fact]
    public void NormalizeLeavesCanonicalAndUnknownTypesUntouched()
    {
        var canonical = Workflow("image.filter", """{"method":"median"}""");
        Assert.Same(canonical, NodeTypeMigration.Normalize(canonical));

        var unknown = Workflow("plugin.custom", null);
        Assert.Same(unknown, NodeTypeMigration.Normalize(unknown));
    }

    [Fact]
    public void LegacyAndCanonicalDocumentsShareThePlanCacheKey()
    {
        // 同一张图用旧类型保存与用规范类型保存，必须命中同一个编译计划缓存条目。
        var registry = new VisionNodeRegistry();
        foreach (var item in BuiltInNodeCatalog.Items)
            registry.Register(item, new NoopExecutor(item.Type), "test-catalog");
        var compiler = new VisionWorkflowCompiler(registry);

        var legacyKey = compiler.GetPlanCacheKey(Workflow("region.fromThreshold", """{"minGray":10,"maxGray":200}"""));
        var canonicalKey = compiler.GetPlanCacheKey(Workflow("region.fromRange", """{"mode":"gray","minGray":10,"maxGray":200}"""));
        Assert.Equal(canonicalKey, legacyKey);
    }

    [Fact]
    public void PlanCacheKeyMemoTracksContentEditsAndCatalogRevision()
    {
        var registry = new VisionNodeRegistry();
        foreach (var item in BuiltInNodeCatalog.Items)
            registry.Register(item, new NoopExecutor(item.Type), "test-catalog");
        var compiler = new VisionWorkflowCompiler(registry);

        var workflow = Workflow("image.filter", """{"method":"median"}""");
        var key = compiler.GetPlanCacheKey(workflow);
        Assert.Equal(key, compiler.GetPlanCacheKey(workflow));

        // 编辑保存产生新实例：引用记忆不得吞掉内容变化。
        var edited = workflow with
        {
            Nodes = [workflow.Nodes[0] with { Parameters = new() { ["method"] = JsonSerializer.SerializeToElement("gaussian") } }]
        };
        Assert.NotEqual(key, compiler.GetPlanCacheKey(edited));

        // 目录修订后同一个实例必须重算，不能返回旧修订的 key。
        registry.Register(new NodeCatalogItem("test.extra", "Extra", "Test", [], [], []), new NoopExecutor("test.extra"), "extra");
        Assert.NotEqual(key, compiler.GetPlanCacheKey(workflow));
    }

    [Fact]
    public void BilateralLegacyPortsRemainOnCanonicalFilter()
    {
        var filter = BuiltInNodeCatalog.Require("image.filter");
        var inputs = filter.Inputs.Select(port => port.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var port in new[] { "exec", "image", "roi" })
            Assert.Contains(port, inputs);
        var outputs = filter.Outputs.Select(port => port.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var port in new[] { "image", "width", "height", "channels", "sigmaColor", "sigmaSpace", "diameter", "diagnostics", "next" })
            Assert.Contains(port, outputs);
    }

    [Fact]
    public void AliasExecutorsExistForEveryLegacyType()
    {
        var aliasTypes = GetLoadableTypes(typeof(NodeTypeMigration).Assembly)
            .Where(type => type is { IsAbstract: false, IsInterface: false })
            .Where(type => typeof(IVisionNodeExecutor).IsAssignableFrom(type))
            .Where(type => type.GetConstructor(Type.EmptyTypes) is not null)
            .Select(type => ((IVisionNodeExecutor)Activator.CreateInstance(type)!).Type)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (legacy, _, _, _) in Rules)
            Assert.Contains(legacy, aliasTypes);
        Assert.Contains("jlvision.dxf", aliasTypes);
        Assert.Contains("jlvision.worldPlane", aliasTypes);
    }

    [Theory]
    [InlineData("image", "jlvision.worldPlaneDirect")]
    [InlineData(null, "jlvision.worldPlaneDirect")]
    [InlineData("map", "jlvision.worldPlaneMap")]
    [InlineData("applyMap", "jlvision.worldPlaneApply")]
    [InlineData("contour", "jlvision.worldPlaneContour")]
    public void NormalizeSplitsLegacyWorldPlaneByOperatorAndDropsTheOperatorParameter(string? operation, string expectedType)
    {
        var parameters = operation is null
            ? """{"pixelSize":0.2,"width":64}"""
            : $$"""{"operator":"{{operation}}","pixelSize":0.2,"width":64}""";
        var node = Assert.Single(NodeTypeMigration.Normalize(Workflow("jlvision.worldPlane", parameters)).Nodes);
        Assert.Equal(expectedType, node.Type);
        Assert.False(node.Parameters!.ContainsKey("operator"));
        Assert.Equal(0.2, node.Parameters["pixelSize"].GetDouble());
        Assert.Equal(64, node.Parameters["width"].GetInt32());
        var catalogTypes = BuiltInNodeCatalog.Items.Select(item => item.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(expectedType, catalogTypes);
        Assert.DoesNotContain("jlvision.worldPlane", catalogTypes);
    }

    [Fact]
    public void NormalizeCollapsesLegacyWorldPlaneMapEdgesIntoMapRef()
    {
        var workflow = new WorkflowDefinition("wf-plane", "plane",
            [
                new NodeDefinition("src", "plugin.custom", null, null, null),
                new NodeDefinition("map", "jlvision.worldPlane", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"map","pixelSize":0.1}""")),
                new NodeDefinition("apply", "jlvision.worldPlane", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"applyMap"}""")),
                new NodeDefinition("direct", "jlvision.worldPlane", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"image"}""")),
                new NodeDefinition("sink", "plugin.custom", null, null, null)
            ],
            [
                new EdgeDefinition("e-src-map", "src", "image", "map", "image"),
                new EdgeDefinition("e-src-apply", "src", "image", "apply", "image"),
                new EdgeDefinition("e-rows", "map", "mapRows", "apply", "mapRows"),
                new EdgeDefinition("e-cols", "map", "mapColumns", "apply", "mapColumns"),
                new EdgeDefinition("e-info", "map", "mapInfo", "apply", "mapInfo"),
                new EdgeDefinition("e-src-direct", "src", "image", "direct", "image"),
                new EdgeDefinition("e-drop-map-out", "map", "validMask", "sink", "image"),
                new EdgeDefinition("e-drop-direct-out", "direct", "contours", "sink", "contours")
            ]);

        var normalized = NodeTypeMigration.Normalize(workflow);
        Assert.Equal("jlvision.worldPlaneMap", normalized.Nodes.Single(node => node.Id == "map").Type);
        Assert.Equal("jlvision.worldPlaneApply", normalized.Nodes.Single(node => node.Id == "apply").Type);
        Assert.Equal("jlvision.worldPlaneDirect", normalized.Nodes.Single(node => node.Id == "direct").Type);

        var edges = normalized.Edges;
        Assert.DoesNotContain(edges, edge => edge.TargetPort is "mapRows" or "mapColumns" or "mapInfo");
        Assert.DoesNotContain(edges, edge => edge.SourcePort is "validMask" or "contours");
        var mapRefEdge = Assert.Single(edges, edge => edge.TargetNodeId == "apply" && edge.TargetPort == "mapRef");
        Assert.Equal("map", mapRefEdge.SourceNodeId);
        Assert.Equal("mapRef", mapRefEdge.SourcePort);
        Assert.Equal("e-rows", mapRefEdge.Id);
        Assert.Equal(4, edges.Count);
    }

    [Fact]
    public void NormalizeSplitsLegacyDxfByOperatorAndDropsTheOperatorParameter()
    {
        var exportNode = Assert.Single(NodeTypeMigration.Normalize(
            Workflow("jlvision.dxf", """{"operator":"write","path":"out.dxf","overwrite":true}""")).Nodes);
        Assert.Equal("jlvision.dxfExport", exportNode.Type);
        Assert.False(exportNode.Parameters!.ContainsKey("operator"));
        Assert.Equal("out.dxf", exportNode.Parameters["path"].GetString());
        Assert.True(exportNode.Parameters["overwrite"].GetBoolean());

        var importNode = Assert.Single(NodeTypeMigration.Normalize(
            Workflow("jlvision.dxf", """{"path":"in.dxf","scale":2}""")).Nodes);
        Assert.Equal("jlvision.dxfImport", importNode.Type);
        Assert.Equal("in.dxf", importNode.Parameters!["path"].GetString());
        Assert.Equal(2, importNode.Parameters["scale"].GetInt32());
        Assert.False(importNode.Parameters.ContainsKey("operator"));

        var readNode = Assert.Single(NodeTypeMigration.Normalize(
            Workflow("jlvision.dxf", """{"operator":"read","path":"in.dxf"}""")).Nodes);
        Assert.Equal("jlvision.dxfImport", readNode.Type);
        Assert.False(readNode.Parameters!.ContainsKey("operator"));
    }

    [Fact]
    public void NormalizePrunesEdgesToPortsRemovedByTheDxfSplit()
    {
        var workflow = new WorkflowDefinition("wf-dxf", "dxf",
            [
                new NodeDefinition("read", "jlvision.dxf", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"read","path":"in.dxf"}""")),
                new NodeDefinition("write", "jlvision.dxf", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"write","path":"out.dxf"}"""))
            ],
            [
                new EdgeDefinition("keep", "read", "contours", "write", "contours"),
                new EdgeDefinition("dropInput", "write", "contours", "read", "contours"),
                new EdgeDefinition("dropOutput", "write", "importSummary", "write", "contours")
            ]);

        var normalized = NodeTypeMigration.Normalize(workflow);
        Assert.Equal("jlvision.dxfImport", normalized.Nodes.Single(node => node.Id == "read").Type);
        Assert.Equal("jlvision.dxfExport", normalized.Nodes.Single(node => node.Id == "write").Type);
        var edge = Assert.Single(normalized.Edges);
        Assert.Equal("keep", edge.Id);
    }

    [Fact]
    public void NormalizeRewritesLegacyGeometryIntersectionLinePorts()
    {
        var workflow = new WorkflowDefinition("wf-intersection", "intersection",
            [
                new NodeDefinition("la", "plugin.custom", null, null, null),
                new NodeDefinition("lb", "plugin.custom", null, null, null),
                new NodeDefinition("intersect", "geometry.intersection", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"requireWithinSegments":true}""")),
                new NodeDefinition("sink", "plugin.custom", null, null, null)
            ],
            [
                new EdgeDefinition("e-a", "la", "line", "intersect", "lineA"),
                new EdgeDefinition("e-b", "lb", "line", "intersect", "lineB"),
                new EdgeDefinition("e-out", "intersect", "point", "sink", "point")
            ]);

        var normalized = NodeTypeMigration.Normalize(workflow);
        var node = normalized.Nodes.Single(candidate => candidate.Id == "intersect");
        Assert.Equal("geometry.intersections", node.Type);
        Assert.Equal("line", node.Parameters!["operator"].GetString());
        Assert.True(node.Parameters["requireWithinSegments"].GetBoolean());
        Assert.Equal("line", normalized.Edges.Single(edge => edge.Id == "e-a").TargetPort);
        Assert.Equal("line2", normalized.Edges.Single(edge => edge.Id == "e-b").TargetPort);
        Assert.Equal("point", normalized.Edges.Single(edge => edge.Id == "e-out").TargetPort);
    }

    [Fact]
    public void NormalizeRewritesLegacyIfBooleanToIfWithBooleanMode()
    {
        var node = Assert.Single(NodeTypeMigration.Normalize(
            Workflow("flow.ifBoolean", """{"trueLabel":"pass","falseLabel":"fail"}""")).Nodes);
        Assert.Equal("flow.if", node.Type);
        Assert.Equal("boolean", node.Parameters!["mode"].GetString());
        Assert.Equal("pass", node.Parameters["trueLabel"].GetString());
        Assert.Equal("fail", node.Parameters["falseLabel"].GetString());
    }

    // ── 生成器拆分（P2）：部分分流，operator 保留 ─────────────────────────

    [Theory]
    [InlineData("jlvision.imageOp", "genImageGrayRamp", "jlvision.imageGen")]
    [InlineData("jlvision.imageOp", "genImageSurfaceFirstOrder", "jlvision.imageGen")]
    [InlineData("jlvision.imageOp", "genImageSurfaceSecondOrder", "jlvision.imageGen")]
    [InlineData("jlvision.regionOp", "genRectangle2", "jlvision.regionGen")]
    [InlineData("jlvision.regionOp", "genEmptyRegion", "jlvision.regionGen")]
    [InlineData("jlvision.regionOp", "genRandomRegions", "jlvision.regionGen")]
    [InlineData("jlvision.contourOp", "genCircle", "jlvision.contourGen")]
    [InlineData("jlvision.contourOp", "genContourPolygonRoundedXld", "jlvision.contourGen")]
    public void NormalizeSplitsGeneratorOperatorsAndKeepsTheOperatorParameter(string legacyType, string operation, string expectedType)
    {
        var node = Assert.Single(NodeTypeMigration.Normalize(
            Workflow(legacyType, $$"""{"operator":"{{operation}}","size":9}""")).Nodes);
        Assert.Equal(expectedType, node.Type);
        // 与 dxf/worldPlane 不同：生成器节点仍声明 operator 下拉，分支参数必须保留。
        Assert.Equal(operation, node.Parameters!["operator"].GetString());
        Assert.Equal(9, node.Parameters["size"].GetInt32());
        var catalogTypes = BuiltInNodeCatalog.Items.Select(item => item.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(expectedType, catalogTypes);
    }

    [Theory]
    [InlineData("jlvision.imageOp", "gauss")]
    [InlineData("jlvision.regionOp", "complement")]
    [InlineData("jlvision.contourOp", "smoothContours")]
    public void NormalizeKeepsNonGeneratorOperatorsOnTheMegaNode(string legacyType, string operation)
    {
        // 部分分流：非生成器算子是万能节点的合法用法，节点原样不动，也不算"旧类型"。
        var workflow = Workflow(legacyType, $$"""{"operator":"{{operation}}","size":5}""");
        Assert.Same(workflow, NodeTypeMigration.Normalize(workflow));
        Assert.Null(NodeTypeMigration.CanonicalType(legacyType));
    }

    [Fact]
    public void NormalizePrunesDataEdgesIntoSplitGenerators()
    {
        // 生成器没有数据输入口：旧万能节点时代连进来的 image/region 边在迁移后剪掉。
        var workflow = new WorkflowDefinition("wf-gen", "gen",
            [
                new NodeDefinition("src", "plugin.custom", null, null, null),
                new NodeDefinition("gen", "jlvision.imageOp", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"genImageGrayRamp","size":16}""")),
                new NodeDefinition("genRegion", "jlvision.regionOp", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"genRectangle2"}"""))
            ],
            [
                new EdgeDefinition("drop-image", "src", "image", "gen", "image"),
                new EdgeDefinition("drop-region", "src", "region", "genRegion", "region")
            ]);

        var normalized = NodeTypeMigration.Normalize(workflow);
        Assert.Equal("jlvision.imageGen", normalized.Nodes.Single(node => node.Id == "gen").Type);
        Assert.Equal("jlvision.regionGen", normalized.Nodes.Single(node => node.Id == "genRegion").Type);
        Assert.Empty(normalized.Edges);
    }

    private static WorkflowDefinition Workflow(string type, string? parametersJson) => new(
        "wf-merge", "merge",
        [
            new NodeDefinition("n1", type, null, null,
                parametersJson is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson))
        ],
        []);

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.Where(type => type is not null)!;
        }
    }

    private sealed class NoopExecutor(string type) : IVisionNodeExecutor
    {
        public string Type => type;

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>(), new Dictionary<string, object?>()));
    }
}
