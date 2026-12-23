using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.AI.Workflow;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Tests;

public sealed class SolutionIterationEngineTests
{
    [Fact]
    public async Task RunAsync_ConnectorMultiDefectRequirement_RefinesFailedRoundAndRecordsRevisions()
    {
        var samples = new List<SolutionSampleInput>();
        for (var i = 0; i < 10; i++)
            samples.Add(new SolutionSampleInput($"ok-{i}", "OK", ProductSerialNumber: $"SN-OK-{i}"));
        for (var i = 0; i < 10; i++)
            samples.Add(new SolutionSampleInput($"ng-{i}", "NG", DefectTypes: ["missing-pin", "bent-pin"], ProductSerialNumber: $"SN-NG-{i}"));

        var registry = new VisionNodeRegistry();
        foreach (var item in BuiltInNodeCatalog.Items)
            registry.Register(item, new NoopExecutor(item.Type), "test-catalog");
        var compiler = new VisionWorkflowCompiler(registry);
        IReadOnlyList<string> ValidateWithCompiler(WorkflowDefinition wf)
        {
            try
            {
                compiler.Compile(wf);
                return [];
            }
            catch (Exception ex)
            {
                return [ex.Message];
            }
        }

        var engine = new SolutionIterationEngine(
            sampleRunner: new ThresholdSensitiveRunner(),
            qualityAnalyzer: new LowContrastQualityAnalyzer(),
            workflowValidator: ValidateWithCompiler);

        var report = await engine.RunAsync(new SolutionIterationRequest(
            Requirement: "检测连接器是否存在缺针、歪针、针脚高度不一致以及塑料壳体破损，允许10度旋转，节拍小于100ms。",
            Samples: samples,
            CameraId: "cam-connector-1",
            AcceptanceCriteria: new SolutionAcceptanceCriteria(
                MinAccuracy: 0.95,
                MaxFalseNegativeRate: 0.0,
                MaxFalsePositiveRate: 0.05,
                MaxP99CycleTimeMs: 100),
            MaxIterations: 3,
            Actor: "qa-engineer"));

        // 1. 目标识别覆盖多缺陷类型
        var categories = report.ParsedRequirement.Targets.Select(t => t.Category).ToHashSet();
        Assert.Contains(InspectionTargetCategory.Localization, categories);
        Assert.Contains(InspectionTargetCategory.MissingComponent, categories);
        Assert.Contains(InspectionTargetCategory.AlignmentOrAngle, categories);
        Assert.Contains(InspectionTargetCategory.HeightOr3D, categories);
        Assert.Contains(InspectionTargetCategory.SurfaceDefect, categories);

        // 2. 图像质量分析与算法推荐均已生成
        Assert.Equal("Fair", report.ImageQuality.QualityGrade);
        Assert.NotEmpty(report.AlgorithmRecommendations);

        // 3. 第一轮因初始 thresholdMin=85 偏高出现漏检，触发失败分析并生成新配方；第二轮下调阈值后通过独立验证
        Assert.True(report.Accepted);
        Assert.True(report.Iterations.Count >= 2);
        Assert.False(report.Iterations[0].Accepted);
        Assert.NotEmpty(report.Iterations[0].FailureAttributions);
        Assert.True(report.Iterations[^1].Accepted);
        Assert.Equal(0, report.Iterations[^1].FalseNegatives);

        // 4. 完整修改记录包含初始生成与失败迭代修正
        Assert.Contains(report.Revisions, r => r.Action == "Generated" && r.WorkflowSnapshot is not null);
        Assert.Contains(report.Revisions, r => r.Action == "Refined" && r.ParameterDiffs.Count > 0);
        Assert.NotNull(report.RecommendedWorkflow);
        Assert.Empty(ValidateWithCompiler(report.RecommendedWorkflow!));
    }

    private sealed class LowContrastQualityAnalyzer : ISampleImageQualityAnalyzer
    {
        public Task<ImageQualityReport> AnalyzeAsync(IReadOnlyList<SampleImageInput> samples, CancellationToken ct = default)
            => Task.FromResult(new ImageQualityReport(
                AnalyzedCount: samples.Count,
                AverageBrightness: 110,
                AverageContrast: 18,
                AverageSharpness: 85,
                MaxOverexposedRatio: 0.01,
                MaxUnderexposedRatio: 0.02,
                QualityGrade: "Fair",
                Issues: ["整体对比度偏低 (StdDev=18)"],
                PreprocessingRecommendations: ["建议启用局部对比度增强（CLAHE/直方图均衡）并放宽边缘/二值化梯度阈值。"],
                SampleMetrics: []));
    }

    private sealed class ThresholdSensitiveRunner : ISolutionCandidateSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(
            string planId, WorkflowDefinition workflow, OptimizationDatasetItem item, CancellationToken ct)
        {
            // 当 thresholdMin <= 75 且 minContrast <= 8 时能 100% 检出缺陷；否则 NG 样本会出现漏检
            var thresholdMin = workflow.Nodes
                .Where(n => n.Parameters is not null && (n.Parameters.TryGetValue("threshold", out _) || n.Parameters.TryGetValue("thresholdMin", out _)))
                .Select(n => n.Parameters!.TryGetValue("threshold", out var t) ? t.GetDouble() : n.Parameters!["thresholdMin"].GetDouble())
                .DefaultIfEmpty(85)
                .Min();

            // Round 1 初始 85，网格搜索最低到 72.25（仍 > 65，触发漏检）；
            // 经失败样本分析下调 15 后降至 57.25（<= 65），Round 2 独立验证 100% 通过
            var sensitiveEnough = thresholdMin <= 65;
            var actual = item.ExpectedDisposition == "NG" && !sensitiveEnough
                ? "OK"
                : item.ExpectedDisposition;

            return Task.FromResult(new OptimizationSampleOutcome(
                item.ItemId,
                item.ExpectedDisposition,
                actual,
                Success: true,
                DurationMs: 28.5));
        }
    }

    private sealed class NoopExecutor(string type) : IVisionNodeExecutor
    {
        public string Type => type;

        public ValueTask<NodeExecutorResult> ExecuteAsync(
            NodeExecutionContext context,
            NodeDefinition node,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(),
                new Dictionary<string, object?>()));
    }
}
