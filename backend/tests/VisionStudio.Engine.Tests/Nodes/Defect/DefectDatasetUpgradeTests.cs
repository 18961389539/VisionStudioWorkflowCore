using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.dataset 契约升级（2026-12-18）：原图/预处理/mask/轮廓/JSON 元数据、
/// 良品/缺陷/不确定样本、配方版本、节点参数、相机曝光增益镜头、路径脱敏、
/// 样本哈希、数据集版本、防重复保存、人工标注状态。
/// </summary>
[CollectionDefinition("ProcessCurrentDirectory", DisableParallelization = true)]
public sealed class ProcessCurrentDirectoryCollection { }

[Collection("ProcessCurrentDirectory")]
public sealed class DefectDatasetUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    private readonly string _workDir;
    private readonly string _originalDirectory;

    public DefectDatasetUpgradeTests()
    {
        _originalDirectory = Directory.GetCurrentDirectory();
        _workDir = Path.Combine(Path.GetTempPath(), "defect-dataset-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
        Directory.SetCurrentDirectory(_workDir);
    }

    public void Dispose()
    {
        foreach (var output in _outputs) output.Dispose();
        try { Directory.SetCurrentDirectory(_originalDirectory); Directory.Delete(_workDir, true); } catch { /* best effort */ }
    }

    private async Task<NodeExecutorResult> Run(
        IReadOnlyList<VisionDetection> detections, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var mat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(80));
        using var image = VisionImage.Own(mat.Clone());
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections),
            ["image"] = VisionValue.Image(image)
        };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;

        var node = new NodeDefinition("t", "defect.dataset", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DefectDatasetNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static VisionDetection Det(int index, double x = 10, double y = 10)
        => new(index, x, y, 12, 12, 144, 48, 0.6,
            new VisionCircle(x + 6, y + 6, 6),
            new VisionRectangle2D(x, y, 12, 12), Confidence: 0.9, ClassId: 1);

    [Fact]
    public async Task SavesSampleBundleWithMetaAndHash()
    {
        var result = await Run([Det(0)],
            """{"dataset":"demo","datasetVersion":"2","sampleKind":"defect","annotationStatus":"unlabeled","recipeVersion":"R-1","cameraId":"cam-1","exposureUs":2500,"gainDb":3.5,"directory":"out1"}""");

        Assert.True(result.Outputs["savedCount"].Require<long>("savedCount") >= 1);
        Assert.Equal("2", result.Outputs["datasetVersion"].Require<string>("datasetVersion"));
        Assert.Equal("R-1", result.Outputs["recipeVersion"].Require<string>("recipeVersion"));
        Assert.Equal("defect", result.Outputs["sampleKind"].Require<string>("sampleKind"));
        Assert.Equal("unlabeled", result.Outputs["annotationStatus"].Require<string>("annotationStatus"));

        var samples = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson")).RootElement;
        var sample = samples[0];
        Assert.True(sample.TryGetProperty("sha256", out var hash) && hash.GetString()!.Length == 64);
        Assert.Equal("2", sample.GetProperty("datasetVersion").GetString());
        Assert.True(sample.TryGetProperty("bundle", out var bundle));
        Assert.True(bundle.TryGetProperty("image", out _));
        Assert.True(bundle.TryGetProperty("annotation", out _));
        Assert.True(bundle.TryGetProperty("recipe", out _));
        Assert.True(bundle.TryGetProperty("camera", out _));
        Assert.True(bundle.TryGetProperty("result", out _));
        Assert.Equal("R-1", bundle.GetProperty("recipe").GetProperty("version").GetString());
    }

    [Fact]
    public async Task GoodAndUncertainKinds_AreRecorded()
    {
        var good = await Run([Det(0)], """{"sampleKind":"good","directory":"out-good"}""");
        Assert.Equal("good", good.Outputs["sampleKind"].Require<string>("sampleKind"));

        var uncertain = await Run([Det(1)], """{"sampleKind":"uncertain","annotationStatus":"reviewed","directory":"out-unc"}""");
        Assert.Equal("uncertain", uncertain.Outputs["sampleKind"].Require<string>("sampleKind"));
        Assert.Equal("reviewed", uncertain.Outputs["annotationStatus"].Require<string>("annotationStatus"));
    }

    [Fact]
    public async Task DuplicateHash_IsSkipped()
    {
        // 同一图像、同一裁剪 → 第二次应 skip。
        var first = await Run([Det(0)], """{"dataset":"dup","directory":"out-dup"}""");
        Assert.Equal(1L, first.Outputs["savedCount"].Require<long>("savedCount"));
        var second = await Run([Det(0)], """{"dataset":"dup","directory":"out-dup"}""");
        Assert.Equal(0L, second.Outputs["savedCount"].Require<long>("savedCount"));
        Assert.True(second.Outputs["duplicateSkippedCount"].Require<long>("duplicateSkippedCount") >= 1);
    }

    [Fact]
    public async Task Paths_AreDesensitized()
    {
        var result = await Run([Det(0)],
            """{"dataset":"sec","desensitizePaths":true,"directory":"out-sec"}""");

        var samples = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson")).RootElement;
        var path = samples[0].GetProperty("path").GetString()!;
        Assert.DoesNotContain("Administrator", path, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<user>", path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MaskSidecar_IsWritten()
    {
        using var maskMat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(255));
        using var mask = VisionImage.Own(maskMat.Clone());
        var result = await Run([Det(0)],
            """{"dataset":"mk","directory":"out-mask"}""",
            new() { ["mask"] = VisionValue.Image(mask) });

        var samples = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson")).RootElement;
        var sidecar = samples[0].GetProperty("sidecar");
        Assert.True(sidecar.TryGetProperty("mask", out var maskFile));
        Assert.EndsWith("_mask.png", maskFile.GetString());
        Assert.True(samples[0].GetProperty("bundle").GetProperty("mask").TryGetProperty("sha256", out _));
    }

    [Fact]
    public async Task Append_DoesNotRehashHistory_ButOptInVerificationDetectsTampering()
    {
        var root = Path.GetFullPath("out-fast");
        var first = await Run([Det(0)], """{"dataset":"fast","directory":"out-fast"}""");
        Assert.Equal(1L, first.Outputs["savedCount"].Require<long>("savedCount"));

        // 篡改已入库样本，模拟磁盘损坏/被替换。
        var indexPath = Path.Combine(root, "index.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
        var sampleFile = doc.RootElement.GetProperty("Samples")[0].GetProperty("File").GetString()!;
        var samplePath = Path.Combine(root, sampleFile.Replace('/', Path.DirectorySeparatorChar));
        File.WriteAllBytes(samplePath, [0, 1, 2, 3, 4]);

        // 默认追加不重哈希历史样本：即使文件已被篡改也不会因此失败（性能优先）。
        var append = await Run([Det(0)], """{"dataset":"fast","directory":"out-fast"}""");
        Assert.False(append.Outputs["existingChecksumsVerified"].Require<bool>("existingChecksumsVerified"));

        // 显式开启校验：追加阶段即发现哈希不一致。
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run([Det(0)], """{"dataset":"fast","directory":"out-fast","verifyExistingChecksums":true}"""));
        Assert.Contains("hash mismatch", error.Message);

        // 后台维护任务可独立发现不一致，与写入路径解耦。
        var report = DefectDatasetNode.VerifyDatasetIntegrity(root, "fast");
        Assert.Equal(1, report.SampleCount);
        Assert.Equal(0, report.VerifiedCount);
        Assert.Contains(report.Failures, failure => failure.Contains("hash mismatch"));
    }

    [Fact]
    public async Task DiskSpacePolicy_RejectsWhenBelowThreshold()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run([Det(0)], """{"dataset":"disk","directory":"out-disk","diskSpacePolicy":"reject","minFreeDiskBytes":1e18}"""));
        Assert.Contains("stage=disk-space-low", error.Message);
    }

    [Fact]
    public async Task DiskSpaceWarning_IsReportedWhenEnabled()
    {
        var result = await Run([Det(0)], """{"dataset":"disk2","directory":"out-disk2","diskSpacePolicy":"warn","minFreeDiskBytes":1e18}""");
        Assert.True(result.Outputs["diskSpaceWarning"].Require<bool>("diskSpaceWarning"));
        Assert.True(result.Outputs["diskFreeBytes"].Require<double>("diskFreeBytes") > 0);
    }

    [Fact]
    public async Task AutoCollectHardSamples_CollectsGrayZoneConfidenceAndFlaggedForReview()
    {
        var highConf = new VisionDetection(0, 4, 4, 10, 10, 100, 40, 0.8,
            new VisionCircle(9, 9, 5), new VisionRectangle2D(4, 4, 10, 10), Confidence: 0.95, ClassId: 1);
        var grayZone = new VisionDetection(1, 20, 20, 12, 12, 144, 48, 0.7,
            new VisionCircle(26, 26, 6), new VisionRectangle2D(20, 20, 12, 12), Confidence: 0.55, ClassId: 1);

        var result = await Run([highConf, grayZone],
            """{"dataset":"hard","directory":"out-hard","autoCollectHardSamples":true,"hardSampleConfidenceMin":0.35,"hardSampleConfidenceMax":0.75}""");

        Assert.True(result.Outputs["autoCollectHardSamples"].Require<bool>("autoCollectHardSamples"));
        Assert.Equal(1L, result.Outputs["savedCount"].Require<long>("savedCount"));
        Assert.Equal(1L, result.Outputs["hardSampleCount"].Require<long>("hardSampleCount"));
        Assert.Equal("uncertain", result.Outputs["sampleKind"].Require<string>("sampleKind"));
        Assert.Equal("needs-review", result.Outputs["annotationStatus"].Require<string>("annotationStatus"));

        var samples = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson")).RootElement;
        Assert.Equal(1, samples.GetArrayLength());
        Assert.True(samples[0].GetProperty("isHardSample").GetBoolean());
        Assert.Equal("uncertain-confidence", samples[0].GetProperty("hardSampleReason").GetString());

        // Flagged for review collects even high-confidence detections.
        var flagged = await Run([highConf],
            """{"dataset":"hardflag","directory":"out-hard-flag","autoCollectHardSamples":true}""",
            new() { ["flaggedForReview"] = VisionValue.Boolean(true) });
        Assert.Equal(1L, flagged.Outputs["hardSampleCount"].Require<long>("hardSampleCount"));
    }

    [Fact]
    public async Task AutoCollectHardSamples_SkipsWhenNoDetectionsInGrayZone()
    {
        var highConf = new VisionDetection(0, 4, 4, 10, 10, 100, 40, 0.8,
            new VisionCircle(9, 9, 5), new VisionRectangle2D(4, 4, 10, 10), Confidence: 0.95, ClassId: 1);

        var result = await Run([highConf],
            """{"dataset":"hardempty","directory":"out-hard-empty","autoCollectHardSamples":true,"hardSampleConfidenceMin":0.35,"hardSampleConfidenceMax":0.75}""");

        Assert.Equal(0L, result.Outputs["savedCount"].Require<long>("savedCount"));
        Assert.Equal(0L, result.Outputs["hardSampleCount"].Require<long>("hardSampleCount"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
    }
}
