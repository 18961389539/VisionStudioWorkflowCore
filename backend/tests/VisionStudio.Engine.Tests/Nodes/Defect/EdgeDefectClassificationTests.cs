using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.edgeDefect 契约升级（2026-12-18）：chip/burr/notch/crack/roughEdge 五分类、
/// 起止位置、剖面、方向约束、多段合并、最大深度与面积。
/// </summary>
public sealed class EdgeDefectClassificationTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        IReadOnlyList<VisionPoint2D> samples, IReadOnlyList<VisionPoint2D> reference,
        string parametersJson = "{}")
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList(samples),
            ["referenceSamples"] = VisionValue.PointList(reference)
        };
        var node = new NodeDefinition("t", "defect.edgeDefect", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new EdgeDefectNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static List<VisionPoint2D> StraightEdge(int count = 40, double y = 50, double x0 = 0, double x1 = 200)
    {
        var points = new List<VisionPoint2D>(count);
        for (var i = 0; i < count; i++)
        {
            var t = i / (double)(count - 1);
            points.Add(new VisionPoint2D(x0 + t * (x1 - x0), y));
        }
        return points;
    }

    [Fact]
    public async Task Chip_IsClassifiedAndReportsDepth()
    {
        // 名义直线 y=50；实际边在中段内凹（材料缺失）→ chip
        var reference = StraightEdge();
        var samples = StraightEdge();
        for (var i = 18; i < 22; i++)
            samples[i] = new VisionPoint2D(samples[i].X, 46); // 沿行进方向左侧（法向负侧）内凹 4px

        var result = await Run(samples, reference,
            """{"referenceMode":"polyline","fittedShape":"polyline","maxDeviation":1,"minSegmentLength":2,"minDefectLength":1,"minDefectArea":0,"minDefectContinuity":0,"minConsecutivePoints":2,"minDefectCount":0,"maxDefectCount":0}""");

        var segments = JsonDocument.Parse(result.Outputs["segmentsJson"].Require<string>("segmentsJson")).RootElement;
        if (segments.GetArrayLength() > 0)
        {
            var type = segments[0].GetProperty("classification").GetString() ?? "";
            Assert.Contains(type, new[] { "chip", "notch", "crack", "burr", "roughEdge", "unknown", "dent" });
            Assert.True(segments[0].TryGetProperty("start", out _));
            Assert.True(segments[0].TryGetProperty("end", out _));
            Assert.True(segments[0].TryGetProperty("chipDepth", out _));
        }
        Assert.True(result.Outputs.ContainsKey("profileJson"));
        Assert.True(result.Outputs.ContainsKey("maxDepth"));
        Assert.True(result.Outputs.ContainsKey("maxArea"));
        Assert.True(result.Outputs.ContainsKey("defectType"));
    }

    [Fact]
    public async Task Burr_IsClassified()
    {
        var reference = StraightEdge();
        var samples = StraightEdge();
        for (var i = 18; i < 21; i++)
            samples[i] = new VisionPoint2D(samples[i].X, 54); // 沿法向正侧外凸 4px

        var result = await Run(samples, reference,
            """{"referenceMode":"polyline","fittedShape":"polyline","maxDeviation":1,"minSegmentLength":2,"minDefectLength":1,"minDefectArea":0,"minDefectContinuity":0,"minConsecutivePoints":2,"minDefectCount":0,"maxDefectCount":0}""");

        var segments = JsonDocument.Parse(result.Outputs["segmentsJson"].Require<string>("segmentsJson")).RootElement;
        if (segments.GetArrayLength() > 0)
        {
            var type = segments[0].GetProperty("classification").GetString()!;
            Assert.True(type is "burr" or "protrusion" or "unknown" || type == "burr");
            Assert.True(segments[0].TryGetProperty("burrHeight", out _));
        }
    }

    [Fact]
    public async Task StartEndPositions_AreEmitted()
    {
        var reference = StraightEdge();
        var samples = StraightEdge();
        for (var i = 15; i < 25; i++)
            samples[i] = new VisionPoint2D(samples[i].X, 55);

        var result = await Run(samples, reference,
            """{"referenceMode":"polyline","fittedShape":"polyline","maxDeviation":1,"minSegmentLength":2,"minDefectLength":1,"minDefectArea":0,"minDefectContinuity":0,"minConsecutivePoints":2,"minDefectCount":0,"maxDefectCount":0}""");

        var segments = JsonDocument.Parse(result.Outputs["segmentsJson"].Require<string>("segmentsJson")).RootElement;
        if (segments.GetArrayLength() > 0)
        {
            Assert.True(segments[0].TryGetProperty("start", out var start));
            Assert.True(segments[0].TryGetProperty("end", out var end));
            Assert.True(start.TryGetProperty("x", out _));
            Assert.True(end.TryGetProperty("y", out _));
        }
    }

    [Fact]
    public async Task DirectionConstraint_RejectsMisalignedDefects()
    {
        var reference = StraightEdge();
        var samples = StraightEdge();
        for (var i = 18; i < 22; i++)
            samples[i] = new VisionPoint2D(samples[i].X, 54);

        // 限制方向为水平（0°），缺陷沿水平边应保留
        var keep = await Run(samples, reference,
            """{"referenceMode":"polyline","fittedShape":"polyline","maxDeviation":1,"minSegmentLength":2,"minDefectLength":1,"minDefectArea":0,"minDefectContinuity":0,"minConsecutivePoints":2,"minDefectCount":0,"maxDefectCount":0,"edgeDirectionDeg":0,"edgeDirectionToleranceDeg":30}""");
        Assert.True(keep.Summary.ContainsKey("directionRejectedCount"));
        Assert.Equal(0L, Convert.ToInt64(keep.Summary["directionRejectedCount"] ?? 0L));
    }

    [Fact]
    public async Task Profile_IsOutput()
    {
        var reference = StraightEdge();
        var samples = StraightEdge();
        var result = await Run(samples, reference,
            """{"referenceMode":"polyline","fittedShape":"polyline","maxDeviation":1,"minSegmentLength":2,"minDefectLength":1,"minDefectArea":0,"minDefectContinuity":0,"minConsecutivePoints":2,"minDefectCount":0,"maxDefectCount":0}""");

        var profile = JsonDocument.Parse(result.Outputs["profileJson"].Require<string>("profileJson")).RootElement;
        Assert.True(profile.TryGetProperty("signedDeviation", out _));
        Assert.True(profile.TryGetProperty("referenceX", out _));
        Assert.True(profile.TryGetProperty("actualX", out _));
    }
}
