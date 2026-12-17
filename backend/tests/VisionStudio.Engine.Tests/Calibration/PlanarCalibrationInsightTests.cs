using System.Text.Json;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests.Calibration;

public sealed class PlanarCalibrationInsightTests
{
    [Fact]
    public async Task EmptyScaleCheck_KeepsWorstIndexAndDrawsCoverage()
    {
        var result = await new PlanarCalibrationNode().ExecuteAsync(Ctx(), Def(GridJson()), CancellationToken.None);
        var worst = Convert.ToInt32(result.Outputs["worstPairIndex"].Value);
        Assert.InRange(worst, 0, 8);
        Assert.Contains("outside-coverage-is-extrapolation", (string)result.Outputs["diagnostics"].Value!, StringComparison.Ordinal);
        Assert.Contains("frameSignature", (string)result.Outputs["diagnostics"].Value!, StringComparison.Ordinal);
        Assert.Contains("\"enabled\":false", (string)result.Outputs["diagnostics"].Value!, StringComparison.Ordinal);
        Assert.NotNull(result.Overlays);
        Assert.Contains(result.Overlays!, overlay => overlay.Id == "planar-coverage");
        Assert.Contains(result.Overlays!, overlay => overlay.Id == "planar-worst-index" && overlay.Label == $"#{worst}");
    }

    [Fact]
    public async Task HeldOutLength_ConfirmsScaleWithoutChangingFit()
    {
        var plain = await new PlanarCalibrationNode().ExecuteAsync(Ctx(), Def(GridJson()), CancellationToken.None);
        var checkedFit = await new PlanarCalibrationNode().ExecuteAsync(Ctx(), Def(GridJson(scaleCheck: HeldOut(22), gate: 0.001)), CancellationToken.None);
        Assert.Equal((double)plain.Outputs["rmse"].Value!, (double)checkedFit.Outputs["rmse"].Value!, 9);
        var diagnostics = (string)checkedFit.Outputs["diagnostics"].Value!;
        Assert.Contains("\"independent\":true", diagnostics, StringComparison.Ordinal);
        Assert.Contains("held-out", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("reuses-fit-point", diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HeldOutLength_RejectsScaleAndFitReuse()
    {
        var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() => new PlanarCalibrationNode().ExecuteAsync(
            Ctx(), Def(GridJson(scaleCheck: HeldOut(30), gate: 0.01)), CancellationToken.None).AsTask());
        Assert.Contains("relative scale error", wrong.Message, StringComparison.Ordinal);

        var reused = await Assert.ThrowsAsync<InvalidOperationException>(() => new PlanarCalibrationNode().ExecuteAsync(
            Ctx(), Def(GridJson(scaleCheck: FitReuse(), gate: 0.01)), CancellationToken.None).AsTask());
        Assert.Contains("does not reuse fit points", reused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FrameSignature_ReadsOriginAndAxes()
    {
        var pairs = GridPairs();
        var transform = CalibrationMath.SolveHomography(pairs, "ImagePixel", "Workpiece", "mm");
        var signature = CalibrationPlanarInsights.DescribeFrame(transform);
        Assert.True(signature.OriginFinite);
        Assert.Equal("mm", signature.TargetUnit);
        Assert.Equal("preserved", signature.Handedness);
        Assert.InRange(signature.OriginImageX, 99, 101);
        Assert.InRange(signature.OriginImageY, 99, 101);
        Assert.InRange(Math.Abs(signature.AxisXDeg), 0, 0.01);
        Assert.InRange(Math.Abs(signature.AxisYDeg - 90), 0, 0.01);
    }

    private static NodeDefinition Def(string json)
        => new("planar", "calibration.planar", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx() => new(new Dictionary<string, VisionValue>());

    private static List<CalibrationPair> GridPairs()
    {
        var pairs = new List<CalibrationPair>();
        foreach (var y in new[] { 0d, 14d, 28d })
        foreach (var x in new[] { 0d, 22d, 44d })
            pairs.Add(new CalibrationPair(100 + x * 10, 100 + y * 10, x, y));
        return pairs;
    }

    private static string GridJson(string? scaleCheck = null, double gate = 0)
    {
        var pairs = GridPairs().Select(pair => new { imageX = pair.ImageX, imageY = pair.ImageY, worldX = pair.WorldX, worldY = pair.WorldY });
        return JsonSerializer.Serialize(new
        {
            pairsJson = JsonSerializer.Serialize(pairs),
            scaleCheckJson = scaleCheck ?? "[]",
            maxRelativeScaleError = gate
        });
    }

    private static string HeldOut(double knownLength)
        => JsonSerializer.Serialize(new[] { new { index = 1, imageAx = 210d, imageAy = 170d, imageBx = 430d, imageBy = 170d, knownLength } });

    private static string FitReuse()
        => JsonSerializer.Serialize(new[] { new { index = 1, imageAx = 100d, imageAy = 100d, imageBx = 320d, imageBy = 100d, knownLength = 22d } });
}
