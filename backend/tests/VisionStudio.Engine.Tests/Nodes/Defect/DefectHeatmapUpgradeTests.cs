using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.heatmap 契约升级（2026-12-18）：密度图、分区统计、固定坐标系、
/// 批次/时间/型号、热点区域、密度与严重度、归一化、防样本数误导、工艺导出。
/// </summary>
public sealed class DefectHeatmapUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        IReadOnlyList<VisionDetection> detections, string parametersJson = "{}")
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections)
        };
        var node = new NodeDefinition("t", "defect.heatmap", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DefectHeatmapNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static VisionDetection Det(int index, double x, double y, double area = 50)
        => new(index, x, y, 10, 10, area, 40, 0.5,
            new VisionCircle(x + 5, y + 5, 5),
            new VisionRectangle2D(x, y, 10, 10), Confidence: 0.8);

    [Fact]
    public async Task EmitsDensityAndRegionOutputs()
    {
        var result = await Run(
            [Det(0, 10, 10), Det(1, 12, 11), Det(2, 80, 80)],
            """{"canvasWidth":100,"canvasHeight":100,"gridCols":8,"gridRows":8}""");

        Assert.True(result.Outputs.ContainsKey("maxDensity"));
        Assert.True(result.Outputs.ContainsKey("meanDensity"));
        Assert.True(result.Outputs.ContainsKey("regionStatistics"));
        Assert.True(result.Outputs.ContainsKey("normalizationMethod"));
        Assert.True(result.Outputs.ContainsKey("hotspotsJson"));
        Assert.True(result.Outputs.ContainsKey("exportJson"));
        Assert.Equal("count", result.Outputs["normalizationMethod"].Require<string>("normalizationMethod"));
        Assert.True(result.Outputs["maxDensity"].Require<double>("maxDensity") > 0);
        Assert.True(result.Outputs["meanDensity"].Require<double>("meanDensity") > 0);
    }

    [Fact]
    public async Task PerSampleNormalization_PreventsSampleCountMisleadingColour()
    {
        // 同一分布、样本数不同：perSample 后 maxDensity 应按 sampleCount 缩放。
        var detections = new List<VisionDetection> { Det(0, 10, 10), Det(1, 12, 11) };
        var few = await Run(detections,
            """{"canvasWidth":100,"canvasHeight":100,"normalizationMethod":"perSample","sampleCount":1}""");
        var many = await Run(detections,
            """{"canvasWidth":100,"canvasHeight":100,"normalizationMethod":"perSample","sampleCount":10}""");

        Assert.Equal("perSample", few.Outputs["normalizationMethod"].Require<string>("normalizationMethod"));
        var fewMax = few.Outputs["maxDensity"].Require<double>("maxDensity");
        var manyMax = many.Outputs["maxDensity"].Require<double>("maxDensity");
        Assert.True(manyMax < fewMax, "样本数更大时 per-sample 密度应更小，避免颜色误导");
    }

    [Fact]
    public async Task Hotspots_AreListedWithDensity()
    {
        // 三个缺陷挤在同一格 → 一个热点。
        var result = await Run(
            [Det(0, 10, 10), Det(1, 11, 10), Det(2, 12, 11), Det(3, 90, 90)],
            """{"canvasWidth":100,"canvasHeight":100,"gridCols":4,"gridRows":4,"hotspotThreshold":0.5}""");

        Assert.True(result.Outputs["hotspotCount"].Require<long>("hotspotCount") >= 1);
        var hotspots = JsonDocument.Parse(result.Outputs["hotspotsJson"].Require<string>("hotspotsJson")).RootElement;
        Assert.True(hotspots.GetArrayLength() >= 1);
        Assert.True(hotspots[0].TryGetProperty("density", out _));
        Assert.True(hotspots[0].TryGetProperty("count", out _));
    }

    [Fact]
    public async Task RegionStatistics_CoverPartitionGrid()
    {
        var result = await Run(
            [Det(0, 10, 10), Det(1, 80, 80)],
            """{"canvasWidth":100,"canvasHeight":100,"partitionRows":2,"partitionCols":2}""");

        var regions = JsonDocument.Parse(result.Outputs["regionStatistics"].Require<string>("regionStatistics")).RootElement;
        Assert.Equal(4, regions.GetArrayLength());
        Assert.True(regions[0].TryGetProperty("count", out _));
        Assert.True(regions[0].TryGetProperty("meanDensity", out _));
        Assert.True(regions[0].TryGetProperty("meanSeverity", out _));
        Assert.True(regions[0].TryGetProperty("bounds", out _));
    }

    [Fact]
    public async Task ExportJson_CarriesBatchAndModelForProcessAnalysis()
    {
        var result = await Run([Det(0, 10, 10)],
            """{"canvasWidth":100,"canvasHeight":100,"batchId":"B-2026-12","productModel":"X-100","timestamp":"2026-12-18T20:00:00Z","shift":"night"}""");

        var export = JsonDocument.Parse(result.Outputs["exportJson"].Require<string>("exportJson")).RootElement;
        Assert.Equal("defect-heatmap-export-v1", export.GetProperty("schema").GetString());
        Assert.Equal("B-2026-12", export.GetProperty("batchId").GetString());
        Assert.Equal("X-100", export.GetProperty("productModel").GetString());
        Assert.Equal("night", export.GetProperty("shift").GetString());
        Assert.True(export.TryGetProperty("metrics", out _));
        Assert.True(export.TryGetProperty("hotspots", out _));
        Assert.True(export.TryGetProperty("regions", out _));
    }

    [Fact]
    public async Task FixedFrame_StampedOnCounts()
    {
        var result = await Run([Det(0, 10, 10)],
            """{"canvasWidth":100,"canvasHeight":100,"useFixedFrame":true,"fixedOriginX":5,"fixedOriginY":5,"coordinateFrame":"Fixture"}""");

        var counts = JsonDocument.Parse(result.Outputs["countsJson"].Require<string>("countsJson")).RootElement;
        Assert.Equal("Fixture", counts.GetProperty("coordinateFrame").GetString());
        Assert.True(counts.GetProperty("useFixedFrame").GetBoolean());
    }

    [Fact]
    public async Task BackwardCompatible_KeepsHotspotXYAndConcentration()
    {
        var result = await Run([Det(0, 10, 10), Det(1, 12, 11)],
            """{"canvasWidth":100,"canvasHeight":100}""");

        Assert.True(result.Outputs.ContainsKey("hotspotX"));
        Assert.True(result.Outputs.ContainsKey("hotspotY"));
        Assert.True(result.Outputs.ContainsKey("concentration"));
        Assert.True(result.Outputs.ContainsKey("countsJson"));
    }
}
