using System.Buffers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VisionStudio.Api.Security;

/// <summary>Confirm 模式下校验失败 / Approve 模式缺少批准单时的响应体。</summary>
public sealed record CriticalActionApprovalRequired(
    string ApprovalId,
    string ActionId,
    string Target,
    string Status,
    string Mode,
    string Message,
    string? RequiredConfirmation,
    string ApproverCapability);

/// <summary>
/// 关键操作执法中间件（2026-12-18）。挂在认证/授权之后、端点之前，对带
/// <see cref="CriticalActionMetadata"/> 的端点强制二次确认或二人审批：
///
/// Confirm（X-VS-Critical-Confirm 头）：请求必须回显确认短语（通常是资源 ID），
///   短语由目录的 ConfirmSource 解析——防误触，不防恶意内部人；
/// Approve（X-VS-Approval-Id 头）：先在审批单上落一笔（Pending），另一名同能力者
///   批准后，携带批准单 ID 重发同一请求；载荷 SHA-256 把批准绑定到"批准的那份请求体"，
///   批准后改参数再执行会被摘要校验拒绝；批准单一次性消费，防重放。
///
/// 服务令牌一律不允许执行关键操作（机器账号走人工审批流程没有意义，也不该有此权限）。
/// 所有闸门判定都追加审计事件（critical.*），与端点自身的 WithAudit 事件并存。
/// </summary>
public sealed class CriticalActionMiddleware(
    RequestDelegate next,
    CriticalActionApprovalStore approvals,
    AuditEventStore audit,
    Microsoft.Extensions.Options.IOptions<SecurityOptions> securityOptions,
    IHostEnvironment environment,
    IConfiguration configuration)
{
    public const string ConfirmHeader = "X-VS-Critical-Confirm";
    public const string ApprovalHeader = "X-VS-Approval-Id";

    public async Task InvokeAsync(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata.GetMetadata<CriticalActionMetadata>();
        if (metadata is null || HttpMethods.IsGet(context.Request.Method) ||
            HttpMethods.IsHead(context.Request.Method) || HttpMethods.IsOptions(context.Request.Method))
        {
            await next(context);
            return;
        }
        // Security:Enabled=false 是无认证的调试/测试姿态（每个请求都是隐式管理员，无法区分申请人与审批人，
        // 也无法建立人类会话）。此时若继续要求回显短语或二人审批，所有写接口都会变成不可用；
        // 该姿态的风险由启动边界 Security:AllowDisabledInProduction 显式确认，而不是逐请求闸门。
        if (!securityOptions.Value.Enabled)
        {
            await next(context);
            return;
        }
        // 仅非生产环境的测试宿主可显式关闭闸门：集成测试与 E2E 烟测关注具体业务端点而非
        // 审批流程；审批流程本身由 CriticalActionGateTests 在真实闸门开启状态下覆盖。
        if (!environment.IsProduction() &&
            string.Equals(configuration["Security:TestingBypassCriticalActions"], "true", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var definition = CriticalActionCatalog.Find(metadata.ActionId);
        if (definition is null)
        {
            // 目录登记与端点标注不一致是配置错误：宁可 500 也不放行"看起来有防护"的空洞。
            await WriteProblemAsync(context, StatusCodes.Status500InternalServerError,
                "critical-action-unconfigured", $"Critical action '{metadata.ActionId}' is not registered.");
            return;
        }

        if (context.User.HasClaim(claim => claim.Type == SecurityClaims.ServiceTokenId))
        {
            await audit.RecordAsync(context, new AuditActionMetadata($"critical.{definition.Id}.service-token-denied", "critical-action"), 403);
            await WriteProblemAsync(context, StatusCodes.Status403Forbidden,
                "critical-action-human-only", "Critical actions require a human session; service tokens are not accepted.");
            return;
        }

        var payloadSha256 = await ComputePayloadDigestAsync(context);
        var target = await ResolveTargetAsync(context, definition);
        var username = context.User.Identity?.Name ?? "unknown";

        if (definition.Mode == CriticalActionMode.Confirm)
        {
            var required = ResolveConfirmPhrase(context, definition, target);
            var supplied = context.Request.Headers[ConfirmHeader].FirstOrDefault();
            if (!string.Equals(supplied, required, StringComparison.Ordinal))
            {
                await audit.RecordAsync(context, new AuditActionMetadata($"critical.{definition.Id}.confirm-denied", "critical-action"), 409);
                await WriteProblemAsync(context, StatusCodes.Status409Conflict,
                    "critical-action-confirmation-required",
                    $"This operation requires second confirmation. Send header {ConfirmHeader} with exactly '{required}'.",
                    new CriticalActionApprovalRequired("", definition.Id, target, "ConfirmationRequired",
                        nameof(CriticalActionMode.Confirm), definition.Description, required, definition.Capability));
                return;
            }

            await audit.RecordAsync(context, new AuditActionMetadata($"critical.{definition.Id}.confirmed", "critical-action"), 200);
            await next(context);
            return;
        }

        // Approve 模式。
        var approvalId = context.Request.Headers[ApprovalHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            var summary = $"{context.Request.Method} {context.Request.Path.Value}{context.Request.QueryString.Value}";
            var pending = await approvals.CreatePendingAsync(
                definition.Id, target, payloadSha256, summary, username, FindUserId(context));
            await audit.RecordAsync(context, new AuditActionMetadata($"critical.{definition.Id}.approval-requested", "critical-action"), 202);
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            await context.Response.WriteAsJsonAsync(new CriticalActionApprovalRequired(
                pending.Id, definition.Id, target, pending.Status,
                nameof(CriticalActionMode.Approve), definition.Description, null, definition.Capability));
            return;
        }

        var approval = await approvals.GetAsync(approvalId);
        if (approval is null
            || !string.Equals(approval.ActionId, definition.Id, StringComparison.Ordinal)
            || !string.Equals(approval.Target, target, StringComparison.Ordinal)
            || !string.Equals(approval.PayloadSha256, payloadSha256, StringComparison.OrdinalIgnoreCase))
        {
            // 批准单不存在 / 不是这个动作 / 不是这个目标 / 载荷被改过——一律视为未批准。
            await audit.RecordAsync(context, new AuditActionMetadata($"critical.{definition.Id}.approval-mismatch", "critical-action"), 409);
            await WriteProblemAsync(context, StatusCodes.Status409Conflict,
                "critical-action-approval-mismatch",
                "The approval does not match this request (action, target or payload changed). Request a new approval.");
            return;
        }

        if (!await approvals.TryConsumeAsync(approval.Id, username))
        {
            await audit.RecordAsync(context, new AuditActionMetadata($"critical.{definition.Id}.approval-replay", "critical-action"), 409);
            await WriteProblemAsync(context, StatusCodes.Status409Conflict,
                "critical-action-approval-not-usable",
                $"The approval is not in an executable state (status {approval.Status}); approvals are single-use.");
            return;
        }

        await audit.RecordAsync(context, new AuditActionMetadata($"critical.{definition.Id}.approval-consumed", "critical-action"), 200);
        await next(context);
    }

    /// <summary>
    /// 载荷摘要：方法 + 路径(含查询) + 请求体摘要的 SHA-256。
    /// multipart/form-data 按分段内容摘要（而不是原始字节）——表单边界每次请求都会重新生成，
    /// 原始字节不稳定会导致"批准后同一文件重发却被判载荷不匹配"。
    /// </summary>
    private static async Task<string> ComputePayloadDigestAsync(HttpContext context)
    {
        var request = context.Request;
        using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        combined.AppendData(Encoding.UTF8.GetBytes(request.Method + "\n" + request.Path.Value + request.QueryString.Value + "\n"));

        request.EnableBuffering();
        if (request.ContentLength is not 0)
        {
            if (request.ContentType is not null &&
                request.ContentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
            {
                var mediaType = Microsoft.Net.Http.Headers.MediaTypeHeaderValue.Parse(request.ContentType);
                var boundary = mediaType.Boundary.Value
                    ?? throw new InvalidOperationException("multipart request is missing its boundary.");
                var reader = new Microsoft.AspNetCore.WebUtilities.MultipartReader(boundary, request.Body);
                while (await reader.ReadNextSectionAsync(context.RequestAborted) is { } section)
                {
                    // 摘要只覆盖分段语义内容（name / filename / 内容类型 / 分段字节）：
                    // 原始 multipart 字节含每次变化的 boundary，跨请求不稳定。
                    var dispositionType = "";
                    var partName = "";
                    var partFileName = "";
                    if (Microsoft.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(
                            section.ContentDisposition, out var disposition))
                    {
                        dispositionType = disposition.DispositionType.Value ?? "";
                        partName = disposition.Name.Value ?? "";
                        partFileName = disposition.FileName.Value ?? "";
                    }
                    combined.AppendData(Encoding.UTF8.GetBytes(
                        $"{dispositionType}|{partName}|{partFileName}|{section.ContentType ?? ""}\n"));
                    await HashStreamAsync(combined, section.Body, context.RequestAborted);
                }
            }
            else
            {
                await HashStreamAsync(combined, request.Body, context.RequestAborted);
            }
        }
        request.Body.Position = 0;
        return Convert.ToHexString(combined.GetHashAndReset()).ToLowerInvariant();
    }

    private static async Task HashStreamAsync(IncrementalHash hash, Stream stream, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                hash.AppendData(buffer, 0, read);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string> ResolveTargetAsync(HttpContext context, CriticalActionDefinition definition)
    {
        if (definition.ConfirmSource is null) return definition.Id;
        var separator = definition.ConfirmSource.IndexOf(':');
        if (separator <= 0) return definition.ConfirmSource;
        var kind = definition.ConfirmSource[..separator];
        var key = definition.ConfirmSource[(separator + 1)..];

        if (kind.Equals("route", StringComparison.OrdinalIgnoreCase))
            return context.Request.RouteValues.TryGetValue(key, out var routeValue) ? routeValue?.ToString() ?? "" : "";

        if (kind.Equals("body", StringComparison.OrdinalIgnoreCase))
        {
            context.Request.EnableBuffering();
            if (context.Request.ContentLength is 0 or null) return "";
            try
            {
                using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                        return property.Value.ToString();
            }
            catch (JsonException)
            {
                // 非 JSON 体：目标无法解析，用稳定占位（两次尝试一致即可绑定）。
            }
            finally
            {
                context.Request.Body.Position = 0;
            }
            return "";
        }

        return definition.ConfirmSource;
    }

    private static string ResolveConfirmPhrase(HttpContext context, CriticalActionDefinition definition, string target)
    {
        // 无 ID 可回显的端点（如"新建资产"）退回动作 ID 本身：要求显式键入动作名，
        // 防误触的目的仍然达到，且不同端点共享定义时短语仍然稳定。
        if (definition.ConfirmSource is null || string.IsNullOrWhiteSpace(target)) return definition.Id;
        return target;
    }

    private static string? FindUserId(HttpContext context)
        => context.User.FindFirstValue(ClaimTypes.NameIdentifier);

    private static Task WriteProblemAsync(HttpContext context, int statusCode, string type, string detail,
        CriticalActionApprovalRequired? payload = null)
    {
        var correlationId = VisionStudio.Api.Infrastructure.RequestCorrelation.Get(context);
        var code = type switch
        {
            "critical-action-confirmation-required" => VisionStudio.Api.Infrastructure.ApiErrorCodes.CriticalActionConfirmRequired,
            "critical-action-approval-required" => VisionStudio.Api.Infrastructure.ApiErrorCodes.CriticalActionApprovalRequired,
            "critical-action-human-only" or "critical-action-approval-denied" => VisionStudio.Api.Infrastructure.ApiErrorCodes.CriticalActionDenied,
            _ => VisionStudio.Api.Infrastructure.ApiErrorCodes.FromStatusCode(statusCode)
        };
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        context.Response.Headers[VisionStudio.Api.Infrastructure.RequestCorrelation.HeaderName] = correlationId;
        return context.Response.WriteAsJsonAsync(new
        {
            type,
            title = "Critical action gate",
            status = statusCode,
            detail,
            instance = context.Request.Path.Value,
            code,
            correlationId,
            retryable = false,
            timestamp = DateTimeOffset.UtcNow,
            criticalAction = payload,
        });
    }
}
