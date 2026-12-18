using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>计量口径类改进项的行为覆盖（2026-12-18）。</summary>
public sealed class MetrologyImprovementTests
{
    private static NodeDefinition Def(string type, object? settings = null)
        => new("test", type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(settings ?? new { })));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static string Reason(NodeExecutorResult result)
        => result.Summary.TryGetValue("reason", out var reason) ? Convert.ToString(reason) ?? "" : "";

    private static VisionContour Contour(params VisionPoint2D[] pts)
        => new(0, pts, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1));

    private const string Model = """
        {
          "schemaVersion": 1, "modelId": "plate", "modelVersion": "1.0.0", "unit": "mm",
          "frameId": "part", "frameFamily": "part", "handedness": "right", "partId": "PN",
          "features": [{"id":"hole","kind":"circle","frameId":"part","frameFamily":"part","unit":"mm","handedness":"right","partId":"PN","qualityPassed":true,"x":0,"y":0,"radius":5.015}],
          "datums": [],
          "constructions": [],
          "items": [{"name":"HoleDiameter","kind":"bilateral","featureId":"hole","nominal":10,"lowerTolerance":-0.05,"upperTolerance":0.05}]
        }
        """;

    [Fact]
    public async Task MetrologyModel_DeclaresPlanarProjectionAndRequires3DChain()
    {
        var result = await new MetrologyModelNode().ExecuteAsync(
            Ctx(new()), Def("measure.metrologyModel", new { modelJson = Model }), CancellationToken.None);
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("planar-projection", result.Outputs["spatialScope"].Require<string>("spatialScope"));
        Assert.Equal("2d-planar-projection", result.Outputs["projectionAssumption"].Require<string>("projectionAssumption"));
        Assert.False(result.Outputs["cmmEquivalent"].Require<bool>("cmmEquivalent"));
        Assert.False(result.Outputs["threeDSupported"].Require<bool>("threeDSupported"));
        using var assumptions = JsonDocument.Parse(result.Outputs["assumptionsJson"].Require<string>("assumptionsJson"));
        Assert.False(assumptions.RootElement.GetProperty("cmmEquivalent").GetBoolean());
        Assert.Contains("3dCalibration", assumptions.RootElement.GetProperty("threeDChainRequired").EnumerateArray().Select(x => x.GetString()));

        var blocked = await new MetrologyModelNode().ExecuteAsync(
            Ctx(new()), Def("measure.metrologyModel", new { modelJson = Model, require3D = true }), CancellationToken.None);
        Assert.False(blocked.Outputs["found"].Require<bool>("found"));
        Assert.False(blocked.Outputs["computed"].Require<bool>("computed"));
        Assert.Contains("3d-chain-required", (string[])blocked.Summary["errorCodes"]!);
        Assert.Equal("planar-projection", blocked.Outputs["spatialScope"].Require<string>("spatialScope"));
    }

    [Fact]
    public async Task Thread_FlankGeometryDerivesPitchDiameterWithErrorBound()
    {
        // 公制 60° 基本牙型（P=2）：顶宽 0.25、牙侧水平投影 0.625、根宽 0.5；牙深 0.625H=1.0825。
        const double pitch = 2, majorZ = 5;
        var rootZ = majorZ - 5.0 / 8.0 * (pitch / (2 * Math.Tan(Math.PI / 6)));
        var points = new List<VisionPoint2D>();
        for (var x = 0.0; x <= pitch * 8; x += 0.02)
        {
            var phase = x % pitch;
            double z;
            if (phase < 0.25) z = majorZ;
            else if (phase < 0.875) z = majorZ - (phase - 0.25) / 0.625 * (majorZ - rootZ);
            else if (phase < 1.375) z = rootZ;
            else z = rootZ + (phase - 1.375) / 0.625 * (majorZ - rootZ);
            points.Add(new VisionPoint2D(x, z));
        }
        var result = await new ThreadMeasurementNode().ExecuteAsync(
            Ctx(new()
            {
                ["contours"] = VisionValue.Contours([Contour(points.ToArray())]),
                ["axis"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(pitch * 8, 0)))
            }),
            Def("measure.thread", new { polarity = "profile", minCrests = 3, sampleStep = 0.05 }), CancellationToken.None);

        Assert.True(result.Outputs["found"].Require<bool>("found"), Reason(result));
        Assert.InRange(result.Outputs["pitch"].Require<double>("pitch"), 1.9, 2.1);
        Assert.InRange(result.Outputs["flankIncludedAngleDeg"].Require<double>("flankIncludedAngleDeg"), 54, 66);
        Assert.True(result.Outputs["pitchDiameterGeometryValid"].Require<bool>("pitchDiameterGeometryValid"));
        Assert.Equal("flankAnglePitchBasicProfile", result.Outputs["pitchDiameterMethod"].Require<string>("pitchDiameterMethod"));
        // 基本牙型：d2 = d - 0.64952 P ≈ 10 - 1.299 = 8.701
        Assert.InRange(result.Outputs["pitchDiameter"].Require<double>("pitchDiameter"), 8.4, 9.0);
        var bound = result.Outputs["pitchDiameterErrorBoundPx"].Require<double>("pitchDiameterErrorBoundPx");
        Assert.True(bound > 0 && bound < 0.5);
        Assert.Equal(result.Outputs["pitchDiameter"].Require<double>("pitchDiameter") - bound,
            result.Outputs["pitchDiameterErrorIntervalLower"].Require<double>("pitchDiameterErrorIntervalLower"), 8);
        Assert.False(result.Outputs["certifiedUseAllowed"].Require<bool>("certifiedUseAllowed"));
    }

    [Fact]
    public async Task Gear_HelicalParametersProduceTransverseGeometryAndAudit()
    {
        var result = await new SpurGearNode().ExecuteAsync(Ctx(new()),
            Def("measure.gear", new { module = 2, teeth = 20, pressureAngleDeg = 20, helixAngleDeg = 15, helixHand = "left" }),
            CancellationToken.None);

        Assert.True(result.Outputs["found"].Require<bool>("found"), Reason(result));
        var beta = 15 * Math.PI / 180;
        var alphaT = Math.Atan(Math.Tan(20 * Math.PI / 180) / Math.Cos(beta));
        var d = 2 * 20 / Math.Cos(beta);
        Assert.Equal(d, result.Outputs["pitchDiameter"].Require<double>("pitchDiameter"), 6);
        Assert.Equal(2 / Math.Cos(beta), result.Outputs["transverseModule"].Require<double>("transverseModule"), 6);
        Assert.Equal(alphaT * 180 / Math.PI, result.Outputs["transversePressureAngleDeg"].Require<double>("transversePressureAngleDeg"), 6);
        Assert.Equal(d * Math.Cos(alphaT), result.Outputs["baseDiameter"].Require<double>("baseDiameter"), 6);
        Assert.Equal("helical", result.Outputs["gearType"].Require<string>("gearType"));
        Assert.Equal("left", result.Outputs["helixHand"].Require<string>("helixHand"));
        Assert.False(result.Outputs["helixAssumedZero"].Require<bool>("helixAssumedZero"));
        Assert.Equal("ISO 21771 involute helical (normal module)", result.Outputs["formulaStandard"].Require<string>("formulaStandard"));
        Assert.True(result.Outputs["spanLength"].Require<double>("spanLength") > 0);
        using var audit = JsonDocument.Parse(result.Outputs["formulaAuditJson"].Require<string>("formulaAuditJson"));
        Assert.Equal(15, audit.RootElement.GetProperty("helixAngleDeg").GetDouble(), 6);
        Assert.Equal("left", audit.RootElement.GetProperty("helixHand").GetString());
    }

    [Fact]
    public async Task ProfileFilter_CircleNominalFormRemovesArcFormFromWaviness()
    {
        var points = Enumerable.Range(0, 121).Select(i =>
        {
            var angle = (200 + i * 140.0 / 120) * Math.PI / 180;
            var r = 40 + 0.05 * Math.Sin(i * 0.9);
            return new VisionPoint2D(50 + r * Math.Cos(angle), 50 + r * Math.Sin(angle));
        }).ToArray();
        var context = Ctx(new() { ["contours"] = VisionValue.Contours([Contour(points)]) });
        var executor = new ProfileFilterNode();
        var settings = new { cutoffWavelength = 8, sampleStep = 0.8, endEffect = "reflect" };
        var raw = await executor.ExecuteAsync(context, Def("measure.profileFilter", settings), CancellationToken.None);
        var fitted = await executor.ExecuteAsync(context, Def("measure.profileFilter", new { cutoffWavelength = 8, sampleStep = 0.8, endEffect = "reflect", nominalForm = "circle" }), CancellationToken.None);

        Assert.True(fitted.Outputs["found"].Require<bool>("found"), Reason(fitted));
        Assert.True(raw.Outputs["wavinessPeak"].Require<double>("wavinessPeak") > 1);
        Assert.True(fitted.Outputs["wavinessPeak"].Require<double>("wavinessPeak") < raw.Outputs["wavinessPeak"].Require<double>("wavinessPeak") / 3);
        Assert.Equal("circle", fitted.Outputs["nominalForm"].Require<string>("nominalForm"));
        Assert.True(fitted.Outputs["nominalFormApplied"].Require<bool>("nominalFormApplied"));
        using var fit = JsonDocument.Parse(fitted.Outputs["nominalFormJson"].Require<string>("nominalFormJson"));
        Assert.InRange(fit.RootElement.GetProperty("radius").GetDouble(), 39, 41);
    }

    [Fact]
    public async Task ProfileFilter_SplineNominalFormRemovesQuadraticShape()
    {
        var points = Enumerable.Range(0, 101).Select(i =>
        {
            var u = i * 1.0;
            var z = 5 * Math.Sin(2 * Math.PI * u / 2.0) + 0.004 * u * u;
            return new VisionPoint2D(u, z);
        }).ToArray();
        var context = Ctx(new() { ["contours"] = VisionValue.Contours([Contour(points)]) });
        var fitted = await new ProfileFilterNode().ExecuteAsync(context,
            Def("measure.profileFilter", new { cutoffWavelength = 8, sampleStep = 0.5, nominalForm = "spline", nominalSplineSegments = 6 }),
            CancellationToken.None);
        Assert.True(fitted.Outputs["found"].Require<bool>("found"), Reason(fitted));
        using var fit = JsonDocument.Parse(fitted.Outputs["nominalFormJson"].Require<string>("nominalFormJson"));
        Assert.Equal("spline", fit.RootElement.GetProperty("form").GetString());
        Assert.True(fitted.Outputs["nominalFormRms"].Require<double>("nominalFormRms") < 1.5);
    }

    [Fact]
    public async Task Roughness_PreChecksInputStraightnessAndWarnsOnFormContamination()
    {
        // 圆弧轮廓（半径 80 的 20° 弧）：形状误差远大于粗糙度，应被直线度前置校验识别。
        var curved = Enumerable.Range(0, 101).Select(i =>
        {
            var angle = (80 + i * 20.0 / 100) * Math.PI / 180;
            var r = 80 + 0.05 * Math.Sin(i * 0.8);
            return new VisionPoint2D(50 + r * Math.Cos(angle), 50 + r * Math.Sin(angle));
        }).ToArray();
        var context = Ctx(new() { ["contours"] = VisionValue.Contours([Contour(curved)]) });
        var executor = new ProfileRoughnessNode();
        var warn = await executor.ExecuteAsync(context,
            Def("measure.roughness", new { cutoffWavelength = 8, sampleStep = 0.5 }), CancellationToken.None);
        Assert.True(warn.Outputs["found"].Require<bool>("found"));
        Assert.True(warn.Outputs["inputStraightnessPeakPx"].Require<double>("inputStraightnessPeakPx") > 0.5);
        Assert.True(warn.Outputs["straightnessWarning"].Require<bool>("straightnessWarning"));
        Assert.Equal("form-deviation-exceeds-roughness", warn.Outputs["straightnessWarningReason"].Require<string>("straightnessWarningReason"));

        var rejected = await executor.ExecuteAsync(context,
            Def("measure.roughness", new { cutoffWavelength = 8, sampleStep = 0.5, maxInputStraightness = 0.2 }), CancellationToken.None);
        Assert.False(rejected.Outputs["found"].Require<bool>("found"));
        Assert.Equal("input-profile-not-straight", rejected.Summary["reason"]);
        Assert.False(rejected.Outputs["inputStraightnessOk"].Require<bool>("inputStraightnessOk"));
    }

    [Fact]
    public async Task Stackup_CorrelatedRssUsesCovarianceMatrix()
    {
        const string chain = """[{"name":"a","nominal":10,"plus":0.02,"minus":0.02,"sign":1},{"name":"b","nominal":10,"plus":0.02,"minus":0.02,"sign":1}]""";
        var independent = await new ToleranceStackupNode().ExecuteAsync(Ctx(new()),
            Def("tolerance.stackup", new { contributionsJson = chain, method = "rss", assumeIndependent = true, assumeSixSigma = true, gateMode = "interval", targetNominal = 20, tolerance = 0.3, unit = "mm" }), CancellationToken.None);
        var correlated = await new ToleranceStackupNode().ExecuteAsync(Ctx(new()),
            Def("tolerance.stackup", new { contributionsJson = chain, method = "rss", assumeSixSigma = true, gateMode = "interval", targetNominal = 20, tolerance = 0.3, correlationsJson = "[[1,1],[1,1]]", unit = "mm" }), CancellationToken.None);

        var sigma = 0.04 / 6;
        Assert.Equal(6 * Math.Sqrt(2) * sigma, independent.Outputs["rssTolerance"].Require<double>("rssTolerance"), 6);
        Assert.True(correlated.Outputs["correlationsUsed"].Require<bool>("correlationsUsed"));
        Assert.Equal("correlatedThreeSigmaWithMeanShift", correlated.Outputs["limitModel"].Require<string>("limitModel"));
        Assert.Equal(12 * sigma, correlated.Outputs["rssTolerance"].Require<double>("rssTolerance"), 6);
        Assert.True(correlated.Outputs["assumptionsDeclared"].Require<bool>("assumptionsDeclared"));
        Assert.True(correlated.Outputs["withinTolerance"].Require<bool>("withinTolerance"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ToleranceStackupNode().ExecuteAsync(Ctx(new()),
                Def("tolerance.stackup", new { contributionsJson = chain, method = "rss", assumeIndependent = true, assumeSixSigma = true, correlationsJson = "[{\"i\":0,\"j\":1,\"rho\":0.5}]", unit = "mm" }), CancellationToken.None));

        // 非半正定矩阵必须拒绝
        const string three = """[{"name":"a","nominal":0,"plus":0.02,"minus":0.02,"sign":1},{"name":"b","nominal":0,"plus":0.02,"minus":0.02,"sign":1},{"name":"c","nominal":0,"plus":0.02,"minus":0.02,"sign":1}]""";
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ToleranceStackupNode().ExecuteAsync(Ctx(new()),
                Def("tolerance.stackup", new { contributionsJson = three, method = "rss", assumeSixSigma = true, correlationsJson = "[[1,0.9,0.9],[0.9,1,-0.9],[0.9,-0.9,1]]", unit = "mm" }), CancellationToken.None));
    }

    [Fact]
    public async Task Stackup_MonteCarloIsDeterministicAndReportsQuantiles()
    {
        const string chain = """[{"name":"a","nominal":10,"plus":0.02,"minus":0.02,"sign":1},{"name":"b","nominal":10,"plus":0.02,"minus":0.02,"sign":1}]""";
        var settings = new
        {
            contributionsJson = chain, method = "monteCarlo", assumeSixSigma = true,
            correlationsJson = "[{\"i\":0,\"j\":1,\"rho\":0.6}]", monteCarloSamples = 40000,
            monteCarloSeed = 2026, confidenceLevel = 0.95, unit = "mm"
        };
        var first = await new ToleranceStackupNode().ExecuteAsync(Ctx(new()), Def("tolerance.stackup", settings), CancellationToken.None);
        var second = await new ToleranceStackupNode().ExecuteAsync(Ctx(new()), Def("tolerance.stackup", settings), CancellationToken.None);

        Assert.True(first.Outputs["found"].Require<bool>("found"));
        Assert.Equal("monteCarloCorrelated", first.Outputs["limitModel"].Require<string>("limitModel"));
        Assert.Equal(40000L, first.Outputs["monteCarloSampleCount"].Require<long>("monteCarloSampleCount"));
        Assert.Equal(first.Outputs["monteCarloUpper"].Require<double>("monteCarloUpper"), second.Outputs["monteCarloUpper"].Require<double>("monteCarloUpper"), 12);
        var sigma = 0.04 / 6;
        var expectedSigma = Math.Sqrt(1 + 1 + 2 * 0.6) * sigma;
        Assert.InRange(first.Outputs["monteCarloStdDev"].Require<double>("monteCarloStdDev"), expectedSigma * 0.94, expectedSigma * 1.06);
        var upper = first.Outputs["monteCarloUpper"].Require<double>("monteCarloUpper");
        var lower = first.Outputs["monteCarloLower"].Require<double>("monteCarloLower");
        Assert.Equal(20d, first.Outputs["monteCarloMean"].Require<double>("monteCarloMean"), 1);
        Assert.True(upper - lower > 2 * expectedSigma);
        Assert.Equal(upper, first.Outputs["upperLimit"].Require<double>("upperLimit"), 12);
        Assert.Equal(lower, first.Outputs["lowerLimit"].Require<double>("lowerLimit"), 12);
    }
}
