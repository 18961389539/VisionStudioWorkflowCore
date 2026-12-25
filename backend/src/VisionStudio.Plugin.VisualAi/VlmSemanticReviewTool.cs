using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Plugin.VisualAi;

/// <summary>
/// <c>ai.vlmSemanticReview</c> — Multimodal VLM appearance semantic review node.
/// Recommended ONLY for offline review or low-tact stations.
/// Enforces strict privacy and timeout boundaries:
/// <list type="bullet">
/// <item>When <c>AllowRemoteUpload</c> is <c>false</c> (default), only loopback endpoints are permitted.</item>
/// <item>When the endpoint is unconfigured, offline, or violates privacy policy, safely degrades to
/// <c>ReviewStatus = "Skipped"</c> with an explanation, without blocking the caller or uploading images.</item>
/// </list>
/// </summary>
public sealed class VlmSemanticReviewTool : VisionToolBase, IDisposable
{
    public const int DefaultTimeoutMs = 5000;
    public const int MinTimeoutMs = 100;
    public const int MaxTimeoutMs = 30000;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private int _disposed;

    public VlmSemanticReviewTool()
        : this(new HttpClient(), ownsHttpClient: true)
    {
    }

    public VlmSemanticReviewTool(HttpMessageHandler handler)
        : this(new HttpClient(handler, disposeHandler: false), ownsHttpClient: true)
    {
    }

    private VlmSemanticReviewTool(HttpClient httpClient, bool ownsHttpClient)
    {
        _httpClient = httpClient;
        _ownsHttpClient = ownsHttpClient;
    }

    public static NodeCatalogItem ToolDescriptor { get; } = new(
        "ai.vlmSemanticReview",
        "VLM Semantic Review (AI)",
        "AI",
        [new("exec", VisionDataType.Control), new("image", VisionDataType.Image)],
        [
            new("reviewStatus", VisionDataType.String),
            new("reason", VisionDataType.String),
            new("passed", VisionDataType.Boolean),
            new("rawResponse", VisionDataType.String),
            new("diagnostics", VisionDataType.String),
            new("next", VisionDataType.Control)
        ],
        [
            new("endpointUrl", "VLM Endpoint URL", "text", string.Empty, Group: "Connection",
                Description: "Local loopback VLM HTTP endpoint (e.g. http://127.0.0.1:8080/v1/review). Remote URLs require AllowRemoteUpload = true."),
            new("prompt", "Review Prompt", "text",
                "Inspect the part appearance for defects and return JSON with reviewStatus, passed, and reason.",
                Group: "Review",
                Description: "Semantic inspection instruction sent to the VLM."),
            new("timeoutMs", "Timeout (ms)", "number", DefaultTimeoutMs, MinTimeoutMs, MaxTimeoutMs, 100, Group: "Connection",
                Description: "Request timeout in milliseconds (clamped to 100..30000 ms to protect station tact)."),
            new("allowRemoteUpload", "Allow Remote Upload", "boolean", false, Group: "Privacy",
                Description: "Default false. When false, non-loopback URLs are blocked to prevent uploading customer images externally.")
        ],
        "Multimodal VLM appearance semantic review (recommended only for offline review or low-tact stations). Safely degrades to ReviewStatus='Skipped' when unconfigured, offline, or blocked by privacy policy.",
        Capabilities: new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false));

    public override NodeCatalogItem Descriptor => ToolDescriptor;

    public override async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var clock = Stopwatch.StartNew();

        if (!context.Inputs.TryGetValue("image", out var imageValue) || imageValue.Value is not IVisionImage image)
            throw new InvalidOperationException("ai.vlmSemanticReview requires an image on the 'image' port.");

        if (image.NativeImage is not Mat mat || mat.Empty())
            throw new InvalidOperationException("ai.vlmSemanticReview received an image without OpenCvSharp pixels.");

        var endpointUrl = GetStringParam(node, "endpointUrl", "EndpointUrl", string.Empty).Trim();
        var prompt = GetStringParam(node, "prompt", "Prompt",
            "Inspect the part appearance for defects and return JSON with reviewStatus, passed, and reason.");
        var requestedTimeoutMs = GetIntParam(node, "timeoutMs", "TimeoutMs", DefaultTimeoutMs);
        var effectiveTimeoutMs = Math.Clamp(requestedTimeoutMs, MinTimeoutMs, MaxTimeoutMs);
        var allowRemoteUpload = GetBoolParam(node, "allowRemoteUpload", "AllowRemoteUpload", false);

        if (string.IsNullOrWhiteSpace(endpointUrl))
        {
            return BuildSkippedResult(
                "VLM endpoint URL is not configured.",
                endpointUrl,
                allowRemoteUpload,
                effectiveTimeoutMs,
                clock.Elapsed.TotalMilliseconds);
        }

        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out var endpointUri)
            || (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps))
        {
            return BuildSkippedResult(
                $"VLM endpoint URL '{endpointUrl}' is not a valid HTTP/HTTPS URI.",
                endpointUrl,
                allowRemoteUpload,
                effectiveTimeoutMs,
                clock.Elapsed.TotalMilliseconds);
        }

        if (!endpointUri.IsLoopback && !allowRemoteUpload)
        {
            return BuildSkippedResult(
                $"Privacy policy blocked remote image upload to '{endpointUri.Host}' because AllowRemoteUpload is false. Only loopback endpoints are allowed.",
                endpointUrl,
                allowRemoteUpload,
                effectiveTimeoutMs,
                clock.Elapsed.TotalMilliseconds);
        }

        Cv2.ImEncode(".jpg", mat, out var jpegBytes);
        var payload = JsonSerializer.Serialize(new
        {
            prompt,
            imageBase64 = Convert.ToBase64String(jpegBytes),
            mimeType = "image/jpeg",
            width = mat.Width,
            height = mat.Height
        }, JsonOptions);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeoutMs);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            var rawBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return BuildSkippedResult(
                    $"VLM endpoint returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                    endpointUrl,
                    allowRemoteUpload,
                    effectiveTimeoutMs,
                    clock.Elapsed.TotalMilliseconds);
            }

            var (reviewStatus, reason, passed) = ParseVlmResponse(rawBody);
            var diagnostics = JsonSerializer.Serialize(new
            {
                reviewStatus,
                passed,
                reason,
                endpointUrl,
                isLoopback = endpointUri.IsLoopback,
                allowRemoteUpload,
                timeoutMs = effectiveTimeoutMs,
                elapsedMs = Math.Round(clock.Elapsed.TotalMilliseconds, 2)
            }, JsonOptions);

            var outputs = new Dictionary<string, VisionValue>
            {
                ["reviewStatus"] = VisionValue.String(reviewStatus),
                ["reason"] = VisionValue.String(reason),
                ["passed"] = VisionValue.Boolean(passed),
                ["rawResponse"] = VisionValue.String(rawBody),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };

            return new NodeExecutorResult(
                outputs,
                new Dictionary<string, object?>
                {
                    ["reviewStatus"] = reviewStatus,
                    ["passed"] = passed,
                    ["reason"] = reason,
                    ["executeMs"] = Math.Round(clock.Elapsed.TotalMilliseconds, 2)
                });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return BuildSkippedResult(
                $"VLM endpoint timed out after {effectiveTimeoutMs} ms.",
                endpointUrl,
                allowRemoteUpload,
                effectiveTimeoutMs,
                clock.Elapsed.TotalMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            return BuildSkippedResult(
                $"VLM endpoint is offline or unreachable: {ex.Message}",
                endpointUrl,
                allowRemoteUpload,
                effectiveTimeoutMs,
                clock.Elapsed.TotalMilliseconds);
        }
    }

    private static (string ReviewStatus, string Reason, bool Passed) ParseVlmResponse(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return ("Completed", "Empty response from VLM endpoint.", false);

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var status = TryGetStringProperty(root, "reviewStatus", "status") ?? "Completed";
                var reason = TryGetStringProperty(root, "reason", "message", "summary") ?? rawBody;
                var passed = TryGetBoolProperty(root, "passed")
                    ?? string.Equals(status, "Pass", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(status, "Approved", StringComparison.OrdinalIgnoreCase);
                return (status, reason, passed);
            }
        }
        catch (JsonException)
        {
            // Fall through to plain-text handling.
        }

        return ("Completed", rawBody, false);
    }

    private static string? TryGetStringProperty(JsonElement obj, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    return prop.Value.GetString();
            }
        }
        return null;
    }

    private static bool? TryGetBoolProperty(JsonElement obj, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.True) return true;
                    if (prop.Value.ValueKind == JsonValueKind.False) return false;
                }
            }
        }
        return null;
    }

    private static NodeExecutorResult BuildSkippedResult(
        string reason,
        string endpointUrl,
        bool allowRemoteUpload,
        int timeoutMs,
        double elapsedMs)
    {
        var diagnostics = JsonSerializer.Serialize(new
        {
            reviewStatus = "Skipped",
            passed = false,
            reason,
            endpointUrl,
            allowRemoteUpload,
            timeoutMs,
            elapsedMs = Math.Round(elapsedMs, 2)
        }, JsonOptions);

        var outputs = new Dictionary<string, VisionValue>
        {
            ["reviewStatus"] = VisionValue.String("Skipped"),
            ["reason"] = VisionValue.String(reason),
            ["passed"] = VisionValue.Boolean(false),
            ["rawResponse"] = VisionValue.String(string.Empty),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };

        return new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["reviewStatus"] = "Skipped",
                ["passed"] = false,
                ["reason"] = reason,
                ["executeMs"] = Math.Round(elapsedMs, 2)
            });
    }

    private static string GetStringParam(NodeDefinition node, string camelName, string pascalName, string fallback)
    {
        if (TryGetParam(node, camelName, pascalName, out var el))
            return el.ValueKind == JsonValueKind.String ? el.GetString() ?? fallback : el.ToString();
        return fallback;
    }

    private static int GetIntParam(NodeDefinition node, string camelName, string pascalName, int fallback)
    {
        if (TryGetParam(node, camelName, pascalName, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
        }
        return fallback;
    }

    private static bool GetBoolParam(NodeDefinition node, string camelName, string pascalName, bool fallback)
    {
        if (TryGetParam(node, camelName, pascalName, out var el))
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out var p)) return p;
        }
        return fallback;
    }

    private static bool TryGetParam(NodeDefinition node, string camelName, string pascalName, out JsonElement element)
    {
        element = default;
        if (node.Parameters is null) return false;
        return node.Parameters.TryGetValue(camelName, out element)
            || node.Parameters.TryGetValue(pascalName, out element);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
