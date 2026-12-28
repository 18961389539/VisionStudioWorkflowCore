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
            qualityAnalyzer: new LowContrastQualityAnalyzer(hasDepthChannel: true),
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

    [Fact]
    public async Task RunAsync_MissingDepthMapFor3DHeight_BlocksFullAcceptanceWithCoverageWarning()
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
            qualityAnalyzer: new LowContrastQualityAnalyzer(hasDepthChannel: false),
            workflowValidator: ValidateWithCompiler);

        var report = await engine.RunAsync(new SolutionIterationRequest(
            Requirement: "检测连接器缺针、歪针、针脚高度、字符检查、外壳划痕。",
            Samples: samples,
            CameraId: "cam-connector-2",
            AcceptanceCriteria: new SolutionAcceptanceCriteria(MinAccuracy: 0.95, MaxFalseNegativeRate: 0.0, MaxFalsePositiveRate: 0.05),
            MaxIterations: 3,
            Actor: "qa-engineer"));

        Assert.False(report.Accepted);
        Assert.NotNull(report.EvidenceIssues);
        Assert.Contains(report.EvidenceIssues!, issue => issue.Contains("missing-requirement-coverage", StringComparison.Ordinal) && issue.Contains("缺少深度图", StringComparison.Ordinal));
    }

    [Fact]
    public void CompositeWorkflowGenerator_MapsAllCategoriesAndKeepsAllTargetsInLightweightCandidate()
    {
        var registry = new VisionNodeRegistry();
        foreach (var item in BuiltInNodeCatalog.Items)
            registry.Register(item, new NoopExecutor(item.Type), "test-catalog");
        var compiler = new VisionWorkflowCompiler(registry);
        IReadOnlyList<string> ValidateWithCompiler(WorkflowDefinition wf)
        {
            try { compiler.Compile(wf); return []; }
            catch (Exception ex) { return [ex.Message]; }
        }

        var parsed = new RequirementParseResult(
            Requirement: "综合检测",
            Targets:
            [
                new("loc", "基准定位", InspectionTargetCategory.Localization, ["定位"]),
                new("dim", "孔径检测", InspectionTargetCategory.Dimension, ["直径"]),
                new("ocr", "字符检查", InspectionTargetCategory.OcrOrCode, ["OCR"]),
                new("pin", "缺针检测", InspectionTargetCategory.MissingComponent, ["缺针"]),
                new("ang", "歪针偏角", InspectionTargetCategory.AlignmentOrAngle, ["偏角"]),
                new("scr", "外壳划痕", InspectionTargetCategory.SurfaceDefect, ["划痕"])
            ],
            AllowedRotationDeg: 10,
            MaxCycleTimeMs: 100,
            ZeroEscapeRequired: true,
            MinAccuracy: 0.95,
            MaxFalsePositiveRate: 0.05,
            ReasoningSource: "test",
            Notes: []);

        var generator = new CompositeWorkflowGenerator(ValidateWithCompiler);
        var candidates = generator.GenerateCandidates(parsed, null, [], "cam-1", maxCandidates: 3);

        Assert.Equal(3, candidates.Count);
        foreach (var candidate in candidates)
        {
            Assert.True(candidate.Compiled, string.Join("; ", candidate.CompileErrors));
            Assert.True(candidate.AllRequirementsCovered);
            // 轻量方案也不得丢弃超过 2 个的检测目标
            Assert.Contains("value.arithmetic", candidate.Algorithms);
            Assert.Contains("recognition.ocr", candidate.Algorithms);
            Assert.Contains("region.connectedComponents", candidate.Algorithms);
            Assert.Contains("measure.caliperLine", candidate.Algorithms);
            Assert.Contains("defect.scratch", candidate.Algorithms);
        }
    }

    [Fact]
    public void TunableParameterCatalog_ForbidsGeometryAndTolerance_SelectsWhitelistedParameters()
    {
        Assert.False(TunableParameterCatalog.IsAllowed("measure.caliperCircle", "centerX"));
        Assert.False(TunableParameterCatalog.IsAllowed("measure.caliperCircle", "centerY"));
        Assert.False(TunableParameterCatalog.IsAllowed("measure.caliperCircle", "radius"));
        Assert.True(TunableParameterCatalog.IsAllowed("measure.caliperCircle", "minContrast"));
        Assert.True(TunableParameterCatalog.IsAllowed("measure.caliperCircle", "sigma"));
        Assert.True(TunableParameterCatalog.IsAllowed("measure.caliperCircle", "caliperCount"));
        Assert.True(TunableParameterCatalog.IsAllowed("measure.caliperCircle", "radialBand"));

        Assert.False(TunableParameterCatalog.IsAllowed("value.range", "min"));
        Assert.False(TunableParameterCatalog.IsAllowed("value.range", "max"));

        var circleParams = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["centerX"] = 320,
            ["centerY"] = 240,
            ["radius"] = 60,
            ["caliperCount"] = 72,
            ["minContrast"] = 10,
            ["sigma"] = 1.0
        };
        var selected = TunableParameterCatalog.SelectPrimaryTunableParameter("measure.caliperCircle", circleParams);
        Assert.NotNull(selected);
        Assert.Equal("minContrast", selected!.ParameterName);
        Assert.Equal(4, selected.Min);
        Assert.Equal(30, selected.Max);

        var rangeParams = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["min"] = 9.8,
            ["max"] = 10.2
        };
        Assert.Null(TunableParameterCatalog.SelectPrimaryTunableParameter("value.range", rangeParams));
    }

    [Fact]
    public async Task RunAsync_CaliperCircleDimension_NeverTunesCenterXCenterYOrRadius()
    {
        var samples = new List<SolutionSampleInput>();
        for (var i = 0; i < 10; i++)
            samples.Add(new SolutionSampleInput($"ok-{i}", "OK", ProductSerialNumber: $"SN-OK-{i}"));
        for (var i = 0; i < 10; i++)
            samples.Add(new SolutionSampleInput($"ng-{i}", "NG", DefectTypes: ["diameter-out"], ProductSerialNumber: $"SN-NG-{i}"));

        var observedCenters = new List<(double CenterX, double CenterY, double Radius)>();
        var engine = new SolutionIterationEngine(
            sampleRunner: new CircleParamSpyRunner(observedCenters),
            qualityAnalyzer: new LowContrastQualityAnalyzer(hasDepthChannel: true));

        var report = await engine.RunAsync(new SolutionIterationRequest(
            Requirement: "检测圆孔直径是否超差。",
            Samples: samples,
            CameraId: "cam-circle-1",
            AcceptanceCriteria: new SolutionAcceptanceCriteria(MinAccuracy: 0.9, MaxFalseNegativeRate: 0.0, MaxFalsePositiveRate: 0.1),
            MaxIterations: 2,
            Actor: "qa-engineer"));

        Assert.NotEmpty(observedCenters);
        Assert.All(observedCenters, obs =>
        {
            Assert.Equal(320, obs.CenterX);
            Assert.Equal(240, obs.CenterY);
            Assert.Equal(60, obs.Radius);
        });
        Assert.DoesNotContain(report.Revisions, rev => rev.ParameterDiffs.Any(d =>
            d.ParameterName is "centerX" or "centerY" or "radius"));
    }

    [Fact]
    public void SelectBestCandidate_RanksByConstraintsParetoAndSevenCriteria()
    {
        var wf = new WorkflowDefinition("wf", "wf", [], []);
        var baseParams = new Dictionary<string, double> { ["minContrast"] = 10 };

        OptimizationTrial MakeTrial(
            string id, int tp, int tn, int fp, int fn,
            int review = 0, double std = 0.05, double bias = 0.02, double p99 = 12, double sens = 0.1)
            => new(
                CandidateId: id,
                FalseNegatives: fn,
                FalsePositives: fp,
                TruePositives: tp,
                TrueNegatives: tn,
                MeasurementStdDevPx: std,
                CycleTimeMs: p99,
                MeasurementBiasPx: bias,
                P99CycleTimeMs: p99,
                ParameterSensitivity: sens,
                ReviewCount: review);

        var candidates = new[]
        {
            // 漏检 1 个 -> 应排在 0 漏检之后
            new SolutionIterationEngine.EvaluatedParameterCandidate("c-fn", wf, baseParams, MakeTrial("c-fn", 9, 10, 0, 1), true, 0.1, 0.95),
            // 0 漏检但覆盖率低（有 2 个 review）
            new SolutionIterationEngine.EvaluatedParameterCandidate("c-low-cov", wf, baseParams, MakeTrial("c-low-cov", 10, 8, 0, 0, review: 2), true, 0.1, 1.0),
            // 0 漏检、100% 覆盖、0 误检、重复性 0.02（最优）
            new SolutionIterationEngine.EvaluatedParameterCandidate("c-best", wf, baseParams, MakeTrial("c-best", 10, 10, 0, 0, std: 0.02, bias: 0.01, p99: 10, sens: 0.05), true, 0.05, 1.0),
            // 0 漏检、100% 覆盖、0 误检、重复性 0.08（次优）
            new SolutionIterationEngine.EvaluatedParameterCandidate("c-worse-std", wf, baseParams, MakeTrial("c-worse-std", 10, 10, 0, 0, std: 0.08, bias: 0.01, p99: 10, sens: 0.05), true, 0.05, 1.0)
        };

        var best = SolutionIterationEngine.SelectBestCandidate(candidates);
        Assert.NotNull(best);
        Assert.Equal("c-best", best!.CandidateId);
    }

    private sealed class CircleParamSpyRunner(List<(double CenterX, double CenterY, double Radius)> observed) : ISolutionCandidateSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(
            string planId, WorkflowDefinition workflow, OptimizationDatasetItem item, CancellationToken ct)
        {
            var circle = workflow.Nodes.First(n => n.Type == "measure.caliperCircle");
            observed.Add((
                circle.Parameters!["centerX"].GetDouble(),
                circle.Parameters["centerY"].GetDouble(),
                circle.Parameters["radius"].GetDouble()));
            return Task.FromResult(new OptimizationSampleOutcome(
                item.ItemId, item.ExpectedDisposition, item.ExpectedDisposition, Success: true, DurationMs: 12));
        }
    }

    private sealed class LowContrastQualityAnalyzer(bool hasDepthChannel = false) : ISampleImageQualityAnalyzer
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
                SampleMetrics: hasDepthChannel
                    ? [new SampleImageQualityMetrics("depth-sample", 640, 480, 110, 18, 85, 0.01, 0.02, 1.5, HasDepthChannel: true)]
                    : []));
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
