using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// doc03（区域/轮廓/集合/缺陷）P1 契约：来源索引、预算、确定性、诊断口径与
/// 闭环接缝等此前只有"不抛异常"级别覆盖的行为。
/// </summary>
public sealed class Doc03P1ContractTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static VisionDetection Det(int index, double x, double y, double width, double height,
        double area = 0, double? confidence = null, int? classId = null)
        => new(index, x, y, width, height, area, 4 * (width + height), 0,
            new VisionCircle(x + width / 2, y + height / 2, Math.Sqrt(width * width + height * height) / 2),
            new VisionRectangle2D(x, y, width, height), confidence, classId);

    private static VisionContour Contour(int index, VisionPoint2D[] points, double area = 0,
        double perimeter = 0, bool closed = true, int parent = -1, bool isHole = false)
    {
        // 平均中心只能算一次：把它写在 Max 的 lambda 里会退化成 O(n²)，
        // 200k 点的“预算拒绝”用例因此变成几十分钟甚至挂死整个测试宿主。
        var centerX = points.Average(p => p.X);
        var centerY = points.Average(p => p.Y);
        var radius = points.Max(p => Math.Sqrt((p.X - centerX) * (p.X - centerX) + (p.Y - centerY) * (p.Y - centerY)));
        return new VisionContour(index, points, parent, isHole, area, perimeter, 0,
            new VisionRectangle2D(points.Min(p => p.X), points.Min(p => p.Y),
                points.Max(p => p.X) - points.Min(p => p.X), points.Max(p => p.Y) - points.Min(p => p.Y)),
            new VisionCircle(centerX, centerY, radius))
        { Closed = closed };
    }

    /// <summary>一块实心区域（每个行一个 run，全部属于同一个 component）。</summary>
    private static VisionRegion Block(int width, int height, int left, int top, int blockWidth, int blockHeight)
    {
        var runs = Enumerable.Range(top, blockHeight)
            .Select(row => new VisionRegionRun(row, left, left + blockWidth - 1))
            .ToArray();
        return new VisionRegion(width, height, [new VisionRegionComponent(runs)]);
    }

    private static VisionImage GrayImage(int width, int height, byte value)
        => VisionImage.Own(new Mat(height, width, MatType.CV_8UC1, Scalar.All(value)));

    [Fact]
    public async Task DetectionFilter_PreservesInputOrderAndSourceIndex()
    {
        var detections = new[] { Det(0, 0, 0, 10, 10, 100), Det(1, 20, 0, 10, 10, 5), Det(2, 40, 0, 10, 10, 100) };
        var result = await new DetectionFilterNode().ExecuteAsync(
            Ctx(new() { ["detections"] = VisionValue.Detections(detections) }),
            Def("collection.detections.filter", """{"minArea":50}"""), CancellationToken.None);

        var kept = result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
        Assert.Equal(2, kept.Count);
        Assert.Equal([0, 2], kept.Select(item => item.SourceIndex).ToArray());
        Assert.Equal("[0,2]", (string)result.Outputs["sourceIndicesJson"].Value!);
    }

    [Fact]
    public async Task DetectionSort_PreservesSourceIndexAndReportsTies()
    {
        var detections = new[] { Det(0, 0, 0, 10, 10, 10), Det(1, 20, 0, 10, 10, 10), Det(2, 40, 0, 10, 10, 20) };
        var result = await new DetectionSortNode().ExecuteAsync(
            Ctx(new() { ["detections"] = VisionValue.Detections(detections) }),
            Def("collection.detections.sort", """{"sortBy":"area","descending":true}"""), CancellationToken.None);

        var sorted = result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
        Assert.Equal([2, 0, 1], sorted.Select(item => item.SourceIndex).ToArray());
        var diagnostics = (string)result.Outputs["diagnostics"].Value!;
        Assert.Contains("\"primaryTieCount\":2", diagnostics);
        Assert.Equal("[2,0,1]", (string)result.Outputs["sourceIndicesJson"].Value!);
    }

    [Fact]
    public async Task DetectionNumbers_SourceIndicesFollowSkippedOptionalFields()
    {
        var detections = new[]
        {
            Det(0, 0, 0, 10, 10, 100, confidence: 0.9),
            Det(1, 20, 0, 10, 10, 100),
            Det(2, 40, 0, 10, 10, 100, confidence: 0.8)
        };
        var result = await new DetectionNumbersNode().ExecuteAsync(
            Ctx(new() { ["detections"] = VisionValue.Detections(detections) }),
            Def("collection.detectionNumbers", """{"field":"confidence"}"""), CancellationToken.None);

        Assert.Equal(2L, (long)result.Outputs["count"].Value!);
        Assert.Equal(1L, (long)result.Outputs["skipped"].Value!);
        Assert.Equal("[0,2]", (string)result.Outputs["sourceIndicesJson"].Value!);
        // 同一映射同时以可接线的 NumberList 输出，与 JSON 保持同源同序。
        Assert.Equal([0d, 2d], result.Outputs["sourceIndices"].Require<IReadOnlyList<double>>("sourceIndices"));
        Assert.Equal("confidence", result.Outputs["field"].Require<string>("field"));
        Assert.Equal("ratio", result.Outputs["fieldUnit"].Require<string>("fieldUnit"));
        Assert.Equal("detections", result.Outputs["listSource"].Require<string>("listSource"));
    }

    [Fact]
    public async Task DetectionAtIndex_SeparatesBoxAnchorFromCircleCentre()
    {
        var detection = Det(0, 10, 20, 30, 40, 500) with
        {
            Circle = new VisionCircle(100, 200, 5)
        };
        var result = await new DetectionAtIndexNode().ExecuteAsync(
            Ctx(new() { ["detections"] = VisionValue.Detections([detection]) }),
            Def("collection.detections.at", """{"index":0}"""), CancellationToken.None);

        Assert.Equal(10d, result.Outputs["boundingBoxX"].Require<double>("boundingBoxX"));
        Assert.Equal(100d, result.Outputs["centerX"].Require<double>("centerX"));
        Assert.Equal("circle-centre", result.Summary["centerAnchor"]);
        Assert.Equal("detection-x", result.Summary["xAnchor"]);
    }

    [Fact]
    public async Task DetectionAtIndex_ReportsListCountFieldFlagsAndOriginalSourceIndex()
    {
        var detections = new[]
        {
            Det(0, 0, 0, 10, 10, 100, confidence: 0.9, classId: 3) with { SourceIndex = 7 },
            Det(1, 20, 0, 10, 10, 100)
        };
        Dictionary<string, VisionValue> Inputs() => new() { ["detections"] = VisionValue.Detections(detections) };

        var withFields = await new DetectionAtIndexNode().ExecuteAsync(
            Ctx(Inputs()), Def("collection.detections.at", """{"index":0}"""), CancellationToken.None);
        Assert.True(withFields.Outputs["found"].Require<bool>("found"));
        Assert.Equal(2L, Convert.ToInt64(withFields.Outputs["listCount"].Value));
        Assert.Equal(7L, Convert.ToInt64(withFields.Outputs["sourceIndex"].Value));
        Assert.True(withFields.Outputs["hasConfidence"].Require<bool>("hasConfidence"));
        Assert.True(withFields.Outputs["hasClassId"].Require<bool>("hasClassId"));
        Assert.Equal(0.9d, withFields.Outputs["confidence"].Require<double>("confidence"));
        Assert.Equal(3L, Convert.ToInt64(withFields.Outputs["classId"].Value));

        var missingFields = await new DetectionAtIndexNode().ExecuteAsync(
            Ctx(Inputs()), Def("collection.detections.at", """{"index":1}"""), CancellationToken.None);
        Assert.True(missingFields.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1L, Convert.ToInt64(missingFields.Outputs["sourceIndex"].Value));
        Assert.False(missingFields.Outputs["hasConfidence"].Require<bool>("hasConfidence"));
        Assert.False(missingFields.Outputs["hasClassId"].Require<bool>("hasClassId"));
        Assert.False(missingFields.Outputs.ContainsKey("confidence"));
        Assert.False(missingFields.Outputs.ContainsKey("classId"));

        var missed = await new DetectionAtIndexNode().ExecuteAsync(
            Ctx(Inputs()), Def("collection.detections.at", """{"index":5}"""), CancellationToken.None);
        Assert.False(missed.Outputs["found"].Require<bool>("found"));
        Assert.Equal(2L, Convert.ToInt64(missed.Outputs["listCount"].Value));
        Assert.Equal(-1L, Convert.ToInt64(missed.Outputs["sourceIndex"].Value));
        Assert.False(missed.Outputs["hasConfidence"].Require<bool>("hasConfidence"));
        Assert.False(missed.Outputs["hasClassId"].Require<bool>("hasClassId"));
    }

    [Fact]
    public async Task DetectionAtIndex_ConnectedIndexInputOverridesParameter()
    {
        var detections = new[]
        {
            Det(0, 0, 0, 10, 10, 100),
            Det(1, 20, 0, 10, 10, 100),
            Det(2, 40, 0, 10, 10, 100)
        };
        var result = await new DetectionAtIndexNode().ExecuteAsync(
            Ctx(new()
            {
                ["detections"] = VisionValue.Detections(detections),
                ["index"] = VisionValue.Integer(1)
            }),
            Def("collection.detections.at", """{"index":0}"""), CancellationToken.None);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1L, Convert.ToInt64(result.Outputs["index"].Value));
        Assert.Equal("input", result.Summary["indexSource"]);
        Assert.Equal(20d, result.Outputs["x"].Require<double>("x"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task DetectionAtIndex_RejectsNegativeConnectedIndexInput(int rawIndex)
    {
        var detections = new[] { Det(0, 0, 0, 10, 10, 100) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new DetectionAtIndexNode().ExecuteAsync(
                Ctx(new()
                {
                    ["detections"] = VisionValue.Detections(detections),
                    ["index"] = VisionValue.Integer(rawIndex)
                }),
                Def("collection.detections.at", "{}"), CancellationToken.None));
        Assert.Contains("index input", error.Message);
    }

    [Fact]
    public async Task DetectionAtIndex_RejectsFractionalConnectedIndexInput()
    {
        var detections = new[] { Det(0, 0, 0, 10, 10, 100) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new DetectionAtIndexNode().ExecuteAsync(
                Ctx(new()
                {
                    ["detections"] = VisionValue.Detections(detections),
                    ["index"] = VisionValue.Double(1.5)
                }),
                Def("collection.detections.at", "{}"), CancellationToken.None));
        Assert.Contains("finite whole number", error.Message);
    }

    [Fact]
    public async Task ContourFromPoints_ClosedTwoPointsAreExplicitlyMissing()
    {
        var closed = await new ContourFromPointsNode().ExecuteAsync(
            Ctx(new()), Def("contour.fromPoints", """{"closed":true,"pointsJson":"[[0,0],[10,0]]"}"""),
            CancellationToken.None);
        Assert.False(closed.Outputs["found"].Require<bool>("found"));
        Assert.Contains("closed-contour-needs-three-distinct-points", (string)closed.Outputs["diagnostics"].Value!);

        var open = await new ContourFromPointsNode().ExecuteAsync(
            Ctx(new()), Def("contour.fromPoints", """{"closed":false,"pointsJson":"[[0,0],[10,0]]"}"""),
            CancellationToken.None);
        Assert.True(open.Outputs["found"].Require<bool>("found"));
        Assert.Equal(2L, Convert.ToInt64(open.Outputs["sampleCount"].Value));
    }

    [Fact]
    public async Task ContourToPoints_ReportsActualSpacingAndUniformSourceIndices()
    {
        var contour = Contour(0, [new VisionPoint2D(0, 0), new VisionPoint2D(10, 0)], closed: false);
        var context = Ctx(new() { ["contours"] = VisionValue.Contours([contour]) });

        var arcLength = await new ContourToPointsNode().ExecuteAsync(context,
            Def("contour.toPoints", """{"closed":false,"resample":"arcLength","sampleStep":3,"maxPoints":100}"""),
            CancellationToken.None);
        Assert.Equal(2.5d, arcLength.Outputs["stepUsed"].Require<double>("stepUsed"), 9);
        Assert.Equal("actual-uniform-spacing", arcLength.Summary["stepRule"]);

        var uniform = await new ContourToPointsNode().ExecuteAsync(context,
            Def("contour.toPoints", """{"closed":false,"resample":"uniform","maxPoints":100}"""),
            CancellationToken.None);
        Assert.Equal("[0,1]", (string)uniform.Outputs["sourceIndicesJson"].Value!);
    }

    [Fact]
    public async Task ContourFilter_FailOnTruncateDoesNotEmitPartialContours()
    {
        var contours = new[]
        {
            Contour(0, [new(0, 0), new(10, 0), new(10, 10)], area: 30),
            Contour(1, [new(20, 0), new(30, 0), new(30, 10)], area: 20),
            Contour(2, [new(40, 0), new(50, 0), new(50, 10)], area: 10)
        };
        var context = Ctx(new() { ["contours"] = VisionValue.Contours(contours) });

        var truncated = await new ContourFilterNode().ExecuteAsync(context,
            Def("contour.filter", """{"maxCount":1}"""), CancellationToken.None);
        Assert.True(truncated.Outputs["truncated"].Require<bool>("truncated"));
        Assert.Equal(1L, Convert.ToInt64(truncated.Outputs["count"].Value));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new ContourFilterNode().ExecuteAsync(
            context, Def("contour.filter", """{"maxCount":1,"failOnTruncate":true}"""), CancellationToken.None).AsTask());
        Assert.Contains("stage=maxCount", error.Message);
    }

    [Fact]
    public async Task ContourProperties_FlagsStaleAreaMetadataAndRejectsWhenStrict()
    {
        var square = new[] { new VisionPoint2D(0, 0), new VisionPoint2D(10, 0), new VisionPoint2D(10, 10), new VisionPoint2D(0, 10) };
        var contour = Contour(0, square, area: 999, perimeter: 40);
        var context = Ctx(new() { ["contours"] = VisionValue.Contours([contour]) });

        var reported = await new ContourPropertiesNode().ExecuteAsync(context,
            Def("contour.properties"), CancellationToken.None);
        Assert.False(reported.Outputs["metadataConsistent"].Require<bool>("metadataConsistent"));
        Assert.Equal(1L, Convert.ToInt64(reported.Outputs["metadataMismatchedCount"].Value));
        Assert.Contains("\"metadataMismatches\":[\"area\"]", (string)reported.Outputs["diagnostics"].Value!);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new ContourPropertiesNode().ExecuteAsync(
            context, Def("contour.properties", """{"metadataPolicy":"reject"}"""), CancellationToken.None).AsTask());
        Assert.Contains("stage=metadata-consistency", error.Message);
    }

    [Fact]
    public async Task ContourConvexity_MergesDefectAcrossClosedSeam()
    {
        var straight = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(100, 100), new VisionPoint2D(0, 100),
            new VisionPoint2D(0, 55), new VisionPoint2D(20, 50), new VisionPoint2D(20, 40), new VisionPoint2D(0, 45)
        };
        // 把缺口旋转到首尾接缝：F2 ... F1，缺陷应仍只有一个。
        var seam = new[] { straight[6], straight[7], straight[0], straight[1], straight[2], straight[3], straight[4], straight[5] };

        async Task<(long Count, double Depth)> Run(VisionPoint2D[] points)
        {
            var result = await new ContourConvexityNode().ExecuteAsync(
                Ctx(new() { ["contours"] = VisionValue.Contours([Contour(0, points)]) }),
                Def("contour.convexity"), CancellationToken.None);
            return (Convert.ToInt64(result.Outputs["defectCount"].Value), result.Outputs["maxDefectDepth"].Require<double>("maxDefectDepth"));
        }

        var baseline = await Run(straight);
        var wrapped = await Run(seam);
        Assert.Equal(1L, baseline.Count);
        Assert.Equal(1L, wrapped.Count);
        Assert.Equal(baseline.Depth, wrapped.Depth, 6);
        Assert.Equal(20d, wrapped.Depth, 6);
    }

    [Fact]
    public async Task RegionBoundary_FixesNeighborhoodAndMissingOutsidePixels()
    {
        var inner = await new RegionBoundaryNode().ExecuteAsync(
            Ctx(new() { ["region"] = VisionValue.Region(Block(5, 5, 1, 1, 3, 3)) }),
            Def("region.boundary", """{"boundaryMode":"inner"}"""), CancellationToken.None);
        Assert.Equal(8L, Convert.ToInt64(inner.Outputs["area"].Value));
        Assert.Contains("4-connected", (string)inner.Outputs["diagnostics"].Value!);

        var outer = await new RegionBoundaryNode().ExecuteAsync(
            Ctx(new() { ["region"] = VisionValue.Region(Block(5, 5, 0, 0, 2, 2)) }),
            Def("region.boundary", """{"boundaryMode":"outer"}"""), CancellationToken.None);
        Assert.Equal(4, Convert.ToInt32(outer.Summary["missingOutsidePixels"]));
        Assert.Contains("outer-boundary-clipped", (string)outer.Outputs["diagnostics"].Value!);
    }

    [Fact]
    public async Task RegionConvexHull_RejectsCandidatesAboveBudget()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new RegionConvexHullNode().ExecuteAsync(
            Ctx(new() { ["region"] = VisionValue.Region(Block(50, 50, 0, 0, 50, 50)) }),
            Def("region.convexHull", """{"maxHullPoints":1000}"""), CancellationToken.None).AsTask());
        Assert.Contains("pointBudgetExceeded", error.Message);
    }

    [Fact]
    public async Task RegionFromContour_RejectsPointBudgetBeforeRasterizing()
    {
        var points = Enumerable.Repeat(new VisionPoint2D(0, 0), 200_001).ToArray();
        var contour = Contour(0, points);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new RegionFromContourNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([contour]) }),
            Def("region.fromContour"), CancellationToken.None).AsTask());
        Assert.Contains("pointBudgetExceeded", error.Message);
    }

    [Fact]
    public async Task DefectCluster_OutputOrderIsIndependentOfInputPermutation()
    {
        var a = Det(0, 0, 0, 10, 10, 100);
        var b = Det(1, 12, 0, 10, 10, 100);
        var c = Det(2, 100, 100, 10, 10, 50);

        async Task<(int Count, (double X, double Y, double W, double H)[] Boxes)> Run(VisionDetection[] input)
        {
            var result = await new DefectClusterNode().ExecuteAsync(
                Ctx(new() { ["detections"] = VisionValue.Detections(input) }),
                Def("defect.cluster", """{"linkDistancePx":5}"""), CancellationToken.None);
            var merged = result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
            return (merged.Count, merged.Select(item => (item.BoundingBox.X, item.BoundingBox.Y, item.BoundingBox.Width, item.BoundingBox.Height)).ToArray());
        }

        var forward = await Run([a, b, c]);
        var reversed = await Run([c, b, a]);
        Assert.Equal(2, forward.Count);
        Assert.Equal(forward.Count, reversed.Count);
        Assert.Equal(forward.Boxes, reversed.Boxes);
    }

    [Fact]
    public async Task DefectHeatmap_ReportsDuplicateDetectionIndices()
    {
        var detections = new[]
        {
            Det(7, 10, 10, 5, 5), Det(7, 12, 10, 5, 5), Det(8, 40, 40, 5, 5)
        };
        var result = await new DefectHeatmapNode().ExecuteAsync(
            Ctx(new() { ["detections"] = VisionValue.Detections(detections) }),
            Def("defect.heatmap", """{"gridCols":4,"gridRows":4,"canvasWidth":100,"canvasHeight":100,"cellPixels":4}"""),
            CancellationToken.None);

        Assert.Equal(2L, Convert.ToInt64(result.Outputs["count"].Value));
        Assert.Equal(3L, Convert.ToInt64(result.Outputs["inputCount"].Value));
        Assert.Equal(1L, Convert.ToInt64(result.Outputs["duplicateIndexCount"].Value));
        Assert.Contains("7", (string)result.Outputs["duplicateIndicesJson"].Value!);
    }

    [Fact]
    public async Task DefectTrend_RejectsNegativeCountsAndKeepsGenericLcl()
    {
        var negative = VisionValue.NumberList([-1d, 2, 3, 4, 5]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DefectTrendNode().ExecuteAsync(
            Ctx(new() { ["series"] = negative }), Def("defect.trend"), CancellationToken.None).AsTask());
        Assert.Contains("stage=negative-value", error.Message);

        var allowed = await new DefectTrendNode().ExecuteAsync(
            Ctx(new() { ["series"] = VisionValue.NumberList([-5d, -5, -5, -5, -1]) }),
            Def("defect.trend", """{"negativePolicy":"allow"}"""), CancellationToken.None);
        var mean = allowed.Outputs["mean"].Require<double>("mean");
        var sigma = allowed.Outputs["sigma"].Require<double>("sigma");
        var lcl = allowed.Outputs["lcl"].Require<double>("lcl");
        Assert.Equal(mean - 3 * sigma, lcl, 9);
        Assert.True(lcl < 0, "generic numeric series must not clamp the lower control limit to zero");
        Assert.Contains("welford", (string)allowed.Outputs["diagnostics"].Value!);
    }

    [Fact]
    public async Task DefectFilter_ReportsSkippedGatesInsteadOfSilentlyPassing()
    {
        var detections = new[] { Det(0, 10, 10, 5, 5, 25), Det(1, 40, 40, 5, 5, 25) };
        var result = await new DefectFilterNode().ExecuteAsync(
            Ctx(new() { ["detections"] = VisionValue.Detections(detections) }),
            Def("defect.filter", """{"minContrast":5,"edgeMarginPx":2,"allowMissingRequiredGates":true}"""),
            CancellationToken.None);

        Assert.Equal(2L, Convert.ToInt64(result.Outputs["skippedGateCount"].Value));
        var skipped = (string)result.Outputs["skippedGatesJson"].Value!;
        Assert.Contains("contrast", skipped);
        Assert.Contains("edge", skipped);
        Assert.Equal(2L, Convert.ToInt64(result.Outputs["count"].Value));
    }

    [Fact]
    public async Task DefectGeometry_PairsContoursByDetectionIndexAndRejectsPositionalMismatch()
    {
        var horizontal = Contour(0, [new(0, 0), new(100, 0), new(100, 2), new(0, 2)], area: 200);
        var vertical = Contour(1, [new(0, 0), new(10, 0), new(10, 2), new(0, 2)], area: 20);
        var detections = new[] { Det(1, 0, 0, 10, 2, 20), Det(0, 0, 0, 100, 2, 200) };

        var stable = await new DefectGeometryNode().ExecuteAsync(
            Ctx(new() { ["detections"] = VisionValue.Detections(detections), ["contours"] = VisionValue.Contours([horizontal, vertical]) }),
            Def("defect.geometry", """{"pairingMode":"detection-index"}"""), CancellationToken.None);
        using var geometry = JsonDocument.Parse((string)stable.Outputs["geometryJson"].Value!);
        var first = geometry.RootElement[0];
        Assert.Equal(0, first.GetProperty("detectionIndex").GetInt32());
        Assert.InRange(first.GetProperty("length").GetDouble(), 1, 20);

        var reordered = new[] { horizontal with { Index = 1 }, vertical with { Index = 0 } };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DefectGeometryNode().ExecuteAsync(
            Ctx(new() { ["detections"] = VisionValue.Detections(detections), ["contours"] = VisionValue.Contours(reordered) }),
            Def("defect.geometry"), CancellationToken.None).AsTask());
        Assert.Contains("stage=positional-pairing", error.Message);
    }

    [Fact]
    public async Task DynamicThreshold_MedianDiagnosticsMatchEstimator()
    {
        using var image = GrayImage(32, 32, 100);
        var result = await new DynamicThresholdNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }),
            Def("image.dynamicThreshold", """{"backgroundMode":"median","windowSize":9,"offset":5}"""),
            CancellationToken.None);

        Assert.Equal("localMedian", result.Summary["backgroundEstimator"]);
        Assert.Contains("\"backgroundEstimator\":\"localMedian\"", (string)result.Outputs["diagnostics"].Value!);
        Assert.Equal(0, Convert.ToInt32(result.Summary["rawDefectPixelRatio"]));
    }

    [Fact]
    public async Task Segmentation_RejectsPixelBudgetBeforeNativeCall()
    {
        using var image = GrayImage(100, 100, 10);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new JLVisionSegmentationNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }),
            Def("jlvision.segmentation", """{"operator":"watersheds","maxPixels":1000}"""), CancellationToken.None).AsTask());
        Assert.Contains("stage=pixel-budget", error.Message);
    }

    [Fact]
    public async Task ContourExtract_ReportsSamplingBudgetAndMetricSource()
    {
        using var mat = new Mat(40, 40, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mat, new Rect(10, 10, 10, 10), Scalar.All(255), -1);
        using var image = VisionImage.Own(mat.Clone());

        var result = await new ContourExtractNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(image) }),
            Def("contour.extract", """{"binarize":"direct","approximation":"none","maxPoints":16,"maxCount":10,"minArea":0}"""),
            CancellationToken.None);

        Assert.Equal(1L, Convert.ToInt64(result.Outputs["sampledCount"].Value));
        var sampling = (string)result.Outputs["samplingJson"].Value!;
        Assert.Contains("\"metricsSource\":\"original-points\"", sampling);
        var contours = result.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        Assert.Equal(16, contours[0].Points.Count);
    }
}
