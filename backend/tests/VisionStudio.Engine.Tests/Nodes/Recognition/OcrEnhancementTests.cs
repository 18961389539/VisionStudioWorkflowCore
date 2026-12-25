using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class OcrEnhancementTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IOcrRecognitionBackend? _previousBackend;
    private readonly bool _hadPreviousBackend;

    public OcrEnhancementTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"visionstudio-ocr-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllBytes(Path.Combine(_tempDir, "eng.traineddata"), [0x01, 0x02]);
        _hadPreviousBackend = AlgorithmPackageRegistry.Default.TryGetBackend(AlgorithmPackageIds.Ocr, out _previousBackend);
    }

    public void Dispose()
    {
        if (_hadPreviousBackend && _previousBackend is not null)
            AlgorithmPackageRegistry.Default.SetBackend(AlgorithmPackageIds.Ocr, _previousBackend);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // best-effort temp cleanup
        }
    }

    [Fact]
    public void Preprocess_LowContrast_EnhancesDynamicRangeWithClahe()
    {
        using var gray = new Mat(80, 200, MatType.CV_8UC1, Scalar.All(132));
        Cv2.PutText(gray, "AB12", new Point(15, 55), HersheyFonts.HersheySimplex, 1.4, Scalar.All(116), 3);

        Cv2.MeanStdDev(gray, out _, out var rawStdDev);
        using var enhanced = OcrNode.Preprocess(gray, 1.0, "lowcontrast", 3.0, "none", false);
        Cv2.MeanStdDev(enhanced, out _, out var enhancedStdDev);

        Assert.True(enhancedStdDev.Val0 > rawStdDev.Val0 * 1.5,
            $"Expected CLAHE to increase contrast stddev; raw={rawStdDev.Val0:F2}, enhanced={enhancedStdDev.Val0:F2}");
    }

    [Fact]
    public void Preprocess_DotMatrix_BridgesSeparatedDotsIntoContinuousStrokes()
    {
        using var gray = new Mat(60, 120, MatType.CV_8UC1, Scalar.All(255));
        // Draw a vertical column of separated 2px-radius dots (3px gap between dot edges)
        for (var y = 12; y <= 44; y += 6)
            Cv2.Circle(gray, new Point(40, y), 2, Scalar.All(0), -1);

        using var bridged = OcrNode.Preprocess(gray, 1.0, "dotmatrix", 2.5, "otsu", false);
        using var labels = new Mat();
        using var inverted = new Mat();
        Cv2.BitwiseNot(bridged, inverted);
        var componentCount = Cv2.ConnectedComponents(inverted, labels);

        // Background + 1 merged vertical stroke = 2 components (instead of 7 separate dots)
        Assert.True(componentCount <= 3, $"Expected dot-matrix bridging to merge dots; connected components={componentCount}");
    }

    [Fact]
    public void Preprocess_LaserMarked_SuppressesGlareAndPreservesEtchedStrokes()
    {
        using var gray = new Mat(80, 200, MatType.CV_8UC1);
        // Simulate strong uneven specular glare gradient across metal surface
        for (var y = 0; y < gray.Rows; y++)
        for (var x = 0; x < gray.Cols; x++)
        {
            var glare = (byte)Math.Clamp(90 + x * 0.8, 0, 255);
            gray.Set(y, x, glare);
        }
        Cv2.PutText(gray, "LASER", new Point(20, 55), HersheyFonts.HersheySimplex, 1.2, Scalar.All(25), 3);

        using var processed = OcrNode.Preprocess(gray, 1.0, "lasermarked", 2.5, "none", false);
        // Background at left vs right should be much more uniform after black-hat + CLAHE
        var leftBg = processed.At<byte>(5, 10);
        var rightBg = processed.At<byte>(5, 190);
        using var textRoi = new Mat(processed, new OpenCvSharp.Rect(15, 20, 150, 45));
        Cv2.MinMaxLoc(textRoi, out double minStrokeVal, out double _);

        Assert.True(Math.Abs(leftBg - rightBg) < 40, $"Expected glare gradient suppression; left={leftBg}, right={rightBg}");
        Assert.True(minStrokeVal < Math.Min(leftBg, rightBg) - 50, $"Expected dark etched stroke preserved; minStroke={minStrokeVal}, bg={leftBg}/{rightBg}");
    }

    [Fact]
    public void AnalyzeChars_ComputesCharQualityAndPositionDeviation()
    {
        var chars = new OcrTextParsing.OcrChar[]
        {
            new("A", 10, 20, 14, 24, 0.96),
            new("B", 28, 20, 14, 24, 0.94),
            new("C", 46, 28, 14, 24, 0.55), // shifted Y (+8) + low confidence
        };

        var report = OcrTextParsing.AnalyzeChars(chars, "ABC", new OcrTextParsing.OcrValidationOptions(
            UncertainCharThreshold: 0.75,
            MaxPositionDeviationPx: 4.0));

        Assert.Equal(3, report.Chars.Length);
        Assert.True(report.Chars[0].CharQualityScore > 0.9);
        Assert.True(report.Chars[2].CharQualityScore < 0.6);
        Assert.True(report.Chars[2].Uncertain);
        Assert.Contains("low-confidence", report.Chars[2].UncertainReasons);
        Assert.Contains("position-deviation", report.Chars[2].UncertainReasons);
        Assert.True(report.MaxPositionDeviationPx > 4.0);
        Assert.Single(report.UncertainChars);
    }

    [Fact]
    public void AnalyzeChars_DetectsMissingCharacters_ByExpectedPositionsAndGap()
    {
        // Template expects 4 positions; slot index 1 (x=28) is missing
        var chars = new OcrTextParsing.OcrChar[]
        {
            new("A", 10, 20, 12, 20, 0.95),
            new("C", 46, 20, 12, 20, 0.95),
            new("D", 64, 20, 12, 20, 0.95),
        };
        var expectedPositions = new OcrTextParsing.OcrExpectedPosition[]
        {
            new(10, 20),
            new(28, 20),
            new(46, 20),
            new(64, 20),
        };

        var slotReport = OcrTextParsing.AnalyzeChars(chars, "ACD", new OcrTextParsing.OcrValidationOptions(
            ExpectedPositions: expectedPositions,
            SlotTolerancePx: 8));
        Assert.Equal(1, slotReport.MissingCount);
        Assert.Equal([1], slotReport.MissingCharIndices);

        var gapReport = OcrTextParsing.AnalyzeChars(chars, "ACD", new OcrTextParsing.OcrValidationOptions(
            ExpectedLength: 4));
        Assert.Equal(1, gapReport.MissingCount);
        Assert.Equal([1], gapReport.MissingCharIndices);
    }

    [Fact]
    public void AnalyzeChars_ValidatesCharsetRegexAndPositionalPattern()
    {
        var chars = new OcrTextParsing.OcrChar[]
        {
            new("A", 10, 20, 12, 20, 0.95),
            new("B", 24, 20, 12, 20, 0.95),
            new("X", 38, 20, 12, 20, 0.95), // violates '9' in positionalPattern AA99
            new("1", 52, 20, 12, 20, 0.95),
        };

        var report = OcrTextParsing.AnalyzeChars(chars, "ABX1", new OcrTextParsing.OcrValidationOptions(
            AllowedCharset: "AB0123456789",
            RegexPattern: "^[A-Z]{2}[0-9]{2}$",
            PositionalPattern: "AA99"));

        Assert.False(report.ConstraintPassed);
        Assert.Contains(report.ConstraintViolations, v => v.StartsWith("charset-violation:index=2", StringComparison.Ordinal));
        Assert.Contains("regex-mismatch", report.ConstraintViolations);
        Assert.Contains(report.ConstraintViolations, v => v.StartsWith("positional-mismatch:index=2", StringComparison.Ordinal));
        Assert.True(report.Chars[2].Uncertain);
        Assert.Contains("constraint-violation", report.Chars[2].UncertainReasons);
    }

    [Fact]
    public async Task OcrNode_GatingEntersReviewAndNgAndPropagatesTemplateVersion()
    {
        var fakeBackend = new StubOcrBackend(new OcrRecognitionResult(
            RawText: "AB12",
            TsvText: BuildTsv(("AB12", 70)),
            BoxText: string.Empty,
            MeanConfidence: 0.70,
            EngineReused: true,
            LayoutChars:
            [
                new("A", 10, 20, 12, 20, 0.95),
                new("B", 24, 20, 12, 20, 0.92),
                new("1", 38, 20, 12, 20, 0.62), // below 0.75 -> uncertain
                new("2", 52, 20, 12, 20, 0.91),
            ],
            Warnings: []));
        AlgorithmPackageRegistry.Default.SetBackend<IOcrRecognitionBackend>(AlgorithmPackageIds.Ocr, fakeBackend);

        using var source = new Mat(60, 120, MatType.CV_8UC1, Scalar.All(255));
        using var vision = VisionImage.Own(source.Clone());
        var context = new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(vision) });
        var executor = new OcrNode();

        // 1) Low char confidence + confidence 0.70 < 0.75 -> Review
        var reviewResult = await executor.ExecuteAsync(context, MakeNode(new
        {
            dataPath = _tempDir,
            language = "eng",
            templateVersion = "tpl-v2.1",
            uncertainCharThreshold = 0.75,
            reviewConfidenceThreshold = 0.75,
            ngConfidenceThreshold = 0.50
        }), CancellationToken.None);

        Assert.Equal("Review", reviewResult.Outputs["decision"].Require<string>("decision"));
        Assert.True(reviewResult.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.True(reviewResult.Outputs["releaseBlocked"].Require<bool>("releaseBlocked"));
        Assert.Equal("tpl-v2.1", reviewResult.Outputs["templateVersion"].Require<string>("templateVersion"));
        Assert.Equal("tpl-v2.1", reviewResult.Summary["templateVersion"]);
        Assert.Equal(1, reviewResult.Outputs["uncertainCount"].Require<long>("uncertainCount"));
        Assert.True(reviewResult.Outputs["charQualityScore"].Require<double>("charQualityScore") > 0);

        var charsJson = JsonDocument.Parse(reviewResult.Outputs["chars"].Require<string>("chars")).RootElement;
        Assert.Equal(4, charsJson.GetArrayLength());
        Assert.False(charsJson[0].GetProperty("uncertain").GetBoolean());
        Assert.True(charsJson[2].GetProperty("uncertain").GetBoolean());
        Assert.True(charsJson[2].GetProperty("charQualityScore").GetDouble() > 0);

        // 2) Positional constraint violation -> NG
        var ngResult = await executor.ExecuteAsync(context, MakeNode(new
        {
            dataPath = _tempDir,
            language = "eng",
            templateVersion = "tpl-v2.1",
            positionalPattern = "AAAA", // '1' and '2' fail 'A'
        }), CancellationToken.None);

        Assert.Equal("NG", ngResult.Outputs["decision"].Require<string>("decision"));
        Assert.False(ngResult.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.True(ngResult.Outputs["releaseBlocked"].Require<bool>("releaseBlocked"));
        Assert.False(ngResult.Outputs["constraintPassed"].Require<bool>("constraintPassed"));

        // 3) High confidence + matching pattern -> OK
        fakeBackend.NextResult = new OcrRecognitionResult(
            RawText: "AB12",
            TsvText: BuildTsv(("AB12", 95)),
            BoxText: string.Empty,
            MeanConfidence: 0.95,
            EngineReused: true,
            LayoutChars:
            [
                new("A", 10, 20, 12, 20, 0.96),
                new("B", 24, 20, 12, 20, 0.95),
                new("1", 38, 20, 12, 20, 0.94),
                new("2", 52, 20, 12, 20, 0.95),
            ],
            Warnings: []);

        var okResult = await executor.ExecuteAsync(context, MakeNode(new
        {
            dataPath = _tempDir,
            language = "eng",
            templateVersion = "tpl-v2.1",
            positionalPattern = "AA99",
            expectedLength = 4,
            uncertainCharThreshold = 0.75,
            reviewConfidenceThreshold = 0.75
        }), CancellationToken.None);

        Assert.Equal("OK", okResult.Outputs["decision"].Require<string>("decision"));
        Assert.False(okResult.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.False(okResult.Outputs["releaseBlocked"].Require<bool>("releaseBlocked"));
        Assert.True(okResult.Outputs["constraintPassed"].Require<bool>("constraintPassed"));
        Assert.Equal(0, okResult.Outputs["missingCount"].Require<long>("missingCount"));
        Assert.Equal(0, okResult.Outputs["uncertainCount"].Require<long>("uncertainCount"));
        Assert.True(okResult.Outputs["patternMatched"].Require<bool>("patternMatched"));
        Assert.True(okResult.Outputs["expectedLengthMatched"].Require<bool>("expectedLengthMatched"));

        var resultDoc = JsonDocument.Parse(okResult.Outputs["result"].Require<string>("result")).RootElement;
        Assert.Equal("AB12", resultDoc.GetProperty("text").GetString());
        Assert.True(resultDoc.GetProperty("patternMatched").GetBoolean());
        Assert.True(resultDoc.GetProperty("expectedLengthMatched").GetBoolean());
        Assert.Equal("tpl-v2.1", resultDoc.GetProperty("templateVersion").GetString());
        var charResults = resultDoc.GetProperty("characterResults");
        Assert.Equal(4, charResults.GetArrayLength());
        Assert.Equal("A", charResults[0].GetProperty("char").GetString());
        Assert.Equal(4, charResults[0].GetProperty("box").GetArrayLength());
        Assert.False(charResults[0].GetProperty("reviewRequired").GetBoolean());
    }

    [Fact]
    public void Preprocess_RotationAutoAndFixed_StraightensSkewedText()
    {
        using var gray = new Mat(120, 260, MatType.CV_8UC1, Scalar.All(255));
        Cv2.PutText(gray, "ABCD1234", new Point(30, 65), HersheyFonts.HersheySimplex, 1.0, Scalar.All(0), 2);
        using var skewed = new Mat();
        // Rotate 15 degrees counter-clockwise to simulate skewed part
        using var rotMat = Cv2.GetRotationMatrix2D(new Point2f(130, 60), 15.0, 1.0);
        Cv2.WarpAffine(gray, skewed, rotMat, gray.Size(), InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.All(255));

        using var autoDeskewed = OcrNode.Preprocess(
            skewed, 1.0, "none", 2.5, "none", false,
            "auto", 0, "none", 0, 0, 20, 80, 0, 360, false, 2);
        using var fixedRotated = OcrNode.Preprocess(
            skewed, 1.0, "none", 2.5, "none", false,
            "fixed", -15.0, "none", 0, 0, 20, 80, 0, 360, false, 2);

        Assert.False(autoDeskewed.Empty());
        Assert.False(fixedRotated.Empty());
        // After deskewing, the bounding height of foreground pixels should be tighter than the 15-deg skewed text
        using var skewedBin = new Mat();
        using var deskewedBin = new Mat();
        Cv2.Threshold(skewed, skewedBin, 128, 255, ThresholdTypes.BinaryInv);
        Cv2.Threshold(autoDeskewed, deskewedBin, 128, 255, ThresholdTypes.BinaryInv);
        var skewedRect = Cv2.BoundingRect(skewedBin);
        var deskewedRect = Cv2.BoundingRect(deskewedBin);
        Assert.True(deskewedRect.Height < skewedRect.Height,
            $"Expected auto-deskew to reduce vertical bounding height; skewed={skewedRect.Height}, deskewed={deskewedRect.Height}");
    }

    [Fact]
    public void Preprocess_ArcPolarUnwarp_ProducesHorizontalTextStrip()
    {
        using var gray = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(255));
        // Draw concentric dark arc strokes between radius 50 and 70 around (100,100)
        Cv2.Ellipse(gray, new Point(100, 100), new Size(60, 60), 0, 20, 160, Scalar.All(0), 6);

        using var unwrapped = OcrNode.Preprocess(
            gray, 1.0, "none", 2.5, "none", false,
            "none", 0, "polar", 100, 100, 40, 80, 0, 180, false, 2);

        Assert.False(unwrapped.Empty());
        Assert.True(unwrapped.Width > unwrapped.Height,
            $"Expected polar unwrap to produce a wider-than-tall horizontal strip; size={unwrapped.Width}x{unwrapped.Height}");
        Cv2.MinMaxLoc(unwrapped, out double minVal, out double _);
        Assert.True(minVal < 64, $"Expected dark arc stroke preserved in unwrapped strip; minVal={minVal}");
    }

    [Fact]
    public void Preprocess_SeparateTouchingChars_SplitsHorizontalBridge()
    {
        using var gray = new Mat(50, 100, MatType.CV_8UC1, Scalar.All(255));
        // Two 12x24 blocks bridged by a 1px horizontal dark line
        Cv2.Rectangle(gray, new Rect(15, 12, 12, 24), Scalar.All(0), -1);
        Cv2.Rectangle(gray, new Rect(33, 12, 12, 24), Scalar.All(0), -1);
        Cv2.Line(gray, new Point(26, 24), new Point(34, 24), Scalar.All(0), 1);

        using var separated = OcrNode.Preprocess(
            gray, 1.0, "none", 2.5, "otsu", false,
            "none", 0, "none", 0, 0, 20, 80, 0, 360, true, 3);

        using var inv = new Mat();
        using var labels = new Mat();
        Cv2.BitwiseNot(separated, inv);
        var components = Cv2.ConnectedComponents(inv, labels);
        // Background + 2 separated characters = 3 components
        Assert.True(components >= 3, $"Expected touching bridge to split into >= 3 components (bg + 2 chars); got {components}");
    }

    [Fact]
    public void AnalyzeChars_DetectsTouchingDefectiveSpacingAndLengthMismatch()
    {
        // Touching char (width 26 vs median 12), defective char (height 8 vs median 20), and wide spacing gap
        var chars = new OcrTextParsing.OcrChar[]
        {
            new("A", 10, 20, 12, 20, 0.95),
            new("B", 24, 20, 26, 20, 0.92), // touching (width >= 1.65 * 12)
            new("C", 75, 20, 12, 20, 0.94), // spacing anomaly (step=44 vs median ~14)
            new("1", 90, 20, 12, 8,  0.90), // defective (height 8 < 0.55 * 20)
            new("2", 104, 20, 12, 20, 0.93),
        };

        var report = OcrTextParsing.AnalyzeChars(chars, "ABC12", new OcrTextParsing.OcrValidationOptions(
            ExpectedLength: 4,
            MaxSpacingDeviationPx: 8.0));

        Assert.False(report.ExpectedLengthMatched);
        Assert.False(report.ConstraintPassed);
        Assert.Contains(report.ConstraintViolations, v => v.StartsWith("length-mismatch:expected=4,actual=5", StringComparison.Ordinal));
        Assert.Contains("touching-character", report.Chars[1].UncertainReasons);
        Assert.Contains("spacing-anomaly", report.Chars[2].UncertainReasons);
        Assert.Contains("defective-character", report.Chars[3].UncertainReasons);
        Assert.True(report.MaxSpacingDeviationPx > 8.0);
    }

    [Fact]
    public void ComputeAccuracyStats_ReportsCharacterAndStringAccuracySeparately()
    {
        var stats = OcrTextParsing.ComputeAccuracyStats([
            ("AB1234", "AB1234"), // exact match (6/6 chars)
            ("CD5678", "CD5679"), // 1 char error (5/6 chars, 0 string match)
        ]);

        Assert.Equal(2, stats.TotalStrings);
        Assert.Equal(1, stats.ExactMatchedStrings);
        Assert.Equal(0.5, stats.StringAccuracy);
        Assert.Equal(12, stats.TotalCharacters);
        Assert.Equal(1, stats.EditDistance);
        Assert.Equal(Math.Round(11.0 / 12.0, 4), stats.CharacterAccuracy);
    }

    private static NodeDefinition MakeNode(object parameters)
    {
        var element = JsonSerializer.SerializeToElement(parameters);
        return new NodeDefinition(
            "ocr-test",
            "recognition.ocr",
            null,
            null,
            element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value));
    }

    private static string BuildTsv(params (string Text, double Conf)[] words)
    {
        var lines = new List<string>
        {
            "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext"
        };
        for (var i = 0; i < words.Length; i++)
            lines.Add($"5\t1\t1\t1\t1\t{i + 1}\t{10 + i * 50}\t20\t40\t20\t{words[i].Conf}\t{words[i].Text}");
        return string.Join('\n', lines);
    }

    private sealed class StubOcrBackend(OcrRecognitionResult initialResult) : IOcrRecognitionBackend
    {
        public OcrRecognitionResult NextResult { get; set; } = initialResult;
        public string GetVersionString() => "stub-5.0";
        public OcrRecognitionResult Recognize(OcrRecognitionRequest request, CancellationToken cancellationToken) => NextResult;
    }
}
