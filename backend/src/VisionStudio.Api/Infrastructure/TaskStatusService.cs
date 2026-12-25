using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Infrastructure;

public static class ApiTaskStatuses
{
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
}

public sealed record TaskErrorDto(string Code, string Message, bool Retryable);

public sealed record TaskStatusDto(
    string TaskId,
    string TaskType,
    string Status,
    int Progress,
    string? Message,
    string? Target,
    string? CorrelationId,
    string? IdempotencyKey,
    string? Actor,
    string? DeviceId,
    JsonElement? Result,
    TaskErrorDto? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset UpdatedAt);

public sealed record TaskPageDto(
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<TaskStatusDto> Items);

public sealed class TaskStatusService(IVisionStudioDbFactory dbFactory)
{
    public async Task<string> StartAsync(
        string taskType,
        HttpContext? context,
        string? target = null,
        string? message = null,
        CancellationToken ct = default)
    {
        var taskId = $"tsk-{Guid.NewGuid():N}"[..20];
        var now = DateTimeOffset.UtcNow;
        var correlationId = context is not null ? RequestCorrelation.Get(context) : null;
        var idempotencyKey = context is not null
            ? (IdempotencyContext.Get(context) ?? context.Request.Headers[IdempotencyContext.HeaderName].FirstOrDefault())
            : null;
        var actor = context?.User.Identity?.Name ?? context?.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var deviceId = context?.Request.Headers["X-Device-Id"].FirstOrDefault()
            ?? context?.Request.Headers["X-Station-Id"].FirstOrDefault();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.ApiTasks.Add(new ApiTaskEntity
        {
            TaskId = taskId,
            TaskType = taskType,
            Status = ApiTaskStatuses.Running,
            Progress = 10,
            Message = message,
            Target = target,
            CorrelationId = correlationId,
            IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim(),
            Actor = actor,
            DeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim(),
            CreatedAt = now,
            StartedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync(ct);

        if (context is not null && !context.Response.HasStarted)
            context.Response.Headers["X-Task-Id"] = taskId;

        return taskId;
    }

    public async Task CompleteAsync(
        string taskId,
        object? result = null,
        string? message = null,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.ApiTasks.AsTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
        if (entity is null) return;

        entity.Status = ApiTaskStatuses.Succeeded;
        entity.Progress = 100;
        entity.Message = message ?? entity.Message;
        entity.ResultJson = result is null ? null : JsonSerializer.Serialize(result);
        entity.CompletedAt = now;
        entity.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public async Task FailAsync(
        string taskId,
        string errorCode,
        string errorDetail,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.ApiTasks.AsTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
        if (entity is null) return;

        entity.Status = ApiTaskStatuses.Failed;
        entity.ErrorCode = errorCode;
        entity.ErrorDetail = errorDetail;
        entity.CompletedAt = now;
        entity.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public async Task<TaskStatusDto?> GetAsync(string taskId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.ApiTasks.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
        return entity is null ? null : ToDto(entity);
    }

    public async Task<TaskPageDto> ListAsync(
        int offset = 0,
        int limit = 50,
        string? status = null,
        string? taskType = null,
        string? correlationId = null,
        string? actor = null,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        IQueryable<ApiTaskEntity> query = db.ApiTasks.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(x => x.Status == status.Trim());
        if (!string.IsNullOrWhiteSpace(taskType))
            query = query.Where(x => x.TaskType == taskType.Trim());
        if (!string.IsNullOrWhiteSpace(correlationId))
            query = query.Where(x => x.CorrelationId == correlationId.Trim());
        if (!string.IsNullOrWhiteSpace(actor))
            query = query.Where(x => x.Actor == actor.Trim());

        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, 200);
        var total = await query.CountAsync(ct);
        var entities = await query
            .OrderByDescending(x => x.CreatedAt)
            .Skip(safeOffset)
            .Take(safeLimit)
            .ToListAsync(ct);

        return new TaskPageDto(total, safeOffset, safeLimit, entities.Select(ToDto).ToList());
    }

    public async Task<T> TrackAsync<T>(
        string taskType,
        HttpContext httpContext,
        string? target,
        Func<Task<T>> action,
        CancellationToken ct = default)
    {
        var taskId = await StartAsync(taskType, httpContext, target, ct: ct);
        try
        {
            var result = await action();
            await CompleteAsync(taskId, result, ct: CancellationToken.None);
            return result;
        }
        catch (ApiProblemException ex)
        {
            await FailAsync(taskId, ex.Code, ex.Message, CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            await FailAsync(taskId, ApiErrorCodes.InternalError, ex.Message, CancellationToken.None);
            throw;
        }
    }

    private static TaskStatusDto ToDto(ApiTaskEntity e)
    {
        JsonElement? result = null;
        if (!string.IsNullOrWhiteSpace(e.ResultJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(e.ResultJson);
                result = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // ignore corrupted result JSON
            }
        }

        var error = !string.IsNullOrWhiteSpace(e.ErrorCode)
            ? new TaskErrorDto(e.ErrorCode, e.ErrorDetail ?? string.Empty, false)
            : null;

        return new TaskStatusDto(
            e.TaskId,
            e.TaskType,
            e.Status,
            e.Progress,
            e.Message,
            e.Target,
            e.CorrelationId,
            e.IdempotencyKey,
            e.Actor,
            e.DeviceId,
            result,
            error,
            e.CreatedAt,
            e.StartedAt,
            e.CompletedAt,
            e.UpdatedAt);
    }
}
