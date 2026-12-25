namespace VisionStudio.Api;

public sealed partial class SqliteSchemaMigrationRunner
{
    private const string AlgorithmGovernanceSchemaSql = """
CREATE TABLE IF NOT EXISTS defect_threshold_versions (
    id TEXT NOT NULL PRIMARY KEY,
    recipe_id TEXT NOT NULL,
    node_id TEXT NULL,
    version INTEGER NOT NULL,
    threshold_json TEXT NOT NULL,
    author TEXT NOT NULL,
    note TEXT NULL,
    created_at TEXT NOT NULL,
    is_active INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS ix_defect_threshold_versions_recipe ON defect_threshold_versions(recipe_id, version);
CREATE INDEX IF NOT EXISTS ix_defect_threshold_versions_active ON defect_threshold_versions(is_active, created_at DESC);

CREATE TABLE IF NOT EXISTS defect_threshold_audits (
    id TEXT NOT NULL PRIMARY KEY,
    version_id TEXT NOT NULL,
    action TEXT NOT NULL,
    before_json TEXT NULL,
    after_json TEXT NULL,
    actor TEXT NOT NULL,
    timestamp TEXT NOT NULL,
    FOREIGN KEY(version_id) REFERENCES defect_threshold_versions(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS ix_defect_threshold_audits_version ON defect_threshold_audits(version_id, timestamp DESC);

CREATE TABLE IF NOT EXISTS defect_review_items (
    id TEXT NOT NULL PRIMARY KEY,
    sample_ref TEXT NOT NULL,
    image_path TEXT NULL,
    dataset_name TEXT NULL,
    confidence REAL NOT NULL,
    predicted_label TEXT NOT NULL,
    review_status TEXT NOT NULL DEFAULT 'Pending' CHECK(review_status IN ('Pending','ConfirmedDefect','FalsePositive')),
    reviewer TEXT NULL,
    reviewed_at TEXT NULL,
    fed_back_to_dataset INTEGER NOT NULL DEFAULT 0,
    note TEXT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_defect_review_items_status ON defect_review_items(review_status, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_defect_review_items_dataset ON defect_review_items(dataset_name);

CREATE TABLE IF NOT EXISTS ocr_template_versions (
    id TEXT NOT NULL PRIMARY KEY,
    template_name TEXT NOT NULL,
    version INTEGER NOT NULL,
    expected_text TEXT NULL,
    charset TEXT NULL,
    regex_pattern TEXT NULL,
    positional_pattern TEXT NULL,
    expected_positions_json TEXT NOT NULL DEFAULT '[]',
    min_char_confidence REAL NOT NULL DEFAULT 0.6,
    is_active INTEGER NOT NULL DEFAULT 0,
    author TEXT NOT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_ocr_template_versions_name ON ocr_template_versions(template_name, version);
CREATE INDEX IF NOT EXISTS ix_ocr_template_versions_active ON ocr_template_versions(is_active, created_at DESC);

CREATE TABLE IF NOT EXISTS onnx_model_versions (
    id TEXT NOT NULL PRIMARY KEY,
    package_id TEXT NOT NULL,
    model_name TEXT NOT NULL,
    version TEXT NOT NULL,
    expected_sha256 TEXT NOT NULL,
    actual_sha256 TEXT NULL,
    is_active INTEGER NOT NULL DEFAULT 0,
    is_tampered INTEGER NOT NULL DEFAULT 0,
    author TEXT NOT NULL,
    note TEXT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_onnx_model_versions_package ON onnx_model_versions(package_id, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_onnx_model_versions_active ON onnx_model_versions(model_name, is_active);

CREATE TABLE IF NOT EXISTS onnx_shadow_comparisons (
    id TEXT NOT NULL PRIMARY KEY,
    primary_model_id TEXT NOT NULL,
    shadow_model_id TEXT NOT NULL,
    sample_ref TEXT NOT NULL,
    primary_label TEXT NOT NULL,
    shadow_label TEXT NOT NULL,
    primary_confidence REAL NOT NULL,
    shadow_confidence REAL NOT NULL,
    agreed INTEGER NOT NULL,
    primary_latency_ms REAL NOT NULL,
    shadow_latency_ms REAL NOT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_onnx_shadow_comparisons_primary ON onnx_shadow_comparisons(primary_model_id, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_onnx_shadow_comparisons_agreed ON onnx_shadow_comparisons(agreed, created_at DESC);
""";

    private const string DefectGovernanceV2SchemaSql = """
CREATE TABLE IF NOT EXISTS defect_model_comparison_reports (
    id TEXT NOT NULL PRIMARY KEY,
    model_name TEXT NOT NULL,
    baseline_model_id TEXT NULL,
    baseline_version TEXT NULL,
    candidate_model_id TEXT NOT NULL,
    candidate_version TEXT NOT NULL,
    baseline_fpr REAL NOT NULL DEFAULT 0,
    candidate_fpr REAL NOT NULL DEFAULT 0,
    baseline_fnr REAL NOT NULL DEFAULT 0,
    candidate_fnr REAL NOT NULL DEFAULT 0,
    baseline_accuracy REAL NOT NULL DEFAULT 0,
    candidate_accuracy REAL NOT NULL DEFAULT 0,
    baseline_latency_ms REAL NOT NULL DEFAULT 0,
    candidate_latency_ms REAL NOT NULL DEFAULT 0,
    psi_drift REAL NULL,
    passed INTEGER NOT NULL DEFAULT 0,
    summary TEXT NOT NULL DEFAULT '',
    report_json TEXT NOT NULL DEFAULT '{}',
    generated_by TEXT NOT NULL DEFAULT 'system',
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_defect_model_comparison_candidate ON defect_model_comparison_reports(candidate_model_id, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_defect_model_comparison_model ON defect_model_comparison_reports(model_name, created_at DESC);
""";
}
