using VisionStudio.Api.Metrology;

namespace VisionStudio.Api.Tests;

/// <summary>计量试验必须从 SQLite 完整往返：样本、设备上下文、统计结论都可重算。</summary>
public sealed class MetrologyStudyStoreTests
{
    [Fact]
    public async Task Study_RoundTripsThroughSqliteAndCanBeDeleted()
    {
        using var env = new TempWebHostEnvironment();
        var database = new SqliteMetadataDatabase(env);
        await database.EnsureInitializedAsync();
        var service = new MetrologyStudyService(new MetrologyStudyStore(database));

        var samples = Enumerable.Range(0, 30)
            .Select(index => new MetrologySample(index, 20.000 + (index % 3 - 1) * 0.001,
                CaptureId: $"cap-{index}", ImageHash: $"hash-{index}"))
            .ToArray();
        var request = new MetrologyStudyRequest(
            "孔径验收", MetrologyStudyType.Repeatability, MetrologyAcquisitionMode.LiveReacquire, samples,
            ReferenceValue: 20, Tolerance: 0.05, AccuracyRequirement: 0.02,
            Equipment: new MetrologyEquipmentContext(CameraId: "cam-1", CameraModel: "Hikrobot MV-CA050",
                CalibrationId: "cal-9", CalibrationVersion: 2, CalibrationStatus: "Valid",
                JobId: "job-9", RecipeVersion: 4, AlgorithmVersion: "2.1"));

        var created = await service.CreateAsync(request, "qa-user");
        var loaded = await service.GetAsync(created.Id);

        Assert.NotNull(loaded);
        Assert.Equal("qa-user", loaded!.CreatedBy);
        Assert.Equal(30, loaded.SampleCount);
        Assert.Equal("Hikrobot MV-CA050", loaded.Equipment.CameraModel);
        Assert.Equal("cap-0", loaded.Samples[0].CaptureId);
        Assert.Equal(created.Statistics.Mean, loaded.Statistics.Mean);
        Assert.Equal("Pass", loaded.QualityGrade);

        var list = await service.ListAsync(10);
        Assert.Single(list);
        Assert.Equal("孔径验收", list[0].Name);

        Assert.True(await service.DeleteAsync(created.Id));
        Assert.Null(await service.GetAsync(created.Id));
    }
}