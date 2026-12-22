using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.ExternalTrain;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Section 12 P1 参考图缺陷对比（正常样本统计建模）验收测试：
/// 1. 20+ 正常样本统计建模（mu/sigma + Z-score）：平整区域 ±2 差异 15 判缺陷，反光区域 ±30 差异 15 判正常；
/// 2. 异常训练样本自动剔除（rejectOutlierSamples）；
/// 3. 中位数与 MAD 鲁棒模型（referenceAggregation=mad）；
/// 4. 正常纹理模型（textureModelEnabled）；
/// 5. 异常热力图（anomalyHeatmap/maxZScore/meanZScore）、模型版本管理（modelVersion/modelHash/modelManifestJson）与独立验证集评估。
/// </summary>
public sealed class ReferenceCompareP1Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Catalog_ReferenceCompareDeclaresStatisticalModelOutputsAndParameters()
    {
        var item = BuiltInNodeCatalog.Require("defect.referenceCompare");
        foreach (var name in new[]
        {
            "acceptedTrainingSamples", "rejectedTrainingSamples", "rejectedSampleIndicesJson",
            "maxZScore", "meanZScore", "anomalyHeatmap",
            "modelVersion", "modelHash", "modelManifestJson",
            "validationSampleCount", "validationFalsePositiveRate", "validationMaxZScore",
            "validationMeanZScore", "validationPass", "validationReportJson"
        })
        {
            Assert.Contains(item.Outputs, o => o.Name == name);
        }

        var agg = Assert.Single(item.Parameters, p => p.Name == "referenceAggregation");
        Assert.Contains(agg.Options!, o => o.Value == "mad");
        var cmp = Assert.Single(item.Parameters, p => p.Name == "compareMode");
        Assert.Contains(cmp.Options!, o => o.Value == "zScore");
        Assert.Contains(item.Parameters, p => p.Name == "rejectOutlierSamples");
        Assert.Contains(item.Parameters, p => p.Name == "textureModelEnabled");
        Assert.Contains(item.Parameters, p => p.Name == "validationPackagePath");
    }

    [Fact]
    public async Task StatisticalZScoreModel_24NormalSamples_SeparatesFlatDefectFromHighVarianceSpecularRegion()
    {
        var trainDir = CreateNormalPackage(count: 24, width: 100, height: 100, flatStd: 1.5, specularStd: 22.0);

        // Test image: +15 gray delta in BOTH flat region (top-left, sigma~1.5 => Z~6)
        // and specular region (bottom-right, sigma~22 => Z~0.65).
        using var test = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(100));
        Cv2.Rectangle(test, new Rect(50, 50, 50, 50), Scalar.All(160), -1); // specular base=160
        Cv2.Rectangle(test, new Rect(15, 15, 10, 10), Scalar.All(115), -1); // flat +15 => defect!
        Cv2.Rectangle(test, new Rect(68, 68, 10, 10), Scalar.All(175), -1); // specular +15 => normal fluctuation!

        var result = await RunReferenceCompare(test, $$"""
        {
            "packagePath": {{JsonSerializer.Serialize(trainDir)}},
            "maxReferenceImages": 64,
            "referenceAggregation": "mean",
            "compareMode": "zScore",
            "zEpsilon": 1.0,
            "zScoreThreshold": 3.0,
            "minArea": 20,
            "referenceValidationMode": "off"
        }
        """);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(24L, result.Outputs["referenceSampleCount"].Require<long>("referenceSampleCount"));
        Assert.Equal(1L, result.Outputs["count"].Require<long>("count"));

        var defects = JsonDocument.Parse(result.Outputs["defects"].Require<string>("defects")).RootElement;
        var defect = defects[0];
        var cx = defect.GetProperty("center").GetProperty("x").GetDouble();
        var cy = defect.GetProperty("center").GetProperty("y").GetDouble();
        Assert.InRange(cx, 12, 28);
        Assert.InRange(cy, 12, 28);

        var heatmap = result.Outputs["anomalyHeatmap"].Require<VisionImage>("anomalyHeatmap");
        Assert.Equal(100, heatmap.Width);
        Assert.Equal(100, heatmap.Height);
        Assert.True(result.Outputs["maxZScore"].Require<double>("maxZScore") > 4.0);
        Assert.False(string.IsNullOrWhiteSpace(result.Outputs["modelHash"].Require<string>("modelHash")));
        heatmap.Dispose();
    }

    [Fact]
    public async Task OutlierTrainingSampleRejection_And_MadRobustModel_ExcludeContaminatedTrainingSample()
    {
        // 10 clean samples + 1 contaminated sample (index 5 has a huge dark blotch)
        var trainDir = CreateNormalPackage(count: 10, width: 80, height: 80, flatStd: 1.0, specularStd: 1.0, outlierIndex: 5);
        using var cleanTest = new Mat(80, 80, MatType.CV_8UC1, Scalar.All(100));
        Cv2.Rectangle(cleanTest, new Rect(40, 40, 40, 40), Scalar.All(160), -1);

        var result = await RunReferenceCompare(cleanTest, $$"""
        {
            "packagePath": {{JsonSerializer.Serialize(trainDir)}},
            "maxReferenceImages": 32,
            "referenceAggregation": "mad",
            "rejectOutlierSamples": true,
            "outlierSampleZThreshold": 3.0,
            "compareMode": "zScore",
            "zEpsilon": 2.0,
            "zScoreThreshold": 5.0,
            "textureModelEnabled": true,
            "textureWeight": 0.25,
            "referenceValidationMode": "off"
        }
        """);

        Assert.Equal("pass", result.Outputs["verdict"].Require<string>("verdict"));
        Assert.Equal(1L, result.Outputs["rejectedTrainingSamples"].Require<long>("rejectedTrainingSamples"));
        Assert.Equal(9L, result.Outputs["acceptedTrainingSamples"].Require<long>("acceptedTrainingSamples"));
        var rejectedIndices = JsonSerializer.Deserialize<int[]>(result.Outputs["rejectedSampleIndicesJson"].Require<string>("rejectedSampleIndicesJson"))!;
        Assert.Contains(5, rejectedIndices);
        (result.Outputs["anomalyHeatmap"].Value as VisionImage)?.Dispose();
    }

    [Fact]
    public async Task IndependentValidationSet_EvaluatesFalsePositiveRateAndVersionManifest()
    {
        var trainDir = CreateNormalPackage(count: 12, width: 80, height: 80, flatStd: 2.0, specularStd: 15.0);
        var valDir = CreateNormalPackage(count: 6, width: 80, height: 80, flatStd: 2.0, specularStd: 15.0, seedOffset: 500);

        using var test = new Mat(80, 80, MatType.CV_8UC1, Scalar.All(100));
        Cv2.Rectangle(test, new Rect(40, 40, 40, 40), Scalar.All(160), -1);

        var result = await RunReferenceCompare(test, $$"""
        {
            "packagePath": {{JsonSerializer.Serialize(trainDir)}},
            "validationPackagePath": {{JsonSerializer.Serialize(valDir)}},
            "validationMaxFalsePositiveRate": 0.2,
            "referenceVersion": "2.1.0",
            "referenceAggregation": "mean",
            "compareMode": "zScore",
            "zEpsilon": 2.0,
            "zScoreThreshold": 6.5,
            "referenceValidationMode": "off"
        }
        """);

        Assert.Equal("2.1.0", result.Outputs["modelVersion"].Require<string>("modelVersion"));
        Assert.Equal(6L, result.Outputs["validationSampleCount"].Require<long>("validationSampleCount"));
        Assert.True(result.Outputs["validationPass"].Require<bool>("validationPass"));
        Assert.True(result.Outputs["validationFalsePositiveRate"].Require<double>("validationFalsePositiveRate") <= 0.2);
        var manifest = JsonDocument.Parse(result.Outputs["modelManifestJson"].Require<string>("modelManifestJson")).RootElement;
        Assert.Equal("2.1.0", manifest.GetProperty("modelVersion").GetString());
        Assert.Equal(12, manifest.GetProperty("acceptedTrainingSamples").GetInt32());
        (result.Outputs["anomalyHeatmap"].Value as VisionImage)?.Dispose();
    }

    private string CreateNormalPackage(int count, int width, int height, double flatStd, double specularStd, int outlierIndex = -1, int seedOffset = 0)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vs-refcompare-p1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        var refFiles = new List<string>(count);
        var hashes = new Dictionary<string, string>();
        for (var i = 0; i < count; i++)
        {
            var rng = new Random(100 + seedOffset + i);
            using var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(100));
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var inSpec = x >= width / 2 && y >= height / 2;
                var baseVal = inSpec ? 160.0 : 100.0;
                var std = inSpec ? specularStd : flatStd;
                var u1 = 1.0 - rng.NextDouble();
                var u2 = 1.0 - rng.NextDouble();
                var gauss = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
                mat.Set(y, x, (byte)Math.Clamp(Math.Round(baseVal + gauss * std), 0, 255));
            }
            if (i == outlierIndex)
                Cv2.Rectangle(mat, new Rect(10, 10, width - 20, height - 20), Scalar.All(20), -1);

            var fileName = $"ref_{i:000}.png";
            var fullPath = Path.Combine(dir, fileName);
            Cv2.ImWrite(fullPath, mat);
            refFiles.Add(fileName);
            hashes[fileName] = ExternalTrainPackage.ComputeSha256Hex(fullPath);
        }

        var manifest = new
        {
            schemaVersion = "1",
            kind = "ReferenceCompare",
            name = "p1-normal-package",
            references = refFiles,
            fileSha256 = hashes
        };
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest));
        return dir;
    }

    private static async Task<NodeExecutorResult> RunReferenceCompare(Mat source, string parametersJson)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(source.Clone()))
        };
        try
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson)!;
            var node = new NodeDefinition("rc1", "defect.referenceCompare", null, null, parameters);
            return await new ReferenceCompareNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            (inputs["image"].Value as VisionImage)?.Dispose();
        }
    }
}
