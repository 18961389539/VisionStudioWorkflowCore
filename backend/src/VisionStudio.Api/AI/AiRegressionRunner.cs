using VisionStudio.AI.Abstractions;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.AI;

/// <summary>
/// AI 修改计划执行后的自动回归测试执行器：
/// 1) 强制执行工作流编译与静态校验；
/// 2) 若关联了验证数据集（datasetId），自动触发离线回放回归并等待结果摘要。
/// </summary>
public sealed class AiRegressionRunner(
    VisionWorkflowCompiler compiler,
    DatasetValidationStore datasets,
    DatasetValidationService validationService)
{
    public async Task<AiRegressionResult> RunAsync(
        WorkflowDefinition workflow,
        string? datasetId,
        CancellationToken ct)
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
                Status: "Failed",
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
                Status: "SkippedNoDataset",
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
                Message: "工作流编译校验通过；未绑定验证数据集，跳过样本回归测试。",
                ExecutedAt: now);
        }

        // 2. 启动数据集离线回归并轮询完成
        var trimmedDatasetId = datasetId.Trim();
        var run = await validationService.StartAsync(
            trimmedDatasetId,
            new ValidationRunRequest(Workflow: workflow),
            ct).ConfigureAwait(false);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (run.Status is "Running" or "Pending" && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            run = await datasets.GetRunAsync(run.RunId, includeResults: false, ct).ConfigureAwait(false);
        }

        var summary = run.Summary;
        var passedSamples = summary is null ? 0 : summary.TrueOk + summary.TrueNg;
        var totalSamples = summary?.Total ?? run.RequestedCount;
        var isCompleted = string.Equals(run.Status, "Completed", StringComparison.OrdinalIgnoreCase);
        var hasErrors = (summary?.Errors ?? 0) > 0 || (summary?.FalseOk ?? 0) > 0 || (summary?.FalseNg ?? 0) > 0;
        var status = isCompleted && !hasErrors ? "Passed" : "Failed";
        var message = isCompleted
            ? $"回归测试完成：样本 {passedSamples}/{totalSamples} 通过，准确率 {(summary?.Accuracy ?? 0):P1}，漏检率 {(summary?.FalseOkRate ?? 0):P1}。"
            : $"回归测试未在预期内通过（状态：{run.Status}，错误：{run.Error ?? "无"}）。";

        return new AiRegressionResult(
            Status: status,
            CompilePassed: true,
            CompileErrors: [],
            CompileWarnings: compileWarnings,
            DatasetId: trimmedDatasetId,
            ValidationRunId: run.RunId,
            TotalSamples: totalSamples,
            PassedSamples: passedSamples,
            Accuracy: summary?.Accuracy,
            FalseOkRate: summary?.FalseOkRate,
            FalseNgRate: summary?.FalseNgRate,
            P99DurationMs: summary?.P99DurationMs,
            Message: message,
            ExecutedAt: DateTimeOffset.UtcNow);
    }
}
