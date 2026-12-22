using System.Globalization;

namespace VisionStudio.Api.Metrology;

/// <summary>
/// 计量中心应用服务：创建试验时完成统计计算、采集证据校验与设备上下文补齐，再持久化。
/// 创建后不可修改样本（报告一旦出具即成为验收证据），需要重测就新建一次试验。
/// </summary>
public sealed class MetrologyStudyService(MetrologyStudyStore store)
{
    public async Task<MetrologyStudy> CreateAsync(MetrologyStudyRequest request, string? createdBy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var evaluation = MetrologyCalculator.Evaluate(request);
        var now = DateTimeOffset.UtcNow;
        var equipment = request.Equipment ?? new MetrologyEquipmentContext();
        if (string.IsNullOrWhiteSpace(equipment.SoftwareVersion))
        {
            equipment = equipment with
            {
                SoftwareVersion = typeof(MetrologyStudyService).Assembly.GetName().Version?.ToString()
                    ?? "unknown"
            };
        }

        var samples = (request.Samples ?? [])
            .OrderBy(sample => sample.Index)
            .Select(sample => sample with
            {
                Appraiser = Trim(sample.Appraiser),
                Part = Trim(sample.Part),
                Load = Trim(sample.Load),
                CaptureId = Trim(sample.CaptureId),
                ImageHash = Trim(sample.ImageHash)
            })
            .ToArray();

        var study = new MetrologyStudy(
            Guid.NewGuid().ToString("N"),
            request.Name.Trim(),
            request.StudyType,
            request.AcquisitionMode,
            evaluation.Status,
            evaluation.QualityGrade,
            evaluation.ReasonCode,
            request.ReferenceValue,
            request.Tolerance,
            request.LowerLimit,
            request.UpperLimit,
            request.AccuracyRequirement,
            evaluation.AccuracyClaim,
            samples.Length,
            samples,
            equipment,
            evaluation.Statistics,
            evaluation.Evidence,
            string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            string.IsNullOrWhiteSpace(createdBy) ? "unknown" : createdBy.Trim(),
            now,
            now);
        await store.CreateAsync(study, ct);
        return study;
    }

    public Task<IReadOnlyList<MetrologyStudySummary>> ListAsync(int limit, CancellationToken ct = default)
        => store.ListAsync(limit, ct);

    public Task<MetrologyStudy?> GetAsync(string id, CancellationToken ct = default) => store.GetAsync(id, ct);

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => store.DeleteAsync(id, ct);

    public static string ReportFileName(MetrologyStudy study, string extension)
        => $"metrology-{study.Id}-{study.CompletedAt.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.{extension}";

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}