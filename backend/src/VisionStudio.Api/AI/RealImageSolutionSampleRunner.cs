using VisionStudio.Abstractions;
using VisionStudio.AI.Workflow;
using VisionStudio.Api.Media;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using VisionStudio.Optimization;

namespace VisionStudio.Api.AI;

/// <summary>
/// 真实图像方案验证执行器：
/// 将 AI 生成的候选检测工作流在 OfflineReplayService 中对媒体库/上传的真实图像进行隔离回放，
/// 不写生产追溯、不触发任何设备动作。
/// </summary>
public sealed class RealImageSolutionSampleRunner(
    OfflineReplayService replay,
    MediaLibraryService media) : ISolutionCandidateSampleRunner
{
    public async Task<OptimizationSampleOutcome> RunAsync(
        string planId,
        WorkflowDefinition workflow,
        OptimizationDatasetItem item,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.SourceRef))
        {
            return new OptimizationSampleOutcome(
                item.ItemId, item.ExpectedDisposition, "ERROR", false, 0,
                Error: $"样本 '{item.ItemId}' 缺少图像引用 (SourceRef)。");
        }

        var traceSource = $"AiSolution:{planId}";
        OfflineReplayResult result;

        if (string.Equals(item.SourceKind, "TRACE", StringComparison.OrdinalIgnoreCase))
        {
            result = await replay.ExecuteAsync(
                item.SourceRef,
                new OfflineReplayRequest(workflow, new VisionRunOptions(DebugRunMode.Full) { CaptureReplayInput = false }),
                traceSource,
                ct,
                persistReplayInput: false,
                persistTrace: false).ConfigureAwait(false);
        }
        else
        {
            var path = File.Exists(item.SourceRef)
                ? item.SourceRef
                : media.ResolveItemPath(item.SourceRef);
            result = await replay.ExecuteImageAsync(
                item.SourceRef,
                path,
                workflow,
                traceSource,
                new VisionRunOptions(DebugRunMode.Full) { CaptureReplayInput = false },
                ct,
                persistReplayInput: false,
                persistTrace: false).ConfigureAwait(false);
        }

        if (!result.Success)
        {
            return new OptimizationSampleOutcome(
                item.ItemId,
                item.ExpectedDisposition,
                "ERROR",
                false,
                result.TotalDurationMs,
                Error: result.Error ?? result.HaltReason ?? "工作流执行失败");
        }

        var actualDisposition = QualityDispositions.ToWireString(
            QualityDispositions.Resolve(result.Success, result.QualityDisposition));
        var defectTypes = ReplayOptimizationSampleRunner.ExtractDetectedDefectTypes(result.NodeReports);

        return new OptimizationSampleOutcome(
            ItemId: item.ItemId,
            ExpectedDisposition: item.ExpectedDisposition,
            ActualDisposition: actualDisposition,
            Success: true,
            DurationMs: result.TotalDurationMs,
            DetectedDefectTypes: defectTypes);
    }
}
