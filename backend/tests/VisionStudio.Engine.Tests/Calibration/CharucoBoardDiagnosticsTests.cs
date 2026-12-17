using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCvSharp;
using OpenCvSharp.Aruco;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// ChArUco 标定板诊断增强回归：叠加标注、弱视图失败项、打印板/字典指纹与多视图一致性。
/// </summary>
public sealed class CharucoBoardDiagnosticsTests
{
    private const string BoardParameters = """{"squaresX":5,"squaresY":7,"squareLengthMm":60,"markerLengthMm":30,"dictionary":"Dict4X4_50","minCorners":6}""";

    [Fact]
    public async Task Charuco_CleanBoard_ReportsCompleteCoverageAndBoardSpec()
    {
        using var image = CharucoImage();
        var result = await Run(new CharucoBoardNode(), Image(image), BoardParameters);
        using var overlay = result.Outputs["overlay"].Require<VisionImage>("overlay");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(24L, result.Outputs["count"].Require<long>("count"));
        Assert.Equal(0L, result.Outputs["uncoveredCellCount"].Require<long>("uncoveredCellCount"));
        Assert.Equal(0L, result.Outputs["skippedMarkerCount"].Require<long>("skippedMarkerCount"));
        Assert.Equal("[]", result.Outputs["skippedMarkerIds"].Require<string>("skippedMarkerIds"));
        Assert.Equal("[]", result.Outputs["missingCornerIds"].Require<string>("missingCornerIds"));

        using var failed = JsonDocument.Parse(result.Outputs["failedChecks"].Require<string>("failedChecks"));
        Assert.Empty(failed.RootElement.EnumerateArray());

        var dictionaryFingerprint = result.Outputs["dictionaryFingerprint"].Require<string>("dictionaryFingerprint");
        var boardFingerprint = result.Outputs["boardFingerprint"].Require<string>("boardFingerprint");
        Assert.Matches("^[0-9a-f]{64}$", dictionaryFingerprint);
        Assert.Matches("^[0-9a-f]{64}$", boardFingerprint);
        using var spec = JsonDocument.Parse(result.Outputs["boardSpec"].Require<string>("boardSpec"));
        Assert.Equal("charuco", spec.RootElement.GetProperty("kind").GetString());
        Assert.Equal(5, spec.RootElement.GetProperty("squaresX").GetInt32());
        Assert.Equal(7, spec.RootElement.GetProperty("squaresY").GetInt32());
        Assert.Equal(300d, spec.RootElement.GetProperty("boardWidthMm").GetDouble());
        Assert.Equal(420d, spec.RootElement.GetProperty("boardHeightMm").GetDouble());
        Assert.Equal(17, spec.RootElement.GetProperty("expectedMarkerCount").GetInt32());
        Assert.Equal(24, spec.RootElement.GetProperty("expectedCornerCount").GetInt32());
        Assert.Equal(dictionaryFingerprint, spec.RootElement.GetProperty("dictionaryFingerprint").GetString());
        Assert.Equal(boardFingerprint, spec.RootElement.GetProperty("boardFingerprint").GetString());

        // 叠加图应保留原尺寸，并画出黄色角点/编号与绿色标记轮廓。
        Assert.Equal(image.Width, overlay.Width);
        Assert.Equal(image.Height, overlay.Height);
        Assert.Equal(3, overlay.Mat.Channels());
        using var yellow = new Mat();
        Cv2.InRange(overlay.Mat, new Scalar(0, 200, 200), new Scalar(60, 255, 255), yellow);
        Assert.True(Cv2.CountNonZero(yellow) > 20, "corner markers should be annotated in yellow");
        using var green = new Mat();
        Cv2.InRange(overlay.Mat, new Scalar(0, 200, 0), new Scalar(80, 255, 80), green);
        Assert.True(Cv2.CountNonZero(green) > 20, "matched markers should be outlined in green");
    }

    [Fact]
    public async Task Charuco_WrongLayout_ReportsSkippedMarkersAndDrawsThem()
    {
        using var image = CharucoImage();
        // 5x7 的打印板按 7x5（转置板型）解释：ArUco 原始检出 17 个标记，但板型对不上被跳过。
        var result = await Run(new CharucoBoardNode(), Image(image),
            """{"squaresX":7,"squaresY":5,"squareLengthMm":60,"markerLengthMm":30,"dictionary":"Dict4X4_50","minCorners":6}""");
        using var overlay = result.Outputs["overlay"].Require<VisionImage>("overlay");

        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["skippedMarkerCount"].Require<long>("skippedMarkerCount") > 0);
        using var skipped = JsonDocument.Parse(result.Outputs["skippedMarkerIds"].Require<string>("skippedMarkerIds"));
        Assert.NotEmpty(skipped.RootElement.EnumerateArray());
        var failed = ParseChecks(result.Outputs["failedChecks"].Require<string>("failedChecks"));
        Assert.Contains(failed, item => item.GetProperty("reason").GetString() == "insufficient-charuco-corners");

        using var red = new Mat();
        Cv2.InRange(overlay.Mat, new Scalar(0, 0, 190), new Scalar(70, 80, 255), red);
        Assert.True(Cv2.CountNonZero(red) > 20, "skipped markers should be outlined in red");
    }

    [Fact]
    public async Task Charuco_WeakView_ListsEveryFailedCheckAndPersistsItOnTheView()
    {
        using var image = CharucoImage();
        var result = await Run(new CharucoBoardNode(), Image(image),
            """{"squaresX":5,"squaresY":7,"squareLengthMm":60,"markerLengthMm":30,"dictionary":"Dict4X4_50","minCorners":6,"minCoverage":0.99,"minBlurVariance":1000000000,"rejectWeakViews":false}""");
        using var overlay = result.Outputs["overlay"].Require<VisionImage>("overlay");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        var failed = ParseChecks(result.Outputs["failedChecks"].Require<string>("failedChecks"));
        var blur = Assert.Single(failed, item => item.GetProperty("reason").GetString() == "too-blurry");
        Assert.Equal("blur", blur.GetProperty("id").GetString());
        Assert.Equal("fail", blur.GetProperty("severity").GetString());
        Assert.Equal(1000000000d, blur.GetProperty("threshold").GetDouble());
        Assert.True(blur.GetProperty("actual").GetDouble() > 0);
        var coverage = Assert.Single(failed, item => item.GetProperty("reason").GetString() == "low-coverage");
        Assert.Equal("coverage", coverage.GetProperty("id").GetString());
        Assert.Equal(0.99d, coverage.GetProperty("threshold").GetDouble());
        Assert.InRange(coverage.GetProperty("actual").GetDouble(), 0, 0.99);
        Assert.False(string.IsNullOrWhiteSpace(blur.GetProperty("message").GetString()));

        using var data = JsonDocument.Parse(result.Outputs["calibrationDataJson"].Require<string>("calibrationDataJson"));
        var view = data.RootElement.GetProperty("Views")[0];
        var quality = view.GetProperty("Quality");
        Assert.Equal("Fail", quality.GetProperty("Verdict").GetString());
        var viewReasons = quality.GetProperty("FailedChecks").EnumerateArray()
            .Select(item => item.GetProperty("Reason").GetString()).ToArray();
        Assert.Contains("too-blurry", viewReasons);
        Assert.Contains("low-coverage", viewReasons);

        using var diagnostics = JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(diagnostics.RootElement.GetProperty("weakView").GetBoolean());
        Assert.Equal(failed.Count, diagnostics.RootElement.GetProperty("failedChecks").GetArrayLength());

        var rejected = await Run(new CharucoBoardNode(), Image(image),
            """{"squaresX":5,"squaresY":7,"squareLengthMm":60,"markerLengthMm":30,"dictionary":"Dict4X4_50","minCorners":6,"minCoverage":0.99,"minBlurVariance":1000000000,"rejectWeakViews":true}""");
        using var rejectedOverlay = rejected.Outputs["overlay"].Require<VisionImage>("overlay");
        Assert.False(rejected.Outputs["found"].Require<bool>("found"));
        Assert.NotEmpty(ParseChecks(rejected.Outputs["failedChecks"].Require<string>("failedChecks")));
        using var rejectedData = JsonDocument.Parse(rejected.Outputs["calibrationDataJson"].Require<string>("calibrationDataJson"));
        Assert.Equal(0, rejectedData.RootElement.GetProperty("Views").GetArrayLength());
    }

    [Fact]
    public async Task Charuco_PartialBoard_ReportsUncoveredCellsMissingCornersAndIncompleteGrid()
    {
        using var image = CharucoImage();
        // 遮住板面右下角一部分：仍有足够角点检出，但板面覆盖不全。
        Cv2.Rectangle(image, new Rect(360, 400, 260, 360), Scalar.All(30), -1);
        var result = await Run(new CharucoBoardNode(), Image(image), BoardParameters);
        using var overlay = result.Outputs["overlay"].Require<VisionImage>("overlay");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        var count = result.Outputs["count"].Require<long>("count");
        Assert.InRange(count, 6L, 23L);
        Assert.True(result.Outputs["uncoveredCellCount"].Require<long>("uncoveredCellCount") > 0);
        using var missing = JsonDocument.Parse(result.Outputs["missingCornerIds"].Require<string>("missingCornerIds"));
        Assert.Equal(24 - (int)count, missing.RootElement.GetArrayLength());
        var failed = ParseChecks(result.Outputs["failedChecks"].Require<string>("failedChecks"));
        var incomplete = Assert.Single(failed, item => item.GetProperty("reason").GetString() == "incomplete-grid");
        Assert.Equal("completeness", incomplete.GetProperty("id").GetString());
        Assert.Equal(24d, incomplete.GetProperty("threshold").GetDouble());
        Assert.Equal((double)count, incomplete.GetProperty("actual").GetDouble());

        using var redFill = new Mat();
        Cv2.InRange(overlay.Mat, new Scalar(0, 0, 150), new Scalar(100, 100, 255), redFill);
        Assert.True(Cv2.CountNonZero(redFill) > 100, "uncovered board cells should be tinted red");
    }

    [Fact]
    public async Task Charuco_BoardFingerprint_AccumulatesConsistentViewsAndRejectsTampering()
    {
        using var image = CharucoImage();
        var first = await Run(new CharucoBoardNode(), Image(image), BoardParameters);
        using var firstOverlay = first.Outputs["overlay"].Require<VisionImage>("overlay");
        var firstJson = first.Outputs["calibrationDataJson"].Require<string>("calibrationDataJson");
        var boardFingerprint = first.Outputs["boardFingerprint"].Require<string>("boardFingerprint");
        var dictionaryFingerprint = first.Outputs["dictionaryFingerprint"].Require<string>("dictionaryFingerprint");

        // 相同输入重复执行指纹稳定；换字典或换标记边长指纹必须变化。
        var repeated = await Run(new CharucoBoardNode(), Image(image), BoardParameters);
        using (var repeatedOverlay = repeated.Outputs["overlay"].Require<VisionImage>("overlay")) { }
        Assert.Equal(boardFingerprint, repeated.Outputs["boardFingerprint"].Require<string>("boardFingerprint"));
        Assert.Equal(dictionaryFingerprint, repeated.Outputs["dictionaryFingerprint"].Require<string>("dictionaryFingerprint"));
        using (var dict4 = Cv2.Aruco.GetPredefinedDictionary(PredefinedDictionaryType.Dict4X4_50))
        using (var dict6 = Cv2.Aruco.GetPredefinedDictionary(PredefinedDictionaryType.Dict6X6_250))
        {
            Assert.Equal(dictionaryFingerprint, CharucoBoardAlgorithms.DictionaryFingerprint(dict4));
            Assert.NotEqual(dictionaryFingerprint, CharucoBoardAlgorithms.DictionaryFingerprint(dict6));
        }
        var otherMarkerLength = await Run(new CharucoBoardNode(), Image(image),
            """{"squaresX":5,"squaresY":7,"squareLengthMm":60,"markerLengthMm":25,"dictionary":"Dict4X4_50","minCorners":6}""");
        using (var otherOverlay = otherMarkerLength.Outputs["overlay"].Require<VisionImage>("overlay")) { }
        Assert.NotEqual(boardFingerprint, otherMarkerLength.Outputs["boardFingerprint"].Require<string>("boardFingerprint"));

        // 一致视图可累计，每个视图都记录板规格与指纹。
        var second = await RunWithPrevious(image, BoardParameters, firstJson);
        using var secondOverlay = second.Outputs["overlay"].Require<VisionImage>("overlay");
        Assert.True(second.Outputs["found"].Require<bool>("found"));
        using (var data = JsonDocument.Parse(second.Outputs["calibrationDataJson"].Require<string>("calibrationDataJson")))
        {
            Assert.Equal(2, data.RootElement.GetProperty("Views").GetArrayLength());
            foreach (var view in data.RootElement.GetProperty("Views").EnumerateArray())
            {
                var board = view.GetProperty("Board");
                Assert.Equal(boardFingerprint, board.GetProperty("BoardFingerprint").GetString());
                Assert.Equal(dictionaryFingerprint, board.GetProperty("DictionaryFingerprint").GetString());
            }
        }
        using (var diag = JsonDocument.Parse(second.Outputs["diagnostics"].Require<string>("diagnostics")))
            Assert.Equal(0, diag.RootElement.GetProperty("legacyFingerprintViews").GetInt32());

        // 篡改累计视图的字典指纹：追加前必须拒绝。
        var tampered = JsonNode.Parse(firstJson)!.AsObject();
        tampered["Views"]![0]!["Board"]!["DictionaryFingerprint"] = new string('0', 64);
        var tamperError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunWithPrevious(image, BoardParameters, tampered.ToJsonString()));
        Assert.Contains("dictionaryFingerprint", tamperError.Message);

        // 篡改版型指纹：同样拒绝。
        var tamperedBoard = JsonNode.Parse(firstJson)!.AsObject();
        tamperedBoard["Views"]![0]!["Board"]!["BoardFingerprint"] = new string('f', 64);
        var boardError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunWithPrevious(image, BoardParameters, tamperedBoard.ToJsonString()));
        Assert.Contains("boardFingerprint", boardError.Message);

        // 旧版本落库视图没有指纹字段：允许继续累计，但要在诊断里报出未核验数量。
        var legacy = JsonNode.Parse(firstJson)!.AsObject();
        var legacyBoard = legacy["Views"]![0]!["Board"]!.AsObject();
        legacyBoard.Remove("BoardFingerprint");
        legacyBoard.Remove("DictionaryFingerprint");
        var upgraded = await RunWithPrevious(image, BoardParameters, legacy.ToJsonString());
        using var upgradedOverlay = upgraded.Outputs["overlay"].Require<VisionImage>("overlay");
        Assert.True(upgraded.Outputs["found"].Require<bool>("found"));
        using (var data = JsonDocument.Parse(upgraded.Outputs["calibrationDataJson"].Require<string>("calibrationDataJson")))
            Assert.Equal(2, data.RootElement.GetProperty("Views").GetArrayLength());
        using (var diag = JsonDocument.Parse(upgraded.Outputs["diagnostics"].Require<string>("diagnostics")))
            Assert.Equal(1, diag.RootElement.GetProperty("legacyFingerprintViews").GetInt32());
    }

    private static List<JsonElement> ParseChecks(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToList();
    }

    private static async Task<NodeExecutorResult> Run(CharucoBoardNode executor, VisionValue image, string json)
        => await Run(executor, new Dictionary<string, VisionValue> { ["image"] = image }, json);

    private static async Task<NodeExecutorResult> Run(CharucoBoardNode executor, Dictionary<string, VisionValue> inputs, string json)
    {
        var node = new NodeDefinition("n1", "calibration.charuco", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static async Task<NodeExecutorResult> RunWithPrevious(Mat image, string json, string previousJson)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = Image(image),
            ["calibrationDataJson"] = VisionValue.String(previousJson)
        };
        try
        {
            return await Run(new CharucoBoardNode(), inputs, json);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as IDisposable)?.Dispose();
        }
    }

    private static VisionValue Image(Mat mat)
        => VisionValue.Image(VisionImage.Own(mat.Clone()));

    private static Mat CharucoImage()
    {
        using var dictionary = Cv2.Aruco.GetPredefinedDictionary(PredefinedDictionaryType.Dict4X4_50);
        using var board = new CharucoBoard(5, 7, 60f, 30f, dictionary, null);
        var image = new Mat();
        board.GenerateImage(new Size(640, 800), image, 20, 1);
        return image;
    }
}
