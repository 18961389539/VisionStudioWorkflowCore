using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 告警通知（output.notify，2026-10-27 · 缺口分析 P0-6）。
///
/// 现场缺口：产线异常只能依赖外部系统轮询 HTTP 或盯 PLC 报警字。流程自己发现"连续 3 件 NG""相机掉线"
/// 之后没有任何手段把这句话送出去，值班手机上永远缺那一条消息。
///
/// 三条通道，覆盖国内产线最常见的三种落地方式：
/// - webhook：任意 HTTP 端点，POST 一个结构化 JSON（MES / 自建告警平台）；
/// - wecom：企业微信群机器人，直接 POST msgtype=text（最省事的值班通道）；
/// - smtp：邮件，给质量/设备部门留书面记录。
///
/// 失败语义（这条最容易被写错）：
/// - 默认 `failOnError=true`：**发不出去就失败**。通知丢失比流程红一次危险得多，静默成功会让
///   "异常已上报"变成假象，等到事后追责才发现没人收到消息。
/// - 只对可恢复错误重试（超时、连接失败、5xx）；4xx 是配置错误，重试没有意义，立刻失败。
/// - 企业微信 text 通道有 2048 字节上限：超长会截断并在 outputs/diagnostics 里标记 truncated，
///   而不是把一条"告警"变成另一个异常。
/// </summary>
public sealed class NotifyNode(HttpClient? httpClient = null, INotificationCredentialStore? credentials = null) : IVisionNodeExecutor
{
    public string Type => "output.notify";

    /// <summary>告警正文里全是中文，默认编码器会把它们转成 \uXXXX，值班人员在日志里根本读不出来。</summary>
    private static readonly JsonSerializerOptions JsonText = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly HttpClient _client = httpClient ?? SharedClient;
    private readonly bool _validateEgress = httpClient is null;
    private readonly INotificationCredentialStore _credentials = credentials ?? RejectAllNotificationCredentialStore.Instance;

    /// <summary>企业微信 text 消息内容上限（UTF-8 字节）。</summary>
    private const int WeComTextLimitBytes = 2048;

    public async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var channel = node.GetString("channel", "webhook").Trim().ToLowerInvariant();
        if (channel is not ("webhook" or "wecom" or "smtp"))
            throw new InvalidOperationException("output.notify channel must be webhook, wecom or smtp.");

        var message = (context.TryGetValue("message", out var messageInput)
            ? messageInput.Require<string>("message")
            : node.GetString("message", string.Empty)).Trim();
        var subject = node.GetString("subject", "VisionStudio alarm").Trim();
        if (message.Length == 0 && !context.TryGetValue("value", out _))
            throw new InvalidOperationException("output.notify needs a message (connected or configured) or a value input.");

        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 5000), 200, 120_000, "output.notify timeoutMs");
        var retries = node.Parameters?.ContainsKey("retries") == true
            ? ProtocolFraming.RequireRange(node.GetInt("retries", 1), 0, 5, "output.notify retries")
            : node.Parameters?.ContainsKey("retryPolicy") == true
                ? NodeCompletionGuards.RetryAttempts(NodeCompletionGuards.RetryPolicy(node)) - 1
                : 1;
        var retryDelayMs = ProtocolFraming.RequireRange(node.GetInt("retryDelayMs", 500), 0, 10_000, "output.notify retryDelayMs");
        var failOnError = node.GetBool("failOnError", true);
        var maxPayloadBytes = ProtocolFraming.RequireRange(node.GetInt("maxPayloadBytes", 32768), 256, 1_048_576, "output.notify maxPayloadBytes");
        var maxResponseBytes = ProtocolFraming.RequireRange(node.GetInt("maxResponseBytes", 65536), 256, 1_048_576, "output.notify maxResponseBytes");
        var allowPrivateNetwork = node.GetBool("allowPrivateNetwork", false);
        var credentialRef = node.GetString("credentialRef", string.Empty).Trim();
        if (credentialRef.Length > 128)
            throw new InvalidOperationException("output.notify credentialRef must be at most 128 characters.");
        // Stable notification id: retries reuse the same value so the receiver can deduplicate an
        // alert that was delivered even though the HTTP response timed out.
        var explicitNotificationId = (context.TryGetValue("notificationId", out var notificationInput)
            ? notificationInput.Require<string>("notificationId")
            : node.GetString("notificationId", string.Empty)).Trim();
        if (explicitNotificationId.Length > 128 || explicitNotificationId.Any(ch => ch < 33 || ch > 126))
            throw new InvalidOperationException("output.notify notificationId must be at most 128 printable ASCII characters without spaces.");
        var notificationId = explicitNotificationId.Length > 0
            ? explicitNotificationId
            : $"{context.RunId ?? "run"}:{node.Id}:{NotificationHash(subject + "\n" + message)}";
        var deduplicate = node.GetBool("deduplicate", true);
        var credential = await ResolveCredentialAsync(credentialRef, channel, cancellationToken).ConfigureAwait(false);

        var timer = Stopwatch.StartNew();
        var redactor = new NotificationRedactor();
        redactor.AddSecret(credential?.Secret);
        redactor.AddSecret(credential?.User);
        redactor.AddSecret(credential?.Url);
        var attempts = 0;
        var truncated = false;
        var responseTruncated = false;
        var statusCode = 0;
        string? responseBody = null;
        string? failure = null;
        string? failureKind = null;
        var deduplicated = false;
        if (explicitNotificationId.Length > 0 && deduplicate && WasDelivered(explicitNotificationId))
        {
            deduplicated = true;
            failure = null;
        }
        else
        {
        try
        {
            if (channel == "smtp")
            {
                for (var attempt = 1; attempt <= retries + 1; attempt++)
                {
                    attempts = attempt;
                    try
                    {
                        await SendMailAsync(node, credential, subject, message, maxPayloadBytes,
                            allowPrivateNetwork, timeoutMs, notificationId, cancellationToken).ConfigureAwait(false);
                        failure = null; failureKind = null;
                        break;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        failure = $"timeout after {timeoutMs} ms"; failureKind = "timeout";
                    }
                    catch (SmtpException ex)
                    {
                        failureKind = ClassifySmtpFailure(ex);
                        failure = $"SMTP {failureKind}: {ex.Message}";
                        if (!IsRecoverableFailureKind(failureKind)) break;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException)
                    {
                        failure = ex.Message; failureKind = "network";
                    }
                    if (attempt <= retries && retryDelayMs > 0)
                        await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                var url = ResolveWebhookUrl(context, node, credential, credentialRef);
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    throw new InvalidOperationException("output.notify url must be an absolute http or https URL.");
                redactor.AddUri(uri);
                if (credential is null && UrlCarriesInlineCredential(uri)
                    && !node.GetBool("allowInlineUrlCredential", false))
                    throw new InvalidOperationException(
                        "output.notify.inlineUrlCredentialDenied: the webhook URL embeds user-info or a token-like query value. " +
                        "Store it as a server-side credentialRef so the recipe keeps only the credential name; " +
                        "set allowInlineUrlCredential=true only for an audited legacy endpoint.");
                if (_validateEgress)
                    await NetworkEgressPolicy.EnsureAllowedAsync(uri, allowPrivateNetwork, Type, cancellationToken).ConfigureAwait(false);

                var (payload, wasTruncated) = BuildPayload(channel, context, node, subject, message, notificationId);
                truncated = wasTruncated;
                var bytes = Encoding.UTF8.GetByteCount(payload);
                if (bytes > maxPayloadBytes)
                    throw new InvalidOperationException(
                        $"output.notify payload is {bytes} bytes which exceeds maxPayloadBytes={maxPayloadBytes}; shorten the message or raise the limit.");

                for (var attempt = 1; attempt <= retries + 1; attempt++)
                {
                    attempts = attempt;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(timeoutMs);
                    try
                    {
                        using var response = await SendWebhookAsync(uri, payload, allowPrivateNetwork, notificationId, timeout.Token).ConfigureAwait(false);
                        statusCode = (int)response.StatusCode;
                        var (body, wasResponseTruncated) = await ReadBoundedResponseAsync(
                            response.Content, maxResponseBytes, timeout.Token).ConfigureAwait(false);
                        responseTruncated = wasResponseTruncated;
                        responseBody = body.Length > 512 ? body[..512] : body;
                        if (response.IsSuccessStatusCode) { failure = null; break; }

                        // Never echo an arbitrary remote error body: webhook endpoints often
                        // reflect the token, credential-bearing value, or request headers.
                        failure = $"HTTP {statusCode}";
                        failureKind = statusCode is 401 or 403 ? "authentication"
                            : statusCode >= 400 && statusCode < 500 ? "client"
                            : "server";
                        // 4xx 是配置问题（URL/令牌/字段），重试只会把一次错配置刷成 N 次告警。
                        if (statusCode is >= 400 and < 500) break;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        failure = $"timeout after {timeoutMs} ms";
                        failureKind = "timeout";
                    }
                    catch (HttpRequestException ex)
                    {
                        failure = ex.Message;
                        failureKind = "network";
                    }

                    if (attempt <= retries && retryDelayMs > 0)
                        await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failure = ex.Message;
            failureKind = ex is SmtpException smtpException ? ClassifySmtpFailure(smtpException) : "configuration";
        }
        }

        timer.Stop();
        responseBody = redactor.Redact(responseBody);
        failure = redactor.Redact(failure);
        var delivered = failure is null;
        if (delivered && explicitNotificationId.Length > 0) MarkDelivered(explicitNotificationId);
        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("channel", channel), ("delivered", delivered), ("attempts", attempts),
            ("statusCode", statusCode), ("truncated", truncated), ("reason", failure),
            ("failureKind", failureKind), ("retryable", IsRecoverableFailureKind(failureKind)),
            ("credentialRef", credentialRef.Length > 0 ? credentialRef : null),
            ("credentialSource", credential is null ? "workflow" : "server"),
            ("notificationId", notificationId), ("deduplicated", deduplicated),
            ("responseTruncated", responseTruncated), ("maxResponseBytes", maxResponseBytes),
            ("allowPrivateNetwork", allowPrivateNetwork),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["delivered"] = VisionValue.Boolean(delivered),
            ["attempts"] = VisionValue.Integer(attempts),
            ["truncated"] = VisionValue.Boolean(truncated),
            ["deduplicated"] = VisionValue.Boolean(deduplicated),
            ["notificationId"] = VisionValue.String(notificationId),
            ["responseTruncated"] = VisionValue.Boolean(responseTruncated),
            ["failureKind"] = VisionValue.String(failureKind ?? "none"),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (statusCode > 0) outputs["statusCode"] = VisionValue.Integer(statusCode);
        if (responseBody is { Length: > 0 }) outputs["responseBody"] = VisionValue.String(responseBody);

        if (!delivered && failOnError)
            throw new InvalidOperationException($"output.notify failed on channel '{channel}': {failure}");

        return new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["channel"] = channel, ["delivered"] = delivered, ["attempts"] = attempts,
                ["statusCode"] = statusCode, ["truncated"] = truncated, ["reason"] = failure,
                ["failureKind"] = failureKind, ["retryable"] = IsRecoverableFailureKind(failureKind),
                ["notificationId"] = notificationId, ["deduplicated"] = deduplicated, ["responseTruncated"] = responseTruncated,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            });
    }

    private async Task<NotificationCredential?> ResolveCredentialAsync(
        string credentialRef, string channel, CancellationToken cancellationToken)
    {
        if (credentialRef.Length == 0) return null;
        var credential = await _credentials.FindAsync(credentialRef, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"output.notify.credentialMissing: server-side notification credential '{credentialRef}' was not found. " +
                "Create it in the host credential store; secrets must not be embedded in the recipe.");
        if (!string.Equals(credential.Kind, channel, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"output.notify.credentialKindMismatch: credential '{credentialRef}' is for channel '{credential.Kind}', not '{channel}'.");
        return credential;
    }

    private static string ResolveWebhookUrl(
        NodeExecutionContext context, NodeDefinition node, NotificationCredential? credential, string credentialRef)
    {
        var url = credential?.Url?.Trim() ?? string.Empty;
        if (url.Length > 0) return url;
        if (credential is not null)
            throw new InvalidOperationException($"output.notify.credentialMissingUrl: credential '{credentialRef}' has no webhook URL.");
        return (context.TryGetValue("url", out var urlInput)
            ? urlInput.Require<string>("url")
            : node.GetString("url", string.Empty)).Trim();
    }

    private static bool UrlCarriesInlineCredential(Uri uri)
    {
        if (uri.UserInfo.Length > 0) return true;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0) continue;
            var key = Uri.UnescapeDataString(part[..separator]);
            if (key.Equals("key", StringComparison.OrdinalIgnoreCase)
                || key.Equals("token", StringComparison.OrdinalIgnoreCase)
                || key.Equals("access_token", StringComparison.OrdinalIgnoreCase)
                || key.Equals("api_key", StringComparison.OrdinalIgnoreCase)
                || key.Equals("apikey", StringComparison.OrdinalIgnoreCase)
                || key.Equals("secret", StringComparison.OrdinalIgnoreCase)
                || key.Equals("signature", StringComparison.OrdinalIgnoreCase)
                || key.Equals("sig", StringComparison.OrdinalIgnoreCase)
                || key.Equals("password", StringComparison.OrdinalIgnoreCase)
                || key.Equals("auth", StringComparison.OrdinalIgnoreCase)
                || key.Equals("authorization", StringComparison.OrdinalIgnoreCase)
                || key.Equals("webhookkey", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Follows redirects hop by hop. Every hop passes the egress policy again, and a redirect may
    /// not cross hosts: the payload and URL-borne token must not be replayed to another endpoint.
    /// </summary>
    private async Task<HttpResponseMessage> SendWebhookAsync(
        Uri uri, string payload, bool allowPrivateNetwork, string notificationId, CancellationToken cancellationToken)
    {
        var current = uri;
        for (var hop = 0; hop <= 5; hop++)
        {
            if (_validateEgress)
                await NetworkEgressPolicy.EnsureAllowedAsync(current, allowPrivateNetwork, Type, cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, current)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (notificationId.Length > 0) request.Headers.Add("X-Notification-Id", notificationId);
            var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;
            if (hop == 5)
            {
                response.Dispose();
                throw new HttpRequestException("output.notify redirect chain exceeded 5 hops.");
            }

            var location = response.Headers.Location;
            if (location is null)
            {
                response.Dispose();
                throw new HttpRequestException($"output.notify redirect {(int)response.StatusCode} did not include a Location header.");
            }
            if (!location.IsAbsoluteUri) location = new Uri(current, location);
            if (location.Scheme is not ("http" or "https"))
            {
                response.Dispose();
                throw new InvalidOperationException("output.notify redirect target must use http or https.");
            }
            if (!string.Equals(current.Host, location.Host, StringComparison.OrdinalIgnoreCase)
                || current.Port != location.Port)
            {
                response.Dispose();
                throw new InvalidOperationException(
                    $"output.notify.redirectCrossHost: '{current.Host}:{current.Port}' redirected to '{location.Host}:{location.Port}'. " +
                    "A notification payload or URL token must not be replayed to another host.");
            }
            response.Dispose();
            current = location;
        }
        throw new HttpRequestException("output.notify redirect chain exceeded 5 hops.");
    }

    private static (string Payload, bool Truncated) BuildPayload(
        string channel, NodeExecutionContext context, NodeDefinition node, string subject, string message, string notificationId)
    {
        if (channel == "wecom")
        {
            var (content, truncated) = TruncateUtf8(ComposePlainText(subject, message), WeComTextLimitBytes);
            var payload = JsonSerializer.Serialize(new { msgtype = "text", text = new { content } }, JsonText);
            return (payload, truncated);
        }

        object? value = null;
        var valueType = "none";
        if (context.TryGetValue("value", out var valueInput))
        {
            valueType = valueInput.Type.ToString();
            value = valueInput.Value switch
            {
                IVisionImage image => new { image.Width, image.Height },
                IVisionFrameSet frames => new
                {
                    frames.GroupId, frames.TimestampBasis, frames.TriggerSkewUs, frames.WithinTolerance,
                    cameras = frames.Frames.Keys.Order().ToArray()
                },
                _ => valueInput.Value
            };
        }

        var text = ComposePlainText(subject, message);
        var body = JsonSerializer.Serialize(new
        {
            notificationId,
            subject,
            message = text,
            valueType,
            value,
            source = node.GetString("source", string.Empty) is { Length: > 0 } tag ? tag : null,
            timestampUtc = DateTimeOffset.UtcNow
        }, JsonText);
        return (body, false);
    }

    private static string ComposePlainText(string subject, string message)
        => string.IsNullOrWhiteSpace(message) ? subject : $"{subject}\n{message}";

    /// <summary>按 UTF-8 字节截断且不切断字符：中文告警在 2048 字节里只够 600 多字。</summary>
    private static (string Text, bool Truncated) TruncateUtf8(string text, int limitBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= limitBytes) return (text, false);
        var builder = new StringBuilder(text.Length);
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var size = Encoding.UTF8.GetByteCount(rune.ToString());
            if (used + size > limitBytes - 3) break; // 预留 "…" 的空间
            builder.Append(rune.ToString());
            used += size;
        }
        builder.Append('…');
        return (builder.ToString(), true);
    }

    /// <summary>Explicit notification ids delivered by this process; bounded and time-limited.</summary>
    private static readonly ConcurrentDictionary<string, DateTimeOffset> DeliveredNotificationIds = new(StringComparer.Ordinal);
    private const int MaxDeliveredNotificationIds = 2048;
    private static readonly TimeSpan DeliveredNotificationTtl = TimeSpan.FromHours(1);

    private static bool WasDelivered(string notificationId)
    {
        if (!DeliveredNotificationIds.TryGetValue(notificationId, out var deliveredAt)) return false;
        if (DateTimeOffset.UtcNow - deliveredAt <= DeliveredNotificationTtl) return true;
        DeliveredNotificationIds.TryRemove(notificationId, out _);
        return false;
    }

    private static void MarkDelivered(string notificationId)
    {
        var now = DateTimeOffset.UtcNow;
        DeliveredNotificationIds[notificationId] = now;
        if (DeliveredNotificationIds.Count <= MaxDeliveredNotificationIds) return;
        foreach (var pair in DeliveredNotificationIds.OrderBy(item => item.Value).Take(256))
            DeliveredNotificationIds.TryRemove(pair.Key, out _);
    }

    private static string NotificationHash(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();

    /// <summary>Reads at most maxBytes of a response; truncation is observable instead of unbounded buffering.</summary>
    private static async Task<(string Text, bool Truncated)> ReadBoundedResponseAsync(
        HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(maxBytes, 8192));
        var chunk = new byte[8192];
        var truncated = false;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            var take = Math.Min(read, maxBytes - (int)buffer.Length);
            if (take > 0) buffer.Write(chunk, 0, take);
            if (take < read)
            {
                truncated = true;
                break;
            }
        }
        var charset = content.Headers.ContentType?.CharSet?.Trim('"');
        var encoding = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset);
        using var reader = new StreamReader(new MemoryStream(buffer.ToArray()), encoding, detectEncodingFromByteOrderMarks: true);
        return (await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false), truncated);
    }

    /// <summary>
    /// Redacts both configured secrets and credential-shaped content reflected by a remote
    /// endpoint. The outgoing payload is deliberately not changed; only observable failure
    /// and response text passes through this class.
    /// </summary>
    private sealed class NotificationRedactor
    {
        private static readonly Regex CredentialAssignment = new(
            "(?<prefix>[\"']?(?:password|passwd|pwd|token|access[_-]?token|refresh[_-]?token|api[_-]?key|secret|client[_-]?secret|authorization|proxy-authorization|credential|credentials|signature|sig|key)[\"']?\\s*[:=]\\s*)(?<value>\"(?:\\\\.|[^\"\\\\])*\"|'[^']*'|[^\\s&,;]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex AuthorizationValue = new(
            "\\b(?:Bearer|Basic)\\s+[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex UriUserInfo = new(
            "(?<scheme>https?://)[^/\\s@]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);

        public void AddSecret(string? secret)
        {
            if (string.IsNullOrEmpty(secret)) return;
            _secrets.Add(secret);
            _secrets.Add(Uri.UnescapeDataString(secret));
            // A credential containing quotes or backslashes may be reflected JSON-escaped.
            _secrets.Add(JsonSerializer.Serialize(secret)[1..^1]);
        }

        public void AddUri(Uri uri)
        {
            AddSecret(uri.ToString());
            AddSecret(uri.PathAndQuery);
            foreach (var segment in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (segment.Length >= 8) AddSecret(Uri.UnescapeDataString(segment));
            if (uri.UserInfo.Length > 0)
            {
                AddSecret(uri.UserInfo);
                foreach (var part in uri.UserInfo.Split(':', 2)) AddSecret(Uri.UnescapeDataString(part));
            }
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var value = part.Contains('=') ? part[(part.IndexOf('=') + 1)..] : part;
                if (value.Length > 0) AddSecret(Uri.UnescapeDataString(value));
            }
            if (uri.Fragment.Length > 0) AddSecret(Uri.UnescapeDataString(uri.Fragment.TrimStart('#')));
        }

        public string? Redact(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            foreach (var secret in _secrets.OrderByDescending(value => value.Length, Comparer<int>.Default))
                text = text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
            text = AuthorizationValue.Replace(text, "[REDACTED]");
            text = UriUserInfo.Replace(text, "${scheme}[REDACTED]@");
            return CredentialAssignment.Replace(text, match =>
            {
                var value = match.Groups["value"].Value;
                var quoted = value.Length >= 2 && value[0] is '\"' or '\'' && value[^1] == value[0];
                return match.Groups["prefix"].Value + (quoted ? value[..1] + "[REDACTED]" + value[^1..] : "[REDACTED]");
            });
        }
    }

    private static string ClassifySmtpFailure(SmtpException ex)
        => (int)ex.StatusCode is 530 or 534 or 535 ? "authentication"
            : (int)ex.StatusCode is >= 400 and < 500 ? "client"
            : (int)ex.StatusCode is >= 500 and < 600 ? "server"
            : ex.StatusCode is SmtpStatusCode.MailboxBusy or SmtpStatusCode.InsufficientStorage or SmtpStatusCode.SystemStatus
                ? "server" : "smtp";

    private static bool IsRecoverableFailureKind(string? kind)
        => kind is "timeout" or "network" or "server";

    private static async Task SendMailAsync(
        NodeDefinition node, NotificationCredential? credential, string subject, string message, int maxPayloadBytes,
        bool allowPrivateNetwork, int timeoutMs, string notificationId, CancellationToken cancellationToken)
    {
        var host = node.GetString("smtpHost", string.Empty).Trim();
        if (host.Length == 0) throw new InvalidOperationException("output.notify smtpHost is required for the smtp channel.");
        var port = ProtocolFraming.RequireRange(node.GetInt("smtpPort", 587), 1, 65535, "output.notify smtpPort");
        var from = node.GetString("smtpFrom", string.Empty).Trim();
        if (from.Length == 0) throw new InvalidOperationException("output.notify smtpFrom is required for the smtp channel.");
        var recipients = (node.GetString("smtpTo", string.Empty) ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (recipients.Length == 0) throw new InvalidOperationException("output.notify smtpTo is required for the smtp channel.");

        var smtpSsl = node.GetBool("smtpSsl", true);
        if (!smtpSsl && !node.GetBool("allowInsecureSmtp", false))
            throw new InvalidOperationException(
                "output.notify.insecureSmtpDenied: smtpSsl=false is rejected because plaintext SMTP exposes credentials and message content. " +
                "Set allowInsecureSmtp=true only for an audited local relay.");
        await NetworkEgressPolicy.EnsureHostAllowedAsync(host, allowPrivateNetwork, "output.notify", cancellationToken).ConfigureAwait(false);

        var user = credential?.User?.Trim();
        if (string.IsNullOrEmpty(user)) user = node.GetString("smtpUser", string.Empty).Trim();
        var password = credential?.Secret ?? string.Empty;
        if (user.Length > 0 && password.Length == 0)
            throw new InvalidOperationException(
                "output.notify.credentialRequired: authenticated SMTP needs a server-side credentialRef. " +
                "A plaintext smtpPassword is no longer read from the recipe.");
        if (user.Length == 0 && password.Length > 0)
            throw new InvalidOperationException("output.notify.credentialInvalid: the server credential supplies a password but no SMTP user.");

        var bodyBytes = Encoding.UTF8.GetByteCount(message);
        if (bodyBytes > maxPayloadBytes)
            throw new InvalidOperationException(
                $"output.notify mail body is {bodyBytes} bytes which exceeds maxPayloadBytes={maxPayloadBytes}.");

        using var mail = new MailMessage { From = new MailAddress(from), Subject = subject, Body = message };
        if (notificationId.Length > 0) mail.Headers.Add("X-Notification-Id", notificationId);
        foreach (var recipient in recipients) mail.To.Add(new MailAddress(recipient));

        using var client = new SmtpClient(host, port)
        {
            EnableSsl = smtpSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (user.Length > 0)
            client.Credentials = new NetworkCredential(user, password);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
        await client.SendMailAsync(mail, timeout.Token).ConfigureAwait(false);
    }
}
