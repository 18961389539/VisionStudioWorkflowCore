namespace VisionStudio.Api;

public sealed partial class SqliteSchemaMigrationRunner
{
    /// <summary>
    /// 工位交接班备注（2026-12-11）：此前只存在操作员 kiosk 的 localStorage，换班换设备即丢失，
    /// 工程师也看不到。改为按工位持久化，保留最近记录；写入人、班次与时间随行保存，供交接与审计核对。
    /// </summary>
    private const string OperatorHandoffNoteSchemaSql = """
CREATE TABLE IF NOT EXISTS operator_handoff_notes (
    id TEXT NOT NULL PRIMARY KEY,
    station_id TEXT NOT NULL,
    note TEXT NOT NULL,
    shift TEXT NULL,
    created_by TEXT NOT NULL,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_operator_handoff_notes_station_created_at
    ON operator_handoff_notes(station_id, created_at DESC);
""";
}
