using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class SurfaceNodeTests
{
    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor op, Mat? source = null, Mat? mask = null,
        VisionContour[]? paths = null, string json = "{}")
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require(op.Type), op, "builtin");
        using var image = source == null ? null : VisionImage.Own(source.Clone());
        using var region = mask == null ? null : VisionImage.Own(mask.Clone());
        var inputs = new Dictionary<string, VisionValue>();
        if (image != null) inputs.Add("image", VisionValue.Image(image));
        if (region != null) inputs.Add(op is MarkerSplitNode ? "markers" : "mask", VisionValue.Image(region));
        if (paths != null) inputs.Add("contours", VisionValue.Contours(paths));
        var definition = new NodeDefinition("sample", op.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await new VisionNodeDispatcher(registry).ExecuteAsync(definition, inputs, null, default);
    }

    private static Mat Gray(int value = 0) => new(64, 64, MatType.CV_8UC1, Scalar.All(value));
    private static VisionImage Output(NodeExecutorResult r) => (VisionImage)r.Outputs["image"].Value!;
    private static long Count(NodeExecutorResult r) => (long)r.Outputs["count"].Value!;

    [Fact]
    public async Task DarkStripeHasCenteredPath()
    {
        using var mat = Gray(220);
        Cv2.Rectangle(mat, new Rect(6, 25, 52, 3), Scalar.All(10), -1);
        var r = await Run(new CenterlineNode(), mat);
        var paths = r.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        Assert.Contains(paths, c => c.Points.Count > 20 && Math.Abs(c.Points.Average(q => q.Y) - 26) < 0.6);
    }

    [Fact]
    public async Task RepairJoinsReversedSegmentsButHonorsGap()
    {
        VisionContour[] paths = [JlContourCodec.Segment(0,new(1,5),new(15,5)), JlContourCodec.Segment(1,new(30,5),new(18,5))];
        Assert.Equal(1, Count(await Run(new ContourMergeNode(), paths: paths)));
        Assert.Equal(2, Count(await Run(new ContourMergeNode(), paths: paths, json: """{"gap":1}""")));
    }

    [Theory]
    [InlineData(0,1)]
    [InlineData(3,2)]
    public async Task LinearMergeChecksShift(int shift, int expected)
    {
        VisionContour[] paths = [JlContourCodec.Segment(0,new(1,5),new(15,5)), JlContourCodec.Segment(1,new(17,5+shift),new(30,5+shift))];
        Assert.Equal(expected, Count(await Run(new ContourMergeNode(), paths: paths, json: """{"mode":"linear"}""")));
    }

    [Fact]
    public async Task ArcsOnSameCircleJoin()
    {
        static VisionContour Arc(int id, double start) => JlContourCodec.Segment(id, new(1,1), new(2,2)) with
        {
            Points = Enumerable.Range(0, 41).Select(i => new VisionPoint2D(
                40 + 20 * Math.Cos(start+i*.025), 40 + 20 * Math.Sin(start+i*.025))).ToArray()
        };
        Assert.Equal(1, Count(await Run(new ContourMergeNode(), paths: [Arc(0,0),Arc(1,1.1)], json: """{"mode":"circular"}""")));
    }

    [Fact]
    public async Task RepairPreservesBackground()
    {
        using var mat = Gray(140);
        using var mask = Gray();
        mat.Set(30,30,(byte)0);
        mask.Set(30,30,(byte)255);
        using var image = Output(await Run(new MaskedRepairNode(), mat, mask));
        Assert.InRange(image.Mat.At<byte>(30,30), 135, 145);
        Assert.Equal(140, image.Mat.At<byte>(12,12));
        Assert.Equal(0, mat.At<byte>(30,30));
    }

    [Fact]
    public async Task EntropyOfBalancedPairIsOneBit()
    {
        using var mat = Gray();
        using var mask = Gray(255);
        Cv2.Rectangle(mat, new Rect(0,0,32,64),Scalar.All(255),-1);
        var r = await Run(new TextureEntropyNode(), mat, mask);
        Assert.Equal(1d, (double)r.Outputs["entropy"].Value!, 5);
        Assert.Equal(4096, Count(r));
    }

    [Fact]
    public async Task LocalEntropySeparatesFlatAndTexturedRegions()
    {
        using var mat = Gray();
        for (int y=0; y<64; y++)
            for (int x=32; x<64; x++) mat.Set(y,x,(byte)((x+y)%8*30));
        using var image = Output(await Run(new LocalTextureNode(), mat));
        Assert.Equal(255, image.Mat.At<byte>(20,15));
        Assert.Equal(0, image.Mat.At<byte>(20,50));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Run(new LocalTextureNode(), mat, json: """{"window":4}"""));
    }

    [Fact]
    public async Task MarkerSeparationKeepsBothBasins()
    {
        using var mat = Gray();
        using var markers = Gray();
        Cv2.Line(mat,new Point(32,0),new Point(32,63),Scalar.All(255));
        markers.Set(30,10,(byte)255);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new MarkerSplitNode(), mat, markers));
        markers.Set(30,50,(byte)255);
        var r = await Run(new MarkerSplitNode(), mat, markers);
        using var image = Output(r);
        Assert.Equal(2, Count(r));
        Assert.NotEqual(image.Mat.At<byte>(30,10),image.Mat.At<byte>(30,50));
    }

    [Fact]
    public async Task DefectAgainstRampIsLocalized()
    {
        using var mat = Gray();
        for (int y=0; y<64; y++)
            for (int x=0; x<64; x++) mat.Set(y,x,(byte)(80+x));
        mat.Set(24,24,(byte)0);
        var r = await Run(new UnevenLightNode(), mat);
        using var image = Output(r);
        Assert.Equal(1, Count(r));
        Assert.Equal(255, image.Mat.At<byte>(24,24));
    }
}
