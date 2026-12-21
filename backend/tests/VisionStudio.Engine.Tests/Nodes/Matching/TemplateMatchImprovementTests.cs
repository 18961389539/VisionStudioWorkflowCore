using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// match.template 改进（2026-12-18）：显式 ZNCC/NCC/SQDIFF 评分与范围方向、亮度/对比度鲁棒性、
/// 边缘模板、亚像素参数、候选分数差/峰值比/退化响应、模板方差与低纹理策略、遮挡估计、
/// 匹配区域/有效重叠、scoreMap 有效范围。
/// </summary>
public sealed class TemplateMatchImprovementTests
{
    [Fact]
    public async Task ScoringModes_ReportRangeDirectionAndLinearIlluminationRobustness()
    {
        using var template = TexturedTemplate();
        using var scene = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(30));
        PasteLinear(scene, template, 55, 60, gain: 1.15, offset: 15);

        foreach (var method in new[] { "zncc", "ccoeff-normed", "ncc", "sqdiff" })
        {
            var result = await Run(scene, template, $$"""{"method":"{{method}}","minScore":0.3,"angleRangeDeg":0,"angleStepDeg":5}""");
            Assert.True(result.Outputs["found"].Require<bool>("found"), $"{method}: {result.Outputs["diagnostics"].Require<string>("diagnostics")}");
            Assert.Equal(0d, result.Outputs["scoreRangeMin"].Require<double>("scoreRangeMin"), 6);
            Assert.Equal(1d, result.Outputs["scoreRangeMax"].Require<double>("scoreRangeMax"), 6);
            Assert.Equal("higher-is-better", result.Outputs["scoreDirection"].Require<string>("scoreDirection"));
            var score = result.Outputs["score"].Require<double>("score");
            Assert.InRange(score, 0, 1);
            var expectedMode = method switch
            {
                "ncc" => "ncc",
                "sqdiff" => "sqdiff",
                _ => "zncc"
            };
            Assert.Equal(expectedMode, result.Outputs["scoringMode"].Require<string>("scoringMode"));
            var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
            Assert.Equal(0d, diagnostics.GetProperty("scoreRangeMin").GetDouble(), 6);
            Assert.Equal(1d, diagnostics.GetProperty("scoreRangeMax").GetDouble(), 6);
            Assert.Equal("higher-is-better", diagnostics.GetProperty("scoreDirection").GetString());
            Assert.Equal(expectedMode, diagnostics.GetProperty("extra").GetProperty("scoringMode").GetString());
            Assert.True(diagnostics.GetProperty("scoreSemantics").GetString()!.Length > 20);
        }

        // ZNCC 对线性亮度/对比度变化应保持高相关（无假峰、位置正确）。
        var zncc = await Run(scene, template, """{"method":"zncc","minScore":0.7,"angleRangeDeg":0}""");
        Assert.True(zncc.Outputs["found"].Require<bool>("found"));
        Assert.InRange(zncc.Outputs["score"].Require<double>("score"), 0.85, 1.0);
    }

    [Fact]
    public async Task ZeroVarianceTemplate_DowngradeRejectsAndErrorPolicyThrows()
    {
        using var solid = new Mat(24, 24, MatType.CV_8UC1, Scalar.All(128));
        using var scene = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(40));
        Cv2.Rectangle(scene, new Rect(30, 30, 50, 50), Scalar.All(128), -1);

        var downgraded = await Run(scene, solid, """{"minScore":0.2,"angleRangeDeg":0}""");
        Assert.False(downgraded.Outputs["found"].Require<bool>("found"));
        Assert.Equal("template-variance-zero", downgraded.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(0d, downgraded.Outputs["score"].Require<double>("score"), 6);
        Assert.Equal(0d, downgraded.Outputs["templateVariance"].Require<double>("templateVariance"), 6);
        Assert.Equal(1d, downgraded.Outputs["validMaskRatio"].Require<double>("validMaskRatio"), 6);
        Assert.True(downgraded.Outputs.ContainsKey("degenerateResponseCount"));
        Assert.Equal(0d, downgraded.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 6);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(scene, solid, """{"minScore":0.2,"angleRangeDeg":0,"lowTexturePolicy":"error"}"""));
        Assert.Contains("variance", error.Message, StringComparison.OrdinalIgnoreCase);

        var allowed = await Run(scene, solid, """{"minScore":0.2,"angleRangeDeg":0,"lowTexturePolicy":"allow"}""");
        var allowedDiagnostics = JsonDocument.Parse(allowed.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("allow", allowedDiagnostics.GetProperty("parameters").GetProperty("lowTexturePolicy").GetString());
        Assert.Equal("allowed", allowed.Summary["degenerateTemplateAction"]);
    }

    [Fact]
    public async Task LowTexturePenalty_DowngradesScoreBelowAllow()
    {
        using var lowContrast = LowContrastTemplate();
        using var scene = new Mat(140, 140, MatType.CV_8UC1, Scalar.All(100));
        Paste(scene, lowContrast, 45, 50);

        var allow = await Run(scene, lowContrast, """{"minScore":0.001,"angleRangeDeg":0,"minTemplateVariance":500,"lowTexturePolicy":"allow"}""");
        var downgrade = await Run(scene, lowContrast, """{"minScore":0.001,"angleRangeDeg":0,"minTemplateVariance":500,"lowTexturePolicy":"downgrade"}""");
        Assert.True(allow.Outputs["found"].Require<bool>("found"), allow.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(downgrade.Outputs["found"].Require<bool>("found"), downgrade.Outputs["diagnostics"].Require<string>("diagnostics"));
        var variance = allow.Outputs["templateVariance"].Require<double>("templateVariance");
        Assert.InRange(variance, 1e-6, 500);
        Assert.True(downgrade.Outputs["score"].Require<double>("score") < allow.Outputs["score"].Require<double>("score") - 1e-6);
        var diagnostics = JsonDocument.Parse(downgrade.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        var penalty = diagnostics.GetProperty("extra").GetProperty("texturePenaltyFactor").GetDouble();
        Assert.InRange(penalty, variance / 500 - 1e-6, variance / 500 + 1e-6);
    }

    [Fact]
    public async Task EdgeTemplate_MatchesUnderContrastChangeAndReportsMode()
    {
        using var template = TexturedTemplate();
        using var scene = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(30));
        PasteLinear(scene, template, 55, 60, gain: 1.35, offset: 25);

        var edge = await Run(scene, template, """{"templateMode":"edge","edgeLowThreshold":10,"edgeHighThreshold":30,"minScore":0.1,"angleRangeDeg":0}""");
        Assert.True(edge.Outputs["found"].Require<bool>("found"), edge.Outputs["diagnostics"].Require<string>("diagnostics"));
        var diagnostics = JsonDocument.Parse(edge.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("edge", diagnostics.GetProperty("extra").GetProperty("templateMode").GetString());
        Assert.InRange(edge.Outputs["score"].Require<double>("score"), 0, 1);

        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(scene, template, """{"templateMode":"edge","edgeLowThreshold":200,"edgeHighThreshold":50}"""));
        Assert.Contains("edgeLowThreshold", invalid.Message);
    }

    [Fact]
    public async Task SubpixelAndCandidateMetrics_ReportGapPeakRatioAndRegion()
    {
        using var template = TexturedTemplate();
        using var scene = new Mat(180, 180, MatType.CV_8UC1, Scalar.All(30));
        Paste(scene, template, 40, 50);
        Paste(scene, template, 110, 100);

        var withSubpixel = await Run(scene, template,
            """{"minScore":0.5,"angleRangeDeg":0,"maxTargets":3,"subpixel":true,"duplicateOverlapThreshold":0.3}""");
        Assert.True(withSubpixel.Outputs["found"].Require<bool>("found"));
        Assert.Equal("jlvision-find_ncc_model", withSubpixel.Outputs["subpixelMethod"].Require<string>("subpixelMethod"));
        Assert.True(withSubpixel.Outputs["scoreGap"].Require<double>("scoreGap") >= 0);
        Assert.True(withSubpixel.Outputs["peakToSecondPeakRatio"].Require<double>("peakToSecondPeakRatio") >= 0);
        Assert.True(withSubpixel.Outputs["degenerateResponseCount"].Require<long>("degenerateResponseCount") >= 0);
        Assert.True(withSubpixel.Outputs["matchRegionArea"].Require<double>("matchRegionArea") > 0);
        Assert.InRange(withSubpixel.Outputs["validOverlapRatio"].Require<double>("validOverlapRatio"), 0, 1);
        Assert.True(withSubpixel.Outputs["validOverlapRatio"].Require<double>("validOverlapRatio") > 0.99);
        Assert.Equal(0d, withSubpixel.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 3);

        var withoutSubpixel = await Run(scene, template, """{"minScore":0.5,"angleRangeDeg":0,"subpixel":false}""");
        Assert.True(withoutSubpixel.Outputs["found"].Require<bool>("found"));
        Assert.Equal("none", withoutSubpixel.Outputs["subpixelMethod"].Require<string>("subpixelMethod"));
    }

    [Fact]
    public async Task OcclusionEstimate_ReportsPartialCoverageAndThresholdValidation()
    {
        using var template = TexturedTemplate();
        using var cleanScene = new Mat(140, 140, MatType.CV_8UC1, Scalar.All(30));
        Paste(cleanScene, template, 50, 50);
        var clean = await Run(cleanScene, template, """{"minScore":0.2,"angleRangeDeg":0,"occlusionThreshold":25}""");
        Assert.True(clean.Outputs["found"].Require<bool>("found"));
        Assert.InRange(clean.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 0, 0.02);

        using var occludedScene = new Mat(140, 140, MatType.CV_8UC1, Scalar.All(30));
        Paste(occludedScene, template, 50, 50);
        Cv2.Rectangle(occludedScene, new Rect(70, 50, 20, template.Height), Scalar.All(225), -1);
        var occluded = await Run(occludedScene, template, """{"minScore":0.05,"angleRangeDeg":0,"occlusionThreshold":25}""");
        Assert.True(occluded.Outputs["found"].Require<bool>("found"), occluded.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.InRange(occluded.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 0.35, 0.65);
        var diagnostics = JsonDocument.Parse(occluded.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.True(diagnostics.GetProperty("capabilities").GetProperty("occlusionRatio").GetBoolean());
        Assert.Contains("residual", diagnostics.GetProperty("occlusionRatioSemantics").GetString()!, StringComparison.OrdinalIgnoreCase);

        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(cleanScene, template, """{"occlusionThreshold":300}"""));
        Assert.Contains("occlusionThreshold", invalid.Message);
    }

    [Fact]
    public async Task ScoreMap_ReportsValidRangeAndScoringMode()
    {
        using var template = TexturedTemplate();
        using var scene = new Mat(120, 130, MatType.CV_8UC1, Scalar.All(30));
        Paste(scene, template, 35, 40);

        foreach (var method in new[] { "zncc", "ncc", "sqdiff" })
        {
            var result = await Run(scene, template,
                $$"""{"method":"{{method}}","minScore":0.1,"angleRangeDeg":0,"emitScoreMap":true,"scoreMapAngleMode":"zero"}""");
            var validWidth = scene.Width - template.Width + 1;
            var validHeight = scene.Height - template.Height + 1;
            Assert.Equal(validWidth, result.Outputs["scoreMapValidWidth"].Require<long>("scoreMapValidWidth"));
            Assert.Equal(validHeight, result.Outputs["scoreMapValidHeight"].Require<long>("scoreMapValidHeight"));
            var min = result.Outputs["scoreMapValidMin"].Require<double>("scoreMapValidMin");
            var max = result.Outputs["scoreMapValidMax"].Require<double>("scoreMapValidMax");
            Assert.InRange(min, 0, 1);
            Assert.InRange(max, 0, 1);
            Assert.True(max >= min);
            var mode = Convert.ToString(result.Summary["scoreMapMode"]) ?? string.Empty;
            var expectedTag = method switch
            {
                "ncc" => "ccorr-normed",
                "sqdiff" => "sqdiff-normed",
                _ => "ccoeff-normed"
            };
            Assert.Contains(expectedTag, mode);
        }
    }

    // ---------------------------------------------------------------- 辅助

    private static async Task<NodeExecutorResult> Run(Mat scene, Mat template, string json)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(scene.Clone())),
            ["template"] = VisionValue.Image(VisionImage.Own(template.Clone()))
        };
        try
        {
            return await new TemplateMatchNode().ExecuteAsync(
                new NodeExecutionContext(inputs),
                new NodeDefinition("n1", "match.template", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)),
                CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as VisionImage)?.Dispose();
        }
    }

    private static Mat TexturedTemplate()
    {
        var mat = new Mat(40, 40, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < mat.Height; y++)
        {
            for (var x = 0; x < mat.Width; x++)
            {
                var value = 100 + 35 * Math.Sin(x / 4.0) + 30 * Math.Cos(y / 3.0)
                    + (((x / 5) + (y / 5)) % 2 == 0 ? 20 : -20);
                mat.Set(y, x, (byte)Math.Clamp(Math.Round(value), 40, 170));
            }
        }
        return mat;
    }

    private static Mat LowContrastTemplate()
    {
        var mat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < mat.Height; y++)
        {
            for (var x = 0; x < mat.Width; x++)
            {
                var value = 100 + 3 * Math.Sin(x / 2.5) + 2.5 * Math.Cos(y / 2.0);
                mat.Set(y, x, (byte)Math.Clamp(Math.Round(value), 80, 120));
            }
        }
        return mat;
    }

    private static void Paste(Mat scene, Mat patch, int x, int y)
    {
        using var area = new Mat(scene, new Rect(x, y, patch.Width, patch.Height));
        patch.CopyTo(area);
    }

    private static void PasteLinear(Mat scene, Mat patch, int x, int y, double gain, double offset)
    {
        for (var row = 0; row < patch.Height; row++)
        {
            for (var column = 0; column < patch.Width; column++)
            {
                var value = gain * patch.At<byte>(row, column) + offset;
                scene.Set(y + row, x + column, (byte)Math.Clamp(Math.Round(value), 0, 255));
            }
        }
    }
}
