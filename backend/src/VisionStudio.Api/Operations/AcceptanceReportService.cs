using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using VisionStudio.Abstractions;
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
    string SupplierRepresentative = "________________",
    int? RecipeVersion = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    bool RequireMetrologyStudy = false,
    string ReportType = "FAT");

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
    private readonly AlarmStore? _alarms;
    private readonly FrameDropTelemetryService? _frameDrops;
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
        IConfiguration configuration,
        AlarmStore? alarms = null,
        FrameDropTelemetryService? frameDrops = null)
    {
        _traces = traces;
        _datasets = datasets;
        _jobs = jobs;
        _metrology = metrology;
        _cameras = cameras;
        _lights = lights;
        _actuators = actuators;
        _failureAnalysis = failureAnalysis;
        _alarms = alarms;
        _frameDrops = frameDrops;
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

        var reportType = string.Equals(request.ReportType?.Trim(), "SAT", StringComparison.OrdinalIgnoreCase)
            ? "SAT"
            : "FAT";
        var reportId = $"{reportType}-{DateTimeOffset.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        var issues = new List<string>();
        var blockers = new List<string>();
        var requestedJobId = string.IsNullOrWhiteSpace(request.JobId) ? null : request.JobId.Trim();
        var requestedDatasetId = string.IsNullOrWhiteSpace(request.DatasetId) ? null : request.DatasetId.Trim();
        var requestedValidationRunId = string.IsNullOrWhiteSpace(request.ValidationRunId) ? null : request.ValidationRunId.Trim();
        var requestedStudyId = string.IsNullOrWhiteSpace(request.MetrologyStudyId) ? null : request.MetrologyStudyId.Trim();

        // 1. Hardware config (Cameras, Lights, Focus/Polarizer)
        var cameraSnapshot = _cameras.List();
        var cams = cameraSnapshot.Select(c => new AcceptanceCameraSpec(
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
        string? workflowHash = null;
        string? dependencyManifestHash = null;
        var nodeInventory = new List<AcceptanceNodeItem>();
        var parameterInventory = new List<AcceptanceParameterItem>();
        if (requestedJobId is null)
        {
            blockers.Add("未绑定配方/工单（JobId），无法确认发布版本、工作流哈希与依赖清单。");
        }
        else
        {
            var job = await _jobs.GetAsync(requestedJobId, ct);
            if (job is null)
            {
                blockers.Add($"配方/工单 '{requestedJobId}' 不存在，无法绑定验收版本。");
            }
            else
            {
                jobName = job.Name;
                recipeVersion = request.RecipeVersion ?? job.PublishedVersion ?? job.LatestVersion;
                if (request.RecipeVersion is { } requestedVersion
                    && !job.Versions.Any(v => v.Version == requestedVersion))
                {
                    blockers.Add($"配方版本 v{requestedVersion} 不属于工单 '{job.Id}'。");
                }

                var versionSnapshot = recipeVersion.HasValue
                    ? await _jobs.GetVersionAsync(job.Id, recipeVersion.Value, ct)
                    : null;
                if (versionSnapshot is null)
                {
                    blockers.Add($"工单 '{job.Id}' 缺少可用于验收的配方版本快照。");
                }
                else
                {
                    workflowId = versionSnapshot.Workflow.Id;
                    workflowHash = versionSnapshot.WorkflowHash;
                    if (string.IsNullOrWhiteSpace(workflowHash))
                        blockers.Add("配方版本缺少工作流哈希，不能作为可追溯验收证据。");

                    foreach (var node in versionSnapshot.Workflow.Nodes)
                    {
                        nodeInventory.Add(new AcceptanceNodeItem(
                            node.Id,
                            node.Name ?? node.Id,
                            node.Type,
                            node.Parameters?.Count ?? 0));

                        if (node.Parameters is not null)
                        {
                            foreach (var (pk, pv) in node.Parameters.Take(10))
                            {
                                var valStr = pv.ValueKind == JsonValueKind.String ? (pv.GetString() ?? "") : pv.ToString();
                                if (valStr.Length > 120) valStr = valStr[..117] + "...";
                                parameterInventory.Add(new AcceptanceParameterItem($"{node.Id}.{pk}", valStr, "Node"));
                            }
                        }
                    }

                    if (versionSnapshot.ParameterSnapshot is not null)
                    {
                        foreach (var (sk, sv) in versionSnapshot.ParameterSnapshot)
                        {
                            var valStr = sv.ValueKind == JsonValueKind.String ? (sv.GetString() ?? "") : sv.ToString();
                            parameterInventory.Add(new AcceptanceParameterItem(sk, valStr, "RecipeSnapshot"));
                        }
                    }
                }

                if (job.PublishedVersion is null)
                {
                    blockers.Add($"工单 '{job.Id}' 尚未发布，不能生成正式 PASS 验收报告。");
                }
                else if (recipeVersion != job.PublishedVersion)
                {
                    blockers.Add($"报告绑定版本 v{recipeVersion?.ToString() ?? "-"} 与生产发布版本 v{job.PublishedVersion} 不一致。");
                }

                dependencyManifestHash = job.PublishedDependencyManifestHash;
                if (string.IsNullOrWhiteSpace(dependencyManifestHash))
                    blockers.Add($"工单 '{job.Id}' 缺少发布依赖清单哈希，需重新发布后再验收。");
            }
        }
        var swVersion = Assembly.GetExecutingAssembly().GetName().Version is { } asmVer
            ? $"{asmVer.Major}.{asmVer.Minor}.{asmVer.Build}"
            : VisionStudio.Abstractions.VisionStudioVersionInfo.ProductVersion;
        var versions = new AcceptanceVersionInfo(
            SoftwareVersion: swVersion,
            RuntimeOs: Environment.OSVersion.ToString(),
            JobId: requestedJobId,
            JobName: jobName,
            RecipeVersion: recipeVersion,
            WorkflowId: workflowId,
            WorkflowHash: workflowHash,
            DependencyManifestHash: dependencyManifestHash);

        // 3. Traces -> Takt P50/P95/P99 & Stability & Failure samples
        var from = request.From?.ToUniversalTime();
        var to = request.To?.ToUniversalTime();
        string? traceSource = null;
        IReadOnlyList<RunTraceRecord> recentTraces = [];
        if (from is null || to is null)
        {
            blockers.Add("验收时间窗不完整，必须同时提供 From 与 To。");
        }
        else if (from >= to)
        {
            blockers.Add("验收时间窗无效：From 必须早于 To。");
        }
        else if (requestedJobId is null || recipeVersion is null || string.IsNullOrWhiteSpace(workflowHash))
        {
            blockers.Add("缺少工单、配方版本或工作流哈希，已禁止混用工位/版本的追溯样本。");
        }
        else
        {
            traceSource = ResolveTraceSource(request.StationId);
            recentTraces = await LoadTraceEvidenceAsync(
                traceSource, requestedJobId, recipeVersion.Value, workflowHash, from.Value, to.Value, ct);
            if (recentTraces.Count == 0)
                blockers.Add($"指定工位 '{request.StationId}'、工单 '{requestedJobId}' v{recipeVersion}、工作流哈希与时间窗内没有追溯证据。");
        }

        var durations = recentTraces.Select(t => t.TotalDurationMs).ToArray();
        var takt = AcceptanceReportBuilder.ComputeTaktPercentiles(durations, request.TargetTaktMs);

        var totalRuns = recentTraces.Count;
        var successRuns = recentTraces.Count(t => string.Equals(t.ExecutionStatus, "Complete", StringComparison.OrdinalIgnoreCase));
        var faultedRuns = totalRuns - successRuns;
        double? uptime = totalRuns > 0 ? Math.Round(100.0 * successRuns / totalRuns, 2) : null;
        var longestStreak = ComputeLongestStreak(recentTraces);
        var driverDroppedFrames = cameraSnapshot.Sum(c => c.Acquisition.DriverDroppedFrames);
        var dropSummary = _frameDrops?.QueryDrops(new FrameDropQuery(
            StationId: request.StationId,
            ProductId: requestedJobId,
            From: from,
            To: to));
        var telemetryDroppedFrames = (dropSummary?.TotalDropped ?? 0) + (dropSummary?.TotalRejected ?? 0);
        var droppedFrames = driverDroppedFrames + telemetryDroppedFrames;
        var frameDropRate = dropSummary is { TotalReceived: > 0 }
            ? dropSummary.DropRate
            : totalRuns + droppedFrames > 0
                ? (double)droppedFrames / (totalRuns + droppedFrames)
                : 0.0;
        if (droppedFrames > 0 || frameDropRate > 0)
            issues.Add($"帧丢弃统计（FrameDropCount={droppedFrames}, FrameDropRate={frameDropRate:P2}）。");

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
        var qualityRates = new AcceptanceQualityRates(0, 0, null, 0, null, null, new QualityConfusionMatrix());
        var matrix = new QualityConfusionMatrix();
        ValidationDatasetDetail? dataset = null;
        if (requestedDatasetId is null)
        {
            blockers.Add("未绑定验证数据集（DatasetId），无法形成质量证据。");
        }
        else
        {
            try
            {
                dataset = await _datasets.GetDatasetAsync(requestedDatasetId, ct);
            }
            catch (ApiNotFoundException)
            {
                blockers.Add($"验证数据集 '{requestedDatasetId}' 不存在。");
            }
        }

        if (dataset is not null)
        {
            var okCount = dataset.Items.Count(i => string.Equals(i.ExpectedDisposition, "OK", StringComparison.OrdinalIgnoreCase));
            var ngCount = dataset.Items.Count(i => string.Equals(i.ExpectedDisposition, "NG", StringComparison.OrdinalIgnoreCase));
            var unlabeledCount = dataset.Items.Count - okCount - ngCount;
            defectCategories.Add(new AcceptanceDefectCategoryStat(
                dataset.Dataset.Name, dataset.Items.Count, okCount, ngCount, unlabeledCount));
            if (dataset.Items.Count == 0)
                blockers.Add($"验证数据集 '{requestedDatasetId}' 为空，不能作为验收质量证据。");
        }

        if (requestedValidationRunId is null)
        {
            blockers.Add("未绑定数据集验证运行（ValidationRunId），无法形成质量指标。");
        }
        else
        {
            try
            {
                var vRun = await _datasets.GetRunAsync(requestedValidationRunId, false, ct);
                if (dataset is not null && !string.Equals(vRun.DatasetId, dataset.Dataset.Id, StringComparison.Ordinal))
                    blockers.Add($"验证运行 '{vRun.RunId}' 属于数据集 '{vRun.DatasetId}'，与报告绑定数据集 '{dataset.Dataset.Id}' 不一致。");
                if (!string.Equals(vRun.Status, "Completed", StringComparison.OrdinalIgnoreCase))
                    blockers.Add($"验证运行 '{vRun.RunId}' 状态为 {vRun.Status}，必须为 Completed 才能作为验收证据。");
                if (vRun.CompletedCount <= 0)
                    blockers.Add($"验证运行 '{vRun.RunId}' 没有完成样本。");
                if (!string.IsNullOrWhiteSpace(workflowHash)
                    && !string.Equals(vRun.WorkflowHash, workflowHash, StringComparison.OrdinalIgnoreCase))
                    blockers.Add("验证运行工作流哈希与报告配方版本的发布哈希不一致。");
                if (string.IsNullOrWhiteSpace(workflowHash))
                    blockers.Add("无法核对验证运行与配方工作流哈希。");

                if (vRun.Summary is null)
                {
                    blockers.Add($"验证运行 '{vRun.RunId}' 缺少验证摘要。");
                }
                else
                {
                    var s = vRun.Summary;
                    if (s.ConfusionMatrix is not null)
                    {
                        matrix = s.ConfusionMatrix;
                    }
                    else
                    {
                        var results = await _datasets.GetResultsAsync(vRun.RunId, ct);
                        matrix = results.Count > 0
                            ? DatasetValidationStore.BuildSummary(results).ConfusionMatrix!
                            : MatrixFromLegacySummary(s);
                        issues.Add("验证摘要为旧格式，已按混淆矩阵/验证结果重新归一化。");
                    }

                    if (s.Completed <= 0 || matrix.JudgedTotal == 0)
                        blockers.Add($"验证运行 '{vRun.RunId}' 没有已判定样本，已判定准确率无样本。");
                    if (dataset is not null && vRun.CompletedCount < dataset.Items.Count)
                        issues.Add($"验证运行仅完成 {vRun.CompletedCount}/{dataset.Items.Count} 个数据集样本。");

                    qualityRates = new AcceptanceQualityRates(
                        TotalValidated: s.Completed,
                        FalsePositiveCount: matrix.FalseNg,
                        FalsePositiveRate: matrix.FalsePositiveRate,
                        FalseNegativeCount: matrix.FalseOk,
                        FalseNegativeRate: matrix.FalseNegativeRate,
                        DetectionAccuracy: matrix.JudgedAccuracy,
                        ConfusionMatrix: matrix);
                }
            }
            catch (ApiNotFoundException)
            {
                blockers.Add($"验证运行 '{requestedValidationRunId}' 不存在。");
            }
        }

        // 5. Metrology repeatability study
        var measurementResults = new List<AcceptanceMeasurementItem>();
        var metrologyMatched = false;
        var repeatability = new AcceptanceRepeatabilityInfo(
            StudyId: null,
            StudyName: null,
            Unit: "mm",
            Mean: null,
            StandardDeviation: null,
            Cpk: null,
            QualityGrade: "NotProvided",
            AccuracyClaim: "NotAssessed",
            Status: "NotProvided",
            ReasonCode: "studyMissing",
            Required: request.RequireMetrologyStudy,
            Matched: false,
            Valid: false,
            Issue: request.RequireMetrologyStudy ? "已要求 MSA/重复性研究，但未提供研究 ID。" : "尚未关联重复性/MSA 研究。");
        if (requestedStudyId is null)
        {
            if (request.RequireMetrologyStudy)
                blockers.Add("已要求 MSA/重复性研究，但未提供研究 ID。");
            else
                issues.Add("未关联重复性/MSA 研究，报告不会宣称重复精度通过。");
        }
        else
        {
            var study = await _metrology.GetAsync(requestedStudyId, ct);
            if (study is not null)
            {
                metrologyMatched = IsMetrologyEvidenceMatched(study, request.StationId, requestedJobId, recipeVersion, workflowHash);
                var valid = metrologyMatched
                    && study.Status == MetrologyStudyStatus.Completed
                    && string.Equals(study.QualityGrade, "Pass", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(study.AccuracyClaim, "Assessed", StringComparison.OrdinalIgnoreCase);
                var issue = valid
                    ? null
                    : $"计量研究状态={study.Status}，结论={study.QualityGrade}，精度声明={study.AccuracyClaim}，证据匹配={metrologyMatched}。";
                repeatability = new AcceptanceRepeatabilityInfo(
                    StudyId: study.Id,
                    StudyName: study.Name,
                    Unit: study.Statistics.Unit ?? "未指定",
                    Mean: study.Statistics.Mean,
                    StandardDeviation: study.Statistics.StandardDeviation,
                    Cpk: study.Statistics.Cpk,
                    QualityGrade: study.QualityGrade,
                    AccuracyClaim: study.AccuracyClaim,
                    Status: study.Status.ToString(),
                    ReasonCode: study.ReasonCode,
                    Required: request.RequireMetrologyStudy,
                    Matched: metrologyMatched,
                    Valid: valid,
                    Issue: issue);

                if (!metrologyMatched)
                    blockers.Add("已关联计量研究的工位/工单/配方版本/工作流哈希与报告绑定证据不一致。");
                if (study.Status != MetrologyStudyStatus.Completed)
                    blockers.Add($"计量研究 '{study.Id}' 状态为 {study.Status}，不能作为有效 MSA 证据。");
                if (!valid && request.RequireMetrologyStudy)
                    blockers.Add("已要求 MSA/重复性研究，但所关联研究未达到 Pass 且 AccuracyClaim=Assessed。");
                else if (!valid)
                    issues.Add("所关联计量研究不是有效的 Pass/Assessed 证据，本报告不宣称重复精度通过。");

                measurementResults.Add(new AcceptanceMeasurementItem(
                    MetricName: study.Name,
                    Unit: study.Statistics.Unit ?? "mm",
                    Nominal: null,
                    LowerTol: study.Tolerance.HasValue ? -study.Tolerance.Value / 2.0 : null,
                    UpperTol: study.Tolerance.HasValue ? study.Tolerance.Value / 2.0 : null,
                    Mean: study.Statistics.Mean,
                    StdDev: study.Statistics.StandardDeviation,
                    Cpk: study.Statistics.Cpk,
                    Grade: study.QualityGrade));
            }
            else
            {
                blockers.Add($"计量研究 '{requestedStudyId}' 不存在。");
                repeatability = repeatability with { Issue = $"计量研究 '{requestedStudyId}' 不存在。", Matched = false, Valid = false };
            }
        }

        // 6. Sign-off conclusion
        var distinctIssues = issues.Distinct(StringComparer.Ordinal).ToArray();
        var distinctBlockers = blockers.Distinct(StringComparer.Ordinal).ToArray();
        var signOff = AcceptanceReportBuilder.EvaluateConclusion(
            qualityRates, takt, stability, request.CustomerRepresentative, request.SupplierRepresentative,
            repeatability, distinctBlockers);
        var evidence = new AcceptanceEvidenceBinding(
            StationId: request.StationId.Trim(),
            TraceSource: traceSource,
            TraceCount: recentTraces.Count,
            JobId: requestedJobId,
            RecipeVersion: recipeVersion,
            WorkflowHash: workflowHash,
            DependencyManifestHash: dependencyManifestHash,
            DatasetId: requestedDatasetId,
            ValidationRunId: requestedValidationRunId,
            From: from,
            To: to,
            MetrologyStudyId: requestedStudyId,
            MetrologyRequired: request.RequireMetrologyStudy,
            MetrologyMatched: metrologyMatched,
            Issues: distinctIssues,
            Blockers: distinctBlockers);

        var testSamples = recentTraces.Take(50).Select(t => new AcceptanceTestSampleItem(
            SampleId: t.RunId,
            Source: t.Source,
            ExpectedDisposition: null,
            ActualDisposition: t.Disposition,
            DurationMs: t.TotalDurationMs,
            Note: t.Error)).ToArray();

        var exceptionRecords = new List<AcceptanceExceptionRecord>();
        if (_alarms is not null)
        {
            var alarmPage = await _alarms.ListAsync(activeOnly: false, skip: 0, take: 50, ct);
            foreach (var al in alarmPage.Items)
            {
                if (from.HasValue && al.RaisedAt < from.Value) continue;
                if (to.HasValue && al.RaisedAt > to.Value) continue;
                exceptionRecords.Add(new AcceptanceExceptionRecord(
                    al.Source,
                    al.Code,
                    al.Severity.ToString(),
                    al.Message,
                    al.RaisedAt,
                    al.RecoveredAt.HasValue ? "Recovered" : al.AcknowledgedAt.HasValue ? "Acknowledged" : "Active"));
            }
        }
        foreach (var errTrace in recentTraces.Where(t => !string.IsNullOrWhiteSpace(t.Error)).Take(20))
        {
            exceptionRecords.Add(new AcceptanceExceptionRecord(
                errTrace.Source,
                errTrace.ErrorCode ?? "TRACE_ERROR",
                "Error",
                errTrace.Error!,
                errTrace.StartedAt,
                errTrace.ExecutionStatus));
        }
        if (dropSummary is not null)
        {
            foreach (var drop in dropSummary.Events.Take(20))
            {
                exceptionRecords.Add(new AcceptanceExceptionRecord(
                    drop.StationId ?? request.StationId,
                    $"FRAME-DROP:{drop.Reason}",
                    "Warning",
                    drop.Detail ?? $"Frame drop ({drop.Reason}, count={drop.DropCount}, batch={drop.BatchId}, camera={drop.CameraId ?? "-"})",
                    drop.Timestamp,
                    "Recorded"));
            }
        }

        var report = new AcceptanceReport(
            Project: new AcceptanceProjectInfo(
                reportId, request.ProjectName.Trim(), request.CustomerName.Trim(),
                request.EquipmentCode.Trim(), request.StationId, request.LineName,
                preparedBy, DateTimeOffset.UtcNow, reportType),
            Hardware: new AcceptanceHardwareConfig(cams, lights, optics),
            Versions: versions,
            Calibrations: [],
            DefectCategories: defectCategories,
            QualityRates: qualityRates,
            Repeatability: repeatability,
            Takt: takt,
            Stability: stability,
            FailureSamples: failureSamples,
            SignOff: signOff,
            Evidence: evidence,
            NodeInventory: nodeInventory,
            ParameterInventory: parameterInventory,
            TestSamples: testSamples,
            MeasurementResults: measurementResults,
            ExceptionRecords: exceptionRecords);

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
            if (string.Equals(t.ExecutionStatus, "Complete", StringComparison.OrdinalIgnoreCase))
            {
                cur++;
                if (cur > max) max = cur;
            }
            else cur = 0;
        }
        return max;
    }

    private static string ResolveTraceSource(string stationId)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(stationId);
        return ProductionRuntimeStationIds.IsDefault(normalized)
            ? "ProductionRuntime"
            : $"ProductionRuntime:{normalized}";
    }

    private async Task<IReadOnlyList<RunTraceRecord>> LoadTraceEvidenceAsync(
        string traceSource,
        string jobId,
        int recipeVersion,
        string workflowHash,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct)
    {
        var all = new List<RunTraceRecord>();
        var offset = 0;
        while (true)
        {
            var page = await _traces.PageAsync(new TraceQuery(
                Offset: offset,
                Limit: 500,
                JobId: jobId,
                JobVersion: recipeVersion,
                Source: traceSource,
                From: from,
                To: to,
                IncludeReports: false,
                WorkflowHash: workflowHash), ct);
            all.AddRange(page.Items);
            if (all.Count >= page.Total || page.Items.Count == 0) break;
            offset += page.Items.Count;
        }
        return all;
    }

    private static QualityConfusionMatrix MatrixFromLegacySummary(ValidationRunSummary summary)
        => new(
            ExpectedOkTotal: summary.TrueOk + summary.FalseNg,
            ExpectedNgTotal: summary.TrueNg + summary.FalseOk,
            TrueOk: summary.TrueOk,
            TrueNg: summary.TrueNg,
            FalseOk: summary.FalseOk,
            FalseNg: summary.FalseNg,
            Review: summary.Review,
            Error: summary.Errors,
            Unknown: summary.Unknown);

    private static bool IsMetrologyEvidenceMatched(
        MetrologyStudy study,
        string stationId,
        string? jobId,
        int? recipeVersion,
        string? workflowHash)
    {
        var equipment = study.Equipment;
        if (equipment is null || string.IsNullOrWhiteSpace(equipment.StationId))
            return false;

        var requestedStation = ProductionRuntimeStationIds.Normalize(stationId);
        var studyStation = ProductionRuntimeStationIds.Normalize(equipment.StationId);
        if (!string.Equals(requestedStation, studyStation, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(jobId)
            && !string.Equals(equipment.JobId, jobId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (recipeVersion.HasValue && equipment.RecipeVersion != recipeVersion)
            return false;
        if (!string.IsNullOrWhiteSpace(workflowHash)
            && !string.Equals(equipment.WorkflowHash, workflowHash, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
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
