using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.AI;

public sealed record TemplateRecommendRequest(
    string Requirement,
    string? PreferredIndustry = null,
    int MaxResults = 5,
    bool UseAiNarrative = false);

public sealed record TemplateRecommendationItem(
    string TemplateId,
    string Name,
    string Category,
    int LatestVersion,
    double MatchScore,
    IReadOnlyList<string> MatchedKeywords,
    IReadOnlyList<string> ParameterAdaptations,
    IReadOnlyList<string> DeviceSlotOverrides,
    string Reason);

public sealed record ModuleRecommendationItem(
    string ModuleId,
    string Name,
    int LatestVersion,
    double MatchScore,
    IReadOnlyList<string> MatchedKeywords,
    IReadOnlyList<string> ParameterAdaptations,
    IReadOnlyList<string> InputPorts,
    IReadOnlyList<string> OutputPorts,
    string Reason);

public sealed record TemplateRecommendResponse(
    string Requirement,
    string? PreferredIndustry,
    IReadOnlyList<string> ExtractedKeywords,
    IReadOnlyList<TemplateRecommendationItem> Templates,
    IReadOnlyList<ModuleRecommendationItem> Modules,
    IReadOnlyList<string> AdaptationChecklist,
    string Summary,
    string AuditTraceId);

/// <summary>
/// 工程模板与可复用子流程模块只读 AI 推荐服务：
/// - 只读检索 EngineeringTemplateStore 与 WorkflowModuleStore；
/// - 基于视觉检测领域词典（尺寸测量、OCR、缺陷、3D、定位、颜色分类等）与元数据匹配打分；
/// - 输出推荐模板/模块及需适配的参数与设备槽位覆盖项；
/// - 支持在线 NarrativeClient 润色与离线规则回退，并完整写入 AiInvocationAuditStore。
/// </summary>
public sealed partial class TemplateModuleAiService(
    EngineeringTemplateStore templateStore,
    WorkflowModuleStore moduleStore,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string RecommendSystemPrompt =
        "你是工业机器视觉工程架构助手。请基于提供的已保存工程模板、可复用子流程模块匹配结果及参数/设备覆盖清单，"
        + "用简体中文给出简明、可落地的选型与适配建议，禁止编造未提供的模板、模块或参数名称。";

    private sealed record DomainConcept(string ConceptName, string[] Keywords, string[] NodeTypeHints);

    private static readonly DomainConcept[] DomainConcepts =
    [
        new("尺寸测量", ["尺寸", "测量", "宽度", "高度", "直径", "圆度", "距离", "精度", "公差", "卡尺", "metrology", "measure", "dimension", "caliper", "width", "height", "diameter", "distance", "tolerance"], ["Caliper", "Metrology", "Measure", "CircleFit", "LineFit"]),
        new("OCR识别", ["ocr", "字符", "文字", "读码", "条码", "二维码", "批次", "序列号", "lot", "barcode", "qr", "text", "font", "charset"], ["Ocr", "Barcode", "QrCode", "TextRead"]),
        new("缺陷检测", ["缺陷", "划痕", "污渍", "裂纹", "异物", "毛刺", "破损", "外观", "表面", "defect", "scratch", "stain", "crack", "surface", "flaw", "anomaly", "inspect"], ["Defect", "Blob", "Anomaly", "Surface", "Threshold"]),
        new("3D测量", ["3d", "点云", "深度", "高度差", "平面度", "共面度", "体积", "轮廓", "pointcloud", "depth", "flatness", "coplanarity", "laser", "profile"], ["3D", "PointCloud", "Depth", "HeightMap", "PlaneFit"]),
        new("视觉定位", ["定位", "对位", "模板匹配", "形状匹配", "坐标", "引导", "抓取", "机器人", "标定", "align", "alignment", "locate", "positioning", "template", "shape", "match", "robot", "calibration", "fiducial"], ["ShapeMatch", "TemplateMatch", "Calibration", "Align", "Robot", "Fixture"]),
        new("颜色分类", ["颜色", "色差", "分类", "分选", "color", "hue", "classify", "classification", "sort"], ["Color", "Classify", "Histogram"]),
        new("图像采集", ["相机", "曝光", "光源", "触发", "取图", "camera", "exposure", "light", "trigger", "capture"], ["ImageSource", "Camera", "Light"])
    ];

    private static readonly string[] IndustryKeywords =
    [
        "半导体", "汽车", "锂电", "光伏", "3c", "pcb", "医药", "包装", "面板", "连接器", "消费电子",
        "semiconductor", "automotive", "battery", "photovoltaic", "electronics", "pharma", "packaging", "panel", "connector"
    ];

    public async Task<TemplateRecommendResponse> RecommendAsync(
        TemplateRecommendRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requirement = request.Requirement?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(requirement))
            throw new ApiValidationException("Requirement is required.");

        var preferredIndustry = string.IsNullOrWhiteSpace(request.PreferredIndustry)
            ? null
            : request.PreferredIndustry.Trim();
        var maxResults = Math.Clamp(request.MaxResults <= 0 ? 5 : request.MaxResults, 1, 20);
        var traceId = $"ai-tm-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var templateSummaries = await templateStore.ListAsync(ct).ConfigureAwait(false);
        var templateDetails = new List<(EngineeringTemplateSummary Summary, EngineeringTemplateVersionDetail Version)>(templateSummaries.Count);
        foreach (var summary in templateSummaries)
        {
            ct.ThrowIfCancellationRequested();
            if (summary.LatestVersion <= 0)
                continue;
            try
            {
                var version = await templateStore.GetVersionAsync(summary.Id, summary.LatestVersion, ct).ConfigureAwait(false);
                templateDetails.Add((summary, version));
            }
            catch (ApiNotFoundException)
            {
                // 跳过元信息存在但版本快照缺失的孤立记录，保持只读推荐健壮性。
            }
        }
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "EngineeringTemplateStore.ListAndLoadLatest",
            $"preferredIndustry={preferredIndustry ?? "*"}",
            "Success",
            sw.ElapsedMilliseconds,
            $"templates={templateDetails.Count}"));

        sw.Restart();
        var modules = await moduleStore.ListAsync(ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "WorkflowModuleStore.ListAsync",
            $"maxResults={maxResults}",
            "Success",
            sw.ElapsedMilliseconds,
            $"modules={modules.Count}"));

        sw.Restart();
        var queryProfile = BuildQueryProfile(requirement, preferredIndustry);

        var recommendedTemplates = templateDetails
            .Select(item => ScoreTemplate(item.Summary, item.Version, queryProfile))
            .Where(item => item.MatchScore > 0)
            .OrderByDescending(item => item.MatchScore)
            .ThenByDescending(item => item.LatestVersion)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToArray();

        var recommendedModules = modules
            .Select(item => ScoreModule(item, queryProfile))
            .Where(item => item.MatchScore > 0)
            .OrderByDescending(item => item.MatchScore)
            .ThenByDescending(item => item.LatestVersion)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToArray();

        var adaptationChecklist = BuildAdaptationChecklist(recommendedTemplates, recommendedModules);
        sw.Stop();

        toolCalls.Add(new AiToolCallRecord(
            "TemplateModuleMatcher.Score",
            $"keywords={queryProfile.ExtractedKeywords.Count}",
            "Success",
            sw.ElapsedMilliseconds,
            $"matchedTemplates={recommendedTemplates.Length}, matchedModules={recommendedModules.Length}, adaptations={adaptationChecklist.Count}"));

        var localSummary = BuildLocalSummary(
            requirement,
            preferredIndustry,
            queryProfile.ExtractedKeywords,
            recommendedTemplates,
            recommendedModules,
            adaptationChecklist);

        var (finalSummary, providerId, modelVersion, aiUsed) = await TryPolishWithNarrativeAsync(
            request.UseAiNarrative,
            "template-module-recommend",
            RecommendSystemPrompt,
            new
            {
                requirement,
                preferredIndustry,
                extractedKeywords = queryProfile.ExtractedKeywords,
                templates = recommendedTemplates,
                modules = recommendedModules,
                adaptationChecklist
            },
            "local-rules",
            "template-module-recommend-v1",
            localSummary,
            ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "template-module-recommend",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: RecommendSystemPrompt,
            UserPrompt: $"requirement={requirement}, industry={preferredIndustry ?? "*"}, maxResults={maxResults}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: $"推荐完成：templates={recommendedTemplates.Length}, modules={recommendedModules.Length}, adaptations={adaptationChecklist.Count}",
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new TemplateRecommendResponse(
            Requirement: requirement,
            PreferredIndustry: preferredIndustry,
            ExtractedKeywords: queryProfile.ExtractedKeywords,
            Templates: recommendedTemplates,
            Modules: recommendedModules,
            AdaptationChecklist: adaptationChecklist,
            Summary: finalSummary,
            AuditTraceId: traceId);
    }

    private sealed record QueryProfile(
        IReadOnlyList<string> ExtractedKeywords,
        IReadOnlyList<DomainConcept> MatchedConcepts,
        IReadOnlyList<string> RawTokens,
        string? PreferredIndustry);

    private static QueryProfile BuildQueryProfile(string requirement, string? preferredIndustry)
    {
        var combined = string.IsNullOrWhiteSpace(preferredIndustry)
            ? requirement
            : $"{requirement} {preferredIndustry}";
        var lower = combined.ToLowerInvariant();

        var matchedConcepts = new List<DomainConcept>();
        var extractedKeywords = new List<string>();
        var seenKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddKeyword(string kw)
        {
            if (!string.IsNullOrWhiteSpace(kw) && seenKeywords.Add(kw))
                extractedKeywords.Add(kw);
        }

        foreach (var concept in DomainConcepts)
        {
            var hits = concept.Keywords.Where(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hits.Length > 0)
            {
                matchedConcepts.Add(concept);
                AddKeyword(concept.ConceptName);
                foreach (var hit in hits)
                    AddKeyword(hit);
            }
        }

        foreach (var ind in IndustryKeywords)
        {
            if (lower.Contains(ind, StringComparison.OrdinalIgnoreCase))
                AddKeyword(ind);
        }

        var rawTokens = new List<string>();
        var seenTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in TokenRegex().Matches(lower))
        {
            var token = m.Value.Trim();
            if (token.Length >= 2 && seenTokens.Add(token))
            {
                rawTokens.Add(token);
                AddKeyword(token);
            }
        }

        return new QueryProfile(extractedKeywords, matchedConcepts, rawTokens, preferredIndustry);
    }

    private static TemplateRecommendationItem ScoreTemplate(
        EngineeringTemplateSummary summary,
        EngineeringTemplateVersionDetail version,
        QueryProfile query)
    {
        var primaryText = $"{summary.Id} {summary.Name} {summary.Category}".ToLowerInvariant();
        var secondaryTextBuilder = new StringBuilder();
        secondaryTextBuilder.Append(summary.Description).Append(' ');
        secondaryTextBuilder.Append(version.Note).Append(' ');
        foreach (var node in version.Workflow.Nodes)
            secondaryTextBuilder.Append(node.Type).Append(' ').Append(node.Name).Append(' ');
        foreach (var param in version.ParametersSchema)
            secondaryTextBuilder.Append(param.Name).Append(' ').Append(param.Description).Append(' ').Append(param.BindingTarget).Append(' ');
        foreach (var slot in version.DeviceSlots)
            secondaryTextBuilder.Append(slot.SlotId).Append(' ').Append(slot.DeviceKind).Append(' ').Append(slot.Description).Append(' ');
        if (version.EnvironmentRequirements.RequiredNodeTypes is not null)
            secondaryTextBuilder.Append(string.Join(' ', version.EnvironmentRequirements.RequiredNodeTypes)).Append(' ');
        if (version.EnvironmentRequirements.RequiredFeatures is not null)
            secondaryTextBuilder.Append(string.Join(' ', version.EnvironmentRequirements.RequiredFeatures)).Append(' ');

        var secondaryText = secondaryTextBuilder.ToString().ToLowerInvariant();
        var nodeTypes = version.Workflow.Nodes.Select(n => n.Type).ToArray();

        double score = 0;
        var matchedKeywords = new List<string>();
        var seenMatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordMatch(string label, double weight)
        {
            score += weight;
            if (seenMatched.Add(label))
                matchedKeywords.Add(label);
        }

        foreach (var concept in query.MatchedConcepts)
        {
            var conceptHit = false;
            foreach (var kw in concept.Keywords)
            {
                if (primaryText.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    RecordMatch(concept.ConceptName, 0.24);
                    conceptHit = true;
                    break;
                }
                if (secondaryText.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    RecordMatch(concept.ConceptName, 0.16);
                    conceptHit = true;
                    break;
                }
            }

            if (concept.NodeTypeHints.Any(hint =>
                nodeTypes.Any(nt => nt.Contains(hint, StringComparison.OrdinalIgnoreCase))))
            {
                RecordMatch(conceptHit ? concept.ConceptName : $"{concept.ConceptName}(节点)", 0.15);
            }
        }

        foreach (var token in query.RawTokens)
        {
            if (primaryText.Contains(token, StringComparison.OrdinalIgnoreCase))
                RecordMatch(token, 0.12);
            else if (secondaryText.Contains(token, StringComparison.OrdinalIgnoreCase))
                RecordMatch(token, 0.06);
        }

        if (!string.IsNullOrWhiteSpace(query.PreferredIndustry))
        {
            var ind = query.PreferredIndustry.ToLowerInvariant();
            if (summary.Category.Contains(ind, StringComparison.OrdinalIgnoreCase) ||
                summary.Name.Contains(ind, StringComparison.OrdinalIgnoreCase) ||
                summary.Description.Contains(ind, StringComparison.OrdinalIgnoreCase))
            {
                RecordMatch($"行业:{query.PreferredIndustry}", 0.20);
            }
        }

        var normalizedScore = Math.Min(1.0, Math.Round(score, 4));
        var paramAdaptations = BuildTemplateParameterAdaptations(version);
        var deviceOverrides = BuildTemplateDeviceOverrides(version);
        var reason = matchedKeywords.Count > 0
            ? $"命中关键词 [{string.Join(", ", matchedKeywords)}]，模板类别 '{summary.Category}' (v{summary.LatestVersion})，包含 {version.Workflow.Nodes.Count} 个节点。"
            : "未命中需求关键词。";

        return new TemplateRecommendationItem(
            TemplateId: summary.Id,
            Name: summary.Name,
            Category: summary.Category,
            LatestVersion: summary.LatestVersion,
            MatchScore: normalizedScore,
            MatchedKeywords: matchedKeywords,
            ParameterAdaptations: paramAdaptations,
            DeviceSlotOverrides: deviceOverrides,
            Reason: reason);
    }

    private static ModuleRecommendationItem ScoreModule(
        WorkflowModuleDescriptor module,
        QueryProfile query)
    {
        var latest = module.Versions.OrderByDescending(v => v.Version).FirstOrDefault();
        var primaryText = $"{module.Id} {module.Name}".ToLowerInvariant();
        var secondaryTextBuilder = new StringBuilder();
        secondaryTextBuilder.Append(module.Description).Append(' ');
        if (latest is not null)
        {
            secondaryTextBuilder.Append(latest.Note).Append(' ');
            foreach (var node in latest.Workflow.Nodes)
                secondaryTextBuilder.Append(node.Type).Append(' ').Append(node.Name).Append(' ');
            foreach (var param in latest.Parameters)
                secondaryTextBuilder.Append(param.Name).Append(' ').Append(param.Label).Append(' ').Append(param.Description).Append(' ').Append(param.Group).Append(' ');
            foreach (var port in latest.Inputs.Concat(latest.Outputs))
                secondaryTextBuilder.Append(port.Name).Append(' ').Append(port.DataType).Append(' ');
        }

        var secondaryText = secondaryTextBuilder.ToString().ToLowerInvariant();
        var nodeTypes = latest?.Workflow.Nodes.Select(n => n.Type).ToArray() ?? [];

        double score = 0;
        var matchedKeywords = new List<string>();
        var seenMatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordMatch(string label, double weight)
        {
            score += weight;
            if (seenMatched.Add(label))
                matchedKeywords.Add(label);
        }

        foreach (var concept in query.MatchedConcepts)
        {
            var conceptHit = false;
            foreach (var kw in concept.Keywords)
            {
                if (primaryText.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    RecordMatch(concept.ConceptName, 0.25);
                    conceptHit = true;
                    break;
                }
                if (secondaryText.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    RecordMatch(concept.ConceptName, 0.16);
                    conceptHit = true;
                    break;
                }
            }

            if (concept.NodeTypeHints.Any(hint =>
                nodeTypes.Any(nt => nt.Contains(hint, StringComparison.OrdinalIgnoreCase))))
            {
                RecordMatch(conceptHit ? concept.ConceptName : $"{concept.ConceptName}(节点)", 0.15);
            }
        }

        foreach (var token in query.RawTokens)
        {
            if (primaryText.Contains(token, StringComparison.OrdinalIgnoreCase))
                RecordMatch(token, 0.12);
            else if (secondaryText.Contains(token, StringComparison.OrdinalIgnoreCase))
                RecordMatch(token, 0.06);
        }

        if (!string.IsNullOrWhiteSpace(query.PreferredIndustry))
        {
            var ind = query.PreferredIndustry.ToLowerInvariant();
            if (module.Name.Contains(ind, StringComparison.OrdinalIgnoreCase) ||
                module.Description.Contains(ind, StringComparison.OrdinalIgnoreCase))
            {
                RecordMatch($"行业:{query.PreferredIndustry}", 0.15);
            }
        }

        var normalizedScore = Math.Min(1.0, Math.Round(score, 4));
        var paramAdaptations = latest is null
            ? Array.Empty<string>()
            : latest.Parameters.Select(p =>
            {
                var rangeText = (p.Min.HasValue || p.Max.HasValue)
                    ? $"，范围 [{p.Min?.ToString() ?? "-∞"}..{p.Max?.ToString() ?? "+∞"}]"
                    : string.Empty;
                var unitText = string.IsNullOrWhiteSpace(p.Unit) ? string.Empty : $" {p.Unit}";
                return $"{p.Name} ({p.Type}): 默认 {p.DefaultValue}{unitText}{rangeText} -> 绑定 {p.InternalNodeId}.{p.InternalParameter}";
            }).ToArray();

        var inputPorts = latest?.Inputs.Select(i => $"{i.Name}:{i.DataType}").ToArray() ?? [];
        var outputPorts = latest?.Outputs.Select(o => $"{o.Name}:{o.DataType}").ToArray() ?? [];
        var reason = matchedKeywords.Count > 0
            ? $"命中关键词 [{string.Join(", ", matchedKeywords)}]，模块 v{module.LatestVersion}，输入 {inputPorts.Length} 个/输出 {outputPorts.Length} 个端口。"
            : "未命中需求关键词。";

        return new ModuleRecommendationItem(
            ModuleId: module.Id,
            Name: module.Name,
            LatestVersion: module.LatestVersion,
            MatchScore: normalizedScore,
            MatchedKeywords: matchedKeywords,
            ParameterAdaptations: paramAdaptations,
            InputPorts: inputPorts,
            OutputPorts: outputPorts,
            Reason: reason);
    }

    private static IReadOnlyList<string> BuildTemplateParameterAdaptations(EngineeringTemplateVersionDetail version)
    {
        var items = new List<string>();
        foreach (var p in version.ParametersSchema)
        {
            var hasDefault = version.DefaultParameters.TryGetValue(p.Name, out var defVal) || p.DefaultValue.HasValue;
            var effectiveDefault = version.DefaultParameters.TryGetValue(p.Name, out defVal)
                ? defVal.ToString()
                : p.DefaultValue?.ToString() ?? "<未设置>";
            var rangeText = (p.Min.HasValue || p.Max.HasValue)
                ? $"，允许范围 [{p.Min?.ToString() ?? "-∞"}..{p.Max?.ToString() ?? "+∞"}]"
                : string.Empty;
            var targetText = string.IsNullOrWhiteSpace(p.BindingTarget) ? string.Empty : $"（绑定 {p.BindingTarget}）";
            var reqTag = p.Required || !hasDefault ? "必填/需确认" : "可微调";
            items.Add($"{p.Name} ({p.Type}, {reqTag}): 默认 {effectiveDefault}{rangeText}{targetText}");
        }
        return items;
    }

    private static IReadOnlyList<string> BuildTemplateDeviceOverrides(EngineeringTemplateVersionDetail version)
    {
        var items = new List<string>();
        foreach (var slot in version.DeviceSlots)
        {
            var reqTag = slot.Required ? "必需" : "可选";
            var defaultDev = string.IsNullOrWhiteSpace(slot.DefaultDeviceId) ? "未绑定" : slot.DefaultDeviceId;
            var paramKey = string.IsNullOrWhiteSpace(slot.ParameterKey) ? string.Empty : $"，参数键 {slot.ParameterKey}";
            items.Add($"槽位 {slot.SlotId} ({slot.DeviceKind}, {reqTag}): 默认 '{defaultDev}'{paramKey} -> 实例化时需提供 DeviceOverrideEntry");
        }

        var env = version.EnvironmentRequirements;
        if (env.MinCameras is > 0 || env.MinLights is > 0 || env.MinRobots is > 0)
        {
            items.Add($"环境最低设备要求: 相机>={env.MinCameras ?? 0}, 光源>={env.MinLights ?? 0}, 机器人>={env.MinRobots ?? 0}");
        }
        return items;
    }

    private static IReadOnlyList<string> BuildAdaptationChecklist(
        IReadOnlyList<TemplateRecommendationItem> templates,
        IReadOnlyList<ModuleRecommendationItem> modules)
    {
        var checklist = new List<string>();
        if (templates.Count > 0)
        {
            var top = templates[0];
            foreach (var p in top.ParameterAdaptations)
                checklist.Add($"[模板:{top.TemplateId}] 参数 {p}");
            foreach (var d in top.DeviceSlotOverrides)
                checklist.Add($"[模板:{top.TemplateId}] {d}");
        }

        foreach (var mod in modules.Take(3))
        {
            foreach (var p in mod.ParameterAdaptations)
                checklist.Add($"[模块:{mod.ModuleId}] 参数 {p}");
        }

        return checklist;
    }

    private static string BuildLocalSummary(
        string requirement,
        string? preferredIndustry,
        IReadOnlyList<string> extractedKeywords,
        IReadOnlyList<TemplateRecommendationItem> templates,
        IReadOnlyList<ModuleRecommendationItem> modules,
        IReadOnlyList<string> adaptationChecklist)
    {
        var industryPart = string.IsNullOrWhiteSpace(preferredIndustry) ? string.Empty : $"（行业偏好：{preferredIndustry}）";
        var kwPart = extractedKeywords.Count > 0 ? string.Join("、", extractedKeywords.Take(8)) : "无显式关键词";

        if (templates.Count == 0 && modules.Count == 0)
        {
            return $"针对需求「{requirement}」{industryPart}，提取关键词 [{kwPart}]，当前已保存的工程模板与子流程模块中未发现高匹配项，建议新建模板或补充领域关键词后再试。";
        }

        var topTemplate = templates.FirstOrDefault();
        var topModule = modules.FirstOrDefault();
        var sb = new StringBuilder();
        sb.Append($"针对需求「{requirement}」{industryPart}，提取关键词 [{kwPart}]，共推荐 {templates.Count} 个工程模板与 {modules.Count} 个可复用子流程模块。");
        if (topTemplate is not null)
            sb.Append($"首选模板：{topTemplate.Name} ({topTemplate.TemplateId} v{topTemplate.LatestVersion}，匹配度 {topTemplate.MatchScore:P0})。");
        if (topModule is not null)
            sb.Append($"首选子流程模块：{topModule.Name} ({topModule.ModuleId} v{topModule.LatestVersion}，匹配度 {topModule.MatchScore:P0})。");
        if (adaptationChecklist.Count > 0)
            sb.Append($"落地前需完成 {adaptationChecklist.Count} 项参数/设备槽位适配。");
        return sb.ToString();
    }

    private async Task<(string Text, string ProviderId, string ModelVersion, bool AiUsed)> TryPolishWithNarrativeAsync(
        bool useAiNarrative,
        string purpose,
        string systemPrompt,
        object payloadObj,
        string defaultProviderId,
        string defaultModelVersion,
        string localFallback,
        CancellationToken ct)
    {
        var client = useAiNarrative ? providers.NarrativeClient : null;
        if (client is null)
            return (localFallback, defaultProviderId, defaultModelVersion, false);

        using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
        if (!health.Online)
            return (localFallback, defaultProviderId, defaultModelVersion, false);

        var payload = JsonSerializer.Serialize(payloadObj, JsonOptions);
        var completion = await client.CompleteAsync(new AiCompletionRequest(
            Purpose: purpose,
            SystemPrompt: systemPrompt,
            UserPrompt: $"请基于以下结构化推荐结果生成简洁清晰的中文选型与适配说明：\n{payload}",
            ContainsCustomerImage: false,
            MaxOutputChars: 2000), ct).ConfigureAwait(false);

        if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
            return (completion.Text.Trim(), client.Descriptor.Id, client.Descriptor.Model, true);

        return (localFallback, client.Descriptor.Id, client.Descriptor.Model, false);
    }

    [GeneratedRegex(@"[a-z0-9_+-]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();
}
