using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class MetrologyModelEngineTests
{
    [Fact]
    public void DatumLineAndPoint_FullyConstrainsThePlanarFrame()
    {
        var report = Evaluate(Model("""
            "features":[
              {"id":"edge","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"x2":10,"y2":0},
              {"id":"stop","kind":"point","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":4,"y":3}
            ],
            "datums":[
              {"id":"A","priority":"A","kind":"line","featureId":"edge"},
              {"id":"B","priority":"B","kind":"point","featureId":"stop","constraintDirection":"along"}
            ],
            "items":[{"name":"Datum","kind":"datumReference"}]
            """));

        Assert.Equal("fully-constrained", report.DatumStatus);
        Assert.Equal(0, report.RemainingDegreesOfFreedom);
        using var frame = JsonDocument.Parse(report.CoordinateFrameJson);
        Assert.Equal(4, frame.RootElement.GetProperty("originX").GetDouble(), 6);
        Assert.Equal(0, frame.RootElement.GetProperty("originY").GetDouble(), 6);
        Assert.Equal(0, frame.RootElement.GetProperty("angleDeg").GetDouble(), 6);
        var datum = report.Items.Single();
        Assert.True(datum.Computed);
        Assert.Equal(0, datum.Measured);
        Assert.True(datum.QualityPassed);
    }

    [Fact]
    public void SingleLineDatum_LeavesTheAlongAxisFree()
    {
        var report = Evaluate(Model("""
            "features":[{"id":"edge","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"x2":10,"y2":0}],
            "datums":[{"id":"A","priority":"A","kind":"line","featureId":"edge"}],
            "items":[{"name":"Datum","kind":"datumReference"}]
            """));

        Assert.Equal("partial", report.DatumStatus);
        Assert.Equal(1, report.RemainingDegreesOfFreedom);
        Assert.Contains("tx", report.DatumDiagnosticsJson);
        Assert.False(report.Items.Single().QualityPassed);
    }

    [Fact]
    public void BilateralDiameter_UsesOneMeasurementRecord()
    {
        var item = Evaluate(Hole(5.015, 0.002)).Items.Single();

        Assert.Equal(10, item.Nominal);
        Assert.Equal(10.03, item.Measured!.Value, 6);
        Assert.Equal(0.03, item.Deviation!.Value, 6);
        Assert.Equal(-0.05, item.LowerTolerance);
        Assert.Equal(0.05, item.UpperTolerance);
        Assert.Equal("computed", item.EvaluationState);
        Assert.True(item.Computed);
        Assert.True(item.Pass);
        Assert.True(item.QualityPassed);
        Assert.Equal("PassWithGuardBand", item.GuardBandResult);
        Assert.Equal(0.95, item.ConfidenceLevel);
        Assert.Equal(2, item.CoverageFactor);
        Assert.True(item.ExpandedUncertainty < 0.02);
    }

    [Fact]
    public void OutOfTolerance_KeepsTheMeasuredValue()
    {
        var item = Evaluate(Hole(5.05, 0.002)).Items.Single();

        Assert.Equal(10.1, item.Measured!.Value, 6);
        Assert.True(item.Computed);
        Assert.False(item.QualityPassed);
        Assert.Equal("out-of-tolerance", item.EvaluationState);
        Assert.Equal("Fail", item.GuardBandResult);
        Assert.Equal("fail", Evaluate(Hole(5.05, 0.002)).OverallStatus);
    }

    [Fact]
    public void GuardBand_IsIndeterminateWhenTheExpandedIntervalCrossesTheLimit()
    {
        var item = Evaluate(Hole(5.015, 0.01)).Items.Single();

        Assert.Equal(10.03, item.Measured!.Value, 6);
        Assert.Equal("Indeterminate", item.GuardBandResult);
        Assert.Null(item.QualityPassed);
        Assert.Equal("indeterminate", Evaluate(Hole(5.015, 0.01)).OverallStatus);
        Assert.True(item.Computed);
    }

    [Fact]
    public void GuardBandOff_PassesAValueInsideTheTolerance()
    {
        var report = Evaluate(Hole(5.015, 0.01), guardBand: false);
        Assert.Equal("Pass", report.Items.Single().GuardBandResult);
        Assert.Equal("pass", report.OverallStatus);
    }

    [Fact]
    public void Validation_ReportsMachineReadableCodes()
    {
        var mismatch = Evaluate(Model("""
            "features":[{"id":"hole","kind":"circle","frameId":"camera:1","frameFamily":"camera","unit":"px","handedness":"left","partId":"OTHER","qualityPassed":true,"x":0,"y":0,"radius":5}],
            "items":[{"name":"HoleDiameter","kind":"bilateral","featureId":"hole","nominal":10,"lowerTolerance":-0.05,"upperTolerance":0.05}]
            """));
        Assert.Contains(mismatch.Issues, issue => issue.Code == "unit-mismatch");
        Assert.Contains(mismatch.Issues, issue => issue.Code == "frame-mismatch");
        Assert.Contains(mismatch.Issues, issue => issue.Code == "handedness-mismatch");
        Assert.Contains(mismatch.Issues, issue => issue.Code == "part-mismatch");

        var missing = Evaluate(Model("""
            "datums":[{"id":"A","priority":"A","kind":"line","featureId":"missing"}],
            "items":[{"name":"Datum","kind":"datumReference"}]
            """), mode: "check");
        Assert.Contains(missing.Issues, issue => issue.Code == "missing-feature");
        Assert.Equal("invalid-input", missing.OverallStatus);
        Assert.False(missing.Computed);

        var nan = Evaluate(Model("""
            "features":[{"id":"hole","kind":"circle","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":NaN,"y":0,"radius":5}],
            "items":[{"name":"HoleDiameter","kind":"bilateral","featureId":"hole","nominal":10,"lowerTolerance":-1,"upperTolerance":1}]
            """));
        Assert.Contains(nan.Issues, issue => issue.Code == "nan-or-infinite");
    }

    [Fact]
    public void Constructions_IntersectAndRejectCycles()
    {
        var report = Evaluate(Model("""
            "features":[
              {"id":"horizontal","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"x2":10,"y2":0},
              {"id":"vertical","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":5,"y":-5,"x2":5,"y2":5}
            ],
            "constructions":[{"id":"cross","op":"intersection","a":"horizontal","b":"vertical"}],
            "items":[]
            """));
        using var document = JsonDocument.Parse(report.ReportJson);
        var cross = document.RootElement.GetProperty("instances")[0].GetProperty("features").EnumerateArray()
            .Single(feature => feature.GetProperty("id").GetString() == "cross");
        Assert.Equal(5, cross.GetProperty("x").GetDouble(), 6);
        Assert.Equal(0, cross.GetProperty("y").GetDouble(), 6);
        Assert.True(cross.GetProperty("derived").GetBoolean());

        var cycle = Evaluate(Model("""
            "features":[{"id":"p","kind":"point","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0}],
            "constructions":[
              {"id":"c1","op":"lineFromPoints","a":"c2","b":"p"},
              {"id":"c2","op":"lineFromPoints","a":"c1","b":"p"}
            ],
            "items":[]
            """), mode: "check");
        Assert.Contains(cycle.Issues, issue => issue.Code == "cycle-dependency");
    }

    [Fact]
    public void PositionParallelismAndConcentricity_UseTheDatumFrame()
    {
        var position = Evaluate(Model("""
            "features":[
              {"id":"edge","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"x2":10,"y2":0},
              {"id":"stop","kind":"point","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":4,"y":3},
              {"id":"hole","kind":"point","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":4,"y":2}
            ],
            "datums":[
              {"id":"A","priority":"A","kind":"line","featureId":"edge"},
              {"id":"B","priority":"B","kind":"point","featureId":"stop"}
            ],
            "items":[{"name":"HolePosition","kind":"position","featureId":"hole","datumIds":["A","B"],"basicX":0,"basicY":0,"lowerTolerance":0,"upperTolerance":5}]
            """));
        Assert.Equal(4, position.Items.Single().Measured!.Value, 6);
        Assert.True(position.Items.Single().QualityPassed);

        var parallel = Evaluate(Model("""
            "features":[
              {"id":"datum","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"x2":10,"y2":0},
              {"id":"edge","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"x2":10,"y2":1}
            ],
            "datums":[{"id":"A","priority":"A","kind":"line","featureId":"datum"},{"id":"B","priority":"B","kind":"point","featureId":"datum"}],
            "items":[{"name":"Parallel","kind":"parallelism","featureId":"edge","datumIds":["A"],"lowerTolerance":0,"upperTolerance":2}]
            """), requireFullyConstrained: false);
        Assert.Equal(1, parallel.Items.Single().Measured!.Value, 6);

        var concentric = Evaluate(Model("""
            "features":[
              {"id":"datumCircle","kind":"circle","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"radius":5},
              {"id":"datumLine","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"x2":10,"y2":0},
              {"id":"bore","kind":"circle","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0.1,"y":0,"radius":3}
            ],
            "datums":[
              {"id":"A","priority":"A","kind":"circle","featureId":"datumCircle"},
              {"id":"B","priority":"B","kind":"line","featureId":"datumLine"}
            ],
            "items":[{"name":"Concentric","kind":"concentricity","featureId":"bore","datumIds":["A"],"lowerTolerance":0,"upperTolerance":1}]
            """));
        Assert.Equal(0.2, concentric.Items.Single().Measured!.Value, 6);
        Assert.True(concentric.Items.Single().QualityPassed);
    }

    [Fact]
    public void MonteCarlo_IsDeterministicAndTracksTheDiameterSensitivity()
    {
        var first = Evaluate(Hole(5.015, 0.01), propagation: "monteCarlo", samples: 400);
        var second = Evaluate(Hole(5.015, 0.01), propagation: "monteCarlo", samples: 400);
        Assert.Equal(first.Items.Single().Uncertainty, second.Items.Single().Uncertainty);
        Assert.InRange(first.Items.Single().Uncertainty!.Value, 0.012, 0.028);
        Assert.Equal("monteCarlo", first.Items.Single().Diagnostics["propagation"]?.ToString());
    }

    [Fact]
    public void InstancesVersionsAndSpc_AreReportedSeparatelyFromTheMeasurement()
    {
        var missing = Evaluate(Model("""
            "instances":[{"instanceId":"1","batchId":"B","cameraId":"cam0","stationId":"S1"},{"instanceId":"2","stationId":"S2"}],
            "features":[{"id":"hole","kind":"circle","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"radius":5}],
            "items":[{"name":"HoleDiameter","kind":"bilateral","featureId":"hole","nominal":10,"lowerTolerance":-0.05,"upperTolerance":0.05}]
            """), features: """{"instances":[{"instanceId":"1","features":[{"id":"hole","radius":5.01}]}]}""");
        Assert.Equal(2, missing.InstanceCount);
        Assert.Contains(missing.Issues, issue => issue.Code == "missing-instance");
        Assert.Contains("1", missing.ReportJson);
        Assert.Contains("S2", missing.ReportJson);

        var changed = Evaluate(Hole(5.015, 0.002), previous: Model("""
            "calibrationVersion":"cal-0",
            "features":[],"datums":[],"items":[]
            """));
        using var compatibility = JsonDocument.Parse(changed.ReportJson);
        var revision = compatibility.RootElement.GetProperty("compatibility");
        Assert.True(revision.GetProperty("requiresRecalibration").GetBoolean());
        Assert.True(revision.GetProperty("requiresRegression").GetBoolean());

        var spc = Evaluate(Hole(5.005, 0), history: """
            [
              {"name":"HoleDiameter","measured":9.98,"batchId":"B","timestamp":"2026-12-01T00:00:00Z","stationId":"S1","operator":"op","algorithmVersion":"metrology-model-1","calibrationVersion":"cal-1","pass":true},
              {"name":"HoleDiameter","measured":10.00,"batchId":"B","stationId":"S1","operator":"op"},
              {"name":"HoleDiameter","measured":10.02,"batchId":"B","stationId":"S1","operator":"op"},
              {"name":"HoleDiameter","measured":9.99,"batchId":"B","stationId":"S1","operator":"op"}
            ]
            """);
        using var spcDocument = JsonDocument.Parse(spc.SpcJson);
        var row = spcDocument.RootElement.GetProperty("items")[0];
        Assert.Equal(5, row.GetProperty("count").GetInt32());
        Assert.Equal(10, row.GetProperty("mean").GetDouble(), 6);
        Assert.Equal(1.054092553, row.GetProperty("cp").GetDouble(), 5);
        Assert.Equal(row.GetProperty("cp").GetDouble(), row.GetProperty("pp").GetDouble(), 6);
        Assert.Equal(0.005, row.GetProperty("trend").GetDouble(), 6);
        Assert.Contains("cpk-low", row.GetProperty("warnings").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public void Cache_RecomputesOnlyTheDirtyDownstreamItem()
    {
        var model = Model("""
            "features":[
              {"id":"hole","kind":"circle","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"radius":5},
              {"id":"slot","kind":"line","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"x2":20,"y2":0}
            ],
            "items":[
              {"name":"HoleDiameter","kind":"bilateral","featureId":"hole","nominal":10,"lowerTolerance":-0.5,"upperTolerance":0.5},
              {"name":"SlotLength","kind":"bilateral","featureId":"slot","nominal":20,"lowerTolerance":-0.5,"upperTolerance":0.5}
            ]
            """);
        var first = Evaluate(model);
        var changed = model.Replace("\"radius\":5", "\"radius\":5.02", StringComparison.Ordinal);
        var second = MetrologyModelEngine.Evaluate(new MetrologyEvaluationRequest
        {
            ModelJson = changed,
            CacheJson = first.CacheJson,
            ChangedFeatureIds = ["hole"],
            RequireQualityGate = true,
            GuardBand = true,
            CoverageFactor = 2,
            ConfidenceLevel = 0.95
        });

        Assert.Equal(10.04, second.Items.Single(item => item.Name == "HoleDiameter").Measured!.Value, 6);
        Assert.Equal(true, second.Items.Single(item => item.Name == "SlotLength").Diagnostics["reused"]);
        Assert.Equal(20, second.Items.Single(item => item.Name == "SlotLength").Measured!.Value, 6);
    }

    [Fact]
    public async Task Node_SeparatesComputationFromRelease()
    {
        var node = new NodeDefinition("n1", "measure.metrologyModel", null, null, new Dictionary<string, JsonElement>
        {
            ["modelJson"] = JsonSerializer.SerializeToElement(Hole(5.05, 0.002)),
            ["guardBand"] = JsonSerializer.SerializeToElement(true)
        });
        var result = await new MetrologyModelNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["computed"].Require<bool>("computed"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("fail", result.Outputs["overallStatus"].Require<string>("overallStatus"));
        Assert.Equal(10.1, JsonDocument.Parse(result.Outputs["items"].Require<string>("items")).RootElement[0].GetProperty("measured").GetDouble(), 6);
        Assert.Contains(result.Overlays ?? [], overlay => overlay.Type == VisionOverlayType.Circle);
    }

    private static MetrologyEvaluationReport Evaluate(string model, string? features = null, string? history = null,
        string? previous = null, string mode = "evaluate", string propagation = "gum", int samples = 200,
        bool guardBand = true, bool requireFullyConstrained = true) =>
        MetrologyModelEngine.Evaluate(new MetrologyEvaluationRequest
        {
            ModelJson = model,
            FeaturesJson = features,
            HistoryJson = history,
            PreviousModelJson = previous,
            Mode = mode,
            Propagation = propagation,
            MonteCarloSamples = samples,
            GuardBand = guardBand,
            RequireFullyConstrained = requireFullyConstrained,
            RequireQualityGate = true,
            CoverageFactor = 2,
            ConfidenceLevel = 0.95
        });

    private static string Hole(double radius, double uncertainty) => Model($$"""
        "features":[{"id":"hole","kind":"circle","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"radius":{{radius.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"uncertainty":{{uncertainty.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}],
        "items":[{"name":"HoleDiameter","kind":"bilateral","featureId":"hole","nominal":10,"lowerTolerance":-0.05,"upperTolerance":0.05}]
        """);

    private static string Model(string body) => $$"""
        {
          "schemaVersion": 1,
          "modelId": "plate",
          "modelVersion": "1.0.0",
          "calibrationVersion": "cal-1",
          "algorithmVersion": "metrology-model-1",
          "unit": "mm",
          "frameId": "part",
          "frameFamily": "part",
          "handedness": "right",
          "partId": "PN",
          {{body}}
        }
        """;
}
