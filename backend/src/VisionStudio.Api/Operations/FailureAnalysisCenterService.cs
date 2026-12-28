using System.Collections.Concurrent;
using System.Text.Json;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Analysis;

namespace VisionStudio.Api.Operations;

public sealed record VerifyFailureAnalysisRequest(
    string DatasetId,
    string CandidateValidationRunId,
    string? BaselineValidationRunId = null);

public sealed record PromoteFailureAnalysisCandidateRequest(
    string JobId,
    string? Note = null);

public sealed record FailureAnalysisRecord(
    DetectionFailureAnalysisReport Report,
    string? JobId,
    int? JobVersion,
    string? DatasetId,
    string Status,
    int? PromotedJobVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 检测失败分析中心服务：
/// - 在人工将追溯记录从 NG 改判为 OK（或 OK 改判为 NG）时自动触发 7 项根因分析；
/// - 维护分析报告持久化；
/// - 强制执行独立验证集门禁：只有经过独立验证集验证且新增漏检 = 0 的建议才允许进入候选配方。
/// </summary>
public sealed class FailureAnalysisCenterService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConcurrentDictionary<string, FailureAnalysisRecord> _records = new(StringComparer.Ordinal);
    private readonly TraceabilityStore _traces;
    private readonly DatasetValidationStore _datasets;
    private readonly JobStore _jobs;
    private readonly string _storageDir;

    public FailureAnalysisCenterService(
        TraceabilityStore traces,
        DatasetValidationStore datasets,
        JobStore jobs,
        IWebHostEnvironment environment,
        IConfiguration configuration)
    {
        _traces = traces;
        _datasets = datasets;
        _jobs = jobs;
        _storageDir = Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "failure-analysis");
        Directory.CreateDirectory(_storageDir);
        LoadExisting();
    }

    public IReadOnlyList<FailureAnalysisRecord> List(string? direction = null, string? status = null, int take = 100)
    {
        return _records.Values
            .Where(r => string.IsNullOrWhiteSpace(direction) || string.Equals(r.Report.Direction, direction, StringComparison.OrdinalIgnoreCase))
            .Where(r => string.IsNullOrWhiteSpace(status) || string.Equals(r.Status, status, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.CreatedAt)
            .Take(Math.Clamp(take, 1, 500))
            .ToArray();
    }

    public FailureAnalysisRecord Get(string analysisId)
        => _records.TryGetValue(analysisId, out var record)
            ? record
            : throw new ApiNotFoundException($"Failure analysis '{analysisId}' was not found.");

    public async Task<FailureAnalysisRecord> AnalyzeNgRunAsync(
        string runId,
        CancellationToken ct = default)
        => await AnalyzeTraceAsync(runId, "NG", "NG", ct);

    public async Task<FailureAnalysisRecord> AnalyzeTraceAsync(
        string runId,
        string originalDisposition,
        string updatedDisposition,
        CancellationToken ct = default)
    {
        var detail = await _traces.GetAsync(runId, ct)
            ?? throw new ApiNotFoundException($"Trace '{runId}' was not found.");
        var workflow = await _traces.GetWorkflowSnapshotAsync(runId, ct)
            ?? new WorkflowDefinition(detail.WorkflowId, detail.WorkflowName, [], []);

        // Gather recent historical traces for false positive & OK baseline estimation
        var recent = await _traces.ListAsync(200, detail.JobId, null, ct);
        var historicalFp = recent.Count(x =>
            string.Equals(x.Disposition, "OK", StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.InitialDisposition, "NG", StringComparison.OrdinalIgnoreCase));

        var (histOkCalipers, histOkContrast, histOkRunId) = await ExtractHistoricalOkBaselineAsync(
            recent, detail.NodeReports, runId, ct);

        var input = new FailureAnalysisInput(
            RunId: runId,
            OriginalDisposition: originalDisposition,
            UpdatedDisposition: updatedDisposition,
            Workflow: workflow,
            NodeReports: detail.NodeReports,
            HistoricalFalsePositivesCount: Math.Max(1, historicalFp),
            RecentNgToOkCountForJob: historicalFp,
            HistoricalOkValidCalipers: histOkCalipers,
            HistoricalOkMeanContrast: histOkContrast,
            HistoricalOkRunId: histOkRunId);

        var report = DetectionFailureAnalyzer.Analyze(input);
        var record = new FailureAnalysisRecord(
            Report: report,
            JobId: detail.JobId,
            JobVersion: detail.JobVersion,
            DatasetId: null,
            Status: report.Recommendation is null ? "AnalyzedNoSuggestion" : "AwaitingIndependentValidation",
            PromotedJobVersion: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

        _records[report.AnalysisId] = record;
        await PersistAsync(record, ct);
        return record;
    }

    private async Task<(double? ValidCalipers, double? MeanContrast, string? LatestOkRunId)> ExtractHistoricalOkBaselineAsync(
        IReadOnlyList<RunTraceRecord> recent,
        IReadOnlyList<NodeRunReport> currentNodeReports,
        string currentRunId,
        CancellationToken ct)
    {
        var okTraces = recent
            .Where(x => !string.Equals(x.RunId, currentRunId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Disposition, "OK", StringComparison.OrdinalIgnoreCase))
            .Take(10)
            .ToArray();
        if (okTraces.Length == 0)
            return (null, null, null);

        var latestOkRunId = okTraces[0].RunId;
        var targetNodeId = currentNodeReports.FirstOrDefault(r => !r.Success)?.NodeId
            ?? currentNodeReports.FirstOrDefault()?.NodeId;

        var caliperValues = new List<double>();
        var contrastValues = new List<double>();
        foreach (var summary in okTraces)
        {
            var trace = await _traces.GetAsync(summary.RunId, ct);
            if (trace is null) continue;
            var nodeReport = targetNodeId is not null
                ? trace.NodeReports.FirstOrDefault(r => string.Equals(r.NodeId, targetNodeId, StringComparison.OrdinalIgnoreCase))
                : trace.NodeReports.FirstOrDefault();
            if (nodeReport?.Summary is null) continue;

            foreach (var key in new[] { "validCaliperCount", "validCalipers", "sampleCount", "inlierCount", "edgePoints" })
            {
                if (TryReadDouble(nodeReport.Summary, key, out var v)) { caliperValues.Add(v); break; }
            }
            foreach (var key in new[] { "meanEdgeContrast", "meanContrast", "edgeContrast" })
            {
                if (TryReadDouble(nodeReport.Summary, key, out var v)) { contrastValues.Add(v); break; }
            }
        }

        return (
            caliperValues.Count > 0 ? Math.Round(caliperValues.Average(), 1) : null,
            contrastValues.Count > 0 ? Math.Round(contrastValues.Average(), 2) : null,
            latestOkRunId);
    }

    private static bool TryReadDouble(IReadOnlyDictionary<string, object?> summary, string key, out double value)
    {
        value = 0;
        if (!summary.TryGetValue(key, out var raw) || raw is null) return false;
        if (raw is JsonElement el && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var n) && double.IsFinite(n))
        {
            value = n;
            return true;
        }
        if (double.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    public async Task<FailureAnalysisRecord> VerifyOnIndependentDatasetAsync(
        string analysisId,
        VerifyFailureAnalysisRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var existing = Get(analysisId);
        if (existing.Report.Recommendation is null)
            throw new ApiConflictException("This analysis did not produce a tunable parameter recommendation.");

        var candidateRun = await _datasets.GetRunAsync(request.CandidateValidationRunId, false, ct);
        if (!string.Equals(candidateRun.DatasetId, request.DatasetId, StringComparison.OrdinalIgnoreCase))
            throw new ApiValidationException("Candidate validation run does not belong to the specified dataset.");
        if (!string.Equals(candidateRun.Status, "Completed", StringComparison.OrdinalIgnoreCase) || candidateRun.Summary is null)
            throw new ApiConflictException("Candidate validation run must be completed before verification.");

        var summary = candidateRun.Summary;
        var sampleCount = summary.Total;
        var projectedFp = summary.FalseNg; // False NG = false positive
        var introducedFn = summary.FalseOk; // False OK = missed defect (false negative)

        if (!string.IsNullOrWhiteSpace(request.BaselineValidationRunId))
        {
            var baselineRun = await _datasets.GetRunAsync(request.BaselineValidationRunId, false, ct);
            if (baselineRun.Summary is not null)
            {
                introducedFn = Math.Max(0, summary.FalseOk - baselineRun.Summary.FalseOk);
            }
        }

        var passed = sampleCount > 0 && introducedFn == 0;
        var updatedRec = existing.Report.Recommendation with
        {
            ProjectedFalsePositives = projectedFp,
            IntroducedFalseNegatives = introducedFn,
            ValidationSampleCount = sampleCount,
            IndependentValidationPassed = passed,
            ValidationRunId = candidateRun.RunId,
            CandidateRecipeEligible = passed
        };

        var updated = existing with
        {
            Report = existing.Report with { Recommendation = updatedRec },
            DatasetId = request.DatasetId,
            Status = passed ? "VerifiedEligibleForCandidate" : "ValidationFailedIntroducedMisses",
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _records[analysisId] = updated;
        await PersistAsync(updated, ct);
        return updated;
    }

    public async Task<FailureAnalysisRecord> PromoteToCandidateRecipeAsync(
        string analysisId,
        PromoteFailureAnalysisCandidateRequest request,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var existing = Get(analysisId);
        var rec = existing.Report.Recommendation
            ?? throw new ApiConflictException("No parameter recommendation is available to promote.");

        if (!rec.IndependentValidationPassed || !rec.CandidateRecipeEligible)
            throw new ApiConflictException("实际建议必须经过独立验证集验证且新增漏检为 0 后，才能进入候选配方。");

        var job = await _jobs.GetAsync(request.JobId, ct)
            ?? throw new ApiNotFoundException($"Job '{request.JobId}' does not exist.");
        var latestVersion = job.LatestVersion;
        if (latestVersion <= 0)
            throw new ApiConflictException($"Job '{request.JobId}' has no base version.");
        var baseSnapshot = await _jobs.GetVersionAsync(request.JobId, latestVersion, ct)
            ?? throw new ApiNotFoundException($"Job '{request.JobId}' v{latestVersion} does not exist.");
        var baseWorkflow = baseSnapshot.Workflow;

        var patchedNodes = baseWorkflow.Nodes.Select(n =>
        {
            if (!string.Equals(n.Id, rec.SuspectNodeId, StringComparison.OrdinalIgnoreCase))
                return n;
            var nextParams = new Dictionary<string, JsonElement>(n.Parameters ?? new Dictionary<string, JsonElement>(), StringComparer.OrdinalIgnoreCase)
            {
                [rec.ParameterName] = JsonSerializer.SerializeToElement(rec.SuggestedValue)
            };
            return n with { Parameters = nextParams };
        }).ToArray();

        var patchedWorkflow = baseWorkflow with { Nodes = patchedNodes };
        var note = $"[{actor}] {request.Note ?? $"FailureAnalysis {analysisId}: {rec.SuspectNodeName}.{rec.ParameterName} {rec.CurrentValue} -> {rec.SuggestedValue}"}";
        var createdVersion = await _jobs.AddVersionAsync(
            request.JobId,
            new SaveJobVersionRequest(patchedWorkflow, note),
            ct);

        var updated = existing with
        {
            Status = "PromotedToCandidateRecipe",
            PromotedJobVersion = createdVersion.Version,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _records[analysisId] = updated;
        await PersistAsync(updated, ct);
        return updated;
    }

    private async Task PersistAsync(FailureAnalysisRecord record, CancellationToken ct)
    {
        var path = Path.Combine(_storageDir, $"{record.Report.AnalysisId}.json");
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, record, JsonOptions, ct);
    }

    private void LoadExisting()
    {
        if (!Directory.Exists(_storageDir)) return;
        foreach (var file in Directory.EnumerateFiles(_storageDir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var record = JsonSerializer.Deserialize<FailureAnalysisRecord>(json, JsonOptions);
                if (record is not null)
                    _records[record.Report.AnalysisId] = record;
            }
            catch
            {
                // Ignore corrupt persisted file
            }
        }
    }
}
