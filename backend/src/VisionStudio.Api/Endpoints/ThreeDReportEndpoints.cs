using System.Text;
using VisionStudio.Algorithms.ThreeD;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Endpoints;

public static class ThreeDReportEndpoints
{
    public sealed record Vec3dInput(double X, double Y, double Z);

    public sealed record ThreeDDeviationReportRequest(
        string Name,
        IReadOnlyList<Vec3dInput> MeasuredPoints,
        IReadOnlyList<Vec3dInput> ReferencePoints,
        double Tolerance = 0.5,
        int MaxHeatmapPoints = 2000,
        string ColorScale = "coolwarm");

    public sealed record ThreeDDeviationExportResponse(
        string Name,
        DateTimeOffset GeneratedAt,
        CadDeviationResult Deviation,
        SurfaceHeatmapPayload Heatmap);

    public sealed record ThreeDStudyReport(
        string StudyId,
        string Name,
        string StudyType,
        string QualityGrade,
        string AccuracyClaim,
        int SampleCount,
        double Mean,
        double StandardDeviation,
        double MaxDeviation,
        double RmsDeviation,
        double PassRate,
        MetrologyEquipmentContext Context,
        DateTimeOffset GeneratedAt);

    public static IEndpointRouteBuilder MapThreeDReportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/metrology/studies/{id}/3d-report", async (
            string id,
            string? format,
            MetrologyStudyService service,
            CancellationToken ct) =>
        {
            var study = await service.GetAsync(id, ct);
            if (study is null)
                return Results.NotFound();

            var stats = study.Statistics;
            var reference = study.ReferenceValue ?? stats.Mean;
            var deviations = study.Samples.Select(s => s.Value - reference).ToArray();
            var maxDev = deviations.Length > 0 ? deviations.Max(d => Math.Abs(d)) : 0;
            var rmsDev = deviations.Length > 0 ? Math.Sqrt(deviations.Average(d => d * d)) : 0;
            var tol = study.Tolerance ?? double.PositiveInfinity;
            var passRate = deviations.Length > 0 && double.IsFinite(tol)
                ? (double)deviations.Count(d => Math.Abs(d) <= tol) / deviations.Length
                : 1.0;

            var report = new ThreeDStudyReport(
                study.Id,
                study.Name,
                study.StudyType.ToString(),
                study.QualityGrade.ToString(),
                study.AccuracyClaim,
                study.SampleCount,
                stats.Mean,
                stats.StandardDeviation,
                maxDev,
                rmsDev,
                passRate,
                study.Equipment,
                DateTimeOffset.UtcNow);

            if (string.Equals(format, "markdown", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(format, "md", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Text(BuildStudyMarkdown(report), "text/markdown; charset=utf-8");
            }

            return Results.Ok(report);
        }).RequireResultsRead("metrology.3d.read", "metrology");

        app.MapGet("/api/metrology/studies/{id}/3d-heatmap", async (
            string id,
            MetrologyStudyService service,
            CancellationToken ct) =>
        {
            var study = await service.GetAsync(id, ct);
            if (study is null)
                return Results.NotFound();

            var reference = study.ReferenceValue ?? study.Statistics.Mean;
            var tolerance = study.Tolerance ?? Math.Max(0.1, study.Statistics.StandardDeviation * 3.0);
            var measured = new PointCloud3D(study.Samples
                .Select((s, i) => new Vec3d(i * 1.0, 0, s.Value))
                .ToArray());
            var refCloud = new PointCloud3D(study.Samples
                .Select((s, i) => new Vec3d(i * 1.0, 0, s.Reference ?? reference))
                .ToArray());

            var result = CadDeviationAnalyzer.CompareToPointCloud(measured, refCloud, tolerance);
            return Results.Ok(result.Heatmap);
        }).Produces<SurfaceHeatmapPayload>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireResultsRead("metrology.3d.read", "metrology");

        app.MapPost("/api/metrology/3d/deviation-report", (
            ThreeDDeviationReportRequest request,
            string? format) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
                throw new ApiValidationException("name is required.");
            if (request.MeasuredPoints is null || request.MeasuredPoints.Count == 0)
                throw new ApiValidationException("measuredPoints must contain at least 1 point.");
            if (request.ReferencePoints is null || request.ReferencePoints.Count == 0)
                throw new ApiValidationException("referencePoints must contain at least 1 point.");

            var measured = new PointCloud3D(request.MeasuredPoints.Select(p => new Vec3d(p.X, p.Y, p.Z)).ToArray());
            var reference = new PointCloud3D(request.ReferencePoints.Select(p => new Vec3d(p.X, p.Y, p.Z)).ToArray());
            var deviation = CadDeviationAnalyzer.CompareToPointCloud(
                measured,
                reference,
                request.Tolerance > 0 ? request.Tolerance : 0.5,
                Math.Clamp(request.MaxHeatmapPoints, 10, 50000),
                string.IsNullOrWhiteSpace(request.ColorScale) ? "coolwarm" : request.ColorScale);

            var payload = new ThreeDDeviationExportResponse(
                request.Name.Trim(),
                DateTimeOffset.UtcNow,
                deviation,
                deviation.Heatmap);

            if (string.Equals(format, "markdown", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(format, "md", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Text(BuildDeviationMarkdown(payload), "text/markdown; charset=utf-8");
            }

            return Results.Ok(payload);
        }).RequireResultsRead("metrology.3d.export", "metrology");

        return app;
    }

    private static string BuildStudyMarkdown(ThreeDStudyReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 3D Measurement Report: {report.Name}");
        sb.AppendLine();
        sb.AppendLine($"- **Study ID**: `{report.StudyId}`");
        sb.AppendLine($"- **Study Type**: {report.StudyType}");
        sb.AppendLine($"- **Quality Grade**: {report.QualityGrade}");
        sb.AppendLine($"- **Samples**: {report.SampleCount}");
        sb.AppendLine($"- **Mean**: {report.Mean:0.######}");
        sb.AppendLine($"- **StdDev**: {report.StandardDeviation:0.######}");
        sb.AppendLine($"- **Max Deviation**: {report.MaxDeviation:0.######}");
        sb.AppendLine($"- **RMS Deviation**: {report.RmsDeviation:0.######}");
        sb.AppendLine($"- **Pass Rate**: {report.PassRate:P2}");
        sb.AppendLine($"- **Accuracy Claim**: {report.AccuracyClaim}");
        sb.AppendLine($"- **Generated At**: {report.GeneratedAt:O}");
        return sb.ToString();
    }

    private static string BuildDeviationMarkdown(ThreeDDeviationExportResponse report)
    {
        var d = report.Deviation;
        var sb = new StringBuilder();
        sb.AppendLine($"# 3D CAD Deviation Report: {report.Name}");
        sb.AppendLine();
        sb.AppendLine($"- **Generated At**: {report.GeneratedAt:O}");
        sb.AppendLine($"- **Sample Count**: {d.SampleCount}");
        sb.AppendLine($"- **Tolerance**: ±{d.Tolerance:0.####}");
        sb.AppendLine($"- **Max Deviation**: {d.MaxDeviation:0.######} (+{d.MaxPositiveDeviation:0.######} / {d.MaxNegativeDeviation:0.######})");
        sb.AppendLine($"- **Mean Abs Deviation**: {d.MeanAbsDeviation:0.######}");
        sb.AppendLine($"- **RMS Deviation**: {d.RmsDeviation:0.######}");
        sb.AppendLine($"- **P95 Abs Deviation**: {d.P95AbsDeviation:0.######}");
        sb.AppendLine($"- **Pass Rate**: {d.PassRate:P2} ({d.WithinToleranceCount}/{d.SampleCount})");
        sb.AppendLine($"- **Passed**: {(d.Passed ? "PASS" : "FAIL")}");
        sb.AppendLine($"- **Heatmap Points**: {report.Heatmap.SampledPointCount}/{report.Heatmap.TotalPointCount} ({report.Heatmap.ColorScale})");
        if (d.AnomalyRegions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Anomaly Regions");
            foreach (var region in d.AnomalyRegions)
            {
                sb.AppendLine($"- Region #{region.RegionId}: {region.Polarity}, points={region.PointCount}, maxSigned={region.MaxSignedDeviation:0.######}");
            }
        }
        return sb.ToString();
    }
}
