namespace VisionStudio.Api;

public sealed partial class SqliteSchemaMigrationRunner
{
    /// <summary>
    /// v45：计量中心（2026-12）。保存一键测量能力验证的完整证据：试验类型、采集方式、
    /// 逐样本数据、设备上下文与统计结论。报告可随时从原始样本重算，不依赖前端缓存。
    /// </summary>
    private const string MetrologySchemaSql = """
CREATE TABLE IF NOT EXISTS metrology_studies (
    id TEXT NOT NULL PRIMARY KEY,
    name TEXT NOT NULL,
    study_type TEXT NOT NULL,
    acquisition_mode TEXT NOT NULL,
    status TEXT NOT NULL,
    quality_grade TEXT NOT NULL,
    reason_code TEXT NOT NULL,
    reference_value REAL NULL,
    tolerance REAL NULL,
    lower_limit REAL NULL,
    upper_limit REAL NULL,
    accuracy_requirement REAL NULL,
    accuracy_claim TEXT NOT NULL,
    sample_count INTEGER NOT NULL,
    samples_json TEXT NOT NULL,
    context_json TEXT NOT NULL,
    statistics_json TEXT NOT NULL,
    evidence_json TEXT NOT NULL,
    notes TEXT NULL,
    created_by TEXT NOT NULL,
    created_at TEXT NOT NULL,
    completed_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_metrology_studies_created_at ON metrology_studies(created_at DESC);
CREATE INDEX IF NOT EXISTS ix_metrology_studies_type_created ON metrology_studies(study_type, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_metrology_studies_grade_created ON metrology_studies(quality_grade, created_at DESC);
""";
}