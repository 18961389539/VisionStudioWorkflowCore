using System.Diagnostics;
using System.Security.Claims;
using System.Text.RegularExpressions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.AI;

public sealed record PromoteAiCaseRequest(
    string Title,
    string Symptom,
    IReadOnlyList<string>? NodeTypes = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<AiStructuredParameterChange>? ParameterChanges = null,
    string? VerifiedMetricsSummary = null,
    string? SourceType = null,
    string? SourceId = null,
    string? Note = null);

public sealed record PromoteAiCaseResponse(
    string CaseId,
    AiCaseMemoryEntry Entry,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 案例沉淀闭环服务：
/// 将已验证的参数调优/复核经验脱敏后写入 <see cref="AiCaseMemoryStore"/>，
/// 并同步写入 <see cref="AiInvocationAuditStore"/>（Purpose = "case-memory-promote"）。
/// </summary>
public sealed partial class AiCasePromotionService(
    AiCaseMemoryStore caseMemoryStore,
    AiInvocationAuditStore auditStore)
{
    public const string AuditPurpose = "case-memory-promote";

    public async Task<PromoteAiCaseResponse> PromoteAsync(
        PromoteAiCaseRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Title))
            throw new ApiValidationException("案例标题 Title 不能为空。");

        if (string.IsNullOrWhiteSpace(request.Symptom))
            throw new ApiValidationException("症状描述 Symptom 不能为空。");

        var sw = Stopwatch.StartNew();
        var now = DateTimeOffset.UtcNow;
        var caseId = $"case-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-case-{Guid.NewGuid():N}"[..22];

        var title = SanitizeText(request.Title.Trim());
        var symptom = SanitizeText(request.Symptom.Trim());
        var sourceType = string.IsNullOrWhiteSpace(request.SourceType) ? null : SanitizeText(request.SourceType.Trim());
        var sourceId = string.IsNullOrWhiteSpace(request.SourceId) ? null : SanitizeText(request.SourceId.Trim());
        var metricsSummary = string.IsNullOrWhiteSpace(request.VerifiedMetricsSummary)
            ? null
            : SanitizeText(request.VerifiedMetricsSummary.Trim());
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : SanitizeText(request.Note.Trim());

        var changes = (request.ParameterChanges ?? [])
            .Select(c => c with
            {
                NodeLabel = c.NodeLabel is null ? null : SanitizeText(c.NodeLabel),
                Reason = SanitizeText(c.Reason)
            })
            .ToArray();

        var nodeTypes = (request.NodeTypes ?? [])
            .Concat(changes.Select(c => c.NodeType))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => SanitizeText(t.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var tags = (request.Tags ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => SanitizeText(t.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var resolutionParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(metricsSummary))
            resolutionParts.Add(metricsSummary);
        if (!string.IsNullOrWhiteSpace(sourceType) || !string.IsNullOrWhiteSpace(sourceId))
            resolutionParts.Add($"来源: {sourceType ?? "manual"}/{sourceId ?? "-"}");
        if (!string.IsNullOrWhiteSpace(note))
            resolutionParts.Add($"备注: {note}");

        var resolutionSummary = resolutionParts.Count > 0
            ? string.Join(" | ", resolutionParts)
            : "已验证并沉淀为历史案例";

        var actor = user?.Identity?.Name;
        var role = user?.FindFirstValue(ClaimTypes.Role);

        var workflowId = string.Equals(sourceType, "workflow", StringComparison.OrdinalIgnoreCase)
            ? sourceId
            : null;
        var planId = string.Equals(sourceType, "plan", StringComparison.OrdinalIgnoreCase)
            ? sourceId
            : null;

        var entry = new AiCaseMemoryEntry(
            CaseId: caseId,
            Title: title,
            SymptomSummary: symptom,
            NodeTypes: nodeTypes,
            WorkflowId: workflowId,
            PlanId: planId,
            Changes: changes,
            RegressionAccuracy: null,
            Tags: tags,
            ResolutionSummary: resolutionSummary,
            CreatedBy: actor,
            CreatedAt: now);

        await caseMemoryStore.RecordAsync(entry, ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: AuditPurpose,
            PlanId: planId,
            SuggestionId: null,
            Actor: actor,
            Role: role,
            SystemPrompt: null,
            UserPrompt: SanitizeText($"Title={title}; Symptom={symptom}; Source={sourceType ?? "-"}:{sourceId ?? "-"}"),
            ProviderId: "case-memory-promoter",
            ModelVersion: "deterministic-v1",
            IsLocalProvider: true,
            ToolCalls:
            [
                new AiToolCallRecord(
                    "AiCaseMemoryStore.RecordAsync",
                    $"caseId={caseId}, nodeTypes={string.Join(',', nodeTypes)}",
                    "Success",
                    sw.ElapsedMilliseconds,
                    resolutionSummary)
            ],
            FinalStatus: "Success",
            FinalResultSummary: $"Promoted case '{caseId}' ({title}) to AiCaseMemoryStore.",
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new PromoteAiCaseResponse(caseId, entry, traceId, now);
    }

    internal static string SanitizeText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var redacted = DiagnosticRedactor.RedactText(text);
        redacted = BearerTokenRegex().Replace(redacted, "Bearer [REDACTED-TOKEN]");
        redacted = KeyValueSecretRegex().Replace(redacted, "$1=[REDACTED-TOKEN]");
        redacted = ApiKeyPrefixRegex().Replace(redacted, "[REDACTED-TOKEN]");
        return redacted;
    }

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?i)\b(token|api[_-]?key|secret|password|passwd|credential)\s*[:=]\s*[^\s,;""']+", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_-]{8,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyPrefixRegex();
}
