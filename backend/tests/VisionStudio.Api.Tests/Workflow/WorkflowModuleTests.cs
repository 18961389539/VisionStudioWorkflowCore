using System.Text.Json;
using VisionStudio.Api;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Tests;

public sealed class WorkflowModuleTests
{
    [Fact]
    public async Task V052Extract_ProducesTypedPinnedCall_AndExpansionRestoresExecutableGraph()
    {
        using var env = new TempWebHostEnvironment();
        var runtime = CreateRuntime(env);
        var source = Workflow(128);
        var extracted = await runtime.Authoring.ExtractAsync(new(
            source, ["threshold"], "threshold-stage", "Threshold Stage", "Reusable threshold", "initial"), default);

        var call = Assert.Single(extracted.ReplacementWorkflow.Nodes, x => x.Type == "module.call");
        Assert.Equal("threshold-stage", call.Parameters!["moduleId"].GetString());
        Assert.Equal(1, call.Parameters["moduleVersion"].GetInt32());
        Assert.Equal(extracted.Version.ModuleHash, call.Parameters["moduleHash"].GetString());
        Assert.Single(extracted.Version.Inputs);
        Assert.Single(extracted.Version.Outputs);
        Assert.Equal(VisionDataType.Image, extracted.Version.Inputs[0].DataType);
        Assert.Contains(extracted.Version.Parameters, x => x.Name == "threshold.threshold");

        var expanded = await runtime.Expander.ExpandAsync(extracted.ReplacementWorkflow, default);
        Assert.DoesNotContain(expanded.Workflow.Nodes, x => x.Type == "module.call");
        var inner = Assert.Single(expanded.Workflow.Nodes, x => x.Id.EndsWith("::threshold", StringComparison.Ordinal));
        Assert.Equal("image.threshold", inner.Type);
        Assert.Contains(expanded.Workflow.Edges, x => x.SourceNodeId == "source" && x.TargetNodeId == inner.Id);
        Assert.Contains(expanded.Workflow.Edges, x => x.SourceNodeId == inner.Id && x.TargetNodeId == "blob");
        runtime.Compiler.Compile(expanded.Workflow);
    }

    [Fact]
    public async Task V052CallParameter_OverridesInternalParameter_ButKeepsPinnedModuleVersion()
    {
        using var env = new TempWebHostEnvironment();
        var runtime = CreateRuntime(env);
        var extracted = await runtime.Authoring.ExtractAsync(new(
            Workflow(128), ["threshold"], "threshold-stage", "Threshold Stage", null, null), default);
        var call = extracted.ReplacementWorkflow.Nodes.Single(x => x.Type == "module.call");
        var parameters = call.Parameters!.ToDictionary(x => x.Key, x => x.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        parameters["threshold.threshold"] = JsonSerializer.SerializeToElement(177d);
        var edited = extracted.ReplacementWorkflow with
        {
            Nodes = extracted.ReplacementWorkflow.Nodes.Select(x => x.Id == call.Id ? x with { Parameters = parameters } : x).ToArray()
        };

        var expanded = await runtime.Expander.ExpandAsync(edited, default);
        var inner = expanded.Workflow.Nodes.Single(x => x.Id.EndsWith("::threshold", StringComparison.Ordinal));
        Assert.Equal(177d, inner.Parameters!["threshold"].GetDouble());
        Assert.Equal(1, call.Parameters!["moduleVersion"].GetInt32());
    }

    [Fact]
    public async Task V052NewVersion_IsImmutable_AndBreakingInterfaceParameterRemovalIsRejected()
    {
        using var env = new TempWebHostEnvironment();
        var runtime = CreateRuntime(env);
        var extracted = await runtime.Authoring.ExtractAsync(new(
            Workflow(128), ["threshold"], "threshold-stage", "Threshold Stage", null, null), default);
        var v1 = extracted.Version;
        var updatedWorkflow = v1.Workflow with
        {
            Nodes = v1.Workflow.Nodes.Select(node =>
            {
                if (node.Id != "threshold") return node;
                var parameters = node.Parameters?.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase) ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                parameters["threshold"] = JsonSerializer.SerializeToElement(155d);
                return node with { Parameters = parameters };
            }).ToArray()
        };
        var v2 = await runtime.Authoring.AddVersionAsync("threshold-stage", new(updatedWorkflow, "tune threshold"), default);
        Assert.Equal(2, v2.Version);
        Assert.NotEqual(v1.ModuleHash, v2.ModuleHash);
        Assert.Equal(128d, (await runtime.Store.GetVersionAsync("threshold-stage", 1, default))!.Parameters.Single(x => x.Name == "threshold.threshold").DefaultValue.GetDouble());
        Assert.Equal(155d, v2.Parameters.Single(x => x.Name == "threshold.threshold").DefaultValue.GetDouble());

        var broken = updatedWorkflow with
        {
            Nodes = updatedWorkflow.Nodes.Select(node => node.Id == "threshold" ? node with { Parameters = new Dictionary<string, JsonElement>() } : node).ToArray()
        };
        await Assert.ThrowsAsync<ApiValidationException>(() => runtime.Authoring.AddVersionAsync("threshold-stage", new(broken, "breaking"), default));
    }

    [Fact]
    public async Task V052NewVersion_CompilesExpandedGraphBeforeCommitting()
    {
        using var env = new TempWebHostEnvironment();
        var runtime = CreateRuntime(env);
        var extracted = await runtime.Authoring.ExtractAsync(new(
            Workflow(128), ["threshold"], "threshold-stage", "Threshold Stage", null, null), default);
        var broken = extracted.Version.Workflow with
        {
            Edges = [.. extracted.Version.Workflow.Edges, new EdgeDefinition("bad-edge", "missing-node", "next", "threshold", "exec")]
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.Authoring.AddVersionAsync("threshold-stage", new(broken, "broken graph"), default));

        var stored = await runtime.Store.GetAsync("threshold-stage", default);
        Assert.Equal(1, stored!.LatestVersion);
    }

    [Fact]
    public async Task V052SchemaV15_CreatesImmutableWorkflowModuleTables()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        // 模块表自 V16 引入：断言当前 schema 不低于该版本（版本持续演进，不再锁定具体快照）
        Assert.True(db.CurrentSchemaVersion >= 16);
        await using var connection = await db.OpenConnectionAsync();
        foreach (var table in new[] { "workflow_modules", "workflow_module_versions" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name;";
            command.Parameters.AddWithValue("$name", table);
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task V052Expansion_RejectsGraphsAboveGlobalNodeBudget()
    {
        using var env = new TempWebHostEnvironment();
        var runtime = CreateRuntime(env);
        var nodes = Enumerable.Range(0, 4097)
            .Select(index => new NodeDefinition($"n{index}", "image.synthetic", null, null, null))
            .ToArray();
        var workflow = new WorkflowDefinition("module-budget", "Module budget", nodes, []);

        var error = await Assert.ThrowsAsync<ApiConflictException>(() => runtime.Expander.ExpandAsync(workflow, default));
        Assert.Contains("global node budget", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task V052Expansion_InstanceAndInnerIdsWithSeparators_NeverCollideAfterPrefixing()
    {
        using var env = new TempWebHostEnvironment();
        var runtime = CreateRuntime(env);
        await runtime.Authoring.ExtractAsync(new(
            SeparatorSource(), ["x::y", "y"], "sep-module", "Sep Module", null, null), default);

        // 朴素拼接 "m::x::y" 会撞车：调用实例 'm' 的内层节点 'x::y' 与实例 'm::x' 的内层节点 'y'。
        // 长度前缀必须让展开 ID 保持单射，含分隔符的 instanceId/innerId 也不得产生重复 ID。
        var host = new WorkflowDefinition("sep-host", "Sep Host",
            [Call("m", "sep-module"), Call("m::x", "sep-module")], []);
        var expanded = await runtime.Expander.ExpandAsync(host, default);

        var nodeIds = expanded.Workflow.Nodes.Select(node => node.Id).ToArray();
        Assert.Equal(4, nodeIds.Length);
        Assert.Equal(4, nodeIds.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("1:m::x::y", nodeIds);
        Assert.Contains("4:m::x::y", nodeIds);
        Assert.Equal(2, expanded.Workflow.Edges.Count);
        Assert.Equal(2, expanded.Workflow.Edges.Select(edge => edge.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task V052Expansion_RejectsDuplicateNodeAndEdgeIdsAfterExpansion()
    {
        using var env = new TempWebHostEnvironment();
        var runtime = CreateRuntime(env);
        await runtime.Authoring.ExtractAsync(new(
            SeparatorSource(), ["x::y", "y"], "sep-module", "Sep Module", null, null), default);

        // 宿主节点伪装成展开后的 ID 也会被检出：展开不允许任何重复节点 ID。
        var nodeCollision = new WorkflowDefinition("dup-node", "Dup node",
            [Call("m", "sep-module"), new NodeDefinition("1:m::y", "image.threshold", "Spoof", null, null)], []);
        var nodeError = await Assert.ThrowsAsync<ApiConflictException>(() => runtime.Expander.ExpandAsync(nodeCollision, default));
        Assert.Contains("duplicate node ids", nodeError.Message);
        Assert.Contains("1:m::y", nodeError.Message);

        // 宿主边与模块内边的展开 ID 碰撞同样必须报错。
        var edgeCollision = new WorkflowDefinition("dup-edge", "Dup edge",
            [Call("m", "sep-module"), new NodeDefinition("q", "image.threshold", "Q", null, null),
             new NodeDefinition("r", "image.threshold", "R", null, null)],
            [new EdgeDefinition("1:m::edge::ie1", "q", "image", "r", "image")]);
        var edgeError = await Assert.ThrowsAsync<ApiConflictException>(() => runtime.Expander.ExpandAsync(edgeCollision, default));
        Assert.Contains("duplicate edge ids", edgeError.Message);
        Assert.Contains("1:m::edge::ie1", edgeError.Message);
    }

    private static WorkflowDefinition SeparatorSource()
        => new(
            "sep-source",
            "Separator Source",
            [
                new NodeDefinition("src", "image.synthetic", "Source", new NodePosition(0, 0), new Dictionary<string, JsonElement>()),
                new NodeDefinition("x::y", "image.threshold", "Inner", new NodePosition(220, 0), new Dictionary<string, JsonElement> { ["threshold"] = JsonSerializer.SerializeToElement(128d) }),
                new NodeDefinition("y", "image.threshold", "Tail", new NodePosition(440, 0), new Dictionary<string, JsonElement> { ["threshold"] = JsonSerializer.SerializeToElement(64d) })
            ],
            [
                new EdgeDefinition("e0", "src", "image", "x::y", "image"),
                new EdgeDefinition("ie1", "x::y", "image", "y", "image")
            ]);

    private static NodeDefinition Call(string id, string moduleId)
        => new(id, "module.call", id, null, new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["moduleId"] = JsonSerializer.SerializeToElement(moduleId),
            ["moduleVersion"] = JsonSerializer.SerializeToElement(1)
        });

    private static RuntimeBundle CreateRuntime(TempWebHostEnvironment env)
    {
        var db = new SqliteMetadataDatabase(env);
        var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require("image.synthetic"), new SyntheticImageNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("image.threshold"), new ThresholdNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("measure.blobs"), new MultiBlobNode(), "builtin");
        var store = new WorkflowModuleStore(db);
        var expander = new WorkflowModuleExpander(store);
        var compiler = new VisionWorkflowCompiler(registry);
        var authoring = new WorkflowModuleAuthoringService(store, registry, expander, compiler);
        return new RuntimeBundle(store, expander, compiler, authoring);
    }

    private static WorkflowDefinition Workflow(double threshold)
        => new(
            "module-host",
            "Module Host",
            [
                new NodeDefinition("source", "image.synthetic", "Source", new NodePosition(0, 0), new Dictionary<string, JsonElement>()),
                new NodeDefinition("threshold", "image.threshold", "Threshold", new NodePosition(220, 0), new Dictionary<string, JsonElement> { ["threshold"] = JsonSerializer.SerializeToElement(threshold) }),
                new NodeDefinition("blob", "measure.blob", "Blob", new NodePosition(440, 0), new Dictionary<string, JsonElement> { ["minArea"] = JsonSerializer.SerializeToElement(100d) })
            ],
            [
                new EdgeDefinition("e1", "source", "image", "threshold", "image"),
                new EdgeDefinition("e2", "threshold", "image", "blob", "image")
            ]);

    private sealed record RuntimeBundle(WorkflowModuleStore Store, WorkflowModuleExpander Expander, VisionWorkflowCompiler Compiler, WorkflowModuleAuthoringService Authoring);
}
