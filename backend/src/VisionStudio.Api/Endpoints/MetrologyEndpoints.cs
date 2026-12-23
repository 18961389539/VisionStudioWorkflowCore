
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Security;
using VisionStudio.Api.Spc;

namespace VisionStudio.Api.Endpoints;

/// <summary>
/// 计量中心接口（2026-12）：一键测量能力验证 + 质量验收报告。
///
/// 权限边界：读取复用 results:read（质量/审计/MES 与追溯同权）；创建与删除属于工程活动，
/// 需要 Engineer 能力并写入审计——验收报告是产品放行依据，不能匿名生成或静默删除。
/// </summary>
public static class MetrologyEndpoints
{
    public static IEndpointRouteBuilder MapMetrologyEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/metrology/studies", async (int? limit, MetrologyStudyService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(limit ?? 100, ct)))
            .Produces<IReadOnlyList<MetrologyStudySummary>>()
            .RequireResultsRead("metrology.read", "metrology");

        app.MapGet("/api/metrology/studies/{id}", async (string id, MetrologyStudyService service, CancellationToken ct) =>
        {
            var study = await service.GetAsync(id, ct);
            return study is null ? Results.NotFound() : Results.Ok(study);
        }).Produces<MetrologyStudy>().Produces(StatusCodes.Status404NotFound)
            .RequireResultsRead("metrology.read", "metrology");

        app.MapPost("/api/metrology/studies", async (MetrologyStudyRequest request, HttpContext http,
            MetrologyStudyService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.Name);
            var study = await service.CreateAsync(request, http.User.Identity?.Name, ct);
            return Results.Created($"/api/metrology/studies/{study.Id}", study);
        }).Produces<MetrologyStudy>(StatusCodes.Status201Created)
            // RequireEngineer 已附加审计（WithAudit），这里不再重复注册同一 action。
            .RequireEngineer("metrology.study.create", "metrology");

        app.MapDelete("/api/metrology/studies/{id}", async (string id, HttpContext http,
            MetrologyStudyService service, CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, id);
            return await service.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound();
        }).Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound)
            .RequireEngineer("metrology.study.delete", "metrology");

        // Markdown：技术追溯与 MES/文档系统直接消费。
        app.MapGet("/api/metrology/studies/{id}/report.md", async (string id, MetrologyStudyService service, CancellationToken ct) =>
        {
            var study = await service.GetAsync(id, ct);
            if (study is null) return Results.NotFound();
            return Results.Text(MetrologyReportBuilder.BuildMarkdown(study), "text/markdown; charset=utf-8");
        }).RequireResultsRead("metrology.read", "metrology");

        // HTML：打印就绪（A4 分页），浏览器“打印 → 另存为 PDF”即得到可交付 PDF。
        app.MapGet("/api/metrology/studies/{id}/report.html", async (string id, MetrologyStudyService service, CancellationToken ct) =>
        {
            var study = await service.GetAsync(id, ct);
            if (study is null) return Results.NotFound();
            return Results.Text(MetrologyReportBuilder.BuildHtml(study), "text/html; charset=utf-8");
        }).RequireResultsRead("metrology.read", "metrology");

        app.MapGet("/api/metrology/studies/{id}/export.xlsx", async (string id, MetrologyStudyService service, CancellationToken ct) =>
        {
            var study = await service.GetAsync(id, ct);
            if (study is null) return Results.NotFound();
            var bytes = MetrologyExcelExporter.Build(study);
            return Results.File(bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                MetrologyStudyService.ReportFileName(study, "xlsx"));
        }).RequireResultsRead("metrology.read", "metrology");

        // 真正的 PDF：把打印就绪 HTML 交给本机 Edge/Chrome 无头打印（中文由系统字体渲染）。
        // 未安装浏览器时返回 501 明确说明，绝不返回 HTML 冒充 PDF。
        app.MapGet("/api/metrology/studies/{id}/report.pdf", async (string id, MetrologyStudyService service, CancellationToken ct) =>
        {
            var study = await service.GetAsync(id, ct);
            if (study is null) return Results.NotFound();
            try
            {
                var bytes = await MetrologyPdfExporter.BuildAsync(study, ct);
                return Results.File(bytes, "application/pdf", MetrologyStudyService.ReportFileName(study, "pdf"));
            }
            catch (InvalidOperationException exception)
            {
                return Results.Problem(statusCode: StatusCodes.Status501NotImplemented,
                    title: "PDF export is unavailable on this host.",
                    detail: exception.Message);
            }
        }).Produces(StatusCodes.Status200OK).ProducesProblem(StatusCodes.Status501NotImplemented)
            .RequireResultsRead("metrology.read", "metrology");

        app.MapGet("/api/metrology/datasets/{dataset}/samples", async (
            string dataset, DateTimeOffset? from, DateTimeOffset? to, int? limit,
            SpcSeriesReader seriesReader, CancellationToken ct) =>
        {
            var series = await seriesReader.ReadSeriesAsync(dataset, from, to, limit ?? 1000, ct);
            var samples = series.Samples
                .Select((point, idx) => new MetrologySample(
                    idx + 1,
                    point.Value,
                    Load: point.RecordKey,
                    CaptureId: point.RecordId,
                    MeasuredAt: point.Timestamp))
                .ToArray();
            return Results.Ok(new
            {
                dataset = series.Dataset,
                sampleCount = samples.Length,
                recordsRead = series.RecordsRead,
                truncated = series.Truncated,
                samples
            });
        }).RequireResultsRead("metrology.read", "metrology");

        return app;
    }
}