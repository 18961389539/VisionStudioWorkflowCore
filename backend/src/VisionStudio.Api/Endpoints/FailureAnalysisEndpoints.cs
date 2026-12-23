using System.Security.Claims;
using VisionStudio.Api.Operations;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Endpoints;

public sealed record AnalyzeTraceFailureRequest(
    string? OriginalDisposition = null,
    string? UpdatedDisposition = null);

public static class FailureAnalysisEndpoints
{
    public static IEndpointRouteBuilder MapFailureAnalysisEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/failure-analysis").RequireAuthorization(SecurityPolicies.Engineer);

        api.MapGet("/", (string? direction, string? status, int? take, FailureAnalysisCenterService service) =>
            Results.Ok(service.List(direction, status, take ?? 100)))
            .Produces<IReadOnlyList<FailureAnalysisRecord>>();

        api.MapGet("/{analysisId}", (string analysisId, FailureAnalysisCenterService service) =>
            Results.Ok(service.Get(analysisId)))
            .Produces<FailureAnalysisRecord>();

        api.MapPost("/analyze-trace/{runId}", async (
            string runId,
            AnalyzeTraceFailureRequest? request,
            FailureAnalysisCenterService service,
            CancellationToken ct) =>
            Results.Ok(await service.AnalyzeTraceAsync(
                runId,
                request?.OriginalDisposition ?? "NG",
                request?.UpdatedDisposition ?? "OK",
                ct)))
            .Produces<FailureAnalysisRecord>().RequireEngineer("failureAnalysis.analyze", "failure-analysis");

        api.MapPost("/{analysisId}/verify-dataset", async (
            string analysisId,
            VerifyFailureAnalysisRequest request,
            FailureAnalysisCenterService service,
            CancellationToken ct) =>
            Results.Ok(await service.VerifyOnIndependentDatasetAsync(analysisId, request, ct)))
            .Produces<FailureAnalysisRecord>().RequireEngineer("failureAnalysis.verify", "failure-analysis");

        api.MapPost("/{analysisId}/promote-candidate", async (
            string analysisId,
            PromoteFailureAnalysisCandidateRequest request,
            HttpContext http,
            FailureAnalysisCenterService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.PromoteToCandidateRecipeAsync(analysisId, request, actor, ct));
        }).Produces<FailureAnalysisRecord>().RequireEngineer("failureAnalysis.promote", "failure-analysis");

        return app;
    }
}
