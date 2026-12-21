using VisionStudio.Engine.Matching;

namespace VisionStudio.Engine.Tests;

public sealed class TemplateCreationAdvisorTests
{
    private static TemplateQualityInput Input(
        double stdDev = 40, double contrast = 0.8, double edgeDensity = 0.06,
        double entropy = 0.8, double uniqueness = 0.8, double symmetryRisk = 0.1,
        double backgroundLeakage = 0.1, bool borderTruncated = false,
        double blurScore = 0.1, double saturation = 0, int width = 200, int height = 200)
        => new(stdDev, 200, contrast, edgeDensity, entropy, uniqueness, symmetryRisk,
            backgroundLeakage, borderTruncated, blurScore, saturation, width, height);

    [Fact]
    public void GoodTemplateScoresHigh_WithNoHighSeverityIssues()
    {
        var report = TemplateCreationAdvisor.Evaluate(Input());
        Assert.True(report.OverallScore >= 70, $"score={report.OverallScore}");
        Assert.Contains(report.Grade, new[] { "A", "B" });
        Assert.DoesNotContain(report.Issues, issue => issue.Severity == "high");
        Assert.True(report.Recommendations.PyramidLevels >= 2);
    }

    [Fact]
    public void LowTextureTemplateIsFlagged_AndRecommendationsAreConservative()
    {
        var report = TemplateCreationAdvisor.Evaluate(Input(
            stdDev: 3, contrast: 0.05, edgeDensity: 0.005, entropy: 0.1, uniqueness: 0.2));
        var codes = report.Issues.Select(issue => issue.Code).ToArray();
        Assert.Contains("low-contrast", codes);
        Assert.Contains("insufficient-edges", codes);
        Assert.Contains("repeated-texture", codes);
        Assert.Equal("D", report.Grade);
        Assert.Equal(1, report.Recommendations.PyramidLevels);
        Assert.True(report.Recommendations.CandidateCount >= 3);
    }

    [Fact]
    public void SymmetricTemplateWarnsAndSuggestsMultipleCandidates()
    {
        var report = TemplateCreationAdvisor.Evaluate(Input(symmetryRisk: 0.95, uniqueness: 0.2));
        var codes = report.Issues.Select(issue => issue.Code).ToArray();
        Assert.Contains("too-symmetric", codes);
        Assert.Contains("repeated-texture", codes);
        Assert.Equal(5, report.Recommendations.CandidateCount);
        Assert.True(report.Recommendations.AngleStepDeg <= 0.5);
    }

    [Fact]
    public void BlurryOrSaturatedTemplateIsFlagged()
    {
        var report = TemplateCreationAdvisor.Evaluate(Input(blurScore: 0.85, saturation: 0.2));
        var codes = report.Issues.Select(issue => issue.Code).ToArray();
        Assert.Contains("blurry", codes);
        Assert.Contains("saturation", codes);
    }
}