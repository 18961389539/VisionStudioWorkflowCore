using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using ZXing;
using ZXing.Common;

namespace VisionStudio.Engine.Tests;

public sealed class Batch3RecognitionNodeTests
{
    [Theory]
    [InlineData("QR_CODE", "VISION-QR-42", 0)]
    [InlineData("CODE_128", "VISION-128-42", 1)]
    [InlineData("DATA_MATRIX", "VISION-DM-42", 2)]
    public async Task BarcodeDecodesGeneratedRealSymbols(string formatName, string value, int mode)
    {
        var format = Enum.Parse<BarcodeFormat>(formatName);
        var matrix = new MultiFormatWriter().encode(value, format, 520, 180);
        using var source = new Mat(matrix.Height, matrix.Width, MatType.CV_8UC1);
        for (var y = 0; y < matrix.Height; y++)
        for (var x = 0; x < matrix.Width; x++) source.Set(y, x, matrix[x, y] ? (byte)0 : (byte)255);
        var vision = VisionImage.Own(source.Clone());
        try
        {
            var result = await Run(new BarcodeDecodeNode(), "recognition.barcode", new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(vision) }, $"{{\"mode\":\"{new[] { "qr", "1d", "2d" }[mode]}\"}}");
            Assert.Equal(value, result.Outputs["text"].Require<string>("text"));
            Assert.Equal(formatName, result.Outputs["format"].Require<string>("format"));
            Assert.True(source.At<byte>(0, 0) is 0 or 255); // upstream image remains usable
        }
        finally { vision.Dispose(); }
    }

    [Fact]
    public async Task BarcodeRejectsUnknownMode()
    {
        using var source = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(255));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new BarcodeDecodeNode(), "recognition.barcode", Inputs(source), "{\"mode\":\"fallback\"}"));
        Assert.Contains("Unsupported barcode mode", ex.Message);
    }

    [Fact]
    public async Task BarcodeMultipleStillExposesFirstTextAndFormat()
    {
        var left = new MultiFormatWriter().encode("VISION-A", BarcodeFormat.QR_CODE, 220, 220);
        var right = new MultiFormatWriter().encode("VISION-B", BarcodeFormat.QR_CODE, 220, 220);
        using var source = new Mat(260, 520, MatType.CV_8UC1, Scalar.All(255));
        for (var y = 0; y < 220; y++)
        for (var x = 0; x < 220; x++)
        {
            source.Set(y + 20, x + 20, left[x, y] ? (byte)0 : (byte)255);
            source.Set(y + 20, x + 280, right[x, y] ? (byte)0 : (byte)255);
        }
        var vision = VisionImage.Own(source.Clone());
        try
        {
            var result = await Run(new BarcodeDecodeNode(), "recognition.barcode", new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(vision) }, "{\"mode\":\"qr\",\"multiple\":true}");
            Assert.Equal(2, checked((int)result.Outputs["count"].Require<long>("count")));
            Assert.Contains(result.Outputs["text"].Require<string>("text"), new[] { "VISION-A", "VISION-B" });
            Assert.Equal("QR_CODE", result.Outputs["format"].Require<string>("format"));
        }
        finally { vision.Dispose(); }
    }

    [Theory]
    [InlineData("QR_CODE")]
    [InlineData("DATA_MATRIX")]
    public async Task BarcodeCountsIdenticalContentSymbolsSeparately(string formatName)
    {
        var format = Enum.Parse<BarcodeFormat>(formatName);
        var left = new MultiFormatWriter().encode("SAME-SN-001", format, 220, 220);
        var right = new MultiFormatWriter().encode("SAME-SN-001", format, 220, 220);
        using var source = new Mat(260, 520, MatType.CV_8UC1, Scalar.All(255));
        for (var y = 0; y < 220; y++)
        for (var x = 0; x < 220; x++)
        {
            source.Set(y + 20, x + 20, left[x, y] ? (byte)0 : (byte)255);
            source.Set(y + 20, x + 280, right[x, y] ? (byte)0 : (byte)255);
        }
        var vision = VisionImage.Own(source.Clone());
        try
        {
            var result = await Run(new BarcodeDecodeNode(), "recognition.barcode", new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(vision) },
                $"{{\"mode\":\"{(formatName == "QR_CODE" ? "qr" : "2d")}\",\"multiple\":true,\"preprocess\":\"none\",\"tryInverted\":false,\"engine\":\"zxingnet\"}}");
            Assert.Equal(2, checked((int)result.Outputs["count"].Require<long>("count")));
            Assert.Equal(Convert.ToInt32(result.Summary["rawCount"]) - 2, Convert.ToInt32(result.Summary["duplicatesMerged"]));
            Assert.Equal("SAME-SN-001", result.Outputs["text"].Require<string>("text"));
            // ZXing's DataMatrix multi-detector returns nothing for two symbols, so the count
            // above is only reachable through the tiled single-symbol recovery path.
            if (formatName == "DATA_MATRIX") Assert.True(Convert.ToInt32(result.Summary["tileAttempts"]) > 0);
        }
        finally { vision.Dispose(); }
    }

    [Fact]
    public async Task BarcodeMergesSameSymbolAcrossPreprocessingVariants()
    {
        var matrix = new MultiFormatWriter().encode("VARIANT-ONE", BarcodeFormat.QR_CODE, 220, 220);
        using var source = new Mat(260, 260, MatType.CV_8UC1, Scalar.All(255));
        for (var y = 0; y < 220; y++)
        for (var x = 0; x < 220; x++) source.Set(y + 20, x + 20, matrix[x, y] ? (byte)0 : (byte)255);
        var vision = VisionImage.Own(source.Clone());
        try
        {
            // Position matters, not just content: one physical symbol re-read by the original,
            // Otsu and adaptive passes must collapse back to a single count.
            var result = await Run(new BarcodeDecodeNode(), "recognition.barcode", new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(vision) },
                "{\"mode\":\"qr\",\"multiple\":true,\"preprocess\":\"auto\",\"tryInverted\":true,\"engine\":\"zxingnet\"}");
            Assert.Equal(1, checked((int)result.Outputs["count"].Require<long>("count")));
            Assert.True(Convert.ToInt32(result.Summary["duplicatesMerged"]) >= 1);
        }
        finally { vision.Dispose(); }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(513)]
    public async Task BarcodeRejectsInvalidDedupRadius(double radius)
    {
        using var source = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(255));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new BarcodeDecodeNode(), "recognition.barcode", Inputs(source),
            JsonSerializer.Serialize(new { mode = "qr", dedupRadiusPx = radius })));
        Assert.Contains("dedupRadiusPx", ex.Message);
    }

    [Fact]
    public async Task BarcodeRoiRestrictsSearchAndReturnsPreviewOverlays()
    {
        var left = new MultiFormatWriter().encode("IN-ROI", BarcodeFormat.QR_CODE, 220, 220);
        var right = new MultiFormatWriter().encode("OUTSIDE-ROI", BarcodeFormat.QR_CODE, 220, 220);
        using var source = new Mat(260, 520, MatType.CV_8UC1, Scalar.All(255));
        for (var y = 0; y < 220; y++)
        for (var x = 0; x < 220; x++)
        {
            source.Set(y + 20, x + 20, left[x, y] ? (byte)0 : (byte)255);
            source.Set(y + 20, x + 280, right[x, y] ? (byte)0 : (byte)255);
        }

        var result = await Run(new BarcodeDecodeNode(), "recognition.barcode", Inputs(source),
            """{"mode":"qr","preprocess":"none","tryInverted":false,"roi":{"type":"Rectangle","x":0,"y":0,"width":260,"height":260}}""");

        Assert.Equal(1, checked((int)result.Outputs["count"].Require<long>("count")));
        Assert.Equal("IN-ROI", result.Outputs["text"].Require<string>("text"));
        var overlays = result.Overlays ?? [];
        Assert.NotEmpty(overlays);
        Assert.All(overlays, point => Assert.InRange(point.X!.Value, 0, 260));
        Assert.Equal(true, result.Summary["roiApplied"]);
    }

    [Fact]
    public async Task BarcodeAutoModeRetriesInvertedSymbols()
    {
        var matrix = new MultiFormatWriter().encode("INVERTED-DM", BarcodeFormat.DATA_MATRIX, 260, 180);
        using var source = new Mat(matrix.Height, matrix.Width, MatType.CV_8UC1);
        for (var y = 0; y < matrix.Height; y++)
        for (var x = 0; x < matrix.Width; x++) source.Set(y, x, matrix[x, y] ? (byte)255 : (byte)0);

        var result = await Run(new BarcodeDecodeNode(), "recognition.barcode", Inputs(source),
            """{"mode":"2d","multiple":false,"preprocess":"auto","tryInverted":true,"engine":"zxingnet"}""");

        Assert.Equal("INVERTED-DM", result.Outputs["text"].Require<string>("text"));
        Assert.Equal(true, result.Summary["inverted"]);
        Assert.True(Convert.ToInt32(result.Summary["attempts"]) > 1);
    }

    [Theory]
    [InlineData("+eng")]
    [InlineData("eng+")]
    [InlineData("eng++chi_sim")]
    [InlineData("eng+bad lang")]
    public async Task OcrRejectsMalformedLanguageList(string language)
    {
        using var source = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(255));
        var dir = Path.Combine(Path.GetTempPath(), "visionstudio-no-tessdata");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new OcrNode(), "recognition.ocr", Inputs(source), JsonSerializer.Serialize(new { dataPath = dir, language })));
        Assert.Contains("language", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OcrRequiresConfiguredLanguageModel()
    {
        using var source = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(255));
        var dir = Path.Combine(Path.GetTempPath(), "visionstudio-missing-model", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new OcrNode(), "recognition.ocr", Inputs(source), JsonSerializer.Serialize(new { dataPath = dir, language = "eng" })));
            Assert.Contains("missing", ex.Message);
        }
        finally { Directory.Delete(dir); }
    }

    [Fact]
    public async Task OcrRunsRealTesseractWhenLocalTessdataIsConfigured()
    {
        var tessdata = Environment.GetEnvironmentVariable("VISIONSTUDIO_TESSDATA");
        if (string.IsNullOrWhiteSpace(tessdata)) return;
        using var source = new Mat(180, 900, MatType.CV_8UC1, Scalar.All(255));
        Cv2.PutText(source, "VISION 123", new Point(35, 125), HersheyFonts.HersheySimplex, 3.0, Scalar.All(0), 6, LineTypes.AntiAlias);
        var result = await Run(new OcrNode(), "recognition.ocr", Inputs(source), JsonSerializer.Serialize(new { dataPath = tessdata, language = "eng" }));
        var text = result.Outputs["text"].Require<string>("text");
        Assert.Contains("VISION", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OcrReportsPerCharacterConfidenceAndDoesNotLeakWhitelist()
    {
        var tessdata = Environment.GetEnvironmentVariable("VISIONSTUDIO_TESSDATA");
        if (string.IsNullOrWhiteSpace(tessdata)) return;
        using var source = new Mat(180, 900, MatType.CV_8UC1, Scalar.All(255));
        Cv2.PutText(source, "VISION 123", new Point(35, 125), HersheyFonts.HersheySimplex, 3.0, Scalar.All(0), 6, LineTypes.AntiAlias);

        // The same tessdata/language/mode reuses a pooled engine; the second request's whitelist
        // must win. A leaked whitelist would leave no letters in the second result.
        var digitsOnly = await Run(new OcrNode(), "recognition.ocr", Inputs(source),
            JsonSerializer.Serialize(new { dataPath = tessdata, language = "eng", whitelist = "0123456789", psm = "singleline" }));
        var letters = await Run(new OcrNode(), "recognition.ocr", Inputs(source),
            JsonSerializer.Serialize(new { dataPath = tessdata, language = "eng", whitelist = "VISION", psm = "singleline" }));

        Assert.DoesNotContain(digitsOnly.Outputs["text"].Require<string>("text"), char.IsLetter);
        var text = letters.Outputs["text"].Require<string>("text");
        Assert.True(text.Any(char.IsLetter), $"Expected letters under the second whitelist, got '{text}'.");

        var chars = JsonDocument.Parse(letters.Outputs["chars"].Require<string>("chars")).RootElement;
        Assert.True(chars.GetArrayLength() > 0);
        Assert.Contains(chars.EnumerateArray(), ch => ch.GetProperty("confidence").GetDouble() > 0);
        Assert.All(chars.EnumerateArray(), ch =>
        {
            Assert.InRange(ch.GetProperty("confidence").GetDouble(), 0, 1);
            Assert.All(new[] { "x", "y", "width", "height" }, key => Assert.True(double.IsFinite(ch.GetProperty(key).GetDouble())));
        });
    }

    [Fact]
    public async Task ClassificationUsesActualOnnxOutputAndPreservesInput()
    {
        using var source = new Mat(40, 60, MatType.CV_8UC3, new Scalar(20, 90, 220));
        var result = await RunOnnx(new OnnxClassificationNode(), "inference.classification", TinyModels.Classification,
            source, new { inputWidth = 8, inputHeight = 8, layout = "scores", applySoftmax = false, aggregation = "logits" });
        Assert.Equal(2, checked((int)result.Outputs["classIndex"].Require<long>("classIndex")));
        Assert.Equal(220, source.At<Vec3b>(0, 0).Item2);
    }

    [Fact]
    public async Task ClassificationReloadsWhenSamePathLengthAndTimestampHasDifferentContent()
    {
        // The two valid models differ only in pooling behavior. Their average/max channel values
        // select different classes, while equal protobuf lengths preserve every old cache-key input.
        var averageModel = BuildClassificationCacheModel(useAveragePool: true);
        var maxModel = BuildClassificationCacheModel(useAveragePool: false);
        Assert.Equal(averageModel.Length, maxModel.Length);
        Assert.NotEqual(averageModel, maxModel);
        Assert.EndsWith("42040A00100D", Convert.ToHexString(averageModel));

        var directory = Path.Combine(Path.GetTempPath(), "visionstudio-onnx-cache", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "model.onnx");
        try
        {
            await File.WriteAllBytesAsync(path, averageModel);
            var originalTimestamp = File.GetLastWriteTimeUtc(path);
            using var source = new Mat(2, 2, MatType.CV_8UC3);
            source.Set(0, 0, new Vec3b(0, 80, 0));
            source.Set(0, 1, new Vec3b(100, 80, 0));
            source.Set(1, 0, new Vec3b(0, 80, 0));
            source.Set(1, 1, new Vec3b(100, 80, 0));
            string Parameters() => JsonSerializer.Serialize(new
            {
                modelPath = path, inputWidth = 2, inputHeight = 2,
                layout = "scores", applySoftmax = false, aggregation = "logits"
            });

            var first = await Run(new OnnxClassificationNode(), "inference.classification", Inputs(source), Parameters());
            Assert.Equal(1L, first.Outputs["classIndex"].Require<long>("classIndex")); // average: [50,80,0]

            await File.WriteAllBytesAsync(path, maxModel);
            File.SetLastWriteTimeUtc(path, originalTimestamp);
            Assert.Equal(averageModel.Length, new FileInfo(path).Length);
            Assert.Equal(originalTimestamp, File.GetLastWriteTimeUtc(path));

            var replacement = await Run(new OnnxClassificationNode(), "inference.classification", Inputs(source), Parameters());
            Assert.Equal(0L, replacement.Outputs["classIndex"].Require<long>("classIndex")); // max: [100,80,0]
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ClassificationRejectsProbabilityAggregationWithoutSoftmax()
    {
        using var source = new Mat(40, 60, MatType.CV_8UC3, new Scalar(20, 90, 220));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunOnnx(new OnnxClassificationNode(), "inference.classification", TinyModels.Classification,
            source, new { inputWidth = 8, inputHeight = 8, layout = "scores", applySoftmax = false, aggregation = "probability" }));
        Assert.Contains("requires applySoftmax=true", ex.Message);
    }

    [Theory]
    [InlineData("five", 5)]
    [InlineData("ten", 10)]
    public async Task ClassificationBatchesMultiCropViewsInOneRun(string multiCrop, int viewCount)
    {
        using var source = new Mat(40, 60, MatType.CV_8UC3, new Scalar(20, 90, 220));
        var result = await RunOnnx(new OnnxClassificationNode(), "inference.classification", TinyModels.ClassificationDynamicBatch,
            source, new { inputWidth = 8, inputHeight = 8, layout = "scores", applySoftmax = false, aggregation = "logits", multiCrop });
        Assert.Equal(viewCount, Convert.ToInt32(result.Summary["batchSize"]));
        Assert.Equal(viewCount, Convert.ToInt32(result.Summary["viewCount"]));
        Assert.Equal(2, checked((int)result.Outputs["classIndex"].Require<long>("classIndex")));
        using var json = JsonDocument.Parse(result.Outputs["result"].Require<string>("result"));
        Assert.Equal(viewCount, json.RootElement.GetProperty("views").GetArrayLength());
        Assert.Equal(viewCount, json.RootElement.GetProperty("batchSize").GetInt32());
    }

    [Fact]
    public async Task ClassificationFallsBackToPerViewWhenModelBatchIsFixed()
    {
        using var source = new Mat(40, 60, MatType.CV_8UC3, new Scalar(20, 90, 220));
        var result = await RunOnnx(new OnnxClassificationNode(), "inference.classification", TinyModels.Classification,
            source, new { inputWidth = 8, inputHeight = 8, layout = "scores", applySoftmax = false, aggregation = "logits", multiCrop = "five" });
        Assert.Equal(1, Convert.ToInt32(result.Summary["batchSize"]));
        Assert.Equal(5, Convert.ToInt32(result.Summary["viewCount"]));
        Assert.Equal(2, checked((int)result.Outputs["classIndex"].Require<long>("classIndex")));
    }

    [Fact]
    public async Task DetectionUsesStrictContractAndMapsInputPixelsBackToSource()
    {
        using var source = new Mat(40, 60, MatType.CV_8UC3, Scalar.All(128));
        var result = await RunOnnx(new OnnxDetectionNode(), "inference.detection", TinyModels.Detection,
            source, new { inputWidth = 8, inputHeight = 8, confidenceThreshold = 0.4 });
        Assert.Equal(1, checked((int)result.Outputs["count"].Require<long>("count")));
        var detections = result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
        Assert.Equal(15, detections[0].X, 1);
        Assert.Equal(10, detections[0].Y, 1);
        Assert.Equal(30, detections[0].Width, 1);
        Assert.Equal(20, detections[0].Height, 1);
        Assert.InRange(detections[0].Confidence!.Value, .49, .51);
        Assert.Equal(2, detections[0].ClassId);
        // xyxy end-to-end rows are already suppressed: auto mode must not run a second NMS.
        Assert.False(result.Outputs["nmsApplied"].Require<bool>("nmsApplied"));
        Assert.False(result.Outputs["candidateBudgetExceeded"].Require<bool>("candidateBudgetExceeded"));

        var invalidMode = await Assert.ThrowsAsync<InvalidOperationException>(() => RunOnnx(new OnnxDetectionNode(), "inference.detection",
            TinyModels.Detection, source, new { inputWidth = 8, inputHeight = 8, nmsMode = "bogus" }));
        Assert.Contains("nmsMode", invalidMode.Message);
    }

    [Fact]
    public async Task SegmentationProducesResizedArgmaxMask()
    {
        using var source = new Mat(40, 60, MatType.CV_8UC3, new Scalar(20, 90, 220));
        var result = await RunOnnx(new OnnxSegmentationNode(), "inference.segmentation", TinyModels.Segmentation,
            source, new { inputWidth = 8, inputHeight = 8 });
        var mask = ((VisionImage)result.Outputs["mask"].Value!).Mat;
        Assert.Equal(new Size(60, 40), mask.Size());
        Assert.Equal((byte)2, mask.At<byte>(20, 30));
        // Batch D: colour overlay, per-class geometry and confidence reporting
        var overlay = ((VisionImage)result.Outputs["overlay"].Value!).Mat;
        Assert.Equal(new Size(60, 40), overlay.Size());
        Assert.Equal(3, overlay.Channels());
        Assert.Contains("centroidX", result.Outputs["classes"].Require<string>("classes"));
        Assert.True(result.Outputs.ContainsKey("meanConfidence"));
        Assert.True(result.Outputs.ContainsKey("lowConfidenceFraction"));
        // Multi-class logits now report per-pixel softmax probabilities, not raw logits.
        Assert.Equal("probability", result.Outputs["confidenceUnit"].Require<string>("confidenceUnit"));
        Assert.InRange(result.Outputs["meanConfidence"].Require<double>("meanConfidence"), 0, 1);
        using var segDiagnostics = JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(-1, segDiagnostics.RootElement.GetProperty("backgroundClass").GetInt32());
        Assert.Equal(0L, result.Outputs["maskClassOffset"].Require<long>("maskClassOffset"));
    }

    [Fact]
    public async Task AnomalyUsesScalarOnnxInference()
    {
        using var source = new Mat(40, 60, MatType.CV_8UC3, Scalar.All(128));
        var result = await RunOnnx(new OnnxAnomalyNode(), "inference.anomaly", TinyModels.Anomaly,
            source, new { inputWidth = 8, inputHeight = 8, threshold = 0.5 });
        Assert.True(result.Outputs["isAnomaly"].Require<bool>("isAnomaly"));
        Assert.InRange(result.Outputs["score"].Require<double>("score"), .49, .51);
    }

    [Fact]
    public async Task DetectionAndSegmentationRejectCropBecauseCoordinatesCannotBeInverted()
    {
        using var source = new Mat(24, 30, MatType.CV_8UC3, Scalar.All(100));
        var det = await Assert.ThrowsAsync<InvalidOperationException>(() => RunOnnx(new OnnxDetectionNode(), "inference.detection", TinyModels.Detection, source, new { inputWidth = 8, inputHeight = 8, crop = true }));
        Assert.Contains("crop=true", det.Message);
        var seg = await Assert.ThrowsAsync<InvalidOperationException>(() => RunOnnx(new OnnxSegmentationNode(), "inference.segmentation", TinyModels.Segmentation, source, new { inputWidth = 8, inputHeight = 8, crop = true }));
        Assert.Contains("crop=true", seg.Message);
    }

    [Fact]
    public void ObbClipPolygonKeepsVisibleAreaAndDropsFullyOutsideBoxes()
    {
        var partiallyOutside = new (double X, double Y)[] { (-10, 10), (50, 10), (50, 50), (-10, 50) };
        var clipped = OnnxOrientedDetectionNode.ClipPolygon(partiallyOutside, 100, 100);
        Assert.Equal(4, clipped.Length);
        Assert.All(clipped, point => Assert.InRange(point.X, 0, 99));
        Assert.Equal(2000d, Math.Abs(Area(clipped)), 3);

        var fullyOutside = new (double X, double Y)[] { (200, 200), (300, 200), (300, 300), (200, 300) };
        Assert.Empty(OnnxOrientedDetectionNode.ClipPolygon(fullyOutside, 100, 100));

        static double Area((double X, double Y)[] polygon)
        {
            var sum = 0d;
            for (var i = 0; i < polygon.Length; i++)
            {
                var a = polygon[i];
                var b = polygon[(i + 1) % polygon.Length];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return sum / 2;
        }
    }

    [Fact]
    public async Task MissingOnnxModelFailsExplicitly()
    {
        using var source = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(0));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new OnnxClassificationNode(), "inference.classification", Inputs(source), "{\"modelPath\":\"Z:\\\\not-a-model.onnx\"}"));
        Assert.Contains("does not exist", ex.Message);
    }

    private static Dictionary<string, VisionValue> Inputs(Mat source) => new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) };
    private static NodeDefinition Definition(string type, string json) => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static Task<NodeExecutorResult> Run(IVisionNodeExecutor executor, string type, Dictionary<string, VisionValue> inputs, string json)
        => ExecuteAndDisposeInputs(executor, new NodeExecutionContext(inputs), Definition(type, json));

    private static async Task<NodeExecutorResult> ExecuteAndDisposeInputs(IVisionNodeExecutor executor, NodeExecutionContext context, NodeDefinition node)
    {
        try { return await executor.ExecuteAsync(context, node, CancellationToken.None); }
        finally { foreach (var value in context.Inputs.Values) (value.Value as VisionImage)?.Dispose(); }
    }

    private static async Task<NodeExecutorResult> RunOnnx(IVisionNodeExecutor executor, string type, byte[] model, Mat source, object parameters)
    {
        var directory = Path.Combine(Path.GetTempPath(), "visionstudio-onnx-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "model.onnx");
        await File.WriteAllBytesAsync(path, model);
        try
        {
            var json = JsonSerializer.Serialize(new { modelPath = path, inputWidth = 8, inputHeight = 8, parameters });
            // Flatten the additional parameters into the node's top-level parameter object.
            var all = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
            var nested = all.Remove("parameters", out var p) ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(p.GetRawText())! : new();
            foreach (var pair in nested) all[pair.Key] = pair.Value;
            var context = new NodeExecutionContext(Inputs(source));
            try { return await executor.ExecuteAsync(context, new NodeDefinition("test", type, null, null, all), CancellationToken.None); }
            finally { foreach (var value in context.Inputs.Values) (value.Value as VisionImage)?.Dispose(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static byte[] BuildClassificationCacheModel(bool useAveragePool)
    {
        var input = ProtobufValueInfo("input", [1, 3, 2, 2]);
        var output = ProtobufValueInfo("scores", [1, 3]);
        var pool = ProtobufNode("pool", useAveragePool ? "GlobalAveragePool" : "GlobalMaxPool", "input", "pooled");
        var axis = Concat(ProtobufStringField(1, "axis"), ProtobufVarintField(3, 1), ProtobufVarintField(20, 2));
        var flatten = Concat(
            ProtobufStringField(1, "pooled"), ProtobufStringField(2, "scores"),
            ProtobufStringField(3, "flatten"), ProtobufStringField(4, "Flatten"),
            ProtobufBytesField(5, axis));
        var graph = Concat(
            ProtobufBytesField(1, pool), ProtobufBytesField(1, flatten), ProtobufStringField(2, "cache-test"),
            ProtobufBytesField(11, input), ProtobufBytesField(12, output));
        var model = Concat(
            ProtobufVarintField(1, 8), ProtobufStringField(2, "VisionStudio tests"),
            ProtobufBytesField(7, graph),
            ProtobufBytesField(8, Concat(ProtobufStringField(1, ""), ProtobufVarintField(2, 13))));
        // GlobalMaxPool is four bytes shorter; a valid doc_string equalizes the file lengths.
        return useAveragePool ? model : Concat(model, ProtobufStringField(6, "mx"));
    }

    private static byte[] ProtobufNode(string name, string opType, string input, string output)
        => Concat(ProtobufStringField(1, input), ProtobufStringField(2, output),
            ProtobufStringField(3, name), ProtobufStringField(4, opType));

    private static byte[] ProtobufValueInfo(string name, int[] shape)
    {
        var tensorType = Concat(ProtobufVarintField(1, 1), ProtobufBytesField(2,
            Concat(shape.Select(dimension => ProtobufBytesField(1, ProtobufVarintField(1, (ulong)dimension))).ToArray())));
        return Concat(ProtobufStringField(1, name), ProtobufBytesField(2, ProtobufBytesField(1, tensorType)));
    }

    private static byte[] ProtobufStringField(int field, string value) => ProtobufBytesField(field, Encoding.ASCII.GetBytes(value));
    private static byte[] ProtobufVarintField(int field, ulong value) => Concat(ProtobufVarint((ulong)(field << 3)), ProtobufVarint(value));
    private static byte[] ProtobufBytesField(int field, byte[] value)
        => Concat(ProtobufVarint((ulong)((field << 3) | 2)), ProtobufVarint((ulong)value.Length), value);
    private static byte[] ProtobufVarint(ulong value)
    {
        var buffer = new byte[10];
        var index = 0;
        while (value >= 0x80)
        {
            buffer[index++] = (byte)((value & 0x7f) | 0x80);
            value >>= 7;
        }
        buffer[index++] = (byte)value;
        return buffer[..index];
    }
    private static byte[] Concat(params byte[][] values) => values.SelectMany(value => value).ToArray();

    private static class TinyModels
    {
        // ONNX protobufs below are tiny real graphs produced from the public ONNX schema: global average pool/flatten,
        // identity segmentation logits, scalar reduce-mean, and a detector head whose confidence is image-dependent.
        public static readonly byte[] Classification = Convert.FromBase64String("CAcSElZpc2lvblN0dWRpbyB0ZXN0czqQAQoiCgVpbnB1dBIGcG9vbGVkIhFHbG9iYWxBdmVyYWdlUG9vbAomCgZwb29sZWQSBnNjb3JlcyIHRmxhdHRlbioLCgRheGlzGAGgAQISB2ZpeHR1cmVaHwoFaW5wdXQSFgoUCAESEAoCCAEKAggDCgIICAoCCAhiGAoGc2NvcmVzEg4KDAgBEggKAggBCgIIA0IECgAQCw==");
        // Same graph with a dynamic batch dimension (dim_param "N") for batched TTA.
        public static readonly byte[] ClassificationDynamicBatch = Convert.FromBase64String("CAcSElZpc2lvblN0dWRpbyB0ZXN0czqdAQoiCgVpbnB1dBIGcG9vbGVkIhFHbG9iYWxBdmVyYWdlUG9vbAomCgZwb29sZWQSBnNjb3JlcyIHRmxhdHRlbioLCgRheGlzGAGgAQISElZpc2lvblN0dWRpbyB0ZXN0c1ogCgVpbnB1dBIXChUIARIRCgMSAU4KAggDCgIICAoCCAhiGQoGc2NvcmVzEg8KDQgBEgkKAxIBTgoCCANCBAoAEAs=");
        public static readonly byte[] Segmentation = Convert.FromBase64String("CAcSElZpc2lvblN0dWRpbyB0ZXN0czpjChcKBWlucHV0EgRtYXNrIghJZGVudGl0eRIHZml4dHVyZVofCgVpbnB1dBIWChQIARIQCgIIAQoCCAMKAggICgIICGIeCgRtYXNrEhYKFAgBEhAKAggBCgIIAwoCCAgKAggIQgQKABAL");
        public static readonly byte[] Anomaly = Convert.FromBase64String("CAcSElZpc2lvblN0dWRpbyB0ZXN0czqqAQoiCgVpbnB1dBIGcG9vbGVkIhFHbG9iYWxBdmVyYWdlUG9vbAo5CgZwb29sZWQSBXNjb3JlIgpSZWR1Y2VNZWFuKgsKBGF4ZXNAAaABByoPCghrZWVwZGltcxgBoAECEgdmaXh0dXJlWh8KBWlucHV0EhYKFAgBEhAKAggBCgIIAwoCCAgKAggIYh8KBXNjb3JlEhYKFAgBEhAKAggBCgIIAQoCCAEKAggBQgQKABAL");
        public static readonly byte[] Detection = Convert.FromBase64String("CAcSElZpc2lvblN0dWRpbyB0ZXN0czrcAgoiCgVpbnB1dBIGcG9vbGVkIhFHbG9iYWxBdmVyYWdlUG9vbAo5CgZwb29sZWQSBXNjb3JlIgpSZWR1Y2VNZWFuKgsKBGF4ZXNAAaABByoPCghrZWVwZGltcxgBoAECChsKBXNjb3JlCgVzY2FsZRIGc2NhbGVkIgNNdWwKGgoGc2NhbGVkCgZvZmZzZXQSA3JvdyIDQWRkCicKA3JvdxIKZGV0ZWN0aW9ucyIHRmxhdHRlbioLCgRheGlzGAGgAQISB2ZpeHR1cmUqJwgBCAYQASIYAAAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAQgVzY2FsZSooCAEIBhABIhgAAIA+AACAPgAAQD8AAEA/AAAAAAAAAEBCBm9mZnNldFofCgVpbnB1dBIWChQIARIQCgIIAQoCCAMKAggICgIICGIcCgpkZXRlY3Rpb25zEg4KDAgBEggKAggBCgIIBkIECgAQCw==");
    }
}
