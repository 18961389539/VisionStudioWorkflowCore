using System.Diagnostics;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Providers;

/// <summary>
/// 本地规则引擎提供者。它永远在线，作为所有 AI 能力的确定性兜底：
/// AI 不在线时诊断、参数建议与工作流草稿仍可正常工作（只是没有自由文本解释）。
/// </summary>
public sealed class RuleBasedAiModelClient : IAiModelClient
{
    public static readonly AiProviderDescriptor LocalDescriptor = new(
        "local-rules",
        "本地规则引擎",
        AiProviderKind.LocalRules,
        IsLocal: true,
        Model: "deterministic-rules-v1",
        SupportsNarrative: false);

    public AiProviderDescriptor Descriptor => LocalDescriptor;

    public Task<AiProviderHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new AiProviderHealth(Descriptor.Id, Online: true, IsLocal: true, LatencyMs: 0));

    public Task<AiCompletionResponse> CompleteAsync(
        AiCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        // 本地规则引擎不生成自由文本；叙述由 DiagnosticNarrator 的确定性模板补全。
        return Task.FromResult(new AiCompletionResponse(
            Success: false,
            Text: null,
            ProviderId: Descriptor.Id,
            IsLocal: true,
            DurationMs: 0,
            Error: "local-rules provider does not support free-form completion."));
    }
}