using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;

namespace VisionStudio.Api.AI;

public sealed record UpgradeAiExplainRequest(
    string? BundleId = null,
    bool UseAiNarrative = true);

public sealed record UpgradeAiFinding(
    string Code,
    string Category,
    string Severity,
    string Title,
    string Detail,
    IReadOnlyList<string>? AffectedDocuments = null,
    IReadOnlyList<string>? AffectedNodeTypes = null,
    string? Remediation = null);

public sealed record UpgradeAiExplainResponse(
    string ExplanationId,
    string BundleId,
    string SourceMode,
    string TargetRuntimeVersion,
    string CatalogHash,
    string RiskLevel,
    int TotalDocumentsScanned,
    int CompatibleCount,
    int NeedsMigrationCount,
    int BlockedCount,
    int DeprecatedNodeTypeCount,
    int ContractBreakingChangeCount,
    IReadOnlyList<UpgradeAiFinding> Findings,
    IReadOnlyList<string> SuggestedMigrationOrder,
    string ExecutiveSummary,
    string RuleSummary,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset GeneratedAt);

/// <summary>
/// 升级兼容性只读 AI 解读服务：
/// - 读取指定预检报告（GetReportAsync）或执行只读预检评估（GeneratePreflightAsync，不落盘、不写回滚包）；
/// - 识别已弃用节点类型、契约破坏项、受影响工作流数量与迁移风险，输出结构化发现与建议迁移顺序；
/// - 支持在线 NarrativeClient 润色与离线规则回退，并将分析过程写入 AiInvocationAuditStore。
/// </summary>
public sealed class UpgradeCompatibilityAiService(
    UpgradeCompatibilityService upgradeService,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉平台升级兼容性只读分析助手。你只能基于提供的升级预检报告、节点契约差异与规则评估证据，"
        + "用客观、严谨的简体中文输出升级风险评估、受影响工作流摘要与建议迁移顺序，严禁编造未观测的节点或工作流。";

    public async Task<UpgradeAiExplainResponse> ExplainAsync(
        UpgradeAiExplainRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        var useAiNarrative = request?.UseAiNarrative ?? true;
        var requestedBundleId = string.IsNullOrWhiteSpace(request?.BundleId)
            ? null
            : request.BundleId.Trim();

        var explanationId = $"upg-ai-{Guid.NewGuid():N}"[..20];
        var traceId = $"upg-trace-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        UpgradePreflightBundle bundle;
        string sourceMode;

        if (requestedBundleId is not null)
        {
            var loaded = await upgradeService.GetReportAsync(requestedBundleId, ct).ConfigureAwait(false);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "UpgradeCompatibilityService.GetReportAsync",
                $"bundleId={requestedBundleId}",
                loaded is null ? "NotFound" : "Success",
                sw.ElapsedMilliseconds,
                loaded is null
                    ? "bundle not found"
                    : $"docs={loaded.RecipeCompatibility.TotalDocumentsScanned}, blocked={loaded.RecipeCompatibility.BlockedCount}"));

            if (loaded is null)
                throw new ApiNotFoundException($"未找到升级预检报告 '{requestedBundleId}'。");

            bundle = loaded;
            sourceMode = "ExistingBundle";
        }
        else
        {
            bundle = await upgradeService.GeneratePreflightAsync(
                new UpgradePreflightRequest(
                    CreateRollbackPoint: false,
                    IncludeArtifactsInRollback: false,
                    PersistBundle: false),
                ct).ConfigureAwait(false);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "UpgradeCompatibilityService.GeneratePreflightAsync",
                "createRollbackPoint=false, persistBundle=false",
                "Success",
                sw.ElapsedMilliseconds,
                $"bundleId={bundle.BundleId}, docs={bundle.RecipeCompatibility.TotalDocumentsScanned}, needsMigration={bundle.RecipeCompatibility.NeedsMigrationCount}, blocked={bundle.RecipeCompatibility.BlockedCount}"));
            sourceMode = "LiveReadOnlyPreflight";
        }

        sw.Restart();
        var analysis = EvaluateBundle(bundle);
        var ruleSummary = BuildRuleSummary(bundle, analysis);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "UpgradeCompatibilityAiAnalyzer.Evaluate",
            $"bundleId={bundle.BundleId}",
            "Success",
            sw.ElapsedMilliseconds,
            $"risk={analysis.RiskLevel}, deprecatedTypes={analysis.DeprecatedNodeTypeCount}, breaking={analysis.ContractBreakingChangeCount}, findings={analysis.Findings.Count}"));

        var providerId = "local-rules";
        var modelVersion = "upgrade-ai-rules-v1";
        var aiUsed = false;
        var executiveSummary = ruleSummary;

        var client = useAiNarrative ? providers.NarrativeClient : null;
        if (client is not null)
        {
            try
            {
                using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
                if (health.Online)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        bundleId = bundle.BundleId,
                        targetRuntimeVersion = bundle.TargetRuntimeVersion,
                        riskLevel = analysis.RiskLevel,
                        totalDocumentsScanned = bundle.RecipeCompatibility.TotalDocumentsScanned,
                        compatibleCount = bundle.RecipeCompatibility.CompatibleCount,
                        needsMigrationCount = bundle.RecipeCompatibility.NeedsMigrationCount,
                        blockedCount = bundle.RecipeCompatibility.BlockedCount,
                        deprecatedNodeTypeCount = analysis.DeprecatedNodeTypeCount,
                        contractBreakingChangeCount = analysis.ContractBreakingChangeCount,
                        findings = analysis.Findings.Select(f => new
                        {
                            f.Code,
                            f.Category,
                            f.Severity,
                            f.Title,
                            f.Detail,
                            f.AffectedDocuments,
                            f.AffectedNodeTypes,
                            f.Remediation
                        }),
                        suggestedMigrationOrder = analysis.SuggestedMigrationOrder
                    }, JsonOptions);

                    var aiSw = Stopwatch.StartNew();
                    var completion = await client.CompleteAsync(new AiCompletionRequest(
                        Purpose: "upgrade-compatibility-explain",
                        SystemPrompt: SystemPrompt,
                        UserPrompt: $"请基于以下升级兼容性预检数据与规则评估结果，生成简洁、可执行的工程升级解读摘要（禁止编造未提供的数值或节点）：\n{payload}",
                        ContainsCustomerImage: false,
                        MaxOutputChars: 2000), ct).ConfigureAwait(false);
                    aiSw.Stop();

                    providerId = client.Descriptor.Id;
                    modelVersion = client.Descriptor.Model;
                    if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                    {
                        executiveSummary = completion.Text.Trim();
                        aiUsed = true;
                        toolCalls.Add(new AiToolCallRecord(
                            "AiNarrativeClient.CompleteAsync",
                            $"provider={providerId}",
                            "Success",
                            aiSw.ElapsedMilliseconds,
                            $"chars={executiveSummary.Length}"));
                    }
                    else
                    {
                        toolCalls.Add(new AiToolCallRecord(
                            "AiNarrativeClient.CompleteAsync",
                            $"provider={providerId}",
                            "FallbackToRules",
                            aiSw.ElapsedMilliseconds,
                            completion.Error ?? "empty completion"));
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // 叙述模型离线或超时时回退到规则结论摘要
            }
        }

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "upgrade-compatibility-explain",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirst(ClaimTypes.Role)?.Value,
            SystemPrompt: SystemPrompt,
            UserPrompt: $"bundleId={bundle.BundleId}; sourceMode={sourceMode}; useAiNarrative={useAiNarrative}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: executiveSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new UpgradeAiExplainResponse(
            ExplanationId: explanationId,
            BundleId: bundle.BundleId,
            SourceMode: sourceMode,
            TargetRuntimeVersion: bundle.TargetRuntimeVersion,
            CatalogHash: bundle.CatalogHash,
            RiskLevel: analysis.RiskLevel,
            TotalDocumentsScanned: bundle.RecipeCompatibility.TotalDocumentsScanned,
            CompatibleCount: bundle.RecipeCompatibility.CompatibleCount,
            NeedsMigrationCount: bundle.RecipeCompatibility.NeedsMigrationCount,
            BlockedCount: bundle.RecipeCompatibility.BlockedCount,
            DeprecatedNodeTypeCount: analysis.DeprecatedNodeTypeCount,
            ContractBreakingChangeCount: analysis.ContractBreakingChangeCount,
            Findings: analysis.Findings,
            SuggestedMigrationOrder: analysis.SuggestedMigrationOrder,
            ExecutiveSummary: executiveSummary,
            RuleSummary: ruleSummary,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            GeneratedAt: now);
    }

    private sealed record UpgradeAnalysis(
        string RiskLevel,
        int DeprecatedNodeTypeCount,
        int ContractBreakingChangeCount,
        IReadOnlyList<UpgradeAiFinding> Findings,
        IReadOnlyList<string> SuggestedMigrationOrder);

    private static UpgradeAnalysis EvaluateBundle(UpgradePreflightBundle bundle)
    {
        var findings = new List<UpgradeAiFinding>();
        var recipe = bundle.RecipeCompatibility;
        var migration = bundle.NodeMigration;
        var diff = bundle.ConfigDiff;

        // 1. 统计已弃用节点类型（来自运行期遥测 + 节点快照中的类型变更）
        var deprecatedTypes = new Dictionary<string, (string Canonical, HashSet<string> Docs, long LoadHits, long CompileHits)>(StringComparer.OrdinalIgnoreCase);

        foreach (var usage in migration.LegacyTelemetry)
        {
            if (!deprecatedTypes.TryGetValue(usage.LegacyType, out var entry))
                entry = (usage.CanonicalType, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, 0);

            foreach (var doc in usage.RecentDocuments)
                entry.Docs.Add(doc);
            entry.LoadHits += usage.LoadCount;
            entry.CompileHits += usage.CompileCount;
            deprecatedTypes[usage.LegacyType] = entry;
        }

        foreach (var doc in migration.Documents)
        {
            foreach (var snap in doc.NodeSnapshots)
            {
                if (string.Equals(snap.BeforeType, snap.AfterType, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!deprecatedTypes.TryGetValue(snap.BeforeType, out var entry))
                    entry = (snap.AfterType, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, 0);

                entry.Docs.Add(doc.DocumentId);
                deprecatedTypes[snap.BeforeType] = entry;
            }
        }

        foreach (var pair in deprecatedTypes.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var legacy = pair.Key;
            var info = pair.Value;
            var docs = info.Docs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToArray();
            findings.Add(new UpgradeAiFinding(
                Code: "DEPRECATED_NODE_TYPE",
                Category: "DeprecatedNodeType",
                Severity: docs.Length > 0 || info.LoadHits > 0 ? "Medium" : "Low",
                Title: $"检测到已弃用节点类型 {legacy} → {info.Canonical}",
                Detail: $"旧节点类型 '{legacy}' 应迁移为规范类型 '{info.Canonical}'；关联文档 {docs.Length} 个，运行期加载 {info.LoadHits} 次 / 编译归一化 {info.CompileHits} 次。",
                AffectedDocuments: docs,
                AffectedNodeTypes: [legacy, info.Canonical],
                Remediation: "先执行 POST /api/workflows/migrate-contracts（write=false 预演确认快照，再 write=true 持久化保存），发布版 JobVersion/Module 需在编辑器复核后重新保存。"));
        }

        // 2. 契约阻断项（BlockingReasons）
        var breakingCount = 0;
        if (migration.BlockingReasons.Count > 0)
        {
            foreach (var group in migration.BlockingReasons.GroupBy(b => b.Code, StringComparer.OrdinalIgnoreCase))
            {
                var first = group.First();
                var docs = group.Select(b => b.DocumentId).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                var nodeTypes = group.Select(b => b.NodeType).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                breakingCount += group.Count();

                findings.Add(new UpgradeAiFinding(
                    Code: $"BLOCKING_{group.Key}",
                    Category: "ContractBreaking",
                    Severity: "Critical",
                    Title: $"存在 {group.Count()} 处升级阻断契约问题（{group.Key}）",
                    Detail: $"{first.Message}（受影响文档：{string.Join(", ", docs.Take(5))}{(docs.Length > 5 ? " 等" : string.Empty)}）。",
                    AffectedDocuments: docs,
                    AffectedNodeTypes: nodeTypes,
                    Remediation: first.Remediation));
            }
        }

        // 3. 破坏性契约变更（端口/单位/坐标系/算法后端）
        var portUnitCoordBackendCount = diff.PortChangeCount + diff.UnitChangeCount + diff.CoordinateChangeCount + diff.BackendChangeCount;
        if (portUnitCoordBackendCount > 0)
        {
            breakingCount += portUnitCoordBackendCount;
            var affectedDocs = diff.NodeDiffs
                .Where(d => d.PortChanges.Count > 0 || d.UnitChanges.Count > 0 || d.CoordinateSystemChanges.Count > 0 || d.AlgorithmBackendChanges.Count > 0)
                .Select(d => d.DocumentId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var affectedTypes = diff.NodeDiffs
                .Where(d => d.PortChanges.Count > 0 || d.UnitChanges.Count > 0 || d.CoordinateSystemChanges.Count > 0 || d.AlgorithmBackendChanges.Count > 0)
                .Select(d => d.AfterType)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            findings.Add(new UpgradeAiFinding(
                Code: "CONTRACT_SEMANTIC_BREAKING",
                Category: "ContractBreaking",
                Severity: "High",
                Title: $"检测到 {portUnitCoordBackendCount} 项高风险契约变更（端口/单位/坐标系/算法后端）",
                Detail: $"端口变更 {diff.PortChangeCount} 项、单位变更 {diff.UnitChangeCount} 项、坐标系变更 {diff.CoordinateChangeCount} 项、算法后端变更 {diff.BackendChangeCount} 项，升级后可能导致连线失效或数值基准偏移。",
                AffectedDocuments: affectedDocs,
                AffectedNodeTypes: affectedTypes,
                Remediation: "对照 ConfigDiff 核对受影响工作流的上下游连线、单位换算与手眼/像素坐标系，并在现场使用标准件复测验证。"));
        }

        // 4. 参数/默认值差异
        var paramAndDefaultCount = diff.ParameterChangeCount + diff.DefaultChangeCount;
        if (paramAndDefaultCount > 0)
        {
            var affectedDocs = diff.NodeDiffs
                .Where(d => d.ParameterDiffs.Count > 0 || d.ParameterDefaultChanges.Count > 0)
                .Select(d => d.DocumentId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            findings.Add(new UpgradeAiFinding(
                Code: "PARAMETER_CONTRACT_DIFF",
                Category: "ConfigContractDiff",
                Severity: "Medium",
                Title: $"检测到 {paramAndDefaultCount} 项参数或默认值迁移差异",
                Detail: $"参数结构迁移 {diff.ParameterChangeCount} 项、默认值变化 {diff.DefaultChangeCount} 项，共涉及 {affectedDocs.Length} 个配方文档。",
                AffectedDocuments: affectedDocs,
                Remediation: "审阅节点迁移前后的 ParameterDiffs 快照，确认未显式配置的参数采用新默认值是否符合工艺要求。"));
        }

        // 5. 平台差异节点提示
        var platformDocs = recipe.Items.Where(i => i.PlatformVarianceNodeTypes.Count > 0).ToArray();
        if (platformDocs.Length > 0)
        {
            var varianceTypes = platformDocs.SelectMany(i => i.PlatformVarianceNodeTypes).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            findings.Add(new UpgradeAiFinding(
                Code: "PLATFORM_VARIANCE_NODES",
                Category: "PlatformVariance",
                Severity: "Medium",
                Title: $"发现 {varianceTypes.Length} 类存在跨平台差异的节点",
                Detail: $"以下节点在 Windows/Linux 或不同硬件后端间存在行为差异：{string.Join(", ", varianceTypes)}。",
                AffectedDocuments: platformDocs.Select(d => d.DocumentId).ToArray(),
                AffectedNodeTypes: varianceTypes,
                Remediation: "若目标现场存在 OS 或硬件后端切换，请按现场验证清单执行真机/样本回归。"));
        }

        // 6. 不可变发布版资产（JobVersion / Module）提醒
        var immutableDocsNeedingAction = recipe.Items
            .Where(i => !string.Equals(i.DocumentKind, "Workflow", StringComparison.OrdinalIgnoreCase) && i.Status != "Compatible")
            .ToArray();
        if (immutableDocsNeedingAction.Length > 0)
        {
            findings.Add(new UpgradeAiFinding(
                Code: "IMMUTABLE_RECIPES_NEED_RESAVE",
                Category: "MigrationScope",
                Severity: "Medium",
                Title: $"{immutableDocsNeedingAction.Length} 个已发布作业版本或模块需要人工复核后重新保存",
                Detail: "已发布的 JobVersion 与 WorkflowModule 为保持内容哈希不可变，批量迁移接口不会自动改写它们。",
                AffectedDocuments: immutableDocsNeedingAction.Select(i => i.DocumentId).ToArray(),
                Remediation: "在工作流编辑器中打开对应版本/模块，确认迁移结果并发布新版本。"));
        }

        // 7. 回滚点就绪性检查
        if (!bundle.RollbackPoint.Created)
        {
            findings.Add(new UpgradeAiFinding(
                Code: "NO_ROLLBACK_POINT",
                Category: "RollbackReadiness",
                Severity: recipe.NeedsMigrationCount > 0 || recipe.BlockedCount > 0 ? "Medium" : "Low",
                Title: "当前预检报告未创建一致性回滚快照",
                Detail: "本次为只读预检模式（RollbackPoint.Created=false），正式升级或批量写入迁移前必须创建现场数据回滚点。",
                Remediation: "执行 POST /api/upgrade/preflight（createRollbackPoint=true）或 POST /api/storage/backup 创建回滚备份。"));
        }

        var riskLevel = (recipe.BlockedCount > 0 || migration.BlockingReasons.Count > 0)
            ? "Critical"
            : (portUnitCoordBackendCount > 0 || (recipe.NeedsMigrationCount > 0 && !bundle.RollbackPoint.Created))
                ? "High"
                : (recipe.NeedsMigrationCount > 0 || deprecatedTypes.Count > 0 || paramAndDefaultCount > 0)
                    ? "Medium"
                    : "Low";

        var order = BuildSuggestedMigrationOrder(bundle, deprecatedTypes.Keys.ToArray(), immutableDocsNeedingAction);

        return new UpgradeAnalysis(
            RiskLevel: riskLevel,
            DeprecatedNodeTypeCount: deprecatedTypes.Count,
            ContractBreakingChangeCount: breakingCount,
            Findings: findings,
            SuggestedMigrationOrder: order);
    }

    private static IReadOnlyList<string> BuildSuggestedMigrationOrder(
        UpgradePreflightBundle bundle,
        string[] deprecatedTypes,
        RecipeCompatibilityItem[] immutableDocs)
    {
        var steps = new List<string>();
        var step = 1;

        if (!bundle.RollbackPoint.Created)
            steps.Add($"{step++}. 创建现场回滚快照：调用 POST /api/upgrade/preflight（createRollbackPoint=true）备份数据库、配方、标定资产与相机配置。");
        else
            steps.Add($"{step++}. 确认回滚点就绪：已存在备份 '{bundle.RollbackPoint.BackupId}'，升级异常时可通过 POST /api/storage/restore 回滚。");

        if (bundle.RecipeCompatibility.BlockedCount > 0 || bundle.NodeMigration.BlockingReasons.Count > 0)
        {
            var blockedIds = bundle.RecipeCompatibility.Items
                .Where(i => i.Status == "Blocked")
                .Select(i => i.DocumentId)
                .Take(5);
            steps.Add($"{step++}. 优先处理阻断项（{bundle.RecipeCompatibility.BlockedCount} 个文档）：修复或替换阻断配方 [{string.Join(", ", blockedIds)}]，否则迁移无法完成。");
        }

        if (deprecatedTypes.Length > 0 || bundle.RecipeCompatibility.NeedsMigrationCount > 0)
        {
            steps.Add($"{step++}. 预演并执行工作流契约迁移：先调用 POST /api/workflows/migrate-contracts（write=false）核对前后快照，确认无误后设 write=true 完成落盘（涉及已弃用节点：{string.Join(", ", deprecatedTypes.DefaultIfEmpty("无"))}）。");
        }

        if (immutableDocs.Length > 0)
        {
            steps.Add($"{step++}. 复核并重新发布不可变资产：在编辑器中打开受影响的 {immutableDocs.Length} 个 JobVersion / Module 并重新发布版本。");
        }

        steps.Add($"{step}. 执行现场验证清单：完成 {bundle.VerificationChecklist.TotalItems} 项现场验证（含 {bundle.VerificationChecklist.MandatoryBlockingItems} 项强制项），重点验证单位/坐标系/算法后端变更后的测量精度。");
        return steps;
    }

    private static string BuildRuleSummary(UpgradePreflightBundle bundle, UpgradeAnalysis analysis)
    {
        var recipe = bundle.RecipeCompatibility;
        var sb = new StringBuilder();
        sb.Append($"升级兼容性 AI 解读（目标运行时 {bundle.TargetRuntimeVersion}，风险等级：{analysis.RiskLevel}）：");
        sb.Append($"共扫描配方文档 {recipe.TotalDocumentsScanned} 份（兼容 {recipe.CompatibleCount}、待迁移 {recipe.NeedsMigrationCount}、阻断 {recipe.BlockedCount}）；");
        sb.Append($"发现已弃用节点类型 {analysis.DeprecatedNodeTypeCount} 种、契约破坏/阻断项 {analysis.ContractBreakingChangeCount} 处、结构化发现 {analysis.Findings.Count} 条。");

        if (analysis.Findings.Count > 0)
        {
            var top = analysis.Findings.First();
            sb.Append($"首要关注：{top.Title}。");
        }
        else
        {
            sb.Append("所有配方与当前节点契约完全兼容，可直接按标准流程执行升级前备份与现场验证。");
        }

        return sb.ToString();
    }
}
