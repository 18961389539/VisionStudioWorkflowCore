using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenCvSharp;
using ThreeDVec3d = VisionStudio.Algorithms.ThreeD.Vec3d;
using VisionStudio.Algorithms;
using VisionStudio.Algorithms.Contracts;
using VisionStudio.Algorithms.ThreeD;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Spc;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Modules.Metrology;

public sealed class MetrologyApplicationService(
    MetrologyStudyService studies,
    SpcSeriesReader spcReader,
    IEnumerable<ICalibrationPointProvider> calibrationProviders,
    CalibrationWorkspaceService calibrationWorkspace,
    CalibrationAssetStore calibrationAssets,
    CameraIntrinsicAssetStore intrinsicAssets,
    HandEyeCalibrationAssetStore handEyeAssets,
    HandEye3DCalibrationAssetStore handEye3DAssets,
    CalibrationWizardService calibrationWizard,
    IVisionStudioDbFactory dbFactory,
    IWebHostEnvironment environment,
    IConfiguration configuration,
    MetrologyValidator validator)
{
    private static readonly string[] AllowedTemplateExtensions = [".png", ".bmp", ".jpg", ".jpeg", ".tif", ".tiff"];
    private const long MaxTemplateBytes = 64L * 1024 * 1024;

    public Task<IReadOnlyList<MetrologyStudySummary>> ListStudiesAsync(int? limit, CancellationToken ct)
        => studies.ListAsync(limit ?? 100, ct);

    public Task<MetrologyStudy?> GetStudyAsync(string id, CancellationToken ct)
        => studies.GetAsync(id, ct);

    public Task<MetrologyStudy> CreateStudyAsync(MetrologyStudyRequest request, string? actorName, CancellationToken ct)
        => studies.CreateAsync(request, actorName, ct);

    public Task<bool> DeleteStudyAsync(string id, CancellationToken ct)
        => studies.DeleteAsync(id, ct);

    public async Task<object> GetDatasetSamplesAsync(
        string dataset,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int? limit,
        CancellationToken ct)
    {
        var series = await spcReader.ReadSeriesAsync(dataset, from, to, limit ?? 1000, ct);
        var samples = series.Samples
            .Select((point, idx) => new MetrologySample(
                idx + 1,
                point.Value,
                Load: point.RecordKey,
                CaptureId: point.RecordId,
                MeasuredAt: point.Timestamp))
            .ToArray();
        return new
        {
            dataset = series.Dataset,
            sampleCount = samples.Length,
            recordsRead = series.RecordsRead,
            truncated = series.Truncated,
            samples
        };
    }

    public Task<IReadOnlyList<SpcDatasetSummary>> ListSpcDatasetsAsync(int? limit, CancellationToken ct)
        => spcReader.ListDatasetsAsync(limit ?? 200, ct);

    public async Task<SpcAnalysis> AnalyzeSpcSeriesAsync(
        string dataset,
        string? chartType,
        int? subgroupSize,
        string? grouping,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int? limit,
        double? lsl,
        double? usl,
        CancellationToken ct)
    {
        var options = SpcAnalysisOptions.Resolve(chartType, subgroupSize, grouping, lsl, usl);
        var series = await spcReader.ReadSeriesAsync(dataset, from, to, limit ?? 2000, ct);
        return SpcCalculator.Analyze(series, options);
    }

    public async Task<(ThreeDStudyReport? Report, string? Markdown)> GetThreeDStudyReportAsync(
        string id,
        string? format,
        CancellationToken ct)
    {
        var study = await studies.GetAsync(id, ct);
        if (study is null)
            return (null, null);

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

        var markdown = string.Equals(format, "markdown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(format, "md", StringComparison.OrdinalIgnoreCase)
            ? BuildStudyMarkdown(report)
            : null;
        return (report, markdown);
    }

    public async Task<SurfaceHeatmapPayload?> GetThreeDStudyHeatmapAsync(string id, CancellationToken ct)
    {
        var study = await studies.GetAsync(id, ct);
        if (study is null)
            return null;

        var reference = study.ReferenceValue ?? study.Statistics.Mean;
        var tolerance = study.Tolerance ?? Math.Max(0.1, study.Statistics.StandardDeviation * 3.0);
        var measured = new PointCloud3D(study.Samples
            .Select((s, i) => new ThreeDVec3d(i * 1.0, 0, s.Value))
            .ToArray());
        var refCloud = new PointCloud3D(study.Samples
            .Select((s, i) => new ThreeDVec3d(i * 1.0, 0, s.Reference ?? reference))
            .ToArray());

        var result = CadDeviationAnalyzer.CompareToPointCloud(measured, refCloud, tolerance);
        return result.Heatmap;
    }

    public (ThreeDDeviationExportResponse Payload, string? Markdown) BuildThreeDDeviationReport(
        ThreeDDeviationReportRequest request,
        string? format)
    {
        validator.ValidateThreeDDeviationRequest(request);

        var unit = string.IsNullOrWhiteSpace(request.Unit) ? "mm" : request.Unit.Trim();
        var measured = new PointCloud3D(request.MeasuredPoints.Select(p => new ThreeDVec3d(p.X, p.Y, p.Z)).ToArray());
        var reference = new PointCloud3D(request.ReferencePoints.Select(p => new ThreeDVec3d(p.X, p.Y, p.Z)).ToArray());
        var quality = PointCloudQualityAnalyzer.Analyze(measured, reference);
        var deviation = CadDeviationAnalyzer.CompareToPointCloud(
            measured,
            reference,
            request.Tolerance > 0 ? request.Tolerance : 0.5,
            Math.Clamp(request.MaxHeatmapPoints, 10, 50000),
            string.IsNullOrWhiteSpace(request.ColorScale) ? "coolwarm" : request.ColorScale);
        var heightMap = CadDeviationAnalyzer.BuildHeightMap(
            measured,
            request.HeightMapMode,
            request.HeightMapGridResolution,
            request.HeightMapVoidFill,
            unit,
            deviation.SignedDeviations);

        var payload = new ThreeDDeviationExportResponse(
            request.Name.Trim(),
            DateTimeOffset.UtcNow,
            deviation,
            deviation.Heatmap,
            Unit: unit,
            CameraFrame: request.CameraFrame,
            WorkpieceFrame: request.WorkpieceFrame,
            RobotFrame: request.RobotFrame,
            CalibrationId: request.CalibrationId,
            CalibrationVersion: request.CalibrationVersion,
            CadVersion: request.CadVersion,
            PointCloudQuality: quality,
            HeightMap: heightMap);

        var markdown = string.Equals(format, "markdown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(format, "md", StringComparison.OrdinalIgnoreCase)
            ? BuildDeviationMarkdown(payload)
            : null;
        return (payload, markdown);
    }

    public IReadOnlyList<CalibrationProviderDescriptor> ListCalibrationProviders()
        => calibrationProviders.Select(x => x.Descriptor).ToArray();

    public async Task<IReadOnlyList<CalibrationWorkspacePoint>> CaptureCalibrationGridAsync(
        CalibrationGridCaptureRequest request,
        CancellationToken ct)
    {
        var provider = calibrationProviders.FirstOrDefault(x => string.Equals(x.Id, request.ProviderId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiValidationException($"Calibration provider '{request.ProviderId}' is not registered.");
        try
        {
            return await provider.CaptureGridAsync(request, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
        {
            throw new ApiValidationException(ex.Message, ex);
        }
    }

    public CalibrationWorkspaceResult SolveCalibration(CalibrationWorkspaceRequest request)
    {
        try
        {
            return calibrationWorkspace.Solve(request);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
        {
            throw new ApiValidationException(ex.Message, ex);
        }
    }

    public Task<IReadOnlyList<CalibrationAssetDescriptor>> ListCalibrationsAsync(CancellationToken ct)
        => calibrationAssets.ListAsync(ct);

    public Task<CalibrationAssetDescriptor> CreateCalibrationAsync(CreateCalibrationAssetRequest request, CancellationToken ct)
        => calibrationAssets.CreateAsync(request, ct);

    public Task<CalibrationAssetDescriptor?> GetCalibrationAsync(string id, CancellationToken ct)
        => calibrationAssets.GetAsync(id, ct);

    public Task<CalibrationVersionSnapshot> AddCalibrationVersionAsync(string id, SaveCalibrationVersionRequest request, CancellationToken ct)
        => calibrationAssets.AddVersionAsync(id, request, ct);

    public Task<CalibrationVersionSnapshot?> GetCalibrationVersionAsync(string id, int version, CancellationToken ct)
        => calibrationAssets.GetVersionAsync(id, version, ct);

    public Task<CalibrationVersionSnapshot> GetPublishedCalibrationAsync(string id, CancellationToken ct)
        => calibrationAssets.GetPublishedAsync(id, ct);

    public Task<CalibrationAssetDescriptor> PublishCalibrationAsync(string id, int version, string action, CancellationToken ct)
        => calibrationAssets.PublishAsync(id, version, action, ct);

    public Task<IReadOnlyList<CameraIntrinsicAssetDescriptor>> ListCameraIntrinsicsAsync(CancellationToken ct)
        => intrinsicAssets.ListAsync(ct);

    public Task<CameraIntrinsicAssetDescriptor> CreateCameraIntrinsicAsync(CreateCameraIntrinsicAssetFromSessionRequest request, CancellationToken ct)
        => calibrationWizard.CreateIntrinsicAssetAsync(request, ct);

    public Task<CameraIntrinsicAssetDescriptor?> GetCameraIntrinsicAsync(string id, CancellationToken ct)
        => intrinsicAssets.GetAsync(id, ct);

    public Task<CameraIntrinsicVersionSnapshot> AddCameraIntrinsicVersionAsync(string id, SaveCameraIntrinsicVersionFromSessionRequest request, CancellationToken ct)
        => calibrationWizard.AddIntrinsicVersionAsync(id, request, ct);

    public Task<CameraIntrinsicVersionSnapshot?> GetCameraIntrinsicVersionAsync(string id, int version, CancellationToken ct)
        => intrinsicAssets.GetVersionAsync(id, version, ct);

    public Task<CameraIntrinsicVersionSnapshot> GetPublishedCameraIntrinsicAsync(string id, CancellationToken ct)
        => intrinsicAssets.GetPublishedAsync(id, ct);

    public Task<CameraIntrinsicAssetDescriptor> PublishCameraIntrinsicAsync(string id, int version, string action, CancellationToken ct)
        => intrinsicAssets.PublishAsync(id, version, action, ct);

    public CalibrationWizardService Wizard => calibrationWizard;
    public HandEyeCalibrationAssetStore HandEyeAssets => handEyeAssets;
    public HandEye3DCalibrationAssetStore HandEye3DAssets => handEye3DAssets;

    public MatchingAutoTuneHttpResponse RunMatchingAutoTune(MatchingAutoTuneHttpRequest request)
    {
        try
        {
            var (nodeType, profile) = validator.ValidateMatchingRequest(request);
            var path = ResolveTemplatePath(request.TemplatePath!);

            using var source = Cv2.ImRead(path, ImreadModes.Grayscale);
            if (source.Empty())
                throw new ApiValidationException($"Template image '{request.TemplatePath}' could not be decoded as a grayscale image.");

            using var template = Crop(source, request.Roi);

            var tuneRequest = new MatchingAutoTuneRequest(
                AngleStartDeg: request.AngleStartDeg,
                AngleRangeDeg: request.AngleRangeDeg,
                ScaleTolerancePercent: request.ScaleTolerancePercent,
                Metric: request.Metric,
                MinContrast: request.MinContrast,
                CurrentNumLevels: request.CurrentNumLevels,
                CurrentAngleStepDeg: request.CurrentAngleStepDeg,
                Profile: profile,
                LockedParameters: request.LockedParameters,
                Parameters: request.Parameters);

            var autoTuneBackend = AlgorithmPackageRegistry.Default.RequireBackend<IMatchingAutoTuneBackend>(AlgorithmPackageIds.JlVision);
            Cv2.ImEncode(".png", template, out var templatePng);
            var recommendation = BuiltInNodeTypes.Is(nodeType, BuiltInNodeTypes.MatchTemplate)
                ? autoTuneBackend.DetermineNcc(templatePng, tuneRequest)
                : autoTuneBackend.DetermineShape(templatePng, tuneRequest);

            var templateSha = Sha256(template);
            var reportId = Sha256Text($"{MatchingAutoTuneContract.Version}|{nodeType}|{templateSha}|{JsonSerializer.Serialize(request)}")[..16];
            var apply = new Dictionary<string, object?>(recommendation.ToNodeParameters(), StringComparer.OrdinalIgnoreCase)
            {
                ["autoTuneReportId"] = reportId
            };

            return new MatchingAutoTuneHttpResponse(
                nodeType,
                recommendation.PyramidLevels,
                recommendation.AngleStepDeg,
                recommendation.Contrast,
                recommendation.MinContrast,
                recommendation.Optimization,
                recommendation.Inspect,
                recommendation.Warnings,
                recommendation.IgnoredParameters,
                recommendation.Raw,
                apply,
                new MatchingAutoTuneProvenance(
                    MatchingAutoTuneContract.Version,
                    autoTuneBackend.NativeLibraryVersion,
                    templateSha,
                    template.Width,
                    template.Height,
                    DateTimeOffset.Now));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
        {
            throw new ApiValidationException(ex.Message, ex);
        }
    }

    public async Task<IReadOnlyList<OcrTemplateVersionEntity>> ListOcrTemplatesAsync(
        string? templateName,
        bool? activeOnly,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.OcrTemplateVersions.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(templateName))
            query = query.Where(x => x.TemplateName == templateName);
        if (activeOnly == true)
            query = query.Where(x => x.IsActive);

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Version)
            .Take(200)
            .ToListAsync(ct);
    }

    public async Task<OcrTemplateVersionEntity> CreateOcrTemplateAsync(
        CreateOcrTemplateRequest request,
        string? actorName,
        CancellationToken ct)
    {
        var positionsJson = validator.ValidateCreateOcrTemplate(request);
        var actor = !string.IsNullOrWhiteSpace(request.Author)
            ? request.Author.Trim()
            : actorName ?? "system";
        var now = DateTimeOffset.UtcNow;
        var name = request.TemplateName.Trim();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var latestVersion = await db.OcrTemplateVersions
            .Where(x => x.TemplateName == name)
            .Select(x => (int?)x.Version)
            .MaxAsync(ct) ?? 0;

        if (request.Activate)
        {
            await db.OcrTemplateVersions
                .Where(x => x.TemplateName == name && x.IsActive)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
        }

        var entity = new OcrTemplateVersionEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            TemplateName = name,
            Version = latestVersion + 1,
            ExpectedText = request.ExpectedText,
            Charset = request.Charset,
            RegexPattern = request.RegexPattern,
            PositionalPattern = request.PositionalPattern,
            ExpectedPositionsJson = positionsJson,
            MinCharConfidence = Math.Clamp(request.MinCharConfidence, 0.0, 1.0),
            IsActive = request.Activate,
            Author = actor,
            CreatedAt = now
        };

        db.OcrTemplateVersions.Add(entity);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return entity;
    }

    public async Task<(OcrTemplateVersionEntity? Updated, int PreviousVersion)> UpdateOcrTemplateRulesAsync(
        string id,
        UpdateOcrTemplateRulesRequest request,
        string? actorName,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var existing = await db.OcrTemplateVersions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (existing is null)
            return (null, 0);

        var positionsJson = request.ExpectedPositionsJson is null
            ? existing.ExpectedPositionsJson
            : validator.ValidateExpectedPositionsJson(request.ExpectedPositionsJson);

        var actor = !string.IsNullOrWhiteSpace(request.Author)
            ? request.Author.Trim()
            : actorName ?? "system";
        var latestVersion = await db.OcrTemplateVersions
            .Where(x => x.TemplateName == existing.TemplateName)
            .Select(x => (int?)x.Version)
            .MaxAsync(ct) ?? existing.Version;

        if (request.Activate)
        {
            await db.OcrTemplateVersions
                .Where(x => x.TemplateName == existing.TemplateName && x.IsActive)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
        }

        var updated = new OcrTemplateVersionEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            TemplateName = existing.TemplateName,
            Version = latestVersion + 1,
            ExpectedText = request.ExpectedText ?? existing.ExpectedText,
            Charset = request.Charset ?? existing.Charset,
            RegexPattern = request.RegexPattern ?? existing.RegexPattern,
            PositionalPattern = request.PositionalPattern ?? existing.PositionalPattern,
            ExpectedPositionsJson = positionsJson,
            MinCharConfidence = Math.Clamp(request.MinCharConfidence ?? existing.MinCharConfidence, 0.0, 1.0),
            IsActive = request.Activate,
            Author = actor,
            CreatedAt = DateTimeOffset.UtcNow
        };

        db.OcrTemplateVersions.Add(updated);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (updated, existing.Version);
    }

    public async Task<OcrTemplateVersionEntity?> ActivateOcrTemplateAsync(string id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var target = await db.OcrTemplateVersions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (target is null)
            return null;

        await db.OcrTemplateVersions
            .Where(x => x.TemplateName == target.TemplateName && x.IsActive && x.Id != id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);

        await db.OcrTemplateVersions
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, true), ct);

        await tx.CommitAsync(ct);
        target.IsActive = true;
        return target;
    }

    private static Mat Crop(Mat source, MatchingAutoTuneRoi? roi)
    {
        if (roi is null) return source.Clone();
        if (!double.IsFinite(roi.X) || !double.IsFinite(roi.Y) || !double.IsFinite(roi.Width) || !double.IsFinite(roi.Height))
            throw new ApiValidationException("roi values must be finite.");
        if (Math.Abs(roi.AngleDeg) > 1e-9)
            throw new ApiValidationException("roi.angleDeg must be 0; pre-rotate the template into an axis-aligned crop before auto-tuning.");
        if (roi.Width < MatchingAutoTuneContract.MinTemplateSize || roi.Height < MatchingAutoTuneContract.MinTemplateSize)
            throw new ApiValidationException($"roi must be at least {MatchingAutoTuneContract.MinTemplateSize}x{MatchingAutoTuneContract.MinTemplateSize} px.");

        var x = (int)Math.Round(roi.X);
        var y = (int)Math.Round(roi.Y);
        var w = (int)Math.Round(roi.Width);
        var h = (int)Math.Round(roi.Height);
        if (x < 0 || y < 0 || x + w > source.Width || y + h > source.Height)
            throw new ApiValidationException($"roi ({x},{y},{w},{h}) exceeds the {source.Width}x{source.Height} template image.");
        return new Mat(source, new Rect(x, y, w, h)).Clone();
    }

    private string ResolveTemplatePath(string path)
    {
        var candidates = new[]
        {
            Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(environment.ContentRootPath, path)),
            Path.GetFullPath(path)
        };
        var full = candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        if (!File.Exists(full))
            throw new ApiValidationException($"Template image '{path}' was not found.");

        var extension = Path.GetExtension(full).ToLowerInvariant();
        if (!AllowedTemplateExtensions.Contains(extension))
            throw new ApiValidationException($"Template image must be one of {string.Join(", ", AllowedTemplateExtensions)} (got '{extension}').");
        if (new FileInfo(full).Length > MaxTemplateBytes)
            throw new ApiValidationException($"Template image exceeds the {MaxTemplateBytes / (1024 * 1024)} MB limit.");

        var roots = AllowedRoots();
        if (!roots.Any(root => IsUnder(full, root)))
            throw new ApiValidationException(
                "Template path must live under the application, data, media or working directory. " +
                "Configure Matching:AutoTune:AllowedRoots (semicolon separated) to add deployment roots.");

        return full;
    }

    private IReadOnlyList<string> AllowedRoots()
    {
        var roots = new List<string>
        {
            Path.GetFullPath(environment.ContentRootPath),
            Path.GetFullPath(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration)),
            Path.GetFullPath(VisionStudioDataRoot.ResolveMediaRoot(environment.ContentRootPath, configuration["MediaLibrary:RootPath"], configuration)),
            Path.GetFullPath(Directory.GetCurrentDirectory()),
            Path.GetFullPath(AppContext.BaseDirectory)
        };

        var configured = configuration["Matching:AutoTune:AllowedRoots"];
        if (!string.IsNullOrWhiteSpace(configured))
            roots.AddRange(configured.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(Path.IsPathRooted)
                .Select(Path.GetFullPath));

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsUnder(string path, string root)
        => string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
           || path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string Sha256(Mat image)
    {
        Cv2.ImEncode(".png", image, out var bytes);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string Sha256Text(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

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
        sb.AppendLine($"- **Unit**: {report.Unit}");
        sb.AppendLine($"- **Coordinate Frames**: camera=`{report.CameraFrame}`, workpiece=`{report.WorkpieceFrame}`, robot=`{report.RobotFrame}`");
        if (!string.IsNullOrWhiteSpace(report.CalibrationId) || !string.IsNullOrWhiteSpace(report.CalibrationVersion))
            sb.AppendLine($"- **Calibration**: id=`{report.CalibrationId ?? "-"}`, version=`{report.CalibrationVersion ?? "-"}`");
        if (!string.IsNullOrWhiteSpace(report.CadVersion))
            sb.AppendLine($"- **CAD Version**: `{report.CadVersion}`");
        sb.AppendLine($"- **Sample Count**: {d.SampleCount}");
        if (report.PointCloudQuality is { } q)
            sb.AppendLine($"- **Point Cloud Quality**: score={q.QualityScore:0.###}, missingRatio={q.MissingPointRatio:P2}, outlierRatio={q.OutlierRatio:P2}, occlusionRatio={q.OcclusionCoverageRatio:P2}");
        sb.AppendLine($"- **Tolerance**: ±{d.Tolerance:0.####} {report.Unit}");
        sb.AppendLine($"- **Max Deviation**: {d.MaxDeviation:0.######} {report.Unit} (+{d.MaxPositiveDeviation:0.######} / {d.MaxNegativeDeviation:0.######})");
        sb.AppendLine($"- **Mean Abs Deviation**: {d.MeanAbsDeviation:0.######} {report.Unit}");
        sb.AppendLine($"- **RMS Deviation**: {d.RmsDeviation:0.######} {report.Unit}");
        sb.AppendLine($"- **P95 Abs Deviation**: {d.P95AbsDeviation:0.######} {report.Unit}");
        sb.AppendLine($"- **Pass Rate**: {d.PassRate:P2} ({d.WithinToleranceCount}/{d.SampleCount})");
        sb.AppendLine($"- **Passed**: {(d.Passed ? "PASS" : "FAIL")}");
        sb.AppendLine($"- **Heatmap Points**: {report.Heatmap.SampledPointCount}/{report.Heatmap.TotalPointCount} ({report.Heatmap.ColorScale})");
        if (report.HeightMap is { } hm)
            sb.AppendLine($"- **Height Map**: method=`{hm.GenerationMethod}`, grid={hm.GridWidth}x{hm.GridHeight}, resolution={hm.GridResolution:0.####} {hm.Unit}, voidFill=`{hm.VoidFillMethod}`, validCells={hm.ValidCellRatio:P1}");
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
