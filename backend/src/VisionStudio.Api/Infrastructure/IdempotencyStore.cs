using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Infrastructure;

public sealed class ApiContractOptions
{
    /// <summary>
    /// 渐进式幂等开关：false（默认）时仅在携带 Idempotency-Key 时执行幂等校验与重放；
    /// true 时对标记为强制幂等的生产控制与敏感写接口要求必须携带 Idempotency-Key（否则返回 428）。
    /// </summary>
    public bool RequireIdempotencyKey { get; set; }
    public int IdempotencyTtlHours { get; set; } = 24;
}

public sealed record IdempotencyMetadata(bool RequiredOnStrictMode = true);

public static class IdempotencyContext
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeaderName = "X-Idempotent-Replayed";
    private const string ItemKey = "VisionStudio.IdempotencyKey";

    public static void Set(HttpContext context, string? key)
    {
        if (!string.IsNullOrWhiteSpace(key))
            context.Items[ItemKey] = key;
    }

    public static string? Get(HttpContext context)
        => context.Items.TryGetValue(ItemKey, out var value) ? value as string : null;
}

public enum IdempotencyBeginOutcomeKind
{
    Acquired,
    Replay,
    InProgress,
    Conflict
}

public sealed record IdempotencyBeginOutcome(
    IdempotencyBeginOutcomeKind Kind,
    int? ResponseStatus = null,
    string? ResponseContentType = null,
    string? ResponseBody = null);

public sealed class IdempotencyStore(
    IVisionStudioDbFactory dbFactory,
    IOptions<ApiContractOptions> options)
{
    public async Task<IdempotencyBeginOutcome> TryBeginAsync(
        string scope,
        string key,
        string? actorId,
        string requestSha256,
        string? correlationId,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var ttlHours = Math.Clamp(options.Value.IdempotencyTtlHours, 1, 24 * 30);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var existing = await db.IdempotencyRecords
            .AsTracking()
            .FirstOrDefaultAsync(x => x.Scope == scope && x.IdempotencyKey == key, ct);

        if (existing is not null)
        {
            if (existing.ExpiresAt <= now)
            {
                db.IdempotencyRecords.Remove(existing);
                await db.SaveChangesAsync(ct);
            }
            else if (!string.Equals(existing.RequestSha256, requestSha256, StringComparison.Ordinal))
            {
                return new IdempotencyBeginOutcome(IdempotencyBeginOutcomeKind.Conflict);
            }
            else if (string.Equals(existing.Status, "InProgress", StringComparison.Ordinal))
            {
                return new IdempotencyBeginOutcome(IdempotencyBeginOutcomeKind.InProgress);
            }
            else
            {
                return new IdempotencyBeginOutcome(
                    IdempotencyBeginOutcomeKind.Replay,
                    existing.ResponseStatus ?? StatusCodes.Status200OK,
                    existing.ResponseContentType,
                    existing.ResponseBody);
            }
        }

        db.IdempotencyRecords.Add(new IdempotencyRecordEntity
        {
            Scope = scope,
            IdempotencyKey = key,
            ActorId = actorId,
            RequestSha256 = requestSha256,
            Status = "InProgress",
            CorrelationId = correlationId,
            CreatedAt = now,
            ExpiresAt = now.AddHours(ttlHours)
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new IdempotencyBeginOutcome(IdempotencyBeginOutcomeKind.Acquired);
    }

    public async Task CompleteAsync(
        string scope,
        string key,
        int statusCode,
        string? contentType,
        string? body,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var record = await db.IdempotencyRecords
            .AsTracking()
            .FirstOrDefaultAsync(x => x.Scope == scope && x.IdempotencyKey == key, ct);
        if (record is null) return;

        record.Status = "Completed";
        record.ResponseStatus = statusCode;
        record.ResponseContentType = contentType;
        record.ResponseBody = body;
        await db.SaveChangesAsync(ct);
    }

    public async Task AbandonAsync(string scope, string key, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var record = await db.IdempotencyRecords
            .AsTracking()
            .FirstOrDefaultAsync(x => x.Scope == scope && x.IdempotencyKey == key, ct);
        if (record is not null && string.Equals(record.Status, "InProgress", StringComparison.Ordinal))
        {
            db.IdempotencyRecords.Remove(record);
            await db.SaveChangesAsync(ct);
        }
    }
}

public sealed class IdempotencyEndpointFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        var metadata = httpContext.GetEndpoint()?.Metadata.GetMetadata<IdempotencyMetadata>();
        if (metadata is null)
            return await next(context);

        var rawKey = httpContext.Request.Headers[IdempotencyContext.HeaderName].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            var options = httpContext.RequestServices.GetService<IOptions<ApiContractOptions>>()?.Value;
            if (options?.RequireIdempotencyKey == true && metadata.RequiredOnStrictMode)
            {
                throw new ApiPreconditionRequiredException(
                    $"The '{IdempotencyContext.HeaderName}' header is required for this operation.",
                    ApiErrorCodes.IdempotencyKeyRequired);
            }
            return await next(context);
        }

        var key = rawKey.Trim();
        if (key.Length > 256 || !IsValidKey(key))
        {
            throw new ApiProblemExceptionImpl(
                StatusCodes.Status400BadRequest,
                "Invalid idempotency key",
                $"'{IdempotencyContext.HeaderName}' must be 1..256 printable ASCII characters.",
                ApiErrorCodes.IdempotencyKeyInvalid);
        }

        IdempotencyContext.Set(httpContext, key);
        var store = httpContext.RequestServices.GetRequiredService<IdempotencyStore>();
        var scope = BuildScope(httpContext.Request);
        var requestHash = await ComputeRequestHashAsync(httpContext);
        var actorId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? httpContext.User.Identity?.Name;
        var correlationId = RequestCorrelation.Get(httpContext);

        var outcome = await store.TryBeginAsync(scope, key, actorId, requestHash, correlationId, httpContext.RequestAborted);
        switch (outcome.Kind)
        {
            case IdempotencyBeginOutcomeKind.Conflict:
                throw new ApiIdempotencyConflictException(
                    $"Idempotency-Key '{key}' was already used with a different request payload or target.");
            case IdempotencyBeginOutcomeKind.InProgress:
                throw new ApiIdempotencyInProgressException(
                    $"A request with Idempotency-Key '{key}' is currently in progress. Retry shortly.");
            case IdempotencyBeginOutcomeKind.Replay:
                httpContext.Response.Headers[IdempotencyContext.ReplayedHeaderName] = "true";
                httpContext.Response.StatusCode = outcome.ResponseStatus ?? StatusCodes.Status200OK;
                if (!string.IsNullOrEmpty(outcome.ResponseBody))
                {
                    httpContext.Response.ContentType = outcome.ResponseContentType ?? "application/json; charset=utf-8";
                    await httpContext.Response.WriteAsync(outcome.ResponseBody, httpContext.RequestAborted);
                }
                return Results.Empty;
        }

        var originalBody = httpContext.Response.Body;
        using var buffer = new MemoryStream();
        httpContext.Response.Body = buffer;

        try
        {
            var result = await next(context);
            if (!httpContext.Response.HasStarted)
            {
                if (result is IResult endpointResult)
                    await endpointResult.ExecuteAsync(httpContext);
                else if (result is not null)
                    await httpContext.Response.WriteAsJsonAsync(result, httpContext.RequestAborted);
            }

            buffer.Position = 0;
            var bodyText = buffer.Length > 0
                ? Encoding.UTF8.GetString(buffer.ToArray())
                : null;

            var statusCode = httpContext.Response.StatusCode;
            if (statusCode < 500)
            {
                await store.CompleteAsync(
                    scope,
                    key,
                    statusCode,
                    httpContext.Response.ContentType,
                    bodyText,
                    CancellationToken.None);
            }
            else
            {
                await store.AbandonAsync(scope, key, CancellationToken.None);
            }

            buffer.Position = 0;
            await buffer.CopyToAsync(originalBody, httpContext.RequestAborted);
            return Results.Empty;
        }
        catch
        {
            await store.AbandonAsync(scope, key, CancellationToken.None);
            throw;
        }
        finally
        {
            httpContext.Response.Body = originalBody;
        }
    }

    private static bool IsValidKey(string key)
    {
        foreach (var ch in key)
        {
            if (ch < 0x21 || ch > 0x7E)
                return false;
        }
        return true;
    }

    private static string BuildScope(HttpRequest request)
    {
        var path = request.Path.Value ?? "/";
        if (path.StartsWith("/api/v1/", StringComparison.OrdinalIgnoreCase))
            path = "/api/" + path[8..];
        return $"{request.Method.ToUpperInvariant()}:{path}";
    }

    private static async Task<string> ComputeRequestHashAsync(HttpContext context)
    {
        var request = context.Request;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{BuildScope(request)}{request.QueryString.Value}\n"));
        request.EnableBuffering();
        if (request.Body.CanSeek)
            request.Body.Position = 0;
        if (request.ContentLength is not 0)
        {
            var buffer = new byte[16384];
            int read;
            while ((read = await request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
                hash.AppendData(buffer, 0, read);
            request.Body.Position = 0;
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private sealed class ApiProblemExceptionImpl(int statusCode, string title, string detail, string code)
        : ApiProblemException(statusCode, title, detail, code);
}

public static class IdempotencyEndpointExtensions
{
    public static RouteHandlerBuilder WithIdempotency(this RouteHandlerBuilder builder, bool requiredOnStrictMode = true)
    {
        builder.WithMetadata(new IdempotencyMetadata(requiredOnStrictMode));
        builder.AddEndpointFilter<IdempotencyEndpointFilter>();
        return builder;
    }
}
