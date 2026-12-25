using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Scripting;

namespace VisionStudio.Api.AI;

/// <summary>
/// 脚本引擎 AI 助手服务：
/// - GenerateAsync：根据自然语言需求与上游端口列表生成符合 VisionStudio 规范的 C# 脚本骨架并校验；
/// - FixAsync：结合 ScriptEditorService.Validate 诊断信息修复常见编译/端口访问错误并输出 Diff 说明；
/// - ReviewAsync：只读静态安全审查（死循环、阻塞节拍、危险系统调用、空值检查等），输出风险等级供审批参考；
/// - 所有调用均写入 AiInvocationAuditStore，LLM 离线或输出不合法时自动回退至确定性规则引擎。
/// </summary>
public sealed class ScriptAiAssistantService(
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string GenerateSystemPrompt =
        "你是工业机器视觉 VisionStudio C# 脚本专家。"
        + "脚本运行在受控沙箱中，可用全局对象：Input（Has/Value/Number/Integer/Boolean/Text/Numbers/Points）、"
        + "Output（Result/Number/Text/Boolean/Json/Image）、Image（Mat?）、CreateMat、Track、Log、Fail。"
        + "禁止使用 #r/#load/#line、System.IO、Process、Reflection、Thread.Sleep 或死循环。"
        + "所有 Mat 必须使用 using 或 CreateMat 托管释放。仅返回合法的 C# 脚本源码。";

    private const string FixSystemPrompt =
        "你是工业机器视觉 VisionStudio C# 脚本修复专家。"
        + "请根据编译与静态诊断信息对输入脚本做最小化修复，确保通过 ScriptEditorService.Validate 校验，"
        + "正确使用 Input/Output/Image/using Mat，仅返回修复后的 C# 脚本源码。";

    public async Task<ScriptAiGenerateResponse> GenerateAsync(
        ScriptAiGenerateRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Requirement))
            throw new ApiValidationException("脚本需求描述 requirement 不能为空。");

        var traceId = NewTraceId();
        var now = DateTimeOffset.UtcNow;
        var actor = user?.Identity?.Name;
        var role = user?.FindFirstValue(ClaimTypes.Role);
        var toolCalls = new List<AiToolCallRecord>();

        var ports = NormalizePorts(request.Ports);
        var providerId = "local-script-rules";
        var modelVersion = "script-assistant-v1";
        var aiUsed = false;
        string? candidateSource = null;
        string explanation;

        var client = request.UseAiModel ? providers.NarrativeClient : null;
        if (client is not null)
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (health.Online)
            {
                var swLlm = Stopwatch.StartNew();
                var userPrompt = JsonSerializer.Serialize(new
                {
                    requirement = request.Requirement.Trim(),
                    ports,
                    includeImageInput = request.IncludeImageInput
                }, JsonOptions);
                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "script-generate",
                    SystemPrompt: GenerateSystemPrompt,
                    UserPrompt: userPrompt,
                    ContainsCustomerImage: false,
                    MaxOutputChars: 4000), ct).ConfigureAwait(false);
                swLlm.Stop();
                providerId = client.Descriptor.Id;
                modelVersion = client.Descriptor.Model;

                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                {
                    var extracted = ExtractCSharpCode(completion.Text);
                    var llmValidation = ScriptEditorService.Validate(extracted, ct);
                    toolCalls.Add(new AiToolCallRecord(
                        "AiModelClient.CompleteAsync",
                        $"model={modelVersion}, ports={ports.Count}",
                        llmValidation.Valid ? "Success" : "FallbackLocal",
                        swLlm.ElapsedMilliseconds,
                        llmValidation.Valid
                            ? "LLM 生成脚本通过 ScriptEditorService.Validate 校验"
                            : $"LLM 生成脚本未通过校验（{llmValidation.Diagnostics.Count} 条诊断），回退本地模板引擎"));
                    if (llmValidation.Valid)
                    {
                        candidateSource = extracted;
                        aiUsed = true;
                    }
                }
            }
        }

        if (candidateSource is null)
        {
            var swLocal = Stopwatch.StartNew();
            (candidateSource, explanation) = BuildDeterministicSkeleton(request.Requirement, ports, request.IncludeImageInput);
            swLocal.Stop();
            providerId = "local-script-rules";
            modelVersion = "script-assistant-v1";
            toolCalls.Add(new AiToolCallRecord(
                "ScriptTemplateGenerator.Build",
                $"ports={ports.Count}, image={request.IncludeImageInput}",
                "Success",
                swLocal.ElapsedMilliseconds,
                explanation));
        }
        else
        {
            explanation = $"已由模型 {modelVersion} 根据需求与 {ports.Count} 个上游端口生成脚本，并通过静态编译校验。";
        }

        var swVal = Stopwatch.StartNew();
        var validation = ScriptEditorService.Validate(candidateSource, ct);
        swVal.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "ScriptEditorService.Validate",
            $"length={candidateSource.Length}",
            validation.Valid ? "Passed" : "Failed",
            swVal.ElapsedMilliseconds,
            $"valid={validation.Valid}, diagnostics={validation.Diagnostics.Count}"));

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "script-generate",
            PlanId: null,
            SuggestionId: null,
            Actor: actor,
            Role: role,
            SystemPrompt: GenerateSystemPrompt,
            UserPrompt: request.Requirement,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: validation.Valid ? "Generated" : "ValidationFailed",
            FinalResultSummary: explanation,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new ScriptAiGenerateResponse(
            Source: candidateSource,
            Validation: validation,
            Explanation: explanation,
            PortsUsed: ports,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId);
    }

    public async Task<ScriptAiFixResponse> FixAsync(
        ScriptAiFixRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Source is null)
            throw new ApiValidationException("脚本源码 source 不能为空。");

        var traceId = NewTraceId();
        var now = DateTimeOffset.UtcNow;
        var actor = user?.Identity?.Name;
        var role = user?.FindFirstValue(ClaimTypes.Role);
        var toolCalls = new List<AiToolCallRecord>();

        var original = request.Source;
        var ports = NormalizePorts(request.Ports);
        var beforeValidation = ScriptEditorService.Validate(original, ct);
        toolCalls.Add(new AiToolCallRecord(
            "ScriptEditorService.Validate.Before",
            $"length={original.Length}",
            beforeValidation.Valid ? "Passed" : "DiagnosticsFound",
            0,
            $"diagnostics={beforeValidation.Diagnostics.Count}"));

        var providerId = "local-script-rules";
        var modelVersion = "script-fixer-v1";
        var aiUsed = false;
        string? candidate = null;
        var changes = new List<string>();

        var client = request.UseAiModel ? providers.NarrativeClient : null;
        if (client is not null && beforeValidation.Diagnostics.Count > 0)
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (health.Online)
            {
                var swLlm = Stopwatch.StartNew();
                var userPrompt = JsonSerializer.Serialize(new
                {
                    source = original,
                    ports,
                    diagnostics = beforeValidation.Diagnostics,
                    instruction = request.Instruction
                }, JsonOptions);
                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "script-fix",
                    SystemPrompt: FixSystemPrompt,
                    UserPrompt: userPrompt,
                    ContainsCustomerImage: false,
                    MaxOutputChars: 4000), ct).ConfigureAwait(false);
                swLlm.Stop();
                providerId = client.Descriptor.Id;
                modelVersion = client.Descriptor.Model;

                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                {
                    var extracted = ExtractCSharpCode(completion.Text);
                    var llmVal = ScriptEditorService.Validate(extracted, ct);
                    var beforeErrors = CountErrors(beforeValidation);
                    var afterErrors = CountErrors(llmVal);
                    var improved = llmVal.Valid || afterErrors < beforeErrors;
                    toolCalls.Add(new AiToolCallRecord(
                        "AiModelClient.CompleteAsync",
                        $"model={modelVersion}, errors={beforeErrors}->{afterErrors}",
                        improved ? "Success" : "FallbackLocal",
                        swLlm.ElapsedMilliseconds,
                        improved ? "LLM 修复减少或清除了编译错误" : "LLM 修复未改善诊断，回退本地确定性修复"));
                    if (improved)
                    {
                        candidate = extracted;
                        aiUsed = true;
                        changes.Add($"由模型 {modelVersion} 生成修复候选（错误数 {beforeErrors} → {afterErrors}）");
                    }
                }
            }
        }

        if (candidate is null)
        {
            var swLocal = Stopwatch.StartNew();
            candidate = ApplyDeterministicFixes(original, beforeValidation, ports, changes);
            swLocal.Stop();
            providerId = "local-script-rules";
            modelVersion = "script-fixer-v1";
            toolCalls.Add(new AiToolCallRecord(
                "ScriptDeterministicFixer.Apply",
                $"changes={changes.Count}",
                "Success",
                swLocal.ElapsedMilliseconds,
                changes.Count > 0 ? string.Join("; ", changes) : "未命中可自动修复项"));
        }

        var afterValidation = ScriptEditorService.Validate(candidate, ct);
        toolCalls.Add(new AiToolCallRecord(
            "ScriptEditorService.Validate.After",
            $"length={candidate.Length}",
            afterValidation.Valid ? "Passed" : "DiagnosticsRemaining",
            0,
            $"valid={afterValidation.Valid}, diagnostics={afterValidation.Diagnostics.Count}"));

        var diffSummary = BuildDiffSummary(original, candidate, changes);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "script-fix",
            PlanId: null,
            SuggestionId: null,
            Actor: actor,
            Role: role,
            SystemPrompt: FixSystemPrompt,
            UserPrompt: request.Instruction ?? "auto-fix script diagnostics",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: afterValidation.Valid ? "Fixed" : "PartialFix",
            FinalResultSummary: diffSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new ScriptAiFixResponse(
            FixedSource: candidate,
            BeforeValidation: beforeValidation,
            AfterValidation: afterValidation,
            Changes: changes,
            DiffSummary: diffSummary,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId);
    }

    public async Task<ScriptAiReviewResponse> ReviewAsync(
        ScriptAiReviewRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Source is null)
            throw new ApiValidationException("待审查脚本源码 source 不能为空。");

        var traceId = NewTraceId();
        var now = DateTimeOffset.UtcNow;
        var actor = user?.Identity?.Name;
        var role = user?.FindFirstValue(ClaimTypes.Role);
        var toolCalls = new List<AiToolCallRecord>();

        var source = request.Source;
        var sourceSha256 = ComputeSha256(source);
        var validation = ScriptEditorService.Validate(source, ct);
        toolCalls.Add(new AiToolCallRecord(
            "ScriptEditorService.Validate",
            $"sha256={sourceSha256[..12]}",
            validation.Valid ? "Passed" : "Failed",
            0,
            $"diagnostics={validation.Diagnostics.Count}"));

        var swReview = Stopwatch.StartNew();
        var findings = AnalyzeSecurityAndSafety(source, validation);
        swReview.Stop();

        var riskLevel = DetermineRiskLevel(findings);
        var recommendApproval = riskLevel != "High" && validation.Valid;
        var summary = findings.Count == 0
            ? "静态安全审查通过：未发现死循环、阻塞节拍、危险系统调用或明显的空值访问风险。"
            : $"静态安全审查共检出 {findings.Count} 条风险项（最高等级：{riskLevel}），"
              + (recommendApproval ? "修复或确认后可提交审批。" : "存在高危风险或编译错误，不建议直接批准执行。");

        toolCalls.Add(new AiToolCallRecord(
            "ScriptStaticSecurityReviewer.Analyze",
            $"findings={findings.Count}, risk={riskLevel}",
            riskLevel,
            swReview.ElapsedMilliseconds,
            summary));

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "script-security-review",
            PlanId: null,
            SuggestionId: null,
            Actor: actor,
            Role: role,
            SystemPrompt: "read-only-static-security-review",
            UserPrompt: $"sha256={sourceSha256}, length={source.Length}",
            ProviderId: "local-security-rules",
            ModelVersion: "script-security-v1",
            IsLocalProvider: true,
            ToolCalls: toolCalls,
            FinalStatus: $"Reviewed:{riskLevel}",
            FinalResultSummary: summary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new ScriptAiReviewResponse(
            SourceSha256: sourceSha256,
            RiskLevel: riskLevel,
            RecommendApproval: recommendApproval,
            Summary: summary,
            Findings: findings,
            Validation: validation,
            AuditTraceId: traceId);
    }

    private static (string Source, string Explanation) BuildDeterministicSkeleton(
        string requirement,
        IReadOnlyList<string> ports,
        bool includeImageInput)
    {
        var sb = new StringBuilder();
        var lower = requirement.ToLowerInvariant();
        var usesImage = includeImageInput
            || lower.Contains("图像") || lower.Contains("图片") || lower.Contains("灰度")
            || lower.Contains("阈值") || lower.Contains("二值") || lower.Contains("边缘")
            || lower.Contains("image") || lower.Contains("mat") || lower.Contains("blur") || lower.Contains("threshold");

        sb.AppendLine("// Auto-generated VisionStudio C# script skeleton");
        sb.AppendLine($"// Requirement: {requirement.Replace('\r', ' ').Replace('\n', ' ').Trim()}");
        sb.AppendLine();

        var numericVars = new List<string>();
        foreach (var port in ports)
        {
            var safeVar = SanitizeIdentifier(port);
            if (IsTextPort(port))
            {
                sb.AppendLine($"var {safeVar} = Input.Has(\"{port}\") ? Input.Text(\"{port}\") : string.Empty;");
            }
            else if (IsBoolPort(port))
            {
                sb.AppendLine($"var {safeVar} = Input.Has(\"{port}\") && Input.Boolean(\"{port}\");");
            }
            else
            {
                sb.AppendLine($"var {safeVar} = Input.Has(\"{port}\") ? Input.Number(\"{port}\") : 0.0;");
                numericVars.Add(safeVar);
            }
        }

        if (usesImage)
        {
            sb.AppendLine();
            sb.AppendLine("if (Image is null || Image.Empty())");
            sb.AppendLine("{");
            sb.AppendLine("    Fail(\"E_IMAGE\", \"Input image is missing or empty.\");");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("using (var gray = new Mat())");
            sb.AppendLine("{");
            sb.AppendLine("    if (Image.Channels() > 1)");
            sb.AppendLine("        Cv2.CvtColor(Image, gray, ColorConversionCodes.BGR2GRAY);");
            sb.AppendLine("    else");
            sb.AppendLine("        Image.CopyTo(gray);");
            sb.AppendLine();
            sb.AppendLine("    var meanScalar = Cv2.Mean(gray);");
            sb.AppendLine("    Output.Number = Math.Round(meanScalar.Val0, 4);");
            sb.AppendLine("    Output.Boolean = meanScalar.Val0 > 0;");
            sb.AppendLine("    Output.Image = gray;");
            sb.AppendLine("    Output.Result = Output.Number;");
            sb.AppendLine("    Log($\"Processed image {gray.Cols}x{gray.Rows}, mean={Output.Number}\");");
            sb.AppendLine("}");
        }
        else if (numericVars.Count > 0)
        {
            sb.AppendLine();
            var expr = string.Join(" + ", numericVars);
            sb.AppendLine($"var computed = {expr};");
            sb.AppendLine("Output.Number = computed;");
            sb.AppendLine("Output.Boolean = computed > 0;");
            sb.AppendLine("Output.Result = computed;");
            sb.AppendLine("Log($\"Computed result={computed}\");");
        }
        else if (ports.Count > 0)
        {
            var firstVar = SanitizeIdentifier(ports[0]);
            sb.AppendLine();
            sb.AppendLine($"Output.Result = {firstVar};");
            sb.AppendLine("Output.Boolean = true;");
            sb.AppendLine("Log(\"Script executed with upstream ports.\");");
        }
        else
        {
            sb.AppendLine("var inputVal = Input.Has(\"value\") ? Input.Number(\"value\") : 0.0;");
            sb.AppendLine("Output.Number = inputVal;");
            sb.AppendLine("Output.Boolean = inputVal >= 0;");
            sb.AppendLine("Output.Result = inputVal;");
            sb.AppendLine("Log($\"Script executed: value={inputVal}\");");
        }

        var desc = $"已基于本地模板引擎生成符合 VisionStudio 规范的 C# 脚本骨架"
                 + (ports.Count > 0 ? $"（已绑定端口：{string.Join(", ", ports)}）" : string.Empty)
                 + (usesImage ? "，包含图像空值保护与 Mat 托管释放。" : "，包含端口安全读取与 Output 赋值。");
        return (sb.ToString(), desc);
    }

    private static string ApplyDeterministicFixes(
        string original,
        ScriptValidationResult validation,
        IReadOnlyList<string> ports,
        List<string> changes)
    {
        var updated = original;

        // 1. 移除被禁止的 #r / #load / #line 指令 (SC002)
        if (Regex.IsMatch(updated, @"^\s*#(r|load|line)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline))
        {
            updated = Regex.Replace(updated, @"^\s*#(r|load|line)\b[^\r\n]*(\r?\n)?", string.Empty,
                RegexOptions.IgnoreCase | RegexOptions.Multiline);
            changes.Add("移除被禁止的 #r/#load/#line 预处理指令 (SC002)");
        }

        // 2. 修复常见端口与全局对象误写（Inputs -> Input, Outputs -> Output, Input.Get -> Input.Value, Console.WriteLine -> Log）
        if (Regex.IsMatch(updated, @"\bInputs\."))
        {
            updated = Regex.Replace(updated, @"\bInputs\.", "Input.");
            changes.Add("将误写的全局对象 Inputs 修正为 Input");
        }
        if (Regex.IsMatch(updated, @"\bOutputs\."))
        {
            updated = Regex.Replace(updated, @"\bOutputs\.", "Output.");
            changes.Add("将误写的全局对象 Outputs 修正为 Output");
        }
        if (Regex.IsMatch(updated, @"\bInput\.Get\s*\("))
        {
            updated = Regex.Replace(updated, @"\bInput\.Get\s*\(", "Input.Value(");
            changes.Add("将不存在的 Input.Get(...) 修正为 Input.Value(...)");
        }
        if (Regex.IsMatch(updated, @"\bConsole\.Write(?:Line)?\s*\("))
        {
            updated = Regex.Replace(
                updated,
                @"\bConsole\.Write(?:Line)?\s*\(([^;\r\n]+)\)",
                match =>
                {
                    var arg = match.Groups[1].Value.Trim();
                    return arg.StartsWith('"') || arg.StartsWith("$\"", StringComparison.Ordinal)
                        ? $"Log({arg})"
                        : $"Log($\"{{{arg}}}\")";
                });
            changes.Add("将 Console.Write/WriteLine 替换为脚本内置 Log(...)");
        }

        // 3. 修复端口名称大小写不匹配（仅当传入了 Ports 列表时）
        if (ports.Count > 0)
        {
            updated = Regex.Replace(
                updated,
                @"(Input\.(?:Has|Value|Number|Integer|Boolean|Text|Numbers|Points)\s*\(\s*"")([^""]+)(""\s*\))",
                match =>
                {
                    var name = match.Groups[2].Value;
                    var exact = ports.FirstOrDefault(p => string.Equals(p, name, StringComparison.Ordinal));
                    if (exact is not null) return match.Value;
                    var ci = ports.FirstOrDefault(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
                    if (ci is null) return match.Value;
                    changes.Add($"修正端口名大小写：\"{name}\" → \"{ci}\"");
                    return $"{match.Groups[1].Value}{ci}{match.Groups[3].Value}";
                });
        }

        // 4. 修复未释放的 Mat (SC005)：通过 Track(new Mat(...)) 托管释放，兼容脚本顶层语法
        var matFixed = Regex.Replace(
            updated,
            @"^([ \t]*)(?!using\s+)(?:var|Mat|OpenCvSharp\.Mat)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*new\s+(?:OpenCvSharp\.)?Mat\s*\(([^;\r\n]*)\)",
            "$1var $2 = Track(new Mat($3))",
            RegexOptions.Multiline);
        if (!string.Equals(matFixed, updated, StringComparison.Ordinal))
        {
            updated = matFixed;
            changes.Add("为未托管释放的 Mat 变量补充 Track(...) 托管声明以防止非托管内存泄漏 (SC005)");
        }

        // 5. 修复缺少分号 (CS1002)：基于前序修改后的源码重新校验以获取准确行号
        var currentValidation = ScriptEditorService.Validate(updated);
        var semicolonLines = currentValidation.Diagnostics
            .Where(d => string.Equals(d.Code, "CS1002", StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Line)
            .Distinct()
            .ToHashSet();
        if (semicolonLines.Count > 0)
        {
            var lines = updated.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            foreach (var lineNo in semicolonLines)
            {
                var idx = lineNo - 1;
                if (idx >= 0 && idx < lines.Length)
                {
                    var trimmed = lines[idx].TrimEnd();
                    if (trimmed.Length > 0 && !trimmed.EndsWith(';') && !trimmed.EndsWith('{') && !trimmed.EndsWith('}'))
                    {
                        lines[idx] = trimmed + ";";
                        changes.Add($"在第 {lineNo} 行末尾补全缺失的分号 (CS1002)");
                    }
                }
            }
            updated = string.Join("\n", lines);
        }

        // 6. 若未设置 Output 且未 return/Fail (SC003) 或空脚本 (SC000)
        if (string.IsNullOrWhiteSpace(updated))
        {
            updated = "Output.Boolean = true;\nOutput.Result = true;\n";
            changes.Add("空脚本补充默认 Output 输出 (SC000/SC003)");
        }
        else if (!updated.Contains("Output.", StringComparison.Ordinal)
                 && !Regex.IsMatch(updated, @"\breturn\b")
                 && !updated.Contains("Fail(", StringComparison.Ordinal))
        {
            if (!updated.EndsWith('\n')) updated += "\n";
            updated += "Output.Boolean = true;\nOutput.Result = true;\n";
            changes.Add("补充 Output.Boolean / Output.Result 赋值以满足脚本输出契约 (SC003)");
        }

        return updated;
    }

    private static List<ScriptAiReviewFinding> AnalyzeSecurityAndSafety(string source, ScriptValidationResult validation)
    {
        var findings = new List<ScriptAiReviewFinding>();

        // 1. 纳入编译器/禁用 API 诊断
        foreach (var diag in validation.Diagnostics)
        {
            if (string.Equals(diag.Code, "SC004", StringComparison.OrdinalIgnoreCase)
                || string.Equals(diag.Code, "SC002", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new ScriptAiReviewFinding(
                    RuleId: diag.Code,
                    Severity: "High",
                    Category: "ForbiddenApi",
                    Line: diag.Line,
                    Message: diag.Message,
                    Recommendation: "移除被禁止的指令或受限命名空间/API 调用。"));
            }
            else if (string.Equals(diag.Code, "SC005", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new ScriptAiReviewFinding(
                    RuleId: "SEC-MAT-DISPOSE",
                    Severity: "Medium",
                    Category: "ResourceLeak",
                    Line: diag.Line,
                    Message: diag.Message,
                    Recommendation: "使用 using var 或 CreateMat(...) 确保 Mat 非托管内存及时释放。"));
            }
        }

        var parseOptions = CSharpParseOptions.Default
            .WithKind(SourceCodeKind.Script)
            .WithLanguageVersion(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var root = tree.GetRoot();

        // 2. 死循环检测：while (true) / for (;;) / do ... while (true)
        foreach (var whileStmt in root.DescendantNodes().OfType<WhileStatementSyntax>())
        {
            if (whileStmt.Condition is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.TrueLiteralExpression))
            {
                var line = whileStmt.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                findings.Add(new ScriptAiReviewFinding(
                    RuleId: "SEC-INFINITE-LOOP",
                    Severity: "High",
                    Category: "InfiniteLoop",
                    Line: line,
                    Message: "检测到 while (true) 无界循环，可能导致脚本超时或产线节拍阻塞。",
                    Recommendation: "改为有明确上限的 for 循环或补充基于集合/计数器的退出条件。"));
            }
        }
        foreach (var forStmt in root.DescendantNodes().OfType<ForStatementSyntax>())
        {
            if (forStmt.Condition is null
                || (forStmt.Condition is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.TrueLiteralExpression)))
            {
                var line = forStmt.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                findings.Add(new ScriptAiReviewFinding(
                    RuleId: "SEC-INFINITE-LOOP",
                    Severity: "High",
                    Category: "InfiniteLoop",
                    Line: line,
                    Message: "检测到无条件 for (;;) 死循环风险。",
                    Recommendation: "为循环添加明确的终止条件与最大迭代次数上限。"));
            }
        }
        foreach (var doStmt in root.DescendantNodes().OfType<DoStatementSyntax>())
        {
            if (doStmt.Condition is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.TrueLiteralExpression))
            {
                var line = doStmt.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                findings.Add(new ScriptAiReviewFinding(
                    RuleId: "SEC-INFINITE-LOOP",
                    Severity: "High",
                    Category: "InfiniteLoop",
                    Line: line,
                    Message: "检测到 do { ... } while (true) 无界循环风险。",
                    Recommendation: "补充明确退出条件，避免触发脚本超时中断。"));
            }
        }

        // 3. 阻塞节拍检测：Thread.Sleep / Task.Delay(...).Wait() / SpinWait
        CheckPattern(source, @"\b(?:System\.Threading\.)?Thread\.Sleep\s*\(", "SEC-BLOCKING-SLEEP", "High",
            "BlockingCycleTime",
            "检测到 Thread.Sleep(...) 阻塞调用，会直接拖慢视觉检测节拍并可能触发脚本超时。",
            "移除阻塞等待；如需延时控制请交由工作流调度或 PLC 握手状态机处理。",
            findings);

        CheckPattern(source, @"\bTask\.Delay\s*\([^)]*\)\s*\.\s*(?:Wait|GetAwaiter\s*\(\s*\)\s*\.GetResult)", "SEC-BLOCKING-WAIT", "High",
            "BlockingCycleTime",
            "检测到 Task.Delay(...).Wait()/GetResult() 同步阻塞调用。",
            "避免在视觉脚本中同步等待异步任务。",
            findings);

        // 4. 危险 API 调用（System.IO / Process / Reflection / Environment.Exit / 网络调用）
        CheckPattern(source, @"\b(?:System\.IO|File|Directory|FileInfo|DirectoryInfo|StreamReader|StreamWriter|FileStream)\s*\.", "SEC-DANGEROUS-IO", "High",
            "DangerousApi",
            "检测到文件/IO 系统调用，可能越权读写宿主机文件系统。",
            "脚本应仅通过 Input/Output/Image 端口与工作流交换数据，禁止直接操作磁盘文件。",
            findings);

        CheckPattern(source, @"\b(?:System\.Diagnostics\.)?Process\s*\.", "SEC-DANGEROUS-PROCESS", "High",
            "DangerousApi",
            "检测到 Process 进程启动或系统命令调用风险。",
            "严禁在脚本中创建外部子进程。",
            findings);

        CheckPattern(source, @"\b(?:System\.Reflection|Assembly\.Load|Type\.GetType|Activator\.CreateInstance|GetMethod|GetField)\b", "SEC-DANGEROUS-REFLECTION", "High",
            "DangerousApi",
            "检测到反射（Reflection）动态加载或成员探测调用，可能绕过沙箱边界。",
            "移除反射调用，改用 VisionStudio 显式暴露的脚本 API。",
            findings);

        CheckPattern(source, @"\b(?:Environment\.Exit|HttpClient|WebClient|TcpClient|UdpClient|Socket)\b", "SEC-DANGEROUS-HOST", "High",
            "DangerousApi",
            "检测到宿主机进程控制或网络通信调用。",
            "禁止在脚本中进行网络请求或终止宿主进程。",
            findings);

        // 5. 空值检查缺失检测：直接访问 Image.xxx / Cv2.xxx(Image, ...) 但未判断 Image is null / Image != null / Image?.
        var accessesImage = Regex.IsMatch(source, @"\bImage\s*\.") || Regex.IsMatch(source, @"\bCv2\.\w+\s*\([^)]*\bImage\b");
        var checksImageNull = Regex.IsMatch(source, @"\bImage\s*(?:is\s+(?:not\s+)?null|[!=]=\s*null|\?\.)");
        if (accessesImage && !checksImageNull)
        {
            var line = FindFirstLine(source, @"\bImage\b");
            findings.Add(new ScriptAiReviewFinding(
                RuleId: "SEC-NULL-IMAGE",
                Severity: "Medium",
                Category: "NullCheckMissing",
                Line: line,
                Message: "脚本直接使用了全局 Image 对象，但未检查 Image is null 或 Image.Empty()。",
                Recommendation: "在访问 Image 前补充 `if (Image is null || Image.Empty()) Fail(\"E_IMAGE\", \"...\");`。"));
        }

        // 直接调用 Input.Number/Text/Boolean/Integer/Numbers/Points("port") 而未使用 Input.Has("port")
        var typedInputMatches = Regex.Matches(source, @"\bInput\.(?:Number|Integer|Boolean|Text|Numbers|Points)\s*\(\s*""([^""]+)""\s*\)");
        foreach (Match m in typedInputMatches)
        {
            var port = m.Groups[1].Value;
            var hasCheck = Regex.IsMatch(source, $@"\bInput\.Has\s*\(\s*""{Regex.Escape(port)}""\s*\)");
            if (!hasCheck)
            {
                var line = GetLineNumber(source, m.Index);
                findings.Add(new ScriptAiReviewFinding(
                    RuleId: "SEC-NULL-PORT",
                    Severity: "Medium",
                    Category: "NullCheckMissing",
                    Line: line,
                    Message: $"直接读取输入端口 \"{port}\" 但未使用 Input.Has(\"{port}\") 校验连接状态，未连接时将抛出 E_INPUT。",
                    Recommendation: $"读取前先检查 `Input.Has(\"{port}\")` 并提供默认值或明确失败提示。"));
            }
        }

        return findings
            .GroupBy(f => (f.RuleId, f.Line, f.Message))
            .Select(g => g.First())
            .OrderByDescending(f => SeverityRank(f.Severity))
            .ThenBy(f => f.Line)
            .ToList();
    }

    private static void CheckPattern(
        string source,
        string pattern,
        string ruleId,
        string severity,
        string category,
        string message,
        string recommendation,
        List<ScriptAiReviewFinding> findings)
    {
        foreach (Match match in Regex.Matches(source, pattern))
        {
            findings.Add(new ScriptAiReviewFinding(
                RuleId: ruleId,
                Severity: severity,
                Category: category,
                Line: GetLineNumber(source, match.Index),
                Message: message,
                Recommendation: recommendation));
        }
    }

    private static string DetermineRiskLevel(IReadOnlyList<ScriptAiReviewFinding> findings)
    {
        if (findings.Any(f => string.Equals(f.Severity, "High", StringComparison.OrdinalIgnoreCase)))
            return "High";
        if (findings.Any(f => string.Equals(f.Severity, "Medium", StringComparison.OrdinalIgnoreCase)))
            return "Medium";
        return "Low";
    }

    private static int SeverityRank(string severity) => severity.ToUpperInvariant() switch
    {
        "HIGH" => 3,
        "MEDIUM" => 2,
        _ => 1
    };

    private static int FindFirstLine(string source, string pattern)
    {
        var match = Regex.Match(source, pattern);
        return match.Success ? GetLineNumber(source, match.Index) : 1;
    }

    private static int GetLineNumber(string source, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < source.Length; i++)
        {
            if (source[i] == '\n') line++;
        }
        return line;
    }

    private static IReadOnlyList<string> NormalizePorts(IReadOnlyList<string>? ports) =>
        ports is null
            ? []
            : ports.Where(p => !string.IsNullOrWhiteSpace(p))
                   .Select(p => p.Trim())
                   .Distinct(StringComparer.Ordinal)
                   .ToArray();

    private static string SanitizeIdentifier(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        var id = new string(chars);
        if (string.IsNullOrEmpty(id) || char.IsDigit(id[0]))
            id = "port_" + id;
        return id switch
        {
            "in" or "out" or "ref" or "class" or "var" or "string" or "int" or "double" or "bool" => "port_" + id,
            _ => id
        };
    }

    private static bool IsTextPort(string port) =>
        port.Contains("text", StringComparison.OrdinalIgnoreCase)
        || port.Contains("name", StringComparison.OrdinalIgnoreCase)
        || port.Contains("code", StringComparison.OrdinalIgnoreCase)
        || port.Contains("label", StringComparison.OrdinalIgnoreCase);

    private static bool IsBoolPort(string port) =>
        port.StartsWith("is", StringComparison.OrdinalIgnoreCase)
        || port.StartsWith("has", StringComparison.OrdinalIgnoreCase)
        || port.Contains("ok", StringComparison.OrdinalIgnoreCase)
        || port.Contains("pass", StringComparison.OrdinalIgnoreCase)
        || port.Contains("enable", StringComparison.OrdinalIgnoreCase);

    private static string ExtractCSharpCode(string text)
    {
        var fenceMatch = Regex.Match(text, @"```(?:csharp|cs|c#)?\s*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase);
        return fenceMatch.Success ? fenceMatch.Groups[1].Value.Trim() : text.Trim();
    }

    private static int CountErrors(ScriptValidationResult result) =>
        result.Diagnostics.Count(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase));

    private static string BuildDiffSummary(string original, string candidate, IReadOnlyList<string> changes)
    {
        if (string.Equals(original, candidate, StringComparison.Ordinal))
            return "源码无需修改，未产生变更。";
        var origLines = original.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Length;
        var nextLines = candidate.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Length;
        var header = $"行数 {origLines} → {nextLines}，共 {changes.Count} 项修复：";
        return changes.Count > 0 ? header + string.Join("；", changes) : header + "已更新候选源码。";
    }

    private static string ComputeSha256(string source)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string NewTraceId() => $"ai-script-{Guid.NewGuid():N}"[..24];
}

public sealed record ScriptAiGenerateRequest(
    string Requirement,
    IReadOnlyList<string>? Ports = null,
    bool IncludeImageInput = false,
    bool UseAiModel = true);

public sealed record ScriptAiGenerateResponse(
    string Source,
    ScriptValidationResult Validation,
    string Explanation,
    IReadOnlyList<string> PortsUsed,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId);

public sealed record ScriptAiFixRequest(
    string Source,
    IReadOnlyList<string>? Ports = null,
    string? Instruction = null,
    bool UseAiModel = true);

public sealed record ScriptAiFixResponse(
    string FixedSource,
    ScriptValidationResult BeforeValidation,
    ScriptValidationResult AfterValidation,
    IReadOnlyList<string> Changes,
    string DiffSummary,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId);

public sealed record ScriptAiReviewRequest(string Source);

public sealed record ScriptAiReviewFinding(
    string RuleId,
    string Severity,
    string Category,
    int Line,
    string Message,
    string Recommendation);

public sealed record ScriptAiReviewResponse(
    string SourceSha256,
    string RiskLevel,
    bool RecommendApproval,
    string Summary,
    IReadOnlyList<ScriptAiReviewFinding> Findings,
    ScriptValidationResult Validation,
    string AuditTraceId);
