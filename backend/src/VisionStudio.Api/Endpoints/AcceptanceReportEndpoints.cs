using System.Security.Claims;
using VisionStudio.Api.Operations;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Reporting;

namespace VisionStudio.Api.Endpoints;

public static class AcceptanceReportEndpoints
{
    public static IEndpointRouteBuilder MapAcceptanceReportEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/acceptance-reports").RequireAuthorization(SecurityPolicies.Engineer);

        api.MapGet("/", (AcceptanceReportService service) =>
            Results.Ok(service.List()))
            .Produces<IReadOnlyList<AcceptanceReport>>();

        api.MapGet("/{reportId}", (string reportId, AcceptanceReportService service) =>
            Results.Ok(service.Get(reportId)))
            .Produces<AcceptanceReport>();

        api.MapPost("/generate", async (
            GenerateAcceptanceReportRequest request,
            HttpContext http,
            AcceptanceReportService service,
            CancellationToken ct) =>
        {
            var actor = http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name ?? "engineer";
            return Results.Ok(await service.GenerateAsync(request, actor, ct));
        }).Produces<AcceptanceReport>().RequireEngineer("acceptance.generate", "acceptance-report");

        api.MapGet("/{reportId}/export/excel", (string reportId, AcceptanceReportService service) =>
        {
            var report = service.Get(reportId);
            var bytes = AcceptanceExcelExporter.Build(report);
            return Results.File(
                bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"{reportId}.xlsx");
        });

        api.MapGet("/{reportId}/export/pdf", async (string reportId, AcceptanceReportService service, CancellationToken ct) =>
        {
            var bytes = await service.ExportPdfAsync(reportId, ct);
            return Results.File(bytes, "application/pdf", $"{reportId}.pdf");
        });

        api.MapGet("/{reportId}/preview.html", (string reportId, AcceptanceReportService service) =>
        {
            var report = service.Get(reportId);
            return Results.Content(AcceptanceHtmlReportBuilder.Build(report), "text/html; charset=utf-8");
        });

        return app;
    }
}
