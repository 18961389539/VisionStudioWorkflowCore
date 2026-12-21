using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.filter 契约升级（2026-12-18）：面积/长度/宽度/圆度/方向/位置、多级规则、
/// 类别过滤、逐规则剔除数、剔除原因、优先级、白名单、边界策略、审计、
/// inputCount/keptCount/rejectedCount/rejectionReasons。
/// </summary>
public sealed class DefectFilterUpgradeTests : IDisposable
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

        var node = new NodeDefinition("t", "defect.filter", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DefectFilterNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static VisionDetection Det(int index, double area = 50, double w = 10, double h = 10,
        double circularity = 0.8, int? classId = null, double x = 20, double y = 20)
        => new(index, x, y, w, h, area, 2 * (w + h), circularity,
            new VisionCircle(x + w / 2, y + h / 2, Math.Max(w, h) / 2),
            new VisionRectangle2D(x, y, w, h), Confidence: 0.9, ClassId: classId);

    [Fact]
    public async Task EmitsInputKeptRejectedAndReasons()
    {
        // 小面积被剔除
        var result = await Run(
            [Det(0, area: 1), Det(1, area: 50)],
            """{"minArea":10}""");

        Assert.Equal(2L, result.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(1L, result.Outputs["keptCount"].Require<long>("keptCount"));
        Assert.Equal(1L, result.Outputs["rejectedCount"].Require<long>("rejectedCount"));
        Assert.True(result.Outputs.ContainsKey("rejectionReasons"));
        var reasons = JsonDocument.Parse(result.Outputs["rejectionReasons"].Require<string>("rejectionReasons")).RootElement;
        Assert.True(reasons.GetArrayLength() >= 1);
        Assert.Equal("area", reasons[0].GetProperty("gate").GetString());
    }

    [Fact]
    public async Task MultiLevelRules_WithPriority()
    {
        // 规则：优先拒绝 classId=1 的小面积
        var result = await Run(
            [Det(0, area: 5, classId: 1), Det(1, area: 5, classId: 2), Det(2, area: 50, classId: 1)],
            """{"minArea":1,"rulesJson":"[{\"name\":\"kill-small-class1\",\"priority\":1,\"field\":\"area\",\"op\":\"<\",\"value\":10,\"minClassId\":1,\"maxClassId\":1,\"reason\":\"small-class1\"}]"}""");

        Assert.Equal(3L, result.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(2L, result.Outputs["keptCount"].Require<long>("keptCount"));
        Assert.Equal(1L, result.Outputs["rejectedCount"].Require<long>("rejectedCount"));
        var ruleCounts = JsonDocument.Parse(result.Outputs["ruleRejectCountsJson"].Require<string>("ruleRejectCountsJson")).RootElement;
        Assert.Equal(1, ruleCounts.GetProperty("kill-small-class1").GetInt32());
    }

    [Fact]
    public async Task ClassFilter_KeepsOnlyClassRange()
    {
        var result = await Run(
            [Det(0, classId: 1), Det(1, classId: 5), Det(2, classId: 2)],
            """{"minClassId":1,"maxClassId":2}""");

        Assert.Equal(2L, result.Outputs["keptCount"].Require<long>("keptCount"));
        Assert.Equal(1L, result.Outputs["rejectedCount"].Require<long>("rejectedCount"));
    }

    [Fact]
    public async Task BoundaryPolicy_DropsOrFlags()
    {
        // 贴边缺陷：centreX=6 < edgeMargin=10
        var edge = Det(0, x: 1, y: 50);
        var interior = Det(1, x: 50, y: 50);

        var drop = await Run([edge, interior],
            """{"edgeMarginPx":10,"canvasWidth":100,"canvasHeight":100,"boundaryPolicy":"drop"}""");
        Assert.Equal(1L, drop.Outputs["keptCount"].Require<long>("keptCount"));

        var flag = await Run([edge, interior],
            """{"edgeMarginPx":10,"canvasWidth":100,"canvasHeight":100,"boundaryPolicy":"flag"}""");
        Assert.Equal(2L, flag.Outputs["keptCount"].Require<long>("keptCount"));
        Assert.True(flag.Outputs["boundaryFlaggedCount"].Require<long>("boundaryFlaggedCount") >= 1);
    }

    [Fact]
    public async Task FilterAudit_StampsRulesHash()
    {
        var result = await Run([Det(0)],
            """{"minArea":1,"enableAudit":true,"operatorName":"zhang","changeNote":"tighten area"}""");

        var audit = JsonDocument.Parse(result.Outputs["filterAuditJson"].Require<string>("filterAuditJson")).RootElement;
        Assert.Equal("defect-filter-audit-v1", audit.GetProperty("schema").GetString());
        Assert.Equal("zhang", audit.GetProperty("operatorName").GetString());
        Assert.Equal("tighten area", audit.GetProperty("changeNote").GetString());
        Assert.False(string.IsNullOrWhiteSpace(audit.GetProperty("rulesHash").GetString()));
    }

    [Fact]
    public async Task LengthWidthOrientation_Filters()
    {
        // 长条 40x5 与 方块 8x8
        var longOne = Det(0, w: 40, h: 5, area: 200);
        var square = Det(1, w: 8, h: 8, area: 64);

        var byLength = await Run([longOne, square], """{"minLength":20}""");
        Assert.Equal(1L, byLength.Outputs["keptCount"].Require<long>("keptCount"));

        var byWidth = await Run([longOne, square], """{"minWidth":6}""");
        Assert.Equal(1L, byWidth.Outputs["keptCount"].Require<long>("keptCount"));
    }
}
