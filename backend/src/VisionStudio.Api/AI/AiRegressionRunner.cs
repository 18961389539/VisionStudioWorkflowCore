using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Workflow;
using VisionStudio.Engine.Runtime;
using VisionStudio.Optimization;

namespace VisionStudio.Api.AI;

/// <summary>
/// AI 修改计划执行后的自动回归测试执行器：
/// 1) 强制执行工作流编译与静态校验；
/// 2) 若关联了验证数据集（datasetId），自动触发离线回放回归并使用 SolutionAcceptanceEvaluator 统一验收口径；
/// 3) 提供基线工作流时，按样本编号逐一对比，阻止“总漏检数不变但新增漏检工件”的方案通过。
/// </summary>
public sealed class AiRegressionRunner(
    VisionWorkflowCompiler compiler,
    DatasetValidationStore datasets,
    DatasetValidationService validationService)
{
    public async Task<AiRegressionResult> RunAsync(
        WorkflowDefinition workflow,
        string? datasetId,
        CancellationToken ct,
        WorkflowDefinition? baselineWorkflow = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var now = DateTimeOffset.UtcNow;

        // 1. 编译校验
        var compileWarnings = new List<string>();
        try
        {
            var compiled = compiler.Compile(workflow);
            foreach (var w in compiled.Warnings)
            {
                compileWarnings.Add($"{w.Code}: {w.Message}{(w.NodeId is null ? string.Empty : $" (node {w.NodeId})")}");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return new AiRegressionResult(
                Status: AiRegressionStatuses.Failed,
                CompilePassed: false,
                CompileErrors: [ex.Message],
                CompileWarnings: compileWarnings,
                DatasetId: datasetId,
                ValidationRunId: null,
                TotalSamples: 0,
                PassedSamples: 0,
                Accuracy: null,
                FalseOkRate: null,
                FalseNgRate: null,
                P99DurationMs: null,
                Message: $"执行后工作流编译失败：{ex.Message}",
                ExecutedAt: now);
        }

        if (string.IsNullOrWhiteSpace(datasetId))
        {
            return new AiRegressionResult(
                Status: AiRegressionStatuses.CompileOnly,
                CompilePassed: true,
                CompileErrors: [],
                CompileWarnings: compileWarnings,
                DatasetId: null,
                ValidationRunId: null,
                TotalSamples: 0,
                PassedSamples: 0,
                Accuracy: null,
                FalseOkRate: null,
                FalseNgRate: null,
                P99DurationMs: null,
                Message: "工作流编译校验通过；未绑定验证数据集，仅通过编译校验。",
                ExecutedAt: now);
        }

        // 2. 启动数据集离线回归并轮询完成
        var trimmedDatasetId = datasetId.Trim();
        ValidationRunRecord run;
        try
        {
            var started = await validationService.StartAsync(
                trimmedDatasetId,
                new ValidationRunRequest(Workflow: workflow),
                ct).ConfigureAwait(false);
            run = await PollRunAsync(started, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new AiRegressionResult(
                Status: AiRegressionStatuses.Cancelled,
                CompilePassed: true,
                CompileErrors: [],
                CompileWarnings: compileWarnings,
                DatasetId: trimmedDatasetId,
                ValidationRunId: null,
                TotalSamples: 0,
                PassedSamples: 0,
                Accuracy: null,
                FalseOkRate: null,
                FalseNgRate: null,
                P99DurationMs: null,
                Message: "回归测试已取消。",
                ExecutedAt: DateTimeOffset.UtcNow);
        }

        IReadOnlyList<OptimizationSampleOutcome>? baselineOutcomes = null;
        if (baselineWorkflow is not null && string.Equals(run.Status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            var baseStarted = await validationService.StartAsync(
                trimmedDatasetId,
                new ValidationRunRequest(Workflow: baselineWorkflow),
                ct).ConfigureAwait(false);
            var baseRun = await PollRunAsync(baseStarted, ct).ConfigureAwait(false);
            if (string.Equals(baseRun.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                baselineOutcomes = ToOutcomes(baseRun.Results);
            }
        }

        var outcomes = ToOutcomes(run.Results);
        var summary = run.Summary;
        var trial = new OptimizationTrial(
            CandidateId: run.RunId,
            P99CycleTimeMs: summary?.P99DurationMs,
            CycleTimeMs: summary?.P99DurationMs);
        var (status, metrics, sampleDiff, message) = SolutionAcceptanceEvaluator.EvaluateRegression(
            run.Status,
            outcomes,
            trial,
            criteria: null,
            baselineOutcomes: baselineOutcomes,
            runError: run.Error);

        var passedSamples = summary is null ? 0 : summary.TrueOk + summary.TrueNg;
        var totalSamples = summary?.Total ?? run.RequestedCount;

        return new AiRegressionResult(
            Status: status,
            CompilePassed: true,
            CompileErrors: [],
            CompileWarnings: compileWarnings,
            DatasetId: trimmedDatasetId,
            ValidationRunId: run.RunId,
            TotalSamples: totalSamples,
            PassedSamples: passedSamples,
            Accuracy: metrics.JudgedAccuracy,
            FalseOkRate: metrics.FalseNegativeRate,
            FalseNgRate: metrics.FalsePositiveRate,
            P99DurationMs: metrics.P99CycleTimeMs ?? summary?.P99DurationMs,
            Message: message,
            ExecutedAt: DateTimeOffset.UtcNow,
            Coverage: metrics.Coverage,
            EvidenceIssues: metrics.EvidenceIssues,
            SampleDiff: sampleDiff);
    }

    private async Task<ValidationRunRecord> PollRunAsync(ValidationRunRecord run, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (run.Status is "Running" or "Pending" && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            run = await datasets.GetRunAsync(run.RunId, includeResults: false, ct).ConfigureAwait(false);
        }
        return await datasets.GetRunAsync(run.RunId, includeResults: true, ct).ConfigureAwait(false);
    }

    private static IReadOnlyList<OptimizationSampleOutcome> ToOutcomes(IReadOnlyList<ValidationResultRecord>? results)
        => results is null
            ? []
            : results.Select(r => new OptimizationSampleOutcome(
                r.ItemId,
                r.ExpectedDisposition,
                r.ActualDisposition,
                r.Success,
                r.DurationMs,
                Error: r.Error)).ToArray();
}
