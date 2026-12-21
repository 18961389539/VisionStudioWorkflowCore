using System.Text.Json;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.fitEllipse 改进回归：轴/角度约定、残差与离群阈值、采样覆盖、退化椭圆、
/// 中心不确定度与透视/斜视畸变诊断。
/// </summary>
public sealed class EllipseFitImprovementTests
{
    [Fact]
    public async Task AxisOutputsAngleConventionAndCenterUncertaintyAreExplicit()
    {
        var result = await Run(Ellipse(200, 150, 60, 25, 30, 96), "{}");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.InRange(result.Outputs["majorAxis"].Require<double>("majorAxis"), 118, 122);
        Assert.InRange(result.Outputs["minorAxis"].Require<double>("minorAxis"), 48, 52);
        Assert.InRange(result.Outputs["semiMajor"].Require<double>("semiMajor"), 59, 61);
        Assert.InRange(result.Outputs["semiMinor"].Require<double>("semiMinor"), 24, 26);
        Assert.InRange(result.Outputs["centerX"].Require<double>("centerX"), 199.9, 200.1);
        Assert.InRange(result.Outputs["centerY"].Require<double>("centerY"), 149.9, 150.1);
        Assert.Contains("image-y-down", result.Outputs["angleConvention"].Require<string>("angleConvention"));
        Assert.Contains("[0,180)", result.Outputs["angleConvention"].Require<string>("angleConvention"));
        Assert.Contains("cw", result.Outputs["angleDirection"].Require<string>("angleDirection"));
        var unitX = result.Outputs["majorAxisUnitX"].Require<double>("majorAxisUnitX");
        var unitY = result.Outputs["majorAxisUnitY"].Require<double>("majorAxisUnitY");
        Assert.InRange(unitX, 0.85, 0.89);
        Assert.InRange(unitY, 0.48, 0.52);
        var start = result.Outputs["majorAxisStart"].Require<VisionPoint2D>("majorAxisStart");
        var end = result.Outputs["majorAxisEnd"].Require<VisionPoint2D>("majorAxisEnd");
        Assert.InRange(Math.Sqrt((end.X - start.X) * (end.X - start.X) + (end.Y - start.Y) * (end.Y - start.Y)), 118, 122);
        Assert.InRange((start.X + end.X) / 2, 199.9, 200.1);
        Assert.True(result.Outputs["axisRatioPassed"].Require<bool>("axisRatioPassed"));

        var centerUncertainty = result.Outputs["centerUncertaintyPx"].Require<double>("centerUncertaintyPx");
        var stdX = result.Outputs["centerStdDevX"].Require<double>("centerStdDevX");
        var stdY = result.Outputs["centerStdDevY"].Require<double>("centerStdDevY");
        Assert.True(centerUncertainty > 0);
        Assert.Equal(Math.Sqrt(stdX * stdX + stdY * stdY), centerUncertainty, 9);
    }

    [Fact]
    public async Task ResidualsAndOutlierThresholdAreExposed()
    {
        var points = Ellipse(200, 150, 60, 25, 20, 72).ToList();
        points.Add(new VisionPoint2D(550, 400));

        var fixedThreshold = await Run(points, """{"outlierThreshold":3}""");
        Assert.Equal(3d, fixedThreshold.Outputs["outlierThresholdUsed"].Require<double>("outlierThresholdUsed"), 9);
        Assert.Equal("parameter", fixedThreshold.Outputs["outlierThresholdSource"].Require<string>("outlierThresholdSource"));
        using var residuals = JsonDocument.Parse(fixedThreshold.Outputs["residualsJson"].Require<string>("residualsJson"));
        Assert.Equal(points.Count, residuals.RootElement.GetArrayLength());
        Assert.True(residuals.RootElement[72].GetDouble() > 3);
        Assert.True(fixedThreshold.Outputs["inlierResidualRms"].Require<double>("inlierResidualRms") <
                    fixedThreshold.Outputs["rmsError"].Require<double>("rmsError"));
        Assert.True(fixedThreshold.Outputs["inlierResidualMax"].Require<double>("inlierResidualMax") > 0);
        Assert.True(fixedThreshold.Outputs["meanResidual"].Require<double>("meanResidual") > 0);

        var autoThreshold = await Run(points, "{}");
        Assert.Equal("auto", autoThreshold.Outputs["outlierThresholdSource"].Require<string>("outlierThresholdSource"));
        Assert.True(autoThreshold.Outputs["outlierThresholdUsed"].Require<double>("outlierThresholdUsed") > 0);
    }

    [Fact]
    public async Task CoverageSufficiencyAndDegenerateEllipseAreReported()
    {
        var arc = Ellipse(200, 150, 60, 25, 20, 72, 0, 90);
        var coverage = await Run(arc, """{"minCoverageDeg":200}""");
        Assert.False(coverage.Outputs["found"].Require<bool>("found"));
        Assert.False(coverage.Outputs["coverageSufficient"].Require<bool>("coverageSufficient"));
        Assert.Equal("coverage-below-min", coverage.Outputs["coverageReason"].Require<string>("coverageReason"));

        var good = await Run(Ellipse(200, 150, 60, 25, 20, 96), "{}");
        Assert.True(good.Outputs["coverageSufficient"].Require<bool>("coverageSufficient"));
        Assert.Equal("ok", good.Outputs["coverageReason"].Require<string>("coverageReason"));

        var collinear = Enumerable.Range(0, 12)
            .Select(i => new VisionPoint2D(i, i * 0.5 + (i % 2) * 1e-7)).ToArray();
        var degenerate = await Run(collinear, "{}");
        Assert.False(degenerate.Outputs["found"].Require<bool>("found"));
        Assert.True(degenerate.Outputs["isDegenerate"].Require<bool>("isDegenerate"));
        Assert.Equal("near-collinear", degenerate.Outputs["degenerateReason"].Require<string>("degenerateReason"));

        var ratioGate = await Run(Ellipse(200, 150, 60, 25, 10, 72),
            """{"degenerateAxisRatio":1.5}""");
        Assert.False(ratioGate.Outputs["found"].Require<bool>("found"));
        Assert.Equal("degenerate-ellipse", ratioGate.Outputs["reason"].Require<string>("reason"));
        Assert.True(ratioGate.Outputs["isDegenerate"].Require<bool>("isDegenerate"));
        Assert.Equal("extreme-axis-ratio", ratioGate.Outputs["degenerateReason"].Require<string>("degenerateReason"));
        Assert.InRange(ratioGate.Outputs["width"].Require<double>("width"), 118, 122);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Ellipse(200, 150, 60, 25, 10, 72), """{"degenerateAxisRatio":0.5}"""));
        Assert.Contains("degenerateAxisRatio", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PerspectiveDiagnosticsReportTiltSeverityAndOptionalGate()
    {
        var tilted = await Run(Ellipse(200, 150, 60, 25, 15, 96), "{}");
        Assert.True(tilted.Outputs["found"].Require<bool>("found"));
        Assert.InRange(tilted.Outputs["minorMajorRatio"].Require<double>("minorMajorRatio"), 0.40, 0.43);
        Assert.InRange(tilted.Outputs["estimatedTiltDeg"].Require<double>("estimatedTiltDeg"), 63, 68);
        Assert.InRange(tilted.Outputs["perspectiveDistortionRatio"].Require<double>("perspectiveDistortionRatio"), 0.56, 0.60);
        Assert.Equal("strong", tilted.Outputs["perspectiveSeverity"].Require<string>("perspectiveSeverity"));
        Assert.True(tilted.Outputs["perspectiveDistortionSuspected"].Require<bool>("perspectiveDistortionSuspected"));
        Assert.True(tilted.Outputs["tiltAnglePassed"].Require<bool>("tiltAnglePassed"));

        using var diagnostics = JsonDocument.Parse(
            tilted.Outputs["perspectiveDiagnosticsJson"].Require<string>("perspectiveDiagnosticsJson"));
        Assert.Equal("orthographic-tilt-approximation", diagnostics.RootElement.GetProperty("model").GetString());
        Assert.True(diagnostics.RootElement.GetProperty("estimatedTiltDeg").GetDouble() > 60);
        Assert.False(string.IsNullOrWhiteSpace(diagnostics.RootElement.GetProperty("assumptions").GetString()));

        var gated = await Run(Ellipse(200, 150, 60, 25, 15, 96), """{"maxEstimatedTiltDeg":30}""");
        Assert.False(gated.Outputs["found"].Require<bool>("found"));
        Assert.Equal("tilt-angle-exceeded", gated.Outputs["reason"].Require<string>("reason"));
        Assert.False(gated.Outputs["tiltAnglePassed"].Require<bool>("tiltAnglePassed"));
        Assert.InRange(gated.Outputs["width"].Require<double>("width"), 118, 122);

        var nearCircle = await Run(Ellipse(200, 150, 50, 49.8, 77, 96), "{}");
        Assert.Equal("none", nearCircle.Outputs["perspectiveSeverity"].Require<string>("perspectiveSeverity"));
        Assert.False(nearCircle.Outputs["perspectiveDistortionSuspected"].Require<bool>("perspectiveDistortionSuspected"));
    }

    [Fact]
    public async Task AxisRatioGateExposesPassFlag()
    {
        var points = Ellipse(200, 150, 60, 25, 10, 72);
        var ok = await Run(points, "{}");
        Assert.True(ok.Outputs["axisRatioPassed"].Require<bool>("axisRatioPassed"));
        var failed = await Run(points, """{"maxAxisRatio":2}""");
        Assert.False(failed.Outputs["axisRatioPassed"].Require<bool>("axisRatioPassed"));
        Assert.Equal("axis-ratio-out-of-range", failed.Outputs["reason"].Require<string>("reason"));
    }

    private static async Task<NodeExecutorResult> Run(IReadOnlyList<VisionPoint2D> points, string json)
    {
        var contour = new VisionContour(1, points, -1, false, 4000, 0, 0, new(0, 0, 1, 1), new(0, 0, 1));
        var inputs = new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([contour]) };
        var node = new NodeDefinition("n1", "measure.fitEllipse", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await new FitEllipseNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static VisionPoint2D[] Ellipse(double cx, double cy, double major, double minor,
        double angleDeg, int count, double fromDeg = 0, double toDeg = 360, double noise = 0.05)
    {
        var radians = angleDeg * Math.PI / 180;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        return Enumerable.Range(0, count).Select(index =>
        {
            var t = (fromDeg + (toDeg - fromDeg) * (count <= 1 ? 0 : index / (double)(count - 1))) * Math.PI / 180;
            var x = major * Math.Cos(t) + noise * Math.Sin(index * 1.7);
            var y = minor * Math.Sin(t) + noise * Math.Cos(index * 2.3);
            return new VisionPoint2D(cx + x * cos - y * sin, cy + x * sin + y * cos);
        }).ToArray();
    }
}
