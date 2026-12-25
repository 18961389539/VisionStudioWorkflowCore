using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.Onnx;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class OnnxEnhancementsTests
{
    private static readonly byte[] ClassificationOnnx = Convert.FromBase64String(
        "CAcSElZpc2lvblN0dWRpbyB0ZXN0czqQAQoiCgVpbnB1dBIGcG9vbGVkIhFHbG9iYWxBdmVyYWdlUG9vbAomCgZwb29sZWQSBnNjb3JlcyIHRmxhdHRlbioLCgRheGlzGAGgAQISB2ZpeHR1cmVaHwoFaW5wdXQSFgoUCAESEAoCCAEKAggDCgIICAoCCAhiGAoGc2NvcmVzEg4KDAgBEggKAggBCgIIA0IECgAQCw==");

    private static readonly byte[] DetectionOnnx = Convert.FromBase64String(
        "CAcSElZpc2lvblN0dWRpbyB0ZXN0czrcAgoiCgVpbnB1dBIGcG9vbGVkIhFHbG9iYWxBdmVyYWdlUG9vbAo5CgZwb29sZWQSBXNjb3JlIgpSZWR1Y2VNZWFuKgsKBGF4ZXNAAaABByoPCghrZWVwZGltcxgBoAECChsKBXNjb3JlCgVzY2FsZRIGc2NhbGVkIgNNdWwKGgoGc2NhbGVkCgZvZmZzZXQSA3JvdyIDQWRkCicKA3JvdxIKZGV0ZWN0aW9ucyIHRmxhdHRlbioLCgRheGlzGAGgAQISB2ZpeHR1cmUqJwgBCAYQASIYAAAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAQgVzY2FsZSooCAEIBhABIhgAAIA+AACAPgAAQD8AAEA/AAAAAAAAAEBCBm9mZnNldFofCgVpbnB1dBIWChQIARIQCgIIAQoCCAMKAggICgIICGIcCgpkZXRlY3Rpb25zEg4KDAgBEggKAggBCgIIBkIECgAQCw==");

    private static string CreateScratchDir()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "onnx-enhancements-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static async Task<NodeExecutorResult> RunNode(IVisionNodeExecutor executor, string type, Mat source, object parameters)
    {
        var vision = VisionImage.Own(source.Clone());
        try
        {
            var json = JsonSerializer.Serialize(parameters);
            var paramDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
            var node = new NodeDefinition("test-node", type, null, null, paramDict);
            var context = new NodeExecutionContext(
                new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(vision) });
            return await executor.ExecuteAsync(context, node, CancellationToken.None);
        }
        finally
        {
            vision.Dispose();
        }
    }

    [Fact]
    public async Task ModelVersionAndSha256_AreAttachedToEveryInferenceResult()
    {
        var dir = CreateScratchDir();
        try
        {
            var pkgDir = Path.Combine(dir, "pkg-cls-v2");
            Directory.CreateDirectory(pkgDir);
            var modelPath = Path.Combine(pkgDir, "model.onnx");
            await File.WriteAllBytesAsync(modelPath, ClassificationOnnx);
            var sha = Sha256Hex(ClassificationOnnx);
            await File.WriteAllTextAsync(Path.Combine(pkgDir, "manifest.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = "1",
                kind = "classification",
                name = "cls-pkg",
                modelFile = "model.onnx",
                labels = new[] { "ok", "ng", "scratch" },
                inputWidth = 8,
                inputHeight = 8,
                fileSha256 = new Dictionary<string, string> { ["model.onnx"] = sha }
            }));

            using var source = new Mat(16, 16, MatType.CV_8UC3, new Scalar(10, 50, 200));
            var clsResult = await RunNode(new OnnxClassificationNode(), "inference.classification", source, new
            {
                packagePath = pkgDir,
                modelVersion = "2.1.0",
                inputWidth = 8,
                inputHeight = 8,
                layout = "scores",
                applySoftmax = false,
                aggregation = "logits"
            });

            Assert.Equal("pkg-cls-v2", clsResult.Summary["modelPackageId"]);
            Assert.Equal("2.1.0", clsResult.Summary["modelVersion"]);
            Assert.Equal(sha.ToUpperInvariant(), clsResult.Summary["modelSha256"]);
            using var clsJson = JsonDocument.Parse(clsResult.Outputs["result"].Require<string>("result"));
            Assert.Equal("pkg-cls-v2", clsJson.RootElement.GetProperty("modelPackageId").GetString());
            Assert.Equal("2.1.0", clsJson.RootElement.GetProperty("modelVersion").GetString());
            Assert.Equal(sha.ToUpperInvariant(), clsJson.RootElement.GetProperty("modelSha256").GetString());

            var detModelPath = Path.Combine(dir, "det.onnx");
            await File.WriteAllBytesAsync(detModelPath, DetectionOnnx);
            var detSha = Sha256Hex(DetectionOnnx);
            var detResult = await RunNode(new OnnxDetectionNode(), "inference.detection", source, new
            {
                modelPath = detModelPath,
                modelPackageId = "pkg-det-custom",
                modelVersion = "3.0.1",
                inputWidth = 8,
                inputHeight = 8,
                confidenceThreshold = 0.4
            });

            Assert.Equal("pkg-det-custom", detResult.Summary["modelPackageId"]);
            Assert.Equal("3.0.1", detResult.Summary["modelVersion"]);
            Assert.Equal(detSha.ToUpperInvariant(), detResult.Summary["modelSha256"]);
            using var detMeta = JsonDocument.Parse(detResult.Outputs["modelMetadata"].Require<string>("modelMetadata"));
            Assert.Equal("pkg-det-custom", detMeta.RootElement.GetProperty("modelPackageId").GetString());
            Assert.Equal("3.0.1", detMeta.RootElement.GetProperty("modelVersion").GetString());
            Assert.Equal(detSha.ToUpperInvariant(), detMeta.RootElement.GetProperty("modelSha256").GetString());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task ModelSha256Verification_DetectsTamperedOrReplacedModel()
    {
        var dir = CreateScratchDir();
        try
        {
            var modelPath = Path.Combine(dir, "model.onnx");
            await File.WriteAllBytesAsync(modelPath, ClassificationOnnx);
            var validSha = Sha256Hex(ClassificationOnnx);
            using var source = new Mat(16, 16, MatType.CV_8UC3, Scalar.All(100));

            var ok = await RunNode(new OnnxClassificationNode(), "inference.classification", source, new
            {
                modelPath,
                expectedSha256 = validSha,
                inputWidth = 8,
                inputHeight = 8,
                layout = "scores",
                applySoftmax = false,
                aggregation = "logits"
            });
            Assert.Equal(validSha.ToUpperInvariant(), ok.Summary["modelSha256"]);

            OnnxAlgorithmPackage.VerifyFileSha256(modelPath, validSha);

            // Replace model file with different bytes -> must fail with explicit checksum mismatch
            await File.WriteAllBytesAsync(modelPath, DetectionOnnx);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunNode(new OnnxClassificationNode(), "inference.classification", source, new
                {
                    modelPath,
                    expectedSha256 = validSha,
                    inputWidth = 8,
                    inputHeight = 8,
                    layout = "scores",
                    applySoftmax = false,
                    aggregation = "logits"
                }));
            Assert.Contains("[model-checksum-mismatch]", ex.Message);

            var pkgEx = Assert.Throws<InvalidOperationException>(() =>
                OnnxAlgorithmPackage.VerifyFileSha256(modelPath, validSha));
            Assert.Contains("[model-checksum-mismatch]", pkgEx.Message);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task InputValidation_RejectsMismatchedDimensionsChannelsOrLayout()
    {
        var dir = CreateScratchDir();
        try
        {
            var modelPath = Path.Combine(dir, "cls.onnx");
            await File.WriteAllBytesAsync(modelPath, ClassificationOnnx); // expects [1, 3, 8, 8]
            using var source = new Mat(16, 16, MatType.CV_8UC3, Scalar.All(100));

            // Wrong width/height
            var sizeEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunNode(new OnnxClassificationNode(), "inference.classification", source, new
                {
                    modelPath,
                    inputWidth = 16,
                    inputHeight = 8,
                    layout = "scores",
                    applySoftmax = false,
                    aggregation = "logits"
                }));
            Assert.Contains("[input-shape-mismatch]", sizeEx.Message);
            Assert.Contains("width 8", sizeEx.Message);

            // Wrong layout (NHWC vs [1,3,8,8] -> channels=8, height=3, width=8)
            var layoutEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunNode(new OnnxClassificationNode(), "inference.classification", source, new
                {
                    modelPath,
                    inputWidth = 8,
                    inputHeight = 8,
                    inputLayout = "nhwc",
                    layout = "scores",
                    applySoftmax = false,
                    aggregation = "logits"
                }));
            Assert.Contains("[input-shape-mismatch]", layoutEx.Message);
            Assert.Contains("nhwc", layoutEx.Message);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void PreprocessAndPostprocessConfig_AppliesStdNormalizationAndActivations()
    {
        using var image = new Mat(1, 2, MatType.CV_8UC3);
        image.Set(0, 0, new Vec3b(10, 20, 30));
        image.Set(0, 1, new Vec3b(40, 50, 60));
        var values = new float[6];
        var nodeJson = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"scale":1.0,"meanB":10,"meanG":20,"meanR":30,"stdB":2.0,"stdG":5.0,"stdR":10.0,"swapRB":false}""");
        var node = new NodeDefinition("prep", "inference.classification", null, null, nodeJson);

        OnnxInferenceHelpers.NormalizeInto(values, 0, image, 2, 1, node);

        // pixel 0: (10-10)/2=0, (20-20)/5=0, (30-30)/10=0
        // pixel 1: (40-10)/2=15, (50-20)/5=6, (60-30)/10=3
        Assert.Equal(0f, values[0], 4);
        Assert.Equal(15f, values[1], 4);
        Assert.Equal(0f, values[2], 4);
        Assert.Equal(6f, values[3], 4);
        Assert.Equal(0f, values[4], 4);
        Assert.Equal(3f, values[5], 4);

        var sig = OnnxInferenceHelpers.ApplyActivation([0f, 2f], "sigmoid");
        Assert.Equal(0.5f, sig[0], 4);
        Assert.Equal((float)(1.0 / (1.0 + Math.Exp(-2.0))), sig[1], 4);

        var sm = OnnxInferenceHelpers.ApplyActivation([1f, 2f, 3f], "softmax");
        Assert.Equal(1.0f, sm.Sum(), 4);
        Assert.True(sm[2] > sm[1] && sm[1] > sm[0]);
    }

    [Fact]
    public async Task CpuGpuFallbackAndParityCheck_HandlesOomAndDiffTolerance()
    {
        Assert.True(OnnxAlgorithmPackage.IsVramOrOomException(new OutOfMemoryException("VRAM exhausted")));
        Assert.True(OnnxAlgorithmPackage.IsVramOrOomException(new InvalidOperationException("cudaMalloc failed: out of memory")));
        Assert.True(OnnxAlgorithmPackage.IsVramOrOomException(new InvalidOperationException("BFCArena Failed to allocate memory")));
        Assert.False(OnnxAlgorithmPackage.IsVramOrOomException(new InvalidOperationException("file not found")));

        var dir = CreateScratchDir();
        try
        {
            var modelPath = Path.Combine(dir, "cls.onnx");
            await File.WriteAllBytesAsync(modelPath, ClassificationOnnx);
            using var source = new Mat(16, 16, MatType.CV_8UC3, Scalar.All(100));

            // Request CUDA with fallbackToCpu=true -> falls back cleanly to CPU with explicit fallbackReason
            var fallbackResult = await RunNode(new OnnxClassificationNode(), "inference.classification", source, new
            {
                modelPath,
                executionProvider = "cuda",
                fallbackToCpu = true,
                inputWidth = 8,
                inputHeight = 8,
                layout = "scores",
                applySoftmax = false,
                aggregation = "logits"
            });
            Assert.Equal("cpu", fallbackResult.Summary["executionProvider"]);
            Assert.False(string.IsNullOrWhiteSpace(fallbackResult.Summary["providerFallbackReason"]?.ToString()));

            // Request CUDA with fallbackToCpu=false -> throws [execution-provider-unavailable]
            var noFallbackEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunNode(new OnnxClassificationNode(), "inference.classification", source, new
                {
                    modelPath,
                    executionProvider = "cuda",
                    fallbackToCpu = false,
                    inputWidth = 8,
                    inputHeight = 8,
                    layout = "scores",
                    applySoftmax = false,
                    aggregation = "logits"
                }));
            Assert.Contains("[execution-provider-unavailable]", noFallbackEx.Message);
        }
        finally { Directory.Delete(dir, recursive: true); }

        var passParity = OnnxInferenceHelpers.CompareProviderOutputs(
            [0.1f, 0.8f, 0.1f], [0.1002f, 0.7999f, 0.1001f],
            maxAbsDiffTolerance: 1e-3, maxMeanAbsDiffTolerance: 5e-4);
        Assert.True(passParity.WithinTolerance);
        Assert.Null(passParity.FailureReason);

        var failParity = OnnxInferenceHelpers.CompareProviderOutputs(
            [0.1f, 0.8f, 0.1f], [0.1f, 0.75f, 0.1f],
            maxAbsDiffTolerance: 1e-3, maxMeanAbsDiffTolerance: 5e-4);
        Assert.False(failParity.WithinTolerance);
        Assert.NotNull(failParity.FailureReason);
    }

    [Fact]
    public async Task TimingAndConfidenceCalibration_ReportsStageTimingsAndPiecewiseOrTemperature()
    {
        var tempParams = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"calibrationMode":"temperature","confidenceTemperature":2.0}""");
        var tempCal = OnnxConfidenceCalibrator.FromNode(new NodeDefinition("c", "inference.classification", null, null, tempParams));
        var softened = tempCal.Calibrate(0.9);
        Assert.InRange(softened, 0.7, 0.899); // T=2.0 softens 0.9 toward 0.5

        var pwParams = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"calibrationMode":"piecewise","confidenceCalibrationPoints":[[0.0,0.0],[0.5,0.2],[1.0,1.0]]}""");
        var pwCal = OnnxConfidenceCalibrator.FromNode(new NodeDefinition("c", "inference.classification", null, null, pwParams));
        Assert.Equal(0.1, pwCal.Calibrate(0.25), 6);
        Assert.Equal(0.6, pwCal.Calibrate(0.75), 6);

        var dir = CreateScratchDir();
        try
        {
            var modelPath = Path.Combine(dir, "cls.onnx");
            await File.WriteAllBytesAsync(modelPath, ClassificationOnnx);
            using var source = new Mat(16, 16, MatType.CV_8UC3, new Scalar(20, 80, 200));

            var res = await RunNode(new OnnxClassificationNode(), "inference.classification", source, new
            {
                modelPath,
                inputWidth = 8,
                inputHeight = 8,
                layout = "scores",
                applySoftmax = true,
                calibrationMode = "piecewise",
                confidenceCalibrationPoints = new[] { new[] { 0.0, 0.0 }, new[] { 0.5, 0.25 }, new[] { 1.0, 1.0 } }
            });

            Assert.True(Convert.ToDouble(res.Summary["preprocessMs"]) >= 0);
            Assert.True(Convert.ToDouble(res.Summary["inferenceMs"]) >= 0);
            Assert.True(Convert.ToDouble(res.Summary["postprocessMs"]) >= 0);
            Assert.True(Convert.ToDouble(res.Summary["totalMs"]) >= 0);
            Assert.Equal("piecewise", res.Summary["calibrationMode"]);
            Assert.True(Convert.ToDouble(res.Summary["calibratedConfidence"]) > 0);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task ShadowMode_RunsInParallelAndComparesWithoutAffectingPrimaryDecision()
    {
        var dir = CreateScratchDir();
        try
        {
            var primaryPath = Path.Combine(dir, "primary.onnx");
            var shadowPath = Path.Combine(dir, "shadow.onnx");
            await File.WriteAllBytesAsync(primaryPath, ClassificationOnnx);
            await File.WriteAllBytesAsync(shadowPath, ClassificationOnnx);
            using var source = new Mat(16, 16, MatType.CV_8UC3, new Scalar(10, 90, 220));

            // 1) Healthy shadow model
            var res = await RunNode(new OnnxClassificationNode(), "inference.classification", source, new
            {
                modelPath = primaryPath,
                shadowModelPath = shadowPath,
                inputWidth = 8,
                inputHeight = 8,
                layout = "scores",
                applySoftmax = true,
                minimumConfidence = 0.2
            });

            Assert.True(res.Outputs["accepted"].Require<bool>("accepted"));
            Assert.Equal(2L, res.Outputs["classIndex"].Require<long>("classIndex"));

            using var json = JsonDocument.Parse(res.Outputs["result"].Require<string>("result"));
            var shadow = json.RootElement.GetProperty("shadow");
            Assert.True(shadow.GetProperty("Enabled").GetBoolean());
            Assert.True(shadow.GetProperty("Success").GetBoolean());
            Assert.True(shadow.GetProperty("ShadowLatencyMs").GetDouble() >= 0);
            Assert.Equal(0.0, shadow.GetProperty("ConfidenceDiff").GetDouble(), 5);
            Assert.Equal(0.0, shadow.GetProperty("OutputMaxAbsDiff").GetDouble(), 5);
            Assert.True(shadow.GetProperty("OutputWithinTolerance").GetBoolean());
            Assert.True(shadow.GetProperty("PrimaryMatch").GetBoolean());

            // 2) Broken shadow model must NOT affect primary release decision
            var brokenRes = await RunNode(new OnnxClassificationNode(), "inference.classification", source, new
            {
                modelPath = primaryPath,
                shadowModelPath = Path.Combine(dir, "missing-shadow.onnx"),
                inputWidth = 8,
                inputHeight = 8,
                layout = "scores",
                applySoftmax = true,
                minimumConfidence = 0.2
            });

            Assert.True(brokenRes.Outputs["accepted"].Require<bool>("accepted"));
            Assert.Equal(2L, brokenRes.Outputs["classIndex"].Require<long>("classIndex"));
            using var brokenJson = JsonDocument.Parse(brokenRes.Outputs["result"].Require<string>("result"));
            var brokenShadow = brokenJson.RootElement.GetProperty("shadow");
            Assert.True(brokenShadow.GetProperty("Enabled").GetBoolean());
            Assert.False(brokenShadow.GetProperty("Success").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(brokenShadow.GetProperty("Error").GetString()));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
