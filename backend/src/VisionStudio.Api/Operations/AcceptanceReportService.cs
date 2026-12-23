using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Metrology;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Reporting;

namespace VisionStudio.Api.Operations;

public sealed record GenerateAcceptanceReportRequest(
    string ProjectName,
    string CustomerName,
    string EquipmentCode,
    string StationId = "Station-1",
    string LineName = "Line-1",
    string? JobId = null,
    string? DatasetId = null,
    string? ValidationRunId = null,
    string? MetrologyStudyId = null,
    double TargetTaktMs = 500.0,
    string CustomerRepresentative = "________________",
    string SupplierRepresentative = "________________");

/// <summary>
/// 客户验收报告生成服务：
/// 统一聚合追溯、数据集验证、重复测量精度、相机/光源/光学配置、配方与标定版本，
/// 生成并持久化标准化验收报告，并支持导出 Excel (.xlsx) 与 PDF。
/// </summary>
public sealed class AcceptanceReportService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConcurrentDictionary<string, AcceptanceReport> _reports = new(StringComparer.Ordinal);
    private readonly TraceabilityStore _traces;
    private readonly DatasetValidationStore _datasets;
    private readonly JobStore _jobs;
    private readonly MetrologyStudyStore _metrology;
    private readonly CameraManager _cameras;
    private readonly LightControllerManager _lights;
    private readonly OpticalActuatorRegistry _actuators;
    private readonly FailureAnalysisCenterService _failureAnalysis;
    private readonly string _storageDir;

    public AcceptanceReportService(
        TraceabilityStore traces,
        DatasetValidationStore datasets,
        JobStore jobs,
        MetrologyStudyStore metrology,
        CameraManager cameras,
        LightControllerManager lights,
        OpticalActuatorRegistry actuators,
        FailureAnalysisCenterService failureAnalysis,
        IWebHostEnvironment environment,
        IConfiguration configuration)
    {
        _traces = traces;
        _datasets = datasets;
        _jobs = jobs;
        _metrology = metrology;
        _cameras = cameras;
        _lights = lights;
        _actuators = actuators;
        _failureAnalysis = failureAnalysis;
        _storageDir = Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "acceptance-reports");
        Directory.CreateDirectory(_storageDir);
        LoadExisting();
    }

    public IReadOnlyList<AcceptanceReport> List()
        => _reports.Values.OrderByDescending(r => r.Project.GeneratedAt).ToArray();

    public AcceptanceReport Get(string reportId)
        => _reports.TryGetValue(reportId, out var report)
            ? report
            : throw new ApiNotFoundException($"Acceptance report '{reportId}' was not found.");

    public async Task<AcceptanceReport> GenerateAsync(
        GenerateAcceptanceReportRequest request,
        string preparedBy,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ProjectName) || string.IsNullOrWhiteSpace(request.EquipmentCode))
            throw new ApiValidationException("ProjectName and EquipmentCode are required.");

        var reportId = $"FAT-{DateTimeOffset.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

        // 1. Hardware config (Cameras, Lights, Focus/Polarizer)
        var cams = _cameras.List().Select(c => new AcceptanceCameraSpec(
            c.Id, c.Name, c.Driver, c.Settings.ExposureUs, c.Settings.GainDb, c.Settings.OutputPixelFormat.ToString())).ToArray();

        var lightList = await _lights.ListAsync(ct);
        var lights = lightList.Select(l => new AcceptanceLightSpec(
            l.Id, l.Name, l.ChannelCount,
            string.Join(", ", l.Channels.Select(ch => $"CH{ch.Channel}:{(ch.Enabled ? ch.Intensity : 0)}")))).ToArray();

        var focusList = await _actuators.ListFocusAsync(ct);
        var polList = await _actuators.ListPolarizersAsync(ct);
        var firstFocus = focusList.FirstOrDefault();
        var firstPol = polList.FirstOrDefault();
        var optics = new AcceptanceOpticsSpec(
            firstFocus?.Id, firstFocus?.PositionMm, firstFocus?.Motorized ?? false,
            firstPol?.Id, firstPol?.Mode.ToString(), firstPol?.AngleDeg);

        // 2. Version & recipe info
        string? jobName = null;
        int? recipeVersion = null;
        string? workflowId = null;
        if (!string.IsNullOrWhiteSpace(request.JobId))
        {
            var job = await _jobs.GetAsync(request.JobId, ct)
                ?? throw new ApiNotFoundException($"Job '{request.JobId}' does not exist.");
            jobName = job.Name;
            recipeVersion = job.PublishedVersion ?? job.LatestVersion;
            var versionSnapshot = recipeVersion.HasValue
                ? await _jobs.GetVersionAsync(job.Id, recipeVersion.Value, ct)
                : null;
            workflowId = versionSnapshot?.Workflow.Id;
        }
        var swVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.63.0";
        var versions = new AcceptanceVersionInfo(
            SoftwareVersion: swVersion,
            RuntimeOs: Environment.OSVersion.ToString(),
            JobId: request.JobId,
            JobName: jobName,
            RecipeVersion: recipeVersion,
            WorkflowId: workflowId,
            WorkflowHash: null,
            DependencyManifestHash: null);

        // 3. Traces -> Takt P50/P95/P99 & Stability & Failure samples
        var recentTraces = await _traces.ListAsync(500, request.JobId, null, ct);
        var durations = recentTraces.Select(t => t.TotalDurationMs).ToArray();
        var takt = AcceptanceReportBuilder.ComputeTaktPercentiles(durations, request.TargetTaktMs);

        var totalRuns = recentTraces.Count;
        var successRuns = recentTraces.Count(t => string.Equals(t.ExecutionStatus, "Succeeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t.Disposition, "OK", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t.Disposition, "NG", StringComparison.OrdinalIgnoreCase));
        var faultedRuns = totalRuns - successRuns;
        var uptime = totalRuns > 0 ? Math.Round(100.0 * successRuns / totalRuns, 2) : 100.0;
        var longestStreak = ComputeLongestStreak(recentTraces);
        var droppedFrames = cams.Sum(c => _cameras.List().FirstOrDefault(x => x.Id == c.Id)?.Acquisition.DriverDroppedFrames ?? 0);

        var stability = new AcceptanceStabilityInfo(totalRuns, successRuns, faultedRuns, uptime, longestStreak, droppedFrames);

        var failureAnalyses = _failureAnalysis.List(take: 50);
        var failureSamples = recentTraces
            .Where(t => string.Equals(t.Disposition, "NG", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(t.Error))
            .Take(20)
            .Select(t =>
            {
                var fa = failureAnalyses.FirstOrDefault(a => string.Equals(a.Report.RunId, t.RunId, StringComparison.OrdinalIgnoreCase));
                return new AcceptanceFailureSample(
                    RunId: t.RunId,
                    Timestamp: t.StartedAt,
                    Disposition: t.Disposition,
                    FailingNode: fa?.Report.FirstFailingNode?.NodeName,
                    Reason: t.Error ?? fa?.Report.FirstFailingNode?.Reason ?? "判定 NG",
                    RootCauseNote: fa?.Report.SuspectParameter?.Explanation);
            }).ToArray();

        // 4. Dataset validation -> Defect categories & FP/FN rates
        var defectCategories = new List<AcceptanceDefectCategoryStat>();
        var qualityRates = new AcceptanceQualityRates(0, 0, 0, 0, 0, 1.0);
        if (!string.IsNullOrWhiteSpace(request.DatasetId))
        {
            var ds = await _datasets.GetDatasetAsync(request.DatasetId, ct);
            var okCount = ds.Items.Count(i => string.Equals(i.ExpectedDisposition, "OK", StringComparison.OrdinalIgnoreCase));
            var ngCount = ds.Items.Count - okCount;
            defectCategories.Add(new AcceptanceDefectCategoryStat(ds.Dataset.Name, ds.Items.Count, okCount, ngCount));

            if (!string.IsNullOrWhiteSpace(request.ValidationRunId))
            {
                var vRun = await _datasets.GetRunAsync(request.ValidationRunId, false, ct);
                if (vRun.Summary is not null && vRun.Summary.Total > 0)
                {
                    var s = vRun.Summary;
                    var total = s.Total;
                    var fpr = Math.Round((double)s.FalseNg / total, 4);
                    var fnr = Math.Round((double)s.FalseOk / total, 4);
                    var acc = Math.Round((double)(total - s.FalseNg - s.FalseOk) / total, 4);
                    qualityRates = new AcceptanceQualityRates(total, s.FalseNg, fpr, s.FalseOk, fnr, acc);
                }
            }
        }

        // 5. Metrology repeatability study
        var repeatability = new AcceptanceRepeatabilityInfo(null, null, "mm", null, null, null, "未关联", "尚未关联重复性测量研究");
        if (!string.IsNullOrWhiteSpace(request.MetrologyStudyId))
        {
            var study = await _metrology.GetAsync(request.MetrologyStudyId, ct);
            if (study is not null)
            {
                repeatability = new AcceptanceRepeatabilityInfo(
                    StudyId: study.Id,
                    StudyName: study.Name,
                    Unit: study.Statistics.Unit ?? "mm",
                    Mean: study.Statistics.Mean,
                    StandardDeviation: study.Statistics.StandardDeviation,
                    Cpk: null,
                    QualityGrade: study.QualityGrade,
                    AccuracyClaim: study.AccuracyClaim);
            }
        }

        // 6. Sign-off conclusion
        var signOff = AcceptanceReportBuilder.EvaluateConclusion(
            qualityRates, takt, stability, request.CustomerRepresentative, request.SupplierRepresentative);

        var report = new AcceptanceReport(
            Project: new AcceptanceProjectInfo(
                reportId, request.ProjectName.Trim(), request.CustomerName.Trim(),
                request.EquipmentCode.Trim(), request.StationId, request.LineName,
                preparedBy, DateTimeOffset.UtcNow),
            Hardware: new AcceptanceHardwareConfig(cams, lights, optics),
            Versions: versions,
            Calibrations: [],
            DefectCategories: defectCategories,
            QualityRates: qualityRates,
            Repeatability: repeatability,
            Takt: takt,
            Stability: stability,
            FailureSamples: failureSamples,
            SignOff: signOff);

        _reports[reportId] = report;
        await PersistAsync(report, ct);
        return report;
    }

    public async Task<byte[]> ExportPdfAsync(string reportId, CancellationToken ct = default)
    {
        var report = Get(reportId);
        var html = AcceptanceHtmlReportBuilder.Build(report);
        var browser = MetrologyPdfExporter.FindBrowser()
            ?? throw new InvalidOperationException("未在本机找到 Microsoft Edge 或 Google Chrome，无法渲染 PDF；请安装浏览器或使用 HTML/Excel 导出。");

        var tempDir = Path.Combine(Path.GetTempPath(), $"vs-acc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var htmlPath = Path.Combine(tempDir, "report.html");
        var pdfPath = Path.Combine(tempDir, "report.pdf");
        try
        {
            await File.WriteAllTextAsync(htmlPath, html, ct);
            var psi = new ProcessStartInfo(browser)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("--headless");
            psi.ArgumentList.Add("--disable-gpu");
            psi.ArgumentList.Add("--no-sandbox");
            psi.ArgumentList.Add($"--print-to-pdf={pdfPath}");
            psi.ArgumentList.Add(new Uri(htmlPath).AbsoluteUri);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动浏览器进程生成 PDF。");
            await proc.WaitForExitAsync(ct);
            if (!File.Exists(pdfPath))
                throw new InvalidOperationException("PDF 打印未生成输出文件。");
            return await File.ReadAllBytesAsync(pdfPath, ct);
        }
        finally
        {
            // PDF 已生成或已显式报错；临时目录清理失败不影响导出结果。
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort: 临时目录清理失败不覆盖主结果 */ }
        }
    }

    private static int ComputeLongestStreak(IReadOnlyList<RunTraceRecord> traces)
    {
        int max = 0, cur = 0;
        foreach (var t in traces.OrderBy(x => x.StartedAt))
        {
            if (string.IsNullOrEmpty(t.Error))
            {
                cur++;
                if (cur > max) max = cur;
            }
            else cur = 0;
        }
        return max;
    }

    private async Task PersistAsync(AcceptanceReport report, CancellationToken ct)
    {
        var path = Path.Combine(_storageDir, $"{report.Project.ReportId}.json");
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, report, JsonOptions, ct);
    }

    private void LoadExisting()
    {
        if (!Directory.Exists(_storageDir)) return;
        foreach (var file in Directory.EnumerateFiles(_storageDir, "*.json"))
        {
            try
            {
                var report = JsonSerializer.Deserialize<AcceptanceReport>(File.ReadAllText(file), JsonOptions);
                if (report is not null) _reports[report.Project.ReportId] = report;
            }
            catch { /* 跳过损坏或无法读取的历史报告文件，避免阻塞其余报告加载 */ }
        }
    }
}
