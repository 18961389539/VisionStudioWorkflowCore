using System.IO.Compression;
using VisionStudio.Api.Metrology;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 计量中心验收核心：1000 次连续测量、固定图像 vs 真实采集、精度不承诺、报告与 Excel 导出。
/// </summary>
public sealed class MetrologyCalculatorTests
{
    private static MetrologySample[] ThousandSamples(bool withCapture)
        => Enumerable.Range(0, 1000)
            .Select(index => new MetrologySample(
                index, 10 + (index % 5 - 2) * 0.002,
                CaptureId: withCapture ? $"capture-{index:D4}" : null,
                ImageHash: withCapture ? $"hash-{index:D4}" : "fixed-image-hash"))
            .ToArray();

    private static MetrologyStudyRequest RepeatabilityRequest(
        MetrologySample[] samples, MetrologyAcquisitionMode mode = MetrologyAcquisitionMode.LiveReacquire,
        double? accuracyRequirement = 0.05)
        => new("标准件重复测量", MetrologyStudyType.Repeatability, mode, samples,
            ReferenceValue: 10, Tolerance: 0.1, AccuracyRequirement: accuracyRequirement,
            Equipment: new MetrologyEquipmentContext(
                StationId: "ST-01", CameraId: "cam-1", CameraModel: "Basler acA2440",
                LensModel: "f=16mm", CalibrationId: "cal-1", CalibrationVersion: 3, CalibrationStatus: "Valid",
                JobId: "job-1", RecipeVersion: 7, WorkflowHash: "wf-hash",
                AlgorithmBackend: "managed", AlgorithmVersion: "1.0.0", SoftwareVersion: "0.63.0"));

    [Fact]
    public void Repeatability_1000LiveSamples_CalculatesMeanSdRangeBias()
    {
        var result = MetrologyCalculator.Evaluate(RepeatabilityRequest(ThousandSamples(withCapture: true)));

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.Equal("Pass", result.QualityGrade);
        Assert.Equal("accuracyMet", result.ReasonCode);
        Assert.Equal(1000, result.Statistics.SampleCount);
        Assert.Equal(10d, result.Statistics.Mean, 6);
        Assert.Equal(0.008d, result.Statistics.Range, 6);
        Assert.Equal(0d, result.Statistics.Bias!.Value, 6);
        Assert.True(result.Statistics.StandardDeviation > 0);
        Assert.Equal("Proven", result.Evidence.Status);
        Assert.Equal("Assessed", result.AccuracyClaim);
    }

    [Fact]
    public void FixedImageRepeat_IsNeverPresentedAsFullMeasurementSystemAcceptance()
    {
        var result = MetrologyCalculator.Evaluate(
            RepeatabilityRequest(ThousandSamples(withCapture: false), MetrologyAcquisitionMode.FixedImageRepeat));

        Assert.Equal("Uncertain", result.QualityGrade);
        Assert.Equal("fixedImageOnly", result.ReasonCode);
        Assert.Equal("FixedImageOnly", result.Evidence.Status);
        Assert.Equal("NotAssessed", result.AccuracyClaim);
        Assert.Contains("算法重复性", result.Evidence.Message);
    }

    [Fact]
    public void LiveReacquire_WithoutCaptureEvidence_IsInvalid()
    {
        var result = MetrologyCalculator.Evaluate(
            RepeatabilityRequest(ThousandSamples(withCapture: false), MetrologyAcquisitionMode.LiveReacquire));

        Assert.Equal(MetrologyStudyStatus.Invalid, result.Status);
        Assert.Equal("Invalid", result.QualityGrade);
        Assert.Equal("acquisitionEvidenceMissing", result.ReasonCode);
    }

    [Fact]
    public void LiveReacquire_WithDuplicatedCaptureIds_IsInvalid()
    {
        var samples = ThousandSamples(withCapture: true)
            .Select(sample => sample with { CaptureId = "same-capture" })
            .ToArray();
        var result = MetrologyCalculator.Evaluate(RepeatabilityRequest(samples, MetrologyAcquisitionMode.LiveReacquire));

        Assert.Equal(MetrologyStudyStatus.Invalid, result.Status);
        Assert.Equal("acquisitionEvidenceInsufficient", result.ReasonCode);
    }

    [Fact]
    public void Repeatability_WithoutCustomerAccuracyRequirement_DoesNotClaimPrecision()
    {
        var result = MetrologyCalculator.Evaluate(
            RepeatabilityRequest(ThousandSamples(withCapture: true), accuracyRequirement: null));

        Assert.Equal("Uncertain", result.QualityGrade);
        Assert.Equal("accuracyRequirementMissing", result.ReasonCode);
        Assert.Equal("NotAssessed", result.AccuracyClaim);
    }

    [Fact]
    public void GageRr_ComputesAnovaAndAcceptsTightSystem()
    {
        var samples = new List<MetrologySample>();
        var index = 0;
        foreach (var part in new[] { ("P1", 10d), ("P2", 20d), ("P3", 30d) })
        foreach (var appraiser in new[] { "A", "B" })
        for (var trial = 1; trial <= 3; trial++)
        {
            var offset = appraiser == "A" ? 0 : 0.001;
            var sampleIndex = index++;
            samples.Add(new MetrologySample(sampleIndex, part.Item2 + offset + (trial - 2) * 0.002,
                Appraiser: appraiser, Part: part.Item1, Trial: trial,
                CaptureId: $"grr-cap-{sampleIndex}", ImageHash: $"grr-hash-{sampleIndex}"));
        }

        var request = new MetrologyStudyRequest("多人员GR&R", MetrologyStudyType.GageRr,
            MetrologyAcquisitionMode.LiveReacquire, samples, Tolerance: 0.2);
        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.NotNull(result.Statistics.PercentGrr);
        Assert.True(result.Statistics.PercentGrr < 10, $"PercentGrr={result.Statistics.PercentGrr}");
        Assert.Equal("Pass", result.QualityGrade);
        Assert.Equal("grrAcceptable", result.ReasonCode);
    }

    [Fact]
    public void Report_ContainsEquipmentContextAndNoBlanketAccuracyClaim()
    {
        var request = RepeatabilityRequest(ThousandSamples(withCapture: true), accuracyRequirement: null);
        var result = MetrologyCalculator.Evaluate(request);
        var study = new MetrologyStudy("study-1", request.Name, request.StudyType, request.AcquisitionMode,
            result.Status, result.QualityGrade, result.ReasonCode, request.ReferenceValue, request.Tolerance,
            request.LowerLimit, request.UpperLimit, request.AccuracyRequirement, result.AccuracyClaim,
            request.Samples.Count, request.Samples, request.Equipment!, result.Statistics, result.Evidence,
            null, "tester", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        var markdown = MetrologyReportBuilder.BuildMarkdown(study);
        var html = MetrologyReportBuilder.BuildHtml(study);

        Assert.Contains("Basler acA2440", markdown);
        Assert.Contains("CalibrationVersion: 3", markdown);
        Assert.Contains("AlgorithmVersion: 1.0.0", markdown);
        Assert.Contains("不承诺绝对精度", markdown);
        Assert.Contains("Basler acA2440", html);
        Assert.Contains("NotAssessed", html);
        Assert.Contains("未提供", html);
    }

    [Fact]
    public void ExcelExport_ProducesValidWorkbookWithSummaryAndSamples()
    {
        var request = RepeatabilityRequest(ThousandSamples(withCapture: true));
        var result = MetrologyCalculator.Evaluate(request);
        var study = new MetrologyStudy("study-1", request.Name, request.StudyType, request.AcquisitionMode,
            result.Status, result.QualityGrade, result.ReasonCode, request.ReferenceValue, request.Tolerance,
            request.LowerLimit, request.UpperLimit, request.AccuracyRequirement, result.AccuracyClaim,
            request.Samples.Count, request.Samples, request.Equipment!, result.Statistics, result.Evidence,
            null, "tester", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        var bytes = MetrologyExcelExporter.Build(study);

        Assert.True(bytes.Length > 1000);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.NotNull(archive.GetEntry("xl/workbook.xml"));
        Assert.NotNull(archive.GetEntry("xl/worksheets/sheet1.xml"));
        Assert.NotNull(archive.GetEntry("xl/worksheets/sheet2.xml"));
    }
}