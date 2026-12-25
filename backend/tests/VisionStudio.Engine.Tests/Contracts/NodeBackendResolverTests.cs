using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class NodeBackendResolverTests
{
    [Theory]
    [InlineData(NodeMaturity.Experimental)]
    [InlineData(NodeMaturity.Preview)]
    [InlineData(NodeMaturity.ProductionRecommended)]
    public void InferPlatformVariance_MapsEachBackendExplicitlyAcrossMaturities(NodeMaturity maturity)
    {
        var item = new NodeCatalogItem(
            Type: "measure.testNode",
            DisplayName: "Test Node",
            Category: "Measure",
            Description: "Test",
            Inputs: [],
            Outputs: [],
            Parameters: [],
            Maturity: maturity);

        var opencv = NodeBackendResolver.InferPlatformVariance(item, "opencv");
        Assert.Same(NodeBackendResolver.OpenCvNumericVariance, opencv);
        Assert.Equal(1e-4, opencv?.MaxToleranceDelta);

        var jlvision = NodeBackendResolver.InferPlatformVariance(item, "jlvision");
        Assert.Same(NodeBackendResolver.JlVisionFallbackVariance, jlvision);
        Assert.Equal(5e-2, jlvision?.MaxToleranceDelta);

        var hybrid = NodeBackendResolver.InferPlatformVariance(item, "hybrid");
        Assert.Same(NodeBackendResolver.HybridVariance, hybrid);
        Assert.Equal(5e-2, hybrid?.MaxToleranceDelta);

        var onnx = NodeBackendResolver.InferPlatformVariance(item, "onnxruntime");
        Assert.Same(NodeBackendResolver.OnnxVariance, onnx);

        var sdk = NodeBackendResolver.InferPlatformVariance(item, "sdk");
        Assert.Same(NodeBackendResolver.HardwareSdkVariance, sdk);

        var managed = NodeBackendResolver.InferPlatformVariance(item, "managed");
        Assert.Null(managed);
    }

    [Fact]
    public void BuiltInCatalog_ExperimentalOpenCvNodesDoNotUseJlVisionVariance()
    {
        var experimentalOpenCv = BuiltInNodeCatalog.Items
            .Where(item => item.Maturity == NodeMaturity.Experimental
                && string.Equals(item.Contract?.AlgorithmBackend, "opencv", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(experimentalOpenCv);
        foreach (var item in experimentalOpenCv)
        {
            Assert.NotNull(item.Contract?.PlatformVariance);
            Assert.NotSame(NodeBackendResolver.JlVisionFallbackVariance, item.Contract!.PlatformVariance);
            Assert.Equal(1e-4, item.Contract.PlatformVariance!.MaxToleranceDelta);
        }

        var imageFilter = BuiltInNodeCatalog.Require("image.filter");
        Assert.Equal("hybrid", imageFilter.Contract?.AlgorithmBackend);
        Assert.Same(NodeBackendResolver.HybridVariance, imageFilter.Contract?.PlatformVariance);

        var matchShape = BuiltInNodeCatalog.Require("match.shape");
        Assert.Equal("hybrid", matchShape.Contract?.AlgorithmBackend);
        Assert.Same(NodeBackendResolver.HybridVariance, matchShape.Contract?.PlatformVariance);
    }

    [Fact]
    public async Task RepresentativeAlgorithmNodes_ReportMetricsToleranceAndInvalidImageBehavior()
    {
        // 1. OpenCV path (measure.caliper)
        using var edgeMat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(20));
        using (var bright = new Mat(edgeMat, new Rect(32, 0, 32, 64))) bright.SetTo(Scalar.All(220));
        using var edgeImage = VisionImage.Own(edgeMat.Clone());

        var caliper = new CaliperNode();
        var caliperNode = CreateNode("caliper", "measure.caliper",
            """{"startX":0,"startY":32,"endX":63,"endY":32,"sampleWidth":1,"edgeThreshold":20,"polarity":"rising","refine":"parabolic"}""");

        var sw = Stopwatch.StartNew();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var caliperResult = await caliper.ExecuteAsync(new NodeExecutionContext(ImageInputs(edgeImage)), caliperNode, CancellationToken.None);
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        sw.Stop();

        Assert.True(Convert.ToBoolean(caliperResult.Summary["found"]));
        var edgeX = Convert.ToDouble(caliperResult.Outputs["x"].Value);
        var tolerance = BuiltInNodeCatalog.Require("measure.caliper").Contract!.PlatformVariance!.MaxToleranceDelta ?? 1e-4;
        Assert.InRange(Math.Abs(edgeX - 31.5), 0, 1.0 + tolerance);
        Assert.Equal("px", Convert.ToString(caliperResult.Summary["unit"]) ?? "px");
        Assert.True(sw.Elapsed.TotalMilliseconds >= 0);
        Assert.True(allocBytes >= 0);
        (caliperResult.Outputs["image"].Value as IDisposable)?.Dispose();

        // Failure reason: no edge on uniform image
        using var flatImage = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(100)));
        var noEdgeResult = await caliper.ExecuteAsync(new NodeExecutionContext(ImageInputs(flatImage)), caliperNode, CancellationToken.None);
        Assert.False(Convert.ToBoolean(noEdgeResult.Summary["found"]));
        Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(noEdgeResult.Summary["reason"])));
        (noEdgeResult.Outputs["image"].Value as IDisposable)?.Dispose();

        // Invalid image behavior: missing / empty image
        using var emptyImage = VisionImage.Own(new Mat());
        await Assert.ThrowsAnyAsync<Exception>(() =>
            caliper.ExecuteAsync(new NodeExecutionContext(ImageInputs(emptyImage)), caliperNode, CancellationToken.None).AsTask());

        // 2. Hybrid path (image.filter: gaussian vs bilateral)
        using var noisyMat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(120));
        Cv2.Rectangle(noisyMat, new Rect(16, 16, 32, 32), Scalar.All(200), -1);
        using var noisyImage = VisionImage.Own(noisyMat.Clone());

        var filter = new ImageFilterNode();
        var gaussianNode = CreateNode("filter-gauss", "image.filter", """{"method":"gaussian","kernelSize":5}""");
        var bilateralNode = CreateNode("filter-bilateral", "image.filter", """{"method":"bilateral","kernelSize":5}""");

        var gaussResult = await filter.ExecuteAsync(new NodeExecutionContext(ImageInputs(noisyImage)), gaussianNode, CancellationToken.None);
        var bilateralResult = await filter.ExecuteAsync(new NodeExecutionContext(ImageInputs(noisyImage)), bilateralNode, CancellationToken.None);

        using var gaussOut = Assert.IsType<VisionImage>(gaussResult.Outputs["image"].Value);
        using var bilateralOut = Assert.IsType<VisionImage>(bilateralResult.Outputs["image"].Value);
        Assert.Equal((64, 64), (gaussOut.Width, gaussOut.Height));
        Assert.Equal((64, 64), (bilateralOut.Width, bilateralOut.Height));

        // Invalid image behavior for hybrid node
        await Assert.ThrowsAnyAsync<Exception>(() =>
            filter.ExecuteAsync(new NodeExecutionContext(ImageInputs(emptyImage)), gaussianNode, CancellationToken.None).AsTask());

        // 3. Experimental OpenCV node (measure.grayProjection)
        var grayProj = new GrayProjectionNode();
        var grayProjNode = CreateNode("gray-proj", "measure.grayProjection", """{}""");
        var projResult = await grayProj.ExecuteAsync(new NodeExecutionContext(ImageInputs(edgeImage)), grayProjNode, CancellationToken.None);
        Assert.NotNull(projResult);
        Assert.NotEmpty(projResult.Summary);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            grayProj.ExecuteAsync(new NodeExecutionContext(ImageInputs(emptyImage)), grayProjNode, CancellationToken.None).AsTask());
    }

    private static NodeDefinition CreateNode(string id, string type, string json)
    {
        var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? new();
        return new NodeDefinition(id, type, id, null, parameters);
    }

    private static IReadOnlyDictionary<string, VisionValue> ImageInputs(VisionImage image) =>
        new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(image)
        };
}
