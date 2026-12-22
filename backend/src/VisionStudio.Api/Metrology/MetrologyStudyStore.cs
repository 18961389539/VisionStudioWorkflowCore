using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using VisionStudio.Api.Storage.EfCore;

namespace VisionStudio.Api.Metrology;

/// <summary>
/// 计量试验持久化（SQLite）。样本与统计 JSON 一并保存，任何历史报告都可重算与复核。
/// 列表只读摘要列，避免把 1000+ 样本的记录整批拉进内存。
/// </summary>
public sealed class MetrologyStudyStore
{
    public const int MaxListLimit = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SqliteMetadataDatabase _database;

    public MetrologyStudyStore(IVisionStudioDbFactory dbFactory) : this(dbFactory.Database) { }

    public MetrologyStudyStore(SqliteMetadataDatabase database) => _database = database;

    public async Task CreateAsync(MetrologyStudy study, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(study);
        await using var connection = await _database.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
INSERT INTO metrology_studies
(id, name, study_type, acquisition_mode, status, quality_grade, reason_code,
 reference_value, tolerance, lower_limit, upper_limit, accuracy_requirement, accuracy_claim,
 sample_count, samples_json, context_json, statistics_json, evidence_json, notes, created_by, created_at, completed_at)
VALUES
($id, $name, $studyType, $acquisitionMode, $status, $qualityGrade, $reasonCode,
 $referenceValue, $tolerance, $lowerLimit, $upperLimit, $accuracyRequirement, $accuracyClaim,
 $sampleCount, $samplesJson, $contextJson, $statisticsJson, $evidenceJson, $notes, $createdBy, $createdAt, $completedAt);
""";
        command.Parameters.AddWithValue("$id", study.Id);
        command.Parameters.AddWithValue("$name", study.Name);
        command.Parameters.AddWithValue("$studyType", study.StudyType.ToString());
        command.Parameters.AddWithValue("$acquisitionMode", study.AcquisitionMode.ToString());
        command.Parameters.AddWithValue("$status", study.Status.ToString());
        command.Parameters.AddWithValue("$qualityGrade", study.QualityGrade);
        command.Parameters.AddWithValue("$reasonCode", study.ReasonCode);
        AddNullable(command, "$referenceValue", study.ReferenceValue);
        AddNullable(command, "$tolerance", study.Tolerance);
        AddNullable(command, "$lowerLimit", study.LowerLimit);
        AddNullable(command, "$upperLimit", study.UpperLimit);
        AddNullable(command, "$accuracyRequirement", study.AccuracyRequirement);
        command.Parameters.AddWithValue("$accuracyClaim", study.AccuracyClaim);
        command.Parameters.AddWithValue("$sampleCount", study.SampleCount);
        command.Parameters.AddWithValue("$samplesJson", JsonSerializer.Serialize(study.Samples, JsonOptions));
        command.Parameters.AddWithValue("$contextJson", JsonSerializer.Serialize(study.Equipment, JsonOptions));
        command.Parameters.AddWithValue("$statisticsJson", JsonSerializer.Serialize(study.Statistics, JsonOptions));
        command.Parameters.AddWithValue("$evidenceJson", JsonSerializer.Serialize(study.Evidence, JsonOptions));
        command.Parameters.AddWithValue("$notes", (object?)study.Notes ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdBy", study.CreatedBy);
        command.Parameters.AddWithValue("$createdAt", study.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$completedAt", study.CompletedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<MetrologyStudySummary>> ListAsync(int limit = 100, CancellationToken ct = default)
    {
        var effectiveLimit = Math.Clamp(limit, 1, MaxListLimit);
        await using var connection = await _database.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
SELECT id, name, study_type, acquisition_mode, status, quality_grade, reason_code, sample_count,
       statistics_json, created_at
FROM metrology_studies
ORDER BY created_at DESC, id DESC
LIMIT $limit;
""";
        command.Parameters.AddWithValue("$limit", effectiveLimit);
        var items = new List<MetrologyStudySummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var statisticsJson = reader.GetString(8);
            double? percentGrr = null;
            double? percentTolerance = null;
            try
            {
                var statistics = JsonSerializer.Deserialize<MetrologyStatistics>(statisticsJson, JsonOptions);
                percentGrr = statistics?.PercentGrr;
                percentTolerance = statistics?.PercentTolerance;
            }
            catch (JsonException)
            {
                // 历史脏数据不应让整个列表不可用；摘要显示空值，详情页仍可打开并暴露问题。
            }
            items.Add(new MetrologyStudySummary(
                reader.GetString(0), reader.GetString(1),
                ParseEnum(reader.GetString(2), MetrologyStudyType.Repeatability),
                ParseEnum(reader.GetString(3), MetrologyAcquisitionMode.FixedImageRepeat),
                ParseEnum(reader.GetString(4), MetrologyStudyStatus.Invalid),
                reader.GetString(5), reader.GetString(6), reader.GetInt32(7), percentGrr, percentTolerance,
                DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }
        return items;
    }

    public async Task<MetrologyStudy?> GetAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        await using var connection = await _database.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
SELECT id, name, study_type, acquisition_mode, status, quality_grade, reason_code,
       reference_value, tolerance, lower_limit, upper_limit, accuracy_requirement, accuracy_claim,
       sample_count, samples_json, context_json, statistics_json, evidence_json, notes, created_by, created_at, completed_at
FROM metrology_studies WHERE id = $id;
""";
        command.Parameters.AddWithValue("$id", id.Trim());
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return ReadStudy(reader);
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        await using var connection = await _database.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM metrology_studies WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.Trim());
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    private static MetrologyStudy ReadStudy(SqliteDataReader reader)
    {
        var samples = Deserialize<IReadOnlyList<MetrologySample>>(reader.GetString(14)) ?? [];
        var equipment = Deserialize<MetrologyEquipmentContext>(reader.GetString(15)) ?? new MetrologyEquipmentContext();
        var statistics = Deserialize<MetrologyStatistics>(reader.GetString(16))
            ?? new MetrologyStatistics(0, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
        var evidence = Deserialize<MetrologyEvidence>(reader.GetString(17))
            ?? new MetrologyEvidence(0, 0, false, "Unknown", "历史记录缺少采集证据。");
        return new MetrologyStudy(
            reader.GetString(0), reader.GetString(1),
            ParseEnum(reader.GetString(2), MetrologyStudyType.Repeatability),
            ParseEnum(reader.GetString(3), MetrologyAcquisitionMode.FixedImageRepeat),
            ParseEnum(reader.GetString(4), MetrologyStudyStatus.Invalid),
            reader.GetString(5), reader.GetString(6),
            ReadNullableDouble(reader, 7), ReadNullableDouble(reader, 8), ReadNullableDouble(reader, 9),
            ReadNullableDouble(reader, 10), ReadNullableDouble(reader, 11), reader.GetString(12),
            reader.GetInt32(13), samples, equipment, statistics, evidence,
            reader.IsDBNull(18) ? null : reader.GetString(18), reader.GetString(19),
            DateTimeOffset.Parse(reader.GetString(20), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            DateTimeOffset.Parse(reader.GetString(21), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static T ParseEnum<T>(string value, T fallback) where T : struct, Enum
        => Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : fallback;

    private static double? ReadNullableDouble(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

    private static void AddNullable(SqliteCommand command, string name, double? value)
        => command.Parameters.AddWithValue(name, value is { } number ? number : DBNull.Value);
}