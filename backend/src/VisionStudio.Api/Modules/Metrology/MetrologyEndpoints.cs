using VisionStudio.Algorithms.ThreeD;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Security;
using VisionStudio.Api.Spc;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Modules.Metrology;

public static class MetrologyEndpoints
{
    public static IEndpointRouteBuilder MapMetrologyEndpoints(this IEndpointRouteBuilder app)
    {
        MapStudyAndSpcEndpoints(app);
        MapThreeDReportEndpoints(app);
        MapCalibrationEndpoints(app);
        MapMatchingEndpoints(app);
        MapOcrTemplateEndpoints(app);
        return app;
    }

    public static void MapStudyAndSpcEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/metrology/studies", async (int? limit, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListStudiesAsync(limit, ct)))
            .Produces<IReadOnlyList<MetrologyStudySummary>>()
            .RequireResultsRead(MetrologyAudit.Read.Action, MetrologyAudit.Read.Resource);

        app.MapGet("/api/metrology/studies/{id}", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var study = await service.GetStudyAsync(id, ct);
            return study is null ? Results.NotFound() : Results.Ok(study);
        }).Produces<MetrologyStudy>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireResultsRead(MetrologyAudit.Read.Action, MetrologyAudit.Read.Resource);

        app.MapPost("/api/metrology/studies", async (
            MetrologyStudyRequest request,
            HttpContext http,
            MetrologyApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, request.Name);
            var study = await service.CreateStudyAsync(request, http.User.Identity?.Name, ct);
            return Results.Created($"/api/metrology/studies/{study.Id}", study);
        }).Produces<MetrologyStudy>(StatusCodes.Status201Created)
          .RequireEngineer(MetrologyAudit.CreateStudy);

        app.MapDelete("/api/metrology/studies/{id}", async (
            string id,
            HttpContext http,
            MetrologyApplicationService service,
            CancellationToken ct) =>
        {
            AuditContext.SetTarget(http, id);
            return await service.DeleteStudyAsync(id, ct) ? Results.NoContent() : Results.NotFound();
        }).Produces(StatusCodes.Status204NoContent)
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer(MetrologyAudit.DeleteStudy);

        app.MapGet("/api/metrology/studies/{id}/report.md", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var study = await service.GetStudyAsync(id, ct);
            if (study is null) return Results.NotFound();
            return Results.Text(MetrologyReportBuilder.BuildMarkdown(study), "text/markdown; charset=utf-8");
        }).RequireResultsRead(MetrologyAudit.Read.Action, MetrologyAudit.Read.Resource);

        app.MapGet("/api/metrology/studies/{id}/report.html", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var study = await service.GetStudyAsync(id, ct);
            if (study is null) return Results.NotFound();
            return Results.Text(MetrologyReportBuilder.BuildHtml(study), "text/html; charset=utf-8");
        }).RequireResultsRead(MetrologyAudit.Read.Action, MetrologyAudit.Read.Resource);

        app.MapGet("/api/metrology/studies/{id}/export.xlsx", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var study = await service.GetStudyAsync(id, ct);
            if (study is null) return Results.NotFound();
            var bytes = MetrologyExcelExporter.Build(study);
            return Results.File(bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                MetrologyStudyService.ReportFileName(study, "xlsx"));
        }).RequireResultsRead(MetrologyAudit.Read.Action, MetrologyAudit.Read.Resource);

        app.MapGet("/api/metrology/studies/{id}/report.pdf", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var study = await service.GetStudyAsync(id, ct);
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
        }).Produces(StatusCodes.Status200OK)
          .ProducesProblem(StatusCodes.Status501NotImplemented)
          .RequireResultsRead(MetrologyAudit.Read.Action, MetrologyAudit.Read.Resource);

        app.MapGet("/api/metrology/datasets/{dataset}/samples", async (
            string dataset,
            DateTimeOffset? from,
            DateTimeOffset? to,
            int? limit,
            MetrologyApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetDatasetSamplesAsync(dataset, from, to, limit, ct)))
            .RequireResultsRead(MetrologyAudit.Read.Action, MetrologyAudit.Read.Resource);

        app.MapGet("/api/spc/datasets", async (int? limit, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListSpcDatasetsAsync(limit, ct)))
            .RequireResultsRead(MetrologyAudit.SpcRead.Action, MetrologyAudit.SpcRead.Resource)
            .Produces<IReadOnlyList<SpcDatasetSummary>>();

        app.MapGet("/api/spc/series", async (
            string dataset,
            string? chartType,
            int? subgroupSize,
            string? grouping,
            DateTimeOffset? from,
            DateTimeOffset? to,
            int? limit,
            double? lsl,
            double? usl,
            MetrologyApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.AnalyzeSpcSeriesAsync(dataset, chartType, subgroupSize, grouping, from, to, limit, lsl, usl, ct)))
            .RequireResultsRead(MetrologyAudit.SpcRead.Action, MetrologyAudit.SpcRead.Resource)
            .Produces<SpcAnalysis>();
    }

    public static void MapThreeDReportEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/metrology/studies/{id}/3d-report", async (
            string id,
            string? format,
            MetrologyApplicationService service,
            CancellationToken ct) =>
        {
            var (report, markdown) = await service.GetThreeDStudyReportAsync(id, format, ct);
            if (report is null) return Results.NotFound();
            return markdown is not null
                ? Results.Text(markdown, "text/markdown; charset=utf-8")
                : Results.Ok(report);
        }).RequireResultsRead(MetrologyAudit.ThreeDRead.Action, MetrologyAudit.ThreeDRead.Resource);

        app.MapGet("/api/metrology/studies/{id}/3d-heatmap", async (
            string id,
            MetrologyApplicationService service,
            CancellationToken ct) =>
        {
            var heatmap = await service.GetThreeDStudyHeatmapAsync(id, ct);
            return heatmap is null ? Results.NotFound() : Results.Ok(heatmap);
        }).Produces<SurfaceHeatmapPayload>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireResultsRead(MetrologyAudit.ThreeDRead.Action, MetrologyAudit.ThreeDRead.Resource);

        app.MapPost("/api/metrology/3d/deviation-report", (
            ThreeDDeviationReportRequest request,
            string? format,
            MetrologyApplicationService service) =>
        {
            var (payload, markdown) = service.BuildThreeDDeviationReport(request, format);
            return markdown is not null
                ? Results.Text(markdown, "text/markdown; charset=utf-8")
                : Results.Ok(payload);
        }).RequireResultsRead(MetrologyAudit.ThreeDExport.Action, MetrologyAudit.ThreeDExport.Resource);
    }

    public static void MapCalibrationEndpoints(IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(string.Empty).RequireAuthorization(MetrologyAuthorization.CalibrationPolicy);

        api.MapGet("/api/calibration/providers", (MetrologyApplicationService service) =>
            Results.Ok(service.ListCalibrationProviders())).Produces<IReadOnlyList<CalibrationProviderDescriptor>>();

        api.MapPost("/api/calibration/capture-grid", async (
            CalibrationGridCaptureRequest request,
            MetrologyApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.CaptureCalibrationGridAsync(request, ct)))
            .RequireEngineer(MetrologyAudit.CalibrationCaptureGrid)
            .Produces<IReadOnlyList<CalibrationWorkspacePoint>>();

        api.MapPost("/api/calibration/solve", (CalibrationWorkspaceRequest request, MetrologyApplicationService service) =>
            Results.Ok(service.SolveCalibration(request)))
            .RequireEngineer(MetrologyAudit.CalibrationSolve)
            .Produces<CalibrationWorkspaceResult>();

        api.MapGet("/api/calibrations", async (MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListCalibrationsAsync(ct)))
            .Produces<IReadOnlyList<CalibrationAssetDescriptor>>();

        api.MapPost("/api/calibrations", async (CreateCalibrationAssetRequest request, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CreateCalibrationAsync(request, ct)))
            .RequireVisionEdit(MetrologyAudit.CalibrationCreate.Action, MetrologyAudit.CalibrationCreate.Resource)
            .WithCriticalAction(CriticalActionCatalog.CalibrationModify)
            .Produces<CalibrationAssetDescriptor>();

        api.MapGet("/api/calibrations/{id}", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var asset = await service.GetCalibrationAsync(id, ct);
            return asset is null ? Results.NotFound() : Results.Ok(asset);
        }).Produces<CalibrationAssetDescriptor>();

        api.MapPost("/api/calibrations/{id}/versions", async (string id, SaveCalibrationVersionRequest request, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.AddCalibrationVersionAsync(id, request, ct)))
            .RequireVisionEdit(MetrologyAudit.CalibrationCreateVersion.Action, MetrologyAudit.CalibrationCreateVersion.Resource)
            .WithCriticalAction(CriticalActionCatalog.CalibrationModify)
            .Produces<CalibrationVersionSnapshot>();

        api.MapGet("/api/calibrations/{id}/versions/{version:int}", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var snapshot = await service.GetCalibrationVersionAsync(id, version, ct);
            return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
        }).Produces<CalibrationVersionSnapshot>();

        api.MapGet("/api/calibrations/{id}/published", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetPublishedCalibrationAsync(id, ct)))
            .Produces<CalibrationVersionSnapshot>();

        api.MapPost("/api/calibrations/{id}/versions/{version:int}/publish", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.PublishCalibrationAsync(id, version, "Publish", ct)))
            .RequireVisionEdit(MetrologyAudit.CalibrationPublish.Action, MetrologyAudit.CalibrationPublish.Resource)
            .WithCriticalAction(CriticalActionCatalog.CalibrationModify)
            .Produces<CalibrationAssetDescriptor>();

        api.MapPost("/api/calibrations/{id}/rollback/{version:int}", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.PublishCalibrationAsync(id, version, "Rollback", ct)))
            .RequireVisionEdit(MetrologyAudit.CalibrationRollback.Action, MetrologyAudit.CalibrationRollback.Resource)
            .WithCriticalAction(CriticalActionCatalog.CalibrationModify)
            .Produces<CalibrationAssetDescriptor>();

        api.MapGet("/api/camera-intrinsics", async (MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListCameraIntrinsicsAsync(ct)))
            .Produces<IReadOnlyList<CameraIntrinsicAssetDescriptor>>();

        api.MapPost("/api/camera-intrinsics", async (CreateCameraIntrinsicAssetFromSessionRequest request, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.CreateCameraIntrinsicAsync(request, ct)))
            .RequireVisionEdit(MetrologyAudit.CalibrationIntrinsicCreate.Action, MetrologyAudit.CalibrationIntrinsicCreate.Resource)
            .WithCriticalAction(CriticalActionCatalog.CalibrationModify)
            .Produces<CameraIntrinsicAssetDescriptor>();

        api.MapGet("/api/camera-intrinsics/{id}", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var asset = await service.GetCameraIntrinsicAsync(id, ct);
            return asset is null ? Results.NotFound() : Results.Ok(asset);
        }).Produces<CameraIntrinsicAssetDescriptor>();

        api.MapPost("/api/camera-intrinsics/{id}/versions", async (string id, SaveCameraIntrinsicVersionFromSessionRequest request, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.AddCameraIntrinsicVersionAsync(id, request, ct)))
            .RequireVisionEdit(MetrologyAudit.CalibrationIntrinsicCreateVersion.Action, MetrologyAudit.CalibrationIntrinsicCreateVersion.Resource)
            .WithCriticalAction(CriticalActionCatalog.CalibrationModify)
            .Produces<CameraIntrinsicVersionSnapshot>();

        api.MapGet("/api/camera-intrinsics/{id}/versions/{version:int}", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var snapshot = await service.GetCameraIntrinsicVersionAsync(id, version, ct);
            return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
        }).Produces<CameraIntrinsicVersionSnapshot>();

        api.MapGet("/api/camera-intrinsics/{id}/published", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetPublishedCameraIntrinsicAsync(id, ct)))
            .Produces<CameraIntrinsicVersionSnapshot>();

        api.MapPost("/api/camera-intrinsics/{id}/versions/{version:int}/publish", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.PublishCameraIntrinsicAsync(id, version, "Publish", ct)))
            .RequireVisionEdit(MetrologyAudit.CalibrationIntrinsicPublish.Action, MetrologyAudit.CalibrationIntrinsicPublish.Resource)
            .WithCriticalAction(CriticalActionCatalog.CalibrationModify)
            .Produces<CameraIntrinsicAssetDescriptor>();

        api.MapPost("/api/camera-intrinsics/{id}/rollback/{version:int}", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.PublishCameraIntrinsicAsync(id, version, "Rollback", ct)))
            .RequireVisionEdit(MetrologyAudit.CalibrationIntrinsicRollback.Action, MetrologyAudit.CalibrationIntrinsicRollback.Resource)
            .WithCriticalAction(CriticalActionCatalog.CalibrationModify)
            .Produces<CameraIntrinsicAssetDescriptor>();

        api.MapPost("/api/calibration/wizard/sessions", (CalibrationWizardCreateRequest request, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.Create(request)); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardCreate);

        api.MapGet("/api/calibration/wizard/sessions/{sessionId}", (string sessionId, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.Get(sessionId)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
        });

        api.MapDelete("/api/calibration/wizard/sessions/{sessionId}", (string sessionId, MetrologyApplicationService service) =>
            service.Wizard.Delete(sessionId) ? Results.Ok(new { deleted = true }) : Results.NotFound())
            .RequireEngineer(MetrologyAudit.CalibrationWizardDelete);

        api.MapPost("/api/calibration/wizard/sessions/{sessionId}/views", (string sessionId, CalibrationWizardAddViewRequest request, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.AddViewJson(sessionId, request)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardAddView);

        api.MapPost("/api/calibration/wizard/sessions/{sessionId}/views/from-image", async (string sessionId, HttpRequest http, MetrologyApplicationService service, CancellationToken ct) =>
        {
            if (!http.HasFormContentType) throw new ApiValidationException("from-image requires multipart/form-data with an image file.");
            var form = await http.ReadFormAsync(ct);
            var file = form.Files.GetFile("image") ?? form.Files.FirstOrDefault()
                ?? throw new ApiValidationException("Upload an image file (form field 'image').");
            await using var stream = file.OpenReadStream();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            var label = form["label"].FirstOrDefault();
            bool? enable = bool.TryParse(form["enable"].FirstOrDefault(), out var e) ? e : null;
            try { return Results.Ok(await service.Wizard.AddViewFromImageAsync(sessionId, ms.ToArray(), label, enable, ct)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardAddViewImage);

        api.MapPost("/api/calibration/wizard/sessions/{sessionId}/views/{index:int}/enabled", (string sessionId, int index, CalibrationWizardSetEnabledRequest request, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.SetEnabled(sessionId, index, request.Enabled)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardSetEnabled);

        api.MapDelete("/api/calibration/wizard/sessions/{sessionId}/views/{index:int}", (string sessionId, int index, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.RemoveView(sessionId, index)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardRemoveView);

        api.MapPost("/api/calibration/wizard/sessions/{sessionId}/calibrate", async (string sessionId, CalibrationWizardSolveRequest? request, MetrologyApplicationService service, CancellationToken ct) =>
        {
            try { return Results.Ok(await service.Wizard.SolveAsync(sessionId, request ?? new CalibrationWizardSolveRequest(), ct)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardCalibrate);

        api.MapGet("/api/calibration/wizard/sessions/{sessionId}/export", (string sessionId, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.Export(sessionId)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            { throw new ApiValidationException(ex.Message, ex); }
        });

        api.MapPost("/api/calibration/wizard/sessions/import", (CalibrationWizardImportRequest request, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.ImportDocument(request)); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardImport);

        api.MapPost("/api/calibration/wizard/sessions/{sessionId}/preview", async (string sessionId, CalibrationWizardPreviewRequest request, MetrologyApplicationService service, CancellationToken ct) =>
        {
            try { return Results.Ok(await service.Wizard.PreviewFromCameraAsync(sessionId, request, ct)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or TimeoutException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardPreview);

        api.MapGet("/api/calibration/wizard/sessions/{sessionId}/hints", (string sessionId, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.Hints(sessionId)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
        });

        api.MapPost("/api/calibration/wizard/sessions/{sessionId}/disable-outliers", (string sessionId, CalibrationWizardDisableOutliersRequest? request, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.DisableOutliers(sessionId, request ?? new CalibrationWizardDisableOutliersRequest())); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardDisableOutliers);

        api.MapPost("/api/calibration/wizard/handeye/solve", async (CalibrationHandEyeSolveRequest request, MetrologyApplicationService service, CancellationToken ct) =>
        {
            try { return Results.Ok(await service.Wizard.SolveHandEyeAsync(request, ct)); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardHandEye);

        api.MapPost("/api/calibration/wizard/handeye/sessions", (HandEyeWizardSaveRequest request, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.SaveHandEyeSession(request)); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardHandEyeSave)
          .Produces<HandEyeWizardSessionDocument>();

        api.MapGet("/api/calibration/wizard/handeye/sessions", (MetrologyApplicationService service) =>
            Results.Ok(service.Wizard.ListHandEyeSessions()));

        api.MapGet("/api/calibration/wizard/handeye/sessions/{sessionId}", (string sessionId, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.GetHandEyeSession(sessionId)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
        }).Produces<HandEyeWizardSessionDocument>();

        api.MapDelete("/api/calibration/wizard/handeye/sessions/{sessionId}", (string sessionId, MetrologyApplicationService service) =>
            service.Wizard.DeleteHandEyeSession(sessionId) ? Results.Ok(new { deleted = true }) : Results.NotFound())
            .RequireEngineer(MetrologyAudit.CalibrationWizardHandEyeDelete);

        api.MapGet("/api/hand-eye-calibrations", async (MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.HandEyeAssets.ListAsync(ct)))
            .Produces<IReadOnlyList<HandEyeCalibrationAssetDescriptor>>();

        api.MapPost("/api/hand-eye-calibrations", async (CreateHandEyeAssetFromSessionRequest request, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.Wizard.CreateHandEyeAssetAsync(request, ct)))
            .RequireEngineer(MetrologyAudit.CalibrationHandEyeAssetCreate)
            .Produces<HandEyeCalibrationAssetDescriptor>();

        api.MapGet("/api/hand-eye-calibrations/{id}", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var asset = await service.HandEyeAssets.GetAsync(id, ct);
            return asset is null ? Results.NotFound() : Results.Ok(asset);
        }).Produces<HandEyeCalibrationAssetDescriptor>();

        api.MapPost("/api/hand-eye-calibrations/{id}/versions", async (string id, SaveHandEyeVersionFromSessionRequest request, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.Wizard.AddHandEyeVersionAsync(id, request, ct)))
            .RequireEngineer(MetrologyAudit.CalibrationHandEyeAssetCreateVersion)
            .Produces<HandEyeCalibrationVersionSnapshot>();

        api.MapGet("/api/hand-eye-calibrations/{id}/versions/{version:int}", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var snapshot = await service.HandEyeAssets.GetVersionAsync(id, version, ct);
            return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
        }).Produces<HandEyeCalibrationVersionSnapshot>();

        api.MapGet("/api/hand-eye-calibrations/{id}/published", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.HandEyeAssets.GetPublishedAsync(id, ct)))
            .Produces<HandEyeCalibrationVersionSnapshot>();

        api.MapPost("/api/hand-eye-calibrations/{id}/versions/{version:int}/publish", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.HandEyeAssets.PublishAsync(id, version, "Publish", ct)))
            .RequireEngineer(MetrologyAudit.CalibrationHandEyeAssetPublish)
            .Produces<HandEyeCalibrationAssetDescriptor>();

        api.MapPost("/api/hand-eye-calibrations/{id}/rollback/{version:int}", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.HandEyeAssets.PublishAsync(id, version, "Rollback", ct)))
            .RequireEngineer(MetrologyAudit.CalibrationHandEyeAssetRollback)
            .Produces<HandEyeCalibrationAssetDescriptor>();

        api.MapPost("/api/calibration/wizard/handeye3d/solve", async (CalibrationHandEye3DSolveRequest request, MetrologyApplicationService service, CancellationToken ct) =>
        {
            try { return Results.Ok(await service.Wizard.SolveHandEye3DAsync(request, ct)); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardHandEye3D);

        api.MapPost("/api/calibration/wizard/handeye3d/sessions", (HandEye3DWizardSaveRequest request, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.SaveHandEye3DSession(request)); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardHandEye3DSave)
          .Produces<HandEye3DWizardSessionDocument>();

        api.MapGet("/api/calibration/wizard/handeye3d/sessions", (MetrologyApplicationService service) =>
            Results.Ok(service.Wizard.ListHandEye3DSessions()));

        api.MapGet("/api/calibration/wizard/handeye3d/sessions/{sessionId}", (string sessionId, MetrologyApplicationService service) =>
        {
            try { return Results.Ok(service.Wizard.GetHandEye3DSession(sessionId)); }
            catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
        }).Produces<HandEye3DWizardSessionDocument>();

        api.MapDelete("/api/calibration/wizard/handeye3d/sessions/{sessionId}", (string sessionId, MetrologyApplicationService service) =>
            service.Wizard.DeleteHandEye3DSession(sessionId) ? Results.Ok(new { deleted = true }) : Results.NotFound())
            .RequireEngineer(MetrologyAudit.CalibrationWizardHandEye3DDelete);

        api.MapGet("/api/hand-eye3d-calibrations", async (MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.HandEye3DAssets.ListAsync(ct)))
            .Produces<IReadOnlyList<HandEye3DCalibrationAssetDescriptor>>();

        api.MapPost("/api/hand-eye3d-calibrations", async (CreateHandEye3DAssetFromSessionRequest request, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.Wizard.CreateHandEye3DAssetAsync(request, ct)))
            .RequireEngineer(MetrologyAudit.CalibrationHandEye3DAssetCreate)
            .Produces<HandEye3DCalibrationAssetDescriptor>();

        api.MapGet("/api/hand-eye3d-calibrations/{id}", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var asset = await service.HandEye3DAssets.GetAsync(id, ct);
            return asset is null ? Results.NotFound() : Results.Ok(asset);
        }).Produces<HandEye3DCalibrationAssetDescriptor>();

        api.MapPost("/api/hand-eye3d-calibrations/{id}/versions", async (string id, SaveHandEye3DVersionFromSessionRequest request, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.Wizard.AddHandEye3DVersionAsync(id, request, ct)))
            .RequireEngineer(MetrologyAudit.CalibrationHandEye3DAssetCreateVersion)
            .Produces<HandEye3DCalibrationVersionSnapshot>();

        api.MapGet("/api/hand-eye3d-calibrations/{id}/versions/{version:int}", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
        {
            var snapshot = await service.HandEye3DAssets.GetVersionAsync(id, version, ct);
            return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
        }).Produces<HandEye3DCalibrationVersionSnapshot>();

        api.MapGet("/api/hand-eye3d-calibrations/{id}/published", async (string id, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.HandEye3DAssets.GetPublishedAsync(id, ct)))
            .Produces<HandEye3DCalibrationVersionSnapshot>();

        api.MapPost("/api/hand-eye3d-calibrations/{id}/versions/{version:int}/publish", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.HandEye3DAssets.PublishAsync(id, version, "Publish", ct)))
            .RequireEngineer(MetrologyAudit.CalibrationHandEye3DAssetPublish)
            .Produces<HandEye3DCalibrationAssetDescriptor>();

        api.MapPost("/api/hand-eye3d-calibrations/{id}/rollback/{version:int}", async (string id, int version, MetrologyApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.HandEye3DAssets.PublishAsync(id, version, "Rollback", ct)))
            .RequireEngineer(MetrologyAudit.CalibrationHandEye3DAssetRollback)
            .Produces<HandEye3DCalibrationAssetDescriptor>();

        api.MapPost("/api/calibration/wizard/dual-camera/solve", async (CalibrationDualCameraSolveRequest request, MetrologyApplicationService service, CancellationToken ct) =>
        {
            try { return Results.Ok(await service.Wizard.SolveDualCameraAsync(request, ct)); }
            catch (Exception ex) when (ex is ApiValidationException) { throw; }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or OpenCvSharp.OpenCVException)
            { throw new ApiValidationException(ex.Message, ex); }
        }).RequireEngineer(MetrologyAudit.CalibrationWizardDualCamera);
    }

    public static void MapMatchingEndpoints(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/matching/auto-tune", (
            MatchingAutoTuneHttpRequest request,
            MetrologyApplicationService service) =>
            Results.Ok(service.RunMatchingAutoTune(request)))
            .Produces<MatchingAutoTuneHttpResponse>()
            .RequireEngineer(MetrologyAudit.MatchingAutoTune);
    }

    public static void MapOcrTemplateEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/ocr/templates", async (
            string? templateName,
            bool? activeOnly,
            MetrologyApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListOcrTemplatesAsync(templateName, activeOnly, ct)))
            .Produces<IReadOnlyList<OcrTemplateVersionEntity>>()
            .RequireAuthorization(MetrologyAuthorization.OcrTemplateReadPolicy);

        app.MapPost("/api/ocr/templates", async (
            CreateOcrTemplateRequest request,
            HttpContext http,
            MetrologyApplicationService service,
            CancellationToken ct) =>
        {
            var entity = await service.CreateOcrTemplateAsync(request, http.User.Identity?.Name, ct);
            AuditContext.SetTarget(http, $"{entity.TemplateName}:v{entity.Version}");
            return Results.Created($"/api/ocr/templates/{entity.Id}", entity);
        }).Produces<OcrTemplateVersionEntity>(StatusCodes.Status201Created)
          .RequireEngineer(MetrologyAudit.OcrTemplateCreate);

        app.MapPut("/api/ocr/templates/{id}/rules", async (
            string id,
            UpdateOcrTemplateRulesRequest request,
            HttpContext http,
            MetrologyApplicationService service,
            CancellationToken ct) =>
        {
            var (updated, prevVersion) = await service.UpdateOcrTemplateRulesAsync(id, request, http.User.Identity?.Name, ct);
            if (updated is null) return Results.NotFound();
            AuditContext.SetTarget(http, $"{updated.TemplateName}:v{prevVersion}->v{updated.Version}");
            return Results.Ok(updated);
        }).Produces<OcrTemplateVersionEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer(MetrologyAudit.OcrTemplateUpdateRules);

        app.MapPost("/api/ocr/templates/{id}/activate", async (
            string id,
            HttpContext http,
            MetrologyApplicationService service,
            CancellationToken ct) =>
        {
            var target = await service.ActivateOcrTemplateAsync(id, ct);
            if (target is null) return Results.NotFound();
            AuditContext.SetTarget(http, $"{target.TemplateName}:v{target.Version}");
            return Results.Ok(target);
        }).Produces<OcrTemplateVersionEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer(MetrologyAudit.OcrTemplateActivate);
    }
}
