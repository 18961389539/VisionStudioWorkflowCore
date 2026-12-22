using System.Net;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed class SaveImageNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "output.saveImage";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => ImageSavePlan.ValidateConnections(node, connectedInputs);


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => ImageFileWriter.ExecuteAsync(context, node, cancellationToken);

    internal static string RequirePath(NodeDefinition node, string fallback)
    {
        var path = node.GetString("path", fallback).Trim();
        if (path.Length == 0) throw new InvalidOperationException("Output path is required.");
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) throw new InvalidOperationException("Output path contains invalid characters.");
        return Path.GetFullPath(path);
    }

    internal static void EnsureDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
    }

    internal static string CreateTempPath(string path)
    {
        var extension = Path.GetExtension(path);
        var stem = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path));
        return $"{stem}.{Guid.NewGuid():N}.tmp{extension}";
    }

    internal static void Commit(string tempPath, string path, bool overwrite) => File.Move(tempPath, path, overwrite);

    /// <summary>
    /// Writes the staging file through the OS cache to stable storage before the atomic rename.
    /// Without the flush, a power loss can publish a renamed but half-written file: the rename is
    /// durable while the content is not. Persisted is distinct from published on purpose.
    /// </summary>
    internal static async Task WriteDurableAsync(string path, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    internal static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { /* preserve the original failure */ } }
}

public sealed class ExportResultNode : IVisionNodeExecutor
{
    public string Type => "output.exportResult";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => ResultFileWriter.ExecuteAsync(context, node, cancellationToken);
}

/// <summary>HTTP request with linked timeout, optional retries, and status diagnostics; non-2xx fails after retries.</summary>
public sealed class HttpRequestNode(HttpClient? httpClient = null) : IVisionNodeExecutor
{
    // ConnectCallback 只连接 egress 校验解析出的 IP（HttpConnectionPinning），不做第二次 DNS 解析。
    private static readonly HttpClient SharedClient = new(HttpConnectionPinning.CreateHandler())
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly HttpClient _client = httpClient ?? SharedClient;
    private readonly bool _validateEgress = httpClient is null;
    public string Type => "output.httpRequest";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uriText = (context.TryGetValue("url", out var urlInput) ? urlInput.Require<string>("url") : node.GetString("url", string.Empty)).Trim();
        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("HTTP request URL must be an absolute http or https URL.");
        var allowPrivateNetwork = node.GetBool("allowPrivateNetwork", false);
        var timeoutMs = Integer(node, "timeoutMs", 10000, 1, 120000);
        // 单次尝试预算之外的总 deadline：重试不会把一次请求的整体耗时放大到 N×timeout。
        var totalTimeoutMs = Integer(node, "totalTimeoutMs", 0, 0, 600000);
        var maxResponseBytes = Integer(node, "maxResponseBytes", 1048576, 1, 67108864);
        var methodText = node.GetString("method", "GET").Trim().ToUpperInvariant();
        if (methodText is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD")) throw new InvalidOperationException($"Unsupported HTTP method '{methodText}'.");
        var requestedRetries = node.Parameters?.ContainsKey("retries") == true ? Integer(node, "retries", 0, 0, 5)
            : NodeCompletionGuards.RetryAttempts(NodeCompletionGuards.RetryPolicy(node)) - 1;
        var retryDelayMs = Integer(node, "retryDelayMs", 250, 0, 5000);
        var method = new HttpMethod(methodText);
        var readOnly = method == HttpMethod.Get || method == HttpMethod.Head;
        var idempotencyKey = (context.TryGetValue("idempotencyKey", out var keyInput) ? keyInput.Require<string>("idempotencyKey") : node.GetString("idempotencyKey", "")).Trim();
        if (idempotencyKey.Length > 256 || idempotencyKey.Any(ch => ch < 33 || ch > 126))
            throw new InvalidOperationException("幂等键须为最多 256 个可打印 ASCII 字符，不含空格和换行；可接入每件产品的唯一编号。");
        var retryWrites = node.GetBool("retryWriteRequests", false);
        // A write is never retried merely because a retry budget exists. Even an explicitly
        // requested write retry is reduced to one attempt when no stable key is available.
        var retries = readOnly || retryWrites && idempotencyKey.Length > 0 ? requestedRetries : 0;
        var retrySuppressed = retries != requestedRetries;
        var retrySuppressedReason = !retrySuppressed ? null
            : !readOnly && idempotencyKey.Length == 0 ? "missing-idempotency-key"
            : "write-retry-disabled";
        var hasBodyInput = context.TryGetValue("body", out var bodyInput);
        var hasValueInput = context.TryGetValue("value", out var valueInput);
        if (hasBodyInput && hasValueInput) throw new InvalidOperationException("HTTP 正文只能连接 body 或 value 之一：body 发送原文，value 序列化为 JSON。");
        if (readOnly && (hasBodyInput || hasValueInput)) throw new InvalidOperationException("GET/HEAD 不发送正文，请断开正文输入或改用 POST/PUT/PATCH/DELETE。");
        var body = readOnly ? "" : hasBodyInput ? bodyInput!.Require<string>("body") : node.GetString("body", string.Empty);
        var contentType = node.GetString("contentType", "application/json");
        if (hasValueInput)
        {
            if (valueInput!.Value is IVisionImage or IVisionDomainImage or IVisionFrameSet || valueInput.Type == VisionDataType.Control)
                throw new InvalidOperationException("HTTP value 输入仅接受可序列化的检测或测量数据；图像请通过专用上传流程处理。");
            var payload = valueInput.Value is IReadOnlyList<VisionContour> contours
                ? (object)contours.Select(contour => contour with { NativeSnapshot = null }).ToArray() : valueInput.Value;
            body = JsonSerializer.Serialize(payload, new JsonSerializerOptions { MaxDepth = 64 });
            contentType = "application/json";
        }
        var requestBytes = Encoding.UTF8.GetByteCount(body);
        if (!readOnly && requestBytes > Integer(node, "maxRequestBytes", 1048576, 1, 67108864))
            throw new InvalidOperationException("HTTP 请求正文超过 maxRequestBytes，未发送请求。");
        HttpResponseMessage? lastResponse = null;
        string? lastBody = null;
        Exception? lastError = null;
        var attempts = 0;
        var responseComplete = false;
        var deadlineExceeded = false;
        var retryAfterMs = 0;
        var retryAfterUsedMs = 0;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            for (var attempt = 0; attempt <= retries; attempt++)
            {
                var elapsedMsBeforeAttempt = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var remainingMs = totalTimeoutMs > 0 ? (int)Math.Max(0, totalTimeoutMs - elapsedMsBeforeAttempt) : int.MaxValue;
                if (totalTimeoutMs > 0 && remainingMs <= 0)
                {
                    deadlineExceeded = true;
                    lastError = new TaskCanceledException(
                        $"HTTP total deadline of {totalTimeoutMs} ms elapsed before attempt {attempt + 1}; no new attempt was started.");
                    break;
                }
                attempts = attempt + 1;
                responseComplete = false; lastBody = null;
                cancellationToken.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var attemptTimeoutMs = totalTimeoutMs > 0 ? Math.Min(timeoutMs, remainingMs) : timeoutMs;
                timeout.CancelAfter(attemptTimeoutMs);
                try
                {
                    lastResponse?.Dispose(); lastResponse = null;
                    retryAfterMs = 0;
                    lastResponse = await SendWithSafeRedirectsAsync(method, uri, body, contentType, idempotencyKey, allowPrivateNetwork, timeout.Token).ConfigureAwait(false);
                    lastBody = await ReadBoundedBodyAsync(lastResponse.Content, maxResponseBytes, timeout.Token).ConfigureAwait(false);
                    responseComplete = true;
                    if (lastResponse.IsSuccessStatusCode) break;
                    var code = (int)lastResponse.StatusCode;
                    lastError = new HttpRequestException(
                        $"HTTP request returned {code} ({lastResponse.StatusCode}) after attempt {attempts}/{retries + 1}.",
                        null, lastResponse.StatusCode);
                    var retryable = code is 408 or 429 || code is >= 500 and < 600;
                    if (attempt == retries || !retryable)
                        break; // do not retry most 4xx
                    if (code == 429)
                        retryAfterMs = ReadRetryAfterMs(lastResponse, 30000);
                    if (retryAfterMs > 0) retryAfterUsedMs = retryAfterMs;
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Preserve OperationCanceledException so callers/tests treating linked timeout as cancel still work.
                    lastError = new TaskCanceledException($"HTTP request timed out after {attemptTimeoutMs} ms (attempts={attempts}/{retries + 1}; retrySuppressed={retrySuppressed}; reason={retrySuppressedReason ?? "none"}).", ex);
                    if (attempt == retries) break;
                }
                catch (HttpRequestException ex)
                {
                    lastError = ex;
                    if (attempt == retries) break;
                }
                if (attempt < retries)
                {
                    var delay = Math.Max(retryDelayMs * (attempt + 1), retryAfterMs);
                    if (totalTimeoutMs > 0)
                    {
                        var left = totalTimeoutMs - System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        if (left <= 0 || delay >= left)
                        {
                            deadlineExceeded = true;
                            lastError = new TaskCanceledException(
                                $"HTTP total deadline of {totalTimeoutMs} ms elapsed after attempt {attempts}; no new attempt was started.");
                            break;
                        }
                        delay = Math.Min(delay, (int)left);
                    }
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }

            var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var statusCode = lastResponse is null ? 0 : (int)lastResponse.StatusCode;
            var success = responseComplete && lastResponse?.IsSuccessStatusCode == true;
            var responseBody = lastBody ?? string.Empty;
            var reasonPhrase = lastResponse?.ReasonPhrase;
            var status = lastResponse?.StatusCode;
            var warnings = retrySuppressed ? 1 : 0;
            var diag = NodeCompletionGuards.BuildDiagnostics(Type, NodeCompletionGuards.DiagnosticsLevel(node), warnings, attempts,
                ("url", uri.GetLeftPart(UriPartial.Path)), ("method", methodText), ("statusCode", statusCode),
                ("success", success), ("attempts", attempts), ("retries", retries), ("timeoutMs", timeoutMs),
                ("elapsedMs", elapsedMs), ("responseLength", responseBody.Length), ("requestBytes", requestBytes),
                ("requestedRetries", requestedRetries), ("retrySuppressed", retrySuppressed), ("retrySuppressedReason", retrySuppressedReason), ("idempotencyKeyPresent", idempotencyKey.Length > 0),
                ("totalTimeoutMs", totalTimeoutMs), ("deadlineExceeded", deadlineExceeded), ("retryAfterMs", retryAfterUsedMs),
                ("idempotencyHeader", idempotencyKey.Length > 0 ? "Idempotency-Key" : null),
                ("idempotencyNormalization", "trim+printable-ascii"),
                ("requestBodySource", hasValueInput ? "value-json" : hasBodyInput ? "body-input" : "parameter"));
            if (NodeCompletionGuards.DiagnosticsLevel(node) == "minimal" && retrySuppressed)
            {
                var minimal = JsonSerializer.Deserialize<Dictionary<string, object?>>(diag)!;
                minimal["retrySuppressed"] = true;
                minimal["retrySuppressedReason"] = retrySuppressedReason;
                diag = JsonSerializer.Serialize(minimal);
            }
            if (!success)
            {
                var error = lastError ?? new HttpRequestException($"HTTP request failed after {attempts} attempt(s).", null, status);
                // Executors normally publish diagnostics as an output. Preserve them for the
                // failure path too, including the real send count and retry suppression reason.
                error.Data["diagnostics"] = diag;
                error.Data["attempts"] = attempts;
                throw error;
            }

            return new NodeExecutorResult(new Dictionary<string, VisionValue>
            {
                ["statusCode"] = VisionValue.Integer(statusCode),
                ["body"] = VisionValue.String(responseBody),
                ["success"] = VisionValue.Boolean(true),
                ["attempts"] = VisionValue.Integer(attempts),
                ["attemptCount"] = VisionValue.Integer(attempts), ["warningCount"] = VisionValue.Integer(warnings),
                ["responseLength"] = VisionValue.Integer(responseBody.Length),
                ["elapsedMs"] = VisionValue.Double(elapsedMs),
                ["totalTimeoutMs"] = VisionValue.Integer(totalTimeoutMs),
                ["deadlineExceeded"] = VisionValue.Boolean(deadlineExceeded),
                ["retryAfterMs"] = VisionValue.Integer(retryAfterUsedMs),
                ["diagnostics"] = VisionValue.String(diag)
            }, new Dictionary<string, object?>
            {
                ["statusCode"] = statusCode, ["reasonPhrase"] = reasonPhrase, ["responseLength"] = responseBody.Length,
                ["attempts"] = attempts, ["elapsedMs"] = Math.Round(elapsedMs, 3), ["warningCount"] = warnings, ["retrySuppressed"] = retrySuppressed, ["retrySuppressedReason"] = retrySuppressedReason,
                ["deadlineExceeded"] = deadlineExceeded, ["retryAfterMs"] = retryAfterUsedMs, ["diagnostics"] = diag
            });
        }
        finally { lastResponse?.Dispose(); }
    }

    private async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
        HttpMethod method, Uri uri, string body, string contentType, string idempotencyKey,
        bool allowPrivateNetwork, CancellationToken cancellationToken)
    {
        var currentMethod = method;
        var currentUri = uri;
        for (var redirect = 0; redirect <= 5; redirect++)
        {
            using var request = new HttpRequestMessage(currentMethod, currentUri);
            if (idempotencyKey.Length > 0) request.Headers.Add("Idempotency-Key", idempotencyKey);
            if (currentMethod != HttpMethod.Get && currentMethod != HttpMethod.Head && body.Length > 0)
                request.Content = new StringContent(body, Encoding.UTF8, contentType);
            HttpResponseMessage response;
            if (_validateEgress)
            {
                // 每跳解析一次并把结果固定给本跳连接：建连只连这些 IP，校验与连接之间不再有 rebinding 窗口。
                var addresses = await NetworkEgressPolicy.ResolveAllowedAddressesAsync(currentUri, allowPrivateNetwork, Type, cancellationToken).ConfigureAwait(false);
                using var pin = HttpConnectionPinning.Begin(currentUri.DnsSafeHost, addresses);
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;
            if (redirect == 5)
            {
                response.Dispose();
                throw new HttpRequestException("HTTP redirect chain exceeded 5 hops.");
            }

            var location = response.Headers.Location;
            if (location is null)
            {
                response.Dispose();
                throw new HttpRequestException($"HTTP redirect {(int)response.StatusCode} did not include a Location header.");
            }
            if (!location.IsAbsoluteUri)
                location = new Uri(currentUri, location);
            if (location.Scheme is not ("http" or "https"))
            {
                response.Dispose();
                throw new InvalidOperationException("HTTP redirect target must use http or https.");
            }
            if (!string.Equals(currentUri.Host, location.Host, StringComparison.OrdinalIgnoreCase)
                && (currentUri.UserInfo.Length > 0 || request.Headers.Authorization is not null))
            {
                response.Dispose();
                throw new InvalidOperationException("HTTP redirect crossed hosts with a credential-bearing request; the redirect was rejected.");
            }

            var status = response.StatusCode;
            response.Dispose();
            if (status == HttpStatusCode.SeeOther || status == HttpStatusCode.Found && currentMethod == HttpMethod.Post
                || status == HttpStatusCode.MovedPermanently && currentMethod == HttpMethod.Post)
                currentMethod = HttpMethod.Get;
            currentUri = location;
        }
        throw new HttpRequestException("HTTP redirect chain exceeded 5 hops.");
    }

    private static int Integer(NodeDefinition node, string name, int fallback, int min, int max)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || value != Math.Truncate(value) || value < min || value > max)
            throw new InvalidOperationException($"HTTP {name} 必须为 {min}..{max} 内的整数。");
        return (int)value;
    }

    /// <summary>429 Retry-After（秒或 HTTP 日期）转成有界毫秒，避免恶意/错误的大值阻塞流程。</summary>
    private static int ReadRetryAfterMs(HttpResponseMessage response, int maxMs)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null) return 0;
        var milliseconds = retryAfter.Delta is { } delta ? delta.TotalMilliseconds
            : retryAfter.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalMilliseconds
            : 0;
        return (int)Math.Clamp(milliseconds, 0, maxMs);
    }

    private static async Task<string> ReadBoundedBodyAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maxBytes) throw new InvalidOperationException($"HTTP response exceeds maxResponseBytes={maxBytes}.");
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            if (bytes.Length + count > maxBytes) throw new InvalidOperationException($"HTTP response exceeds maxResponseBytes={maxBytes}.");
            bytes.Write(buffer, 0, count);
        }
        var charset = content.Headers.ContentType?.CharSet?.Trim('"');
        var encoding = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset);
        using var reader = new StreamReader(new MemoryStream(bytes.ToArray()), encoding, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }
}
