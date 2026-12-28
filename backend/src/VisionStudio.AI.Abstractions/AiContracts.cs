namespace VisionStudio.AI.Abstractions;

/// <summary>
/// AI 提供者类型。字符串序列化后前端可直接按 PascalCase 值渲染。
/// </summary>
public enum AiProviderKind
{
    LocalRules,
    OpenAiCompatible
}

/// <summary>一个可用的 AI 提供者描述（不包含任何凭据）。</summary>
public sealed record AiProviderDescriptor(
    string Id,
    string DisplayName,
    AiProviderKind Kind,
    bool IsLocal,
    string Model,
    bool SupportsNarrative = true);

/// <summary>提供者健康状态。离线不是错误：调用方必须继续走本地规则路径。</summary>
public sealed record AiProviderHealth(
    string ProviderId,
    bool Online,
    bool IsLocal,
    long LatencyMs,
    string? Detail = null);

/// <summary>
/// 一次文本补全请求。注意：本契约刻意没有图像字段——客户图像默认保留在本地，
/// AI 诊断只传递结构化统计量，避免误上传原始图像。
/// </summary>
public sealed record AiCompletionRequest(
    string Purpose,
    string SystemPrompt,
    string UserPrompt,
    bool ContainsCustomerImage = false,
    int MaxOutputChars = 4000);

public sealed record AiCompletionResponse(
    bool Success,
    string? Text,
    string ProviderId,
    bool IsLocal,
    long DurationMs,
    string? Error = null);

/// <summary>模型接口：本地规则引擎与 OpenAI 兼容的本地/云端模型都实现此接口。</summary>
public interface IAiModelClient
{
    AiProviderDescriptor Descriptor { get; }

    Task<AiProviderHealth> CheckHealthAsync(CancellationToken cancellationToken = default);

    Task<AiCompletionResponse> CompleteAsync(AiCompletionRequest request, CancellationToken cancellationToken = default);
}

/// <summary>AI 运行隐私模式。</summary>
public static class AiPrivacyModes
{
    public const string Offline = "Offline";
    public const string FactoryLocal = "FactoryLocal";
    public const string CloudAssisted = "CloudAssisted";

    public static string GetDisplayName(string mode) => mode switch
    {
        Offline => "完全离线模式",
        FactoryLocal => "工厂本地模式",
        CloudAssisted => "云端辅助模式",
        _ => "完全离线模式"
    };
}

/// <summary>AI 隐私策略。默认只允许本地处理，不上传客户图像。</summary>
public sealed record AiPrivacyPolicy(
    bool AllowCloudProviders = false,
    bool AllowImageUpload = false,
    string DataResidency = "local-only",
    string Mode = AiPrivacyModes.Offline);

public sealed record AiProviderStatus(AiProviderDescriptor Descriptor, AiProviderHealth Health);

/// <summary>AI 助手总览：提供者状态、隐私边界与不可绕过的安全护栏。</summary>
public sealed record AiStatusResult(
    bool Enabled,
    IReadOnlyList<AiProviderStatus> Providers,
    AiPrivacyPolicy Privacy,
    bool ImageLeavesHost,
    int SuggestionCount,
    IReadOnlyList<string> Guardrails,
    string EffectiveMode = AiPrivacyModes.Offline,
    string EffectiveModeLabel = "完全离线模式",
    string ActiveModelName = "local-rules",
    IReadOnlyList<string>? AllowedDataFields = null);