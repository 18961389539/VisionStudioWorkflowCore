using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// coordinate.transformConstant 扩展契约（2026-12-18）：
/// 版本/资产/有效期、发布导出与 SHA-256 哈希、expectedHash 防运行期无审计修改、
/// 平移/旋转/缩放分别配置、2x3/3x3 矩阵导入导出。
/// </summary>
public sealed class CoordinateTransformConstantTests
{
    private static NodeDefinition Def(string json)
        => new("test", "coordinate.transformConstant", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx() => new(new Dictionary<string, VisionValue>());

    private static async Task<NodeExecutorResult> Run(string parameters)
        => await new ConstantTransformNode().ExecuteAsync(Ctx(), Def(parameters), CancellationToken.None);

    private static async Task<InvalidOperationException> Fail(string parameters, string expectedCode)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(parameters));
        Assert.StartsWith($"coordinate.transformConstant errorCode={expectedCode}:", error.Message);
        return error;
    }

    private static string Params(object values) => JsonSerializer.Serialize(values);

    [Fact]
    public async Task Defaults_PreserveLegacyRigidTransformAndExposeIntegrityFields()
    {
        var result = await Run("""{"x":10,"y":20,"angleDeg":30,"sourceFrame":"Workpiece","targetFrame":"RobotBase","unit":"mm"}""");
        var transform = result.Outputs["transform"].Require<VisionTransform2D>("transform");
        var mapped = transform.Apply(new VisionPoint2D(1, 0));
        Assert.Equal(10 + Math.Cos(Math.PI / 6), mapped.X, 9);
        Assert.Equal(20 + Math.Sin(Math.PI / 6), mapped.Y, 9);
        Assert.Equal(1d, result.Outputs["scaleX"].Require<double>("scaleX"), 9);
        Assert.Equal(1d, result.Outputs["scaleY"].Require<double>("scaleY"), 9);
        Assert.Equal(1d, result.Outputs["determinant"].Require<double>("determinant"), 9);
        Assert.Equal("unbounded", result.Outputs["validityStatus"].Require<string>("validityStatus"));
        Assert.Equal("inline", result.Outputs["assetSource"].Require<string>("assetSource"));
        Assert.Equal("", result.Outputs["version"].Require<string>("version"));
        Assert.Equal("", result.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));
        Assert.False(result.Outputs["hashVerified"].Require<bool>("hashVerified"));

        var hash = result.Outputs["transformHash"].Require<string>("transformHash");
        Assert.Equal(64, hash.Length);
        using var export = JsonDocument.Parse(result.Outputs["exportJson"].Require<string>("exportJson"));
        Assert.Equal(hash, export.RootElement.GetProperty("hash").GetString());
        Assert.Equal("coordinate.transformConstant", export.RootElement.GetProperty("kind").GetString());
        Assert.Equal("components", export.RootElement.GetProperty("inputMode").GetString());
        using var matrix3 = JsonDocument.Parse(result.Outputs["matrix3x3Json"].Require<string>("matrix3x3Json"));
        Assert.Equal(9, matrix3.RootElement.GetArrayLength());
        using var matrix2 = JsonDocument.Parse(result.Outputs["matrixJson"].Require<string>("matrixJson"));
        Assert.Equal("rowMajor", matrix2.RootElement.GetProperty("order").GetString());
        Assert.Equal(6, matrix2.RootElement.GetProperty("values").GetArrayLength());
    }

    [Fact]
    public async Task TranslationRotationScale_AreIndependentlyConfigurable()
    {
        var result = await Run("""{"x":5,"y":-3,"angleDeg":90,"scaleX":2,"scaleY":3}""");
        var transform = result.Outputs["transform"].Require<VisionTransform2D>("transform");
        // p' = R(90) * diag(2,3) * p + t : (1,1) -> (2,3) rotated -> (-3,2) -> (2,-1)
        var mapped = transform.Apply(new VisionPoint2D(1, 1));
        Assert.Equal(2d, mapped.X, 9);
        Assert.Equal(-1d, mapped.Y, 9);
        Assert.Equal(6d, result.Outputs["determinant"].Require<double>("determinant"), 9);
        Assert.Equal(2d, result.Outputs["scaleX"].Require<double>("scaleX"), 9);
        Assert.Equal(3d, result.Outputs["scaleY"].Require<double>("scaleY"), 9);
        Assert.Contains("non-rigid-transform", result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));

        await Fail("""{"scaleX":0}""", "degenerateTransform");

        var mirrored = await Run("""{"scaleX":-1}""");
        Assert.Equal(-1d, mirrored.Outputs["determinant"].Require<double>("determinant"), 9);
        Assert.Contains("handedness-changed", mirrored.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
    }

    [Fact]
    public async Task MatrixImport_Accepts2x3And3x3BothOrdersAndExportsCanonicalMatrix()
    {
        var row = await Run("""{"matrixJson":"[2,0,10,0,3,20]"}""");
        var rowTransform = row.Outputs["transform"].Require<VisionTransform2D>("transform");
        Assert.Equal(12d, rowTransform.Apply(new VisionPoint2D(1, 1)).X, 9);
        Assert.Equal(23d, rowTransform.Apply(new VisionPoint2D(1, 1)).Y, 9);
        Assert.Equal(2d, row.Outputs["scaleX"].Require<double>("scaleX"), 9);
        Assert.Equal(3d, row.Outputs["scaleY"].Require<double>("scaleY"), 9);
        Assert.Equal(0d, row.Outputs["angleDeg"].Require<double>("angleDeg"), 9);
        Assert.Equal(10d, row.Outputs["x"].Require<double>("x"), 9);
        Assert.Equal(20d, row.Outputs["y"].Require<double>("y"), 9);
        Assert.True(row.Outputs["residual"].Require<double>("residual") < 1e-12);

        var column = await Run("""{"matrixJson":"[2,0,0,3,10,20]","matrixOrder":"columnMajor"}""");
        Assert.Equal(12d, column.Outputs["transform"].Require<VisionTransform2D>("transform").Apply(new VisionPoint2D(1, 1)).X, 9);

        // 3x3 齐次：R(90)+t(5,7)，列主序 [0,1,0, -1,0,0, 5,7,1]
        var homogeneous = await Run("""{"matrixJson":"[0,1,0,-1,0,0,5,7,1]","matrixOrder":"columnMajor"}""");
        var mapped = homogeneous.Outputs["transform"].Require<VisionTransform2D>("transform").Apply(new VisionPoint2D(1, 0));
        Assert.Equal(5d, mapped.X, 9);
        Assert.Equal(8d, mapped.Y, 9);
        Assert.Equal(90d, homogeneous.Outputs["angleDeg"].Require<double>("angleDeg"), 9);

        await Fail("""{"matrixJson":"[0,1,0,-1,0,0,5,7,1]","matrixOrder":"rowMajor"}""", "matrixOrderMismatch");
        await Fail("""{"matrixJson":"[[1,0,0],[0,1,0]]"}""", "invalidMatrix");
        await Fail("""{"matrixJson":"[1,0.5,0,0,1,0]"}""", "unsupportedMatrix");
        await Fail("""{"matrixJson":"[1,0,0,0,1,0]","x":1}""", "conflictingInputs");
        await Fail("""{"matrixOrder":"columnMajor"}""", "invalidParameter");
    }

    [Fact]
    public async Task Hash_IsStablePinnedAndChangesWhenDefinitionChanges()
    {
        const string baseParams = """{"x":10,"y":20,"angleDeg":30,"scaleX":2,"scaleY":1.5,"sourceFrame":"ImagePixel","targetFrame":"World","unit":"px","version":"v3","calibrationAsset":"cam-extrinsic","validFrom":"2020-01-01T00:00:00Z","validUntil":"2099-01-01T00:00:00Z"}""";
        var first = await Run(baseParams);
        var second = await Run(baseParams);
        var hash = first.Outputs["transformHash"].Require<string>("transformHash");
        Assert.Equal(hash, second.Outputs["transformHash"].Require<string>("transformHash"));

        var changed = await Run(baseParams.Replace("\"x\":10", "\"x\":11"));
        Assert.NotEqual(hash, changed.Outputs["transformHash"].Require<string>("transformHash"));

        var pinned = await Run(Params(new
        {
            x = 10, y = 20, angleDeg = 30, scaleX = 2, scaleY = 1.5,
            sourceFrame = "ImagePixel", targetFrame = "World", unit = "px",
            version = "v3", calibrationAsset = "cam-extrinsic",
            validFrom = "2020-01-01T00:00:00Z", validUntil = "2099-01-01T00:00:00Z",
            expectedHash = hash
        }));
        Assert.True(pinned.Outputs["hashVerified"].Require<bool>("hashVerified"));
        Assert.Equal(hash, pinned.Outputs["transformHash"].Require<string>("transformHash"));

        var wrongPin = await Fail(Params(new
        {
            x = 11, y = 20, angleDeg = 30, scaleX = 2, scaleY = 1.5,
            sourceFrame = "ImagePixel", targetFrame = "World", unit = "px",
            version = "v3", calibrationAsset = "cam-extrinsic",
            validFrom = "2020-01-01T00:00:00Z", validUntil = "2099-01-01T00:00:00Z",
            expectedHash = hash
        }), "hashMismatch");
        Assert.Contains("expectedHash", wrongPin.Message);
    }

    [Fact]
    public async Task CalibrationAssetJson_LoadsRoundTripVerifiesHashAndRejectsTamperingConflicts()
    {
        var original = await Run("""{"x":12,"y":-4,"angleDeg":15,"scaleX":1.25,"scaleY":0.75,"sourceFrame":"Fixture","targetFrame":"RobotBase","unit":"mm","version":"v7","calibrationAsset":"fixture-offset","validFrom":"2020-01-01T00:00:00Z","validUntil":"2099-01-01T00:00:00Z"}""");
        var exportJson = original.Outputs["exportJson"].Require<string>("exportJson");
        var hash = original.Outputs["transformHash"].Require<string>("transformHash");

        var loaded = await Run(Params(new { calibrationAssetJson = exportJson }));
        Assert.Equal("assetJson", loaded.Outputs["assetSource"].Require<string>("assetSource"));
        Assert.Equal(hash, loaded.Outputs["transformHash"].Require<string>("transformHash"));
        Assert.True(loaded.Outputs["hashVerified"].Require<bool>("hashVerified"));
        Assert.Equal("v7", loaded.Outputs["version"].Require<string>("version"));
        Assert.Equal("fixture-offset", loaded.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));
        Assert.Equal("Fixture", loaded.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal(12d, loaded.Outputs["x"].Require<double>("x"), 9);
        var originalPoint = original.Outputs["transform"].Require<VisionTransform2D>("transform").Apply(new VisionPoint2D(3, 4));
        var loadedPoint = loaded.Outputs["transform"].Require<VisionTransform2D>("transform").Apply(new VisionPoint2D(3, 4));
        Assert.Equal(originalPoint.X, loadedPoint.X, 12);
        Assert.Equal(originalPoint.Y, loadedPoint.Y, 12);

        // 矩阵模式导出件同样可回读并保持哈希。
        var matrixOriginal = await Run("""{"matrixJson":"[2,0,10,0,3,20]","version":"m1"}""");
        var matrixExport = matrixOriginal.Outputs["exportJson"].Require<string>("exportJson");
        var matrixLoaded = await Run(Params(new { calibrationAssetJson = matrixExport }));
        Assert.Equal(matrixOriginal.Outputs["transformHash"].Require<string>("transformHash"), matrixLoaded.Outputs["transformHash"].Require<string>("transformHash"));
        Assert.Equal("matrix", matrixLoaded.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson").Contains("\"inputMode\":\"matrix\"") ? "matrix" : "?");

        // 篡改资产内容（改 x 不改 hash）必须拒绝。
        var tamperedNode = JsonNode.Parse(exportJson)!.AsObject();
        tamperedNode["x"] = 13;
        var tampered = await Fail(Params(new { calibrationAssetJson = tamperedNode.ToJsonString() }), "assetHashMismatch");

        // 资产 + 冲突的手动分量/坐标系/版本参数均拒绝。
        await Fail(Params(new { calibrationAssetJson = exportJson, x = 99 }), "conflictingInputs");
        await Fail(Params(new { calibrationAssetJson = exportJson, sourceFrame = "Other" }), "conflictingInputs");
        await Fail(Params(new { calibrationAssetJson = exportJson, version = "v8" }), "assetMismatch");
        await Fail(Params(new { calibrationAssetJson = "{bad json" }), "invalidAsset");

        var pinnedLoaded = await Run(Params(new { calibrationAssetJson = exportJson, version = "v7", calibrationAsset = "fixture-offset", expectedHash = hash }));
        Assert.True(pinnedLoaded.Outputs["hashVerified"].Require<bool>("hashVerified"));
        await Fail(Params(new { calibrationAssetJson = exportJson, expectedHash = new string('0', 64) }), "hashMismatch");
    }

    [Fact]
    public async Task ValidityWindow_EnforcedAndCoveredByHash()
    {
        var valid = await Run("""{"validFrom":"2020-01-01T00:00:00Z","validUntil":"2099-01-01T00:00:00Z"}""");
        Assert.Equal("valid", valid.Outputs["validityStatus"].Require<string>("validityStatus"));
        Assert.Equal("2020-01-01T00:00:00.0000000+00:00", valid.Outputs["validFrom"].Require<string>("validFrom"));
        Assert.Equal("2099-01-01T00:00:00.0000000+00:00", valid.Outputs["validUntil"].Require<string>("validUntil"));

        var baseHash = (await Run("""{"validUntil":"2099-01-01T00:00:00Z"}""")).Outputs["transformHash"].Require<string>("transformHash");
        var otherUntilHash = (await Run("""{"validUntil":"2098-01-01T00:00:00Z"}""")).Outputs["transformHash"].Require<string>("transformHash");
        Assert.NotEqual(baseHash, otherUntilHash);

        await Fail("""{"validUntil":"2020-01-01T00:00:00Z"}""", "expired");
        await Fail("""{"validFrom":"2099-01-01T00:00:00Z"}""", "notYetValid");
        await Fail("""{"validFrom":"2099-01-01T00:00:00Z","validUntil":"2020-01-01T00:00:00Z"}""", "invalidParameter");
        await Fail("""{"validFrom":"not-a-date"}""", "invalidTimestamp");
    }
}
