namespace VisionStudio.AI.Providers;

/// <summary>
/// AI 配置根。默认关闭云端、禁止上传图像；本地 OpenAI 兼容端点（Ollama / vLLM / LM Studio）
/// 可通过 OpenAiCompatible.Enabled + BaseUrl 开启，完全离线运行。
/// </summary>
public sealed class AiProviderOptions
{
    public bool Enabled { get; set; } = true;

    public AiPrivacyOptions Privacy { get; set; } = new();

    public OpenAiCompatibleOptions OpenAiCompatible { get; set; } = new();
}

public sealed class AiPrivacyOptions
{
    /// <summary>显式隐私模式：Offline（完全离线）/ FactoryLocal（工厂本地大模型）/ CloudAssisted（云端脱敏文本）。</summary>
    public string? Mode { get; set; }

    /// <summary>允许把文本请求发送到非 loopback 的模型端点。默认 false。</summary>
    public bool AllowCloudProviders { get; set; }

    /// <summary>预留开关但当前实现不会上传图像；默认 false，且没有代码路径可绕过。</summary>
    public bool AllowImageUpload { get; set; }

    public string DataResidency { get; set; } = "local-only";
}

public sealed class OpenAiCompatibleOptions
{
    public bool Enabled { get; set; }

    /// <summary>例如 http://127.0.0.1:11434/v1（Ollama）或 https://api.example.com/v1。</summary>
    public string BaseUrl { get; set; } = string.Empty;

    public string Model { get; set; } = "qwen2.5:7b";

    /// <summary>可选 API Key。日志与响应中绝不回传。</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>true 表示本机/局域网自建模型，不受 Privacy.AllowCloudProviders 限制。</summary>
    public bool IsLocalEndpoint { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 20;
}