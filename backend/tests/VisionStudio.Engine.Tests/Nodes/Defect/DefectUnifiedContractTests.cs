using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 缺陷统一契约（2026-12-18）：所有 Category=Defect 节点统一输出
/// found/confirmed/passed/defectCount/defectType/defectLevel/confidence/
/// totalArea/maxArea/maxLength/maxWidth/centroid/boundingBox/contours/mask/
/// severity/quality/diagnosticsJson，并统一支持 ROI/mask、最小缺陷面积、合并距离、
/// 边界排除、形态学、像素→物理单位、缺陷等级、置信度、算法版本、样本保存与 FP/FN 统计。
/// 三概念：found=候选，confirmed=规则/分类确认，passed=产品判定标准。
/// </summary>
public sealed class DefectUnifiedContractTests
{
    private static readonly string[] UnifiedOutputs =
    [
        "found", "confirmed", "passed", "defectCount", "defectType", "defectLevel", "confidence",
        "totalArea", "maxArea", "maxLength", "maxWidth", "centroid", "boundingBox",
        "contours", "mask", "severity", "quality", "diagnosticsJson"
    ];

    private static readonly string[] UnifiedParameters =
    [
        "minDefectArea", "mergeDistancePx", "edgeMarginPx", "morphologyOpen", "morphologyClose", "fillHoles",
        "measurementUnit", "scale", "calibrationId", "calibrationVersion",
        "majorLevelThreshold", "criticalLevelThreshold", "minConfidence",
        "algorithmVersion", "saveSamples", "sampleDirectory",
        "enableAccuracyStats", "groundTruthJson"
    ];

    private static readonly string[] DefectNodeTypes =
    [
        "defect.scratch", "defect.glueBead", "defect.unevenLight", "defect.localTexture",
        "defect.referenceCompare", "defect.cluster", "defect.classify", "defect.filter",
        "defect.geometry", "defect.edgeDefect", "defect.heatmap", "defect.trend", "defect.dataset",
        "image.dynamicThreshold", "image.difference", "image.flatFieldCorrect", "measure.regionIntensity"
    ];

    [Fact]
    public void Catalog_AllDefectNodesDeclareUnifiedContract()
    {
        foreach (var type in DefectNodeTypes)
        {
            var item = BuiltInNodeCatalog.Require(type);
            Assert.Equal("Defect", item.Category);
            foreach (var output in UnifiedOutputs)
                Assert.Contains(item.Outputs, port => port.Name == output);
            foreach (var parameter in UnifiedParameters)
                Assert.Contains(item.Parameters, p => p.Name == parameter);
        }
    }

    [Fact]
    public void Catalog_UnifiedRequiredPortsMatchContract()
    {
        foreach (var type in DefectNodeTypes)
        {
            var item = BuiltInNodeCatalog.Require(type);
            foreach (var required in DefectContract.RequiredUnifiedOutputs)
            {
                var port = item.Outputs.FirstOrDefault(p => p.Name == required);
                Assert.True(port is not null, $"{type} missing required unified output {required}");
                Assert.True(port!.Required, $"{type}.{required} must be required");
            }
        }
    }

    [Fact]
    public void PostProcess_FillsUnifiedOutputsFromDetections()
    {
        var detections = new List<VisionDetection>
        {
            new(0, 10, 10, 20, 8, 160, 56, 0.6, new VisionCircle(20, 14, 8),
                new VisionRectangle2D(10, 10, 20, 8), Confidence: 0.9, ClassId: 1),
            new(1, 50, 40, 6, 30, 180, 72, 0.4, new VisionCircle(53, 55, 12),
                new VisionRectangle2D(50, 40, 6, 30), Confidence: 0.7, ClassId: 1)
        };

        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["detections"] = VisionValue.Detections(detections),
            ["count"] = VisionValue.Integer(2)
        };
        var summary = new Dictionary<string, object?>();
        var catalog = BuiltInNodeCatalog.Require("defect.filter");
        var node = new NodeDefinition("n1", "defect.filter", null, null, null);

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, summary), 12.5);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["confirmed"].Require<bool>("confirmed"));
        Assert.False(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal(2L, result.Outputs["defectCount"].Require<long>("defectCount"));
        Assert.InRange(result.Outputs["confidence"].Require<double>("confidence"), 0, 1);
        Assert.Equal(340d, result.Outputs["totalArea"].Require<double>("totalArea"), 3);
        Assert.Equal(180d, result.Outputs["maxArea"].Require<double>("maxArea"), 3);
        Assert.Equal(30d, result.Outputs["maxLength"].Require<double>("maxLength"), 3);
        Assert.Equal(8d, result.Outputs["maxWidth"].Require<double>("maxWidth"), 3);
        Assert.True(result.Outputs.ContainsKey("centroid"));
        Assert.True(result.Outputs.ContainsKey("boundingBox"));

        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("defect-contract-v1", diagnostics.GetProperty("schema").GetString());
        Assert.True(diagnostics.GetProperty("found").GetBoolean());
        Assert.True(diagnostics.GetProperty("confirmed").GetBoolean());
        Assert.False(diagnostics.GetProperty("passed").GetBoolean());
        Assert.Equal(2, diagnostics.GetProperty("defectCount").GetInt32());
        Assert.Equal(2, diagnostics.GetProperty("candidateCount").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(diagnostics.GetProperty("semantics").GetProperty("found").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(diagnostics.GetProperty("semantics").GetProperty("confirmed").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(diagnostics.GetProperty("semantics").GetProperty("passed").GetString()));
    }

    [Fact]
    public void PostProcess_SeparatesFoundConfirmedPassed()
    {
        // 有候选、无确认缺陷、但产品判定通过（例如数量限额允许 0 个 confirmed）。
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["confirmed"] = VisionValue.Boolean(false),
            ["passed"] = VisionValue.Boolean(true),
            ["count"] = VisionValue.Integer(3),
            ["removedCount"] = VisionValue.Integer(3)
        };
        var summary = new Dictionary<string, object?>();
        var catalog = BuiltInNodeCatalog.Require("defect.filter");
        var node = new NodeDefinition("n2", "defect.filter", null, null, null);

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, summary), 1);

        Assert.True(result.Outputs["found"].Require<bool>("found"), "found 保留候选检出");
        Assert.False(result.Outputs["confirmed"].Require<bool>("confirmed"), "confirmed 表示规则确认");
        Assert.True(result.Outputs["passed"].Require<bool>("passed"), "passed 表示产品判定");

        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("none", diagnostics.GetProperty("reason").GetString());
    }

    [Fact]
    public void PostProcess_EmptyDetectionYieldsNotFoundAndPassed()
    {
        var outputs = new Dictionary<string, VisionValue>();
        var summary = new Dictionary<string, object?>();
        var catalog = BuiltInNodeCatalog.Require("defect.geometry");
        var node = new NodeDefinition("n3", "defect.geometry", null, null, null);

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, summary), 1);

        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.False(result.Outputs["confirmed"].Require<bool>("confirmed"));
        Assert.True(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal(0L, result.Outputs["defectCount"].Require<long>("defectCount"));
        Assert.Equal(0d, result.Outputs["totalArea"].Require<double>("totalArea"));
    }

    [Fact]
    public void PostProcess_NonDetectorWithoutExplicitFoundDefaultsToTrue()
    {
        var outputs = new Dictionary<string, VisionValue>
        {
            ["gainMean"] = VisionValue.Double(1.2)
        };
        var summary = new Dictionary<string, object?>();
        var catalog = BuiltInNodeCatalog.Require("image.flatFieldCorrect");
        var node = new NodeDefinition("n4", "image.flatFieldCorrect", null, null, null);

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, summary), 1);

        // 平场校正不是检出节点：成功完成时 found=true，避免永远 false 的假语义。
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["passed"].Require<bool>("passed"));
    }

    [Fact]
    public void PostProcess_PreservesNodeNativePassAndGrade()
    {
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["passed"] = VisionValue.Boolean(false),
            ["defectLevel"] = VisionValue.String("critical"),
            ["defectType"] = VisionValue.String("scratch"),
            ["severity"] = VisionValue.Double(0.8),
            ["count"] = VisionValue.Integer(1)
        };
        var summary = new Dictionary<string, object?>();
        var catalog = BuiltInNodeCatalog.Require("defect.scratch");
        var node = new NodeDefinition("n5", "defect.scratch", null, null, null);

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, summary), 1);

        Assert.False(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("critical", result.Outputs["defectLevel"].Require<string>("defectLevel"));
        Assert.Equal("scratch", result.Outputs["defectType"].Require<string>("defectType"));
        Assert.Equal(0.8, result.Outputs["severity"].Require<double>("severity"), 6);
    }

    [Fact]
    public void PostProcess_GradesFourSeverityLevelsAndComputesAreaStatsAndRatio()
    {
        var detections = new List<VisionDetection>
        {
            new(0, 0, 0, 5, 5, 25, 20, 0.8, new VisionCircle(2.5, 2.5, 2.5), new VisionRectangle2D(0, 0, 5, 5), Confidence: 0.9, ClassId: 1),
            new(1, 10, 10, 10, 6, 60, 32, 0.7, new VisionCircle(15, 13, 5), new VisionRectangle2D(10, 10, 10, 6), Confidence: 0.9, ClassId: 1),
            new(2, 30, 30, 15, 10, 150, 50, 0.7, new VisionCircle(37, 35, 8), new VisionRectangle2D(30, 30, 15, 10), Confidence: 0.9, ClassId: 1),
            new(3, 60, 60, 20, 20, 400, 80, 0.8, new VisionCircle(70, 70, 10), new VisionRectangle2D(60, 60, 20, 20), Confidence: 0.95, ClassId: 1)
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["detections"] = VisionValue.Detections(detections),
            ["count"] = VisionValue.Integer(4)
        };
        var catalog = BuiltInNodeCatalog.Require("defect.filter");
        var node = new NodeDefinition("n6", "defect.filter", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"moderateLevelThreshold":50,"majorLevelThreshold":100,"criticalLevelThreshold":300,"canvasWidth":100,"canvasHeight":100,"measurementUnit":"mm","scale":0.1}"""));

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, new Dictionary<string, object?>()), 2);

        Assert.Equal("critical", result.Outputs["defectLevel"].Require<string>("defectLevel"));
        Assert.Equal(635d, Convert.ToDouble(result.Summary["totalAreaPx"]), 3);
        Assert.Equal(400d, Convert.ToDouble(result.Summary["maxAreaPx"]), 3);
        Assert.Equal(6.35d, Convert.ToDouble(result.Summary["totalPhysicalArea"]), 3);
        Assert.Equal(0.0635d, Convert.ToDouble(result.Summary["areaRatio"]), 5);

        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        var gradeCounts = diagnostics.GetProperty("gradeCounts");
        Assert.Equal(1, gradeCounts.GetProperty("minor").GetInt32());
        Assert.Equal(1, gradeCounts.GetProperty("moderate").GetInt32());
        Assert.Equal(1, gradeCounts.GetProperty("major").GetInt32());
        Assert.Equal(1, gradeCounts.GetProperty("critical").GetInt32());

        var areaStats = diagnostics.GetProperty("areaStats");
        Assert.Equal(635d, areaStats.GetProperty("totalAreaPx").GetDouble(), 3);
        Assert.Equal(6.35d, areaStats.GetProperty("totalPhysicalArea").GetDouble(), 3);
        Assert.Equal(0.0635d, areaStats.GetProperty("areaRatio").GetDouble(), 5);
        Assert.Equal("mm", areaStats.GetProperty("unit").GetString());
    }

    [Fact]
    public void PostProcess_ComputesSeparateFprFnrAndRecall_AndThresholdVersion()
    {
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["count"] = VisionValue.Integer(1)
        };
        var catalog = BuiltInNodeCatalog.Require("defect.scratch");
        var node = new NodeDefinition("n7", "defect.scratch", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"thresholdVersion":"tv-2026.12","enableAccuracyStats":true,"groundTruthJson":"{\"tp\":9,\"fp\":2,\"tn\":18,\"fn\":1}"}"""));

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, new Dictionary<string, object?>()), 1);

        Assert.Equal("tv-2026.12", result.Summary["thresholdVersion"]?.ToString());
        Assert.Equal(0.1d, Convert.ToDouble(result.Summary["falsePositiveRate"]), 6);
        Assert.Equal(0.1d, Convert.ToDouble(result.Summary["falseNegativeRate"]), 6);
        Assert.Equal(0.9d, Convert.ToDouble(result.Summary["recall"]), 6);

        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("tv-2026.12", diagnostics.GetProperty("thresholdVersion").GetString());
        var accuracy = diagnostics.GetProperty("accuracy");
        Assert.True(accuracy.GetProperty("available").GetBoolean());
        Assert.True(accuracy.GetProperty("fprDefined").GetBoolean());
        Assert.True(accuracy.GetProperty("fnrDefined").GetBoolean());
        Assert.True(accuracy.GetProperty("recallDefined").GetBoolean());
        Assert.Equal(0.1d, accuracy.GetProperty("falsePositiveRate").GetDouble(), 6);
        Assert.Equal(0.1d, accuracy.GetProperty("falseNegativeRate").GetDouble(), 6);
        Assert.Equal(0.9d, accuracy.GetProperty("recall").GetDouble(), 6);
    }

    [Fact]
    public void PostProcess_NonDefectNodesAreUntouched()
    {
        var outputs = new Dictionary<string, VisionValue> { ["x"] = VisionValue.Double(1) };
        var catalog = BuiltInNodeCatalog.Require("image.resize");
        var node = new NodeDefinition("n6", "image.resize", null, null, null);

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, new Dictionary<string, object?>()), 1);

        Assert.False(result.Outputs.ContainsKey("defectCount"));
        Assert.False(result.Outputs.ContainsKey("diagnosticsJson"));
    }

    [Fact]
    public void PostProcess_PopulatesTraceabilityHardSampleAndEvidenceFields()
    {
        var detections = new List<VisionDetection>
        {
            new(0, 120, 80, 50, 20, 1000, 140, 0.9, new VisionCircle(145, 90, 25),
                new VisionRectangle2D(120, 80, 50, 20), Confidence: 0.62, ClassId: 1)
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["passed"] = VisionValue.Boolean(false),
            ["defectType"] = VisionValue.String("scratch"),
            ["detections"] = VisionValue.Detections(detections),
            ["count"] = VisionValue.Integer(1)
        };
        var summary = new Dictionary<string, object?>
        {
            ["modelVersion"] = "scratch-v12",
            ["threshold"] = 0.78d,
            ["thresholdVersion"] = "tv-12",
            ["trainingSetVersion"] = "train-v5",
            ["sampleId"] = "img-001",
            ["sampleSource"] = "production",
            ["maskRef"] = "mask-001"
        };
        var catalog = BuiltInNodeCatalog.Require("defect.scratch");
        var node = new NodeDefinition("n8", "defect.scratch", null, null, null);

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, summary), 1);

        Assert.Equal("NG", result.Summary["result"]?.ToString());
        Assert.Equal("scratch-v12", result.Summary["modelVersion"]?.ToString());
        Assert.Equal(0.78d, Convert.ToDouble(result.Summary["threshold"]), 6);
        Assert.Equal("tv-12", result.Summary["thresholdVersion"]?.ToString());
        Assert.Equal("train-v5", result.Summary["trainingSetVersion"]?.ToString());
        Assert.Equal("img-001", result.Summary["sampleId"]?.ToString());
        Assert.Equal("production", result.Summary["sampleSource"]?.ToString());
        Assert.True(Assert.IsType<bool>(result.Summary["hardSample"]));
        Assert.True(Assert.IsType<bool>(result.Summary["reviewRequired"]));

        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("NG", diagnostics.GetProperty("result").GetString());
        Assert.Equal("scratch-v12", diagnostics.GetProperty("modelVersion").GetString());
        Assert.Equal("mask-001", diagnostics.GetProperty("evidence").GetProperty("mask").GetString());
        var bbox = diagnostics.GetProperty("evidence").GetProperty("bbox");
        Assert.Equal(4, bbox.GetArrayLength());
        Assert.Equal(120d, bbox[0].GetDouble(), 2);
        Assert.Equal(80d, bbox[1].GetDouble(), 2);
        Assert.Equal(50d, bbox[2].GetDouble(), 2);
        Assert.Equal(20d, bbox[3].GetDouble(), 2);
    }

    [Fact]
    public void PostProcess_MergesNodeNativeDiagnostics()
    {
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true),
            ["count"] = VisionValue.Integer(1),
            ["diagnostics"] = VisionValue.String("""{"node":"defect.scratch","evidence":{"frame":"f1"}}""")
        };
        var summary = new Dictionary<string, object?>();
        var catalog = BuiltInNodeCatalog.Require("defect.scratch");
        var node = new NodeDefinition("n7", "defect.scratch", null, null, null);

        var result = DefectContract.PostProcess(node, catalog, new NodeExecutorResult(outputs, summary), 1);

        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("defect-contract-v1", diagnostics.GetProperty("schema").GetString());
        Assert.Equal("f1", diagnostics.GetProperty("evidence").GetProperty("frame").GetString());
    }

    [Fact]
    public void Apply_UsesExplicitReportAndPhysicalUnits()
    {
        var outputs = new Dictionary<string, VisionValue>();
        var summary = new Dictionary<string, object?>();
        DefectContract.Apply(outputs, summary, new DefectContractReport
        {
            NodeType = "defect.edgeDefect",
            AlgorithmBackend = "jlvision",
            AlgorithmVersion = "2.1",
            Found = true,
            Confirmed = true,
            Passed = false,
            CandidateCount = 2,
            ConfirmedCount = 1,
            DefectType = "chip",
            DefectLevel = "major",
            Confidence = 0.85,
            TotalArea = 12.5,
            MaxArea = 12.5,
            MaxLength = 4.2,
            MaxWidth = 1.1,
            Severity = 0.6,
            Quality = 0.95,
            MeasurementUnit = "mm",
            Unit = "mm",
            Scale = 0.01,
            FalsePositiveCount = 1,
            FalseNegativeCount = 0,
            SamplePath = "defect-samples/chip-001.png"
        });

        Assert.True(outputs["found"].Require<bool>("found"));
        Assert.True(outputs["confirmed"].Require<bool>("confirmed"));
        Assert.False(outputs["passed"].Require<bool>("passed"));
        Assert.Equal(1L, outputs["defectCount"].Require<long>("defectCount"));
        Assert.Equal("chip", outputs["defectType"].Require<string>("defectType"));
        Assert.Equal("major", outputs["defectLevel"].Require<string>("defectLevel"));
        Assert.Equal(12.5, outputs["totalArea"].Require<double>("totalArea"), 6);

        var diagnostics = JsonDocument.Parse(outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("defect-contract-v1", diagnostics.GetProperty("schema").GetString());
        Assert.Equal("jlvision", diagnostics.GetProperty("algorithmBackend").GetString());
        Assert.Equal("2.1", diagnostics.GetProperty("algorithmVersion").GetString());
        Assert.Equal("mm", diagnostics.GetProperty("measurementUnit").GetString());
        Assert.Equal(0.01, diagnostics.GetProperty("scale").GetDouble(), 6);
        Assert.Equal(1, diagnostics.GetProperty("accuracy").GetProperty("falsePositiveCount").GetInt32());
        Assert.Equal(0, diagnostics.GetProperty("accuracy").GetProperty("falseNegativeCount").GetInt32());
        Assert.Equal("defect-samples/chip-001.png", diagnostics.GetProperty("samples").GetProperty("path").GetString());
    }
}
