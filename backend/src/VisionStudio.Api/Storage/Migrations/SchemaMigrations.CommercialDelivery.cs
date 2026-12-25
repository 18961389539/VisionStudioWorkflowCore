namespace VisionStudio.Api;

public sealed partial class SqliteSchemaMigrationRunner
{
    private const string CommercialDeliverySchemaSql = """
CREATE TABLE IF NOT EXISTS license_records (
    id TEXT PRIMARY KEY,
    license_id TEXT NOT NULL,
    customer TEXT NOT NULL,
    tier TEXT NOT NULL,
    issued_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    thumbprint TEXT NULL,
    is_active INTEGER NOT NULL DEFAULT 0,
    manifest_json TEXT NOT NULL,
    imported_at TEXT NOT NULL,
    imported_by TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_license_records_active ON license_records(is_active, imported_at DESC);

CREATE TABLE IF NOT EXISTS license_revocations (
    license_id TEXT PRIMARY KEY,
    revoked_at TEXT NOT NULL,
    reason TEXT NOT NULL,
    crl_id TEXT NOT NULL,
    imported_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS license_audit_logs (
    seq INTEGER PRIMARY KEY AUTOINCREMENT,
    event_type TEXT NOT NULL,
    license_id TEXT NULL,
    outcome TEXT NOT NULL,
    actor TEXT NOT NULL,
    detail TEXT NOT NULL,
    target TEXT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_license_audit_logs_created_at ON license_audit_logs(created_at DESC, seq DESC);

CREATE TABLE IF NOT EXISTS engineering_templates (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    description TEXT NOT NULL,
    category TEXT NOT NULL,
    latest_version INTEGER NOT NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    created_by TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS engineering_template_versions (
    template_id TEXT NOT NULL,
    version INTEGER NOT NULL,
    template_hash TEXT NOT NULL,
    workflow_json TEXT NOT NULL,
    parameters_schema_json TEXT NOT NULL,
    default_parameters_json TEXT NOT NULL,
    device_slots_json TEXT NOT NULL,
    environment_requirements_json TEXT NOT NULL,
    note TEXT NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT NOT NULL,
    PRIMARY KEY (template_id, version),
    FOREIGN KEY (template_id) REFERENCES engineering_templates(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS ix_engineering_template_versions_created ON engineering_template_versions(template_id, version DESC);

CREATE TABLE IF NOT EXISTS engineering_project_snapshots (
    snapshot_id TEXT PRIMARY KEY,
    job_id TEXT NOT NULL,
    template_id TEXT NULL,
    template_version INTEGER NULL,
    station_id TEXT NOT NULL,
    previous_job_version INTEGER NULL,
    restored_job_version INTEGER NULL,
    workflow_json TEXT NOT NULL,
    parameter_values_json TEXT NOT NULL,
    device_overrides_json TEXT NOT NULL,
    note TEXT NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_engineering_project_snapshots_job ON engineering_project_snapshots(job_id, created_at DESC);
""";
}
