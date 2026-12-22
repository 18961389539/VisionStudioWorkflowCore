using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;

namespace VisionStudio.AI.Tests;

/// <summary>
/// P1 节点诊断扩展（2026-12-22）：INodeTuningAdvisor 标准接口 + 12 类视觉节点确定性诊断规则。
/// </summary>
public sealed class NodeDiagnosisAdvisorTests
{
    private static NodeDiagnosisContext Context(
        string nodeType,
        object? parameters = null,
        Dictionary<string, double>? metrics = null,
        Dictionary<string, string>? facts = null,
        string nodeId = "node-1")
    {
        IReadOnlyDictionary<string, JsonElement>? p = parameters is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters));
        return new NodeDiagnosisContext(nodeId, nodeType, p, metrics, facts);
    }

    private static Task<NodeDiagnosisResult> Diagnose(INodeTuningAdvisor advisor, NodeDiagnosisContext context)
        => advisor.DiagnoseAsync(context, CancellationToken.None);

    [Fact]
    public void Registry_RegistersTwelveFamiliesAndResolvesAliases()
    {
        var registry = new NodeTuningAdvisorRegistry();
        Assert.Equal(12, registry.Advisors.Count);
        Assert.Equal(12, registry.Descriptors.Count);
        Assert.True(registry.Advisors.All(advisor => advisor is NodeDiagnosisAdvisorBase));

        foreach (var (nodeType, expectedAdvisor) in new (string, string)[]
        {
            ("measure.caliperWidth", "caliper"),
            ("measure.fitLine", "line-fit"),
            ("measure.fitCircle", "circle-fit"),
            ("match.shape", "template-match"),
            ("region.connectedComponents", "blob-analysis"),
            ("image.threshold.adaptive", "threshold"),
            ("defect.scratch", "scratch-detection"),
            ("defect.referenceCompare", "defect-compare"),
            ("recognition.ocr", "ocr"),
            ("inference.obb", "onnx-detection"),
            ("camera.syncCapture", "camera-acquisition"),
            ("calibration.handEye3D", "calibration"),
        })
        {
            Assert.True(registry.TryGetAdvisor(nodeType, out var advisor), $"{nodeType} should resolve");
            Assert.Equal(expectedAdvisor, ((NodeDiagnosisAdvisorBase)advisor).AdvisorId);
        }
        Assert.Throws<NotSupportedException>(() => registry.RequireAdvisor("unknown.node"));
        // 12 类诊断内容的能力标签都必须暴露给前端/审计。
        var capabilities = registry.Descriptors.SelectMany(item => item.Capabilities).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("edge-polarity", capabilities);
        Assert.Contains("fit-residual", capabilities);
        Assert.Contains("arc-coverage", capabilities);
        Assert.Contains("match-score", capabilities);
        Assert.Contains("blob-area", capabilities);
        Assert.Contains("lighting-variation", capabilities);
        Assert.Contains("orientation", capabilities);
        Assert.Contains("registration-offset", capabilities);
        Assert.Contains("character-confidence", capabilities);
        Assert.Contains("nms", capabilities);
        Assert.Contains("overexposure", capabilities);
        Assert.Contains("reprojection-error", capabilities);
    }

    [Fact]
    public async Task CaliperAdvisor_DiagnosesPolarityThresholdAndSearchDistance()
    {
        var result = await Diagnose(new CaliperTuningAdvisor(), Context("measure.caliper",
            new { edgeThreshold = 12, polarity = "positive", sampleWidth = 5 },
            new Dictionary<string, double>
            {
                ["validEdges"] = 10, ["expectedEdges"] = 20, ["meanContrast"] = 4,
                ["polarityMismatchRatio"] = 0.6, ["edgeOffsetPx"] = 4.8
            }));

        Assert.Equal("Critical", result.Severity);
        Assert.Contains(result.Findings, f => f.ReasonCode == "insufficient-edges");
        Assert.Contains(result.Findings, f => f.ReasonCode == "low-edge-contrast");
        Assert.Contains(result.Findings, f => f.ReasonCode == "polarity-mismatch");
        Assert.Contains(result.Findings, f => f.ReasonCode == "edge-near-search-boundary");
        Assert.Contains(result.Recommendations, r => r.Parameter == "sampleWidth");
        Assert.Contains(result.Recommendations, r => r.Parameter == "edgeThreshold");
        Assert.Contains(result.Recommendations, r => r is { Parameter: "polarity", RecommendedValue: "negative" });
    }

    [Fact]
    public async Task LineFitAdvisor_DiagnosesOutliersResidualAndEdgeCount()
    {
        var result = await Diagnose(new LineFitTuningAdvisor(), Context("measure.fitLine",
            new { maxRmsError = 0.5, minInlierCount = 10, seedInlierThresholdPx = 2 },
            new Dictionary<string, double>
            {
                ["pointCount"] = 20, ["inlierCount"] = 8, ["outlierCount"] = 8,
                ["rmsError"] = 0.8, ["maxError"] = 3.2
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "insufficient-edge-points");
        Assert.Contains(result.Findings, f => f.ReasonCode == "excessive-outliers");
        Assert.Contains(result.Findings, f => f.ReasonCode == "high-fit-residual");
        Assert.Contains(result.Recommendations, r => r.Parameter == "seedInlierThresholdPx");
        Assert.Contains(result.Recommendations, r => r.Parameter == "maxRmsError" && r.Risk == "High");
    }

    [Fact]
    public async Task CircleFitAdvisor_DiagnosesCoverageAndEdgeQuality_ThroughStandardInterface()
    {
        INodeTuningAdvisor advisor = new CircleFitTuningAdvisor();
        var context = Context("measure.fitCircle",
            new { radius = 100, caliperCount = 72, minContrast = 8, radialBand = 8, sigma = 1, maxFitError = 0.5, maxFitOutliers = 2 },
            new Dictionary<string, double>
            {
                ["fitError"] = 0.8, ["validCaliperCount"] = 12, ["caliperCount"] = 72,
                ["meanEdgeContrast"] = 5, ["coverageDeg"] = 200, ["minCoverageDeg"] = 300, ["overexposedRatio"] = 0.08
            },
            new Dictionary<string, string> { ["failureReason"] = "insufficient-valid-calipers" });

        Assert.Equal("circle-fit", ((NodeDiagnosisAdvisorBase)advisor).AdvisorId);
        var result = await advisor.DiagnoseAsync(context, CancellationToken.None);
        Assert.Equal("Critical", result.Severity);
        Assert.Equal("measure.fitCircle", result.NodeType);
        Assert.Contains(result.Findings, f => f.ReasonCode == "insufficient-valid-calipers");
        Assert.Contains(result.Findings, f => f.ReasonCode == "low-angular-coverage");
        Assert.Contains(result.Recommendations, r => r.Parameter == "caliperCount");
        Assert.Contains(result.Recommendations, r => r.Parameter == "radialBand");
        Assert.Contains(result.Recommendations, r => r.Parameter == "maxFitOutliers");
    }

    [Fact]
    public async Task TemplateMatchAdvisor_DiagnosesScoreAngleAndSearchArea()
    {
        var result = await Diagnose(new TemplateMatchTuningAdvisor(), Context("match.template",
            new { minScore = 0.5, angleRangeDeg = 30 },
            new Dictionary<string, double>
            {
                ["score"] = 0.42, ["angleDeg"] = 14, ["matchCount"] = 4, ["expectedCount"] = 1,
                ["clutterRatio"] = 0.5, ["overlapRatio"] = 0.3, ["searchAreaRatio"] = 0.8
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "low-match-score");
        Assert.Contains(result.Findings, f => f.ReasonCode == "angle-near-range-boundary");
        Assert.Contains(result.Findings, f => f.ReasonCode == "too-many-matches-possible-clutter");
        Assert.Contains(result.Findings, f => f.ReasonCode == "cluttered-search-area");
        Assert.Contains(result.Recommendations, r => r.Parameter == "minScore");
        Assert.Contains(result.Recommendations, r => r.Parameter == "angleRangeDeg");
        Assert.Contains(result.Recommendations, r => r.Parameter == "searchRoi");
    }

    [Fact]
    public async Task BlobAdvisor_DiagnosesAreaConnectivityAndFilters()
    {
        var result = await Diagnose(new BlobAnalysisTuningAdvisor(), Context("measure.blobs",
            new { minArea = 100, maxArea = 5000, maxCount = 20, threshold = 120, connectivity = 8 },
            new Dictionary<string, double>
            {
                ["blobCount"] = 2, ["expectedMinBlobs"] = 5, ["meanArea"] = 60,
                ["filteredOutRatio"] = 0.65, ["touchingRatio"] = 0.3
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "missing-blobs");
        Assert.Contains(result.Findings, f => f.ReasonCode == "over-filtered");
        Assert.Contains(result.Findings, f => f.ReasonCode == "touching-components");
        Assert.Contains(result.Recommendations, r => r.Parameter == "minArea");
        Assert.Contains(result.Recommendations, r => r.Parameter == "maxArea");
        Assert.Contains(result.Recommendations, r => r.Parameter == "connectivity");
        Assert.Contains(result.Recommendations, r => r.Parameter == "threshold");
    }

    [Fact]
    public async Task ThresholdAdvisor_DiagnosesThresholdAndLightingVariation()
    {
        var result = await Diagnose(new ThresholdTuningAdvisor(), Context("image.threshold",
            new { threshold = 200, method = "manual", blockSize = 31 },
            new Dictionary<string, double>
            {
                ["backgroundMean"] = 50, ["foregroundMean"] = 200, ["foregroundRatio"] = 0.995,
                ["lightingVariation"] = 0.35, ["saturatedRatio"] = 0.05, ["noiseRatio"] = 0.15
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "threshold-extreme");
        Assert.Contains(result.Findings, f => f.ReasonCode == "uneven-lighting");
        Assert.Contains(result.Findings, f => f.ReasonCode == "saturated-region");
        Assert.Contains(result.Findings, f => f.ReasonCode == "noisy-segmentation");
        Assert.Contains(result.Recommendations, r => r.Parameter == "threshold" && r.RecommendedValue == "125");
        Assert.Contains(result.Recommendations, r => r is { Parameter: "method", RecommendedValue: "adaptive" });
        Assert.Contains(result.Recommendations, r => r.Parameter == "blockSize");
    }

    [Fact]
    public async Task ScratchAdvisor_DiagnosesContrastLengthAndOrientation()
    {
        var result = await Diagnose(new ScratchDetectionTuningAdvisor(), Context("defect.scratch",
            new { minContrast = 5, minLength = 10, maxLength = 100, directionToleranceDeg = 20, minConfidence = 0.25 },
            new Dictionary<string, double>
            {
                ["scratchCount"] = 3, ["contrast"] = 3, ["meanLength"] = 120,
                ["orientationDeg"] = 80, ["expectedOrientationDeg"] = 10, ["orientationSpreadDeg"] = 55, ["falsePositiveRatio"] = 0.2
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "low-scratch-contrast");
        Assert.Contains(result.Findings, f => f.ReasonCode == "scratch-length-exceeds-max");
        Assert.Contains(result.Findings, f => f.ReasonCode == "orientation-deviation");
        Assert.Contains(result.Findings, f => f.ReasonCode == "orientation-unstable");
        Assert.Contains(result.Findings, f => f.ReasonCode == "scratch-false-positives");
        Assert.Contains(result.Recommendations, r => r.Parameter == "minContrast");
        Assert.Contains(result.Recommendations, r => r.Parameter == "maxLength");
        Assert.Contains(result.Recommendations, r => r.Parameter == "directionToleranceDeg");
    }

    [Fact]
    public async Task DefectCompareAdvisor_DiagnosesRegistrationAndDifferenceThreshold()
    {
        var result = await Diagnose(new DefectCompareTuningAdvisor(), Context("defect.referenceCompare",
            new { threshold = 15, registrationTolerance = 1, maxRegistrationError = 1 },
            new Dictionary<string, double>
            {
                ["registrationOffsetPx"] = 2.5, ["registrationQuality"] = 0.45,
                ["maxDiffValue"] = 30, ["changedAreaRatio"] = 0.2, ["falsePositiveRatio"] = 0.2
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "registration-misaligned");
        Assert.Contains(result.Findings, f => f.ReasonCode == "low-registration-quality");
        Assert.Contains(result.Findings, f => f.ReasonCode == "excessive-false-differences");
        Assert.Contains(result.Recommendations, r => r.Parameter == "threshold" && r.RecommendedValue == "18");
        Assert.Contains(result.Recommendations, r => r.Parameter == "registrationTolerance");
    }

    [Fact]
    public async Task OcrAdvisor_DiagnosesLocalizationAndConfidence()
    {
        var result = await Diagnose(new OcrTuningAdvisor(), Context("recognition.ocr",
            new { minConfidence = 0.5, upscale = 1, binarize = "none", psm = "auto" },
            new Dictionary<string, double>
            {
                ["textCount"] = 0, ["localizationRate"] = 0.3, ["meanConfidence"] = 0.45, ["minConfidence"] = 0.3,
                ["rotationDeg"] = 8, ["contrast"] = 0.3, ["blurScore"] = 0.2
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "ocr-localization-failed");
        Assert.Contains(result.Findings, f => f.ReasonCode == "low-ocr-confidence");
        Assert.Contains(result.Findings, f => f.ReasonCode == "ocr-character-outlier");
        Assert.Contains(result.Findings, f => f.ReasonCode == "ocr-rotation");
        Assert.Contains(result.Findings, f => f.ReasonCode == "ocr-blurry-text");
        Assert.Contains(result.Recommendations, r => r.Parameter == "upscale" && r.RecommendedValue == "2");
        Assert.Contains(result.Recommendations, r => r is { Parameter: "binarize", RecommendedValue: "otsu" });
        Assert.Contains(result.Recommendations, r => r is { Parameter: "psm", RecommendedValue: "6" });
    }

    [Fact]
    public async Task OnnxAdvisor_DiagnosesConfidenceNmsAndMissedDistribution()
    {
        var result = await Diagnose(new OnnxDetectionTuningAdvisor(), Context("inference.detection",
            new { confidenceThreshold = 0.25, nmsThreshold = 0.45, inputWidth = 640, inputHeight = 640 },
            new Dictionary<string, double>
            {
                ["detectionCount"] = 3, ["expectedCount"] = 10, ["missedRatio"] = 0.3,
                ["smallObjectMissedRatio"] = 0.7, ["meanConfidence"] = 0.35, ["duplicateRatio"] = 0.25
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "missed-detections");
        Assert.Contains(result.Findings, f => f.ReasonCode == "small-object-missed-distribution");
        Assert.Contains(result.Findings, f => f.ReasonCode == "nms-insufficient");
        Assert.Contains(result.Findings, f => f.ReasonCode == "low-detection-confidence");
        Assert.Contains(result.Recommendations, r => r.Parameter == "confidenceThreshold" && r.RecommendedValue == "0.2");
        Assert.Contains(result.Recommendations, r => r.Parameter == "nmsThreshold");
        Assert.Contains(result.Recommendations, r => r.Parameter == "inputWidth" && r.RecommendedValue == "800");
    }

    [Fact]
    public async Task CameraAdvisor_DiagnosesExposureGainOverexposureAndBlur()
    {
        var result = await Diagnose(new CameraAcquisitionTuningAdvisor(), Context("image.acquire",
            new { exposureUs = 8000, gainDb = 18, triggerBeforeGrab = false },
            new Dictionary<string, double>
            {
                ["overexposedRatio"] = 0.1, ["blurScore"] = 0.2, ["noiseLevel"] = 0.15, ["meanIntensity"] = 220
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "overexposed");
        Assert.Contains(result.Findings, f => f.ReasonCode == "high-gain-noise");
        Assert.Contains(result.Findings, f => f.ReasonCode == "high-camera-noise");
        Assert.Contains(result.Findings, f => f.ReasonCode == "blurry-image");
        Assert.Contains(result.Recommendations, r => r.Parameter == "exposureUs" && r.RecommendedValue == "6000");
        Assert.Contains(result.Recommendations, r => r.Parameter == "gainDb");
        Assert.Contains(result.Recommendations, r => r is { Parameter: "triggerBeforeGrab", RecommendedValue: "true" });
    }

    [Fact]
    public async Task CalibrationAdvisor_DiagnosesReprojectionErrorAndCoverage()
    {
        var result = await Diagnose(new CalibrationTuningAdvisor(), Context("calibration.planar",
            new { maxRmse = 0.5, maxPointError = 1.5 },
            new Dictionary<string, double>
            {
                ["reprojectionErrorPx"] = 1.2, ["maxError"] = 2.4, ["coverageRatio"] = 0.3,
                ["viewCount"] = 5, ["pointCount"] = 12, ["inlierRatio"] = 0.8
            }));

        Assert.Contains(result.Findings, f => f.ReasonCode == "high-reprojection-error");
        Assert.Contains(result.Findings, f => f.ReasonCode == "low-calibration-coverage");
        Assert.Contains(result.Findings, f => f.ReasonCode == "calibration-outliers");
        Assert.Contains(result.Evidence, line => line.Contains("rmse=1.2px", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Advisor_RejectsMissingNodeIdAndNonFiniteMetrics_AndReturnsInfoWhenHealthy()
    {
        var advisor = new CaliperTuningAdvisor();
        await Assert.ThrowsAsync<ArgumentException>(() => advisor.DiagnoseAsync(new NodeDiagnosisContext("", "measure.caliper"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => advisor.DiagnoseAsync(
            new NodeDiagnosisContext("n", "measure.caliper", Metrics: new Dictionary<string, double> { ["meanContrast"] = double.NaN }),
            CancellationToken.None));

        var healthy = await advisor.DiagnoseAsync(Context("measure.caliper",
            new { edgeThreshold = 12, sampleWidth = 10 },
            new Dictionary<string, double>
            {
                ["validEdges"] = 18, ["expectedEdges"] = 20, ["meanContrast"] = 40, ["polarityMismatchRatio"] = 0, ["edgeOffsetPx"] = 1
            }), CancellationToken.None);
        Assert.Equal("Info", healthy.Severity);
        Assert.Single(healthy.Findings);
        Assert.Equal("no-obvious-issue", healthy.Findings[0].ReasonCode);
        Assert.Empty(healthy.Recommendations);
    }
}
