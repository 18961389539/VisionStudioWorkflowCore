using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Engine.Tests;

public sealed class WorkflowPerformanceAnalyzerTests
{
    [Fact]
    public void AggregatesAverageP99ShareAndSlowestRanking()
    {
        var samples = new List<NodeTimingSample>
        {
            // A: 平均 17.5，P99=40；B: 平均 20，P99=20
            new("a", "camera.acquire", 10),
            new("a", "camera.acquire", 10),
            new("a", "camera.acquire", 10),
            new("a", "camera.acquire", 40),
            new("b", "match.template", 20),
            new("b", "match.template", 20),
            new("b", "match.template", 20),
            new("b", "match.template", 20)
        };

        var report = WorkflowPerformanceAnalyzer.Analyze(samples);

        var a = report.Nodes.Single(n => n.NodeId == "a");
        Assert.Equal(17.5, a.AvgMs, 3);
        Assert.Equal(40, a.P99Ms, 3);
        var b = report.Nodes.Single(n => n.NodeId == "b");
        Assert.Equal(20, b.AvgMs, 3);
        Assert.Equal(100, report.Nodes.Sum(n => n.SharePct), 1);
        // 最慢排名按 P99：a(40) 在 b(20) 前。
        Assert.Equal("a", report.Slowest[0].NodeId);
        Assert.Equal(37.5, report.TotalAvgMs, 3);
    }

    [Fact]
    public void CriticalPathPicksLongestCumulativeChain()
    {
        var graph = new WorkflowDefinition("wf", "wf",
        [
            new NodeDefinition("A", "camera.acquire", null, null, null),
            new NodeDefinition("B", "match.template", null, null, null),
            new NodeDefinition("C", "measure.caliper", null, null, null),
            new NodeDefinition("D", "output.saveImage", null, null, null)
        ],
        [
            new EdgeDefinition("e1", "A", "image", "B", "image"),
            new EdgeDefinition("e2", "A", "image", "C", "image"),
            new EdgeDefinition("e3", "B", "image", "D", "image"),
            new EdgeDefinition("e4", "C", "image", "D", "image")
        ]);

        var samples = new List<NodeTimingSample>
        {
            new("A", "camera.acquire", 10),
            new("B", "match.template", 30),
            new("C", "measure.caliper", 20),
            new("D", "output.saveImage", 5)
        };

        var report = WorkflowPerformanceAnalyzer.Analyze(samples, graph);
        Assert.Equal(new[] { "A", "B", "D" }, report.CriticalPath);
    }

    [Fact]
    public void CompareReportsDetectsPerNodeRegression()
    {
        var before = WorkflowPerformanceAnalyzer.Analyze(
        [
            new("A", "match.template", 10),
            new("B", "measure.caliper", 20)
        ]);
        var after = WorkflowPerformanceAnalyzer.Analyze(
        [
            new("A", "match.template", 15),
            new("B", "measure.caliper", 18)
        ]);

        var comparison = WorkflowPerformanceAnalyzer.Compare(before, after);
        var a = comparison.Nodes.Single(n => n.NodeId == "A");
        Assert.Equal(5, a.DeltaMs, 3);
        Assert.Equal(50, a.DeltaPct, 3);
        var b = comparison.Nodes.Single(n => n.NodeId == "B");
        Assert.Equal(-2, b.DeltaMs, 3);
    }

    [Fact]
    public void GpuAndCpuAreSplitByBackend()
    {
        var report = WorkflowPerformanceAnalyzer.Analyze(
        [
            new("A", "inference.detection", 12, Backend: "onnx"),
            new("B", "match.template", 8, Backend: "opencv")
        ]);

        var a = report.Nodes.Single(n => n.NodeId == "A");
        Assert.Equal(12, a.GpuMs, 3);
        Assert.Equal(0, a.CpuMs, 3);
        Assert.Equal(8, report.TotalCpuMs, 3);
        Assert.Equal(12, report.TotalGpuMs, 3);
    }

    [Fact]
    public void SamplesFromRunMapsNodeReportsAndImageOutputs()
    {
        var report = new NodeRunReport("n1", "image.flatFieldCorrect", true, 7.5,
            new Dictionary<string, object?>(),
            Outputs: new Dictionary<string, VisionValueSnapshot>
            {
                ["image"] = new("Image", "img"),
                ["mask"] = new("Image", "m"),
                ["count"] = new("Integer", "1")
            });
        var run = new WorkflowRunResult("r1", true, 7.5, false, 0, 0,
            [report], [], null);

        var samples = WorkflowPerformanceAnalyzer.SamplesFromRun(run);
        var sample = Assert.Single(samples);
        Assert.Equal("n1", sample.NodeId);
        Assert.Equal(7.5, sample.DurationMs, 3);
        Assert.Equal(2, sample.ImageCopies);
    }

    [Fact]
    public void Analyze_ComputesP95P99TimelineAndMemoryTrend()
    {
        // 19 个 10ms + 1 个 100ms：P95=10、P99=100；每个样本 +100B 内存。
        var samples = new List<NodeTimingSample>();
        for (var i = 0; i < 19; i++) samples.Add(new("A", "match.template", 10, 0, 100));
        samples.Add(new("A", "match.template", 100, 0, 100));

        var report = WorkflowPerformanceAnalyzer.Analyze(samples);

        var a = Assert.Single(report.Nodes);
        Assert.Equal(10, a.P95Ms, 3);
        Assert.Equal(100, a.P99Ms, 3);
        Assert.Equal(new[] { "A" }, report.Timeline!);
        var point = Assert.Single(report.MemoryTrend!);
        Assert.Equal("A", point.NodeId);
        Assert.Equal(100, point.AvgMemoryBytes, 3);
        Assert.Equal(100, point.CumulativeMemoryBytes, 3);
    }

    [Fact]
    public void Analyze_CycleTimeOverTargetEmitsCriticalSuggestion()
    {
        var report = WorkflowPerformanceAnalyzer.Analyze(
        [
            new("A", "match.template", 30),
            new("B", "measure.caliper", 30)
        ], cycleTargetMs: 50);

        Assert.True(report.CycleOverTarget);
        Assert.Equal(50, report.CycleTargetMs!.Value, 3);
        Assert.Contains(report.Suggestions!, s => s.Code == "cycle-over" && s.Severity == "critical");
    }

    [Fact]
    public void Analyze_EmitsBottleneckSuggestionForDominantNode()
    {
        var report = WorkflowPerformanceAnalyzer.Analyze(
        [
            new("A", "match.template", 40),
            new("B", "measure.caliper", 10),
            new("C", "plc.write", 10)
        ]);

        var suggestion = Assert.Single(report.Suggestions!, s => s.Code == "bottleneck");
        Assert.Equal("A", suggestion.NodeId);
        Assert.Contains("瓶颈", suggestion.Message);
    }

    [Fact]
    public void Analyze_ParallelLevelsGroupIndependentBranches()
    {
        var graph = new WorkflowDefinition("wf", "wf",
        [
            new NodeDefinition("A", "camera.acquire", null, null, null),
            new NodeDefinition("B", "match.template", null, null, null),
            new NodeDefinition("C", "measure.caliper", null, null, null),
            new NodeDefinition("D", "output.saveImage", null, null, null)
        ],
        [
            new EdgeDefinition("e1", "A", "image", "B", "image"),
            new EdgeDefinition("e2", "A", "image", "C", "image"),
            new EdgeDefinition("e3", "B", "image", "D", "image"),
            new EdgeDefinition("e4", "C", "image", "D", "image")
        ]);
        var report = WorkflowPerformanceAnalyzer.Analyze(
        [
            new("A", "camera.acquire", 10),
            new("B", "match.template", 20),
            new("C", "measure.caliper", 20),
            new("D", "output.saveImage", 5)
        ], graph);

        Assert.NotNull(report.ParallelLevels);
        Assert.Equal(3, report.ParallelLevels!.Count);
        Assert.Equal(new[] { "A" }, report.ParallelLevels[0]);
        Assert.Equal(new[] { "B", "C" }, report.ParallelLevels[1].OrderBy(x => x).ToArray());
        Assert.Equal(new[] { "D" }, report.ParallelLevels[2]);
    }
}