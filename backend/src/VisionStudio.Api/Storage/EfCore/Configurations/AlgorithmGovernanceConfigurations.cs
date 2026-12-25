using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Storage.EfCore.Configurations;

internal sealed class DefectThresholdVersionConfiguration : IEntityTypeConfiguration<DefectThresholdVersionEntity>
{
    public void Configure(EntityTypeBuilder<DefectThresholdVersionEntity> b)
    {
        b.ToTable("defect_threshold_versions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.RecipeId).HasColumnName("recipe_id");
        b.Property(x => x.NodeId).HasColumnName("node_id");
        b.Property(x => x.Version).HasColumnName("version");
        b.Property(x => x.ThresholdJson).HasColumnName("threshold_json");
        b.Property(x => x.Author).HasColumnName("author");
        b.Property(x => x.Note).HasColumnName("note");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.IsActive).HasColumnName("is_active").HasConversion<int>().HasDefaultValue(false);

        b.HasIndex(x => new { x.RecipeId, x.Version }).HasDatabaseName("ix_defect_threshold_versions_recipe");
        b.HasIndex(x => new { x.IsActive, x.CreatedAt }).HasDatabaseName("ix_defect_threshold_versions_active").IsDescending(false, true);
    }
}

internal sealed class DefectThresholdAuditConfiguration : IEntityTypeConfiguration<DefectThresholdAuditEntity>
{
    public void Configure(EntityTypeBuilder<DefectThresholdAuditEntity> b)
    {
        b.ToTable("defect_threshold_audits");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.VersionId).HasColumnName("version_id");
        b.Property(x => x.Action).HasColumnName("action");
        b.Property(x => x.BeforeJson).HasColumnName("before_json");
        b.Property(x => x.AfterJson).HasColumnName("after_json");
        b.Property(x => x.Actor).HasColumnName("actor");
        b.Property(x => x.Timestamp).HasColumnName("timestamp");
        b.Property(x => x.ApprovalId).HasColumnName("approval_id");
        b.Property(x => x.ApprovedBy).HasColumnName("approved_by");
        b.Property(x => x.ApprovalReason).HasColumnName("approval_reason");

        b.HasOne<DefectThresholdVersionEntity>()
            .WithMany()
            .HasForeignKey(x => x.VersionId)
            .OnDelete(DeleteBehavior.Cascade);

        b.HasIndex(x => new { x.VersionId, x.Timestamp }).HasDatabaseName("ix_defect_threshold_audits_version").IsDescending(false, true);
    }
}

internal sealed class DefectReviewItemConfiguration : IEntityTypeConfiguration<DefectReviewItemEntity>
{
    public void Configure(EntityTypeBuilder<DefectReviewItemEntity> b)
    {
        b.ToTable("defect_review_items", table =>
        {
            table.HasCheckConstraint("ck_defect_review_items_status", "review_status IN ('Pending','ConfirmedDefect','FalsePositive')");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.SampleRef).HasColumnName("sample_ref");
        b.Property(x => x.ImagePath).HasColumnName("image_path");
        b.Property(x => x.DatasetName).HasColumnName("dataset_name");
        b.Property(x => x.Confidence).HasColumnName("confidence");
        b.Property(x => x.PredictedLabel).HasColumnName("predicted_label");
        b.Property(x => x.ReviewStatus).HasColumnName("review_status").HasDefaultValue("Pending");
        b.Property(x => x.ReviewResult).HasColumnName("review_result");
        b.Property(x => x.Reviewer).HasColumnName("reviewer");
        b.Property(x => x.ReviewedAt).HasColumnName("reviewed_at");
        b.Property(x => x.FedBackToDataset).HasColumnName("fed_back_to_dataset").HasConversion<int>().HasDefaultValue(false);
        b.Property(x => x.Note).HasColumnName("note");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.SampleSource).HasColumnName("sample_source");
        b.Property(x => x.ModelVersion).HasColumnName("model_version");
        b.Property(x => x.ThresholdVersion).HasColumnName("threshold_version");
        b.Property(x => x.TrainingSetVersion).HasColumnName("training_set_version");
        b.Property(x => x.DefectType).HasColumnName("defect_type");
        b.Property(x => x.HardSample).HasColumnName("hard_sample").HasConversion<int>().HasDefaultValue(false);
        b.Property(x => x.EvidenceJson).HasColumnName("evidence_json");

        b.HasIndex(x => new { x.ReviewStatus, x.CreatedAt }).HasDatabaseName("ix_defect_review_items_status").IsDescending(false, true);
        b.HasIndex(x => x.DatasetName).HasDatabaseName("ix_defect_review_items_dataset");
    }
}

internal sealed class OcrTemplateVersionConfiguration : IEntityTypeConfiguration<OcrTemplateVersionEntity>
{
    public void Configure(EntityTypeBuilder<OcrTemplateVersionEntity> b)
    {
        b.ToTable("ocr_template_versions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.TemplateName).HasColumnName("template_name");
        b.Property(x => x.Version).HasColumnName("version");
        b.Property(x => x.ExpectedText).HasColumnName("expected_text");
        b.Property(x => x.Charset).HasColumnName("charset");
        b.Property(x => x.RegexPattern).HasColumnName("regex_pattern");
        b.Property(x => x.PositionalPattern).HasColumnName("positional_pattern");
        b.Property(x => x.ExpectedPositionsJson).HasColumnName("expected_positions_json").HasDefaultValue("[]");
        b.Property(x => x.MinCharConfidence).HasColumnName("min_char_confidence").HasDefaultValueSql("0.6");
        b.Property(x => x.IsActive).HasColumnName("is_active").HasConversion<int>().HasDefaultValue(false);
        b.Property(x => x.Author).HasColumnName("author");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");

        b.HasIndex(x => new { x.TemplateName, x.Version }).HasDatabaseName("ix_ocr_template_versions_name");
        b.HasIndex(x => new { x.IsActive, x.CreatedAt }).HasDatabaseName("ix_ocr_template_versions_active").IsDescending(false, true);
    }
}

internal sealed class OnnxModelVersionConfiguration : IEntityTypeConfiguration<OnnxModelVersionEntity>
{
    public void Configure(EntityTypeBuilder<OnnxModelVersionEntity> b)
    {
        b.ToTable("onnx_model_versions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.PackageId).HasColumnName("package_id");
        b.Property(x => x.ModelName).HasColumnName("model_name");
        b.Property(x => x.Version).HasColumnName("version");
        b.Property(x => x.ExpectedSha256).HasColumnName("expected_sha256");
        b.Property(x => x.ActualSha256).HasColumnName("actual_sha256");
        b.Property(x => x.IsActive).HasColumnName("is_active").HasConversion<int>().HasDefaultValue(false);
        b.Property(x => x.IsTampered).HasColumnName("is_tampered").HasConversion<int>().HasDefaultValue(false);
        b.Property(x => x.Author).HasColumnName("author");
        b.Property(x => x.Note).HasColumnName("note");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.TrainingSetVersion).HasColumnName("training_set_version");
        b.Property(x => x.SampleSource).HasColumnName("sample_source");
        b.Property(x => x.PromotionStatus).HasColumnName("promotion_status").HasDefaultValue("Candidate");

        b.HasIndex(x => new { x.PackageId, x.CreatedAt }).HasDatabaseName("ix_onnx_model_versions_package").IsDescending(false, true);
        b.HasIndex(x => new { x.ModelName, x.IsActive }).HasDatabaseName("ix_onnx_model_versions_active");
    }
}

internal sealed class OnnxShadowComparisonConfiguration : IEntityTypeConfiguration<OnnxShadowComparisonEntity>
{
    public void Configure(EntityTypeBuilder<OnnxShadowComparisonEntity> b)
    {
        b.ToTable("onnx_shadow_comparisons");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.PrimaryModelId).HasColumnName("primary_model_id");
        b.Property(x => x.ShadowModelId).HasColumnName("shadow_model_id");
        b.Property(x => x.SampleRef).HasColumnName("sample_ref");
        b.Property(x => x.PrimaryLabel).HasColumnName("primary_label");
        b.Property(x => x.ShadowLabel).HasColumnName("shadow_label");
        b.Property(x => x.PrimaryConfidence).HasColumnName("primary_confidence");
        b.Property(x => x.ShadowConfidence).HasColumnName("shadow_confidence");
        b.Property(x => x.Agreed).HasColumnName("agreed").HasConversion<int>();
        b.Property(x => x.PrimaryLatencyMs).HasColumnName("primary_latency_ms");
        b.Property(x => x.ShadowLatencyMs).HasColumnName("shadow_latency_ms");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");

        b.HasIndex(x => new { x.PrimaryModelId, x.CreatedAt }).HasDatabaseName("ix_onnx_shadow_comparisons_primary").IsDescending(false, true);
        b.HasIndex(x => new { x.Agreed, x.CreatedAt }).HasDatabaseName("ix_onnx_shadow_comparisons_agreed").IsDescending(false, true);
    }
}

internal sealed class DefectModelComparisonReportConfiguration : IEntityTypeConfiguration<DefectModelComparisonReportEntity>
{
    public void Configure(EntityTypeBuilder<DefectModelComparisonReportEntity> b)
    {
        b.ToTable("defect_model_comparison_reports");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.ModelName).HasColumnName("model_name");
        b.Property(x => x.BaselineModelId).HasColumnName("baseline_model_id");
        b.Property(x => x.BaselineVersion).HasColumnName("baseline_version");
        b.Property(x => x.CandidateModelId).HasColumnName("candidate_model_id");
        b.Property(x => x.CandidateVersion).HasColumnName("candidate_version");
        b.Property(x => x.BaselineFalsePositiveRate).HasColumnName("baseline_fpr").HasDefaultValueSql("0");
        b.Property(x => x.CandidateFalsePositiveRate).HasColumnName("candidate_fpr").HasDefaultValueSql("0");
        b.Property(x => x.BaselineFalseNegativeRate).HasColumnName("baseline_fnr").HasDefaultValueSql("0");
        b.Property(x => x.CandidateFalseNegativeRate).HasColumnName("candidate_fnr").HasDefaultValueSql("0");
        b.Property(x => x.BaselineAccuracy).HasColumnName("baseline_accuracy").HasDefaultValueSql("0");
        b.Property(x => x.CandidateAccuracy).HasColumnName("candidate_accuracy").HasDefaultValueSql("0");
        b.Property(x => x.BaselineLatencyMs).HasColumnName("baseline_latency_ms").HasDefaultValueSql("0");
        b.Property(x => x.CandidateLatencyMs).HasColumnName("candidate_latency_ms").HasDefaultValueSql("0");
        b.Property(x => x.PsiDrift).HasColumnName("psi_drift");
        b.Property(x => x.Passed).HasColumnName("passed").HasConversion<int>().HasDefaultValue(false);
        b.Property(x => x.Summary).HasColumnName("summary").HasDefaultValue(string.Empty);
        b.Property(x => x.ReportJson).HasColumnName("report_json").HasDefaultValue("{}");
        b.Property(x => x.GeneratedBy).HasColumnName("generated_by").HasDefaultValue("system");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");

        b.HasIndex(x => new { x.CandidateModelId, x.CreatedAt }).HasDatabaseName("ix_defect_model_comparison_candidate").IsDescending(false, true);
        b.HasIndex(x => new { x.ModelName, x.CreatedAt }).HasDatabaseName("ix_defect_model_comparison_model").IsDescending(false, true);
    }
}
