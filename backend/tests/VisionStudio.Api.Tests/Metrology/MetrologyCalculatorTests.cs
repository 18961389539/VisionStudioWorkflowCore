using System.Globalization;
using System.IO.Compression;
using System.Text;
using VisionStudio.Api.Metrology;
using VisionStudio.Engine.Measurements;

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

    private static MetrologyStudy ToStudy(MetrologyStudyRequest request, MetrologyEvaluation result)
        => new("study-test", request.Name, request.StudyType, request.AcquisitionMode, result.Status, result.QualityGrade,
            result.ReasonCode, request.ReferenceValue, request.Tolerance, request.LowerLimit, request.UpperLimit,
            request.AccuracyRequirement, result.AccuracyClaim, request.Samples.Count, request.Samples,
            request.Equipment ?? new MetrologyEquipmentContext(), result.Statistics, result.Evidence, request.Notes,
            "tester", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static MetrologySample[] LinearSamples()
    {
        var data = new (double Reference, double Measured)[]
        {
            (10, 10.03), (10, 10.05), (10, 10.04),
            (20, 20.16), (20, 20.18), (20, 20.17),
            (30, 30.27), (30, 30.29), (30, 30.28)
        };
        return data.Select((item, index) => new MetrologySample(
            index, item.Measured, Reference: item.Reference,
            CaptureId: $"lin-cap-{index}", ImageHash: $"lin-hash-{index}")).ToArray();
    }

    [Fact]
    public void Stability_TwelveNumericPeriods_AreOrderedNumericallyNotLexically()
    {
        // 8.1：按 Ordinal 排序会得到 1,10,11,12,2,3…；按数值周期编号必须得到 1,2,…,12。
        var lexicalOrder = new[] { "1", "10", "11", "12", "2", "3", "4", "5", "6", "7", "8", "9" };
        var samples = new List<MetrologySample>();
        var index = 0;
        foreach (var period in lexicalOrder)
        {
            var level = int.Parse(period, CultureInfo.InvariantCulture);
            foreach (var repeat in Enumerable.Range(0, 3))
            {
                samples.Add(new MetrologySample(index, 10 + level * 0.1 + (repeat - 1) * 0.0001,
                    Load: period, CaptureId: $"stab-{index}", ImageHash: $"stab-hash-{index}"));
                index++;
            }
        }
        var request = new MetrologyStudyRequest("12 周期稳定性", MetrologyStudyType.Stability,
            MetrologyAcquisitionMode.LiveReacquire, samples, Unit: "mm");

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.Equal("numeric", result.Statistics.OrderingBasis);
        Assert.Equal(Enumerable.Range(1, 12).Select(number => number.ToString(CultureInfo.InvariantCulture)),
            result.Statistics.PeriodOrder);
        // 子组均值 10.1,10.2,…,11.2 → 每周期 +0.1 的线性趋势，按字符串序会得到错误斜率。
        Assert.Equal(0.1, result.Statistics.Slope!.Value, 6);
        Assert.Equal(0, result.Statistics.OutOfControlSubgroups);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.Xbar);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.Range);
        var xbar = result.Statistics.Charts!.Single(chart => chart.Key == MetrologyCharts.Xbar);
        Assert.Equal(new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12" },
            xbar.Series![0].Points.Select(point => point.Label));
    }

    [Fact]
    public void Stability_MeasuredAtOrderingTakesPriorityOverKeys()
    {
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var samples = new List<MetrologySample>();
        var index = 0;
        // 输入键序 a,b,c 对应测量值递减；真实采集时间 c<b<a，按时间应得到 +0.5/周期的上升趋势。
        var plan = new[] { ("a", 11.0, 3), ("b", 10.5, 2), ("c", 10.0, 1) };
        foreach (var (key, mean, hour) in plan)
        {
            foreach (var repeat in Enumerable.Range(0, 3))
            {
                samples.Add(new MetrologySample(index, mean + (repeat - 1) * 0.0001,
                    Load: key, CaptureId: $"time-{index}", ImageHash: $"time-hash-{index}",
                    MeasuredAt: baseTime.AddHours(hour).AddMinutes(repeat)));
                index++;
            }
        }
        var request = new MetrologyStudyRequest("时间排序稳定性", MetrologyStudyType.Stability,
            MetrologyAcquisitionMode.LiveReacquire, samples);

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.Equal("measuredAt", result.Statistics.OrderingBasis);
        Assert.Equal(new[] { "c", "b", "a" }, result.Statistics.PeriodOrder);
        Assert.Equal(0.5, result.Statistics.Slope!.Value, 6);
    }

    [Fact]
    public void Stability_ExplicitPeriodOrderIsUsedForNonNumericKeys()
    {
        var samples = new List<MetrologySample>();
        var index = 0;
        foreach (var (key, mean) in new[] { ("baseline", 11.0), ("warm", 10.5), ("cool", 10.0) })
        {
            foreach (var repeat in Enumerable.Range(0, 3))
            {
                samples.Add(new MetrologySample(index, mean + (repeat - 1) * 0.0001,
                    Load: key, CaptureId: $"explicit-{index}", ImageHash: $"explicit-hash-{index}"));
                index++;
            }
        }
        var request = new MetrologyStudyRequest("显式顺序稳定性", MetrologyStudyType.Stability,
            MetrologyAcquisitionMode.LiveReacquire, samples, PeriodOrder: ["cool", "warm", "baseline"]);

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal("explicit", result.Statistics.OrderingBasis);
        Assert.Equal(new[] { "cool", "warm", "baseline" }, result.Statistics.PeriodOrder);
        Assert.Equal(0.5, result.Statistics.Slope!.Value, 6);
    }

    [Fact]
    public void Linearity_IdenticalReferences_IsExplicitlyRejectedAsInvalid()
    {
        var samples = Enumerable.Range(0, 6)
            .Select(index => new MetrologySample(index, 10 + index * 0.01, Reference: 10,
                CaptureId: $"same-ref-{index}", ImageHash: $"same-ref-hash-{index}"))
            .ToArray();
        var request = new MetrologyStudyRequest("退化线性试验", MetrologyStudyType.Linearity,
            MetrologyAcquisitionMode.LiveReacquire, samples, Unit: "mm");

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Invalid, result.Status);
        Assert.Equal("Invalid", result.QualityGrade);
        Assert.Equal("referenceDegenerate", result.ReasonCode);
        Assert.Equal("NotAssessed", result.AccuracyClaim);
        Assert.Contains("退化", result.Statistics.Detail);
        Assert.Contains("1 个不同参考值", result.Statistics.Detail);
        Assert.Equal("mm", result.Statistics.Unit);
    }

    [Fact]
    public void Linearity_ValidReferences_ComputesResidualsConfidenceIntervalAndCharts()
    {
        var request = new MetrologyStudyRequest("线性分析", MetrologyStudyType.Linearity,
            MetrologyAcquisitionMode.LiveReacquire, LinearSamples(), Tolerance: 1.0, Unit: "mm");

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.Equal("Pass", result.QualityGrade);
        Assert.Equal("linearityAcceptable", result.ReasonCode);
        Assert.Equal(1.012, result.Statistics.Slope!.Value, 6);
        Assert.Equal(-0.076667, result.Statistics.Intercept!.Value, 6);
        Assert.Equal(1.010968, result.Statistics.SlopeCiLow!.Value, 6);
        Assert.Equal(1.013032, result.Statistics.SlopeCiHigh!.Value, 6);
        Assert.Equal(0.01069, result.Statistics.ResidualStandardDeviation!.Value, 6);
        Assert.Equal(0.016667, result.Statistics.MaxAbsResidual!.Value, 6);
        Assert.Equal(0.163333, result.Statistics.MeanBias!.Value, 6);
        Assert.Equal(20, result.Statistics.ReferenceRange!.Value, 6);
        Assert.Equal(3, result.Statistics.DistinctReferences);
        Assert.Equal(0, result.Statistics.MissingReferenceSamples);
        Assert.Equal(3, result.Statistics.MinReplicatesPerReference);
        Assert.Equal(3, result.Statistics.LinearityReferences!.Count);
        Assert.Equal("mm", result.Statistics.Unit);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.LinearityRegression);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.LinearityBias);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.Histogram);
    }

    [Fact]
    public void Linearity_MissingReferenceSamplesAreCountedWhileValidPointsStillAnalyze()
    {
        var samples = new List<MetrologySample>();
        var data = new (double? Reference, double Measured)[]
        {
            (10, 10.02), (10, 10.03), (20, 20.05), (20, 20.06), (null, 15.0), (null, 25.0)
        };
        for (var index = 0; index < data.Length; index++)
            samples.Add(new MetrologySample(index, data[index].Measured, Reference: data[index].Reference,
                CaptureId: $"miss-{index}", ImageHash: $"miss-hash-{index}"));
        var request = new MetrologyStudyRequest("含缺失参考值", MetrologyStudyType.Linearity,
            MetrologyAcquisitionMode.LiveReacquire, samples);

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.Equal(2, result.Statistics.MissingReferenceSamples);
        Assert.Equal(2, result.Statistics.DistinctReferences);
        Assert.Equal(2, result.Statistics.MinReplicatesPerReference);
        Assert.Equal("Pass", result.QualityGrade);
    }

    [Fact]
    public void Linearity_SingleReplicatePerReference_IsUncertainNotPass()
    {
        var samples = new[]
        {
            (10d, 10.02), (20d, 20.05), (30d, 30.08)
        }.Select((item, index) => new MetrologySample(index, item.Item2, Reference: item.Item1,
            CaptureId: $"single-{index}", ImageHash: $"single-hash-{index}")).ToArray();
        var request = new MetrologyStudyRequest("单次重复线性", MetrologyStudyType.Linearity,
            MetrologyAcquisitionMode.LiveReacquire, samples);

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal("Uncertain", result.QualityGrade);
        Assert.Equal("linearityReplicatesInsufficient", result.ReasonCode);
        Assert.Equal(1, result.Statistics.MinReplicatesPerReference);
    }

    [Fact]
    public void Linearity_ReferenceRangeSmallerThanTolerance_IsUncertainNotPass()
    {
        var samples = new[]
        {
            (10d, 10.02), (10d, 10.03), (11d, 11.05), (11d, 11.06)
        }.Select((item, index) => new MetrologySample(index, item.Item2, Reference: item.Item1,
            CaptureId: $"cover-{index}", ImageHash: $"cover-hash-{index}")).ToArray();
        var request = new MetrologyStudyRequest("覆盖不足线性", MetrologyStudyType.Linearity,
            MetrologyAcquisitionMode.LiveReacquire, samples, Tolerance: 5.0);

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal("Uncertain", result.QualityGrade);
        Assert.Equal("referenceCoverageInsufficient", result.ReasonCode);
        Assert.Equal(1, result.Statistics.ReferenceRange!.Value, 6);
    }

    private static List<MetrologySample> GrrSamples(bool fixedImage = false)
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
                CaptureId: $"grr-cap-{sampleIndex}",
                ImageHash: fixedImage ? "fixed-image-hash" : $"grr-hash-{sampleIndex}"));
        }
        return samples;
    }

    [Fact]
    public void GageRr_ReportsDistinctStatisticalDefinitionsAndCharts()
    {
        var request = new MetrologyStudyRequest("GR&R 口径复核", MetrologyStudyType.GageRr,
            MetrologyAcquisitionMode.LiveReacquire, GrrSamples(), Tolerance: 0.2, Unit: "mm");

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.Equal("Pass", result.QualityGrade);
        Assert.Equal("grrAcceptable", result.ReasonCode);
        // 与独立核算一致：σ_GRR=0.002121，研究变差=6σ_GRR=0.012728，U=k·σ_GRR=0.004243（k=2）。
        Assert.Equal(0.002121, result.Statistics.GrrStandardDeviation!.Value, 6);
        Assert.Equal(0.012728, result.Statistics.Grr!.Value, 6);
        Assert.Equal(2, result.Statistics.CoverageFactor);
        Assert.Equal(0.004243, result.Statistics.ExpandedUncertainty!.Value, 6);
        Assert.Equal(0.002, result.Statistics.RepeatabilityStdDev!.Value, 6);
        Assert.Equal(0.000707, result.Statistics.ReproducibilityStdDev!.Value, 6);
        Assert.Equal(6.364, result.Statistics.PercentTolerance!.Value, 3); // 6σ_GRR=0.012728 / 0.2 × 100 = 6.364%
        Assert.Equal(0.021213, result.Statistics.PercentGrr!.Value, 6);
        Assert.Equal(0.02, result.Statistics.PercentEv!.Value, 6);
        Assert.Equal(0.007071, result.Statistics.PercentAv!.Value, 6);
        Assert.InRange(result.Statistics.DistinctCategories!.Value, 6646.803, 6646.805);
        Assert.Equal(0.001, result.Statistics.MeasurementResolution!.Value, 6);
        Assert.True(result.Statistics.ResolutionAdequate);
        Assert.Equal("adequate", result.Statistics.ResolutionVerdict);
        Assert.Equal("mm", result.Statistics.Unit);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.OperatorComparison);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.GrrContribution);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.Histogram);
    }

    [Fact]
    public void GageRr_ZeroGrrWithCoarseResolution_IsUncertainNotPass()
    {
        // 无重复噪声、无评价人差异 → σ_GRR=0，ndc 记为 999999；但最小步进 10 / 公差 2.0 = 500% > 10%，
        // 分辨率不足（10% 法则）也不能判 Pass，必须降为 Uncertain/discriminationInsufficient。
        var samples = new List<MetrologySample>();
        var index = 0;
        foreach (var part in new[] { ("P1", 10d), ("P2", 20d), ("P3", 30d) })
        foreach (var appraiser in new[] { "A", "B" })
        for (var trial = 1; trial <= 3; trial++)
            samples.Add(new MetrologySample(index, part.Item2, Appraiser: appraiser, Part: part.Item1, Trial: trial,
                CaptureId: $"zero-{index}", ImageHash: $"zero-hash-{index++}"));
        var request = new MetrologyStudyRequest("零GRR粗分辨率", MetrologyStudyType.GageRr,
            MetrologyAcquisitionMode.LiveReacquire, samples, Tolerance: 2.0);

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(0, result.Statistics.Grr!.Value, 6);
        Assert.Equal(999999, result.Statistics.DistinctCategories!.Value);
        Assert.Equal("coarse", result.Statistics.ResolutionVerdict);
        Assert.Equal("Uncertain", result.QualityGrade);
        Assert.Equal("discriminationInsufficient", result.ReasonCode);
    }

    [Fact]
    public void FixedImageRepeat_NeverClaimsAccuracyAssessment_EvenForGrrOrFailingRuns()
    {
        var grrRequest = new MetrologyStudyRequest("固定图像GR&R", MetrologyStudyType.GageRr,
            MetrologyAcquisitionMode.FixedImageRepeat, GrrSamples(fixedImage: true), Tolerance: 0.2);
        var grr = MetrologyCalculator.Evaluate(grrRequest);
        Assert.NotEqual("Pass", grr.QualityGrade);
        Assert.Equal("Uncertain", grr.QualityGrade);
        Assert.Equal("fixedImageOnly", grr.ReasonCode);
        Assert.Equal("NotAssessed", grr.AccuracyClaim);
        Assert.Equal("FixedImageOnly", grr.Evidence.Status);

        var failing = MetrologyCalculator.Evaluate(
            RepeatabilityRequest(ThousandSamples(withCapture: false), MetrologyAcquisitionMode.FixedImageRepeat,
                accuracyRequirement: 0.0001));
        Assert.Equal("Fail", failing.QualityGrade);
        Assert.Equal("accuracyExceeded", failing.ReasonCode);
        Assert.Equal("NotAssessed", failing.AccuracyClaim);

        var study = ToStudy(grrRequest, grr);
        Assert.Contains("不能判定为完整设备精度验收", MetrologyReportBuilder.BuildMarkdown(study));
        Assert.Contains("不能判定为完整设备精度验收", MetrologyReportBuilder.BuildHtml(study));
    }

    [Fact]
    public void LoadingRepeatability_ReportsExpandedUncertaintyAndCharts()
    {
        var samples = new List<MetrologySample>();
        var index = 0;
        foreach (var (load, value) in new[] { ("load-1", 10.0), ("load-2", 10.2) })
        for (var repeat = 0; repeat < 3; repeat++)
            samples.Add(new MetrologySample(index, value, Load: load,
                CaptureId: $"load-cap-{index}", ImageHash: $"load-hash-{index++}"));
        var request = new MetrologyStudyRequest("重复装夹", MetrologyStudyType.LoadingRepeatability,
            MetrologyAcquisitionMode.LiveReacquire, samples, Tolerance: 1.0, Unit: "mm");

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        // 装夹内 SD=0，装夹间 SD=样本标准差([10,10.2])=0.141421，总 SD=0.141421，U=3·总SD=0.424264。
        Assert.Equal(0, result.Statistics.RepeatabilityStdDev!.Value, 6);
        Assert.Equal(0.141421, Math.Sqrt(0.02), 6);
        Assert.Equal(0.424263, result.Statistics.ExpandedUncertainty!.Value, 6);
        Assert.Equal(3, result.Statistics.CoverageFactor);
        Assert.Equal(84.8526, result.Statistics.PercentTolerance!.Value, 4);
        Assert.Equal("Fail", result.QualityGrade);
        Assert.Equal("loadingToleranceConsumed", result.ReasonCode);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.LoadingError);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.Xbar);
        Assert.Contains(result.Statistics.Charts!, chart => chart.Key == MetrologyCharts.Range);
        var loadingError = result.Statistics.Charts!.Single(chart => chart.Key == MetrologyCharts.LoadingError);
        var points = loadingError.Series![0].Points;
        Assert.Equal(2, points.Count);
        Assert.Equal(-0.1, points[0].Y, 6);
        Assert.Equal(0.1, points[1].Y, 6);
    }

    [Fact]
    public void Repeatability_WithMeasuredAt_BuildsBiasTrendAndTimeDriftButNotWithoutTimestamps()
    {
        var baseTime = new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero);
        var samples = Enumerable.Range(0, 10)
            .Select(index => new MetrologySample(index, 10 + (index % 3 - 1) * 0.002, CaptureId: $"cap-{index}",
                ImageHash: $"hash-{index}", MeasuredAt: baseTime.AddMinutes(index)))
            .ToArray();
        var timed = MetrologyCalculator.Evaluate(RepeatabilityRequest(samples));
        Assert.Contains(timed.Statistics.Charts!, chart => chart.Key == MetrologyCharts.Histogram);
        Assert.Contains(timed.Statistics.Charts!, chart => chart.Key == MetrologyCharts.BiasTrend);
        var drift = timed.Statistics.Charts!.Single(chart => chart.Key == MetrologyCharts.TimeDrift);
        Assert.Equal(10, drift.Series![0].Points.Count);
        Assert.Equal(0.15, drift.Series[0].Points[^1].X, 6); // 9 分钟 = 0.15 小时

        var untimed = MetrologyCalculator.Evaluate(RepeatabilityRequest(ThousandSamples(withCapture: true)));
        Assert.DoesNotContain(untimed.Statistics.Charts!, chart => chart.Key == MetrologyCharts.TimeDrift);
    }

    [Fact]
    public void ReportAndExcel_ShareMethodUnitCriteriaAndStatistics()
    {
        var request = new MetrologyStudyRequest("线性报告一致性", MetrologyStudyType.Linearity,
            MetrologyAcquisitionMode.LiveReacquire, LinearSamples(), Tolerance: 1.0, Unit: "mm");
        var result = MetrologyCalculator.Evaluate(request);
        var study = ToStudy(request, result);

        var markdown = MetrologyReportBuilder.BuildMarkdown(study);
        var html = MetrologyReportBuilder.BuildHtml(study);
        var bytes = MetrologyExcelExporter.Build(study);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        string EntryText(string name)
        {
            using var reader = new StreamReader(archive.GetEntry(name)!.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        }
        var summaryXml = EntryText("xl/worksheets/sheet1.xml");
        var chartsXml = EntryText("xl/worksheets/sheet3.xml");
        var slopeText = study.Statistics.Slope!.Value.ToString("0.######", CultureInfo.InvariantCulture);
        var ciLowText = study.Statistics.SlopeCiLow!.Value.ToString("0.######", CultureInfo.InvariantCulture);

        foreach (var output in new[] { markdown, html, summaryXml })
        {
            Assert.Contains(slopeText, output);   // 1.012
            Assert.Contains(ciLowText, output);   // 1.010968
            Assert.Contains("mm", output);
        }
        Assert.Contains("## 计算方法与判定条件", markdown);
        Assert.Contains("判定条件:", markdown);
        Assert.Contains("样本来源", markdown);
        Assert.Contains("## 可视化数据", markdown);
        Assert.Contains("线性回归图", markdown);
        Assert.Contains("<svg", html);
        Assert.Contains("判定条件", html);
        Assert.Contains("样本来源", html);
        Assert.Contains("SlopeCiLow", summaryXml);
        Assert.Contains("Method", summaryXml);
        Assert.Contains("linearityRegression", chartsXml);
        Assert.Contains("线性回归图", chartsXml);
        Assert.NotNull(archive.GetEntry("xl/worksheets/sheet3.xml"));
    }

    [Fact]
    public void GaugeCapability_ComputesCgCgkAndVerdict()
    {
        var samples = Enumerable.Range(0, 25)
            .Select(i => new MetrologySample(i, 10.0005 + ((i % 5) - 2) * 0.0005,
                CaptureId: $"cg-{i}", ImageHash: $"cg-h-{i}"))
            .ToArray();
        var request = new MetrologyStudyRequest("Cg/Cgk 量具能力", MetrologyStudyType.GaugeCapability,
            MetrologyAcquisitionMode.LiveReacquire, samples, ReferenceValue: 10.000, Tolerance: 0.04, Unit: "mm");

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.True(result.Statistics.Cg > 1.33);
        Assert.True(result.Statistics.Cgk > 1.33);
        Assert.Equal("Pass", result.QualityGrade);
        Assert.Equal("gaugeCapable", result.ReasonCode);
    }

    [Fact]
    public void ProcessCapability_ComputesCpCpkWithLimits()
    {
        var samples = Enumerable.Range(0, 30)
            .Select(i => new MetrologySample(i, 10.000 + ((i % 5) - 2) * 0.001,
                CaptureId: $"cpk-{i}", ImageHash: $"cpk-h-{i}"))
            .ToArray();
        var request = new MetrologyStudyRequest("Cp/Cpk 过程能力", MetrologyStudyType.ProcessCapability,
            MetrologyAcquisitionMode.LiveReacquire, samples, LowerLimit: 9.980, UpperLimit: 10.020, Unit: "mm");

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.True(result.Statistics.Cp > 1.33);
        Assert.True(result.Statistics.Cpk > 1.33);
        Assert.Equal("Pass", result.QualityGrade);
    }

    [Fact]
    public void UncertaintyBudget_CombinesTypeAAndTypeBComponents()
    {
        var samples = Enumerable.Range(0, 10)
            .Select(i => new MetrologySample(i, 10.000 + ((i % 3) - 1) * 0.001,
                CaptureId: $"ub-{i}", ImageHash: $"ub-h-{i}"))
            .ToArray();
        var request = new MetrologyStudyRequest("GUM 不确定度预算", MetrologyStudyType.UncertaintyBudget,
            MetrologyAcquisitionMode.LiveReacquire, samples, Tolerance: 0.04, Unit: "mm",
            UncertaintyComponents:
            [
                new UncertaintyBudgetComponentInput("分辨力", "TypeB", UncertaintyDistribution.Rectangular, 0.0005),
                new UncertaintyBudgetComponentInput("标准件校准", "TypeB", UncertaintyDistribution.Normal, 0.0005)
            ]);

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.True(result.Statistics.CombinedUncertainty > 0);
        Assert.True(result.Statistics.ExpandedUncertainty > result.Statistics.CombinedUncertainty);
        Assert.Equal(3, result.Statistics.UncertaintyComponents!.Count);
        Assert.Contains(result.Statistics.Charts!, c => c.Key == MetrologyCharts.UncertaintyContribution);
    }

    [Fact]
    public void Guardband_ClassifiesConformantReviewAndNonConformant()
    {
        var samples = new[]
        {
            new MetrologySample(0, 10.000, CaptureId: "gb-0", ImageHash: "gb-h-0"),
            new MetrologySample(1, 10.016, CaptureId: "gb-1", ImageHash: "gb-h-1"),
        };
        var request = new MetrologyStudyRequest("临界尺寸保护带", MetrologyStudyType.Guardband,
            MetrologyAcquisitionMode.LiveReacquire, samples, LowerLimit: 9.980, UpperLimit: 10.020,
            ExpandedUncertainty: 0.006, GuardbandRule: GuardbandRule.Iso14253_1, Unit: "mm");

        var result = MetrologyCalculator.Evaluate(request);

        Assert.Equal(MetrologyStudyStatus.Completed, result.Status);
        Assert.Equal(9.986, result.Statistics.AcceptanceLower!.Value, 6);
        Assert.Equal(10.014, result.Statistics.AcceptanceUpper!.Value, 6);
        Assert.Equal(1, result.Statistics.ConformantCount);
        Assert.Equal(1, result.Statistics.ReviewCount);
        Assert.Equal(0, result.Statistics.NonConformantCount);
        Assert.Equal("Uncertain", result.QualityGrade);
        Assert.Contains(result.Statistics.Charts!, c => c.Key == MetrologyCharts.GuardbandDecision);
    }
}