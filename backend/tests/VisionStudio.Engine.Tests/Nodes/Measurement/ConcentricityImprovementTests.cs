using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.concentricity 增强回归：显式参考圆/被测圆、直径制/半径制口径、
/// 偏移分量与方向、不同坐标系变换、拟合不确定度、基准圆质量门和轴线同心度扩展。
/// </summary>
public sealed class ConcentricityImprovementTests
{
    private static NodeDefinition Def(string json = "{}") => new("test", "measure.concentricity", null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new ConcentricityNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);

    private static Dictionary<string, VisionValue> Legacy(VisionCircle reference, VisionCircle measured)
        => new() { ["circleA"] = VisionValue.Circle(reference), ["circleB"] = VisionValue.Circle(measured) };

    private static Dictionary<string, VisionValue> Explicit(VisionCircle reference, VisionCircle measured)
        => new() { ["datumCircle"] = VisionValue.Circle(reference), ["measuredCircle"] = VisionValue.Circle(measured) };

    private static VisionTransform2D Transform(
        string sourceFrame, string targetFrame, string targetUnit,
        double h00, double h01, double h02, double h10, double h11, double h12)
        => new(sourceFrame, targetFrame, targetUnit, h00, h01, h02, h10, h11, h12, 0, 0, 1);

    [Fact]
    public async Task ExplicitReferenceAndMeasuredRoles_WithOffsetDirectionAndLegacyAliases()
    {
        var result = await Run(Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 12)));

        Assert.Equal(5, result.Outputs["centerDistance"].Require<double>("centerDistance"), 9);
        Assert.Equal(10, result.Outputs["diametralOffset"].Require<double>("diametralOffset"), 9);
        Assert.Equal(5, result.Outputs["eccentricity"].Require<double>("eccentricity"), 9);
        Assert.Equal(10, result.Outputs["concentricity"].Require<double>("concentricity"), 9);
        Assert.Equal("radial", result.Outputs["eccentricityMode"].Require<string>("eccentricityMode"));
        Assert.Equal(3, result.Outputs["offsetX"].Require<double>("offsetX"), 9);
        Assert.Equal(4, result.Outputs["offsetY"].Require<double>("offsetY"), 9);
        Assert.Equal(3, result.Outputs["deltaX"].Require<double>("deltaX"), 9);
        Assert.Equal(4, result.Outputs["deltaY"].Require<double>("deltaY"), 9);
        Assert.Equal(5, result.Outputs["offsetDistance"].Require<double>("offsetDistance"), 9);
        Assert.Equal(53.13010235, result.Outputs["offsetAngleDeg"].Require<double>("offsetAngleDeg"), 5);
        Assert.Equal(53.13010235, result.Outputs["offsetDirectionDeg"].Require<double>("offsetDirectionDeg"), 5);
        Assert.Equal(0.6, result.Outputs["offsetUnitX"].Require<double>("offsetUnitX"), 9);
        Assert.Equal(0.8, result.Outputs["offsetUnitY"].Require<double>("offsetUnitY"), 9);
        Assert.True(result.Outputs["directionDefined"].Require<bool>("directionDefined"));
        Assert.Equal("datumCircle", result.Outputs["referenceCircle"].Require<string>("referenceCircle"));
        Assert.Equal("measuredCircle", result.Outputs["measuredCircle"].Require<string>("measuredCircle"));
        Assert.Equal("measuredCircle", result.Outputs["measuredCircle"].Require<string>("measuredCircle"));
        var referenceCenter = result.Outputs["referenceCenter"].Require<VisionPoint2D>("referenceCenter");
        var measuredCenter = result.Outputs["measuredCenter"].Require<VisionPoint2D>("measuredCenter");
        Assert.Equal(0, referenceCenter.X, 9); Assert.Equal(0, referenceCenter.Y, 9);
        Assert.Equal(3, measuredCenter.X, 9); Assert.Equal(4, measuredCenter.Y, 9);
        Assert.Equal(10, result.Outputs["referenceRadius"].Require<double>("referenceRadius"), 9);
        Assert.Equal(12, result.Outputs["measuredRadius"].Require<double>("measuredRadius"), 9);
        Assert.Equal("px", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("image", result.Outputs["comparisonFrame"].Require<string>("comparisonFrame"));
        Assert.False(result.Outputs["coordinateTransformApplied"].Require<bool>("coordinateTransformApplied"));

        var zero = await Run(Explicit(new VisionCircle(5, 5, 10), new VisionCircle(5, 5, 10)));
        Assert.False(zero.Outputs["directionDefined"].Require<bool>("directionDefined"));
        Assert.Equal(0, zero.Outputs["offsetUnitX"].Require<double>("offsetUnitX"), 9);
        Assert.Equal(0, zero.Outputs["offsetUnitY"].Require<double>("offsetUnitY"), 9);

        var legacy = await Run(Legacy(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10)));
        Assert.Equal("circleA", legacy.Outputs["referenceCircle"].Require<string>("referenceCircle"));
        Assert.Equal("circleB", legacy.Outputs["measuredCircle"].Require<string>("measuredCircle"));
        Assert.Equal(5, legacy.Outputs["centerDistance"].Require<double>("centerDistance"), 9);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(new Dictionary<string, VisionValue>
        {
            ["datumCircle"] = VisionValue.Circle(new VisionCircle(0, 0, 10))
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(new Dictionary<string, VisionValue>
        {
            ["circleA"] = VisionValue.Circle(new VisionCircle(0, 0, 10)),
            ["circleB"] = VisionValue.Circle(new VisionCircle(3, 4, 10)),
            ["datumCircle"] = VisionValue.Circle(new VisionCircle(0, 0, 10)),
            ["measuredCircle"] = VisionValue.Circle(new VisionCircle(3, 4, 10))
        }));
    }

    [Fact]
    public async Task EccentricityModes_UseRadialDiametralAndCoaxialToleranceBasis()
    {
        var inputs = Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10));

        var radialPass = await Run(inputs, """{"eccentricityMode":"radial","maxCenterDistance":5.1}""");
        Assert.Equal(5, radialPass.Outputs["measuredValue"].Require<double>("measuredValue"), 9);
        Assert.Equal(5, radialPass.Outputs["toleranceUpperBound"].Require<double>("toleranceUpperBound"), 9);
        Assert.True(radialPass.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("pass", radialPass.Outputs["evaluationState"].Require<string>("evaluationState"));

        var diametralFail = await Run(inputs, """{"eccentricityMode":"diametral","maxCenterDistance":9}""");
        Assert.Equal(10, diametralFail.Outputs["measuredValue"].Require<double>("measuredValue"), 9);
        Assert.Equal("diametral", diametralFail.Outputs["toleranceBasis"].Require<string>("toleranceBasis"));
        Assert.False(diametralFail.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("center-distance-exceeded", diametralFail.Outputs["reason"].Require<string>("reason"));
        var diametralPass = await Run(inputs, """{"eccentricityMode":"diametral","maxCenterDistance":10.1}""");
        Assert.True(diametralPass.Outputs["withinTolerance"].Require<bool>("withinTolerance"));

        // 轴线沿 +X：垂直分量为 offsetY=4，同轴度按直径制为 2*4=8；沿轴分量 offsetX=3。
        var coaxialFail = await Run(inputs, """{"eccentricityMode":"coaxial","maxCenterDistance":7.9,"axisDirectionDeg":0}""");
        Assert.Equal(4, coaxialFail.Outputs["axisRadialOffset"].Require<double>("axisRadialOffset"), 9);
        Assert.Equal(3, coaxialFail.Outputs["axisAlongOffset"].Require<double>("axisAlongOffset"), 9);
        Assert.Equal(8, coaxialFail.Outputs["axisCoaxiality"].Require<double>("axisCoaxiality"), 9);
        Assert.Equal(8, coaxialFail.Outputs["measuredValue"].Require<double>("measuredValue"), 9);
        Assert.False(coaxialFail.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("axis-coaxiality-exceeded", coaxialFail.Outputs["reason"].Require<string>("reason"));
        var coaxialPass = await Run(inputs, """{"eccentricityMode":"coaxial","maxCenterDistance":8.1,"axisDirectionDeg":0}""");
        Assert.True(coaxialPass.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("referenceCenterDirection", coaxialPass.Outputs["axisSource"].Require<string>("axisSource"));
        Assert.Equal(0, coaxialPass.Outputs["axisDirectionDeg"].Require<double>("axisDirectionDeg"), 6);
    }

    [Fact]
    public async Task DifferentCoordinateFrames_ApplyTransformsBeforeComparingCircles()
    {
        var inputs = Explicit(new VisionCircle(5, 5, 10), new VisionCircle(4, 8, 5));
        inputs["referenceTransform"] = VisionValue.Transform(
            Transform("refCam", "base", "mm", 2, 0, 100, 0, 2, 50));
        inputs["measuredTransform"] = VisionValue.Transform(
            Transform("measCam", "base", "mm", 1, 0, 112, 0, 1, 60));

        var result = await Run(inputs);
        Assert.True(result.Outputs["coordinateTransformApplied"].Require<bool>("coordinateTransformApplied"));
        Assert.True(result.Outputs["referenceTransformApplied"].Require<bool>("referenceTransformApplied"));
        Assert.True(result.Outputs["measuredTransformApplied"].Require<bool>("measuredTransformApplied"));
        Assert.Equal("base", result.Outputs["comparisonFrame"].Require<string>("comparisonFrame"));
        Assert.Equal("mm", result.Outputs["comparisonUnit"].Require<string>("comparisonUnit"));
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        var referenceCenter = result.Outputs["referenceCenter"].Require<VisionPoint2D>("referenceCenter");
        var measuredCenter = result.Outputs["measuredCenter"].Require<VisionPoint2D>("measuredCenter");
        Assert.Equal(110, referenceCenter.X, 9); Assert.Equal(60, referenceCenter.Y, 9);
        Assert.Equal(116, measuredCenter.X, 9); Assert.Equal(68, measuredCenter.Y, 9);
        Assert.Equal(20, result.Outputs["referenceRadius"].Require<double>("referenceRadius"), 9);
        Assert.Equal(5, result.Outputs["measuredRadius"].Require<double>("measuredRadius"), 9);
        Assert.Equal(2, result.Outputs["referenceFrameScale"].Require<double>("referenceFrameScale"), 9);
        Assert.Equal(1, result.Outputs["measuredFrameScale"].Require<double>("measuredFrameScale"), 9);
        Assert.Equal(6, result.Outputs["offsetX"].Require<double>("offsetX"), 9);
        Assert.Equal(8, result.Outputs["offsetY"].Require<double>("offsetY"), 9);
        Assert.Equal(10, result.Outputs["centerDistance"].Require<double>("centerDistance"), 9);

        var mismatched = new Dictionary<string, VisionValue>(inputs)
        {
            ["measuredTransform"] = VisionValue.Transform(Transform("measCam", "other", "mm", 1, 0, 0, 0, 1, 0))
        };
        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(mismatched));
        Assert.Contains("same frame and unit", mismatch.Message);
        var unitMismatch = new Dictionary<string, VisionValue>(inputs)
        {
            ["measuredTransform"] = VisionValue.Transform(Transform("measCam", "base", "px", 1, 0, 0, 0, 1, 0))
        };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(unitMismatch));
    }

    [Fact]
    public async Task FitUncertainty_ReportsComponentsSourceAndGate()
    {
        var inputs = Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10));
        inputs["referenceQuality"] = VisionValue.String("""{"centerStdDevX":0.1,"centerStdDevY":0.2,"radiusStdDev":0.3}""");
        inputs["measuredQuality"] = VisionValue.String("""{"centerStdDevX":0.3,"centerStdDevY":0.4,"radiusStdDev":0.5}""");

        var result = await Run(inputs);
        Assert.True(result.Outputs["uncertaintyAvailable"].Require<bool>("uncertaintyAvailable"));
        Assert.Equal("quality-center-stddev", result.Outputs["uncertaintySource"].Require<string>("uncertaintySource"));
        Assert.Equal(Math.Sqrt(0.05), result.Outputs["referenceCenterUncertainty"].Require<double>("referenceCenterUncertainty"), 6);
        Assert.Equal(0.5, result.Outputs["measuredCenterUncertainty"].Require<double>("measuredCenterUncertainty"), 6);
        Assert.Equal(Math.Sqrt(0.3), result.Outputs["centerUncertaintyPx"].Require<double>("centerUncertaintyPx"), 6);
        Assert.Equal(Math.Sqrt(0.1), result.Outputs["offsetStdDevX"].Require<double>("offsetStdDevX"), 6);
        Assert.Equal(Math.Sqrt(0.2), result.Outputs["offsetStdDevY"].Require<double>("offsetStdDevY"), 6);
        Assert.Equal(0.3, result.Outputs["referenceRadiusUncertainty"].Require<double>("referenceRadiusUncertainty"), 9);
        Assert.Equal(0.5, result.Outputs["measuredRadiusUncertainty"].Require<double>("measuredRadiusUncertainty"), 9);
        var bounded = await Run(inputs, """{"maxCenterDistance":10,"maxCenterUncertainty":0.5}""");
        Assert.False(bounded.Outputs["uncertaintyOk"].Require<bool>("uncertaintyOk"));
        Assert.Equal("uncertainty-exceeded", bounded.Outputs["evaluationState"].Require<string>("evaluationState"));
        Assert.Equal("center-uncertainty-exceeded", bounded.Outputs["reason"].Require<string>("reason"));

        var fallbackInputs = Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10));
        fallbackInputs["qualityA"] = VisionValue.String("""{"fitError":0.02,"sampleCount":40,"coverageDeg":300}""");
        fallbackInputs["qualityB"] = VisionValue.String("""{"rmsError":0.03,"inlierCount":36,"coverageDeg":280}""");
        var fallback = await Run(fallbackInputs);
        Assert.Equal("quality-fit-error-coverage", fallback.Outputs["uncertaintySource"].Require<string>("uncertaintySource"));
        Assert.True(fallback.Outputs["centerUncertaintyPx"].Require<double>("centerUncertaintyPx") > 0);

        var noQuality = await Run(Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10)));
        Assert.False(noQuality.Outputs["uncertaintyAvailable"].Require<bool>("uncertaintyAvailable"));
        Assert.Equal("unavailable", noQuality.Outputs["uncertaintySource"].Require<string>("uncertaintySource"));
        Assert.Equal(0, noQuality.Outputs["centerUncertaintyPx"].Require<double>("centerUncertaintyPx"), 9);
    }

    [Fact]
    public async Task ReferenceCircleQualityGates_AreSeparateAndNameTheOffendingRole()
    {
        var inputs = Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10));
        inputs["referenceQuality"] = VisionValue.String("""{"fitError":0.2,"sampleCount":10,"coverageDeg":90}""");
        inputs["measuredQuality"] = VisionValue.String("""{"fitError":0.02,"sampleCount":40,"coverageDeg":300}""");

        var byFit = await Run(inputs,
            """{"maxCenterDistance":10,"maxFitError":1,"maxReferenceFitError":0.05}""");
        Assert.False(byFit.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("quality-insufficient", byFit.Outputs["evaluationState"].Require<string>("evaluationState"));
        Assert.Equal("quality-insufficient:datumCircle", byFit.Outputs["reason"].Require<string>("reason"));
        Assert.False(byFit.Outputs["referenceQualityOk"].Require<bool>("referenceQualityOk"));
        Assert.Equal("quality-insufficient:datumCircle", byFit.Outputs["referenceQualityReason"].Require<string>("referenceQualityReason"));
        Assert.True(byFit.Outputs["measuredQualityOk"].Require<bool>("measuredQualityOk"));

        var bySamples = await Run(inputs,
            """{"maxCenterDistance":10,"minReferenceSampleCount":20}""");
        Assert.Equal("quality-insufficient:datumCircle", bySamples.Outputs["reason"].Require<string>("reason"));
        var byCoverage = await Run(inputs,
            """{"maxCenterDistance":10,"minReferenceCoverageDeg":180}""");
        Assert.Equal("quality-insufficient:datumCircle", byCoverage.Outputs["reason"].Require<string>("reason"));

        var requireReference = await Run(Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10)),
            """{"maxCenterDistance":10,"requireReferenceQuality":true}""");
        Assert.Equal("quality-unknown:datumCircle", requireReference.Outputs["reason"].Require<string>("reason"));
        Assert.False(requireReference.Outputs["referenceQualityOk"].Require<bool>("referenceQualityOk"));

        // 参考圆质量合格、被测圆缺失证据时，原因指向被测圆角色。
        var measuredMissingInputs = Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10));
        measuredMissingInputs["referenceQuality"] = VisionValue.String("""{"fitError":0.02,"sampleCount":40,"coverageDeg":300}""");
        var measuredMissing = await Run(measuredMissingInputs,
            """{"maxCenterDistance":10,"requireQualityKnown":true}""");
        Assert.True(measuredMissing.Outputs["referenceQualityOk"].Require<bool>("referenceQualityOk"));
        Assert.False(measuredMissing.Outputs["measuredQualityOk"].Require<bool>("measuredQualityOk"));
        Assert.Equal("quality-unknown:measuredCircle", measuredMissing.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task AxisCoaxiality_SupportsDatumAxisLineAndDirectionDecomposition()
    {
        var inputs = Explicit(new VisionCircle(0, 6, 10), new VisionCircle(3, 10, 10));
        inputs["datumAxis"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(10, 10), new VisionPoint2D(20, 10)));
        var result = await Run(inputs);
        Assert.Equal("datumAxis", result.Outputs["axisSource"].Require<string>("axisSource"));
        Assert.Equal(0, result.Outputs["axisDirectionDeg"].Require<double>("axisDirectionDeg"), 6);
        Assert.Equal(1, result.Outputs["axisDirectionUnitX"].Require<double>("axisDirectionUnitX"), 9);
        Assert.Equal(0, result.Outputs["axisDirectionUnitY"].Require<double>("axisDirectionUnitY"), 9);
        Assert.Equal(-4, result.Outputs["referenceAxisOffset"].Require<double>("referenceAxisOffset"), 9);
        Assert.Equal(0, result.Outputs["measuredAxisOffset"].Require<double>("measuredAxisOffset"), 9);
        Assert.Equal(4, result.Outputs["axisSignedOffset"].Require<double>("axisSignedOffset"), 9);
        Assert.Equal(4, result.Outputs["axisRadialOffset"].Require<double>("axisRadialOffset"), 9);
        Assert.Equal(3, result.Outputs["axisAlongOffset"].Require<double>("axisAlongOffset"), 9);
        Assert.Equal(8, result.Outputs["axisCoaxiality"].Require<double>("axisCoaxiality"), 9);

        var byDirection = await Run(Explicit(new VisionCircle(0, 0, 10), new VisionCircle(3, 4, 10)),
            """{"axisDirectionDeg":90}""");
        Assert.Equal("referenceCenterDirection", byDirection.Outputs["axisSource"].Require<string>("axisSource"));
        Assert.Equal(90, byDirection.Outputs["axisDirectionDeg"].Require<double>("axisDirectionDeg"), 6);
        Assert.Equal(3, byDirection.Outputs["axisRadialOffset"].Require<double>("axisRadialOffset"), 9);
        Assert.Equal(-3, byDirection.Outputs["axisSignedOffset"].Require<double>("axisSignedOffset"), 9);
        Assert.Equal(4, byDirection.Outputs["axisAlongOffset"].Require<double>("axisAlongOffset"), 9);
        Assert.Equal(6, byDirection.Outputs["axisCoaxiality"].Require<double>("axisCoaxiality"), 9);
    }
}
