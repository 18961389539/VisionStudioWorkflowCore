using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Endpoints;

public static class TaskEndpoints
{
    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/tasks", async (
            int? offset,
            int? limit,
            string? status,
            string? type,
            string? correlationId,
            string? actor,
            TaskStatusService tasks,
            CancellationToken ct) =>
            Results.Ok(await tasks.ListAsync(offset ?? 0, limit ?? 50, status, type, correlationId, actor, ct)))
            .Produces<TaskPageDto>()
            .RequireAuthorization(SecurityPolicies.Operator);

        app.MapGet("/api/tasks/{taskId}", async (
            string taskId,
            TaskStatusService tasks,
            CancellationToken ct) =>
        {
            var task = await tasks.GetAsync(taskId, ct);
            if (task is null)
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Task not found",
                    detail: $"Task '{taskId}' was not found.",
                    extensions: new Dictionary<string, object?> { ["code"] = ApiErrorCodes.TaskNotFound });
            return Results.Ok(task);
        })
            .Produces<TaskStatusDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireAuthorization(SecurityPolicies.Operator);

        return app;
    }
}
