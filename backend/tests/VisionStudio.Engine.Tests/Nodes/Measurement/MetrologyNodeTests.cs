using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.metrology 验收：混合对象建一个计量模型，几何结果按类型解码，
/// 位姿对齐把模型坐标搬到图像坐标，circle/line 残差来自原生测量点。
/// </summary>
public sealed class MetrologyNodeTests
{
    [Fact]
    public async Task MeasuresCircle_WithSubpixelAccuracy()
    {
        const double row = 125, column = 130, radius = 58;
        using var mat = Disk(row, column, radius, 260);
        var result = await Run(mat, new()
        {
            ["objects"] = """[{"type":"circle","name":"bore","row":125,"column":130,"radius":58}]""",
            ["measureLength1"] = 24, ["measureLength2"] = 6, ["measureThreshold"] = 20
        });
        using var _ = result.Outputs["image"].Require<VisionImage>("image");

        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        Assert.Equal(1L, result.Outputs["foundCount"].Require<long>("foundCount"));

        using var doc = JsonDocument.Parse(result.Outputs["measurements"].Require<string>("measurements"));
        var item = doc.RootElement[0];
        Assert.Equal("circle", item.GetProperty("type").GetString());
        Assert.InRange(item.GetProperty("row").GetDouble(), row - 0.25, row + 0.25);
        Assert.InRange(item.GetProperty("column").GetDouble(), column - 0.25, column + 0.25);
        Assert.InRange(item.GetProperty("radius").GetDouble(), radius - 0.3, radius + 0.3);
        Assert.True(item.GetProperty("residualPx").GetDouble() < 0.25);
        Assert.True(result.Outputs["residualRms"].Require<double>("residualRms") < 0.25);

        Assert.Contains(result.Overlays ?? [], o => o.Id == "metrology-bore" && o.Type == VisionOverlayType.Circle);
    }

    [Fact]
    public async Task MeasuresLines_InHesseForm()
    {
        using var mat = Block(55, 195, 60, 200, 260);
        var result = await Run(mat, new()
        {
            ["objects"] = """
                [{"type":"line","name":"top","rowBegin":70,"columnBegin":60,"rowEnd":70,"columnEnd":200},
                 {"type":"line","name":"bottom","rowBegin":190,"columnBegin":60,"rowEnd":190,"columnEnd":200}]
                """,
            ["measureLength1"] = 20, ["measureLength2"] = 5, ["measureThreshold"] = 20
        });
        using var _ = result.Outputs["image"].Require<VisionImage>("image");

        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        using var doc = JsonDocument.Parse(result.Outputs["measurements"].Require<string>("measurements"));

        var top = doc.RootElement[0];
        Assert.Equal(1d, top.GetProperty("ny").GetDouble(), 3);
        Assert.Equal(0d, top.GetProperty("nx").GetDouble(), 3);
        Assert.InRange(top.GetProperty("distancePx").GetDouble(), 54.5 - 0.3, 54.5 + 0.3);
        Assert.True(top.GetProperty("residualPx").GetDouble() < 0.3);

        var bottom = doc.RootElement[1];
        // 方块填充到 row=194（矩形右下开区间），边界位于 194/195 之间 → 194.5。
        Assert.InRange(bottom.GetProperty("distancePx").GetDouble(), 194.5 - 0.3, 194.5 + 0.3);
    }

    [Fact]
    public async Task PoseAlignment_MovesObjectsIntoImageCoordinates()
    {
        // 图像里的圆在 (135,140)，模型定义在 (125,130)，pose 把模型平移 (+10,+10)。
        using var mat = Disk(135, 140, 58, 260);
        var pose = VisionValue.Pose(new VisionPose2D(10, 10, 0));
        var result = await Run(mat, new()
        {
            ["objects"] = """[{"type":"circle","name":"bore","row":125,"column":130,"radius":58}]""",
            ["alignMode"] = "pose",
            ["measureLength1"] = 24, ["measureLength2"] = 6, ["measureThreshold"] = 20
        }, new Dictionary<string, VisionValue> { ["pose"] = pose });
        using var _ = result.Outputs["image"].Require<VisionImage>("image");

        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        using var doc = JsonDocument.Parse(result.Outputs["measurements"].Require<string>("measurements"));
        var item = doc.RootElement[0];
        Assert.InRange(item.GetProperty("row").GetDouble(), 135 - 0.3, 135 + 0.3);
        Assert.InRange(item.GetProperty("column").GetDouble(), 140 - 0.3, 140 + 0.3);
    }

    [Fact]
    public async Task PoseAlignment_30DegPoseRotatesCounterclockwiseLikeRoiTransform()
    {
        // 30° pose 的几何链路方向验收：roi.transform（ShapeMatchNodes.Apply）的逆时针约定
        // x' = cos·dx + sin·dy + X，y' = -sin·dx + cos·dy + Y（图像 y 向下，正角逆时针）。
        // 模型圆心 (row=0, column=40) 绕 pose 原点转 30° 后应落在 (row≈80, column≈134.64)。
        const double poseX = 100, poseY = 100, thetaDeg = 30, modelRow = 0, modelColumn = 40;
        var radians = thetaDeg * Math.PI / 180;
        var expectedColumn = Math.Cos(radians) * modelColumn + Math.Sin(radians) * modelRow + poseX;
        var expectedRow = -Math.Sin(radians) * modelColumn + Math.Cos(radians) * modelRow + poseY;

        using var mat = Disk(expectedRow, expectedColumn, 58, 260);
        var result = await Run(mat, new()
        {
            ["objects"] = """[{"type":"circle","name":"bore","row":0,"column":40,"radius":58}]""",
            ["alignMode"] = "pose",
            ["measureLength1"] = 24, ["measureLength2"] = 6, ["measureThreshold"] = 20
        }, new Dictionary<string, VisionValue> { ["pose"] = VisionValue.Pose(new VisionPose2D(poseX, poseY, thetaDeg)) });
        using var _ = result.Outputs["image"].Require<VisionImage>("image");

        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        using var doc = JsonDocument.Parse(result.Outputs["measurements"].Require<string>("measurements"));
        var item = doc.RootElement[0];
        // 顺时针解读会把圆放到 row≈120；断言必须锚定 roi.transform 的物理落点（±1px 覆盖整数光栅化）。
        Assert.InRange(item.GetProperty("row").GetDouble(), expectedRow - 1, expectedRow + 1);
        Assert.InRange(item.GetProperty("column").GetDouble(), expectedColumn - 1, expectedColumn + 1);
    }

    [Fact]
    public async Task ObjectPhiDeg_30DegUsesTheImageCcwConvention()
    {
        // 对象 phiDeg 输入必须和 roi.transform / 输出 phiDeg 同为 image-ccw：+30° 是屏幕上逆时针。
        using var mat = RotatedRectangle(160, 160, halfLength: 70, halfWidth: 20, angleDeg: 30, size: 320);
        var result = await Run(mat, new()
        {
            ["objects"] = """[{"type":"rectangle2","name":"slot","row":160,"column":160,"phiDeg":30,"length1":70,"length2":20,"qualityConfirmed":true}]""",
            ["measureLength1"] = 10, ["measureLength2"] = 4, ["measureThreshold"] = 20
        });
        using var _ = result.Outputs["image"].Require<VisionImage>("image");

        Assert.True(result.Outputs["found"].Require<bool>("found"),
            Convert.ToString(result.Summary["reason"]) + " " + JsonSerializer.Serialize(result.Summary["addFailures"]));
        using var doc = JsonDocument.Parse(result.Outputs["measurements"].Require<string>("measurements"));
        var item = doc.RootElement[0];
        Assert.Equal("image-ccw-deg", item.GetProperty("phiConvention").GetString());
        Assert.InRange(item.GetProperty("phiDeg").GetDouble(), 29, 31);
        var results = result.Outputs["results"].Require<IReadOnlyList<VisionMetrologyResult>>("results");
        Assert.InRange(results[0].Pose!.Value.ThetaDeg, 29, 31);
    }

    [Fact]
    public async Task RequireAllFound_ReportsPartialSuccessAsNotFound()
    {
        using var mat = Disk(125, 130, 58, 260);
        var result = await Run(mat, new()
        {
            ["objects"] = """
                [{"type":"circle","name":"good","row":125,"column":130,"radius":58},
                 {"type":"line","name":"missing","rowBegin":10,"columnBegin":10,"rowEnd":10,"columnEnd":40}]
                """,
            ["measureLength1"] = 24, ["measureLength2"] = 6, ["measureThreshold"] = 20,
            ["requireAllFound"] = true
        });
        using var _ = result.Outputs["image"].Require<VisionImage>("image");

        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1L, result.Outputs["foundCount"].Require<long>("foundCount"));
        Assert.Equal(2L, result.Outputs["count"].Require<long>("count"));
    }

    [Fact]
    public async Task RejectsUnknownObjectType()
    {
        using var mat = Disk(125, 130, 58, 260);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(mat, new()
        {
            ["objects"] = """[{"type":"spiral","row":1,"column":1,"radius":2}]"""
        }));
        Assert.Contains("unsupported type", error.Message);
    }

    [Fact]
    public async Task RejectsZeroLengthLine()
    {
        using var mat = Disk(125, 130, 58, 260);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(mat, new()
        {
            ["objects"] = """[{"type":"line","rowBegin":10,"columnBegin":10,"rowEnd":10,"columnEnd":10}]"""
        }));
        Assert.Contains("zero length", error.Message);
    }

    [Fact]
    public async Task PerObjectResidualGate_RejectsSingleOutlier()
    {
        using var mat = Disk(125, 130, 58, 260);
        var objects = """[{"type":"circle","name":"bore","row":125,"column":130,"radius":58}]""";

        var passed = await Run(mat, new() { ["objects"] = objects, ["measureLength1"] = 24, ["measureLength2"] = 6, ["measureThreshold"] = 20 });
        using var _ = passed.Outputs["image"].Require<VisionImage>("image");
        Assert.True(passed.Outputs["found"].Require<bool>("found"), Convert.ToString(passed.Summary["reason"]));
        Assert.Equal(0L, passed.Outputs["residualExceededCount"].Require<long>("residualExceededCount"));

        // 门限低于任何真实拟合残差：单个对象必须单独失败，而不是被 residualRms 平均掉。
        var gated = await Run(mat, new()
        {
            ["objects"] = objects, ["measureLength1"] = 24, ["measureLength2"] = 6, ["measureThreshold"] = 20,
            ["maxResidualPx"] = 1e-9
        });
        using var __ = gated.Outputs["image"].Require<VisionImage>("image");
        Assert.False(gated.Outputs["found"].Require<bool>("found"));
        Assert.Equal("residual-exceeded", Convert.ToString(gated.Summary["reason"]));
        Assert.Equal(1L, gated.Outputs["residualExceededCount"].Require<long>("residualExceededCount"));
        using var doc = JsonDocument.Parse(gated.Outputs["measurements"].Require<string>("measurements"));
        Assert.Equal("residual-exceeded", doc.RootElement[0].GetProperty("qualityStatus").GetString());
    }

    [Fact]
    public async Task PreviewMode_KeepsObjectCountAndPreviewFlag()
    {
        using var mat = Disk(125, 130, 58, 260);
        var result = await Run(mat, new()
        {
            ["debugImagePreviewOnly"] = true,
            ["objects"] = """
                [{"type":"circle","name":"a","row":125,"column":130,"radius":58},
                 {"type":"line","name":"b","rowBegin":20,"columnBegin":20,"rowEnd":20,"columnEnd":200}]
                """
        });
        using var _ = result.Outputs["image"].Require<VisionImage>("image");

        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["previewOnly"].Require<bool>("previewOnly"));
        Assert.Equal(2L, result.Outputs["objectCount"].Require<long>("objectCount"));
        Assert.Equal(0L, result.Outputs["addedCount"].Require<long>("addedCount"));
        Assert.Equal(2, result.Outputs["results"].Require<IReadOnlyList<VisionMetrologyResult>>("results").Count);
        Assert.Equal("preview-only", Convert.ToString(result.Summary["reason"]));
    }

    [Fact]
    public async Task AddFailure_ReconcilesObjectAndAddedCounts()
    {
        using var mat = Disk(125, 130, 58, 260);
        var result = await Run(mat, new()
        {
            ["objects"] = """
                [{"type":"circle","name":"outside","row":-5000,"column":-5000,"radius":20},
                 {"type":"circle","name":"bore","row":125,"column":130,"radius":58}]
                """,
            ["measureLength1"] = 24, ["measureLength2"] = 6, ["measureThreshold"] = 20
        });
        using var _ = result.Outputs["image"].Require<VisionImage>("image");

        Assert.Equal(2L, result.Outputs["objectCount"].Require<long>("objectCount"));
        var added = result.Outputs["addedCount"].Require<long>("addedCount");
        var failures = result.Outputs["addFailureCount"].Require<long>("addFailureCount");
        Assert.Equal(2L, added + failures);
        Assert.Equal(added, result.Outputs["count"].Require<long>("count"));
        Assert.Equal(added - result.Outputs["foundCount"].Require<long>("foundCount"), result.Outputs["missingCount"].Require<long>("missingCount"));
        Assert.False(result.Outputs["previewOnly"].Require<bool>("previewOnly"));
    }

    private static async Task<NodeExecutorResult> Run(
        Mat mat,
        Dictionary<string, object?> parameters,
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var image = VisionImage.Own(mat.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        foreach (var (key, value) in extraInputs ?? new Dictionary<string, VisionValue>()) inputs[key] = value;
        var node = new NodeDefinition("metrology", "measure.metrology", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)));
        return await new MetrologyNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static Mat Disk(double row, double column, double radius, int size)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(25));
        Cv2.Circle(mat, new Point((int)column, (int)row), (int)radius, Scalar.All(210), -1, LineTypes.Link8);
        return mat;
    }

    private static Mat Block(int row1, int row2, int column1, int column2, int size)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(25));
        Cv2.Rectangle(mat, new Rect(column1, row1, column2 - column1, row2 - row1), Scalar.All(210), -1);
        return mat;
    }

    /// <summary>按 roi.transform 的逆时针约定绘制旋转矩形：局部 (u,v) → (u·cosφ + v·sinφ, −u·sinφ + v·cosφ)。</summary>
    private static Mat RotatedRectangle(double row, double column, double halfLength, double halfWidth, double angleDeg, int size)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(25));
        var radians = angleDeg * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        Point Corner(double u, double v) => new(
            (int)Math.Round(column + u * cos + v * sin),
            (int)Math.Round(row - u * sin + v * cos));
        var corners = new[]
        {
            Corner(-halfLength, -halfWidth), Corner(halfLength, -halfWidth),
            Corner(halfLength, halfWidth), Corner(-halfLength, halfWidth)
        };
        Cv2.FillPoly(mat, new[] { corners }, Scalar.All(210));
        return mat;
    }
}
