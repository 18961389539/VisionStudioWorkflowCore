using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 批次甲回归：多斑点分析的可取消性与面积口径。
///   · 面积改用填充前连通域的真实像素数（多边形面积会把小目标算小、1–3 px 甚至退化成 0）；
///   · 孔洞不计入面积，而圆度/外接框仍来自填孔后的外轮廓；
///   · 轮廓循环每轮检查取消，上千连通域时也能中断。
/// </summary>
public sealed class BlobAnalysisTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static VisionValue Img(Mat m) => VisionValue.Image(VisionImage.Own(m.Clone()));

    [Fact]
    public async Task SmallBlob_AreaIsPixelCountSoMinAreaDoesNotDropIt()
    {
        // 4×4 = 16 像素。旧实现用多边形面积（9），minArea=16 会把整块目标滤掉。
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(10, 10, 4, 4), Scalar.All(255), -1);

        var result = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"mode":"all","minArea":16,"maxArea":0,"maxCount":20}"""), CancellationToken.None);

        Assert.Equal(1L, Convert.ToInt64(result.Outputs["count"].Value));
        Assert.Equal(16d, Convert.ToDouble(result.Outputs["area"].Value), 9);
        Assert.True(result.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task RingBlob_AreaExcludesTheHoleButContourStaysFilled()
    {
        // 20×20 实心块挖 10×10 孔：像素面积 400-100=300，外轮廓仍按填孔后的方形计算。
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(10, 10, 20, 20), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(15, 15, 10, 10), Scalar.All(0), -1);

        var result = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"mode":"all","minArea":1,"maxCount":20}"""), CancellationToken.None);

        Assert.Equal(300d, Convert.ToDouble(result.Outputs["area"].Value), 9);
        Assert.Equal(20d, Convert.ToDouble(result.Outputs["width"].Value), 9);
        Assert.Equal(20d, Convert.ToDouble(result.Outputs["height"].Value), 9);
        var blobs = result.Outputs["blobs"].Require<string>("blobs");
        Assert.Contains("\"area\":300", blobs);
    }

    [Fact]
    public async Task SameBoundingBoxSolidAndRingAreDistinguishedByHoleTopology()
    {
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(8, 8, 12, 12), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(28, 8, 12, 12), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(31, 11, 6, 6), Scalar.All(0), -1);

        var result = await new MultiBlobNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"mode":"all","minArea":1,"sortBy":"x","descending":false,"maxCount":20}"""),
            CancellationToken.None);

        var detections = result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
        Assert.Equal(2, detections.Count);
        Assert.Equal(144d, detections[0].Area, 9);
        Assert.Equal(108d, detections[1].Area, 9);
        Assert.All(detections, detection =>
        {
            Assert.Equal(12d, detection.Width, 9);
            Assert.Equal(12d, detection.Height, 9);
        });
        Assert.Equal(new[] { 0, 1 }, JsonSerializer.Deserialize<int[]>(result.Outputs["holeCountsJson"].Require<string>("holeCountsJson")));
        Assert.Equal(new[] { 1, 0 }, JsonSerializer.Deserialize<int[]>(result.Outputs["eulerNumbersJson"].Require<string>("eulerNumbersJson")));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("largest")]
    public async Task Overlay_OnlyHighlightsSelectedPixelsIncludingHoles(string mode)
    {
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(10, 10, 20, 20), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(15, 15, 10, 10), Scalar.All(0), -1);
        Cv2.Rectangle(img, new Rect(40, 40, 4, 4), Scalar.All(255), -1);

        var result = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", $$"""{"mode":"{{mode}}","minArea":1,"maxCount":1}"""), CancellationToken.None);

        Assert.DoesNotContain(result.Overlays!, overlay => overlay.Type == VisionOverlayType.Rectangle);
        var overlay = Assert.Single(result.Overlays!, overlay => overlay.Type == VisionOverlayType.Region);
        Assert.Equal(VisionOverlayType.Region, overlay.Type);
        var runs = Assert.IsAssignableFrom<IReadOnlyList<VisionRegionRun>>(overlay.Runs);
        Assert.Equal(300, runs.Sum(run => run.EndColumn - run.StartColumn + 1));
        Assert.Contains(runs, run => run.Row == 15 && run.StartColumn == 10 && run.EndColumn == 14);
        Assert.Contains(runs, run => run.Row == 15 && run.StartColumn == 25 && run.EndColumn == 29);
        Assert.DoesNotContain(runs, run => run.Row >= 40);
        Assert.Equal(300d, Convert.ToDouble(result.Outputs["area"].Value), 9);
        Assert.True(result.Outputs.ContainsKey("circle"));
        if (mode == "largest")
        {
            Assert.Contains(result.Overlays!, item => item.Id == "blob-largest-center" && item.Type == VisionOverlayType.Point);
        }
        Assert.DoesNotContain(result.Overlays!, item => item.Id == "blob-largest-circle" || item.Type == VisionOverlayType.Circle);
    }

    [Fact]
    public async Task Overlay_FollowsSortAndSelection()
    {
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(5, 5, 4, 4), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(30, 30, 8, 8), Scalar.All(255), -1);
        var result = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"minArea":1,"sortBy":"x","descending":false,"maxCount":1}"""), CancellationToken.None);

        Assert.DoesNotContain(result.Overlays!, overlay => overlay.Type == VisionOverlayType.Rectangle);
        var overlay = Assert.Single(result.Overlays!, overlay => overlay.Type == VisionOverlayType.Region);
        Assert.All(overlay.Runs!, run => Assert.InRange(run.StartColumn, 5, 8));
        Assert.Equal(16d, Convert.ToDouble(result.Outputs["area"].Value), 9);
    }

    [Fact]
    public async Task SingleBlobConvenienceOutputs_ReflectLargestBlobRegardlessOfSortBy()
    {
        // 左边是小斑点 (4x4=16)，右边是大斑点 (8x8=64)。
        // 按 x 升序排序时 detections[0] 是小斑点，但单斑点便利口必须仍反映最大斑点。
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(5, 5, 4, 4), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(30, 30, 8, 8), Scalar.All(255), -1);

        var result = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"mode":"all","minArea":1,"sortBy":"x","descending":false,"maxCount":2}"""),
            CancellationToken.None);

        var detections = Assert.IsAssignableFrom<IReadOnlyList<VisionDetection>>(result.Outputs["detections"].Value);
        Assert.Equal(2, detections.Count);
        Assert.Equal(16d, detections[0].Area, 9);
        Assert.Equal(64d, Convert.ToDouble(result.Outputs["area"].Value), 9);
        Assert.Equal(8d, Convert.ToDouble(result.Outputs["width"].Value), 9);
        Assert.Equal(8d, Convert.ToDouble(result.Outputs["height"].Value), 9);
    }

    [Fact]
    public async Task BoundaryTouchingDiagnostic_DistinguishesClippedBlobs()
    {
        using var interior = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(interior, new Rect(10, 10, 8, 8), Scalar.All(255), -1);
        var clean = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(interior) }),
            Def("measure.blobs", """{"minArea":1}"""), CancellationToken.None);
        Assert.False(clean.Outputs["touchesDomainBoundary"].Require<bool>("touchesDomainBoundary"));
        Assert.Equal(0L, clean.Outputs["boundaryTouchingCount"].Require<long>("boundaryTouchingCount"));

        using var clipped = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(clipped, new Rect(0, 10, 8, 8), Scalar.All(255), -1);
        var touching = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(clipped) }),
            Def("measure.blobs", """{"minArea":1}"""), CancellationToken.None);
        Assert.True(touching.Outputs["touchesDomainBoundary"].Require<bool>("touchesDomainBoundary"));
        Assert.Equal(1L, touching.Outputs["boundaryTouchingCount"].Require<long>("boundaryTouchingCount"));
        using var diagnostics = JsonDocument.Parse(touching.Outputs["thresholdStabilityJson"].Require<string>("thresholdStabilityJson"));
        Assert.True(diagnostics.RootElement[0].GetProperty("touchesDomainBoundary").GetBoolean());
    }

    [Fact]
    public async Task ThresholdSensitivityDiagnostic_ReportsChangedAreaNotConfidence()
    {
        using var img = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(85));
        Cv2.Rectangle(img, new Rect(8, 8, 8, 8), Scalar.All(100), -1);
        var result = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"minArea":1,"threshold":90,"thresholdStabilityDelta":10}"""), CancellationToken.None);
        Assert.Equal(1L, result.Outputs["thresholdSensitiveCount"].Require<long>("thresholdSensitiveCount"));
        Assert.False(result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections")[0].Confidence.HasValue);
        using var diagnostics = JsonDocument.Parse(result.Outputs["thresholdStabilityJson"].Require<string>("thresholdStabilityJson"));
        Assert.Equal("threshold-sensitive", diagnostics.RootElement[0].GetProperty("thresholdStability").GetString());
        Assert.True(diagnostics.RootElement[0].GetProperty("lowerAreaRatio").GetDouble() > 1.05);
        Assert.Contains("not confidence", result.Outputs["thresholdStabilityDefinition"].Require<string>("thresholdStabilityDefinition"));
    }

    [Fact]
    public async Task Analysis_HonorsCancellation()
    {
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(10, 10, 20, 20), Scalar.All(255), -1);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
                Def("measure.blobs", """{"mode":"all","minArea":1}"""), cancelled.Token));
    }

    [Fact]
    public async Task LargestMode_HonorsFiltersInsteadOfIgnoringThem()
    {
        // 细长条 80×10=800 px（圆度约 0.31）比半径 12 的圆（约 450 px）大，
        // 但设了 minCircularity=0.6 后 largest 必须给出圆——旧实现会把筛选全部置 0、直接返回长条。
        using var img = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(10, 10, 80, 10), Scalar.All(255), -1);
        Cv2.Circle(img, new Point(150, 150), 12, Scalar.All(255), -1);

        var filtered = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"mode":"largest","minArea":10,"minCircularity":0.6}"""), CancellationToken.None);
        var unfiltered = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"mode":"largest","minArea":10}"""), CancellationToken.None);

        Assert.Equal(1L, Convert.ToInt64(filtered.Outputs["count"].Value));
        Assert.InRange(Convert.ToDouble(filtered.Outputs["area"].Value), 380, 520);
        Assert.True(Convert.ToDouble(filtered.Outputs["circularity"].Value) >= 0.6);
        // 不加圆度筛选时，largest 回到面积最大的细长条。
        Assert.InRange(Convert.ToDouble(unfiltered.Outputs["area"].Value), 780, 820);
    }

    [Fact]
    public async Task Roi_LimitsAnalysisToTheSelection()
    {
        // 两块 10×10：ROI 只框左边，斑点分析只能在选区内连通。
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(4, 4, 10, 10), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(30, 30, 10, 10), Scalar.All(255), -1);

        var result = await new MultiBlobNode().ExecuteAsync(Ctx(new() { ["image"] = Img(img) }),
            Def("measure.blobs", """{"mode":"all","minArea":1,"roi":{"type":"Rectangle","x":0,"y":0,"width":20,"height":20}}"""),
            CancellationToken.None);

        Assert.Equal(1L, Convert.ToInt64(result.Outputs["count"].Value));
        Assert.Equal(100d, Convert.ToDouble(result.Outputs["area"].Value), 9);
        var overlay = Assert.Single(result.Overlays!);
        Assert.All(overlay.Runs!, run => Assert.InRange(run.Row, 4, 13));
        // 便捷口 x/y 是最小外接圆圆心：块 (4,4)-(13,13) ⇒ 8.5，说明域裁剪没有平移坐标。
        Assert.Equal(8.5d, Convert.ToDouble(result.Outputs["x"].Value), 6);
    }

    [Fact]
    public async Task RegionInput_RestrictsTheAnalysisDomain()
    {
        // region 输入只覆盖右边那块：左边斑点不参与连通。
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(4, 4, 10, 10), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(30, 30, 10, 10), Scalar.All(255), -1);
        var right = Block(30, 30, 10, 64);

        var result = await new MultiBlobNode().ExecuteAsync(
            Ctx(new() { ["image"] = Img(img), ["region"] = VisionValue.Region(right) }),
            Def("measure.blobs", """{"mode":"all","minArea":1}"""), CancellationToken.None);

        Assert.Equal(1L, Convert.ToInt64(result.Outputs["count"].Value));
        Assert.Equal(34.5d, Convert.ToDouble(result.Outputs["x"].Value), 6);
        Assert.Equal(100d, Convert.ToDouble(result.Outputs["area"].Value), 9);
    }

    [Fact]
    public async Task DomainImage_IsAcceptedAsTheOnlyInput()
    {
        // 与 region 家族一致：只接 domainImage 也能分析，域外不计入。
        using var img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(img, new Rect(4, 4, 10, 10), Scalar.All(255), -1);
        Cv2.Rectangle(img, new Rect(30, 30, 10, 10), Scalar.All(255), -1);
        using var domainImage = new VisionDomainImage(VisionImage.Own(img.Clone()), Block(30, 30, 10, 64));

        var result = await new MultiBlobNode().ExecuteAsync(
            Ctx(new() { ["domainImage"] = VisionValue.DomainImage(domainImage) }),
            Def("measure.blobs", """{"mode":"all","minArea":1}"""), CancellationToken.None);

        Assert.Equal(1L, Convert.ToInt64(result.Outputs["count"].Value));
        Assert.Equal(100d, Convert.ToDouble(result.Outputs["area"].Value), 9);
    }

    private static VisionRegion Block(int x, int y, int size, int canvas)
        => new(canvas, canvas,
        [
            new VisionRegionComponent(Enumerable.Range(y, size)
                .Select(row => new VisionRegionRun(row, x, x + size - 1)).ToArray())
        ]);
}
