using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Compiles the vendor-neutral visual graph into Workflow Core JSON DSL.
/// V0.29 first resolves explicit Control edges into a recursive structured IR, then emits
/// Workflow Core primitives while retaining VisionPipelineStep fusion inside every nested region.
/// </summary>
public sealed partial class VisionWorkflowCompiler(VisionNodeRegistry registry)
{
    private sealed record CoordinateFrame(string Key, string Label, bool IsTraceable = true);
    private sealed record TransformFrames(
        CoordinateFrame? Source,
        CoordinateFrame? Target,
        IReadOnlyList<CoordinateFrame> MappedFrames);

    private const string ReservedPipelinePrefix = "__vs_pipeline_";
    private const int PlanSchemaVersion = 1;
    private readonly object _identityGate = new();
    private long _catalogRevision = -1;
    private string _catalogIdentity = string.Empty;
    /// <summary>
    /// 计划 key 的每实例记忆。生产循环每件复用同一个锁定快照，交互请求各自反序列化新实例，
    /// 因此引用身份就是天然的内容版本（所有编辑都通过 record `with` 产生新实例）。
    /// 键按弱引用持有、随实例回收；目录修订号参与校验，目录变化后同一个实例会重算。
    /// </summary>
    private readonly ConditionalWeakTable<WorkflowDefinition, PlanKeyMemo> _planKeys = new();
    private sealed record PlanKeyMemo(long CatalogRevision, string Key);
    /// <summary>
    /// DSL 是给人读、给 Workflow Core 解析的工件（非 HTML 场景）：默认编码器会把条件表达式里的
    /// 引号转义成 \u0022，视图/日志里难以辨认；relaxed 编码输出标准的 \" 转义，两种形式解析等价。
    /// </summary>
    private static readonly JsonSerializerOptions DslJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string GetPlanCacheKey(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        long revision;
        string identity;
        lock (_identityGate)
        {
            revision = registry.Revision;
            if (_catalogRevision != revision)
            {
                _catalogIdentity = VisionCatalogSnapshot.ComputeHash(registry.Catalog);
                _catalogRevision = revision;
            }
            identity = _catalogIdentity;
        }

        // 命中记忆时连类型迁移与规范化都省掉：生产每件都会走到这里，而锁定快照的内容不会变。
        if (_planKeys.TryGetValue(workflow, out var memo) && memo.CatalogRevision == revision)
            return memo.Key;

        // 迁移后再取指纹：同一份旧文档与它迁移后的新文档必须命中同一个计划缓存条目。
        var normalized = NodeTypeMigration.Normalize(workflow);
        // Include the full identity: sanitized workflow IDs can otherwise alias each other.
        var input = JsonSerializer.Serialize(new
        {
            normalized.Id,
            Workflow = WorkflowFingerprint.Compute(normalized),
            Catalog = identity,
            Compiler = typeof(VisionWorkflowCompiler).Module.ModuleVersionId,
            Schema = PlanSchemaVersion
        });
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        _planKeys.AddOrUpdate(workflow, new PlanKeyMemo(revision, key));
        return key;
    }

    private readonly string _visionStepType = typeof(VisionNodeStep).AssemblyQualifiedName
        ?? throw new InvalidOperationException("Cannot resolve VisionNodeStep assembly name.");

    private readonly string _pipelineStepType = typeof(VisionPipelineStep).AssemblyQualifiedName
        ?? throw new InvalidOperationException("Cannot resolve VisionPipelineStep assembly name.");

    private readonly string _implicitJoinStepType = typeof(VisionImplicitJoinStep).AssemblyQualifiedName
        ?? throw new InvalidOperationException("Cannot resolve VisionImplicitJoinStep assembly name.");

    private readonly string _forEachCompletionStepType = typeof(VisionForEachCompletionStep).AssemblyQualifiedName
        ?? throw new InvalidOperationException("Cannot resolve VisionForEachCompletionStep assembly name.");

    /// <summary>通用循环（flow.while / flow.repeat / flow.break）的迭代步类型。</summary>
    private readonly string _loopStepType = typeof(VisionLoopStep).AssemblyQualifiedName
        ?? throw new InvalidOperationException("Cannot resolve VisionLoopStep assembly name.");

    private readonly string _dataType = typeof(VisionWorkflowData).AssemblyQualifiedName
        ?? throw new InvalidOperationException("Cannot resolve VisionWorkflowData assembly name.");

    /// <param name="allowUnconnectedRequiredInputs">
    /// Used only when validating a reusable module itself: its boundary inputs are intentionally
    /// unconnected until a caller wires them, but every other compile rule (types, structured flow,
    /// frames, parameters) still applies. A caller workflow is always compiled with the default false.
    /// </param>
    public CompiledWorkflow Compile(WorkflowDefinition workflow, bool allowUnconnectedRequiredInputs = false)
    {
        // 已合并的旧节点类型在编译入口改写为规范类型（含参数补齐），旧文档因此无需手工迁移。
        workflow = NodeTypeMigration.Normalize(workflow);
        if (workflow.Nodes.Count == 0)
            throw new InvalidOperationException("Workflow has no nodes.");
        if (workflow.Nodes.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != workflow.Nodes.Count)
            throw new InvalidOperationException("Workflow contains duplicate node IDs.");
        if (workflow.Nodes.Any(x => x.Id.StartsWith(ReservedPipelinePrefix, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Node IDs beginning with '{ReservedPipelinePrefix}' are reserved for the compiled hybrid runtime.");

        ValidateCatalogAndEdges(workflow, allowUnconnectedRequiredInputs);

        var hash = GetPlanCacheKey(workflow);
        var workflowCoreId = $"vision-{Sanitize(workflow.Id)}-{hash}";
        var context = new CompileContext(workflow.Edges);
        var byId = workflow.Nodes.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

        var controlEdges = workflow.Edges.Where(edge => WorkflowGraph.IsControlEdge(edge, byId, registry)).ToArray();
        WarnNumberListExpectedCount(workflow, controlEdges, context);
        var compiled = controlEdges.Length == 0
            ? CompileLegacyLinear(workflow, context)
            : CompileStructured(workflow, controlEdges, context);

        var dsl = JsonSerializer.Serialize(
            new WorkflowDslDocument(workflowCoreId, 1, _dataType, compiled.Steps),
            DslJsonOptions);

        var segments = context.SnapshotSegments();
        return new CompiledWorkflow(
            workflowCoreId,
            1,
            dsl,
            compiled.VisualOrder,
            segments,
            compiled.ControlRegions,
            context.SnapshotWarnings())
        {
            TryRetryEligibility = compiled.TryRetryEligibility,
            // 分支布局在编译期定稿：段在循环里每轮重入时不再重建字典/字符串键/分支列表。
            PipelineBranchPlans = PipelineBranchPlanner.Build(compiled.ControlRegions, segments)
        };
    }

    /// <summary>
    /// value.numberList expectedCount is also checked at runtime, but a static mismatch is visible
    /// at compile time and should not wait for the first production part to fail.
    /// </summary>
    private static void WarnNumberListExpectedCount(WorkflowDefinition workflow, IReadOnlyList<EdgeDefinition> controlEdges, CompileContext context)
    {
        string[] ports = ["a", "b", "c", "d", "e", "f", "g", "h"];
        var controlIds = controlEdges.Select(edge => edge.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var node in workflow.Nodes.Where(node => node.Type.Equals("value.numberList", StringComparison.OrdinalIgnoreCase)))
        {
            var expected = node.GetInt("expectedCount", 0);
            if (expected <= 0) continue;
            var wired = workflow.Edges
                .Where(edge => !controlIds.Contains(edge.Id)
                    && edge.TargetNodeId.Equals(node.Id, StringComparison.OrdinalIgnoreCase)
                    && ports.Contains(edge.TargetPort, StringComparer.OrdinalIgnoreCase))
                .Select(edge => edge.TargetPort.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .Count();
            if (wired == expected) continue;
            context.AddWarning(new CompileWarning(
                "value.numberList.expectedCount",
                $"value.numberList '{node.Id}' declares expectedCount={expected} but {wired} of the a..h ports are statically wired; "
                + "runtime still validates conditional branches, but a static mismatch fails on the first part.",
                node.Id));
        }
    }
}

public sealed record CompiledWorkflow(
    string WorkflowCoreId,
    int Version,
    string DslJson,
    IReadOnlyList<string> OrderedNodeIds,
    IReadOnlyDictionary<string, IReadOnlyList<string>> PipelineSegments,
    IReadOnlyList<StructuredControlRegion> ControlRegions,
    IReadOnlyList<CompileWarning> Warnings)
{
    public IReadOnlyDictionary<string, TryRetryEligibility> TryRetryEligibility { get; init; }
        = new Dictionary<string, TryRetryEligibility>(StringComparer.OrdinalIgnoreCase);

    /// <summary>每个流水线段预计算好的并行分支布局；顺序执行的段不在表中。</summary>
    public IReadOnlyDictionary<string, PipelineBranchPlan> PipelineBranchPlans { get; init; }
        = new Dictionary<string, PipelineBranchPlan>(StringComparer.OrdinalIgnoreCase);
}
