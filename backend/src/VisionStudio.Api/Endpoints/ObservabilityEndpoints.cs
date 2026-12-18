using VisionStudio.Api.Security;

namespace VisionStudio.Api.Endpoints;

public static class ObservabilityEndpoints
{
    public static IEndpointRouteBuilder MapObservabilityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/observability/field", async (int? take, FieldObservabilityService field, CancellationToken ct) =>
            Results.Ok(await field.GetAsync(take ?? 100, ct)))
            .Produces<FieldObservabilityReport>()
            .RequireOperator("observability.field", "observability");

        app.MapGet("/api/observability/traces/{runId}", async (string runId, FieldObservabilityService field, CancellationToken ct) =>
            Results.Ok(await field.GetTraceChainAsync(runId, ct)))
            .Produces<ResultTraceChain>()
            .RequireOperator("observability.trace", "observability");

        return app;
    }
}
