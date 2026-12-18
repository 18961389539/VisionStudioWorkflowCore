using VisionStudio.Engine;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 场景预设守卫：名字和取值必须落在目录范围内，且不能改写几何、模型契约或角度/尺度窗口。
/// </summary>
public sealed class ParameterPresetTests
{
    private static readonly string[] CoveredTypes =
    [
        "match.shape", "match.template",
        "inference.detection", "inference.classification", "inference.anomaly", "inference.segmentation",
        "inference.obb", "inference.pose", "inference.instanceSegmentation",
        "measure.caliper", "measure.caliperLine", "measure.caliperCircle", "measure.caliperWidth", "measure.caliperArray"
    ];

    [Fact]
    public void Presets_CoverTheParameterHeavyStableNodes()
    {
        Assert.Equal(
            CoveredTypes.OrderBy(type => type, StringComparer.Ordinal),
            ParameterPresetCatalog.Presets.Keys.OrderBy(type => type, StringComparer.Ordinal));
    }

    [Fact]
    public void PublishedCatalog_AttachesPresetsOnlyWhereDeclared()
    {
        foreach (var item in BuiltInNodeCatalog.Items)
        {
            if (ParameterPresetCatalog.Presets.TryGetValue(item.Type, out var presets))
                Assert.Same(presets, item.ParameterPresets);
            else
                Assert.Null(item.ParameterPresets);
        }
    }

    [Fact]
    public void ShapePresets_MovePyramidStepAndScoreTogether()
    {
        var presets = BuiltInNodeCatalog.Require("match.shape").ParameterPresets!;
        var speed = presets.Single(preset => preset.Id == "speed");
        var accuracy = presets.Single(preset => preset.Id == "accuracy");

        Assert.True(Number(speed, "pyramidLevels") > Number(accuracy, "pyramidLevels"));
        Assert.True(Number(speed, "angleStepDeg") > Number(accuracy, "angleStepDeg"));
        Assert.True(Number(speed, "minScore") > Number(accuracy, "minScore"));
        Assert.Equal("manual", speed.Values["parameterSource"]);
        Assert.Contains(presets, preset => preset.Id == "weak-contrast"
            && Number(preset, "minContrast") < 5
            && Equals(preset.Values["minContrast"], preset.Values["clutterContrast"]));
    }

    [Fact]
    public void CaliperPresets_IncludeAWeakContrastEdge()
    {
        foreach (var type in new[] { "measure.caliper", "measure.caliperLine", "measure.caliperCircle", "measure.caliperWidth", "measure.caliperArray" })
        {
            var presets = BuiltInNodeCatalog.Require(type).ParameterPresets!;
            var weak = presets.Single(preset => preset.Id == "weak-contrast");
            var normal = presets.Single(preset => preset.Id == "normal");
            var contrast = weak.Values.ContainsKey("minContrast") ? "minContrast" : "edgeThreshold";
            Assert.True(Number(weak, contrast) < Number(normal, contrast), $"{type} weak contrast is not below the normal edge.");
            Assert.True(Number(weak, "sampleWidth") > Number(normal, "sampleWidth"));
        }
    }

    private static double Number(ParameterPreset preset, string name) =>
        Convert.ToDouble(preset.Values[name]);
}
