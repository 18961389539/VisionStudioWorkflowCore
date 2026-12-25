namespace VisionStudio.Api.Storage.EfCore.Entities;

public sealed class DefectThresholdVersionEntity
{
    public string Id { get; set; } = string.Empty;
    public string RecipeId { get; set; } = string.Empty;
    public string? NodeId { get; set; }
    public int Version { get; set; }
    public string ThresholdJson { get; set; } = "{}";
    public string Author { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsActive { get; set; }
}

public sealed class DefectThresholdAuditEntity
{
    public string Id { get; set; } = string.Empty;
    public string VersionId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string? BeforeJson { get; set; }
    public string? AfterJson { get; set; }
    public string Actor { get; set; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; }
}

public sealed class DefectReviewItemEntity
{
    public string Id { get; set; } = string.Empty;
    public string SampleRef { get; set; } = string.Empty;
    public string? ImagePath { get; set; }
    public string? DatasetName { get; set; }
    public double Confidence { get; set; }
    public string PredictedLabel { get; set; } = string.Empty;
    public string ReviewStatus { get; set; } = "Pending";
    public string? Reviewer { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public bool FedBackToDataset { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class OcrTemplateVersionEntity
{
    public string Id { get; set; } = string.Empty;
    public string TemplateName { get; set; } = string.Empty;
    public int Version { get; set; }
    public string? ExpectedText { get; set; }
    public string? Charset { get; set; }
    public string? RegexPattern { get; set; }
    public string? PositionalPattern { get; set; }
    public string ExpectedPositionsJson { get; set; } = "[]";
    public double MinCharConfidence { get; set; } = 0.6;
    public bool IsActive { get; set; }
    public string Author { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class OnnxModelVersionEntity
{
    public string Id { get; set; } = string.Empty;
    public string PackageId { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string ExpectedSha256 { get; set; } = string.Empty;
    public string? ActualSha256 { get; set; }
    public bool IsActive { get; set; }
    public bool IsTampered { get; set; }
    public string Author { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class OnnxShadowComparisonEntity
{
    public string Id { get; set; } = string.Empty;
    public string PrimaryModelId { get; set; } = string.Empty;
    public string ShadowModelId { get; set; } = string.Empty;
    public string SampleRef { get; set; } = string.Empty;
    public string PrimaryLabel { get; set; } = string.Empty;
    public string ShadowLabel { get; set; } = string.Empty;
    public double PrimaryConfidence { get; set; }
    public double ShadowConfidence { get; set; }
    public bool Agreed { get; set; }
    public double PrimaryLatencyMs { get; set; }
    public double ShadowLatencyMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
