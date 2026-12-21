using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.pointLineDistance 增强回归：2D/3D、无限直线/线段、有符号距离、垂足与投影比例、
/// 距离方向、单位转换以及点/线坐标系信息输出。
/// </summary>
public sealed class PointLineDistanceImprovementTests
{
    private static NodeDefinition Def(string json = "{}") => new("test", "measure.pointLineDistance", null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new PointLineDistanceNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);

    private static Dictionary<string, VisionValue> Line2D(
        double x1, double y1, double x2, double y2, double px, double py)
        => new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(px, py)),
            ["line"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(x1, y1), new VisionPoint2D(x2, y2)))
        };

    private static VisionCoordinatePoint3D P3(double x, double y, double z, string frame = "World", string unit = "mm")
        => new(x, y, z, frame, unit);

    private static VisionCoordinateLine3D L3(
        VisionCoordinatePoint3D start, VisionCoordinatePoint3D end) => new(start, end);

    private static Dictionary<string, VisionValue> Line3D(VisionCoordinatePoint3D p, VisionCoordinateLine3D line)
        => new()
        {
            ["point3D"] = VisionValue.CoordinatePoint3D(p),
            ["line3D"] = VisionValue.CoordinateLine3D(line)
        };

    [Fact]
    public async Task TwoD_SignedDistanceSegmentProjectionAndDirection()
    {
        var inside = await Run(Line2D(0, 0, 10, 0, 5, 5), """{"segment":true}""");
        Assert.Equal(5, inside.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(5, inside.Outputs["lineDistance"].Require<double>("lineDistance"), 9);
        Assert.Equal(-5, inside.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        Assert.True(inside.Outputs["signedDistanceDefined"].Require<bool>("signedDistanceDefined"));
        Assert.Equal(0, inside.Outputs["signedNormalX"].Require<double>("signedNormalX"), 9);
        Assert.Equal(-1, inside.Outputs["signedNormalY"].Require<double>("signedNormalY"), 9);
        var closest = inside.Outputs["closestPoint"].Require<VisionPoint2D>("closestPoint");
        var projected = inside.Outputs["projectedPoint"].Require<VisionPoint2D>("projectedPoint");
        Assert.Equal(5, closest.X, 9); Assert.Equal(0, closest.Y, 9);
        Assert.Equal(5, projected.X, 9); Assert.Equal(0, projected.Y, 9);
        Assert.Equal(0.5, inside.Outputs["projectionT"].Require<double>("projectionT"), 9);
        Assert.Equal(0.5, inside.Outputs["rawProjectionT"].Require<double>("rawProjectionT"), 9);
        Assert.Equal(0.5, inside.Outputs["projectionRatio"].Require<double>("projectionRatio"), 9);
        Assert.Equal(5, inside.Outputs["closestPointX"].Require<double>("closestPointX"), 9);
        Assert.Equal(0, inside.Outputs["closestPointY"].Require<double>("closestPointY"), 9);
        Assert.Equal(0, inside.Outputs["closestPointZ"].Require<double>("closestPointZ"), 9);
        Assert.Equal(0, inside.Outputs["distanceVectorX"].Require<double>("distanceVectorX"), 9);
        Assert.Equal(5, inside.Outputs["distanceVectorY"].Require<double>("distanceVectorY"), 9);
        Assert.True(inside.Outputs["distanceDirectionDefined"].Require<bool>("distanceDirectionDefined"));
        Assert.Equal(0, inside.Outputs["distanceDirectionX"].Require<double>("distanceDirectionX"), 9);
        Assert.Equal(1, inside.Outputs["distanceDirectionY"].Require<double>("distanceDirectionY"), 9);
        Assert.Equal(90, inside.Outputs["distanceDirectionPolarDeg"].Require<double>("distanceDirectionPolarDeg"), 6);
        Assert.Equal("2D", inside.Outputs["dimension"].Require<string>("dimension"));
        Assert.Equal(10, inside.Outputs["lineLength"].Require<double>("lineLength"), 9);
        Assert.Equal("parameters", inside.Outputs["coordinateMetadataSource"].Require<string>("coordinateMetadataSource"));
        Assert.Equal("image", inside.Outputs["pointFrame"].Require<string>("pointFrame"));
        Assert.Equal("image", inside.Outputs["lineFrame"].Require<string>("lineFrame"));
        Assert.Equal("image", inside.Outputs["resultFrame"].Require<string>("resultFrame"));
        Assert.Equal("px", inside.Outputs["sourceUnit"].Require<string>("sourceUnit"));
        Assert.Equal("px", inside.Outputs["resultUnit"].Require<string>("resultUnit"));
        Assert.Equal("px", inside.Outputs["unit"].Require<string>("unit"));
        Assert.True(inside.Outputs["frameConsistent"].Require<bool>("frameConsistent"));
        Assert.False(inside.Outputs["unitConverted"].Require<bool>("unitConverted"));
        Assert.Equal(1, inside.Outputs["unitConversionFactor"].Require<double>("unitConversionFactor"), 9);

        var beyond = await Run(Line2D(0, 0, 10, 0, 15, 5), """{"segment":true}""");
        closest = beyond.Outputs["closestPoint"].Require<VisionPoint2D>("closestPoint");
        projected = beyond.Outputs["projectedPoint"].Require<VisionPoint2D>("projectedPoint");
        Assert.Equal(10, closest.X, 9); Assert.Equal(0, closest.Y, 9);
        Assert.Equal(15, projected.X, 9); Assert.Equal(0, projected.Y, 9);
        Assert.Equal(1, beyond.Outputs["projectionT"].Require<double>("projectionT"), 9);
        Assert.Equal(1.5, beyond.Outputs["rawProjectionT"].Require<double>("rawProjectionT"), 9);
        Assert.Equal(1, beyond.Outputs["projectionRatio"].Require<double>("projectionRatio"), 9);
        Assert.True(beyond.Outputs["projectionClamped"].Require<bool>("projectionClamped"));
        Assert.Equal("clamped-to-end", beyond.Outputs["clampReason"].Require<string>("clampReason"));
        Assert.False(beyond.Outputs["withinSegment"].Require<bool>("withinSegment"));
        Assert.Equal(-5, beyond.Outputs["signedDistance"].Require<double>("signedDistance"), 9);

        var infinite = await Run(Line2D(0, 0, 10, 0, 15, 5));
        Assert.Equal("infinite-line", infinite.Outputs["referenceKind"].Require<string>("referenceKind"));
        Assert.Equal(1.5, infinite.Outputs["projectionT"].Require<double>("projectionT"), 9);
        Assert.False(infinite.Outputs["projectionClamped"].Require<bool>("projectionClamped"));
        Assert.Equal("not-clamped", infinite.Outputs["clampReason"].Require<string>("clampReason"));
    }

    [Fact]
    public async Task UnitConversion_HandlesPhysicalScalingAndPixelToPhysical()
    {
        var physical = await Run(Line2D(10, 0, 110, 0, 60, 25),
            """{"sourceFrame":"Workpiece","sourceUnit":"mm","allowUnprovenancedUnits":true,"targetUnit":"um"}""");
        Assert.Equal(25000, physical.Outputs["distance"].Require<double>("distance"), 6);
        Assert.Equal(-25000, physical.Outputs["signedDistance"].Require<double>("signedDistance"), 6);
        Assert.Equal(25000, physical.Outputs["lineDistance"].Require<double>("lineDistance"), 6);
        Assert.Equal(1000, physical.Outputs["unitConversionFactor"].Require<double>("unitConversionFactor"), 9);
        Assert.True(physical.Outputs["unitConverted"].Require<bool>("unitConverted"));
        Assert.Equal("mm", physical.Outputs["sourceUnit"].Require<string>("sourceUnit"));
        Assert.Equal("um", physical.Outputs["targetUnit"].Require<string>("targetUnit"));
        Assert.Equal("um", physical.Outputs["resultUnit"].Require<string>("resultUnit"));
        Assert.Equal("Workpiece", physical.Outputs["resultFrame"].Require<string>("resultFrame"));
        Assert.True(physical.Outputs["unitCalibrated"].Require<bool>("unitCalibrated"));
        var projected = physical.Outputs["projectedPoint"].Require<VisionPoint2D>("projectedPoint");
        Assert.Equal(60000, projected.X, 3);
        Assert.Equal(0, projected.Y, 3);
        Assert.Equal(25, physical.Outputs["distanceInSourceUnit"].Require<double>("distanceInSourceUnit"), 9);
        Assert.Equal(-25, physical.Outputs["signedDistanceInSourceUnit"].Require<double>("signedDistanceInSourceUnit"), 9);
        Assert.Equal(1, physical.Outputs["distanceDirectionY"].Require<double>("distanceDirectionY"), 9);

        var pixelToMm = await Run(Line2D(0, 0, 10, 0, 5, 5),
            """{"sourceFrame":"image","sourceUnit":"px","targetUnit":"mm","pixelSize":0.05}""");
        Assert.Equal(0.25, pixelToMm.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(0.05, pixelToMm.Outputs["unitConversionFactor"].Require<double>("unitConversionFactor"), 9);
        var pixelProjected = pixelToMm.Outputs["projectedPoint"].Require<VisionPoint2D>("projectedPoint");
        Assert.Equal(0.25, pixelProjected.X, 9);
        Assert.Equal(5, pixelToMm.Outputs["distanceInSourceUnit"].Require<double>("distanceInSourceUnit"), 9);

        var missingPixelSize = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(Line2D(0, 0, 10, 0, 5, 5), """{"targetUnit":"mm"}"""));
        Assert.Contains("pixelSize", missingPixelSize.Message);
        var physicalToPx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(Line2D(0, 0, 10, 0, 5, 5),
                """{"sourceFrame":"Workpiece","sourceUnit":"mm","allowUnprovenancedUnits":true,"targetUnit":"px"}"""));
        Assert.Contains("targetUnit px", physicalToPx.Message);
        var unprovenanced = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(Line2D(0, 0, 10, 0, 5, 5),
                """{"sourceFrame":"Workpiece","sourceUnit":"mm","targetUnit":"um"}"""));
        Assert.Contains("physicalUnitRequiresProvenance", unprovenanced.Message);
    }

    [Fact]
    public async Task ThreeD_InfiniteAndSegment_ProducesFeetSignedDistanceAndDirection()
    {
        var line = L3(P3(0, 0, 0), P3(10, 0, 0));
        var result = await Run(Line3D(P3(4, 3, 4), line), """{"segment":true}""");
        Assert.Equal(5, result.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(5, result.Outputs["lineDistance"].Require<double>("lineDistance"), 9);
        Assert.Equal("3D", result.Outputs["dimension"].Require<string>("dimension"));
        Assert.Equal(0.4, result.Outputs["rawProjectionT"].Require<double>("rawProjectionT"), 9);
        Assert.Equal(0.4, result.Outputs["projectionT"].Require<double>("projectionT"), 9);
        Assert.Equal(0.4, result.Outputs["projectionRatio"].Require<double>("projectionRatio"), 9);
        Assert.False(result.Outputs["projectionClamped"].Require<bool>("projectionClamped"));
        var closest = result.Outputs["closestPoint3D"].Require<VisionCoordinatePoint3D>("closestPoint3D");
        var projected = result.Outputs["projectedPoint3D"].Require<VisionCoordinatePoint3D>("projectedPoint3D");
        Assert.Equal(4, closest.X, 9); Assert.Equal(0, closest.Y, 9); Assert.Equal(0, closest.Z, 9);
        Assert.Equal("World", closest.Frame); Assert.Equal("mm", closest.Unit);
        Assert.Equal(4, projected.X, 9); Assert.Equal(0, projected.Y, 9); Assert.Equal(0, projected.Z, 9);
        Assert.Equal(4, result.Outputs["closestPointX"].Require<double>("closestPointX"), 9);
        Assert.Equal(0, result.Outputs["closestPointY"].Require<double>("closestPointY"), 9);
        Assert.Equal(0, result.Outputs["closestPointZ"].Require<double>("closestPointZ"), 9);
        Assert.Equal(0, result.Outputs["distanceVectorX"].Require<double>("distanceVectorX"), 9);
        Assert.Equal(3, result.Outputs["distanceVectorY"].Require<double>("distanceVectorY"), 9);
        Assert.Equal(4, result.Outputs["distanceVectorZ"].Require<double>("distanceVectorZ"), 9);
        Assert.Equal(0, result.Outputs["distanceDirectionX"].Require<double>("distanceDirectionX"), 9);
        Assert.Equal(0.6, result.Outputs["distanceDirectionY"].Require<double>("distanceDirectionY"), 9);
        Assert.Equal(0.8, result.Outputs["distanceDirectionZ"].Require<double>("distanceDirectionZ"), 9);
        Assert.Equal(90, result.Outputs["distanceDirectionPolarDeg"].Require<double>("distanceDirectionPolarDeg"), 6);
        Assert.False(result.Outputs["signedDistanceDefined"].Require<bool>("signedDistanceDefined"));
        Assert.Equal(5, result.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        Assert.Equal("3DUnsignedWithoutNormal", result.Outputs["signedConvention"].Require<string>("signedConvention"));
        Assert.Equal("coordinateTypes", result.Outputs["coordinateMetadataSource"].Require<string>("coordinateMetadataSource"));
        Assert.Equal("World", result.Outputs["pointFrame"].Require<string>("pointFrame"));
        Assert.Equal("World", result.Outputs["lineFrame"].Require<string>("lineFrame"));
        Assert.Equal("World", result.Outputs["resultFrame"].Require<string>("resultFrame"));
        Assert.Equal("mm", result.Outputs["pointUnit"].Require<string>("pointUnit"));
        Assert.Equal("mm", result.Outputs["lineUnit"].Require<string>("lineUnit"));
        Assert.Equal("mm", result.Outputs["resultUnit"].Require<string>("resultUnit"));
        Assert.True(result.Outputs["frameConsistent"].Require<bool>("frameConsistent"));
        Assert.Equal(Math.Sqrt(41), result.Outputs["endpointDistance"].Require<double>("endpointDistance"), 9);

        var signedWithNormal = await Run(Line3D(P3(4, 3, 4), line),
            """{"segment":true,"signedNormalJson":"[0,1,0]"}""");
        Assert.True(signedWithNormal.Outputs["signedDistanceDefined"].Require<bool>("signedDistanceDefined"));
        Assert.Equal(3, signedWithNormal.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        Assert.Equal(1, signedWithNormal.Outputs["signedNormalY"].Require<double>("signedNormalY"), 9);
        Assert.Equal("3DRequestedNormalProjectedPerpendicularToLine", signedWithNormal.Outputs["signedConvention"].Require<string>("signedConvention"));

        var outside = await Run(Line3D(P3(13, 3, 4), line),
            """{"segment":true,"signedNormalJson":"[0,1,0]"}""");
        Assert.Equal(1.3, outside.Outputs["rawProjectionT"].Require<double>("rawProjectionT"), 9);
        Assert.Equal(1, outside.Outputs["projectionT"].Require<double>("projectionT"), 9);
        Assert.Equal(1, outside.Outputs["projectionRatio"].Require<double>("projectionRatio"), 9);
        Assert.True(outside.Outputs["projectionClamped"].Require<bool>("projectionClamped"));
        Assert.Equal("clamped-to-end", outside.Outputs["clampReason"].Require<string>("clampReason"));
        Assert.False(outside.Outputs["withinSegment"].Require<bool>("withinSegment"));
        var outsideClosest = outside.Outputs["closestPoint3D"].Require<VisionCoordinatePoint3D>("closestPoint3D");
        var outsideProjected = outside.Outputs["projectedPoint3D"].Require<VisionCoordinatePoint3D>("projectedPoint3D");
        Assert.Equal(10, outsideClosest.X, 9);
        Assert.Equal(13, outsideProjected.X, 9);
        Assert.Equal(Math.Sqrt(34), outside.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(5, outside.Outputs["lineDistance"].Require<double>("lineDistance"), 9);

        var toCm = await Run(Line3D(P3(4, 3, 4), line),
            """{"signedNormalJson":"[0,1,0]","targetUnit":"cm"}""");
        Assert.Equal(0.5, toCm.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(0.3, toCm.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        Assert.Equal(0.1, toCm.Outputs["unitConversionFactor"].Require<double>("unitConversionFactor"), 9);
        Assert.True(toCm.Outputs["unitConverted"].Require<bool>("unitConverted"));
        Assert.Equal("cm", toCm.Outputs["resultUnit"].Require<string>("resultUnit"));
        Assert.Equal("cm", toCm.Outputs["targetUnit"].Require<string>("targetUnit"));
        var cmProjected = toCm.Outputs["projectedPoint3D"].Require<VisionCoordinatePoint3D>("projectedPoint3D");
        Assert.Equal(0.4, cmProjected.X, 9);
        Assert.Equal("cm", cmProjected.Unit);

        // 输入端点使用不同物理单位时自动换算到 line start 的单位。
        var mixedUnitLine = L3(P3(0, 0, 0, "World", "mm"), P3(1, 0, 0, "World", "cm"));
        var mixedUnit = await Run(Line3D(P3(0.4, 0.3, 0.4, "World", "cm"), mixedUnitLine));
        Assert.Equal(5, mixedUnit.Outputs["distance"].Require<double>("distance"), 2);
        Assert.Equal("cm", mixedUnit.Outputs["pointUnit"].Require<string>("pointUnit"));
        Assert.Equal("mm", mixedUnit.Outputs["lineUnit"].Require<string>("lineUnit"));
        Assert.Equal("cm", mixedUnit.Outputs["lineEndUnit"].Require<string>("lineEndUnit"));
        Assert.True(mixedUnit.Outputs["unitConverted"].Require<bool>("unitConverted"));
    }

    [Fact]
    public async Task ThreeD_ValidationErrors_AreExplicit()
    {
        var line = L3(P3(0, 0, 0), P3(10, 0, 0));
        var wrongFrame = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(Line3D(P3(1, 1, 1, "Other"), line)));
        Assert.Contains("frameMismatch", wrongFrame.Message);

        var parallelNormal = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(Line3D(P3(4, 3, 4), line), """{"signedNormalJson":"[1,0,0]"}"""));
        Assert.Contains("parallel", parallelNormal.Message);
        var badNormal = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(Line3D(P3(4, 3, 4), line), """{"signedNormalJson":"[0,1]"}"""));
        Assert.Contains("signedNormalJson", badNormal.Message);
        var invalidUnit = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(Line3D(P3(4, 3, 4, "World", "px"), line)));
        Assert.Contains("unit", invalidUnit.Message);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(new Dictionary<string, VisionValue> { ["point3D"] = VisionValue.CoordinatePoint3D(P3(1, 2, 3)) }));
        Assert.Contains("point3D", missing.Message);
        var mixed = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(new Dictionary<string, VisionValue>
            {
                ["point"] = VisionValue.Point(new VisionPoint2D(1, 1)),
                ["line"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(10, 0))),
                ["point3D"] = VisionValue.CoordinatePoint3D(P3(1, 2, 3)),
                ["line3D"] = VisionValue.CoordinateLine3D(line)
            }));
        Assert.Contains("not both", mixed.Message);
    }
}
