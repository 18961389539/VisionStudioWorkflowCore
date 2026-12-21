using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class ModelQualityImprovementTests
{
    private static async Task<NodeExecutorResult> Run(
        Mat mat, string json = "{}", Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var registry = new VisionNodeRegistry();
        var executor = new TemplateQualityNode();
        registry.Register(BuiltInNodeCatalog.Require(executor.Type), executor, "builtin");
        using var image = VisionImage.Own(mat.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;
        var node = new NodeDefinition("quality", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await new VisionNodeDispatcher(registry).ExecuteAsync(node, inputs, null, default);
    }

    private static Mat Noise(int width, int height, int seed)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1);
        var random = new Random(seed);
        var bytes = new byte[width * height];
        random.NextBytes(bytes);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                mat.Set(y, x, bytes[y * width + x]);
        return mat;
    }

    private static Mat Stripes(int width, int height, int period, bool vertical)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (((vertical ? x : y) / Math.Max(1, period)) % 2 == 0)
                    mat.Set(y, x, (byte)255);
        return mat;
    }

    private static double Number(NodeExecutorResult result, string port)
        => (double)result.Outputs[port].Value!;

    private static bool Boolean(NodeExecutorResult result, string port)
        => (bool)result.Outputs[port].Value!;

    private static IReadOnlyList<string> List(NodeExecutorResult result, string port)
        => result.Outputs[port].Require<IReadOnlyList<string>>(port);

    [Fact]
    public async Task QualityMetricsDistinguishUniformLowContrastAndHighContrastPatterns()
    {
        using var uniform = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(128));
        var uniformResult = await Run(uniform);
        Assert.Equal(0d, Number(uniformResult, "contrastScore"), 3);
        Assert.Equal(0d, Number(uniformResult, "edgeDensity"), 3);
        Assert.Equal(0d, Number(uniformResult, "textureEntropy"), 3);
        Assert.False(Boolean(uniformResult, "found"));
        Assert.Equal("D", uniformResult.Outputs["qualityGrade"].Value);
        Assert.Equal("recollect", uniformResult.Outputs["recommendedMatchMethod"].Value);
        Assert.Contains("建议重新采集", List(uniformResult, "recommendations"));

        using var lowContrast = Noise(64, 64, 7);
        Cv2.ConvertScaleAbs(lowContrast, lowContrast, 0.08, 120);
        using var highContrast = Noise(64, 64, 7);
        var lowResult = await Run(lowContrast);
        var highResult = await Run(highContrast);
        Assert.True(Number(highResult, "contrastScore") > Number(lowResult, "contrastScore"));
        Assert.True(Number(highResult, "edgeDensity") > Number(lowResult, "edgeDensity"));
        Assert.True(Number(highResult, "textureEntropy") > Number(lowResult, "textureEntropy"));
        Assert.True(Number(highResult, "gradientDirectionEntropy") >= 0d);
        var histogram = highResult.Outputs["gradientDirectionHistogram"].Require<IReadOnlyList<double>>("gradientDirectionHistogram");
        Assert.Equal(8, histogram.Count);
        Assert.InRange(histogram.Sum(), 0.99, 1.01);
        Assert.Contains(highResult.Outputs["qualityGrade"].Value, new[] { "A", "B", "C", "D" });
        Assert.Contains(highResult.Outputs["recommendedMatchMethod"].Value, new[] { "template", "shape", "feature", "recollect" });
        Assert.NotNull(highResult.Outputs["diagnosticsJson"].Value);
    }

    [Fact]
    public async Task BlurAndSaturationMetricsFlagBlurAndExposure()
    {
        using var sharp = Stripes(64, 64, 2, true);
        using var blurred = new Mat();
        Cv2.GaussianBlur(sharp, blurred, new Size(0, 0), 4.0);
        var sharpResult = await Run(sharp);
        var blurredResult = await Run(blurred);
        Assert.True(Number(sharpResult, "sharpness") > Number(blurredResult, "sharpness"));
        Assert.True(Number(blurredResult, "blurScore") > Number(sharpResult, "blurScore"));
        Assert.True(Boolean(blurredResult, "isBlurry"),
            $"blurScore={Number(blurredResult, "blurScore")}, sharpness={Number(blurredResult, "sharpness")}, sharpBlurScore={Number(sharpResult, "blurScore")}");
        Assert.True(Boolean(blurredResult, "shouldRecollect"));
        Assert.Contains("建议重新采集", List(blurredResult, "recommendations"));

        using var overexposed = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(255));
        Cv2.Rectangle(overexposed, new Rect(0, 0, 8, 64), Scalar.All(0), -1);
        var overResult = await Run(overexposed);
        Assert.True(Number(overResult, "overexposedRatio") > 0.8);
        Assert.True(Number(overResult, "saturationRatio") > 0.8);
        Assert.True(Boolean(overResult, "saturationHigh"));

        using var underexposed = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        var underResult = await Run(underexposed);
        Assert.True(Number(underResult, "underexposedRatio") > 0.99);
        Assert.True(Number(underResult, "saturationRatio") > 0.99);
    }

    [Fact]
    public async Task GradientDirectionsSeparateHorizontalAndVerticalStructures()
    {
        using var horizontal = Stripes(64, 64, 4, false);
        using var vertical = Stripes(64, 64, 4, true);
        var horizontalResult = await Run(horizontal);
        var verticalResult = await Run(vertical);
        Assert.True(Number(horizontalResult, "edgeDensity") > 0.02);
        Assert.True(Number(verticalResult, "edgeDensity") > 0.02);
        var horizontalHistogram = horizontalResult.Outputs["gradientDirectionHistogram"].Require<IReadOnlyList<double>>("gradientDirectionHistogram");
        var verticalHistogram = verticalResult.Outputs["gradientDirectionHistogram"].Require<IReadOnlyList<double>>("gradientDirectionHistogram");
        Assert.True(horizontalHistogram[2] + horizontalHistogram[3] + horizontalHistogram[4] + horizontalHistogram[5] > 0.8);
        Assert.True(verticalHistogram[0] + verticalHistogram[1] + verticalHistogram[6] + verticalHistogram[7] > 0.8);
        Assert.True(Number(horizontalResult, "gradientDirectionPeakRatio") > 0.3);
        Assert.True(Number(verticalResult, "gradientDirectionPeakRatio") > 0.3);
    }

    [Fact]
    public async Task UniquenessSymmetryAndRepeatedTextureAreReported()
    {
        using var repeated = Stripes(64, 64, 4, true);
        using var unique = Noise(64, 64, 21);
        using var symmetric = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(symmetric, new Rect(16, 16, 32, 32), Scalar.All(220), -1);
        Cv2.Circle(symmetric, new Point(32, 32), 6, Scalar.All(40), -1);
        var repeatedResult = await Run(repeated);
        var uniqueResult = await Run(unique);
        var symmetricResult = await Run(symmetric);
        Assert.True(Number(repeatedResult, "repeatedTextureScore") > Number(uniqueResult, "repeatedTextureScore"));
        Assert.True(Number(repeatedResult, "uniquenessScore") < Number(uniqueResult, "uniquenessScore"));
        Assert.True(Number(repeatedResult, "selfSimilarityMax") > 0.8);
        Assert.True(Boolean(repeatedResult, "repeatedTextureHigh"));
        Assert.True(Number(symmetricResult, "symmetryRisk") > Number(uniqueResult, "symmetryRisk"));
        Assert.True(Number(symmetricResult, "symmetryScore") > 0.8);
        Assert.True(Boolean(symmetricResult, "symmetryHigh"));
        Assert.False(Boolean(symmetricResult, "shouldRecollect"),
            $"method={symmetricResult.Outputs["recommendedMatchMethod"].Value}, score={Number(symmetricResult, "qualityScore")}, saturation={Number(symmetricResult, "saturationRatio")}, repeated={Number(symmetricResult, "repeatedTextureScore")}, uniqueness={Number(symmetricResult, "uniquenessScore")}, blur={Number(symmetricResult, "blurScore")}, contrast={Number(symmetricResult, "contrastScore")}, edge={Number(symmetricResult, "edgeDensity")}");
        Assert.Equal("shape", symmetricResult.Outputs["recommendedMatchMethod"].Value);
        Assert.Contains("推荐形状匹配", List(symmetricResult, "recommendations"));
    }

    [Fact]
    public async Task BackgroundLeakageAndBorderTruncationDriveTemplateAdvice()
    {
        using var centered = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(centered, new Rect(20, 20, 24, 24), Scalar.All(255), -1);
        var centeredResult = await Run(centered);
        Assert.True(Number(centeredResult, "backgroundLeakage") > 0.5);
        Assert.False(Boolean(centeredResult, "borderTruncated"));
        Assert.True(Boolean(centeredResult, "suggestReduceBackground"));
        Assert.Contains("建议减少背景", List(centeredResult, "recommendations"));
        Assert.DoesNotContain("建议扩大模板区域", List(centeredResult, "recommendations"));

        using var clipped = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(clipped, new Rect(0, 16, 32, 32), Scalar.All(255), -1);
        var clippedResult = await Run(clipped);
        Assert.True(Boolean(clippedResult, "borderTruncated"));
        Assert.True(Number(clippedResult, "borderTouchRatio") > 0.05);
        Assert.True(Boolean(clippedResult, "suggestExpandTemplate"));
        Assert.Contains("建议扩大模板区域", List(clippedResult, "recommendations"));
    }

    [Fact]
    public async Task TrainingStabilityAndNegativeDiscriminationUseOptionalSamples()
    {
        using var template = Noise(48, 48, 31);
        using var stable1 = template.Clone();
        using var stable2 = template.Clone();
        Cv2.GaussianBlur(template, stable1, new Size(3, 3), 0.4);
        Cv2.GaussianBlur(template, stable2, new Size(3, 3), 0.5);
        using var unstable = Noise(48, 48, 99);
        using var negative = new Mat();
        Cv2.BitwiseNot(template, negative);

        var stableResult = await Run(template,
            extraInputs: new Dictionary<string, VisionValue>
            {
                ["samples"] = new VisionValue(VisionDataType.Any, new List<VisionImage> { VisionImage.Borrow(stable1), VisionImage.Borrow(stable2) }),
                ["negativeSamples"] = VisionValue.Image(VisionImage.Borrow(negative))
            });
        Assert.True(Boolean(stableResult, "trainingStabilityEvaluated"));
        Assert.Equal(3, Convert.ToInt32(stableResult.Outputs["trainingSampleCount"].Value));
        Assert.True(Number(stableResult, "trainingStability") > 0.85);
        Assert.True(Boolean(stableResult, "discriminationEvaluated"));
        Assert.Equal(1, Convert.ToInt32(stableResult.Outputs["negativeSampleCount"].Value));
        Assert.True(Number(stableResult, "discriminationScore") > 0.5);
        Assert.True(Number(stableResult, "goodVsNegativeScore") > 0.5);

        var unstableResult = await Run(template,
            extraInputs: new Dictionary<string, VisionValue>
            {
                ["samples"] = new VisionValue(VisionDataType.Any, new List<VisionImage> { VisionImage.Borrow(unstable) })
            });
        Assert.True(Number(unstableResult, "trainingStability") < Number(stableResult, "trainingStability"));
        Assert.False(Boolean(unstableResult, "discriminationEvaluated"));
        Assert.Equal(0d, Number(unstableResult, "discriminationScore"), 3);
    }

    [Fact]
    public async Task MultiScaleOutputsAndRecommendationContractRemainAvailable()
    {
        using var texture = Noise(96, 96, 41);
        var result = await Run(texture, """{"levels":4}""");
        Assert.Equal(4, Convert.ToInt32(result.Outputs["levelsEvaluated"].Value));
        Assert.Equal(4, result.Outputs["coverage"].Require<IReadOnlyList<double>>("coverage").Count);
        Assert.True(Convert.ToInt32(result.Outputs["usableLevels"].Value) >= 1);
        Assert.True(Boolean(result, "multiScaleUsable"));
        Assert.True(Number(result, "multiScaleScore") > 0d);
        Assert.Contains(result.Outputs["recommendedMatchMethod"].Value, new[] { "template", "shape", "feature", "recollect" });
        Assert.Equal("template", result.Outputs["recommendedMatchMethod"].Value);
        Assert.Contains(result.Outputs["qualityGrade"].Value, new[] { "A", "B", "C", "D" });
        Assert.Contains(result.Outputs["qualityGradeLabel"].Value, new[] { "优秀", "良好", "一般", "不可用" });
        Assert.Contains("推荐", List(result, "recommendations").First());
        Assert.NotNull(result.Outputs["recommendationsJson"].Value);
    }

    [Fact]
    public async Task SampleJsonPathsAndMetricObjectsAreAccepted()
    {
        using var template = Noise(48, 48, 51);
        using var negative = new Mat();
        Cv2.BitwiseNot(template, negative);
        var directory = Path.Combine(Path.GetTempPath(), "vs-model-quality-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var goodPath = Path.Combine(directory, "good.png");
            Assert.True(Cv2.ImWrite(goodPath, template));
            var negativePath = Path.Combine(directory, "negative.png");
            Assert.True(Cv2.ImWrite(negativePath, negative));
            var json = JsonSerializer.Serialize(new
            {
                samplesJson = new[] { goodPath },
                negativeSamplesJson = new object[]
                {
                    negativePath,
                    new
                    {
                        contrastScore = 0.1,
                        edgeDensity = 0.0,
                        textureEntropyNormalized = 0.0,
                        blurScore = 0.9,
                        uniquenessScore = 0.1,
                        symmetryRisk = 0.9
                    }
                }
            });
            var result = await Run(template, json);
            Assert.True(Boolean(result, "trainingStabilityEvaluated"));
            Assert.Equal(2, Convert.ToInt32(result.Outputs["trainingSampleCount"].Value));
            Assert.Equal(2, Convert.ToInt32(result.Outputs["negativeSampleCount"].Value));
            Assert.True(Boolean(result, "discriminationEvaluated"));
            Assert.True(Number(result, "discriminationScore") > 0.5);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
