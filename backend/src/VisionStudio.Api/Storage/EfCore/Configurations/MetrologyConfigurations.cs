using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Storage.EfCore.Configurations;

/// <summary>迁移 45 metrology_studies 的 EF 映射；列名/索引必须与手写迁移保持一致。</summary>
internal sealed class MetrologyStudyConfiguration : IEntityTypeConfiguration<MetrologyStudyEntity>
{
    public void Configure(EntityTypeBuilder<MetrologyStudyEntity> b)
    {
        b.ToTable("metrology_studies");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.Name).HasColumnName("name");
        b.Property(x => x.StudyType).HasColumnName("study_type");
        b.Property(x => x.AcquisitionMode).HasColumnName("acquisition_mode");
        b.Property(x => x.Status).HasColumnName("status");
        b.Property(x => x.QualityGrade).HasColumnName("quality_grade");
        b.Property(x => x.ReasonCode).HasColumnName("reason_code");
        b.Property(x => x.ReferenceValue).HasColumnName("reference_value");
        b.Property(x => x.Tolerance).HasColumnName("tolerance");
        b.Property(x => x.LowerLimit).HasColumnName("lower_limit");
        b.Property(x => x.UpperLimit).HasColumnName("upper_limit");
        b.Property(x => x.AccuracyRequirement).HasColumnName("accuracy_requirement");
        b.Property(x => x.AccuracyClaim).HasColumnName("accuracy_claim");
        b.Property(x => x.SampleCount).HasColumnName("sample_count");
        b.Property(x => x.SamplesJson).HasColumnName("samples_json");
        b.Property(x => x.ContextJson).HasColumnName("context_json");
        b.Property(x => x.StatisticsJson).HasColumnName("statistics_json");
        b.Property(x => x.EvidenceJson).HasColumnName("evidence_json");
        b.Property(x => x.Notes).HasColumnName("notes");
        b.Property(x => x.CreatedBy).HasColumnName("created_by");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.CompletedAt).HasColumnName("completed_at");

        b.HasIndex(x => x.CreatedAt)
            .HasDatabaseName("ix_metrology_studies_created_at")
            .IsDescending(true);
        b.HasIndex(x => new { x.StudyType, x.CreatedAt })
            .HasDatabaseName("ix_metrology_studies_type_created")
            .IsDescending(false, true);
        b.HasIndex(x => new { x.QualityGrade, x.CreatedAt })
            .HasDatabaseName("ix_metrology_studies_grade_created")
            .IsDescending(false, true);
    }
}