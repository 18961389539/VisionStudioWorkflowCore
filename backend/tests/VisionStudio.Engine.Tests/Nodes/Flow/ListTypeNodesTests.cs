using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 通用列表类型（NumberList / PointList）与配套节点的测试。
/// 覆盖类型兼容性、组装/提取、统计口径（样本/总体、CP/CPK）、点集拟合与退化输入。
/// </summary>
public sealed class ListTypeNodesTests
{
    [Fact]
    public void NumberAndPointListAreDistinctTypes()
    {
        // 列表类型只与自身或 Any 兼容：不引入隐式加宽，避免把单值误当列表。
        Assert.True(VisionNodeDispatcher.AreCompatible(VisionDataType.NumberList, VisionDataType.NumberList));
        Assert.False(VisionNodeDispatcher.AreCompatible(VisionDataType.NumberList, VisionDataType.Double));
        Assert.False(VisionNodeDispatcher.AreCompatible(VisionDataType.Double, VisionDataType.NumberList));
        Assert.False(VisionNodeDispatcher.AreCompatible(VisionDataType.NumberList, VisionDataType.PointList));
        // 既有规则不受影响。
        Assert.True(VisionNodeDispatcher.AreCompatible(VisionDataType.Integer, VisionDataType.Double));
    }

    [Fact]
    public async Task NumberList_CollectsConnectedInputsInPortOrder()
    {
        var result = await new ValueNumberListNode().ExecuteAsync(
            Ctx(("c", VisionValue.Double(3)), ("a", VisionValue.Double(1)), ("h", VisionValue.Double(8))),
            Def("value.numberList"), CancellationToken.None);

        Assert.Equal([1d, 3d, 8d], Numbers(result));
        Assert.Equal(3L, result.Outputs["count"].Require<long>("count"));
    }

    [Fact]
    public async Task NumberList_RequiresAtLeastOneInputAndRejectsNonFinite()
    {
        var empty = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ValueNumberListNode().ExecuteAsync(Ctx(), Def("value.numberList"), CancellationToken.None).AsTask());
        Assert.Contains("at least one connected", empty.Message);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ValueNumberListNode().ExecuteAsync(Ctx(("a", VisionValue.Double(double.NaN))), Def("value.numberList"), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task DetectionNumbers_ExtractsColumnAndCountsMissingValues()
    {
        var detections = new[] { Detection(0, confidence: 0.9), Detection(1, confidence: null), Detection(2, confidence: 0.5) };
        var result = await new DetectionNumbersNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections(detections))), Def("collection.detectionNumbers"), CancellationToken.None);

        Assert.Equal([0.9, 0.5], Numbers(result));
        Assert.Equal(2L, result.Outputs["count"].Require<long>("count"));
        // confidence 缺失的那一条计入 skipped，而不是当 0 参与统计。
        Assert.Equal(1L, result.Outputs["skipped"].Require<long>("skipped"));
    }

    [Fact]
    public async Task DetectionNumbers_RejectsUnknownField()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DetectionNumbersNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections([]))), Def("collection.detectionNumbers", ("field", "wat")), CancellationToken.None).AsTask());
        Assert.Contains("not supported", error.Message);
    }

    [Theory]
    [InlineData("x", "px")]
    [InlineData("width", "px")]
    [InlineData("area", "px^2")]
    [InlineData("perimeter", "px")]
    [InlineData("circularity", "ratio")]
    [InlineData("confidence", "ratio")]
    [InlineData("aspectRatio", "ratio")]
    [InlineData("classId", "classId")]
    [InlineData("index", "index")]
    public async Task DetectionNumbers_ReportsFieldUnitAndListSource(string field, string expectedUnit)
    {
        var detections = new[] { Detection(0, confidence: 0.9) with { Width = 4, Height = 2 } };
        var result = await new DetectionNumbersNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections(detections))),
            Def("collection.detectionNumbers", ("field", field)), CancellationToken.None);

        Assert.Equal(field, result.Outputs["field"].Require<string>("field"));
        Assert.Equal(expectedUnit, result.Outputs["fieldUnit"].Require<string>("fieldUnit"));
        // listSource 固定指向列表输入端口 detections，与 fieldUnit 一起防止不同来源/量纲的列混用。
        Assert.Equal("detections", result.Outputs["listSource"].Require<string>("listSource"));
        Assert.Contains($"\"fieldUnit\":\"{expectedUnit}\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task DetectionNumbers_TypedSourceIndicesPreserveSourceIndexAndSkipMapping()
    {
        var detections = new[]
        {
            Detection(0, confidence: 0.9) with { SourceIndex = 7 },
            Detection(3, confidence: null),
            Detection(2, confidence: 0.5) with { SourceIndex = 11 }
        };
        var result = await new DetectionNumbersNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections(detections))), Def("collection.detectionNumbers"), CancellationToken.None);

        Assert.Equal([0.9, 0.5], Numbers(result));
        // 可接线的 NumberList：每个输出值对应其来源索引，而非输出位置。
        Assert.Equal([7d, 11d], result.Outputs["sourceIndices"].Require<IReadOnlyList<double>>("sourceIndices"));
        Assert.Equal("[7,11]", result.Outputs["sourceIndicesJson"].Require<string>("sourceIndicesJson"));
    }

    [Fact]
    public async Task DetectionNumbers_RequireCompleteFailsInsteadOfSilentlyDroppingMissingField()
    {
        var detections = new[] { Detection(0, confidence: 0.9), Detection(4, confidence: null) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DetectionNumbersNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections(detections))),
            Def("collection.detectionNumbers", ("field", "confidence"), ("requireComplete", "true")), CancellationToken.None).AsTask());

        Assert.Contains("requireComplete", error.Message);
        Assert.Contains("#4", error.Message);
        Assert.Contains("missing 'confidence'", error.Message);

        var complete = await new DetectionNumbersNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections([Detection(0, confidence: 0.9), Detection(1, confidence: 0.5)]))),
            Def("collection.detectionNumbers", ("field", "confidence"), ("requireComplete", "true")), CancellationToken.None);
        Assert.Equal(2L, complete.Outputs["count"].Require<long>("count"));
    }

    [Fact]
    public async Task DetectionNumbers_AspectRatioSkipsZeroHeightAndRequireCompleteRejectsIt()
    {
        var detections = new[]
        {
            Detection(0) with { Width = 6, Height = 3 },
            Detection(1) with { Width = 4, Height = 0 },
            Detection(2) with { Width = 3, Height = 4 }
        };
        var result = await new DetectionNumbersNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections(detections))),
            Def("collection.detectionNumbers", ("field", "aspectRatio")), CancellationToken.None);

        // aspectRatio = width / height；零高无定义，按约定跳过而不是产出 Infinity。
        Assert.Equal([2d, 0.75d], Numbers(result));
        Assert.Equal(1L, result.Outputs["skipped"].Require<long>("skipped"));
        Assert.Equal(1L, result.Outputs["zeroHeightSkipped"].Require<long>("zeroHeightSkipped"));
        Assert.Equal([0d, 2d], result.Outputs["sourceIndices"].Require<IReadOnlyList<double>>("sourceIndices"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DetectionNumbersNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections(detections))),
            Def("collection.detectionNumbers", ("field", "aspectRatio"), ("requireComplete", "true")), CancellationToken.None).AsTask());
        Assert.Contains("zero height", error.Message);
        Assert.Contains("#1", error.Message);
    }

    [Fact]
    public void DetectionNumbers_CatalogDeclaresUnitsSourceAndCompletenessControls()
    {
        var item = BuiltInNodeCatalog.Require("collection.detectionNumbers");
        Assert.Contains(item.Outputs, port => port.Name == "sourceIndices" && port.DataType == VisionDataType.NumberList);
        Assert.Contains(item.Outputs, port => port.Name == "fieldUnit" && port.DataType == VisionDataType.String);
        Assert.Contains(item.Outputs, port => port.Name == "listSource" && port.DataType == VisionDataType.String);
        Assert.Contains(item.Outputs, port => port.Name == "zeroHeightSkipped" && port.DataType == VisionDataType.Integer);
        Assert.Contains(item.Parameters, parameter => parameter.Name == "requireComplete" && parameter.DefaultValue is false);
        Assert.Contains(item.Parameters.Single(parameter => parameter.Name == "field").Options!, option => option.Value == "aspectRatio");
    }

    [Fact]
    public async Task Statistics_UsesDocumentedSampleSemantics()
    {
        var result = await new StatisticsNode().ExecuteAsync(
            Ctx(("numberList", VisionValue.NumberList([1d, 2d, 3d, 4d]))), Def("value.statistics"), CancellationToken.None);

        Assert.Equal(4L, result.Outputs["count"].Require<long>("count"));
        Assert.Equal(2.5, result.Outputs["mean"].Require<double>("mean"), 1e-12);
        // 样本口径 σ = sqrt(5/3)。
        Assert.Equal(Math.Sqrt(5d / 3d), result.Outputs["std"].Require<double>("std"), 1e-12);
        Assert.Equal(2.5, result.Outputs["median"].Require<double>("median"), 1e-12);
        Assert.Equal(1d, result.Outputs["min"].Require<double>("min"), 1e-12);
        Assert.Equal(4d, result.Outputs["max"].Require<double>("max"), 1e-12);
        Assert.Equal(3d, result.Outputs["range"].Require<double>("range"), 1e-12);
        Assert.Equal(10d, result.Outputs["sum"].Require<double>("sum"), 1e-12);
        // 未启用规格限时不输出 cp/cpk/pass，避免下游把"没有规格"误读为"合格"。
        Assert.False(result.Outputs.ContainsKey("cp"));
        Assert.False(result.Outputs.ContainsKey("pass"));
    }

    [Fact]
    public async Task Statistics_ComputesCpAndCpkWhenLimitsEnabled()
    {
        var sigma = Math.Sqrt(5d / 3d);
        var result = await new StatisticsNode().ExecuteAsync(
            Ctx(("numberList", VisionValue.NumberList([1d, 2d, 3d, 4d]))),
            Def("value.statistics", ("enableLimits", "true"), ("lsl", "1"), ("usl", "4")), CancellationToken.None);

        Assert.Equal(3d / (6d * sigma), result.Outputs["cp"].Require<double>("cp"), 1e-9);
        Assert.Equal(1.5d / (3d * sigma), result.Outputs["cpk"].Require<double>("cpk"), 1e-9);
        Assert.True(result.Outputs["pass"].Require<bool>("pass"));
    }

    [Fact]
    public async Task Statistics_MissingUslUsesTheCatalogDefaultInsteadOfZero()
    {
        // 旧节点只写 lsl 时，USL 兜底必须与目录默认值一致（1）；兜底 0 会触发 "LSL >= USL" 直接失败。
        var result = await new StatisticsNode().ExecuteAsync(
            Ctx(("numberList", VisionValue.NumberList([0.2, 0.4, 0.6]))),
            Def("value.statistics", ("enableLimits", "true"), ("lsl", "0")), CancellationToken.None);
        Assert.True(result.Outputs["pass"].Require<bool>("pass"));
        Assert.True(result.Outputs["cp"].Require<double>("cp") > 0);
    }

    [Fact]
    public async Task Statistics_RejectsEmptyNonFiniteAndZeroVarianceWithLimits()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => new StatisticsNode().ExecuteAsync(
            Ctx(("numberList", VisionValue.NumberList([]))), Def("value.statistics"), CancellationToken.None).AsTask());

        await Assert.ThrowsAsync<InvalidOperationException>(() => new StatisticsNode().ExecuteAsync(
            Ctx(("numberList", VisionValue.NumberList([1d, double.PositiveInfinity]))), Def("value.statistics"), CancellationToken.None).AsTask());

        // σ=0 时 CP/CPK 数学上为无穷大：明确失败而不是返回 Infinity。
        var zero = await Assert.ThrowsAsync<InvalidOperationException>(() => new StatisticsNode().ExecuteAsync(
            Ctx(("numberList", VisionValue.NumberList([2d, 2d, 2d]))),
            Def("value.statistics", ("enableLimits", "true"), ("lsl", "1"), ("usl", "3")), CancellationToken.None).AsTask());
        Assert.Contains("standard deviation is 0", zero.Message);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new StatisticsNode().ExecuteAsync(
            Ctx(("numberList", VisionValue.NumberList([1d, 2d]))),
            Def("value.statistics", ("enableLimits", "true"), ("lsl", "3"), ("usl", "3")), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task DetectionPoints_UsesDetectionCentres()
    {
        var result = await new DetectionPointsNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections([Detection(0, x: 5, y: 7), Detection(1, x: 9, y: 11)]))),
            Def("collection.detectionPoints"), CancellationToken.None);

        var points = result.Outputs["pointList"].Require<IReadOnlyList<VisionPoint2D>>("pointList");
        Assert.Equal(2, points.Count);
        Assert.Equal(new VisionPoint2D(5, 7), points[0]);
        Assert.Equal(new VisionPoint2D(9, 11), points[1]);
    }

    [Fact]
    public async Task FitFromPoints_LineUsesTotalLeastSquares()
    {
        // 完全共线的点：斜率 2，残差应为 0，且方向对竖直方向的线也成立。
        var points = new List<VisionPoint2D> { new(0, 0), new(1, 2), new(2, 4), new(3, 6) };
        var result = await new FitFromPointsNode().ExecuteAsync(
            Ctx(("pointList", VisionValue.PointList(points))), Def("geometry.fitFromPoints"), CancellationToken.None);

        var line = result.Outputs["line"].Require<VisionLine2D>("line");
        Assert.Equal(Math.Atan2(2, 1) * 180d / Math.PI, line.AngleDeg, 1e-9);
        Assert.Equal(0d, result.Outputs["residualPx"].Require<double>("residualPx"), 1e-9);
        Assert.Equal(4L, result.Outputs["pointCount"].Require<long>("pointCount"));
    }

    [Fact]
    public async Task FitFromPoints_CircleRecoversKnownCentreAndRadius()
    {
        var centre = new VisionPoint2D(10, 20);
        const double radius = 5;
        var points = Enumerable.Range(0, 24)
            .Select(index => index * Math.PI * 2 / 24)
            .Select(angle => new VisionPoint2D(centre.X + radius * Math.Cos(angle), centre.Y + radius * Math.Sin(angle)))
            .ToArray();

        var result = await new FitFromPointsNode().ExecuteAsync(
            Ctx(("pointList", VisionValue.PointList(points))), Def("geometry.fitFromPoints", ("operation", "circle")), CancellationToken.None);

        var circle = result.Outputs["circle"].Require<VisionCircle>("circle");
        Assert.Equal(centre.X, circle.X, 1e-6);
        Assert.Equal(centre.Y, circle.Y, 1e-6);
        Assert.Equal(radius, circle.Radius, 1e-6);
        Assert.Equal(0d, result.Outputs["residualPx"].Require<double>("residualPx"), 1e-6);
    }

    [Theory]
    [InlineData(0d, 1d, 1e-6)]
    [InlineData(1e9, 1d, 1e-3)]
    [InlineData(0d, 1e-6, 1e-11)]
    public async Task FitFromPoints_CircleStaysAccurateUnderLargeOffsetAndSmallScale(double offset, double scale, double tolerance)
    {
        const double radius = 5;
        var points = Enumerable.Range(0, 24)
            .Select(index => index * Math.PI * 2 / 24)
            .Select(angle => new VisionPoint2D(
                offset + (10 + radius * Math.Cos(angle)) * scale,
                offset + (20 + radius * Math.Sin(angle)) * scale))
            .Reverse()
            .ToArray();

        var result = await new FitFromPointsNode().ExecuteAsync(
            Ctx(("pointList", VisionValue.PointList(points))), Def("geometry.fitFromPoints", ("operation", "circle")), CancellationToken.None);

        var circle = result.Outputs["circle"].Require<VisionCircle>("circle");
        Assert.InRange(Math.Abs(circle.X - (offset + 10 * scale)), 0, tolerance);
        Assert.InRange(Math.Abs(circle.Y - (offset + 20 * scale)), 0, tolerance);
        Assert.InRange(Math.Abs(circle.Radius - radius * scale), 0, tolerance);
    }

    [Fact]
    public async Task DetectionPoints_PrefersCircleCentreOverXy()
    {
        var detections = new[]
        {
            new VisionDetection(0, 100, 200, 10, 10, 100, 40, .8,
                new VisionCircle(3, 4, 5), new VisionRectangle2D(95, 195, 10, 10)),
            new VisionDetection(1, 7, 8, 10, 10, 100, 40, .8,
                new VisionCircle(0, 0, 0), new VisionRectangle2D(2, 3, 10, 10))
        };

        var result = await new DetectionPointsNode().ExecuteAsync(
            Ctx(("detections", VisionValue.Detections(detections))), Def("collection.detectionPoints"), CancellationToken.None);

        var points = result.Outputs["pointList"].Require<IReadOnlyList<VisionPoint2D>>("pointList");
        Assert.Equal(new VisionPoint2D(3, 4), points[0]);
        Assert.Equal(new VisionPoint2D(7, 8), points[1]);
        Assert.Contains("\"circleCentreCount\":1", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task FitFromPoints_RejectsDegenerateInputs()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => new FitFromPointsNode().ExecuteAsync(
            Ctx(("pointList", VisionValue.PointList([new VisionPoint2D(0, 0)]))), Def("geometry.fitFromPoints"), CancellationToken.None).AsTask());

        // 三点共线时圆拟合退化：明确失败，而不是给出任意圆心。
        var collinear = new List<VisionPoint2D> { new(0, 0), new(1, 1), new(2, 2) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new FitFromPointsNode().ExecuteAsync(
            Ctx(("pointList", VisionValue.PointList(collinear))), Def("geometry.fitFromPoints", ("operation", "circle")), CancellationToken.None).AsTask());
        Assert.Contains("degenerate", error.Message);
    }

    [Fact]
    public void Catalog_DeclaresListTypesAndNodes()
    {
        Assert.Contains(BuiltInNodeCatalog.Require("value.numberList").Outputs, port => port.DataType == VisionDataType.NumberList);
        Assert.Contains(BuiltInNodeCatalog.Require("value.statistics").Inputs, port => port.DataType == VisionDataType.NumberList);
        Assert.Contains(BuiltInNodeCatalog.Require("collection.detectionPoints").Outputs, port => port.DataType == VisionDataType.PointList);
        Assert.Contains(BuiltInNodeCatalog.Require("geometry.fitFromPoints").Inputs, port => port.DataType == VisionDataType.PointList);
        Assert.Contains(BuiltInNodeCatalog.Require("collection.detectionNumbers").Outputs, port => port.DataType == VisionDataType.NumberList);
        // 2026-11-10：补齐 StringList / Table / Json 三种列表型端口。
        Assert.Contains(BuiltInNodeCatalog.Require("value.jsonBuild").Outputs, port => port.DataType == VisionDataType.Json);
        Assert.Contains(BuiltInNodeCatalog.Require("value.jsonParse").Inputs, port => port.DataType == VisionDataType.Json);
        Assert.Contains(BuiltInNodeCatalog.Require("value.jsonParse").Outputs, port => port.DataType == VisionDataType.StringList);
        Assert.Contains(BuiltInNodeCatalog.Require("device.readTable").Outputs, port => port.DataType == VisionDataType.Table);
        Assert.Contains(BuiltInNodeCatalog.Require("device.readTable").Outputs, port => port.DataType == VisionDataType.StringList);
    }

    // ===== 夹具 =====

    private static IReadOnlyList<double> Numbers(NodeExecutorResult result)
        => result.Outputs["numberList"].Require<IReadOnlyList<double>>("numberList");

    private static VisionDetection Detection(int index, double x = 0, double y = 0, double? confidence = null)
        => new(index, x, y, 2, 2, 4, 8, 1, new VisionCircle(x, y, 1), new VisionRectangle2D(x, y, 2, 2), confidence, null);

    private static NodeExecutionContext Ctx(params (string Port, VisionValue Value)[] inputs)
        => new(inputs.ToDictionary(item => item.Port, item => item.Value, StringComparer.OrdinalIgnoreCase));

    private static NodeDefinition Def(string type, params (string Key, string Value)[] parameters)
    {
        var payload = parameters.ToDictionary(item => item.Key, item => (object)item.Value);
        return new NodeDefinition("n1", type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(payload)));
    }
}
