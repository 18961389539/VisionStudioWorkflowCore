using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Workflow;

public sealed record FailureAnalysisResult(
    IReadOnlyList<FailureSampleAttribution> Attributions,
    string Summary,
    string Source,
    WorkflowDefinition RefinedWorkflow,
    string RefinementNote);

/// <summary>
/// 失败样本分析与候选配方再生成器：
/// 针对独立验证集中的漏检（FN）、过杀（FP）、执行错误与节拍超标样本，
/// 结合图像质量报告归因根因（可选 LLM 增强解释），并生成调整后的新候选工作流。
/// </summary>
public sealed class FailureSampleAnalyzer(IAiModelClient? modelClient = null)
{
    public async Task<FailureAnalysisResult> AnalyzeAndRefineAsync(
        WorkflowDefinition currentWorkflow,
        OptimizationTrial trial,
        IReadOnlyList<OptimizationSampleOutcome> outcomes,
        ImageQualityReport? quality,
        SolutionAcceptanceCriteria criteria,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(currentWorkflow);
        ArgumentNullException.ThrowIfNull(trial);
        ArgumentNullException.ThrowIfNull(outcomes);

        var attributions = new List<FailureSampleAttribution>();
        var fnCount = 0;
        var fpCount = 0;
        var errCount = 0;

        foreach (var outcome in outcomes)
        {
            if (!outcome.Success || string.Equals(outcome.ActualDisposition, "ERROR", StringComparison.OrdinalIgnoreCase))
            {
                errCount++;
                attributions.Add(new FailureSampleAttribution(
                    outcome.ItemId,
                    outcome.ExpectedDisposition,
                    outcome.ActualDisposition,
                    "ERROR",
                    $"节点执行失败：{outcome.Error ?? "未知错误"}",
                    "放宽定位/边缘最小有效点阈值或补充前置图像滤波。",
                    outcome.DurationMs,
                    outcome.Error));
            }
            else if (string.Equals(outcome.ExpectedDisposition, "NG", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(outcome.ActualDisposition, "NG", StringComparison.OrdinalIgnoreCase))
            {
                fnCount++;
                attributions.Add(new FailureSampleAttribution(
                    outcome.ItemId,
                    outcome.ExpectedDisposition,
                    outcome.ActualDisposition,
                    "FN",
                    quality is { AverageContrast: < 22 }
                        ? "低对比度样本导致缺陷特征未触发阈值/卡尺边界（漏检）。"
                        : "当前判定阈值或最小缺陷面积偏严格，导致轻微缺陷漏检。",
                    "下调检测阈值与最小对比度/最小面积，提高缺陷检出灵敏度。",
                    outcome.DurationMs));
            }
            else if (string.Equals(outcome.ExpectedDisposition, "OK", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(outcome.ActualDisposition, "NG", StringComparison.OrdinalIgnoreCase))
            {
                fpCount++;
                attributions.Add(new FailureSampleAttribution(
                    outcome.ItemId,
                    outcome.ExpectedDisposition,
                    outcome.ActualDisposition,
                    "FP",
                    quality is { MaxOverexposedRatio: > 0.08 }
                        ? "局部反光/过曝伪影被误判为缺陷（过杀）。"
                        : "噪声或微小边缘波动触发了误报警（过杀）。",
                    "提高最小面积/拟合误差容限，并前置高斯降噪抑制伪影。",
                    outcome.DurationMs));
            }
        }

        var p99 = trial.P99CycleTimeMs ?? trial.CycleTimeMs;
        var cycleExceeded = criteria.MaxP99CycleTimeMs is { } maxMs && p99 is > 0 && p99.Value > maxMs;

        var refined = RefineWorkflow(currentWorkflow, fnCount, fpCount, errCount, cycleExceeded);
        var summary = $"失败分析：FN(漏检)={fnCount}，FP(过杀)={fpCount}，执行异常={errCount}"
            + (cycleExceeded ? $"，P99节拍({p99:0.#}ms)超上限({criteria.MaxP99CycleTimeMs:0.#}ms)" : "")
            + "。";
        var refinementNote = BuildRefinementNote(fnCount, fpCount, errCount, cycleExceeded);
        var source = "LocalRules";

        if (modelClient is not null && attributions.Count > 0)
        {
            var aiSummary = await TrySummarizeWithModelAsync(summary, attributions, quality, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(aiSummary))
            {
                summary = $"{summary} AI 归因：{aiSummary}";
                source = $"Hybrid({modelClient.Descriptor.Id})";
            }
        }

        return new FailureAnalysisResult(attributions, summary, source, refined, refinementNote);
    }

    private static WorkflowDefinition RefineWorkflow(
        WorkflowDefinition workflow,
        int fnCount,
        int fpCount,
        int errCount,
        bool cycleExceeded)
    {
        var updatedNodes = new List<NodeDefinition>(workflow.Nodes.Count);
        foreach (var node in workflow.Nodes)
        {
            var parameters = node.Parameters is null
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(node.Parameters, StringComparer.Ordinal);
            if (node.Type.Equals("match.template", StringComparison.OrdinalIgnoreCase))
            {
                var currentScore = ReadDouble(parameters, "minScore", 0.65);
                var nextScore = errCount > 0 || fnCount > fpCount
                    ? Math.Max(0.4, Math.Round(currentScore - 0.08, 2))
                    : Math.Min(0.85, Math.Round(currentScore + 0.04, 2));
                parameters["minScore"] = JsonSerializer.SerializeToElement(nextScore);
            }
            else if (node.Type.Equals("image.threshold", StringComparison.OrdinalIgnoreCase))
            {
                var key = parameters.ContainsKey("threshold") ? "threshold" : "thresholdMin";
                var currentMin = ReadDouble(parameters, key, 85);
                var nextMin = fnCount >= fpCount
                    ? Math.Max(25, Math.Round(currentMin - 15, 1))
                    : Math.Min(210, Math.Round(currentMin + 15, 1));
                parameters[key] = JsonSerializer.SerializeToElement(nextMin);
            }
            else if (node.Type.Equals("measure.caliperCircle", StringComparison.OrdinalIgnoreCase))
            {
                var contrast = ReadDouble(parameters, "minContrast", 10);
                var nextContrast = fnCount >= fpCount
                    ? Math.Max(3, Math.Round(contrast - 3, 1))
                    : Math.Min(30, Math.Round(contrast + 3, 1));
                parameters["minContrast"] = JsonSerializer.SerializeToElement(nextContrast);

                if (cycleExceeded)
                {
                    var calipers = (int)ReadDouble(parameters, "caliperCount", 72);
                    parameters["caliperCount"] = JsonSerializer.SerializeToElement(Math.Max(24, calipers / 2));
                }
            }
            else if (node.Type.Equals("region.blob", StringComparison.OrdinalIgnoreCase))
            {
                var minArea = ReadDouble(parameters, "minArea", 50);
                var nextArea = fnCount >= fpCount
                    ? Math.Max(10, Math.Round(minArea * 0.65, 1))
                    : Math.Min(5000, Math.Round(minArea * 1.35, 1));
                parameters["minArea"] = JsonSerializer.SerializeToElement(nextArea);
            }

            updatedNodes.Add(node with { Parameters = parameters });
        }

        return workflow with
        {
            Name = workflow.Name.Contains("(优化)", StringComparison.Ordinal) ? workflow.Name : $"{workflow.Name}(优化)",
            Nodes = updatedNodes
        };
    }

    private static string BuildRefinementNote(int fnCount, int fpCount, int errCount, bool cycleExceeded)
    {
        var actions = new List<string>();
        if (errCount > 0 || fnCount > fpCount)
            actions.Add("下调匹配/边缘/灰度阈值以消除漏检与定位失败");
        else if (fpCount > 0)
            actions.Add("收紧阈值与最小缺陷面积以抑制过杀");
        if (cycleExceeded)
            actions.Add("降低卡尺采样点数以压缩 P99 节拍");
        return actions.Count == 0 ? "微调候选参数进行下一轮独立验证" : string.Join("；", actions);
    }

    private async Task<string?> TrySummarizeWithModelAsync(
        string statsSummary,
        List<FailureSampleAttribution> attributions,
        ImageQualityReport? quality,
        CancellationToken ct)
    {
        try
        {
            var health = await modelClient!.CheckHealthAsync(ct).ConfigureAwait(false);
            if (!health.Online) return null;

            var sampleLines = string.Join("; ", attributions.Take(5).Select(a => $"{a.SampleId}:{a.FailureKind}({a.SuspectedCause})"));
            var qualityLine = quality is { AnalyzedCount: > 0 }
                ? $"亮度={quality.AverageBrightness}, 对比度={quality.AverageContrast}, 清晰度={quality.AverageSharpness}"
                : "无图像质量统计";
            var response = await modelClient.CompleteAsync(new AiCompletionRequest(
                Purpose: "FailureSampleAttribution",
                SystemPrompt: "你是工业视觉算法调优专家。请根据失败统计给出不超过100字的中文调参建议。",
                UserPrompt: $"{statsSummary}\n图像质量：{qualityLine}\n典型失败：{sampleLines}",
                ContainsCustomerImage: false,
                MaxOutputChars: 240), ct).ConfigureAwait(false);

            return response.Success && !string.IsNullOrWhiteSpace(response.Text)
                ? response.Text.Trim()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static double ReadDouble(IReadOnlyDictionary<string, JsonElement> parameters, string key, double fallback)
    {
        if (!parameters.TryGetValue(key, out var elem)) return fallback;
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out var v)) return v;
        return fallback;
    }
}
