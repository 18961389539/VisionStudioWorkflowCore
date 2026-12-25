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

public sealed record OcrRuleSuggestRequest(
    IReadOnlyList<string> Samples,
    string? TemplateName = null,
    bool UseAiNarrative = false);

public sealed record OcrRuleSuggestResponse(
    string SuggestedRegex,
    string? SuggestedPositionalPattern,
    string SuggestedCharset,
    double SuggestedMinCharConfidence,
    double SampleMatchRate,
    string Explanation,
    string AuditTraceId);

public sealed record TemplateGcExplainRequest(
    string AssetKind,
    int RetainLatestVersions = 1,
    bool UseAiNarrative = false);

public sealed record TemplateGcExplainResponse(
    int TotalAssets,
    int ReclaimableCount,
    long ReclaimableBytes,
    int ProtectedCount,
    string RiskLevel,
    string Summary,
    IReadOnlyList<string> Recommendations,
    string AuditTraceId);

/// <summary>
/// OCR 规则自动生成与模板/模型资产清理评估只读 AI 服务：
/// - SuggestOcrRulesAsync：从样例字符串确定性推导字符集、定长位置掩码与精确正则，并在全量样例上回测验证；
/// - ExplainAssetGcAsync：只读评估模板图或形状模型资产库的可回收版本、受保护版本与回滚风险（绝不执行删除）；
/// - 全程离线规则可用，可选接入 NarrativeClient 润色解释文本，所有调用完整写入 AiInvocationAuditStore。
/// </summary>
public sealed class TemplateOcrAiService(
    TemplateAssetStore templateStore,
    ShapeModelAssetStore shapeStore,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore,
    ShapeModelAssetGc? assetGc = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string OcrSystemPrompt =
        "你是工业机器视觉 OCR 规则工程助手。请基于提供的推导字符集、位置掩码、正则表达式及样例回测结果，"
        + "用简体中文给出简明、准确的规则说明，禁止编造未提供的样例或识别参数。";

    private const string GcSystemPrompt =
        "你是工业机器视觉资产治理只读评估助手。请基于提供的资产统计、可回收空间、受保护版本数与风险等级，"
        + "用简体中文给出清理评估摘要与安全操作建议，禁止执行或建议跳过引用检查的删除操作。";

    public async Task<OcrRuleSuggestResponse> SuggestOcrRulesAsync(
        OcrRuleSuggestRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var samples = (request.Samples ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToArray();

        if (samples.Length == 0)
            throw new ApiValidationException("At least one non-empty OCR sample is required.");

        var traceId = $"ai-ocr-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var templateName = string.IsNullOrWhiteSpace(request.TemplateName) ? null : request.TemplateName.Trim();
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var charset = InferCharset(samples);
        var positionalPattern = InferPositionalPattern(samples);
        var regexPattern = positionalPattern is not null
            ? BuildRegexFromPositionalPattern(samples, positionalPattern)
            : BuildVariableLengthRegex(samples);
        var minCharConfidence = SuggestMinCharConfidence(charset, positionalPattern is not null);
        sw.Stop();

        toolCalls.Add(new AiToolCallRecord(
            "OcrRuleAnalyzer.Infer",
            $"samples={samples.Length}, template={templateName ?? "(unnamed)"}",
            "Success",
            sw.ElapsedMilliseconds,
            $"charset={charset}, positional={positionalPattern ?? "<variable>"}, regex={regexPattern}"));

        sw.Restart();
        var matchCount = 0;
        var compiledRegex = new Regex(regexPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        foreach (var sample in samples)
        {
            var regexOk = compiledRegex.IsMatch(sample);
            var positionalOk = positionalPattern is null || MatchesPositionalPattern(positionalPattern, sample);
            if (regexOk && positionalOk)
                matchCount++;
        }
        var sampleMatchRate = Math.Round((double)matchCount / samples.Length, 4);
        sw.Stop();

        toolCalls.Add(new AiToolCallRecord(
            "OcrRuleBacktest.Verify",
            $"samples={samples.Length}",
            "Success",
            sw.ElapsedMilliseconds,
            $"matched={matchCount}/{samples.Length}, rate={sampleMatchRate:P1}"));

        var localExplanation = BuildOcrExplanation(
            templateName,
            samples.Length,
            charset,
            positionalPattern,
            regexPattern,
            minCharConfidence,
            sampleMatchRate);

        var (finalExplanation, providerId, modelVersion, aiUsed) = await TryPolishWithNarrativeAsync(
            request.UseAiNarrative,
            "ocr-rule-suggest",
            OcrSystemPrompt,
            new
            {
                templateName,
                sampleCount = samples.Length,
                charset,
                positionalPattern,
                regexPattern,
                minCharConfidence,
                sampleMatchRate
            },
            "local-rules",
            "ocr-rule-suggest-v1",
            localExplanation,
            ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "ocr-rule-suggest",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: OcrSystemPrompt,
            UserPrompt: $"template={templateName ?? "*"}, samples={samples.Length}, charset={charset}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: $"推导 OCR 规则完成：charset={charset}, regex={regexPattern}, matchRate={sampleMatchRate:P0}",
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new OcrRuleSuggestResponse(
            SuggestedRegex: regexPattern,
            SuggestedPositionalPattern: positionalPattern,
            SuggestedCharset: charset,
            SuggestedMinCharConfidence: minCharConfidence,
            SampleMatchRate: sampleMatchRate,
            Explanation: finalExplanation,
            AuditTraceId: traceId);
    }

    public async Task<TemplateGcExplainResponse> ExplainAssetGcAsync(
        TemplateGcExplainRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var normalizedKind = NormalizeAssetKind(request.AssetKind);
        var retainLatest = Math.Clamp(request.RetainLatestVersions, 1, 100);
        var traceId = $"ai-gc-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var assetSnapshots = await LoadAssetSnapshotsAsync(normalizedKind, ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            normalizedKind == "Template" ? "TemplateAssetStore.ListAsync" : "ShapeModelAssetStore.ListAsync",
            $"kind={normalizedKind}, retainLatest={retainLatest}",
            "Success",
            sw.ElapsedMilliseconds,
            $"assets={assetSnapshots.Count}, versions={assetSnapshots.Sum(a => a.Versions.Count)}"));

        HashSet<(string AssetId, int Version)>? gcCandidates = null;
        if (assetGc is not null)
        {
            sw.Restart();
            var gcPlan = await assetGc.PlanAsync(ct).ConfigureAwait(false);
            sw.Stop();
            gcCandidates = gcPlan.Candidates
                .Select(c => (c.AssetId, c.Version))
                .ToHashSet(AssetVersionComparer.Instance);
            toolCalls.Add(new AiToolCallRecord(
                "ShapeModelAssetGc.PlanAsync",
                $"kind={normalizedKind}",
                "Success",
                sw.ElapsedMilliseconds,
                $"totalGcCandidates={gcCandidates.Count}"));
        }

        var protectedCount = 0;
        var reclaimableCount = 0;
        long reclaimableBytes = 0;
        var referencedProtectedCount = 0;
        var sharedShaProtectedBytes = 0L;
        var protectedShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reclaimableVersions = new List<(string AssetId, int Version, string Sha256, long SizeBytes)>();

        foreach (var asset in assetSnapshots)
        {
            var orderedVersions = asset.Versions
                .OrderByDescending(v => v.Version)
                .ToList();

            var retainedSet = new HashSet<int>();
            if (asset.LatestVersion > 0)
                retainedSet.Add(asset.LatestVersion);

            foreach (var v in orderedVersions)
            {
                if (retainedSet.Count >= retainLatest)
                    break;
                retainedSet.Add(v.Version);
            }

            foreach (var v in orderedVersions)
            {
                if (retainedSet.Contains(v.Version))
                {
                    protectedCount++;
                    if (!string.IsNullOrWhiteSpace(v.Sha256))
                        protectedShas.Add(v.Sha256);
                    continue;
                }

                // 若注入了 ShapeModelAssetGc，则同时尊重工作流/配方/发布清单的引用保护。
                if (gcCandidates is not null && !gcCandidates.Contains((asset.Id, v.Version)))
                {
                    protectedCount++;
                    referencedProtectedCount++;
                    if (!string.IsNullOrWhiteSpace(v.Sha256))
                        protectedShas.Add(v.Sha256);
                    continue;
                }

                reclaimableCount++;
                reclaimableBytes += v.SizeBytes;
                reclaimableVersions.Add((asset.Id, v.Version, v.Sha256, v.SizeBytes));
            }
        }

        foreach (var item in reclaimableVersions)
        {
            if (!string.IsNullOrWhiteSpace(item.Sha256) && protectedShas.Contains(item.Sha256))
                sharedShaProtectedBytes += item.SizeBytes;
        }

        var riskLevel = EvaluateGcRiskLevel(
            reclaimableCount,
            protectedCount,
            reclaimableBytes,
            retainLatest,
            hasReferenceScan: gcCandidates is not null);

        var recommendations = BuildGcRecommendations(
            normalizedKind,
            assetSnapshots.Count,
            reclaimableCount,
            reclaimableBytes,
            protectedCount,
            referencedProtectedCount,
            sharedShaProtectedBytes,
            retainLatest,
            hasReferenceScan: gcCandidates is not null);

        var localSummary = BuildGcSummary(
            normalizedKind,
            assetSnapshots.Count,
            protectedCount,
            reclaimableCount,
            reclaimableBytes,
            riskLevel,
            referencedProtectedCount);

        var (finalSummary, providerId, modelVersion, aiUsed) = await TryPolishWithNarrativeAsync(
            request.UseAiNarrative,
            "asset-gc-explain",
            GcSystemPrompt,
            new
            {
                assetKind = normalizedKind,
                totalAssets = assetSnapshots.Count,
                protectedCount,
                reclaimableCount,
                reclaimableBytes,
                riskLevel,
                recommendations
            },
            "local-rules",
            "asset-gc-explain-v1",
            localSummary,
            ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "asset-gc-explain",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: GcSystemPrompt,
            UserPrompt: $"assetKind={normalizedKind}, retainLatest={retainLatest}, totalAssets={assetSnapshots.Count}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: $"只读 GC 评估完成：kind={normalizedKind}, reclaimable={reclaimableCount} ({reclaimableBytes} bytes), protected={protectedCount}, risk={riskLevel}",
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new TemplateGcExplainResponse(
            TotalAssets: assetSnapshots.Count,
            ReclaimableCount: reclaimableCount,
            ReclaimableBytes: reclaimableBytes,
            ProtectedCount: protectedCount,
            RiskLevel: riskLevel,
            Summary: finalSummary,
            Recommendations: recommendations,
            AuditTraceId: traceId);
    }

    private async Task<IReadOnlyList<AssetSnapshot>> LoadAssetSnapshotsAsync(string normalizedKind, CancellationToken ct)
    {
        if (normalizedKind == "Template")
        {
            var templates = await templateStore.ListAsync(ct).ConfigureAwait(false);
            return templates.Select(t => new AssetSnapshot(
                t.Id,
                t.LatestVersion,
                t.Versions.Select(v => new AssetVersionSnapshot(v.Version, v.Sha256, v.SizeBytes)).ToArray()))
                .ToArray();
        }

        var models = await shapeStore.ListAsync(ct).ConfigureAwait(false);
        return models.Select(m => new AssetSnapshot(
            m.Id,
            m.LatestVersion,
            m.Versions.Select(v => new AssetVersionSnapshot(v.Version, v.Sha256, v.SizeBytes)).ToArray()))
            .ToArray();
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
            UserPrompt: $"请基于以下结构化结果生成简洁清晰的中文说明：\n{payload}",
            ContainsCustomerImage: false,
            MaxOutputChars: 2000), ct).ConfigureAwait(false);

        if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
            return (completion.Text.Trim(), client.Descriptor.Id, client.Descriptor.Model, true);

        return (localFallback, client.Descriptor.Id, client.Descriptor.Model, false);
    }

    private static string InferCharset(IReadOnlyList<string> samples)
    {
        var hasDigit = false;
        var hasUpper = false;
        var hasLower = false;

        foreach (var sample in samples)
        {
            foreach (var ch in sample)
            {
                if (char.IsAsciiDigit(ch)) hasDigit = true;
                else if (char.IsAsciiLetterUpper(ch)) hasUpper = true;
                else if (char.IsAsciiLetterLower(ch)) hasLower = true;
            }
        }

        if (hasDigit && !hasUpper && !hasLower)
            return "Digits";
        if (!hasDigit && hasUpper && !hasLower)
            return "UpperAlpha";
        return "Alphanumeric";
    }

    private static string? InferPositionalPattern(IReadOnlyList<string> samples)
    {
        var length = samples[0].Length;
        if (length == 0 || samples.Any(s => s.Length != length))
            return null;

        var mask = new char[length];
        for (var i = 0; i < length; i++)
        {
            var allLetters = true;
            var allDigits = true;
            var allAlphaNum = true;
            var first = samples[0][i];
            var allSame = true;

            for (var j = 0; j < samples.Count; j++)
            {
                var c = samples[j][i];
                if (!char.IsAsciiLetter(c)) allLetters = false;
                if (!char.IsAsciiDigit(c)) allDigits = false;
                if (!char.IsAsciiLetterOrDigit(c)) allAlphaNum = false;
                if (c != first) allSame = false;
            }

            mask[i] = allLetters ? 'A'
                : allDigits ? '9'
                : allAlphaNum ? 'X'
                : allSame ? first
                : '?';
        }

        return new string(mask);
    }

    private static string BuildRegexFromPositionalPattern(IReadOnlyList<string> samples, string positionalPattern)
    {
        var tokens = new List<string>(positionalPattern.Length);
        for (var i = 0; i < positionalPattern.Length; i++)
        {
            var maskChar = positionalPattern[i];
            var token = maskChar switch
            {
                'A' => ResolveLetterRegexToken(samples, i),
                '9' => @"\d",
                'X' => ResolveAlphaNumRegexToken(samples, i),
                '?' => @"\S",
                _ => Regex.Escape(maskChar.ToString())
            };
            tokens.Add(token);
        }

        var sb = new StringBuilder("^");
        var idx = 0;
        while (idx < tokens.Count)
        {
            var current = tokens[idx];
            var count = 1;
            while (idx + count < tokens.Count && tokens[idx + count] == current)
                count++;

            sb.Append(current);
            if (count > 1)
                sb.Append('{').Append(count).Append('}');
            idx += count;
        }
        sb.Append('$');
        return sb.ToString();
    }

    private static string ResolveLetterRegexToken(IReadOnlyList<string> samples, int index)
    {
        var hasUpper = false;
        var hasLower = false;
        foreach (var s in samples)
        {
            var c = s[index];
            if (char.IsAsciiLetterUpper(c)) hasUpper = true;
            else if (char.IsAsciiLetterLower(c)) hasLower = true;
        }
        if (hasUpper && !hasLower) return "[A-Z]";
        if (!hasUpper && hasLower) return "[a-z]";
        return "[A-Za-z]";
    }

    private static string ResolveAlphaNumRegexToken(IReadOnlyList<string> samples, int index)
    {
        var hasLower = samples.Any(s => char.IsAsciiLetterLower(s[index]));
        return hasLower ? "[A-Za-z0-9]" : "[A-Z0-9]";
    }

    private static string BuildVariableLengthRegex(IReadOnlyList<string> samples)
    {
        var hasDigit = false;
        var hasUpper = false;
        var hasLower = false;
        var literals = new SortedSet<char>();
        var minLen = int.MaxValue;
        var maxLen = 0;

        foreach (var sample in samples)
        {
            minLen = Math.Min(minLen, sample.Length);
            maxLen = Math.Max(maxLen, sample.Length);
            foreach (var c in sample)
            {
                if (char.IsAsciiDigit(c)) hasDigit = true;
                else if (char.IsAsciiLetterUpper(c)) hasUpper = true;
                else if (char.IsAsciiLetterLower(c)) hasLower = true;
                else literals.Add(c);
            }
        }

        var cls = new StringBuilder("[");
        if (hasUpper) cls.Append("A-Z");
        if (hasLower) cls.Append("a-z");
        if (hasDigit) cls.Append("0-9");
        foreach (var lit in literals)
        {
            if (lit is '-' or '\\' or ']' or '^')
                cls.Append('\\');
            cls.Append(lit);
        }
        cls.Append(']');

        var quantifier = minLen == maxLen ? $"{{{minLen}}}" : $"{{{minLen},{maxLen}}}";
        return $"^{cls}{quantifier}$";
    }

    private static bool MatchesPositionalPattern(string pattern, string sample)
    {
        if (pattern.Length != sample.Length) return false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var mask = pattern[i];
            var actual = sample[i];
            var ok = mask switch
            {
                'A' or 'L' => char.IsAsciiLetter(actual),
                '9' or 'D' or '#' => char.IsAsciiDigit(actual),
                'X' or '*' => char.IsAsciiLetterOrDigit(actual),
                '?' => !char.IsWhiteSpace(actual),
                _ => mask == actual
            };
            if (!ok) return false;
        }
        return true;
    }

    private static double SuggestMinCharConfidence(string charset, bool isFixedLength)
    {
        return (charset, isFixedLength) switch
        {
            ("Digits", true) => 0.70,
            (_, true) => 0.65,
            _ => 0.60
        };
    }

    private static string BuildOcrExplanation(
        string? templateName,
        int sampleCount,
        string charset,
        string? positionalPattern,
        string regexPattern,
        double minCharConfidence,
        double sampleMatchRate)
    {
        var target = templateName is null ? "当前样例集" : $"模板「{templateName}」";
        var posDesc = positionalPattern is not null
            ? $"定长位置掩码为 {positionalPattern}"
            : "样例长度不一致，未生成定长位置掩码";
        return $"{target}共分析 {sampleCount} 条样例：推导字符集为 {charset}，{posDesc}，"
            + $"精确正则为 {regexPattern}，建议最小字符置信度 {minCharConfidence:0.00}。"
            + $"全量样例回测匹配率 {sampleMatchRate:P1}。";
    }

    private static string NormalizeAssetKind(string? assetKind)
    {
        if (string.IsNullOrWhiteSpace(assetKind))
            throw new ApiValidationException("AssetKind is required; expected 'Template' or 'Model'.");

        var trimmed = assetKind.Trim();
        if (string.Equals(trimmed, "Template", StringComparison.OrdinalIgnoreCase))
            return "Template";
        if (string.Equals(trimmed, "Model", StringComparison.OrdinalIgnoreCase))
            return "Model";

        throw new ApiValidationException($"Unsupported AssetKind '{assetKind}'; expected 'Template' or 'Model'.");
    }

    private static string EvaluateGcRiskLevel(
        int reclaimableCount,
        int protectedCount,
        long reclaimableBytes,
        int retainLatest,
        bool hasReferenceScan)
    {
        if (reclaimableCount == 0)
            return "Low";

        if (!hasReferenceScan && retainLatest <= 1 && (reclaimableCount >= 5 || reclaimableBytes >= 10L * 1024 * 1024))
            return "High";

        if (reclaimableCount > protectedCount || reclaimableBytes >= 50L * 1024 * 1024)
            return "High";

        if (!hasReferenceScan || retainLatest <= 1)
            return "Medium";

        return "Low";
    }

    private static IReadOnlyList<string> BuildGcRecommendations(
        string assetKind,
        int totalAssets,
        int reclaimableCount,
        long reclaimableBytes,
        int protectedCount,
        int referencedProtectedCount,
        long sharedShaProtectedBytes,
        int retainLatest,
        bool hasReferenceScan)
    {
        var recs = new List<string>();
        if (totalAssets == 0)
        {
            recs.Add($"当前 {assetKind} 资产库为空，无需清理。");
            return recs;
        }

        if (reclaimableCount == 0)
        {
            recs.Add($"当前保留最近 {retainLatest} 个版本，无可回收的历史版本（受保护 {protectedCount} 个）。");
            return recs;
        }

        recs.Add($"本次为只读预览，未删除任何资产；预计可清理 {reclaimableCount} 个历史版本（约 {reclaimableBytes} 字节）。");
        if (!hasReferenceScan)
            recs.Add("当前未绑定工作流/发布清单引用扫描，执行正式回收前请先通过 /api/model-assets/gc/preview 核对引用关系。");
        else if (referencedProtectedCount > 0)
            recs.Add($"已有 {referencedProtectedCount} 个非最新版本因被工作流、配方或发布清单引用而自动受保护。");

        if (sharedShaProtectedBytes > 0)
            recs.Add($"其中约 {sharedShaProtectedBytes} 字节的逻辑版本与受保护版本共用内容寻址 Blob，删除版本行后底层字节仍会保留。");

        if (retainLatest == 1)
            recs.Add("建议在生产环境将 RetainLatestVersions 设为 >= 2，以便异常时快速回滚至上一稳定版本。");

        return recs;
    }

    private static string BuildGcSummary(
        string assetKind,
        int totalAssets,
        int protectedCount,
        int reclaimableCount,
        long reclaimableBytes,
        string riskLevel,
        int referencedProtectedCount)
    {
        var refNote = referencedProtectedCount > 0 ? $"（含引用保护 {referencedProtectedCount} 个）" : string.Empty;
        return $"{assetKind} 资产库共 {totalAssets} 项资产，只读评估完成：受保护版本 {protectedCount} 个{refNote}，"
            + $"可回收历史版本 {reclaimableCount} 个（{reclaimableBytes} 字节），回滚风险等级：{riskLevel}。";
    }

    private sealed record AssetVersionSnapshot(int Version, string Sha256, long SizeBytes);

    private sealed record AssetSnapshot(string Id, int LatestVersion, IReadOnlyList<AssetVersionSnapshot> Versions);

    private sealed class AssetVersionComparer : IEqualityComparer<(string AssetId, int Version)>
    {
        public static readonly AssetVersionComparer Instance = new();

        public bool Equals((string AssetId, int Version) x, (string AssetId, int Version) y)
            => x.Version == y.Version && string.Equals(x.AssetId, y.AssetId, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string AssetId, int Version) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.AssetId), obj.Version);
    }
}
