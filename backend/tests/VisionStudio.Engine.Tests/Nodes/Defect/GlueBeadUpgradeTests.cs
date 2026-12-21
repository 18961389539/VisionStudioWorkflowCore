using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.glueBead 契约升级（2026-12-18）：开/闭环、断胶/分叉/堆胶/溢胶、
/// 骨架/路径长度/宽度统计、端点/分支、参考路径、局部缺失、多段编号、
/// topologyPassed/widthPassed/pathPassed/continuityPassed。
/// </summary>
public sealed class GlueBeadUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(Mat source, string parametersJson = "{}")
    {
        using var image = VisionImage.Own(source.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        var node = new NodeDefinition("t", "defect.glueBead", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new GlueBeadNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat StraightBead(int size = 64, int y = 32, int thickness = 4)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(10));
        Cv2.Line(mat, new Point(10, y), new Point(size - 10, y), Scalar.All(220), thickness);
        return mat;
    }

    [Fact]
    public async Task OpenBead_PassesTopologyAndReportsWidth()
    {
        using var mat = StraightBead();
        var result = await Run(mat, """{"threshold":80,"closed":false}""");

        Assert.True(result.Outputs["topologyPassed"].Require<bool>("topologyPassed"));
        Assert.True(result.Outputs["continuityPassed"].Require<bool>("continuityPassed"));
        Assert.Equal(2L, result.Outputs["endpoints"].Require<long>("endpoints"));
        Assert.Equal(0L, result.Outputs["branches"].Require<long>("branches"));
        Assert.True(result.Outputs["pathLength"].Require<long>("pathLength") > 10);
        Assert.True(result.Outputs["widthMean"].Require<double>("widthMean") > 0);
        Assert.True(result.Outputs.ContainsKey("widthMin"));
        Assert.True(result.Outputs.ContainsKey("widthMax"));
    }

    [Fact]
    public async Task EndpointPositions_AreEmitted()
    {
        using var mat = StraightBead();
        var result = await Run(mat, """{"threshold":80}""");

        var endpoints = JsonDocument.Parse(result.Outputs["endpointPositionsJson"].Require<string>("endpointPositionsJson")).RootElement;
        Assert.Equal(2, endpoints.GetArrayLength());
        Assert.True(endpoints[0].TryGetProperty("x", out _));
        Assert.True(endpoints[0].TryGetProperty("y", out _));
    }

    [Fact]
    public async Task BrokenBead_FailsContinuity()
    {
        using var mat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(10));
        Cv2.Line(mat, new Point(10, 32), new Point(25, 32), Scalar.All(220), 4);
        Cv2.Line(mat, new Point(40, 32), new Point(54, 32), Scalar.All(220), 4);
        var result = await Run(mat, """{"threshold":80}""");

        Assert.True(result.Outputs["brokenGlue"].Require<bool>("brokenGlue"));
        Assert.False(result.Outputs["continuityPassed"].Require<bool>("continuityPassed"));
        Assert.True(result.Outputs["segmentCount"].Require<long>("segmentCount") >= 2);
    }

    [Fact]
    public async Task Branch_FailsTopology()
    {
        using var mat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(10));
        Cv2.Line(mat, new Point(10, 32), new Point(54, 32), Scalar.All(220), 4);
        Cv2.Line(mat, new Point(32, 10), new Point(32, 32), Scalar.All(220), 4); // T 分叉
        var result = await Run(mat, """{"threshold":80}""");

        Assert.True(result.Outputs["branches"].Require<long>("branches") >= 1);
        Assert.False(result.Outputs["topologyPassed"].Require<bool>("topologyPassed"));
    }

    [Fact]
    public async Task ClosedLoop_PassesWithZeroEndpoints()
    {
        using var mat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(10));
        Cv2.Circle(mat, new Point(32, 32), 20, Scalar.All(220), 3);
        var result = await Run(mat, """{"threshold":80,"closed":true}""");

        Assert.Equal(0L, result.Outputs["endpoints"].Require<long>("endpoints"));
        Assert.True(result.Outputs["topologyPassed"].Require<bool>("topologyPassed"));
    }

    [Fact]
    public async Task ReferencePath_ReportsCoverageAndLocalMissing()
    {
        using var mat = StraightBead();
        var result = await Run(mat,
            """{"threshold":80,"referencePathJson":"[{\"x\":10,\"y\":32},{\"x\":30,\"y\":32},{\"x\":50,\"y\":32},{\"x\":60,\"y\":32}]"}""");

        Assert.True(result.Outputs.ContainsKey("pathCoverage"));
        Assert.True(result.Outputs.ContainsKey("localMissingCount"));
        Assert.True(result.Outputs["pathCoverage"].Require<double>("pathCoverage") > 0.5);
    }

    [Fact]
    public async Task FourWayJudgments_AreSeparate()
    {
        using var mat = StraightBead();
        var result = await Run(mat, """{"threshold":80,"maxWidth":2}"""); // 4px 厚 > maxWidth=2 → widthFailed

        Assert.False(result.Outputs["widthPassed"].Require<bool>("widthPassed"));
        Assert.True(result.Outputs["topologyPassed"].Require<bool>("topologyPassed"));
        Assert.True(result.Outputs["continuityPassed"].Require<bool>("continuityPassed"));
        Assert.False(result.Outputs["passed"].Require<bool>("passed"));
    }
}
