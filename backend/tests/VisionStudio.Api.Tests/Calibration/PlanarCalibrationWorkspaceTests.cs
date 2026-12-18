using System.Text.Json;
using VisionStudio.Api;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api.Tests.Calibration;

public sealed class PlanarCalibrationWorkspaceTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void UnusedScaleCheck_StaysOutOfTheStoredSnapshot()
    {
        var solved = new CalibrationWorkspaceService().Solve(Grid());
        var json = JsonSerializer.Serialize(solved, Json);
        Assert.DoesNotContain("scaleCheck", json, StringComparison.OrdinalIgnoreCase);
        var again = JsonSerializer.Serialize(JsonSerializer.Deserialize<CalibrationWorkspaceResult>(json, Json), Json);
        Assert.Equal(json, again);

        var requestJson = JsonSerializer.Serialize(Grid(), Json);
        Assert.DoesNotContain("scaleCheckPairs", requestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("maxRelativeScaleError", requestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void HeldOutLength_IsIndependentOfTheFit()
    {
        var solved = new CalibrationWorkspaceService().Solve(Grid() with
        {
            ScaleCheckPairs = [new CalibrationScaleCheckPair(7, 210, 170, 430, 170, 22)]
        });
        Assert.NotNull(solved.ScaleCheck);
        Assert.Equal(1, solved.ScaleCheck!.IndependentCount);
        Assert.Equal(0, solved.ScaleCheck.ReusedFitCount);
        Assert.Equal(7, solved.ScaleCheck.WorstIndex);
        Assert.InRange(Math.Abs(solved.ScaleCheck.MaxRelativeError!.Value), 0, 1e-6);
    }

    [Fact]
    public void ReusedFitPoints_DoNotSatisfyTheScaleGate()
    {
        var error = Assert.Throws<ApiValidationException>(() => new CalibrationWorkspaceService().Solve(Grid() with
        {
            ScaleCheckPairs = [new CalibrationScaleCheckPair(1, 100, 100, 320, 100, 22)],
            MaxRelativeScaleError = 0.01
        }));
        Assert.Contains("does not reuse fit points", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsRobotTargetInPixelsOrSameFramePhysicalCalibration()
    {
        var sameFrame = Assert.Throws<ApiValidationException>(() => new CalibrationWorkspaceService().Solve(
            Grid() with { SourceFrame = "Workpiece", TargetFrame = "Workpiece", TargetUnit = "mm" }));
        Assert.Contains("Workpiece", sameFrame.Message);

        var robotPx = Assert.Throws<ApiValidationException>(() => new CalibrationWorkspaceService().Solve(
            Grid() with { TargetFrame = "RobotBase", TargetUnit = "px" }));
        Assert.Contains("mechanical unit", robotPx.Message);
    }

    private static CalibrationWorkspaceRequest Grid()
    {
        var points = new List<CalibrationWorkspacePoint>();
        var index = 1;
        foreach (var y in new[] { 0d, 14d, 28d })
        foreach (var x in new[] { 0d, 22d, 44d })
            points.Add(new CalibrationWorkspacePoint(index++, 100 + x * 10, 100 + y * 10, x, y));
        return new CalibrationWorkspaceRequest("ImagePixel", "Workpiece", "mm", points);
    }
}
