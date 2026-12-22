using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 测量节点统一结果模型（MeasurementResultContract）回归：
/// 目录中所有 measure.* / tolerance.* / jlvision.measure1d 节点都声明同一组端口；
/// 调度器在 ValidateOutputs 前集中补齐核心字段，有证据的可选字段按端口类型输出。
/// </summary>
public sealed class MeasurementResultContractTests
{
    private static readonly (string Name, VisionDataType Type, bool Required)[] Unified =
    [
        ("found", VisionDataType.Boolean, true),
        ("passed", VisionDataType.Boolean, true),
        ("value", VisionDataType.Double, false),
        ("unit", VisionDataType.String, true),
        ("nominal", VisionDataType.Double, false),
        ("tolerance", VisionDataType.Double, false),
        ("deviation", VisionDataType.Double, false),
        ("uncertainty", VisionDataType.Double, false),
        ("repeatability", VisionDataType.Double, false),
        ("confidence", VisionDataType.Double, false),
        ("sampleCount", VisionDataType.Integer, false),
        ("inlierCount", VisionDataType.Integer, false),
        ("outlierCount", VisionDataType.Integer, false),
        ("algorithmBackend", VisionDataType.String, true),
        ("diagnosticsJson", VisionDataType.String, true),
        ("qualityGrade", VisionDataType.String, true),
        ("reasonCode", VisionDataType.String, true),
        ("residualRms", VisionDataType.Double, false),
        ("coverageRatio", VisionDataType.Double, false),
        ("qualityScore", VisionDataType.Double, false),
        ("calibrationStatus", VisionDataType.String, true),
        ("decision", VisionDataType.String, true),
        ("isReliable", VisionDataType.Boolean, true),
        ("conditionsMet", VisionDataType.Boolean, true),
        ("requiresManualReview", VisionDataType.Boolean, true),
        ("failureReason", VisionDataType.String, true),
        ("fitResidual", VisionDataType.Double, false),
        ("inlierRatio", VisionDataType.Double, false),
        ("edgeStrength", VisionDataType.Double, false),
        ("coverage", VisionDataType.Double, false),
        ("calibrationId", VisionDataType.String, false),
        ("calibrationVersion", VisionDataType.String, false),
        ("uncertaintyKind", VisionDataType.String, true)
    ];

    [Fact]
    public void Catalog_EveryMeasurementNodeDeclaresUnifiedResultPorts()
    {
        var measurementTypes = BuiltInNodeCatalog.Items
            .Where(item => MeasurementResultContract.IsMeasurementNode(item.Type))
            .ToArray();
        Assert.NotEmpty(measurementTypes);

        var violations = new List<string>();
        foreach (var item in measurementTypes)
        {
            var ports = item.Outputs.ToDictionary(port => port.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, type, _) in Unified)
            {
                if (!ports.TryGetValue(name, out var port))
                    violations.Add($"{item.Type}: 缺少统一端口 '{name}'");
                else if (port.DataType != type)
                    violations.Add($"{item.Type}.{name}: 类型 {port.DataType}，期望 {type}");
            }
            // 既有同名端口（found/unit）保留原有 Required 标志；新增核心端口始终必需。
            foreach (var name in new[] { "passed", "algorithmBackend", "diagnosticsJson", "qualityGrade", "reasonCode", "calibrationStatus", "decision", "isReliable", "conditionsMet", "requiresManualReview", "failureReason", "uncertaintyKind" })
                if (ports.TryGetValue(name, out var requiredPort) && !requiredPort.Required)
                    violations.Add($"{item.Type}.{name}: 核心字段必须为 Required");

            if (item.Outputs.GroupBy(port => port.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
                violations.Add($"{item.Type}: 存在重复输出端口");
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        Assert.Contains(measurementTypes, item => item.Type == "jlvision.measure1d");
        Assert.Contains(measurementTypes, item => item.Type.StartsWith("tolerance.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GrayHistogram_OutputsUnifiedValueUnitAndSampleCount()
    {
        using var image = VisionImage.Own(new Mat(8, 8, MatType.CV_8UC1, Scalar.All(100)));
        var result = await Dispatch("measure.grayHistogram", new HistogramNode(),
            new() { ["image"] = VisionValue.Image(image) });

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal(100d, result.Outputs["value"].Require<double>("value"), 6);
        Assert.Equal("gray-level", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(64L, result.Outputs["sampleCount"].Require<long>("sampleCount"));
        Assert.NotNull(result.Outputs["algorithmBackend"].Value);
        Assert.False(result.Outputs.ContainsKey("nominal"));
        Assert.False(result.Outputs.ContainsKey("repeatability"));
        // 第 9 项：灰度统计无质量门风险、无公差门 → 可信且满足条件的 OK。
        Assert.Equal("OK", result.Outputs["decision"].Require<string>("decision"));
        Assert.True(result.Outputs["isReliable"].Require<bool>("isReliable"));
        Assert.True(result.Outputs["conditionsMet"].Require<bool>("conditionsMet"));
        Assert.False(result.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.Equal("none", result.Outputs["failureReason"].Require<string>("failureReason"));
        Assert.Equal("NotAvailable", result.Outputs["uncertaintyKind"].Require<string>("uncertaintyKind"));
        Assert.False(result.Outputs.ContainsKey("fitResidual"));
        Assert.False(result.Outputs.ContainsKey("calibrationId"));

        using var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.Equal("measurement-result-v1", diagnostics.RootElement.GetProperty("measurementResultSchema").GetString());
        Assert.Equal("measurement-trust-v1", diagnostics.RootElement.GetProperty("measurementTrustSchema").GetString());
        Assert.True(diagnostics.RootElement.GetProperty("found").GetBoolean());
        Assert.True(diagnostics.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(100d, diagnostics.RootElement.GetProperty("value").GetDouble(), 6);
        Assert.Equal("gray-level", diagnostics.RootElement.GetProperty("unit").GetString());
        Assert.Equal("OK", diagnostics.RootElement.GetProperty("decision").GetString());
        Assert.Equal("none", diagnostics.RootElement.GetProperty("failureReason").GetString());
        Assert.Equal(0, diagnostics.RootElement.GetProperty("unmetConditions").GetArrayLength());

        // 摘要统一携带全部统一契约键；无证据的可选项为 null，诊断 JSON 与输出端口一致。
        foreach (var (name, _, _) in Unified)
            Assert.True(result.Summary.ContainsKey(name), $"summary 缺少统一键 '{name}'");
        Assert.Null(result.Summary["repeatability"]);
        Assert.Null(result.Summary["fitResidual"]);
        Assert.Null(result.Summary["calibrationId"]);
        Assert.Equal("OK", result.Summary["decision"]);
        Assert.Equal(true, result.Summary["isReliable"]);
        Assert.Equal("gray-level", result.Summary["unit"]);
        Assert.Equal(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"), result.Summary["diagnosticsJson"]);
    }

    [Fact]
    public async Task Caliper_NotFound_ReportsFoundAndPassedFalse()
    {
        using var image = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(90)));
        var result = await Dispatch("measure.caliper", new CaliperNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new { startX = 10, startY = 32, endX = 54, endY = 32, edgeThreshold = 12, refine = "none" });

        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.False(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("px", result.Outputs["unit"].Require<string>("unit"));
        Assert.False(result.Outputs.ContainsKey("value"));
        using var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.False(diagnostics.RootElement.GetProperty("found").GetBoolean());
        Assert.False(diagnostics.RootElement.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task ProfileTolerance_GateEvaluated_MapsToleranceAndPassState()
    {
        var samples = VisionValue.PointList([new(0, 0.2), new(5, 0.1), new(10, -0.5)]);
        var nominal = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0)));

        var passing = await Dispatch("tolerance.profile", new ProfileToleranceNode(),
            new() { ["samples"] = samples, ["nominalLine"] = nominal },
            new { tolerance = 1.0, unit = "px" });
        Assert.True(passing.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal(0.7d, passing.Outputs["value"].Require<double>("value"), 6);
        Assert.Equal(1.0d, passing.Outputs["tolerance"].Require<double>("tolerance"), 6);
        Assert.Equal(0.7d, passing.Outputs["deviation"].Require<double>("deviation"), 6);
        Assert.Equal(3L, passing.Outputs["sampleCount"].Require<long>("sampleCount"));
        // 节点原有摘要键 nominal="line" 保持，不被统一数值 nominal 覆盖。
        Assert.Equal("line", passing.Summary["nominal"]);
        Assert.False(passing.Outputs.ContainsKey("nominal"));

        var failing = await Dispatch("tolerance.profile", new ProfileToleranceNode(),
            new() { ["samples"] = samples, ["nominalLine"] = nominal },
            new { tolerance = 0.5, unit = "px" });
        Assert.True(failing.Outputs["found"].Require<bool>("found"));
        Assert.False(failing.Outputs["passed"].Require<bool>("passed"));

        var reportOnly = await Dispatch("tolerance.profile", new ProfileToleranceNode(),
            new() { ["samples"] = samples, ["nominalLine"] = nominal },
            new { tolerance = 0.5, measurementOnly = true, unit = "px" });
        Assert.True(reportOnly.Outputs["passed"].Require<bool>("passed"));
        Assert.True(reportOnly.Outputs.ContainsKey("value"));
        Assert.Equal(0.7d, reportOnly.Outputs["value"].Require<double>("value"), 6);
    }

    [Fact]
    public async Task RegionIntensity_KeepsDefectContractAndAddsUnifiedMeasurementFields()
    {
        using var image = VisionImage.Own(new Mat(30, 30, MatType.CV_8UC1, Scalar.All(100)));
        var region = new VisionRegion(30, 30,
            [new VisionRegionComponent(Enumerable.Range(8, 5).Select(row => new VisionRegionRun(row, 8, 17)).ToArray())]);
        var result = await Dispatch("measure.regionIntensity", new RegionIntensityNode(),
            new() { ["image"] = VisionValue.Image(image), ["region"] = VisionValue.Region(region) },
            new { meanNominal = 100, tolerance = 10 });

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal(100d, result.Outputs["value"].Require<double>("value"), 6);
        Assert.Equal("gray-level", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(100d, result.Outputs["nominal"].Require<double>("nominal"), 6);
        Assert.Equal(10d, result.Outputs["tolerance"].Require<double>("tolerance"), 6);
        Assert.Equal(0d, result.Outputs["deviation"].Require<double>("deviation"), 6);
        Assert.Equal(50L, result.Outputs["sampleCount"].Require<long>("sampleCount"));
        // 缺陷契约的 required 端口仍由 DefectContract 保留。
        Assert.True(result.Outputs.ContainsKey("confidence"));
        Assert.Equal("gray-level", result.Summary["unit"]);

        using var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.Equal("measurement-result-v1", diagnostics.RootElement.GetProperty("measurementResultSchema").GetString());
        Assert.Equal("gray-level", diagnostics.RootElement.GetProperty("unit").GetString());
    }

    [Fact]
    public void Enrich_Stackup_MapsNominalToleranceDeviationAndSampleCount()
    {
        var node = Node("tolerance.stackup", """{"tolerance":0.5,"unit":"mm"}""");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["nominal"] = VisionValue.Double(10),
                ["evaluatedDeviation"] = VisionValue.Double(0.4),
                ["tolerance"] = VisionValue.Double(0.5),
                ["withinTolerance"] = VisionValue.Boolean(true),
                ["gateEnabled"] = VisionValue.Boolean(true),
                ["evaluationState"] = VisionValue.String("pass"),
                ["unit"] = VisionValue.String("mm"),
                ["monteCarloSampleCount"] = VisionValue.Integer(2000),
                ["diagnostics"] = VisionValue.String("""{"node":"tolerance.stackup","found":true}""")
            },
            new Dictionary<string, object?> { ["algorithmBackend"] = "managed" });

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("tolerance.stackup"), raw);

        Assert.True(enriched.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal(10d, enriched.Outputs["value"].Require<double>("value"), 6);
        Assert.Equal(10d, enriched.Outputs["nominal"].Require<double>("nominal"), 6);
        Assert.Equal(0.5d, enriched.Outputs["tolerance"].Require<double>("tolerance"), 6);
        Assert.Equal(0.4d, enriched.Outputs["deviation"].Require<double>("deviation"), 6);
        Assert.Equal(2000L, enriched.Outputs["sampleCount"].Require<long>("sampleCount"));
        Assert.Equal("managed", enriched.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
        Assert.Equal("mm", enriched.Outputs["unit"].Require<string>("unit"));
        using var diag = JsonDocument.Parse(enriched.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.Equal("measurement-result-v1", diag.RootElement.GetProperty("measurementResultSchema").GetString());
        Assert.Equal(0.4d, diag.RootElement.GetProperty("deviation").GetDouble(), 6);
    }

    [Fact]
    public void Enrich_Parallelism_KeepsLegacyPixelDeviationPort()
    {
        var node = Node("measure.parallelism", """{"maxAngleErrorDeg":1.5,"toleranceEnabled":true}""");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["angleError"] = VisionValue.Double(0.25),
                ["deviation"] = VisionValue.Double(2.0),
                ["toleranceEnabled"] = VisionValue.Boolean(true),
                ["withinTolerance"] = VisionValue.Boolean(true),
                ["diagnostics"] = VisionValue.String("""{"node":"measure.parallelism","deviation":2.0}""")
            },
            new Dictionary<string, object?> { ["found"] = true, ["deviation"] = 2.0, ["unit"] = "px" });

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("measure.parallelism"), raw);

        Assert.Equal(0.25d, enriched.Outputs["value"].Require<double>("value"), 6);
        Assert.Equal("deg", enriched.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(0d, enriched.Outputs["nominal"].Require<double>("nominal"), 6);
        Assert.Equal(1.5d, enriched.Outputs["tolerance"].Require<double>("tolerance"), 6);
        // 节点原有的像素端漂移 deviation 端口和摘要值不被统一角度偏差覆盖。
        Assert.Equal(2.0d, enriched.Outputs["deviation"].Require<double>("deviation"), 6);
        Assert.Equal(2.0, enriched.Summary["deviation"]);
        Assert.True(enriched.Outputs["passed"].Require<bool>("passed"));
        Assert.True(enriched.Summary.ContainsKey("repeatability"));
        Assert.Null(enriched.Summary["repeatability"]);
        using var diag = JsonDocument.Parse(enriched.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.Equal(2.0d, diag.RootElement.GetProperty("deviation").GetDouble(), 6);
    }

    [Fact]
    public void Enrich_CircleSpacingAndDatum_UseGapValidAndDatumValidForFoundAndPassed()
    {
        var spacing = MeasurementResultContract.Enrich(
            Node("measure.circleSpacing", """{"maxGap":5}"""),
            BuiltInNodeCatalog.Require("measure.circleSpacing"),
            new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["gapValid"] = VisionValue.Boolean(false),
                    ["toleranceEnabled"] = VisionValue.Boolean(true),
                    ["withinTolerance"] = VisionValue.Boolean(false),
                    ["evaluationState"] = VisionValue.String("fail"),
                    ["diagnostics"] = VisionValue.String("""{"node":"measure.circleSpacing"}""")
                },
                new Dictionary<string, object?>()));
        Assert.False(spacing.Outputs["found"].Require<bool>("found"));
        Assert.False(spacing.Outputs["passed"].Require<bool>("passed"));

        var datum = MeasurementResultContract.Enrich(
            Node("tolerance.datum", """{"unit":"mm"}"""),
            BuiltInNodeCatalog.Require("tolerance.datum"),
            new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["found"] = VisionValue.Boolean(true),
                    ["datumValid"] = VisionValue.Boolean(false),
                    ["unit"] = VisionValue.String("mm"),
                    ["length"] = VisionValue.Double(120),
                    ["originUncertainty"] = VisionValue.Double(0.05),
                    ["diagnostics"] = VisionValue.String("""{"node":"tolerance.datum"}""")
                },
                new Dictionary<string, object?>()));
        Assert.True(datum.Outputs["found"].Require<bool>("found"));
        Assert.False(datum.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal(120d, datum.Outputs["value"].Require<double>("value"), 6);
        Assert.Equal(0.05d, datum.Outputs["uncertainty"].Require<double>("uncertainty"), 6);
    }

    [Fact]
    public void Enrich_FitCircle_ExposesQualityEvidenceAndPassGrade()
    {
        var node = Node("measure.fitCircle", """{"minInlierRatio":0.8}""");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["radius"] = VisionValue.Double(10),
                ["rmsError"] = VisionValue.Double(0.03),
                ["angleCoverageDeg"] = VisionValue.Double(350),
                ["inlierRatio"] = VisionValue.Double(0.96),
                ["inlierCount"] = VisionValue.Integer(192),
                ["pointCount"] = VisionValue.Integer(200),
                ["outlierCount"] = VisionValue.Integer(8),
                ["qualityPassed"] = VisionValue.Boolean(true),
                ["reason"] = VisionValue.String("ok"),
                ["evaluationState"] = VisionValue.String("pass"),
                ["diagnostics"] = VisionValue.String("""{"node":"measure.fitCircle"}""")
            },
            new Dictionary<string, object?>());

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("measure.fitCircle"), raw);

        Assert.True(enriched.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("Pass", enriched.Outputs["qualityGrade"].Require<string>("qualityGrade"));
        Assert.Equal("ok", enriched.Outputs["reasonCode"].Require<string>("reasonCode"));
        Assert.Equal(0.03d, enriched.Outputs["residualRms"].Require<double>("residualRms"), 6);
        Assert.Equal(350d / 360d, enriched.Outputs["coverageRatio"].Require<double>("coverageRatio"), 6);
        Assert.Equal("NotRequired", enriched.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("Pass", enriched.Summary["qualityGrade"]);
        // 统一可信度契约：算法证据齐全、无公差门 → OK；拟合残差/覆盖率/内点比例同时以统一命名输出。
        Assert.Equal("OK", enriched.Outputs["decision"].Require<string>("decision"));
        Assert.True(enriched.Outputs["isReliable"].Require<bool>("isReliable"));
        Assert.True(enriched.Outputs["conditionsMet"].Require<bool>("conditionsMet"));
        Assert.False(enriched.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.Equal("none", enriched.Outputs["failureReason"].Require<string>("failureReason"));
        Assert.Equal(0.03d, enriched.Outputs["fitResidual"].Require<double>("fitResidual"), 6);
        Assert.Equal(350d / 360d, enriched.Outputs["coverage"].Require<double>("coverage"), 6);
        Assert.Equal(0.96d, enriched.Outputs["inlierRatio"].Require<double>("inlierRatio"), 6);
        Assert.False(enriched.Outputs.ContainsKey("edgeStrength"));
        // 未提供不确定度时明确 NotAvailable，绝不把拟合残差（0.03）当不确定度。
        Assert.False(enriched.Outputs.ContainsKey("uncertainty"));
        Assert.Equal("NotAvailable", enriched.Outputs["uncertaintyKind"].Require<string>("uncertaintyKind"));
    }

    [Fact]
    public void Enrich_FitCircle_QualityGateFailureIsUncertainNotPass()
    {
        // 拟合质量门失败：尺寸可能仍在公差内，但结果不可靠，必须进入复检而不是放行。
        var node = Node("measure.fitCircle", """{"maxRmsError":0.1}""");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(false),
                ["fitFound"] = VisionValue.Boolean(true),
                ["qualityPassed"] = VisionValue.Boolean(false),
                ["rmsError"] = VisionValue.Double(0.42),
                ["reason"] = VisionValue.String("rms-exceeded"),
                ["evaluationState"] = VisionValue.String("fail"),
                ["diagnostics"] = VisionValue.String("""{"node":"measure.fitCircle"}""")
            },
            new Dictionary<string, object?>());

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("measure.fitCircle"), raw);

        Assert.False(enriched.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("Uncertain", enriched.Outputs["qualityGrade"].Require<string>("qualityGrade"));
        Assert.Equal("rmsExceeded", enriched.Outputs["reasonCode"].Require<string>("reasonCode"));
        Assert.Equal("Review", enriched.Outputs["decision"].Require<string>("decision"));
        Assert.False(enriched.Outputs["isReliable"].Require<bool>("isReliable"));
        Assert.False(enriched.Outputs["conditionsMet"].Require<bool>("conditionsMet"));
        Assert.True(enriched.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.Equal("rmsExceeded", enriched.Outputs["failureReason"].Require<string>("failureReason"));
    }

    [Fact]
    public void Enrich_UnboundCalibration_InvalidatesEvenWhenTolerancePasses()
    {
        var node = Node("measure.wallThickness", """{"nominalThickness":10,"tolerance":0.2}""");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["meanThickness"] = VisionValue.Double(10.01),
                ["withinTolerance"] = VisionValue.Boolean(true),
                ["toleranceEnabled"] = VisionValue.Boolean(true),
                ["calibrationStatus"] = VisionValue.String("unbound"),
                ["diagnostics"] = VisionValue.String("""{"node":"measure.wallThickness"}""")
            },
            new Dictionary<string, object?> { ["withinTolerance"] = true });

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("measure.wallThickness"), raw);

        Assert.False(enriched.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("Invalid", enriched.Outputs["qualityGrade"].Require<string>("qualityGrade"));
        Assert.Equal("calibrationUnbound", enriched.Outputs["reasonCode"].Require<string>("reasonCode"));
        Assert.Equal("Unbound", enriched.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("Error", enriched.Outputs["decision"].Require<string>("decision"));
        Assert.False(enriched.Outputs["isReliable"].Require<bool>("isReliable"));
        Assert.False(enriched.Outputs["conditionsMet"].Require<bool>("conditionsMet"));
        Assert.True(enriched.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.Equal("calibrationUnbound", enriched.Outputs["failureReason"].Require<string>("failureReason"));
    }

    [Fact]
    public void Enrich_ToleranceExceeded_IsFailWithReasonCode()
    {
        var node = Node("tolerance.profile", """{"tolerance":0.5,"unit":"px"}""");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["profile"] = VisionValue.Double(0.7),
                ["withinTolerance"] = VisionValue.Boolean(false),
                ["evaluationState"] = VisionValue.String("fail"),
                ["unit"] = VisionValue.String("px"),
                ["diagnostics"] = VisionValue.String("""{"node":"tolerance.profile"}""")
            },
            new Dictionary<string, object?>());

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("tolerance.profile"), raw);

        Assert.False(enriched.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("Fail", enriched.Outputs["qualityGrade"].Require<string>("qualityGrade"));
        Assert.Equal("toleranceExceeded", enriched.Outputs["reasonCode"].Require<string>("reasonCode"));
        // 测量可信且明确超差 → NG，不是复检。
        Assert.Equal("NG", enriched.Outputs["decision"].Require<string>("decision"));
        Assert.True(enriched.Outputs["isReliable"].Require<bool>("isReliable"));
        Assert.True(enriched.Outputs["conditionsMet"].Require<bool>("conditionsMet"));
        Assert.False(enriched.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.Equal("toleranceExceeded", enriched.Outputs["failureReason"].Require<string>("failureReason"));
    }

    [Fact]
    public void Enrich_Trust_DistinguishesAlgorithmQualityFromValidatedUncertainty()
    {
        var node = Node("measure.fitCircle", """{"minInlierRatio":0.8}""");
        var catalog = BuiltInNodeCatalog.Require("measure.fitCircle");
        NodeExecutorResult Raw(Dictionary<string, VisionValue> outputs)
            => new(outputs, new Dictionary<string, object?>());

        Dictionary<string, VisionValue> CircleOutputs() => new()
        {
            ["found"] = VisionValue.Boolean(true),
            ["radius"] = VisionValue.Double(10),
            ["rmsError"] = VisionValue.Double(0.025),
            ["angleCoverageDeg"] = VisionValue.Double(350),
            ["inlierRatio"] = VisionValue.Double(0.96),
            ["inlierCount"] = VisionValue.Integer(96),
            ["pointCount"] = VisionValue.Integer(100),
            ["outlierCount"] = VisionValue.Integer(4),
            ["qualityPassed"] = VisionValue.Boolean(true),
            ["reason"] = VisionValue.String("ok"),
            ["diagnostics"] = VisionValue.String("""{"node":"measure.fitCircle"}""")
        };

        // 只有节点统计不确定度（radiusStdDev）→ AlgorithmEstimate；拟合残差 0.025 单独作为 fitResidual，绝不能替代不确定度。
        var estimateOutputs = CircleOutputs();
        estimateOutputs["radiusStdDev"] = VisionValue.Double(0.02);
        var estimate = MeasurementResultContract.Enrich(node, catalog, Raw(estimateOutputs));
        Assert.Equal(0.025d, estimate.Outputs["fitResidual"].Require<double>("fitResidual"), 6);
        Assert.Equal(0.02d, estimate.Outputs["uncertainty"].Require<double>("uncertainty"), 6);
        Assert.Equal("AlgorithmEstimate", estimate.Outputs["uncertaintyKind"].Require<string>("uncertaintyKind"));
        using (var diag = JsonDocument.Parse(estimate.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")))
        {
            Assert.Equal("radiusStdDev", diag.RootElement.GetProperty("uncertaintySource").GetString());
            Assert.Equal("AlgorithmEstimate", diag.RootElement.GetProperty("uncertaintyKind").GetString());
            Assert.Contains("NOT validated metrology accuracy", diag.RootElement.GetProperty("measurementSemantics").GetProperty("qualityScore").GetString());
            Assert.Contains("uncertaintyKind=Validated", diag.RootElement.GetProperty("trustSemantics").GetString());
        }

        // 没有节点不确定度输出时：fitResidual 仍然存在，但 uncertainty 端口缺省且 uncertaintyKind=NotAvailable。
        var noUncertainty = MeasurementResultContract.Enrich(node, catalog, Raw(CircleOutputs()));
        Assert.Equal(0.025d, noUncertainty.Outputs["fitResidual"].Require<double>("fitResidual"), 6);
        Assert.False(noUncertainty.Outputs.ContainsKey("uncertainty"));
        Assert.Equal("NotAvailable", noUncertainty.Outputs["uncertaintyKind"].Require<string>("uncertaintyKind"));
        Assert.Equal("OK", noUncertainty.Outputs["decision"].Require<string>("decision"));

        // 只有显式 uncertaintyValidated=true（MSA/标定验证证据）+ 标定有效时才标记 Validated。
        var validatedOutputs = CircleOutputs();
        validatedOutputs["radiusStdDev"] = VisionValue.Double(0.02);
        validatedOutputs["uncertaintyValidated"] = VisionValue.Boolean(true);
        validatedOutputs["calibrationStatus"] = VisionValue.String("Valid");
        var validated = MeasurementResultContract.Enrich(node, catalog, Raw(validatedOutputs));
        Assert.Equal("Validated", validated.Outputs["uncertaintyKind"].Require<string>("uncertaintyKind"));
        Assert.Equal("OK", validated.Outputs["decision"].Require<string>("decision"));
    }

    [Fact]
    public void Enrich_CaliperWidth_ExposesEdgeStrengthInlierRatioCoverageAndCalibration()
    {
        var node = Node("measure.caliperWidth",
            """{"nominalWidth":10,"lowerTolerance":0.05,"upperTolerance":0.05,"calibrationId":"cal-77","calibrationVersion":"5"}""");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["width"] = VisionValue.Double(10.01),
                ["withinTolerance"] = VisionValue.Boolean(true),
                ["toleranceEnabled"] = VisionValue.Boolean(true),
                ["edge1Quality"] = VisionValue.Double(0.8),
                ["edge2Quality"] = VisionValue.Double(0.6),
                ["measurementQuality"] = VisionValue.Double(0.6),
                ["widthUncertainty"] = VisionValue.Double(0.02),
                ["sampleCount"] = VisionValue.Integer(100),
                ["diagnostics"] = VisionValue.String("""{"node":"measure.caliperWidth"}""")
            },
            new Dictionary<string, object?>());

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("measure.caliperWidth"), raw);

        Assert.Equal("OK", enriched.Outputs["decision"].Require<string>("decision"));
        Assert.True(enriched.Outputs["isReliable"].Require<bool>("isReliable"));
        Assert.True(enriched.Outputs["conditionsMet"].Require<bool>("conditionsMet"));
        Assert.Equal("none", enriched.Outputs["failureReason"].Require<string>("failureReason"));
        Assert.Equal(0.6d, enriched.Outputs["qualityScore"].Require<double>("qualityScore"), 6);
        Assert.Equal(0.6d, enriched.Outputs["edgeStrength"].Require<double>("edgeStrength"), 6); // min(0.8, 0.6)
        Assert.Equal(0.02d, enriched.Outputs["uncertainty"].Require<double>("uncertainty"), 6);
        Assert.Equal("AlgorithmEstimate", enriched.Outputs["uncertaintyKind"].Require<string>("uncertaintyKind"));
        Assert.Equal("cal-77", enriched.Outputs["calibrationId"].Require<string>("calibrationId"));
        Assert.Equal("5", enriched.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
        Assert.Equal("cal-77", enriched.Summary["calibrationId"]);
        Assert.False(enriched.Outputs.ContainsKey("fitResidual"));
        Assert.False(enriched.Outputs.ContainsKey("coverage"));
        Assert.False(enriched.Outputs.ContainsKey("inlierRatio"));
    }

    [Fact]
    public void Enrich_FitEllipse_DerivesInlierRatioAndCoverageFromExistingEvidence()
    {
        var node = Node("measure.fitEllipse", "{}");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["semiMajor"] = VisionValue.Double(20),
                ["rmsError"] = VisionValue.Double(0.05),
                ["coverageDeg"] = VisionValue.Double(320),
                ["inlierCount"] = VisionValue.Integer(90),
                ["outlierCount"] = VisionValue.Integer(10),
                ["supportPointCount"] = VisionValue.Integer(100),
                ["confidence"] = VisionValue.Double(0.88),
                ["qualityPassed"] = VisionValue.Boolean(true),
                ["reason"] = VisionValue.String("ok"),
                ["diagnostics"] = VisionValue.String("""{"node":"measure.fitEllipse"}""")
            },
            new Dictionary<string, object?>());

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("measure.fitEllipse"), raw);

        Assert.Equal(0.9d, enriched.Outputs["inlierRatio"].Require<double>("inlierRatio"), 6);
        Assert.Equal(320d / 360d, enriched.Outputs["coverage"].Require<double>("coverage"), 6);
        Assert.Equal(0.05d, enriched.Outputs["fitResidual"].Require<double>("fitResidual"), 6);
        Assert.Equal("OK", enriched.Outputs["decision"].Require<string>("decision"));
        Assert.True(enriched.Outputs["isReliable"].Require<bool>("isReliable"));
        Assert.False(enriched.Outputs.ContainsKey("edgeStrength"));
    }

    [Fact]
    public void Enrich_QualityGateFailureWithToleranceExceeded_IsReviewNotNg()
    {
        // 公差数值超限但同时质量门失败：结果不可信，不能判 NG（产品超差），必须 Review 并需人工复核。
        var node = Node("tolerance.profile", """{"tolerance":0.5,"unit":"px"}""");
        var raw = new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true),
                ["profile"] = VisionValue.Double(0.7),
                ["withinTolerance"] = VisionValue.Boolean(false),
                ["qualityPassed"] = VisionValue.Boolean(false),
                ["evaluationState"] = VisionValue.String("fail"),
                ["reason"] = VisionValue.String("rms-exceeded"),
                ["unit"] = VisionValue.String("px"),
                ["diagnostics"] = VisionValue.String("""{"node":"tolerance.profile"}""")
            },
            new Dictionary<string, object?>());

        var enriched = MeasurementResultContract.Enrich(node, BuiltInNodeCatalog.Require("tolerance.profile"), raw);

        Assert.Equal("Fail", enriched.Outputs["qualityGrade"].Require<string>("qualityGrade"));
        Assert.False(enriched.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("Review", enriched.Outputs["decision"].Require<string>("decision"));
        Assert.False(enriched.Outputs["isReliable"].Require<bool>("isReliable"));
        Assert.False(enriched.Outputs["conditionsMet"].Require<bool>("conditionsMet"));
        Assert.True(enriched.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.Equal("rmsExceeded", enriched.Outputs["failureReason"].Require<string>("failureReason"));
        using var diagnostics = JsonDocument.Parse(enriched.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        var unmet = diagnostics.RootElement.GetProperty("unmetConditions").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains("rmsExceeded", unmet);
    }

    private static NodeDefinition Node(string type, string json)
        => new("n1", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static async Task<NodeExecutorResult> Dispatch(
        string type,
        IVisionNodeExecutor executor,
        Dictionary<string, VisionValue> inputs,
        object? parameters = null)
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require(type), executor, "builtin");
        var dispatcher = new VisionNodeDispatcher(registry);
        var node = new NodeDefinition(
            "n1",
            type,
            null,
            null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters ?? new { })));
        return await dispatcher.ExecuteAsync(node, inputs, workflowScope: null, CancellationToken.None);
    }

    private sealed class HistogramNode : IVisionNodeExecutor
    {
        private readonly GrayHistogramNode _inner = new();
        public string Type => "measure.grayHistogram";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => _inner.ExecuteAsync(context, node, cancellationToken);
    }
}
