using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Replay fixtures for calibration.detectBoard: raw candidates may exist, but a partial,
/// obscured or decoy lattice must never be committed as a calibration view.
/// </summary>
public sealed class DetectBoardReplayTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string DatasetRoot = Path.Combine(AppContext.BaseDirectory, "samples", "test_images");
    private readonly List<IDisposable> _outputs = [];
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(string path, object parameters, string? accumulatedJson = null)
    {
        using var mat = Cv2.ImRead(Path.Combine(DatasetRoot, path.Replace('/', Path.DirectorySeparatorChar)), ImreadModes.Grayscale);
        Assert.False(mat.Empty(), $"Fixture missing: {path}");
        using var image = VisionImage.Own(mat.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        if (accumulatedJson is not null) inputs["calibrationDataJson"] = VisionValue.String(accumulatedJson);
        var node = new NodeDefinition("replay", "calibration.detectBoard", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters), Json));
        var result = await new CalibrationDetectBoardNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    public static TheoryData<string> ReplayFixtures => new()
    {
        "calibration/Unlabeled/board-replay-near-edge.png",
        "calibration/Unlabeled/board-replay-local-highlight.png",
        "calibration/Unlabeled/board-replay-equidistant-decoys.png"
    };

    [Theory]
    [MemberData(nameof(ReplayFixtures))]
    public async Task ReplayCandidatesAreNotCommittedAsViews(string path)
    {
        var result = await Run(path, new { pattern = "circles", columns = 7, rows = 5, spacingMm = 30 });
        Assert.False(result.Outputs["found"].Require<bool>("found"), path);
        Assert.False(result.Outputs.ContainsKey("viewJson"), path);
        var data = JsonSerializer.Deserialize<CameraCalibrationRequest>(result.Outputs["calibrationDataJson"].Require<string>("calibrationDataJson"))!;
        Assert.Empty(data.Views);
        // The operator still sees why: raw candidates were found and the analysis is on the output.
        Assert.True(Convert.ToInt64(result.Summary["candidateCount"]) > 0, path);
        var analysis = JsonSerializer.Deserialize<JsonElement>(result.Outputs["boardAnalysis"].Require<string>("boardAnalysis"));
        Assert.True(analysis.TryGetProperty("candidates", out var candidates));
        Assert.True(candidates.GetArrayLength() > 0);
        Assert.NotEmpty(result.Overlays ?? []);
    }

    [Fact]
    public async Task AcceptedViewExposesRowColumnNumbersAndStableOrigin()
    {
        using var image = VisionImage.Own(new Mat(300, 360, MatType.CV_8UC1, Scalar.All(255)));
        for (var row = 0; row < 5; row++)
            for (var col = 0; col < 7; col++)
                Cv2.Circle(image.Mat, new(70 + col * 30, 60 + row * 30), 8, Scalar.All(0), -1, LineTypes.AntiAlias);
        var parameters = new { pattern = "circles", columns = 7, rows = 5, spacingMm = 30 };
        var node = new NodeDefinition("origin", "calibration.detectBoard", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters), Json))!;
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        var first = await new CalibrationDetectBoardNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(first.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        Assert.True(first.Outputs["found"].Require<bool>("found"));
        Assert.True(first.Outputs["originConfirmed"].Require<bool>("originConfirmed"));
        var overlays = first.Overlays ?? [];
        Assert.Contains(overlays, o => o.Id == "board-origin-label" && o.Label == "O(r0c0)");
        Assert.Contains(overlays, o => o.Id == "board-label-r0c0" && o.Label == "r0c0");
        Assert.Contains(overlays, o => o.Id == "board-label-r4c6" && o.Label == "r4c6");
        var analysis = JsonSerializer.Deserialize<JsonElement>(first.Outputs["boardAnalysis"].Require<string>("boardAnalysis"));
        Assert.True(analysis.GetProperty("origin").TryGetProperty("x", out var originX));
        Assert.InRange(originX.GetDouble(), 65, 75);
        Assert.Contains(new[] { -1, 1 }, w => w == analysis.GetProperty("winding").GetInt32());

        // The same board presents the same corner as (0,0) -> same winding on another capture.
        var second = await new CalibrationDetectBoardNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(second.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        Assert.Equal(first.Outputs["boardAnalysis"].Require<string>("boardAnalysis"), second.Outputs["boardAnalysis"].Require<string>("boardAnalysis"));
    }

    [Fact]
    public async Task QualityIssuesAreListedSeparatelyWhenGatesFail()
    {
        using var image = VisionImage.Own(new Mat(300, 360, MatType.CV_8UC1, Scalar.All(255)));
        for (var row = 0; row < 5; row++)
            for (var col = 0; col < 7; col++)
                Cv2.Circle(image.Mat, new(70 + col * 30, 60 + row * 30), 8, Scalar.All(0), -1, LineTypes.AntiAlias);
        var parameters = new { pattern = "circles", columns = 7, rows = 5, spacingMm = 30, minCoverage = 0.9, rejectWeakViews = true };
        var node = new NodeDefinition("issues", "calibration.detectBoard", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters), Json))!;
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        var result = await new CalibrationDetectBoardNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        Assert.Equal("Fail", result.Outputs["quality"].Require<string>("quality"));
        using var issues = JsonDocument.Parse(result.Outputs["qualityIssues"].Require<string>("qualityIssues"));
        Assert.Contains(issues.RootElement.EnumerateArray(), item => item.GetProperty("code").GetString() == "coverageX");
    }

    [Fact]
    public async Task ReplayDoesNotCorruptPreviouslyAcceptedViews()
    {
        const string path = "calibration/Unlabeled/board-replay-local-highlight.png";
        var full = Path.Combine(DatasetRoot, path.Replace('/', Path.DirectorySeparatorChar));
        using var cleanMat = Cv2.ImRead(full, ImreadModes.Grayscale);
        // Paint the highlighted dots back in so the same-sized image is a valid first view.
        for (var row = 0; row < 5; row++)
            for (var col = 0; col < 7; col++)
                Cv2.Circle(cleanMat, new(70 + col * 30, 60 + row * 30), 8, Scalar.All(0), -1, LineTypes.AntiAlias);
        using var cleanImage = VisionImage.Own(cleanMat.Clone());
        var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(new { pattern = "circles", columns = 7, rows = 5, spacingMm = 30 }), Json)!;
        var node = new NodeDefinition("clean", "calibration.detectBoard", null, null, parameters);
        var first = await new CalibrationDetectBoardNode().ExecuteAsync(
            new(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(cleanImage) }), node, CancellationToken.None);
        _outputs.AddRange(first.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        Assert.True(first.Outputs["found"].Require<bool>("found"));
        var replay = await Run(path, new { pattern = "circles", columns = 7, rows = 5, spacingMm = 30 },
            first.Outputs["calibrationDataJson"].Require<string>("calibrationDataJson"));
        Assert.False(replay.Outputs["found"].Require<bool>("found"));
        var data = JsonSerializer.Deserialize<CameraCalibrationRequest>(replay.Outputs["calibrationDataJson"].Require<string>("calibrationDataJson"))!;
        Assert.Single(data.Views);
    }
}
