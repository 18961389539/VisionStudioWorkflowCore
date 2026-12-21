using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// contour.matchXld 改进验证（2026-12-18）：模型创建与运行时匹配分离、模型版本管理、
/// 轮廓平滑/重采样、亚像素轮廓质量、边缘极性、角度/尺度范围、遮挡与部分轮廓匹配、
/// 参与匹配点数/有效点比例/轮廓覆盖率输出、模型与后端信息，以及跨平台确定性基准。
/// </summary>
public sealed class ContourMatchImprovementTests
{
    [Fact]
    public async Task ContourMatch_CreateModelThenMatchLoadedModel_RecoversPoseAndReportsInfo()
    {
        var create = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["templateContours"] = VisionValue.Contours([Contour(House())]) }),
            Def("contour.matchXld",
                """{"operation":"createModel","samples":360,"modelVersion":"1.2","smoothIterations":1,"resampleStepPx":1.5,"polarityMode":"any","coordinateFrame":"FixtureM"}"""),
            CancellationToken.None);

        Assert.True(create.Outputs["found"].Require<bool>("found"));
        Assert.Equal("none", create.Outputs["reason"].Require<string>("reason"));
        var modelJson = create.Outputs["modelJson"].Require<string>("modelJson");
        Assert.False(string.IsNullOrWhiteSpace(modelJson));
        Assert.Equal("1.2", create.Outputs["modelVersion"].Require<string>("modelVersion"));
        Assert.Equal("contour-xld-model-v1", create.Outputs["modelSchema"].Require<string>("modelSchema"));
        Assert.Equal("managed", create.Outputs["modelBackend"].Require<string>("modelBackend"));
        Assert.Equal("created", create.Outputs["modelSource"].Require<string>("modelSource"));
        Assert.Equal("positive", create.Outputs["edgePolarity"].Require<string>("edgePolarity"));
        Assert.Equal(1d, create.Outputs["validPointRatio"].Require<double>("validPointRatio"), 9);
        Assert.InRange(create.Outputs["subpixelQuality"].Require<double>("subpixelQuality"), 0, 1);
        Assert.True(create.Outputs["contourPointCount"].Require<long>("contourPointCount") > 0);

        var document = JsonDocument.Parse(modelJson).RootElement;
        Assert.Equal("contour-xld-model-v1", document.GetProperty("schema").GetString());
        Assert.Equal("1.2", document.GetProperty("version").GetString());
        Assert.Equal("managed", document.GetProperty("backend").GetString());
        Assert.Equal(360, document.GetProperty("samples").GetInt32());
        Assert.Equal(1, document.GetProperty("smoothIterations").GetInt32());
        Assert.Equal(1.5, document.GetProperty("resampleStepPx").GetDouble(), 9);
        Assert.Equal("positive", document.GetProperty("polarity").GetString());
        Assert.Equal(360, document.GetProperty("normalized").GetArrayLength());
        Assert.Equal(360, document.GetProperty("angles").GetArrayLength());
        var fingerprint = document.GetProperty("fingerprint").GetString();
        Assert.False(string.IsNullOrWhiteSpace(fingerprint));

        var modelInfo = JsonDocument.Parse(create.Outputs["modelInfoJson"].Require<string>("modelInfoJson")).RootElement;
        Assert.Equal("created", modelInfo.GetProperty("source").GetString());
        Assert.Equal("1.2", modelInfo.GetProperty("version").GetString());
        Assert.Equal(fingerprint, modelInfo.GetProperty("fingerprint").GetString());
        Assert.Equal(create.Outputs["contourPointCount"].Require<long>("contourPointCount"),
            modelInfo.GetProperty("contourPointCount").GetInt64());

        var createdBackend = JsonDocument.Parse(create.Outputs["backendInfo"].Require<string>("backendInfo")).RootElement;
        Assert.Equal("managed", createdBackend.GetProperty("backend").GetString());
        Assert.Equal("radius-signature-contour-v1", createdBackend.GetProperty("algorithm").GetString());
        Assert.False(createdBackend.GetProperty("xldAvailable").GetBoolean());
        Assert.True(createdBackend.GetProperty("crossPlatformConsistent").GetBoolean());
        Assert.True(createdBackend.GetProperty("deterministic").GetBoolean());

        var scene = Contour(Transform(House(), 30, 1.5, 300, 200));
        var match = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([scene]), ["modelJson"] = VisionValue.String(modelJson) }),
            Def("contour.matchXld",
                """{"operation":"match","modelVersion":"1.2","samples":360,"minScore":0.8,"allowRotation":true,"scaleMinPercent":100,"scaleMaxPercent":200}"""),
            CancellationToken.None);

        Assert.True(match.Outputs["found"].Require<bool>("found"));
        Assert.True(match.Outputs["score"].Require<double>("score") > 0.9);
        Assert.InRange(Math.Abs(match.Outputs["rotationDeg"].Require<double>("rotationDeg")), 29, 31);
        Assert.Equal(1.5, match.Outputs["scale"].Require<double>("scale"), 2);
        Assert.Equal("loaded", match.Outputs["modelSource"].Require<string>("modelSource"));
        Assert.Equal("1.2", match.Outputs["modelVersion"].Require<string>("modelVersion"));
        Assert.Equal("contour-xld-model-v1", match.Outputs["modelSchema"].Require<string>("modelSchema"));
        Assert.Equal("managed", match.Outputs["modelBackend"].Require<string>("modelBackend"));
        Assert.Equal("positive", match.Outputs["edgePolarity"].Require<string>("edgePolarity"));
        Assert.True(match.Outputs["contourPointCount"].Require<long>("contourPointCount") > 0);
        Assert.Equal(match.Outputs["matchedPointCount"].Require<long>("matchedPointCount"),
            match.Outputs["inlierCount"].Require<long>("inlierCount"));
        var coverage = match.Outputs["contourCoverage"].Require<double>("contourCoverage");
        var occluded = match.Outputs["occludedPointRatio"].Require<double>("occludedPointRatio");
        Assert.InRange(coverage, 0.9, 1);
        Assert.Equal(1d - coverage, occluded, 9);
        Assert.Equal(occluded, match.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 9);
        Assert.Equal(1d, match.Outputs["validPointRatio"].Require<double>("validPointRatio"), 9);
        Assert.InRange(match.Outputs["subpixelQuality"].Require<double>("subpixelQuality"), 0, 1);

        Assert.Equal("none", match.Outputs["reason"].Require<string>("reason"));
        var diagnostics = JsonDocument.Parse(match.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal(JsonValueKind.Null, diagnostics.GetProperty("failureReason").ValueKind);
        Assert.Equal("loaded", diagnostics.GetProperty("parameters").GetProperty("modelSource").GetString());
        Assert.True(diagnostics.GetProperty("capabilities").GetProperty("modelCreateSeparated").GetBoolean());
        Assert.True(diagnostics.GetProperty("capabilities").GetProperty("modelVersioning").GetBoolean());
        Assert.True(diagnostics.GetProperty("capabilities").GetProperty("partialMatch").GetBoolean());
        var matchBackend = JsonDocument.Parse(match.Outputs["backendInfo"].Require<string>("backendInfo")).RootElement;
        Assert.True(matchBackend.GetProperty("crossPlatformConsistent").GetBoolean());

        var mismatch = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([scene]), ["modelJson"] = VisionValue.String(modelJson) }),
            Def("contour.matchXld", """{"operation":"match","modelVersion":"9.9","samples":360,"minScore":0.8}"""),
            CancellationToken.None);
        Assert.False(mismatch.Outputs["found"].Require<bool>("found"));
        Assert.Equal("model-version-mismatch", mismatch.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(0d, mismatch.Outputs["confidence"].Require<double>("confidence"));

        var invalidJson = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([scene]), ["modelJson"] = VisionValue.String("{not-json") }),
            Def("contour.matchXld", """{"operation":"match","samples":360}"""),
            CancellationToken.None);
        Assert.False(invalidJson.Outputs["found"].Require<bool>("found"));
        Assert.Equal("invalid-model-json", invalidJson.Outputs["reason"].Require<string>("reason"));

        var wrongSchemaJson = modelJson.Replace("contour-xld-model-v1", "contour-xld-model-v0");
        var wrongSchema = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([scene]), ["modelJson"] = VisionValue.String(wrongSchemaJson) }),
            Def("contour.matchXld", """{"operation":"match","samples":360}"""),
            CancellationToken.None);
        Assert.False(wrongSchema.Outputs["found"].Require<bool>("found"));
        Assert.Equal("unsupported-model-schema", wrongSchema.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task ContourMatch_SmoothingAndResamplingAreStoredInModelAndReusedAtRuntime()
    {
        var create = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["templateContours"] = VisionValue.Contours([Contour(House())]) }),
            Def("contour.matchXld",
                """{"operation":"createModel","samples":240,"modelVersion":"2.0","smoothIterations":3,"resampleStepPx":2.5}"""),
            CancellationToken.None);
        Assert.True(create.Outputs["found"].Require<bool>("found"));
        var modelJson = create.Outputs["modelJson"].Require<string>("modelJson");
        var info = JsonDocument.Parse(create.Outputs["modelInfoJson"].Require<string>("modelInfoJson")).RootElement;
        Assert.Equal(240, info.GetProperty("samples").GetInt32());
        Assert.Equal(3, info.GetProperty("smoothIterations").GetInt32());
        Assert.Equal(2.5, info.GetProperty("resampleStepPx").GetDouble(), 9);
        Assert.Equal(create.Outputs["contourPointCount"].Require<long>("contourPointCount"),
            info.GetProperty("contourPointCount").GetInt64());

        var scene = Contour(Transform(House(), 30, 1.5, 300, 200));
        var match = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([scene]), ["modelJson"] = VisionValue.String(modelJson) }),
            Def("contour.matchXld",
                """{"operation":"match","modelVersion":"2.0","minScore":0.8,"allowRotation":true}"""),
            CancellationToken.None);
        Assert.True(match.Outputs["found"].Require<bool>("found"));
        Assert.InRange(Math.Abs(match.Outputs["rotationDeg"].Require<double>("rotationDeg")), 28, 32);
        Assert.InRange(match.Outputs["scale"].Require<double>("scale"), 1.45, 1.55);
        var diagnostics = JsonDocument.Parse(match.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal(3, diagnostics.GetProperty("parameters").GetProperty("smoothIterations").GetInt32());
        Assert.Equal(2.5, diagnostics.GetProperty("parameters").GetProperty("resampleStepPx").GetDouble(), 9);
        Assert.Equal(240, diagnostics.GetProperty("parameters").GetProperty("samples").GetInt32());
    }

    [Fact]
    public async Task ContourMatch_ReportsValidPointRatioAndRejectsLowSubpixelQuality()
    {
        // 轮廓输入会先去除连续重复点；签名统计本身对重复/无效点给出有效点比例与亚像素质量。
        var duplicated = House().SelectMany(point => new[] { point, point }).ToArray();
        Assert.True(ContourSignature.TryCreate(duplicated, 360, out var duplicateSignature, out _));
        Assert.Equal(0.5, duplicateSignature.ValidPointRatio, 9);
        Assert.InRange(duplicateSignature.SubpixelQuality, 0, 0.55);

        var template = Contour(Circle(jitter: 0));
        var scene = Contour(Transform(Circle(jitter: 1), 30, 1.5, 300, 200));

        var relaxed = await Match(scene, template,
            """{"samples":360,"minScore":0.8,"allowRotation":true}""");
        Assert.True(relaxed.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1d, relaxed.Outputs["validPointRatio"].Require<double>("validPointRatio"), 9);
        var quality = relaxed.Outputs["subpixelQuality"].Require<double>("subpixelQuality");
        Assert.InRange(quality, 0, 0.9);
        Assert.True(relaxed.Outputs["contourPointCount"].Require<long>("contourPointCount") > 0);

        var gated = await Match(scene, template,
            """{"samples":360,"minScore":0.8,"allowRotation":true,"minSubpixelQuality":0.9}""");
        Assert.False(gated.Outputs["found"].Require<bool>("found"));
        Assert.Equal("subpixel-quality-below-threshold", gated.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(0d, gated.Outputs["confidence"].Require<double>("confidence"));
        Assert.Equal(1d, gated.Outputs["validPointRatio"].Require<double>("validPointRatio"), 9);
        Assert.True(gated.Outputs["subpixelQuality"].Require<double>("subpixelQuality") < 0.9);
        var diagnostics = JsonDocument.Parse(gated.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("subpixel-quality-below-threshold", diagnostics.GetProperty("failureReason").GetString());
    }

    [Fact]
    public async Task ContourMatch_EdgePolarityFiltersByContourWinding()
    {
        var normal = House();
        var reversed = normal.Reverse().ToArray();
        var normalTemplate = Contour(normal);
        var normalScene = Contour(Transform(normal, 30, 1.5, 300, 200));
        var reversedTemplate = Contour(reversed);
        var reversedScene = Contour(Transform(reversed, 30, 1.5, 300, 200));

        var any = await Match(reversedScene, reversedTemplate, """{"samples":360,"minScore":0.8,"allowRotation":true,"polarityMode":"any"}""");
        Assert.True(any.Outputs["found"].Require<bool>("found"));
        Assert.Equal("negative", any.Outputs["edgePolarity"].Require<string>("edgePolarity"));

        var positiveRejected = await Match(reversedScene, reversedTemplate,
            """{"samples":360,"minScore":0.8,"allowRotation":true,"polarityMode":"positive"}""");
        Assert.False(positiveRejected.Outputs["found"].Require<bool>("found"));
        Assert.Equal("polarity-mismatch", positiveRejected.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(0d, positiveRejected.Outputs["confidence"].Require<double>("confidence"));

        var negativeAccepted = await Match(reversedScene, reversedTemplate,
            """{"samples":360,"minScore":0.8,"allowRotation":true,"polarityMode":"negative"}""");
        Assert.True(negativeAccepted.Outputs["found"].Require<bool>("found"));
        Assert.Equal("negative", negativeAccepted.Outputs["edgePolarity"].Require<string>("edgePolarity"));

        var positiveAccepted = await Match(normalScene, normalTemplate,
            """{"samples":360,"minScore":0.8,"allowRotation":true,"polarityMode":"positive"}""");
        Assert.True(positiveAccepted.Outputs["found"].Require<bool>("found"));
        Assert.Equal("positive", positiveAccepted.Outputs["edgePolarity"].Require<string>("edgePolarity"));

        var negativeRejected = await Match(normalScene, normalTemplate,
            """{"samples":360,"minScore":0.8,"allowRotation":true,"polarityMode":"negative"}""");
        Assert.False(negativeRejected.Outputs["found"].Require<bool>("found"));
        Assert.Equal("polarity-mismatch", negativeRejected.Outputs["reason"].Require<string>("reason"));

        var created = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["templateContours"] = VisionValue.Contours([reversedTemplate]) }),
            Def("contour.matchXld", """{"operation":"createModel","samples":360,"modelVersion":"1.0","polarityMode":"negative"}"""),
            CancellationToken.None);
        Assert.Equal("negative", created.Outputs["edgePolarity"].Require<string>("edgePolarity"));
        var loaded = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new()
            {
                ["contours"] = VisionValue.Contours([reversedScene]),
                ["modelJson"] = VisionValue.String(created.Outputs["modelJson"].Require<string>("modelJson"))
            }),
            Def("contour.matchXld", """{"samples":360,"minScore":0.8,"allowRotation":true,"polarityMode":"negative"}"""),
            CancellationToken.None);
        Assert.True(loaded.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task ContourMatch_PartialMatchReportsCoverageOcclusionAndHonoursMaxOcclusion()
    {
        var star = Star();
        var template = Contour(star);
        var scenePoints = Transform(star, 25, 1.4, 300, 220);
        const double centreX = 300, centreY = 220;
        // 将连续约 30% 的轮廓点向中心压入，模拟被遮挡/缺失的弧段。
        var start1 = (int)(scenePoints.Length * 0.10);
        var end1 = (int)(scenePoints.Length * 0.25);
        var start2 = (int)(scenePoints.Length * 0.60);
        var end2 = (int)(scenePoints.Length * 0.75);
        for (var index = 0; index < scenePoints.Length; index++)
        {
            if (index < start1 || index >= end1 && index < start2 || index >= end2) continue;
            var point = scenePoints[index];
            scenePoints[index] = new VisionPoint2D(
                centreX + (point.X - centreX) * 0.6,
                centreY + (point.Y - centreY) * 0.6);
        }
        var scene = Contour(scenePoints);

        var partial = await Match(scene, template,
            """{"samples":360,"minScore":0.3,"allowRotation":true,"partialMatch":true,"inlierTolerance":0.15}""");
        Assert.True(partial.Outputs["found"].Require<bool>("found"));
        var coverage = partial.Outputs["contourCoverage"].Require<double>("contourCoverage");
        var occluded = partial.Outputs["occludedPointRatio"].Require<double>("occludedPointRatio");
        Assert.True(coverage is >= 0.5 and <= 0.9,
            $"coverage={coverage}, occluded={occluded}, score={partial.Outputs["score"].Require<double>("score")}, rotation={partial.Outputs["rotationDeg"].Require<double>("rotationDeg")}, scale={partial.Outputs["scale"].Require<double>("scale")}");
        Assert.InRange(occluded, 0.1, 0.5);
        Assert.Equal(1d - coverage, occluded, 9);
        Assert.Equal(occluded, partial.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 9);
        var matched = partial.Outputs["matchedPointCount"].Require<long>("matchedPointCount");
        Assert.Equal(matched, partial.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.Equal((long)Math.Round(coverage * 360), matched);
        Assert.InRange(Math.Abs(partial.Outputs["rotationDeg"].Require<double>("rotationDeg")), 15, 35);
        var diagnostics = JsonDocument.Parse(partial.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Contains("contourCoverage", diagnostics.GetProperty("scoreSemantics").GetString());
        Assert.True(diagnostics.GetProperty("parameters").GetProperty("partialMatch").GetBoolean());

        var legacy = await Match(scene, template, """{"samples":360,"minScore":0.3,"allowRotation":true}""");
        Assert.True(legacy.Outputs["found"].Require<bool>("found"));
        var legacyCoverage = legacy.Outputs["contourCoverage"].Require<double>("contourCoverage");
        var legacyOccluded = legacy.Outputs["occludedPointRatio"].Require<double>("occludedPointRatio");
        Assert.InRange(legacyCoverage, 0, 1);
        Assert.Equal(1d - legacyCoverage, legacyOccluded, 9);
        Assert.Equal(legacyOccluded, legacy.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 9);

        var rejected = await Match(scene, template,
            """{"samples":360,"minScore":0.3,"allowRotation":true,"partialMatch":true,"inlierTolerance":0.15,"maxOcclusionRatio":0.05}""");
        Assert.False(rejected.Outputs["found"].Require<bool>("found"));
        Assert.Equal("max-occlusion-ratio", rejected.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(0d, rejected.Outputs["confidence"].Require<double>("confidence"));
        Assert.InRange(rejected.Outputs["occludedPointRatio"].Require<double>("occludedPointRatio"), 0.1, 0.5);
        var rejectedDiagnostics = JsonDocument.Parse(rejected.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("max-occlusion-ratio", rejectedDiagnostics.GetProperty("failureReason").GetString());
    }

    [Fact]
    public async Task ContourMatch_AngleWindowRestrictsRotationSearch()
    {
        var template = Contour(Star());
        var scene = Contour(Transform(Star(), 25, 1.4, 300, 220));

        var hit = await Match(scene, template,
            """{"samples":360,"minScore":0.95,"allowRotation":true,"angleStartDeg":0,"angleEndDeg":60,"angleStepDeg":0.5}""");
        Assert.True(hit.Outputs["found"].Require<bool>("found"));
        Assert.InRange(Math.Abs(hit.Outputs["rotationDeg"].Require<double>("rotationDeg")), 20, 30);

        var miss = await Match(scene, template,
            """{"samples":360,"minScore":0.95,"allowRotation":true,"angleStartDeg":90,"angleEndDeg":180,"angleStepDeg":0.5}""");
        Assert.False(miss.Outputs["found"].Require<bool>("found"),
            $"score={miss.Outputs["score"].Require<double>("score")}, rotation={miss.Outputs["rotationDeg"].Require<double>("rotationDeg")}");
        Assert.Equal("score-below-threshold", miss.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task ContourMatch_CrossPlatformBenchmark_IsDeterministicAndThresholdStable()
    {
        var template = Contour(House());
        var scene = Contour(Transform(House(), 30, 1.5, 300, 200));
        const string matchParams = """{"operation":"match","modelVersion":"1.0","samples":360,"minScore":0.8,"allowRotation":true,"coordinateFrame":"Bench"}""";

        var inlineRuns = new List<(double Score, double Rotation, double Scale)>();
        NodeExecutorResult? lastInline = null;
        for (var run = 0; run < 3; run++)
        {
            var result = await Match(scene, template, matchParams);
            Assert.True(result.Outputs["found"].Require<bool>("found"));
            inlineRuns.Add((
                result.Outputs["score"].Require<double>("score"),
                result.Outputs["rotationDeg"].Require<double>("rotationDeg"),
                result.Outputs["scale"].Require<double>("scale")));
            lastInline = result;
        }
        foreach (var run in inlineRuns)
        {
            Assert.Equal(inlineRuns[0].Score, run.Score, 12);
            Assert.Equal(inlineRuns[0].Rotation, run.Rotation, 12);
            Assert.Equal(inlineRuns[0].Scale, run.Scale, 12);
        }
        var inline = lastInline!;

        var created = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["templateContours"] = VisionValue.Contours([template]) }),
            Def("contour.matchXld", """{"operation":"createModel","samples":360,"modelVersion":"1.0"}"""),
            CancellationToken.None);
        var loaded = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new()
            {
                ["contours"] = VisionValue.Contours([scene]),
                ["modelJson"] = VisionValue.String(created.Outputs["modelJson"].Require<string>("modelJson"))
            }),
            Def("contour.matchXld", matchParams),
            CancellationToken.None);
        Assert.True(loaded.Outputs["found"].Require<bool>("found"));
        Assert.Equal("inline", inline.Outputs["modelSource"].Require<string>("modelSource"));
        Assert.Equal("loaded", loaded.Outputs["modelSource"].Require<string>("modelSource"));
        Assert.Equal(inlineRuns[0].Score, loaded.Outputs["score"].Require<double>("score"), 9);
        Assert.Equal(inlineRuns[0].Rotation, loaded.Outputs["rotationDeg"].Require<double>("rotationDeg"), 9);
        Assert.Equal(inlineRuns[0].Scale, loaded.Outputs["scale"].Require<double>("scale"), 9);

        foreach (var result in new[] { inline, loaded })
        {
            var backend = JsonDocument.Parse(result.Outputs["backendInfo"].Require<string>("backendInfo")).RootElement;
            Assert.Equal("managed", backend.GetProperty("backend").GetString());
            Assert.Equal("radius-signature-contour-v1", backend.GetProperty("algorithm").GetString());
            Assert.Equal("cross-platform-managed", backend.GetProperty("platform").GetString());
            Assert.Equal("ContourMatchCrossPlatformBenchmark", backend.GetProperty("benchmarkSuite").GetString());
            Assert.Equal("normalized-radius-rms", backend.GetProperty("thresholdProfile").GetString());
            Assert.False(backend.GetProperty("xldAvailable").GetBoolean());
            Assert.True(backend.GetProperty("crossPlatformConsistent").GetBoolean());
            Assert.True(backend.GetProperty("deterministic").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(backend.GetProperty("os").GetString()));
        }

        var score = inlineRuns[0].Score;
        Assert.True(score < 1d, $"clean match score should stay below 1 for threshold boundary check, got {score}");
        var below = Math.Max(0d, score - 0.002);
        var above = Math.Min(1d, score + 0.002);
        var acceptedInline = await Match(scene, template, matchParams.Replace("0.8", below.ToString("R")));
        var acceptedLoaded = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new()
            {
                ["contours"] = VisionValue.Contours([scene]),
                ["modelJson"] = VisionValue.String(created.Outputs["modelJson"].Require<string>("modelJson"))
            }),
            Def("contour.matchXld", matchParams.Replace("0.8", below.ToString("R"))),
            CancellationToken.None);
        var rejectedInline = await Match(scene, template, matchParams.Replace("0.8", above.ToString("R")));
        var rejectedLoaded = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new()
            {
                ["contours"] = VisionValue.Contours([scene]),
                ["modelJson"] = VisionValue.String(created.Outputs["modelJson"].Require<string>("modelJson"))
            }),
            Def("contour.matchXld", matchParams.Replace("0.8", above.ToString("R"))),
            CancellationToken.None);

        foreach (var accepted in new[] { acceptedInline, acceptedLoaded })
        {
            Assert.True(accepted.Outputs["found"].Require<bool>("found"));
            Assert.Equal("none", accepted.Outputs["reason"].Require<string>("reason"));
        }
        foreach (var rejected in new[] { rejectedInline, rejectedLoaded })
        {
            Assert.False(rejected.Outputs["found"].Require<bool>("found"));
            Assert.Equal("score-below-threshold", rejected.Outputs["reason"].Require<string>("reason"));
        }
    }

    // ---------------------------------------------------------------- 辅助

    private static NodeDefinition Def(string type, string json)
        => new("n1", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Match(VisionContour scene, VisionContour template, string json)
        => await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([scene]), ["templateContours"] = VisionValue.Contours([template]) }),
            Def("contour.matchXld", json), CancellationToken.None);

    private static VisionContour Contour(params VisionPoint2D[] points)
        => new(0, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1));

    private static VisionPoint2D[] House() =>
        [new(0, 0), new(40, 0), new(40, 30), new(20, 50), new(0, 30)];

    private static VisionPoint2D[] Star()
    {
        const int count = 180;
        var points = new VisionPoint2D[count];
        for (var index = 0; index < count; index++)
        {
            var theta = 2 * Math.PI * index / count;
            var radius = 50 * (1 + 0.18 * Math.Sin(3 * theta) + 0.10 * Math.Cos(2 * theta) + 0.05 * Math.Sin(5 * theta + 0.7));
            points[index] = new VisionPoint2D(radius * Math.Cos(theta), radius * Math.Sin(theta));
        }
        return points;
    }

    private static VisionPoint2D[] Circle(int count = 180, double radius = 50, double jitter = 0)
    {
        var points = new VisionPoint2D[count];
        for (var index = 0; index < count; index++)
        {
            var theta = 2 * Math.PI * index / count;
            var r = radius + (index % 2 == 0 ? jitter : -jitter);
            points[index] = new VisionPoint2D(r * Math.Cos(theta), r * Math.Sin(theta));
        }
        return points;
    }

    private static VisionPoint2D[] Transform(VisionPoint2D[] points, double degrees, double scale, double cx, double cy)
    {
        var radians = degrees * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var centerX = points.Average(p => p.X);
        var centerY = points.Average(p => p.Y);
        return points.Select(p =>
        {
            var dx = (p.X - centerX) * scale;
            var dy = (p.Y - centerY) * scale;
            return new VisionPoint2D(cx + dx * cos - dy * sin, cy + dx * sin + dy * cos);
        }).ToArray();
    }
}
