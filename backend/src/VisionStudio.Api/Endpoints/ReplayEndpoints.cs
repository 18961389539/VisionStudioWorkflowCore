using VisionStudio.Api.Security;

namespace VisionStudio.Api.Endpoints;

public static class ReplayEndpoints
{
    public static IEndpointRouteBuilder MapReplayEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/traces/{runId}/replay/context", async (string runId, OfflineReplayService replay, CancellationToken ct) =>
            Results.Ok(await replay.GetContextAsync(runId, ct)))
            .RequireAuthorization(SecurityPolicies.Engineer).Produces<OfflineReplayContext>();

        app.MapGet("/api/traces/{runId}/replay/input", (string runId, TraceabilityStore traces) =>
        {
            var path = traces.FindReplayInputPath(runId);
            return path is null ? Results.NotFound() : Results.File(path, "image/png");
        }).RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/traces/{runId}/replay", async (string runId, OfflineReplayRequest request, OfflineReplayService replay, CancellationToken ct) =>
        {
            var result = await replay.ExecuteAsync(runId, request, ct);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        }).RequireEngineer("trace.replay.execute", "trace")
            .Produces<OfflineReplayResult>()
            .Produces<OfflineReplayResult>(StatusCodes.Status400BadRequest);

        app.MapGet("/api/traces/{runId}/repro-package", async (string runId, bool? includeLogs, bool? redact, VisionStudio.Api.Diagnostics.FieldReproPackageService repro, CancellationToken ct) =>
        {
            var (bytes, resolvedId) = await repro.CreateAsync(new VisionStudio.Api.Diagnostics.FieldReproPackageRequest(runId, includeLogs ?? true, redact ?? false), ct);
            return Results.File(bytes, "application/zip", $"VisionStudio-Repro-{resolvedId}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip");
        }).RequireEngineer("trace.repro_package", "trace")
            .WithAudit("trace.repro_package", "trace")
            .Produces<byte[]>();

        return app;
    }
}
