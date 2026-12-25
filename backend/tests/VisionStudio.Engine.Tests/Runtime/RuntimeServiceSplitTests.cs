using System.Text.Json;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests.Runtime;

public sealed class RuntimeServiceSplitTests
{
    [Fact]
    public void NodePortCompatibility_EnforcesControlAndNumericWideningRules()
    {
        Assert.True(NodePortCompatibility.AreCompatible(VisionDataType.Integer, VisionDataType.Double));
        Assert.False(NodePortCompatibility.AreCompatible(VisionDataType.Double, VisionDataType.Integer));
        Assert.True(NodePortCompatibility.AreCompatible(VisionDataType.Control, VisionDataType.Control));
        Assert.False(NodePortCompatibility.AreCompatible(VisionDataType.Control, VisionDataType.Any));
        Assert.True(NodePortCompatibility.AreCompatible(VisionDataType.Any, VisionDataType.String));
    }

    [Fact]
    public void NodeParameterValidator_RejectsNonFiniteAndEmptyFrameOutputs()
    {
        var exNaN = Assert.Throws<InvalidOperationException>(() =>
            VisionStudio.Engine.Runtime.NodeParameterValidator.ValidateOutputNumericAndFrameContract(
                "measure.test", "n1", "score", VisionValue.Double(double.NaN)));
        Assert.Contains("non-finite", exNaN.Message, StringComparison.OrdinalIgnoreCase);

        var exFrame = Assert.Throws<InvalidOperationException>(() =>
            VisionStudio.Engine.Runtime.NodeParameterValidator.ValidateOutputNumericAndFrameContract(
                "measure.test", "n1", "coordinateFrame", VisionValue.String("   ")));
        Assert.Contains("empty coordinate frame", exFrame.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NodeTimeoutManager_FallsBackToDefaultNodeTimeoutWhenNodeTimeoutIsUnset()
    {
        var manager = new NodeTimeoutManager();
        var node = new NodeDefinition("n1", "value.constant", "n1", null, null);

        Assert.Equal(250, manager.ResolveTimeoutMs(node, 250));

        var nodeWithTimeout = new NodeDefinition(
            "n2",
            "value.constant",
            "n2",
            null,
            new Dictionary<string, JsonElement> { ["__timeoutMs"] = JsonSerializer.SerializeToElement(500) });
        Assert.Equal(500, manager.ResolveTimeoutMs(nodeWithTimeout, 250));
    }

    [Fact]
    public void NodeDiagnosticReporter_SnapshotsPolygonRoiAndLazyContoursSafely()
    {
        var points = Enumerable.Range(0, 300).Select(i => new VisionRoiPoint(i, i * 2)).ToArray();
        var roi = new VisionRoi(VisionRoiType.Polygon, Points: points);
        var roiSnapshot = NodeDiagnosticReporter.SnapshotValue(new VisionValue(VisionDataType.Roi, roi));
        Assert.Contains("300 vertices", roiSnapshot.Display);

        var contours = new[]
        {
            new VisionContour(
                0,
                [new VisionPoint2D(0, 0), new VisionPoint2D(10, 0), new VisionPoint2D(10, 10)],
                3,
                true,
                50,
                30,
                0.7,
                new VisionRectangle2D(0, 0, 10, 10, 0),
                new VisionCircle(5, 5, 5))
        };
        var contourSnapshot = NodeDiagnosticReporter.SnapshotValue(new VisionValue(VisionDataType.Contour, contours));
        Assert.Equal("Contours 1", contourSnapshot.Display);
        Assert.Equal("Contour", contourSnapshot.Type);
    }

    [Fact]
    public void NodeContractVersionPolicy_And_BackendResolver_PreserveCatalogBehavior()
    {
        Assert.Equal("jlvision", NodeBackendResolver.ResolveBackend("jlvision.imageGen"));
        Assert.Equal("onnxruntime", NodeBackendResolver.ResolveBackend("inference.detect"));
        Assert.Equal("unspecified", NodeBackendResolver.ResolveBackend(null));
        Assert.True(NodeContractVersionPolicy.CompareRuntimeVersion("0.63.0", "0.62.9") > 0);
        Assert.Equal(0, NodeContractVersionPolicy.CompareRuntimeVersion("v0.63.0-rc1", "0.63.0"));
        Assert.NotEmpty(NodeContractRegistry.Declarations);
    }
}
