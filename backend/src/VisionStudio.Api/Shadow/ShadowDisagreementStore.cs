using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Shadow;

public enum ShadowReviewStatus
{
    Pending = 0,
    Confirmed = 1,
    Rejected = 2
}

public sealed record ShadowDisagreementRecord(
    string DisagreementId,
    string ShadowSessionId,
    string StationId,
    string CycleId,
    string PrimaryRunId,
    string? FrameReference,
    string PrimaryDisposition,
    string ShadowDisposition,
    double PrimaryDurationMs,
    double ShadowDurationMs,
    DateTimeOffset CapturedAt,
    string? ShadowError = null,
    ShadowReviewStatus ReviewStatus = ShadowReviewStatus.Pending,
    string? HumanDisposition = null,
    string? ReviewedBy = null,
    DateTimeOffset? ReviewedAt = null,
    string? DefectCategory = null,
    string? ReviewNote = null,
    string? ImageRef = null);

public sealed record ReviewShadowDisagreementRequest(
    string HumanDisposition,
    string ReviewedBy,
    string? DefectCategory = null,
    string? ReviewNote = null,
    bool Confirm = true);

/// <summary>
/// 影子运行判定差异存储：
/// - 支持 SQLite 持久化，软件重启后不丢失差异样本与人工复核真值；
/// - 记录正式判定、候选判定、人工最终判定、复核人/时间、缺陷类别、复核说明与原始图像引用；
/// - 未人工确认或非 OK/NG 样本在复核数据集中标记为 UNLABELED，只有已确认样本才能进入正式验收数据集。
/// </summary>
public sealed class ShadowDisagreementStore
{
    private readonly SqliteMetadataDatabase? _database;
    private readonly ConcurrentQueue<ShadowDisagreementRecord> _records = new();
    private const int MaxRetainedRecords = 10_000;

    public ShadowDisagreementStore() : this(null) { }

    public ShadowDisagreementStore(SqliteMetadataDatabase? database)
    {
        _database = database;
        if (_database is not null)
        {
            EnsureSchema();
            LoadPersistedRecords();
        }
    }

    public void Record(ShadowDisagreementRecord item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var normalized = item with
        {
            ImageRef = string.IsNullOrWhiteSpace(item.ImageRef)
                ? (!string.IsNullOrWhiteSpace(item.PrimaryRunId) ? $"trace:{item.PrimaryRunId}" : item.FrameReference)
                : item.ImageRef
        };

        if (_database is not null)
            PersistRecord(normalized);

        _records.Enqueue(normalized);
        while (_records.Count > MaxRetainedRecords && _records.TryDequeue(out _)) { }
    }

    public ShadowDisagreementRecord ReviewDisagreement(string disagreementId, ReviewShadowDisagreementRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(disagreementId);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ReviewedBy))
            throw new ApiValidationException("ReviewedBy is required.");

        var normalizedDisposition = (request.HumanDisposition ?? string.Empty).Trim().ToUpperInvariant();
        if (request.Confirm && normalizedDisposition is not ("OK" or "NG" or "REVIEW"))
            throw new ApiValidationException("Confirmed HumanDisposition must be OK, NG, or REVIEW.");

        var nextStatus = request.Confirm ? ShadowReviewStatus.Confirmed : ShadowReviewStatus.Rejected;
        var reviewedAt = DateTimeOffset.UtcNow;

        var snapshot = _records.ToArray();
        ShadowDisagreementRecord? updated = null;
        while (_records.TryDequeue(out _)) { }
        foreach (var entry in snapshot)
        {
            if (string.Equals(entry.DisagreementId, disagreementId.Trim(), StringComparison.Ordinal))
            {
                updated = entry with
                {
                    ReviewStatus = nextStatus,
                    HumanDisposition = string.IsNullOrWhiteSpace(normalizedDisposition) ? entry.HumanDisposition : normalizedDisposition,
                    ReviewedBy = request.ReviewedBy.Trim(),
                    ReviewedAt = reviewedAt,
                    DefectCategory = string.IsNullOrWhiteSpace(request.DefectCategory) ? null : request.DefectCategory.Trim(),
                    ReviewNote = string.IsNullOrWhiteSpace(request.ReviewNote) ? null : request.ReviewNote.Trim()
                };
                _records.Enqueue(updated);
            }
            else
            {
                _records.Enqueue(entry);
            }
        }

        if (updated is null)
            throw new ApiNotFoundException($"Shadow disagreement '{disagreementId}' was not found.");

        if (_database is not null)
            PersistReview(updated);

        return updated;
    }

    public IReadOnlyList<ShadowDisagreementRecord> List(string? shadowSessionId = null, int take = 500)
    {
        if (_database is not null)
            return QueryFromSqlite(shadowSessionId, take);

        var query = _records.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(shadowSessionId))
            query = query.Where(x => string.Equals(x.ShadowSessionId, shadowSessionId.Trim(), StringComparison.Ordinal));
        return query.Reverse().Take(Math.Clamp(take, 1, 5000)).ToArray();
    }

    public void Clear(string? shadowSessionId = null)
    {
        if (_database is not null)
        {
            using var conn = _database.OpenConnection();
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(shadowSessionId))
            {
                cmd.CommandText = "DELETE FROM shadow_disagreements;";
            }
            else
            {
                cmd.CommandText = "DELETE FROM shadow_disagreements WHERE shadow_session_id = $sid;";
                cmd.Parameters.AddWithValue("$sid", shadowSessionId.Trim());
            }
            cmd.ExecuteNonQuery();
        }

        if (string.IsNullOrWhiteSpace(shadowSessionId))
        {
            while (_records.TryDequeue(out _)) { }
            return;
        }
        var remaining = _records
            .Where(x => !string.Equals(x.ShadowSessionId, shadowSessionId.Trim(), StringComparison.Ordinal))
            .ToArray();
        while (_records.TryDequeue(out _)) { }
        foreach (var item in remaining) _records.Enqueue(item);
    }

    public async Task<ValidationDatasetDetail> CreateReviewDatasetAsync(
        DatasetValidationStore datasets,
        string datasetName,
        string? shadowSessionId = null,
        CancellationToken ct = default,
        bool confirmedOnly = false)
    {
        var items = List(shadowSessionId, 5000);
        if (items.Count == 0)
            throw new ApiConflictException("当前没有判定不一致的影子样本，无需创建复核数据集。");

        var eligible = items
            .Where(x => !string.IsNullOrWhiteSpace(x.PrimaryRunId))
            .DistinctBy(x => x.PrimaryRunId);

        if (confirmedOnly)
        {
            eligible = eligible.Where(x =>
                x.ReviewStatus == ShadowReviewStatus.Confirmed &&
                x.HumanDisposition is "OK" or "NG");
        }

        var selected = eligible.ToArray();
        if (confirmedOnly && selected.Length == 0)
            throw new ApiConflictException("当前没有经过人工确认（OK/NG）的影子样本，无法创建正式验收数据集。");

        var created = await datasets.CreateDatasetAsync(
            new CreateValidationDatasetRequest(
                datasetName,
                confirmedOnly
                    ? $"Shadow Mode 人工确认验收数据集（共 {selected.Length} 条已确认真值）"
                    : $"Shadow Mode 判定差异复核数据集（共 {selected.Length} 条差异）"),
            ct);

        var inputs = selected
            .Select(x =>
            {
                var hasConfirmedLabel = x.ReviewStatus == ShadowReviewStatus.Confirmed && x.HumanDisposition is "OK" or "NG";
                var expected = hasConfirmedLabel ? x.HumanDisposition! : "UNLABELED";
                return new ValidationDatasetItemInput(
                    SourceKind: "TRACE",
                    SourceRef: x.PrimaryRunId,
                    ExpectedDisposition: expected,
                    Note: $"Shadow 差异：正式={x.PrimaryDisposition}, 候选={x.ShadowDisposition}, 人工={(x.HumanDisposition ?? "待标注")}"
                        + (string.IsNullOrWhiteSpace(x.DefectCategory) ? "" : $", 缺陷={x.DefectCategory}"));
            })
            .ToArray();

        if (inputs.Length == 0)
            return created;

        return await datasets.AddItemsAsync(created.Dataset.Id, new AddValidationDatasetItemsRequest(inputs), ct);
    }

    private void EnsureSchema()
    {
        using var conn = _database!.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS shadow_disagreements (
                disagreement_id TEXT PRIMARY KEY,
                shadow_session_id TEXT NOT NULL,
                station_id TEXT NOT NULL,
                cycle_id TEXT NOT NULL,
                primary_run_id TEXT NOT NULL,
                frame_reference TEXT NULL,
                primary_disposition TEXT NOT NULL,
                shadow_disposition TEXT NOT NULL,
                primary_duration_ms REAL NOT NULL,
                shadow_duration_ms REAL NOT NULL,
                captured_at TEXT NOT NULL,
                shadow_error TEXT NULL,
                review_status INTEGER NOT NULL DEFAULT 0,
                human_disposition TEXT NULL,
                reviewed_by TEXT NULL,
                reviewed_at TEXT NULL,
                defect_category TEXT NULL,
                review_note TEXT NULL,
                image_ref TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_shadow_disagreements_session ON shadow_disagreements(shadow_session_id, captured_at DESC);
            """;
        cmd.ExecuteNonQuery();
    }

    private void LoadPersistedRecords()
    {
        foreach (var item in QueryFromSqlite(null, MaxRetainedRecords).Reverse())
            _records.Enqueue(item);
    }

    private void PersistRecord(ShadowDisagreementRecord item)
    {
        using var conn = _database!.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO shadow_disagreements (
                disagreement_id, shadow_session_id, station_id, cycle_id, primary_run_id,
                frame_reference, primary_disposition, shadow_disposition,
                primary_duration_ms, shadow_duration_ms, captured_at, shadow_error,
                review_status, human_disposition, reviewed_by, reviewed_at,
                defect_category, review_note, image_ref
            ) VALUES (
                $id, $sid, $st, $cyc, $run,
                $fref, $pdisp, $sdisp,
                $pdur, $sdur, $cat, $serr,
                $rstat, $hdisp, $rby, $rat,
                $dcat, $rnote, $iref
            );
            """;
        cmd.Parameters.AddWithValue("$id", item.DisagreementId);
        cmd.Parameters.AddWithValue("$sid", item.ShadowSessionId);
        cmd.Parameters.AddWithValue("$st", item.StationId);
        cmd.Parameters.AddWithValue("$cyc", item.CycleId);
        cmd.Parameters.AddWithValue("$run", item.PrimaryRunId);
        cmd.Parameters.AddWithValue("$fref", (object?)item.FrameReference ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pdisp", item.PrimaryDisposition);
        cmd.Parameters.AddWithValue("$sdisp", item.ShadowDisposition);
        cmd.Parameters.AddWithValue("$pdur", item.PrimaryDurationMs);
        cmd.Parameters.AddWithValue("$sdur", item.ShadowDurationMs);
        cmd.Parameters.AddWithValue("$cat", item.CapturedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$serr", (object?)item.ShadowError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rstat", (int)item.ReviewStatus);
        cmd.Parameters.AddWithValue("$hdisp", (object?)item.HumanDisposition ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rby", (object?)item.ReviewedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rat", item.ReviewedAt.HasValue ? item.ReviewedAt.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$dcat", (object?)item.DefectCategory ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rnote", (object?)item.ReviewNote ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$iref", (object?)item.ImageRef ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private void PersistReview(ShadowDisagreementRecord item)
    {
        using var conn = _database!.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE shadow_disagreements
            SET review_status = $rstat,
                human_disposition = $hdisp,
                reviewed_by = $rby,
                reviewed_at = $rat,
                defect_category = $dcat,
                review_note = $rnote
            WHERE disagreement_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", item.DisagreementId);
        cmd.Parameters.AddWithValue("$rstat", (int)item.ReviewStatus);
        cmd.Parameters.AddWithValue("$hdisp", (object?)item.HumanDisposition ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rby", (object?)item.ReviewedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rat", item.ReviewedAt.HasValue ? item.ReviewedAt.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$dcat", (object?)item.DefectCategory ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rnote", (object?)item.ReviewNote ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private IReadOnlyList<ShadowDisagreementRecord> QueryFromSqlite(string? shadowSessionId, int take)
    {
        using var conn = _database!.OpenConnection();
        using var cmd = conn.CreateCommand();
        var limit = Math.Clamp(take, 1, 5000);
        if (string.IsNullOrWhiteSpace(shadowSessionId))
        {
            cmd.CommandText = """
                SELECT disagreement_id, shadow_session_id, station_id, cycle_id, primary_run_id,
                       frame_reference, primary_disposition, shadow_disposition,
                       primary_duration_ms, shadow_duration_ms, captured_at, shadow_error,
                       review_status, human_disposition, reviewed_by, reviewed_at,
                       defect_category, review_note, image_ref
                FROM shadow_disagreements
                ORDER BY rowid DESC
                LIMIT $limit;
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT disagreement_id, shadow_session_id, station_id, cycle_id, primary_run_id,
                       frame_reference, primary_disposition, shadow_disposition,
                       primary_duration_ms, shadow_duration_ms, captured_at, shadow_error,
                       review_status, human_disposition, reviewed_by, reviewed_at,
                       defect_category, review_note, image_ref
                FROM shadow_disagreements
                WHERE shadow_session_id = $sid
                ORDER BY rowid DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$sid", shadowSessionId.Trim());
        }
        cmd.Parameters.AddWithValue("$limit", limit);

        var results = new List<ShadowDisagreementRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new ShadowDisagreementRecord(
                DisagreementId: reader.GetString(0),
                ShadowSessionId: reader.GetString(1),
                StationId: reader.GetString(2),
                CycleId: reader.GetString(3),
                PrimaryRunId: reader.GetString(4),
                FrameReference: reader.IsDBNull(5) ? null : reader.GetString(5),
                PrimaryDisposition: reader.GetString(6),
                ShadowDisposition: reader.GetString(7),
                PrimaryDurationMs: reader.GetDouble(8),
                ShadowDurationMs: reader.GetDouble(9),
                CapturedAt: DateTimeOffset.Parse(reader.GetString(10)),
                ShadowError: reader.IsDBNull(11) ? null : reader.GetString(11),
                ReviewStatus: (ShadowReviewStatus)reader.GetInt32(12),
                HumanDisposition: reader.IsDBNull(13) ? null : reader.GetString(13),
                ReviewedBy: reader.IsDBNull(14) ? null : reader.GetString(14),
                ReviewedAt: reader.IsDBNull(15) ? null : DateTimeOffset.Parse(reader.GetString(15)),
                DefectCategory: reader.IsDBNull(16) ? null : reader.GetString(16),
                ReviewNote: reader.IsDBNull(17) ? null : reader.GetString(17),
                ImageRef: reader.IsDBNull(18) ? null : reader.GetString(18)));
        }
        return results;
    }
}
