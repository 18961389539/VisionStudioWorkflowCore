using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Providers;

/// <summary>
/// OpenAI 兼容的聊天补全客户端。同一实现同时覆盖本地模型（Ollama / vLLM / LM Studio）
/// 与云端服务；是否允许非本机端点由 <see cref="AiProviderRegistry"/> 依据隐私策略决定。
/// </summary>
public sealed class OpenAiCompatibleAiModelClient : IAiModelClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly OpenAiCompatibleOptions _options;

    public OpenAiCompatibleAiModelClient(HttpClient httpClient, OpenAiCompatibleOptions options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public AiProviderDescriptor Descriptor => new(
        "openai-compatible",
        _options.IsLocalEndpoint ? "本地 OpenAI 兼容模型" : "云端 OpenAI 兼容模型",
        AiProviderKind.OpenAiCompatible,
        _options.IsLocalEndpoint,
        _options.Model);

    public async Task<AiProviderHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        if (string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return new AiProviderHealth(
                Descriptor.Id, Online: false, IsLocal: _options.IsLocalEndpoint, LatencyMs: 0,
                Detail: "未配置 BaseUrl。");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUri()}/models");
            AddAuthorization(request);
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var latency = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return response.IsSuccessStatusCode
                ? new AiProviderHealth(Descriptor.Id, Online: true, IsLocal: _options.IsLocalEndpoint, latency)
                : new AiProviderHealth(
                    Descriptor.Id, Online: false, IsLocal: _options.IsLocalEndpoint, latency,
                    Detail: $"模型端点返回 HTTP {(int)response.StatusCode}。");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            var latency = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return new AiProviderHealth(
                Descriptor.Id, Online: false, IsLocal: _options.IsLocalEndpoint, latency,
                Detail: exception is TaskCanceledException ? "模型端点健康检查超时。" : "模型端点不可达。");
        }
    }

    public async Task<AiCompletionResponse> CompleteAsync(
        AiCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContainsCustomerImage)
        {
            // 隐私硬边界：本客户端没有图像上传实现，也必须拒绝可能携带图像的请求。
            return new AiCompletionResponse(
                Success: false, Text: null, ProviderId: Descriptor.Id, IsLocal: _options.IsLocalEndpoint,
                DurationMs: 0, Error: "该提供者不允许发送客户图像。");
        }
        if (string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return new AiCompletionResponse(
                Success: false, Text: null, ProviderId: Descriptor.Id, IsLocal: _options.IsLocalEndpoint,
                DurationMs: 0, Error: "未配置 BaseUrl。");
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            var payload = new
            {
                model = _options.Model,
                temperature = 0.1,
                max_tokens = Math.Clamp(request.MaxOutputChars / 2, 256, 4096),
                messages = new object[]
                {
                    new { role = "system", content = request.SystemPrompt },
                    new { role = "user", content = request.UserPrompt }
                }
            };
            using var message = new HttpRequestMessage(HttpMethod.Post, $"{BaseUri()}/chat/completions")
            {
                Content = JsonContent.Create(payload, options: JsonOptions)
            };
            AddAuthorization(message);
            using var response = await _httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (!response.IsSuccessStatusCode)
            {
                return new AiCompletionResponse(
                    Success: false, Text: null, ProviderId: Descriptor.Id, IsLocal: _options.IsLocalEndpoint,
                    DurationMs: elapsed, Error: $"模型端点返回 HTTP {(int)response.StatusCode}。");
            }

            var text = ExtractContent(body);
            return string.IsNullOrWhiteSpace(text)
                ? new AiCompletionResponse(
                    Success: false, Text: null, ProviderId: Descriptor.Id, IsLocal: _options.IsLocalEndpoint,
                    DurationMs: elapsed, Error: "模型响应中没有可用的文本内容。")
                : new AiCompletionResponse(
                    Success: true, Text: TrimToLimit(text, request.MaxOutputChars), ProviderId: Descriptor.Id,
                    IsLocal: _options.IsLocalEndpoint, DurationMs: elapsed);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new AiCompletionResponse(
                Success: false, Text: null, ProviderId: Descriptor.Id, IsLocal: _options.IsLocalEndpoint,
                DurationMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Error: exception is TaskCanceledException ? "模型请求超时。" : "模型请求失败。");
        }
    }

    private string BaseUri() => _options.BaseUrl.TrimEnd('/');

    private void AddAuthorization(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
    }

    private static string? ExtractContent(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            return null;
        }
        var message = choices[0];
        if (!message.TryGetProperty("message", out var messageObject)
            || !messageObject.TryGetProperty("content", out var content))
        {
            return null;
        }
        return content.ValueKind == JsonValueKind.String ? content.GetString() : null;
    }

    private static string TrimToLimit(string text, int limit)
        => limit > 0 && text.Length > limit ? text[..limit] : text;
}