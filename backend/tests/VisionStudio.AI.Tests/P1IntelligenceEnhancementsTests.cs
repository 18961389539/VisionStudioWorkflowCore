using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;

namespace VisionStudio.AI.Tests;

public sealed class P1IntelligenceEnhancementsTests
{
    [Fact]
    public async Task P1_01_OnnxAdvisor_AppliesTaskSpecificRulesForClassificationSegmentationPoseAndDetection()
    {
        var advisor = new OnnxDetectionTuningAdvisor();

        // 1. 分类任务：Top1-Top2 间隔小 + 高拒识率
        var cls = await advisor.DiagnoseAsync(new NodeDiagnosisContext(
            "cls-1", "inference.classification",
            Metrics: new Dictionary<string, double> { ["top1Confidence"] = 0.55, ["top2Confidence"] = 0.48, ["rejectionRate"] = 0.22 }),
            CancellationToken.None);
        Assert.Contains(cls.Findings, f => f.ReasonCode == "classification-low-margin");
        Assert.Contains(cls.Findings, f => f.ReasonCode == "classification-high-rejection");

        // 2. 分割任务：前景占比过小 + 碎片化连通域 + 低 IoU
        var seg = await advisor.DiagnoseAsync(new NodeDiagnosisContext(
            "seg-1", "inference.segmentation",
            Metrics: new Dictionary<string, double> { ["maskAreaRatio"] = 0.001, ["fragmentCount"] = 14, ["meanIou"] = 0.58 }),
            CancellationToken.None);
        Assert.Contains(seg.Findings, f => f.ReasonCode == "segmentation-mask-area-abnormal");
        Assert.Contains(seg.Findings, f => f.ReasonCode == "segmentation-fragmented-masks");
        Assert.Contains(seg.Findings, f => f.ReasonCode == "segmentation-low-iou");
        Assert.Contains(seg.Recommendations, r => r.Parameter == "maskThreshold");
        Assert.Contains(seg.Recommendations, r => r.Parameter == "minArea");

        // 3. 姿态任务：关键点缺失率高 + 平均误差大
        var pose = await advisor.DiagnoseAsync(new NodeDiagnosisContext(
            "pose-1", "inference.pose",
            Metrics: new Dictionary<string, double> { ["keypointMissingRatio"] = 0.25, ["keypointMeanConfidence"] = 0.35, ["poseErrorPx"] = 4.6 }),
            CancellationToken.None);
        Assert.Contains(pose.Findings, f => f.ReasonCode == "pose-keypoints-missing");
        Assert.Contains(pose.Findings, f => f.ReasonCode == "pose-high-localization-error");
        Assert.Contains(pose.Recommendations, r => r.Parameter == "keypointThreshold");

        // 4. 检测任务：漏检 + NMS 重复框
        var det = await advisor.DiagnoseAsync(new NodeDiagnosisContext(
            "det-1", "inference.detection",
            Metrics: new Dictionary<string, double> { ["missedRatio"] = 0.25, ["duplicateRatio"] = 0.30 }),
            CancellationToken.None);
        Assert.Contains(det.Findings, f => f.ReasonCode == "missed-detections");
        Assert.Contains(det.Findings, f => f.ReasonCode == "nms-insufficient");
        Assert.Contains(det.Recommendations, r => r.Parameter == "nmsThreshold");
    }

    [Fact]
    public async Task P1_03_CaseMemory_RecommendsParametersBasedOnRealEffectiveness()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"ai-case-mem-{Guid.NewGuid():N}.json");
        try
        {
            var store = new AiCaseMemoryStore(tempFile);
            await store.RecordAsync(new AiCaseMemoryEntry(
                CaseId: "case-low-gain",
                Title: "圆孔反光调参 A",
                SymptomSummary: "局部反光导致圆孔漏检",
                NodeTypes: ["measure.caliperCircle"],
                WorkflowId: "wf-1",
                PlanId: "p-1",
                Changes: [new AiStructuredParameterChange("chg-1", "c1", "measure.caliperCircle", "Circle", "minContrast", JsonSerializer.SerializeToElement(12), JsonSerializer.SerializeToElement(10), "Update", "Low", "Algorithm", "微调", ["c1"])],
                RegressionAccuracy: 0.85,
                Tags: ["反光"],
                ResolutionSummary: "效果一般",
                CreatedBy: "eng",
                CreatedAt: DateTimeOffset.UtcNow.AddDays(-2),
                BaselineAccuracy: 0.82,
                BaselineFalseNegativeRate: 0.15,
                RegressionFalseNegativeRate: 0.10));

            await store.RecordAsync(new AiCaseMemoryEntry(
                CaseId: "case-high-gain",
                Title: "圆孔反光调参 B",
                SymptomSummary: "局部反光导致圆孔有效边缘减少",
                NodeTypes: ["measure.caliperCircle"],
                WorkflowId: "wf-2",
                PlanId: "p-2",
                Changes: [new AiStructuredParameterChange("chg-2", "c1", "measure.caliperCircle", "Circle", "minContrast", JsonSerializer.SerializeToElement(12), JsonSerializer.SerializeToElement(7), "Update", "Low", "Algorithm", "显著降低漏检", ["c1"])],
                RegressionAccuracy: 0.99,
                Tags: ["反光"],
                ResolutionSummary: "零漏检通过",
                CreatedBy: "eng",
                CreatedAt: DateTimeOffset.UtcNow,
                BaselineAccuracy: 0.80,
                BaselineFalseNegativeRate: 0.20,
                RegressionFalseNegativeRate: 0.00));

            var recs = await store.RecommendFromHistoryAsync("反光 圆孔", ["measure.caliperCircle"]);
            Assert.NotEmpty(recs);
            Assert.Equal("7", recs[0].RecommendedValue);
            Assert.Equal("minContrast", recs[0].Parameter);
            Assert.True(recs[0].AverageAccuracyGain > 0.1);
            Assert.True(recs[0].AverageFalseNegativeReduction >= 0.2);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void P1_05_DiagnosticNarrator_RejectsFabricatedNumbersAndAlteredRecommendations()
    {
        var input = new CircleDiagnosticInput(
            NodeId: "circle-1",
            NominalRadius: 100,
            FitError: 0.3,
            CaliperCount: 72,
            ValidCaliperCount: 32,
            MinContrast: 12,
            MeanEdgeContrast: 8.2,
            MaxAngularGapDeg: 165,
            MaxAngularGapLimitDeg: 90,
            Found: false);
        var analysis = CircleTuningAdvisor.Advise(input);

        // 1. 合法叙述（全部数值关联真实运行数据/规则建议）应通过
        var validText = "当前未找到圆，最大角度缺口 165° 超过允许值 90°。建议将 caliperCount 调整为 144，将 minContrast 调整为 7。";
        var (ok, okNote) = DiagnosticNarrator.ValidateCircleNarrativeEvidence(validText, analysis, input);
        Assert.True(ok, okNote);

        // 2. 编造未在真实数据中出现的数值（如 88.88）应被拦截
        var hallucinatedText = "分析显示局部反光指数高达 88.88，最大角度缺口 165°。";
        var (badHallucination, note1) = DiagnosticNarrator.ValidateCircleNarrativeEvidence(hallucinatedText, analysis, input);
        Assert.False(badHallucination);
        Assert.Contains("88.88", note1);

        // 3. 篡改规则建议值（如将 minContrast 建议改为 3 而非规则给出的 7）应被拦截
        var alteredText = "建议将 minContrast 调整为 3 以提高召回。";
        var (badAltered, note2) = DiagnosticNarrator.ValidateCircleNarrativeEvidence(alteredText, analysis, input);
        Assert.False(badAltered);
        Assert.Contains("minContrast", note2);
    }
}
