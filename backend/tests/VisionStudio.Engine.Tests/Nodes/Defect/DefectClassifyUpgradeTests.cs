using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.classify 契约升级（2026-12-18）：规则/模型/混合分类、多标签、未知类别、拒识阈值、
/// 缺陷等级、小样本与不平衡、分类依据、人工复核回流、模型/训练数据版本。
/// 硬约束：低置信度不得落具体缺陷类型，一律 classId=0 unknown。
/// </summary>
public sealed class DefectClassifyUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        IReadOnlyList<VisionDetection> detections, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections)
        };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;

        var node = new NodeDefinition("t", "defect.classify", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DefectClassifyNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static VisionDetection Det(double area = 200, double width = 40, double height = 5, double circularity = 0.2)
    {
        var aspect = Math.Max(width, height) / Math.Max(1e-9, Math.Min(width, height));
        _ = aspect;
        return new VisionDetection(0, 10, 10, width, height, area, 2 * (width + height), circularity,
            new VisionCircle(10 + width / 2, 10 + height / 2, Math.Max(width, height) / 2),
            new VisionRectangle2D(10, 10, width, height), Confidence: 0.5);
    }

    [Fact]
    public async Task Rules_EmitUnifiedClassifyOutputs()
    {
        // 长条划痕：aspect=8, area=200 → scratch(classId=1)
        var result = await Run([Det(area: 200, width: 40, height: 5)]);

        Assert.Equal(1L, result.Outputs["classId"].Require<long>("classId"));
        Assert.Equal("scratch", result.Outputs["className"].Require<string>("className"));
        Assert.InRange(result.Outputs["classConfidence"].Require<double>("classConfidence"), 0, 1);
        Assert.InRange(result.Outputs["unknownScore"].Require<double>("unknownScore"), 0, 1);
        Assert.Equal("rules-1", result.Outputs["modelVersion"].Require<string>("modelVersion"));
        Assert.True(result.Outputs.ContainsKey("trainingDataVersion"));
        Assert.True(result.Outputs.ContainsKey("rationaleJson"));
        Assert.True(result.Outputs.ContainsKey("classBalanceJson"));
    }

    [Fact]
    public async Task LowConfidence_IsForcedUnknown_NotConcreteType()
    {
        // 模型给低分：不得落具体类型。
        var scores = """[{"detectionIndex":0,"scores":{"scratch":0.2,"pit":0.1}}]""";
        var result = await Run([Det()],
            """{"classificationMode":"scores","rejectThreshold":0.5}""",
            new() { ["classScoresJson"] = VisionValue.String(scores) });

        Assert.Equal(0L, result.Outputs["classId"].Require<long>("classId"));
        Assert.Equal("unknown", result.Outputs["className"].Require<string>("className"));
        Assert.True(result.Outputs["unknownScore"].Require<double>("unknownScore") > 0.5);
        Assert.Equal(1L, result.Outputs["rejectedByThreshold"].Require<long>("rejectedByThreshold"));
        Assert.Equal(1L, result.Outputs["unknownCount"].Require<long>("unknownCount"));
    }

    [Fact]
    public async Task ModelScores_AcceptedAboveThreshold()
    {
        var scores = """[{"detectionIndex":0,"scores":{"scratch":0.92,"pit":0.05},"classLevels":{"scratch":"major"}}]""";
        var result = await Run([Det()],
            """{"classificationMode":"scores","rejectThreshold":0.5,"modelVersion":"yolo-v3","trainingDataVersion":"ds-2026-12"}""",
            new() { ["classScoresJson"] = VisionValue.String(scores) });

        Assert.Equal(1L, result.Outputs["classId"].Require<long>("classId"));
        Assert.Equal("scratch", result.Outputs["className"].Require<string>("className"));
        Assert.True(result.Outputs["classConfidence"].Require<double>("classConfidence") >= 0.5);
        Assert.Equal("yolo-v3", result.Outputs["modelVersion"].Require<string>("modelVersion"));
        Assert.Equal("ds-2026-12", result.Outputs["trainingDataVersion"].Require<string>("trainingDataVersion"));
    }

    [Fact]
    public async Task MultiLabel_KeepsSecondaryLabelsAboveThreshold()
    {
        var scores = """[{"detectionIndex":0,"scores":{"scratch":0.9,"stain":0.7,"pit":0.1}}]""";
        var result = await Run([Det()],
            """{"classificationMode":"scores","multiLabel":true,"multiLabelThreshold":0.5,"rejectThreshold":0.3}""",
            new() { ["classScoresJson"] = VisionValue.String(scores) });

        Assert.True(result.Outputs["multiLabelCount"].Require<long>("multiLabelCount") >= 1);
        var confidences = JsonDocument.Parse(result.Outputs["classConfidencesJson"].Require<string>("classConfidencesJson")).RootElement;
        Assert.True(confidences[0].GetProperty("multiLabel").GetBoolean());
        Assert.True(confidences[0].GetProperty("labelClassIds").GetArrayLength() >= 2);
    }

    [Fact]
    public async Task HumanReview_OverridesAutomaticResult()
    {
        var scores = """[{"detectionIndex":0,"scores":{"scratch":0.9}}]""";
        var review = """[{"detectionIndex":0,"classId":2,"className":"pit","classLevel":"minor","reviewer":"zhang","note":"人工确认凹坑"}]""";
        var result = await Run([Det()],
            """{"classificationMode":"scores","preferHumanReview":true}""",
            new()
            {
                ["classScoresJson"] = VisionValue.String(scores),
                ["humanReviewJson"] = VisionValue.String(review)
            });

        Assert.Equal(2L, result.Outputs["classId"].Require<long>("classId"));
        Assert.Equal("pit", result.Outputs["className"].Require<string>("className"));
        Assert.Equal(1L, result.Outputs["reviewAppliedCount"].Require<long>("reviewAppliedCount"));
        var rationale = result.Outputs["rationaleJson"].Require<string>("rationaleJson");
        Assert.Contains("human-review", rationale);
        Assert.Contains("zhang", rationale);
    }

    [Fact]
    public async Task Hybrid_FallsBackToRulesWhenScoresMissing()
    {
        // 无模型分数时 hybrid 回退规则；高置信规则命中仍给出具体类型。
        var result = await Run([Det(area: 200, width: 40, height: 5)],
            """{"classificationMode":"hybrid","rejectThreshold":0.3}""");

        Assert.Equal(1L, result.Outputs["classId"].Require<long>("classId"));
        Assert.Equal("scratch", result.Outputs["className"].Require<string>("className"));
    }

    [Fact]
    public async Task ClassBalance_ReportsFewShotAndImbalance()
    {
        var detections = new List<VisionDetection>
        {
            Det(area: 200, width: 40, height: 5),  // scratch
            Det(area: 200, width: 40, height: 5),  // scratch
            Det(area: 100, width: 10, height: 10, circularity: 0.85) // pit
        };
        var result = await Run(detections,
            """{"classificationMode":"rules","minClassSamples":5}""");

        var balance = JsonDocument.Parse(result.Outputs["classBalanceJson"].Require<string>("classBalanceJson")).RootElement;
        Assert.True(balance.GetProperty("fewShotCount").GetInt32() >= 1);
        Assert.True(balance.GetProperty("imbalanceRatio").GetDouble() >= 1);
    }

    [Fact]
    public async Task UnknownWhenNoRuleMatches()
    {
        // 极小 + 低圆度：scratch/pit/stain 三规则都不命中。
        var result = await Run([Det(area: 5, width: 2, height: 2, circularity: 0.1)],
            """{"classificationMode":"rules","rejectThreshold":0.0,"rejectUnclassified":true}""");

        Assert.Equal(0L, result.Outputs["classId"].Require<long>("classId"));
        Assert.Equal("unknown", result.Outputs["className"].Require<string>("className"));
        Assert.Equal(1L, result.Outputs["unknownCount"].Require<long>("unknownCount"));
    }
}
