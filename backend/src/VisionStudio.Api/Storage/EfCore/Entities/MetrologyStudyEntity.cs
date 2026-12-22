namespace VisionStudio.Api.Storage.EfCore.Entities;

/// <summary>计量试验记录（与迁移 45 的 metrology_studies 表一一对应）。</summary>
public sealed class MetrologyStudyEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string StudyType { get; set; } = string.Empty;
    public string AcquisitionMode { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string QualityGrade { get; set; } = string.Empty;
    public string ReasonCode { get; set; } = string.Empty;
    public double? ReferenceValue { get; set; }
    public double? Tolerance { get; set; }
    public double? LowerLimit { get; set; }
    public double? UpperLimit { get; set; }
    public double? AccuracyRequirement { get; set; }
    public string AccuracyClaim { get; set; } = string.Empty;
    public int SampleCount { get; set; }
    public string SamplesJson { get; set; } = string.Empty;
    public string ContextJson { get; set; } = string.Empty;
    public string StatisticsJson { get; set; } = string.Empty;
    public string EvidenceJson { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
}