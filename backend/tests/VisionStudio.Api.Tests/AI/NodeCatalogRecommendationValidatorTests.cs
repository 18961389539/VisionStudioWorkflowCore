using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.Api.AI;

namespace VisionStudio.Api.Tests.AI;

public sealed class NodeCatalogRecommendationValidatorTests
{
    [Theory]
    [InlineData("image.whiteBalance", "blueGainMax", "1.2")]
    [InlineData("image.whiteBalance", "blueGainMin", "0.85")]
    [InlineData("color.classify", "deltaETolerance", "3.5")]
    [InlineData("image.whiteBalance", "redGainMax", "1.2")]
    [InlineData("image.whiteBalance", "redGainMin", "0.85")]
    [InlineData("image.stitch", "blendWidth", "64")]
    [InlineData("image.stitch", "featureThreshold", "0.02")]
    [InlineData("image.stitch", "maxReprojError", "1.5")]
    [InlineData("image.stitch", "overlapRatio", "0.35")]
    [InlineData("region.morphology", "closeIterations", "2")]
    [InlineData("region.morphology", "kernelSize", "5")]
    [InlineData("region.morphology", "openIterations", "2")]
    [InlineData("region.morphology", "smoothSigma", "1.2")]
    [InlineData("defect.scratch", "maxLength", "120")]
    [InlineData("defect.scratch", "minContrast", "12")]
    [InlineData("measure.planeFit3d", "filterRadius", "2.0")]
    [InlineData("measure.planeFit3d", "icpDistanceThreshold", "0.5")]
    [InlineData("measure.planeFit3d", "regularizationWeight", "0.1")]
    public void UnmatchedAdvisorParameters_AreBlockedAsFieldReference(string nodeType, string parameter, string suggestedValue)
    {
        var input = new[]
        {
            new NodeDiagnosisRecommendation(parameter, "1", suggestedValue, "advisor suggestion", 0.8, "Medium")
        };

        var result = NodeCatalogRecommendationValidator.ClassifyAndValidate(nodeType, input);

        var rec = Assert.Single(result);
        Assert.Equal(AiRecommendationActionKinds.FieldReference, rec.ActionKind);
        Assert.False(rec.CanOneClickApply);
        Assert.False(string.IsNullOrWhiteSpace(rec.ValidationNote));
    }

    [Fact]
    public void ValidCatalogParameters_PassAndAreDirectApply_WhileCanvasAndViolationsAreBlocked()
    {
        var input = new[]
        {
            new NodeDiagnosisRecommendation("minContrast", "8", "5", "lower threshold", 0.85, "Medium"),
            new NodeDiagnosisRecommendation("caliperCount", "72", "144", "more calipers", 0.9, "Low"),
            new NodeDiagnosisRecommendation("caliperCount", "72", "9999", "out of max range", 0.5, "Low"),
            new NodeDiagnosisRecommendation("acceptanceMetric", "all", "invalid_enum", "bad enum", 0.5, "Low"),
            new NodeDiagnosisRecommendation("roi", "full", "adjusted", "adjust ROI", 0.8, "Low")
        };

        var result = NodeCatalogRecommendationValidator.ClassifyAndValidate("measure.caliperCircle", input);

        Assert.Equal(AiRecommendationActionKinds.DirectApply, result[0].ActionKind);
        Assert.True(result[0].CanOneClickApply);

        Assert.Equal(AiRecommendationActionKinds.DirectApply, result[1].ActionKind);
        Assert.True(result[1].CanOneClickApply);

        Assert.Equal(AiRecommendationActionKinds.FieldReference, result[2].ActionKind);
        Assert.False(result[2].CanOneClickApply);

        Assert.Equal(AiRecommendationActionKinds.FieldReference, result[3].ActionKind);
        Assert.False(result[3].CanOneClickApply);

        Assert.Equal(AiRecommendationActionKinds.CanvasManual, result[4].ActionKind);
        Assert.False(result[4].CanOneClickApply);
    }

    [Fact]
    public void VisibleWhenDependency_BlocksOneClickApply_WhenConditionIsNotMet()
    {
        // value.number 中 min 仅在 enforceBounds == "true" 时有效
        var disabledParams = new Dictionary<string, JsonElement>
        {
            ["enforceBounds"] = JsonSerializer.SerializeToElement(false)
        };
        var input = new[]
        {
            new NodeDiagnosisRecommendation("min", "0", "10", "tune min bound", 0.8, "Low")
        };

        var blocked = NodeCatalogRecommendationValidator.ClassifyAndValidate("value.number", input, disabledParams);
        Assert.Equal(AiRecommendationActionKinds.FieldReference, blocked[0].ActionKind);
        Assert.False(blocked[0].CanOneClickApply);
        Assert.Contains("依赖条件", blocked[0].ValidationNote);

        var enabledParams = new Dictionary<string, JsonElement>
        {
            ["enforceBounds"] = JsonSerializer.SerializeToElement(true)
        };
        var allowed = NodeCatalogRecommendationValidator.ClassifyAndValidate("value.number", input, enabledParams);
        Assert.Equal(AiRecommendationActionKinds.DirectApply, allowed[0].ActionKind);
        Assert.True(allowed[0].CanOneClickApply);
    }
}
