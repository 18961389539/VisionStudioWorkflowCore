using System.Text.Json;
using VisionStudio.Engine.Analysis;

namespace VisionStudio.Engine.Tests.Analysis;

public sealed class DetectionFailureAnalyzerTests
{
    [Fact]
    public void Analyze_NgToOkFalsePositive_IdentifiesFirstFailingNode_Parameter_AndRequiresIndependentValidation()
    {
        var workflow = new WorkflowDefinition(
            Id: "wf-1",
            Name: "Scratch Inspection",
            Nodes:
            [
                new NodeDefinition("n1", "image.acquire", "采集图像", null, new Dictionary<string, JsonElement>()),
                new NodeDefinition("n2", "defect.scratch", "划痕检测", null, new Dictionary<string, JsonElement>
                {
                    ["minLength"] = JsonSerializer.SerializeToElement(12.0)
                })
            ],
            Edges: [new EdgeDefinition("e1", "n1", "image", "n2", "image")]);

        var reports = new NodeRunReport[]
        {
            new("n1", "image.acquire", true, 10, new Dictionary<string, object?> { ["meanGray"] = 128.0 }, ExecutionSequence: 1),
            new("n2", "defect.scratch", true, 15, new Dictionary<string, object?>
            {
                ["passed"] = false,
                ["defectCount"] = 1,
                ["length"] = 13.8
            }, ExecutionSequence: 2)
        };

        var result = DetectionFailureAnalyzer.Analyze(new FailureAnalysisInput(
            RunId: "run-100",
            OriginalDisposition: "NG",
            UpdatedDisposition: "OK",
            Workflow: workflow,
            NodeReports: reports,
            BaselineMeanBrightness: 125.0,
            CurrentMeanBrightness: 128.0,
            BaselineOffsetX: 100.0,
            BaselineOffsetY: 100.0,
            CurrentOffsetX: 100.5,
            CurrentOffsetY: 99.8,
            HistoricalFalsePositivesCount: 36,
            RecentNgToOkCountForJob: 1));

        Assert.Equal("NG_TO_OK", result.Direction);
        Assert.NotNull(result.FirstFailingNode);
        Assert.Equal("n2", result.FirstFailingNode.NodeId);
        Assert.Equal("划痕检测", result.FirstFailingNode.NodeName);

        Assert.NotNull(result.SuspectParameter);
        Assert.Equal("minLength", result.SuspectParameter.ParameterName);
        Assert.Equal(12.0, result.SuspectParameter.CurrentValue);
        Assert.True(result.SuspectParameter.SuggestedValue > 12.0);

        Assert.True(result.ThresholdProximity.IsNearThreshold);
        Assert.False(result.AlignmentShift.HasShift);
        Assert.False(result.BrightnessAnomaly.HasAnomaly);
        Assert.False(result.NewNormalAppearance.LikelyNewNormalAppearance);

        Assert.NotNull(result.Recommendation);
        Assert.Equal(36, result.Recommendation.HistoricalFalsePositives);
        Assert.True(result.Recommendation.IndependentValidationRequired);
        Assert.False(result.Recommendation.IndependentValidationPassed);
        Assert.False(result.Recommendation.CandidateRecipeEligible);
    }

    [Fact]
    public void Analyze_DetectsAlignmentShift_BrightnessAnomaly_AndNewNormalAppearance()
    {
        var workflow = new WorkflowDefinition(
            Id: "wf-2",
            Name: "Surface Check",
            Nodes:
            [
                new NodeDefinition("n1", "defect.surface", "表面检测", null, new Dictionary<string, JsonElement>
                {
                    ["minArea"] = JsonSerializer.SerializeToElement(50.0)
                })
            ],
            Edges: []);

        var reports = new NodeRunReport[]
        {
            new("n1", "defect.surface", true, 12, new Dictionary<string, object?>
            {
                ["passed"] = false,
                ["area"] = 110.0
            }, ExecutionSequence: 1)
        };

        var shiftedBright = DetectionFailureAnalyzer.Analyze(new FailureAnalysisInput(
            RunId: "run-200",
            OriginalDisposition: "NG",
            UpdatedDisposition: "OK",
            Workflow: workflow,
            NodeReports: reports,
            BaselineMeanBrightness: 120.0,
            CurrentMeanBrightness: 185.0,
            BaselineOffsetX: 10.0,
            BaselineOffsetY: 10.0,
            CurrentOffsetX: 16.0,
            CurrentOffsetY: 10.0));

        Assert.True(shiftedBright.AlignmentShift.HasShift);
        Assert.True(shiftedBright.BrightnessAnomaly.HasAnomaly);
        Assert.Equal("High", shiftedBright.MissesRisk.RiskLevel);

        var newNormal = DetectionFailureAnalyzer.Analyze(new FailureAnalysisInput(
            RunId: "run-201",
            OriginalDisposition: "NG",
            UpdatedDisposition: "OK",
            Workflow: workflow,
            NodeReports: reports,
            BaselineMeanBrightness: 120.0,
            CurrentMeanBrightness: 122.0,
            BaselineOffsetX: 10.0,
            BaselineOffsetY: 10.0,
            CurrentOffsetX: 10.2,
            CurrentOffsetY: 10.1,
            RecentNgToOkCountForJob: 5));

        Assert.True(newNormal.NewNormalAppearance.LikelyNewNormalAppearance);
    }

    [Fact]
    public void AutoFailureLocalization_NgCircleGlare_LocatesFirstAbnormalNode_ComparesHistoricalOk_AndProvidesFiveActions()
    {
        var workflow = new WorkflowDefinition(
            Id: "wf-circle",
            Name: "Hole Inspection",
            Nodes:
            [
                new NodeDefinition("acq", "image.acquire", "采集图像", null, new Dictionary<string, JsonElement>()),
                new NodeDefinition("hole-03", "measure.caliperCircle", "圆孔定位 03", null, new Dictionary<string, JsonElement>
                {
                    ["caliperCount"] = JsonSerializer.SerializeToElement(72),
                    ["minContrast"] = JsonSerializer.SerializeToElement(12.0)
                })
            ],
            Edges: [new EdgeDefinition("e1", "acq", "image", "hole-03", "image")]);

        var reports = new NodeRunReport[]
        {
            new("acq", "image.acquire", true, 8, new Dictionary<string, object?> { ["meanGray"] = 128.0 }, ExecutionSequence: 1),
            new("hole-03", "measure.caliperCircle", true, 14, new Dictionary<string, object?>
            {
                ["found"] = false,
                ["validCaliperCount"] = 32,
                ["meanEdgeContrast"] = 8.2,
                ["overexposedRatio"] = 0.08
            }, ExecutionSequence: 2)
        };

        var result = DetectionFailureAnalyzer.Analyze(new FailureAnalysisInput(
            RunId: "run-ng-03",
            OriginalDisposition: "NG",
            UpdatedDisposition: "NG",
            Workflow: workflow,
            NodeReports: reports,
            HistoricalOkValidCalipers: 68,
            HistoricalOkMeanContrast: 24.6,
            HistoricalOkRunId: "run-ok-99"));

        Assert.Equal("AUTO_NG_DIAGNOSIS", result.Direction);
        Assert.NotNull(result.AutoDiagnosis);
        var auto = result.AutoDiagnosis!;
        Assert.Equal("hole-03", auto.AbnormalNodeId);
        Assert.Equal("圆孔定位 03", auto.AbnormalNodeName);
        Assert.Contains("局部反光", auto.PrimarySuspectCause);
        Assert.Equal("68/72", auto.HistoricalOkValidCalipersText);
        Assert.Equal("32/72", auto.CurrentValidCalipersText);
        Assert.Equal(24.6, auto.HistoricalOkContrast);
        Assert.Equal(8.2, auto.CurrentContrast);
        Assert.Equal(12.0, auto.CurrentMinContrast);
        Assert.Equal("run-ok-99", auto.HistoricalOkRunId);
        Assert.Equal(5, auto.QuickActions.Count);
        Assert.Equal(
            ["view-anomaly-region", "compare-historical-ok", "generate-candidate-params", "batch-replay-verify", "save-verified-case"],
            auto.QuickActions.Select(a => a.ActionId).ToArray());
    }
}
