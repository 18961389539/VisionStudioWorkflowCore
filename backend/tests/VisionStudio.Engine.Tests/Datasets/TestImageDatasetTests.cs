using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Algorithms;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 以 samples/test_images/manifest.json 为准的测试图片回归校验：
/// 清单与磁盘一致、图片可读、条码可解码、标定板可检出、拼接图重叠一致、清晰度可区分。
/// 新增图片时必须同步更新 manifest.json。
/// </summary>
public sealed class TestImageDatasetTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string DatasetRoot = Path.Combine(AppContext.BaseDirectory, "samples", "test_images");
    private static readonly DatasetManifest Manifest = LoadManifest();

    public static TheoryData<string> BarcodeFixtures =>
        BuildTheoryData(file => file.Expected?.Barcodes is not null);

    public static TheoryData<string, int, int> CheckerboardFixtures
    {
        get
        {
            var data = new TheoryData<string, int, int>();
            foreach (var file in Manifest.Files.Where(file => file.Expected?.Checkerboard is not null))
            {
                var board = file.Expected!.Checkerboard!;
                data.Add(file.Path, board.Columns, board.Rows);
            }
            return data;
        }
    }

    [Fact]
    public void ManifestListsEveryFixtureExactlyOnce()
    {
        var onDisk = Directory.GetFiles(DatasetRoot, "*.png", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(DatasetRoot, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var listed = Manifest.Files.Select(file => file.Path)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(onDisk, listed);
        Assert.Equal(listed.Length, listed.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void EveryFixtureIsReadable()
    {
        foreach (var file in Manifest.Files)
        {
            using var image = LoadGray(file.Path);
            Assert.True(image.Width > 0 && image.Height > 0, $"{file.Path}: invalid size {image.Width}x{image.Height}.");
        }
    }

    [Theory]
    [MemberData(nameof(BarcodeFixtures))]
    public async Task BarcodeFixtureMatchesManifest(string relativePath)
    {
        var expected = Manifest.Files.Single(file => file.Path == relativePath).Expected!.Barcodes!;
        using var image = LoadGray(relativePath);
        using var vision = VisionImage.Own(image.Clone());
        var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"mode":"all","multiple":true,"preprocess":"auto","tryInverted":true}""")!;
        var context = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(vision)
        });

        var result = await new BarcodeDecodeNode().ExecuteAsync(
            context,
            new NodeDefinition("dataset", "recognition.barcode", null, null, parameters),
            CancellationToken.None);

        var count = checked((int)result.Outputs["count"].Require<long>("count"));
        Assert.True(count >= expected.MinCount,
            $"{relativePath}: expected at least {expected.MinCount} barcode(s), got {count}.");
        if (expected.MinCount == 0)
        {
            Assert.Equal(0, count);
            return;
        }

        using var document = JsonDocument.Parse(result.Outputs["results"].Require<string>("results"));
        var decoded = document.RootElement.EnumerateArray().ToArray();
        var formats = decoded.Select(item => item.GetProperty("Format").GetString())
            .Where(format => format is not null)
            .ToArray();
        Assert.NotEmpty(formats);
        Assert.All(formats, format => Assert.Contains(format, expected.Formats));
        if (expected.Texts is { Count: > 0 })
        {
            var decodedTexts = decoded.Select(item => item.GetProperty("Text").GetString())
                .Where(text => text is not null)
                .Distinct()
                .OrderBy(text => text, StringComparer.Ordinal);
            Assert.Equal(expected.Texts.OrderBy(text => text, StringComparer.Ordinal), decodedTexts);
        }
    }

    [Theory]
    [MemberData(nameof(CheckerboardFixtures))]
    public void CheckerboardFixtureIsDetectable(string relativePath, int columns, int rows)
    {
        using var image = LoadGray(relativePath);
        var found = Cv2.FindChessboardCorners(
            image,
            new Size(columns, rows),
            out var corners,
            ChessboardFlags.AdaptiveThresh | ChessboardFlags.NormalizeImage);

        Assert.True(found, $"{relativePath}: chessboard {columns}x{rows} was not detected.");
        Assert.Equal(columns * rows, corners.Length);
    }

    [Fact]
    public void StitchPairOverlapIsConsistent()
    {
        const string leftPath = "stitching/Unlabeled/stitch-left.png";
        const string rightPath = "stitching/Unlabeled/stitch-right.png";
        var expected = Manifest.Files.Single(file => file.Path == leftPath).Expected!;
        Assert.Equal(rightPath, expected.StitchPair);
        var overlap = expected.OverlapPx!.Value;

        using var left = LoadGray(leftPath);
        using var right = LoadGray(rightPath);
        Assert.Equal(left.Rows, right.Rows);
        Assert.InRange(overlap, 1, Math.Min(left.Cols, right.Cols));

        using var leftOverlap = new Mat(left, new Rect(left.Cols - overlap, 0, overlap, left.Rows));
        using var rightOverlap = new Mat(right, new Rect(0, 0, overlap, right.Rows));
        using var difference = new Mat();
        Cv2.Absdiff(leftOverlap, rightOverlap, difference);
        Assert.InRange(Cv2.Mean(difference).Val0, 0, 2);
    }

    [Fact]
    public void QualityPairSeparatesSharpFromBlurred()
    {
        using var sharp = LoadGray("quality/Unlabeled/quality-sharp.png");
        using var blurred = LoadGray("quality/Unlabeled/quality-blurred.png");
        var sharpVariance = CalibrationViewQuality.LaplacianVariance(sharp);
        var blurredVariance = CalibrationViewQuality.LaplacianVariance(blurred);

        Assert.True(sharpVariance > blurredVariance * 2,
            $"sharp={sharpVariance:F1} blurred={blurredVariance:F1}");
    }

    [Fact]
    public void ExposureFixturesCarryExpectedBrightness()
    {
        using var dark = LoadGray("quality/Unlabeled/quality-dark.png");
        using var saturated = LoadGray("quality/Unlabeled/quality-saturated.png");

        Assert.True(Cv2.Mean(dark).Val0 < 40, $"dark mean={Cv2.Mean(dark).Val0:F1}");
        using var clipped = new Mat();
        Cv2.Threshold(saturated, clipped, 250, 255, ThresholdTypes.Binary);
        var clippedRatio = Cv2.CountNonZero(clipped) / (double)(saturated.Width * saturated.Height);
        Assert.True(clippedRatio > 0.2, $"saturated clipped ratio={clippedRatio:P1}");
    }

    [Fact]
    public void DepthFixtureKeepsSixteenBitRange()
    {
        using var depth = Cv2.ImRead(FullPath("depth/Unlabeled/depth16-part.png"), ImreadModes.Unchanged);
        Assert.False(depth.Empty());
        Assert.Equal(MatType.CV_16UC1, depth.Type());
        Cv2.MinMaxLoc(depth, out double _, out double maximum);
        Assert.True(maximum > 255, $"16-bit fixture max={maximum}");
    }

    [Fact]
    public void DefectLabelsMatchFolders()
    {
        foreach (var file in Manifest.Files.Where(file => file.Expected?.Label is "OK" or "NG"))
        {
            var segment = file.Path.Split('/')[1];
            Assert.Equal(segment, file.Expected!.Label);
        }
    }

    private static TheoryData<string> BuildTheoryData(Func<DatasetFile, bool> predicate)
    {
        var data = new TheoryData<string>();
        foreach (var file in Manifest.Files.Where(predicate)) data.Add(file.Path);
        return data;
    }

    private static string FullPath(string relativePath)
        => Path.Combine(DatasetRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));

    private static Mat LoadGray(string relativePath)
    {
        var image = Cv2.ImRead(FullPath(relativePath), ImreadModes.Grayscale);
        Assert.False(image.Empty(), $"Fixture is missing or unreadable: {relativePath}");
        return image;
    }

    private static DatasetManifest LoadManifest()
    {
        var path = Path.Combine(DatasetRoot, "manifest.json");
        Assert.True(File.Exists(path), $"Dataset manifest not found: {path}");
        return JsonSerializer.Deserialize<DatasetManifest>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidOperationException($"Could not parse dataset manifest: {path}");
    }

    private sealed record DatasetManifest(int Version, string Description, IReadOnlyList<DatasetFile> Files);

    private sealed record DatasetFile(string Path, string Category, DatasetExpectation? Expected, string? Note);

    private sealed record DatasetExpectation(
        BarcodeExpectation? Barcodes,
        CheckerboardExpectation? Checkerboard,
        string? Label,
        string? Quality,
        string? StitchPair,
        int? OverlapPx,
        int? BitDepth);

    private sealed record BarcodeExpectation(IReadOnlyList<string> Formats, int MinCount, IReadOnlyList<string>? Texts);

    private sealed record CheckerboardExpectation(int Columns, int Rows);
}
