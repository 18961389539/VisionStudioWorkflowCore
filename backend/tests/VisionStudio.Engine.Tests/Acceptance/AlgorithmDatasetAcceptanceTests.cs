using VisionStudio.Abstractions;
using VisionStudio.Engine.AcceptanceDatasets;
using VisionStudio.Plugin.PpOcr;

namespace VisionStudio.Engine.Tests;

public sealed class AlgorithmDatasetAcceptanceTests
{
    private static string DatasetsRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "backend", "VisionStudio.slnx")))
                return Path.Combine(dir.FullName, "datasets");
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing datasets/.");
    }

    [Fact]
    public void AllAcceptanceDatasets_HaveRequiredStructureConditionsAndPlatformBaselines()
    {
        var loaded = AcceptanceDatasetLoader.LoadAll(DatasetsRoot());
        var categories = loaded.Select(d => d.Metadata.Category).OrderBy(c => c, StringComparer.Ordinal).ToArray();

        Assert.Equal(["3d", "calibration", "caliper", "defect", "fitting", "inference", "ocr", "scratch"], categories);
        foreach (var ds in loaded)
        {
            var conditions = ds.Expected.Samples.Select(s => s.Condition).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var required in AcceptanceDatasetConditions.Required)
                Assert.Contains(required, conditions);
        }
    }

    [Fact]
    public async Task Caliper2FixedBenchmark_PassesAllAccuracyRepeatabilityMissAndFalseDetectionGates()
    {
        var dataset = AcceptanceDatasetLoader.Load(Path.Combine(DatasetsRoot(), "caliper", "v1"));
        Assert.True(dataset.Metadata.Caliper2Benchmark);

        var report = await AcceptanceDatasetEvaluator.EvaluateAsync(dataset);
        Assert.True(report.Passed, string.Join(Environment.NewLine, report.FailureReasons));
        Assert.Equal(0, report.Metrics.MissRate);
        Assert.Equal(0, report.Metrics.FalseDetectionRate);
        Assert.True(report.Metrics.PositionErrorPx <= 0.35);
        Assert.True(report.Metrics.RepeatabilityPx <= 0.05);
    }

    [Theory]
    [InlineData("fitting")]
    [InlineData("scratch")]
    [InlineData("defect")]
    [InlineData("calibration")]
    [InlineData("ocr")]
    [InlineData("3d")]
    [InlineData("inference")]
    public async Task AlgorithmDataset_PassesAcceptanceMetricsRuntimeAndMemoryGates(string category)
    {
        var dataset = AcceptanceDatasetLoader.Load(Path.Combine(DatasetsRoot(), category, "v1"));
        using var ppocr = new PpOcrTool();
        Func<string, IVisionNodeExecutor?> resolver = type =>
            type.Equals("recognition.ppocr", StringComparison.OrdinalIgnoreCase) ? ppocr : null;

        var report = await AcceptanceDatasetEvaluator.EvaluateAsync(dataset, resolver);
        Assert.True(report.Passed, string.Join(Environment.NewLine, report.FailureReasons));
        Assert.Equal(report.SampleCount, report.PassedCount);
    }

    [Fact]
    public void ProductionRecommendedNodes_AllPassDatasetPromotionReadiness()
    {
        var loaded = AcceptanceDatasetLoader.LoadAll(DatasetsRoot());
        var recommendedTypes = NodeMaturityCatalog.Declarations
            .Where(x => x.Value.Maturity == NodeMaturity.ProductionRecommended)
            .Select(x => x.Key)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(recommendedTypes);
        foreach (var nodeType in recommendedTypes)
        {
            var errors = AcceptanceDatasetEvaluator.ValidatePromotionReadiness(nodeType, loaded);
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        }
    }
}
