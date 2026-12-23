using VisionStudio.Api.Security;
using VisionStudio.Api.Shadow;

namespace VisionStudio.Api.Endpoints;

public static class ShadowEndpoints
{
    public sealed record CreateShadowReviewDatasetRequest(string? StationId, string Name, bool ConfirmedOnly = false);

    public static IEndpointRouteBuilder MapShadowEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/shadow/start", (StartShadowRunRequest request, ShadowRunService shadow) =>
            Results.Ok(shadow.StartShadow(request)))
            .Produces<ShadowValidationReport>()
            .RequireEngineer("shadow.start", "shadow");

        app.MapPost("/api/shadow/stop", (string? stationId, ShadowRunService shadow) =>
            Results.Ok(shadow.StopShadow(stationId)))
            .Produces<ShadowValidationReport>()
            .RequireEngineer("shadow.stop", "shadow");

        app.MapGet("/api/shadow/report", (string? stationId, ShadowRunService shadow) =>
            Results.Ok(shadow.GetReport(stationId)))
            .Produces<ShadowValidationReport>()
            .RequireOperator("shadow.report.read", "shadow");

        app.MapGet("/api/shadow/report/export", (string? stationId, string? format, ShadowRunService shadow) =>
        {
            var report = shadow.GetReport(stationId);
            return string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
                ? Results.Text(report.ExportJson(), "application/json")
                : Results.Text(report.ExportMarkdown(), "text/markdown");
        }).RequireOperator("shadow.report.export", "shadow");

        app.MapGet("/api/shadow/disagreements", (string? stationId, int? take, ShadowRunService shadow) =>
            Results.Ok(shadow.ListDisagreements(stationId, take ?? 500)))
            .Produces<IReadOnlyList<ShadowDisagreementRecord>>()
            .RequireOperator("shadow.disagreements.read", "shadow");

        app.MapPost("/api/shadow/disagreements/{disagreementId}/review", (
                string disagreementId,
                ReviewShadowDisagreementRequest request,
                ShadowRunService shadow) =>
            Results.Ok(shadow.ReviewDisagreement(disagreementId, request)))
            .Produces<ShadowDisagreementRecord>()
            .RequireEngineer("shadow.disagreements.review", "shadow");

        app.MapPost("/api/shadow/disagreements/dataset", async (
                CreateShadowReviewDatasetRequest request,
                ShadowRunService shadow,
                CancellationToken ct) =>
            Results.Ok(await shadow.CreateReviewDatasetAsync(request.StationId, request.Name, ct, request.ConfirmedOnly)))
            .Produces<ValidationDatasetDetail>()
            .RequireEngineer("shadow.disagreements.dataset", "shadow");

        return app;
    }
}
