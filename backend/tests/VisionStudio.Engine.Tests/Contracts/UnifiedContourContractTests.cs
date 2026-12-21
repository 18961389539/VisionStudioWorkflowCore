using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class UnifiedContourContractTests
{
    [Fact]
    public void Canonicalize_PopulatesAllUnifiedFields_AndNormalizesExternalAndHoleOrientations()
    {
        // Y-down image frame: (0,0)->(0,10)->(10,10)->(10,0) is CCW visually on screen.
        var ccwImagePoints = new VisionPoint2D[]
        {
            new(0, 0), new(0, 10), new(10, 10), new(10, 0), new(0, 0)
        };

        var rawExternal = new VisionContour(
            0, ccwImagePoints, -1, IsHole: false, 100, 40, 0.785,
            new VisionRectangle2D(0, 0, 10, 10), new VisionCircle(5, 5, 7.07))
        {
            ContourId = "ext-0",
            SourceId = "cam-1",
            IsClosed = true,
            Quality = 0.95
        };

        var external = ContourCanonicalizer.Canonicalize(
            rawExternal,
            pixelOrSubpixel: ContourPrecision.Subpixel,
            sourceImageSize: new VisionImageSize(640, 480));

        Assert.Equal("ext-0", external.ContourId);
        Assert.Equal("cam-1", external.SourceId);
        Assert.True(external.IsClosed);
        Assert.True(external.Closed);
        Assert.False(external.IsHole);
        Assert.Null(external.ParentId);
        Assert.Equal(ContourOrientation.Cw, external.Orientation);
        Assert.Equal(4, external.PointCount);
        Assert.Equal(4, external.Points.Count);
        Assert.Equal("image", external.CoordinateFrame);
        Assert.Equal("px", external.Unit);
        Assert.Equal(ContourPrecision.Subpixel, external.PixelOrSubpixel);
        Assert.True(external.IsOrdered);
        Assert.True(external.IsValid);
        Assert.Equal(0.95, external.Quality);
        Assert.Equal(new VisionImageSize(640, 480), external.SourceImageSize);
        Assert.NotNull(external.DiagnosticsJson);

        // Hole must be canonicalized to CCW.
        var cwImagePoints = new VisionPoint2D[]
        {
            new(2, 2), new(8, 2), new(8, 2), new(8, 8), new(2, 8)
        };
        var rawHole = new VisionContour(
            1, cwImagePoints, 0, IsHole: true, 36, 24, 0.785,
            new VisionRectangle2D(2, 2, 6, 6), new VisionCircle(5, 5, 4.24))
        {
            ContourId = "hole-1",
            ParentId = "ext-0",
            IsClosed = true
        };

        var hole = ContourCanonicalizer.Canonicalize(rawHole, sourceId: "cam-1");
        Assert.Equal(ContourOrientation.Ccw, hole.Orientation);
        Assert.Equal("ext-0", hole.ParentId);
        Assert.Equal(4, hole.PointCount); // adjacent duplicate (8,2) removed
        Assert.True(hole.IsValid);

        // JSON round-trip preserves camelCase/PascalCase contract properties.
        var roundTripped = JsonSerializer.Deserialize<VisionContour>(JsonSerializer.Serialize(external))!;
        Assert.Equal(external.ContourId, roundTripped.ContourId);
        Assert.Equal(external.SourceId, roundTripped.SourceId);
        Assert.Equal(external.Orientation, roundTripped.Orientation);
        Assert.Equal(external.PointCount, roundTripped.PointCount);
        Assert.Equal(external.PixelOrSubpixel, roundTripped.PixelOrSubpixel);
        Assert.Equal(external.SourceImageSize, roundTripped.SourceImageSize);
    }

    [Fact]
    public void Orientation_RespectsCoordinateFrameHandedness()
    {
        var pts = new VisionPoint2D[] { new(0, 0), new(10, 0), new(10, 10), new(0, 10) };

        // Y-down image: (0,0)->(10,0) right, ->(10,10) down => visually CW.
        Assert.Equal(ContourOrientation.Cw,
            ContourCanonicalizer.ComputeOrientation(pts, isClosed: true, isOrdered: true, coordinateFrame: "image"));

        // Y-up world: (0,0)->(10,0) right, ->(10,10) up => visually CCW.
        Assert.Equal(ContourOrientation.Ccw,
            ContourCanonicalizer.ComputeOrientation(pts, isClosed: true, isOrdered: true, coordinateFrame: "world:plane:mm"));
    }

    [Fact]
    public void OpenUnorderedAndSelfIntersectingContours_FollowTopologyRules()
    {
        // Open contour forces IsHole=false and Orientation=none; self-intersection stays valid with diagnostic.
        var bowTie = new VisionPoint2D[] { new(0, 0), new(10, 10), new(10, 0), new(0, 10) };

        var open = ContourCanonicalizer.Canonicalize(new VisionContour(
            0, bowTie, -1, IsHole: true, 0, 20, 0, default, default)
        { IsClosed = false });

        Assert.False(open.IsClosed);
        Assert.False(open.IsHole);
        Assert.Equal(ContourOrientation.None, open.Orientation);
        Assert.True(open.IsValid);
        Assert.Contains("\"selfIntersecting\":true", open.DiagnosticsJson!, StringComparison.Ordinal);

        // Closed self-intersecting contour is invalid.
        var closedSelfIntersecting = ContourCanonicalizer.Canonicalize(new VisionContour(
            0, bowTie, -1, IsHole: false, 0, 20, 0, default, default)
        { IsClosed = true });

        Assert.False(closedSelfIntersecting.IsValid);
        Assert.Contains("selfIntersection", closedSelfIntersecting.DiagnosticsJson!, StringComparison.Ordinal);

        // Unordered closed contour has orientation=none and is invalid.
        var unordered = ContourCanonicalizer.Canonicalize(new VisionContour(
            0, [new(0, 0), new(10, 0), new(10, 10), new(0, 10)], -1, IsHole: false, 100, 40, 0.7, default, default)
        { IsClosed = true, IsOrdered = false });

        Assert.Equal(ContourOrientation.None, unordered.Orientation);
        Assert.False(unordered.IsValid);
    }

    [Fact]
    public async Task ContourExtractAndFilter_EmitUnifiedMetadata()
    {
        using var source = new Mat(120, 160, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(source, new Rect(20, 20, 100, 80), Scalar.All(255), -1);
        Cv2.Rectangle(source, new Rect(45, 35, 40, 40), Scalar.All(0), -1);

        using var inputImage = VisionImage.Own(source.Clone());
        var extractResult = await new ContourExtractNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(inputImage) }),
            new NodeDefinition("extract-1", "contour.extract", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"mode":"all","binarize":"direct"}""")),
            CancellationToken.None);

        var extracted = extractResult.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        Assert.Equal(2, extracted.Count);

        var outer = extracted.Single(c => !c.IsHole);
        var hole = extracted.Single(c => c.IsHole);

        Assert.Equal("extract-1", outer.SourceId);
        Assert.Equal(ContourPrecision.Pixel, outer.PixelOrSubpixel);
        Assert.Equal(new VisionImageSize(160, 120), outer.SourceImageSize);
        Assert.Equal(ContourOrientation.Cw, outer.Orientation);
        Assert.Equal(ContourOrientation.Ccw, hole.Orientation);
        Assert.Equal(outer.ContourId, hole.ParentId);
        Assert.Equal(outer.Points.Count, outer.PointCount);
        Assert.True(outer.IsValid);
        Assert.True(hole.IsValid);

        // Filter to holes only: ParentId becomes null while ContourId remains preserved.
        var filterResult = await new ContourFilterNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours(extracted) }),
            new NodeDefinition("filter-1", "contour.filter", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"hierarchy":"holes"}""")),
            CancellationToken.None);

        var filtered = filterResult.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        var keptHole = Assert.Single(filtered);
        Assert.Equal(hole.ContourId, keptHole.ContourId);
        Assert.Null(keptHole.ParentId);
        Assert.Equal(-1, keptHole.ParentIndex);
    }

    [Fact]
    public async Task ContourExtract_SupportsMaskAdaptiveTreeConnectivityApproximationSubpixelAndCounts()
    {
        // 1. Mask + sourceRegion + candidateCount/emittedCount/truncated + adaptive binarization
        using var gray = new Mat(120, 160, MatType.CV_8UC1, Scalar.All(30));
        Cv2.Rectangle(gray, new Rect(10, 10, 30, 30), Scalar.All(220), -1);
        Cv2.Rectangle(gray, new Rect(60, 10, 30, 30), Scalar.All(220), -1);
        Cv2.Rectangle(gray, new Rect(110, 10, 30, 30), Scalar.All(220), -1);

        using var mask = new Mat(120, 160, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mask, new Rect(0, 0, 105, 120), Scalar.All(255), -1); // excludes 3rd rectangle

        using var grayImg = VisionImage.Own(gray.Clone());
        using var maskImg = VisionImage.Own(mask.Clone());

        var maskedRes = await new ContourExtractNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(grayImg),
                ["mask"] = VisionValue.Image(maskImg)
            }),
            new NodeDefinition("extract-mask", "contour.extract", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"mode":"external","binarize":"adaptive","adaptiveBlockSize":15,"adaptiveC":-5,"maxCount":1,"subpixel":true,"approximation":"none"}""")),
            CancellationToken.None);

        Assert.Equal(2, maskedRes.Outputs["candidateCount"].Require<long>("candidateCount"));
        Assert.Equal(1, maskedRes.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.True(maskedRes.Outputs["truncated"].Require<bool>("truncated"));

        var sourceRegion = maskedRes.Outputs["sourceRegion"].Require<VisionRegion>("sourceRegion");
        Assert.Equal(160, sourceRegion.Width);
        Assert.Equal(120, sourceRegion.Height);
        Assert.NotEmpty(sourceRegion.Components);

        var subpixelContour = Assert.Single(maskedRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours"));
        Assert.Equal(ContourPrecision.Subpixel, subpixelContour.PixelOrSubpixel);
        Assert.InRange(subpixelContour.Quality, 0.01, 1.0);
        Assert.Contains(subpixelContour.Points, p => Math.Abs(p.X - Math.Round(p.X)) > 1e-4 || Math.Abs(p.Y - Math.Round(p.Y)) > 1e-4);

        // 2. Full tree hierarchy: outer -> hole -> island outer
        using var treeMat = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(treeMat, new Rect(10, 10, 140, 140), Scalar.All(255), -1);
        Cv2.Rectangle(treeMat, new Rect(30, 30, 100, 100), Scalar.All(0), -1);
        Cv2.Rectangle(treeMat, new Rect(55, 55, 50, 50), Scalar.All(255), -1);
        using var treeImg = VisionImage.Own(treeMat.Clone());

        var treeRes = await new ContourExtractNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(treeImg) }),
            new NodeDefinition("extract-tree", "contour.extract", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"mode":"tree","binarize":"direct"}""")),
            CancellationToken.None);

        var treeContours = treeRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        Assert.Equal(3, treeContours.Count);
        Assert.Equal(2, treeContours.Count(c => !c.IsHole));
        Assert.Equal(1, treeContours.Count(c => c.IsHole));

        // 3. 4-connectivity vs 8-connectivity on diagonal bridge
        using var diagMat = new Mat(20, 20, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(diagMat, new Rect(3, 3, 4, 4), Scalar.All(255), -1);
        Cv2.Rectangle(diagMat, new Rect(7, 7, 4, 4), Scalar.All(255), -1); // touches (6,6)-(7,7) diagonally only
        using var diagImg = VisionImage.Own(diagMat.Clone());

        var res8 = await new ContourExtractNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(diagImg) }),
            new NodeDefinition("extract-8", "contour.extract", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"mode":"external","binarize":"direct","connectivity":"8"}""")),
            CancellationToken.None);
        var res4 = await new ContourExtractNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(diagImg) }),
            new NodeDefinition("extract-4", "contour.extract", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"mode":"external","binarize":"direct","connectivity":"4"}""")),
            CancellationToken.None);

        Assert.Equal(1, res8.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.Equal(2, res4.Outputs["emittedCount"].Require<long>("emittedCount"));
    }

    [Fact]
    public async Task ContourFilter_SupportsMultiCriteriaLogicSortingRejectionReasonsAndConditionHits()
    {
        // Build 4 contours:
        // 0: big square (outer, 40x40, area=1600, 1 child hole)
        // 1: hole inside 0 (10x10, area=100, isHole=true, parent=0)
        // 2: elongated rectangle (60x10, area=600, aspectRatio=6, rectangularity=1)
        // 3: open segment (isClosed=false, area=0, perimeter=50)
        var contours = new VisionContour[]
        {
            new(0, [new(0, 0), new(40, 0), new(40, 40), new(0, 40)], -1, false, 1600, 160, 0.785,
                new VisionRectangle2D(0, 0, 40, 40), new VisionCircle(20, 20, 28.3)) { ContourId = "c0", IsClosed = true },
            new(1, [new(15, 15), new(25, 15), new(25, 25), new(15, 25)], 0, true, 100, 40, 0.785,
                new VisionRectangle2D(15, 15, 10, 10), new VisionCircle(20, 20, 7.1)) { ContourId = "c1", IsClosed = true },
            new(2, [new(100, 10), new(160, 10), new(160, 20), new(100, 20)], -1, false, 600, 140, 0.38,
                new VisionRectangle2D(100, 10, 60, 10), new VisionCircle(130, 15, 30.4)) { ContourId = "c2", IsClosed = true },
            new(3, [new(0, 100), new(50, 100)], -1, false, 0, 50, 0,
                new VisionRectangle2D(0, 100, 50, 0), new VisionCircle(25, 100, 25)) { ContourId = "c3", IsClosed = false }
        };

        // 1. AND combination with closedFilter, minHoleCount, minPerimeter, minRectangularity, sortBy=area desc
        var andResult = await new ContourFilterNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours(contours) }),
            new NodeDefinition("filter-and", "contour.filter", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"combineMode":"and","closedFilter":"closed","minPerimeter":100,"minRectangularity":0.8,"sortBy":"area","sortOrder":"asc","maxCount":1}""")),
            CancellationToken.None);

        Assert.Equal(4, andResult.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(2, andResult.Outputs["matchedCount"].Require<long>("matchedCount")); // c0 (1600) and c2 (600)
        Assert.Equal(1, andResult.Outputs["count"].Require<long>("count")); // sorted asc => c2 kept, c0 truncated
        Assert.True(andResult.Outputs["truncated"].Require<bool>("truncated"));

        var kept = andResult.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        Assert.Equal("c2", kept[0].ContourId);
        Assert.Equal("[2]", andResult.Outputs["sourceIndicesJson"].Require<string>("sourceIndicesJson"));

        using var reasonsDoc = JsonDocument.Parse(andResult.Outputs["rejectionReasonsJson"].Require<string>("rejectionReasonsJson"));
        var reasonsArr = reasonsDoc.RootElement.EnumerateArray().ToArray();
        Assert.Equal(4, reasonsArr.Length);
        Assert.Contains("maxCount", reasonsArr[0].GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("perimeter", reasonsArr[1].GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
        Assert.True(reasonsArr[2].GetProperty("kept").GetBoolean());
        Assert.Contains("closed", reasonsArr[3].GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));

        using var hitsDoc = JsonDocument.Parse(andResult.Outputs["conditionHitsJson"].Require<string>("conditionHitsJson"));
        Assert.True(hitsDoc.RootElement.GetProperty("perimeter").GetProperty("active").GetBoolean());
        Assert.Equal(2, hitsDoc.RootElement.GetProperty("perimeter").GetProperty("matchedCount").GetInt32());
        Assert.Equal(2, hitsDoc.RootElement.GetProperty("perimeter").GetProperty("rejectedCount").GetInt32());

        // 2. OR + NOT (negate=true): match contours that are NEITHER holes NOR having minHoleCount >= 1
        var orNotResult = await new ContourFilterNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours(contours) }),
            new NodeDefinition("filter-or-not", "contour.filter", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"combineMode":"or","negate":true,"hierarchy":"holes","minHoleCount":1}""")),
            CancellationToken.None);

        var orNotKept = orNotResult.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        Assert.Equal(new[] { "c2", "c3" }, orNotKept.Select(c => c.ContourId));
    }

    [Fact]
    public async Task ContourFromMask_SupportsStrictMaskProbabilityHolesConnectivityAreaConsistencyAndEmptyStatus()
    {
        // 1. Strict 8-bit mask rejects CV_8UC3
        using var bgr = new Mat(40, 40, MatType.CV_8UC3, Scalar.All(0));
        using var bgrImg = VisionImage.Own(bgr.Clone());
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ContourFromMaskNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(bgrImg) }),
                new NodeDefinition("fm-strict", "contour.fromMask", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"strictMask":true,"maskMode":"byte"}""")),
                CancellationToken.None));

        // 2. Float probability map with hole + area consistency + orientation
        using var prob = new Mat(100, 100, MatType.CV_32FC1, Scalar.All(0.1f));
        Cv2.Rectangle(prob, new Rect(10, 10, 80, 80), Scalar.All(0.9f), -1);
        Cv2.Rectangle(prob, new Rect(30, 30, 40, 40), Scalar.All(0.2f), -1);
        using var probImg = VisionImage.Own(prob.Clone());

        var probRes = await new ContourFromMaskNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(probImg) }),
            new NodeDefinition("fm-prob", "contour.fromMask", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"maskMode":"probability","probabilityThreshold":0.5,"retrieval":"all"}""")),
            CancellationToken.None);

        var probContours = probRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        Assert.Equal(2, probContours.Count);
        var outer = probContours.Single(c => !c.IsHole);
        var hole = probContours.Single(c => c.IsHole);
        Assert.Equal(ContourOrientation.Cw, outer.Orientation);
        Assert.Equal(ContourOrientation.Ccw, hole.Orientation);
        Assert.Equal(outer.ContourId, hole.ParentId);
        Assert.False(probRes.Outputs["isEmpty"].Require<bool>("isEmpty"));
        Assert.True(probRes.Outputs["areaConsistent"].Require<bool>("areaConsistent"));
        Assert.Equal(80 * 80 - 40 * 40, probRes.Outputs["regionArea"].Require<double>("regionArea"), 1);

        // 3. 4-connectivity vs 8-connectivity
        using var diag = new Mat(20, 20, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(diag, new Rect(3, 3, 4, 4), Scalar.All(255), -1);
        Cv2.Rectangle(diag, new Rect(7, 7, 4, 4), Scalar.All(255), -1);
        using var diagImg = VisionImage.Own(diag.Clone());

        var res4 = await new ContourFromMaskNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(diagImg) }),
            new NodeDefinition("fm-4", "contour.fromMask", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"strictMask":true,"connectivity":"4"}""")),
            CancellationToken.None);
        Assert.Equal(2, res4.Outputs["count"].Require<long>("count"));

        // 4. Empty mask explicit status
        using var empty = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        using var emptyImg = VisionImage.Own(empty.Clone());
        var emptyRes = await new ContourFromMaskNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(emptyImg) }),
            new NodeDefinition("fm-empty", "contour.fromMask", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"strictMask":true}""")),
            CancellationToken.None);

        Assert.True(emptyRes.Outputs["isEmpty"].Require<bool>("isEmpty"));
        Assert.False(emptyRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0, emptyRes.Outputs["count"].Require<long>("count"));
        Assert.Equal("empty-mask", emptyRes.Summary["emptyStatus"]);
        Assert.True(emptyRes.Outputs["areaConsistent"].Require<bool>("areaConsistent"));
    }

    [Fact]
    public async Task ContourFromPoints_SupportsOrderednessModesDuplicatesSelfIntersectionAndOrderedOutput()
    {
        // 1. Unordered points with sequential mode must be rejected explicitly
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ContourFromPointsNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue>()),
                new NodeDefinition("fp-unord", "contour.fromPoints", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                        """{"pointsJson":"[[0,0],[10,10],[10,0],[0,10]]","pointsOrdered":false,"generationMode":"sequential"}""")),
                CancellationToken.None));

        // 2. Convex hull on unordered points with interior point and duplicate
        var hullRes = await new ContourFromPointsNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            new NodeDefinition("fp-hull", "contour.fromPoints", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"pointsJson":"[[0,0],[5,5],[10,0],[10,10],[0,0],[0,10]]","pointsOrdered":false,"generationMode":"convexHull","closed":true}""")),
            CancellationToken.None);

        Assert.True(hullRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("convexHull", hullRes.Outputs["generationMode"].Require<string>("generationMode"));
        Assert.False(hullRes.Outputs["pointsOrdered"].Require<bool>("pointsOrdered"));
        Assert.Equal(1, hullRes.Outputs["duplicateCount"].Require<long>("duplicateCount"));
        Assert.False(hullRes.Outputs["selfIntersecting"].Require<bool>("selfIntersecting"));
        var hullContour = Assert.Single(hullRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours"));
        Assert.Equal(4, hullContour.PointCount); // interior (5,5) excluded
        Assert.Equal(ContourOrientation.Cw, hullContour.Orientation);
        Assert.True(hullContour.IsValid);
        Assert.NotEmpty(hullRes.Outputs["orderedPointsJson"].Require<string>("orderedPointsJson"));

        // 3. Nearest neighbor on unordered square vertices
        var nnRes = await new ContourFromPointsNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            new NodeDefinition("fp-nn", "contour.fromPoints", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"pointsJson":"[[0,0],[10,10],[10,0],[0,10]]","pointsOrdered":false,"generationMode":"nearestNeighbor","closed":true}""")),
            CancellationToken.None);
        Assert.False(nnRes.Outputs["selfIntersecting"].Require<bool>("selfIntersecting"));
        var nnContour = Assert.Single(nnRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours"));
        Assert.True(nnContour.IsValid);

        // 4. Alpha Shape on L-shaped point set
        var alphaRes = await new ContourFromPointsNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            new NodeDefinition("fp-alpha", "contour.fromPoints", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"pointsJson":"[[0,0],[10,0],[20,0],[20,10],[10,10],[10,20],[0,20],[0,10]]","pointsOrdered":false,"generationMode":"alphaShape","alpha":12,"closed":true}""")),
            CancellationToken.None);
        Assert.True(alphaRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("alphaShape", alphaRes.Outputs["generationMode"].Require<string>("generationMode"));
        var alphaContour = Assert.Single(alphaRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours"));
        Assert.True(alphaContour.IsValid);

        // 5. Self-intersecting sequential closed contour reports selfIntersecting=true and IsValid=false
        var bowRes = await new ContourFromPointsNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            new NodeDefinition("fp-bow", "contour.fromPoints", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"pointsJson":"[[0,0],[10,10],[10,0],[0,10]]","pointsOrdered":true,"generationMode":"sequential","closed":true}""")),
            CancellationToken.None);
        Assert.True(bowRes.Outputs["selfIntersecting"].Require<bool>("selfIntersecting"));
        var bowContour = Assert.Single(bowRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours"));
        Assert.False(bowContour.IsValid);
    }

    [Fact]
    public async Task ContourToPoints_SupportsByCountOrientationArcLengthCurvatureAndMetadata()
    {
        var holeContour = new VisionContour(
            0,
            [new(0, 0), new(20, 0), new(20, 20), new(0, 20)],
            -1,
            IsHole: true,
            400,
            80,
            0.785,
            new VisionRectangle2D(0, 0, 20, 20),
            new VisionCircle(10, 10, 14.14))
        {
            ContourId = "hole-42",
            CoordinateFrame = "roi:crop-1",
            Unit = "mm",
            PixelOrSubpixel = ContourPrecision.Subpixel,
            IsClosed = true
        };

        var res = await new ContourToPointsNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([holeContour]) }),
            new NodeDefinition("tp-1", "contour.toPoints", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"resample":"byCount","targetPointCount":16,"orientationMode":"canonical","closed":true}""")),
            CancellationToken.None);

        Assert.True(res.Outputs["found"].Require<bool>("found"));
        Assert.Equal("byCount", res.Outputs["resamplingMode"].Require<string>("resamplingMode"));
        Assert.Equal(16, res.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.Equal(80d, res.Outputs["arcLength"].Require<double>("arcLength"), 3);
        Assert.Equal(5d, res.Outputs["samplingSpacing"].Require<double>("samplingSpacing"), 3);
        Assert.Equal("hole-42", res.Outputs["contourId"].Require<string>("contourId"));
        Assert.True(res.Outputs["isHole"].Require<bool>("isHole"));
        Assert.Equal("roi:crop-1", res.Outputs["coordinateFrame"].Require<string>("coordinateFrame"));
        Assert.Equal("mm", res.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(ContourPrecision.Subpixel, res.Outputs["pixelOrSubpixel"].Require<string>("pixelOrSubpixel"));
        Assert.Equal(ContourOrientation.Ccw, res.Outputs["orientation"].Require<string>("orientation"));

        var arcLengths = res.Outputs["arcLengths"].Require<IReadOnlyList<double>>("arcLengths");
        Assert.Equal(16, arcLengths.Count);
        Assert.Equal(0d, arcLengths[0], 6);
        Assert.True(arcLengths[^1] > 70d && arcLengths[^1] <= 80d);

        var curvatures = res.Outputs["curvatures"].Require<IReadOnlyList<double>>("curvatures");
        Assert.Equal(16, curvatures.Count);
        Assert.Contains(curvatures, k => Math.Abs(k) > 1e-3); // corners have non-zero curvature
    }

    [Fact]
    public async Task ContourProperties_ComputesFullGeometryTopologyAndFiveAreaTypes()
    {
        // Outer subpixel rectangle (40x20, area=800) with one hole (10x10, area=100) => netArea=700
        var outer = new VisionContour(
            0,
            [new(0.5, 0.5), new(40.5, 0.5), new(40.5, 20.5), new(0.5, 20.5)],
            -1,
            IsHole: false,
            800,
            120,
            4 * Math.PI * 800 / (120 * 120),
            new VisionRectangle2D(0.5, 0.5, 40, 20),
            new VisionCircle(20.5, 10.5, 22.36))
        {
            ContourId = "outer-0",
            PixelOrSubpixel = ContourPrecision.Subpixel,
            IsClosed = true
        };
        var hole = new VisionContour(
            1,
            [new(10, 5), new(10, 15), new(20, 15), new(20, 5)],
            0,
            IsHole: true,
            100,
            40,
            0.785,
            new VisionRectangle2D(10, 5, 10, 10),
            new VisionCircle(15, 10, 7.07))
        {
            ContourId = "hole-1",
            PixelOrSubpixel = ContourPrecision.Pixel,
            IsClosed = true
        };

        var res = await new ContourPropertiesNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([outer, hole]) }),
            new NodeDefinition("props-1", "contour.properties", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"selectBy":"largest"}""")),
            CancellationToken.None);

        Assert.Equal(1d, res.Outputs["rectangularity"].Require<double>("rectangularity"), 3);
        Assert.Equal(40d, res.Outputs["majorAxisLength"].Require<double>("majorAxisLength"), 2);
        Assert.Equal(20d, res.Outputs["minorAxisLength"].Require<double>("minorAxisLength"), 2);
        Assert.InRange(res.Outputs["principalAngleDeg"].Require<double>("principalAngleDeg"), -90d, 90d);
        Assert.True(res.Outputs["maxCurvature"].Require<double>("maxCurvature") > 0d);
        Assert.Equal(1, res.Outputs["holeCount"].Require<long>("holeCount"));
        Assert.Equal(new VisionPoint2D(0.5, 0.5), res.Outputs["startPoint"].Require<VisionPoint2D>("startPoint"));
        Assert.Equal(new VisionPoint2D(0.5, 20.5), res.Outputs["endPoint"].Require<VisionPoint2D>("endPoint"));
        Assert.True(res.Outputs["isClosed"].Require<bool>("isClosed"));
        Assert.False(res.Outputs["isSelfIntersecting"].Require<bool>("isSelfIntersecting"));
        Assert.Equal(ContourOrientation.Cw, res.Outputs["orientation"].Require<string>("orientation"));

        // 5 distinct areas
        Assert.True(res.Outputs["pixelArea"].Require<double>("pixelArea") > 750d);
        Assert.Equal(800d, res.Outputs["geometricArea"].Require<double>("geometricArea"), 3);
        Assert.Equal(800d, res.Outputs["subpixelArea"].Require<double>("subpixelArea"), 3);
        Assert.Equal(800d, res.Outputs["externalArea"].Require<double>("externalArea"), 3);
        Assert.Equal(700d, res.Outputs["netArea"].Require<double>("netArea"), 3);
    }

    [Fact]
    public async Task ContourConvexity_OutputsHullContourDefectMetricsDirectionNoiseSuppressionAndLocalScope()
    {
        // Square (0..100, 0..100) with:
        // - Real wide notch on top edge: (30,0) -> (40,15) -> (50,15) -> (60,0)  (depth=15, width=30, span=2)
        // - 1-point narrow spike on right edge: (100,49) -> (97,50) -> (100,51) (depth=3, width=2, span=1)
        var pts = new VisionPoint2D[]
        {
            new(0, 0), new(20, 0), new(30, 0), new(40, 15), new(50, 15), new(60, 0), new(70, 0), new(100, 0),
            new(100, 49), new(97, 50), new(100, 51),
            new(100, 100), new(0, 100)
        };
        var notched = new VisionContour(
            0, pts, -1, false, 9500, 430, 0.65,
            new VisionRectangle2D(0, 0, 100, 100),
            new VisionCircle(50, 50, 70.7))
        { IsClosed = true };

        // 1. Global scope with noise suppression (noiseMinPoints=2, noiseMinWidth=5)
        var globalRes = await new ContourConvexityNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([notched]) }),
            new NodeDefinition("cvx-global", "contour.convexity", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"analysisScope":"global","minDefectDepth":0.5,"noiseMinPoints":2,"noiseMinWidth":5}""")),
            CancellationToken.None);

        Assert.True(globalRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1, globalRes.Outputs["defectCount"].Require<long>("defectCount"));
        Assert.Equal(1, globalRes.Outputs["noiseCount"].Require<long>("noiseCount"));
        Assert.Equal(15d, globalRes.Outputs["defectDepth"].Require<double>("defectDepth"), 3);
        Assert.Equal(30d, globalRes.Outputs["defectWidth"].Require<double>("defectWidth"), 3);
        Assert.True(globalRes.Outputs["defectArea"].Require<double>("defectArea") > 200d);
        var pos = globalRes.Outputs["defectPosition"].Require<VisionPoint2D>("defectPosition");
        Assert.Equal(15d, pos.Y, 3);
        // Notch points downward (+Y => +90 deg)
        Assert.InRange(globalRes.Outputs["defectDirectionDeg"].Require<double>("defectDirectionDeg"), 60d, 120d);

        var hullContours = globalRes.Outputs["hullContour"].Require<IReadOnlyList<VisionContour>>("hullContour");
        var hull = Assert.Single(hullContours);
        Assert.Equal(4, hull.PointCount);
        Assert.Equal(ContourOrientation.Cw, hull.Orientation);

        using var defectsDoc = JsonDocument.Parse(globalRes.Outputs["defectsJson"].Require<string>("defectsJson"));
        var items = defectsDoc.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Contains(items, x => x.GetProperty("classification").GetString() == "real-defect");
        Assert.Contains(items, x => x.GetProperty("classification").GetString() == "sampling-noise");

        // 2. Local scope with localWindowPoints=3
        var localRes = await new ContourConvexityNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([notched]) }),
            new NodeDefinition("cvx-local", "contour.convexity", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"analysisScope":"local","localWindowPoints":3,"minDefectDepth":0.5,"noiseMinPoints":2,"noiseMinWidth":5}""")),
            CancellationToken.None);

        Assert.True(localRes.Outputs["found"].Require<bool>("found"));
        Assert.True(localRes.Outputs["defectCount"].Require<long>("defectCount") >= 1);
    }

    [Fact]
    public async Task ContourMerge_SupportsDirectionalCurvatureSelfIntersectionRejectionAndAuditOutputs()
    {
        // Two aligned horizontal open contours (gap=3) + one perpendicular vertical contour nearby (gap=2)
        var h1 = new VisionContour(0, [new(0, 10), new(20, 10)], -1, false, 0, 20, 0, default, default)
        { ContourId = "h1", Closed = false };
        var h2 = new VisionContour(1, [new(23, 10), new(43, 10)], -1, false, 0, 20, 0, default, default)
        { ContourId = "h2", Closed = false };
        var v1 = new VisionContour(2, [new(21, 12), new(21, 32)], -1, false, 0, 20, 0, default, default)
        { ContourId = "v1", Closed = false };

        // 1. Directional mode: joins h1+h2 (aligned) and keeps v1 separate (90 deg misaligned), even though v1 is closer!
        var dirRes = await new ContourMergeNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([h1, h2, v1]) }),
            new NodeDefinition("merge-dir", "contour.merge", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"mode":"directional","gap":5,"maxEndpointAngleDeg":15,"rejectSelfIntersection":true}""")),
            CancellationToken.None);

        Assert.Equal(2, dirRes.Outputs["count"].Require<long>("count"));
        Assert.Equal(3, dirRes.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(1, dirRes.Outputs["mergeCount"].Require<long>("mergeCount"));
        Assert.Equal(6, dirRes.Outputs["pointsBefore"].Require<long>("pointsBefore"));
        Assert.Equal(6, dirRes.Outputs["pointsAfter"].Require<long>("pointsAfter"));
        Assert.Equal(0, dirRes.Outputs["selfIntersectingCount"].Require<long>("selfIntersectingCount"));
        Assert.False(dirRes.Outputs["holeRelationshipChanged"].Require<bool>("holeRelationshipChanged"));
        Assert.True(dirRes.Outputs["lengthAfter"].Require<double>("lengthAfter") > dirRes.Outputs["lengthBefore"].Require<double>("lengthBefore"));

        using var groupsDoc = JsonDocument.Parse(dirRes.Outputs["mergeGroupsJson"].Require<string>("mergeGroupsJson"));
        var groups = groupsDoc.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, groups.Length);
        var mergedGroup = groups.First(g => g.GetProperty("sourceContourIds").GetArrayLength() == 2);
        var sourceIds = mergedGroup.GetProperty("sourceContourIds").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(new[] { "h1", "h2" }, sourceIds);

        // 2. Curvature mode: two straight segments (k=0) merge, curved segment (k>0.1) with tight curvatureTolerance=0.01 does not merge
        var cStraight = new VisionContour(0, [new(0, 0), new(10, 0), new(20, 0)], -1, false, 0, 20, 0, default, default)
        { ContourId = "cs", Closed = false };
        var cBent = new VisionContour(1, [new(22, 0), new(25, 4), new(22, 8)], -1, false, 0, 10, 0, default, default)
        { ContourId = "cb", Closed = false };
        var curvRes = await new ContourMergeNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([cStraight, cBent]) }),
            new NodeDefinition("merge-curv", "contour.merge", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"mode":"curvature","gap":5,"maxEndpointAngleDeg":60,"curvatureTolerance":0.01}""")),
            CancellationToken.None);
        Assert.Equal(2, curvRes.Outputs["count"].Require<long>("count"));

        // 3. Self-intersection rejection: two segments whose join would cross an existing segment
        var s1 = new VisionContour(0, [new(0, 0), new(20, 0), new(20, 20), new(10, -5)], -1, false, 0, 50, 0, default, default)
        { ContourId = "s1", Closed = false };
        var s2 = new VisionContour(1, [new(10, -3), new(10, 10)], -1, false, 0, 13, 0, default, default)
        { ContourId = "s2", Closed = false };
        var safeRes = await new ContourMergeNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([s1, s2]) }),
            new NodeDefinition("merge-safe", "contour.merge", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"mode":"repair","gap":5,"rejectSelfIntersection":true}""")),
            CancellationToken.None);
        Assert.Equal(2, safeRes.Outputs["count"].Require<long>("count")); // rejected self-intersecting join
    }

    [Fact]
    public async Task ContourGen_SupportsAllShapesAngleUnitsSamplingSeedAndValidation()
    {
        var gen = new JLVisionContourGenNode();
        var emptyCtx = new NodeExecutionContext(new Dictionary<string, VisionValue>());

        // 1. Line with spacing sampling
        var lineRes = await gen.ExecuteAsync(emptyCtx,
            new NodeDefinition("g-line", "jlvision.contourGen", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"operator":"genLine","row":10,"column":20,"endRow":10,"endColumn":40,"samplingMode":"spacing","samplingSpacing":5}""")),
            CancellationToken.None);
        Assert.False(lineRes.Outputs["isClosed"].Require<bool>("isClosed"));
        Assert.Equal(new VisionPoint2D(20, 10), lineRes.Outputs["startPoint"].Require<VisionPoint2D>("startPoint"));
        Assert.Equal(new VisionPoint2D(40, 10), lineRes.Outputs["endPoint"].Require<VisionPoint2D>("endPoint"));
        Assert.Equal(5, lineRes.Outputs["pointCount"].Require<long>("pointCount"));
        (lineRes.Outputs["overlay"].Value as VisionImage)?.Dispose();

        // 2. Arc with degrees and fixed sampleCount
        var arcRes = await gen.ExecuteAsync(emptyCtx,
            new NodeDefinition("g-arc", "jlvision.contourGen", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"operator":"genArc","row":50,"column":50,"size":20,"angleUnit":"deg","startAngle":0,"endAngle":90,"samplingMode":"count","sampleCount":10}""")),
            CancellationToken.None);
        Assert.Equal(10, arcRes.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.False(arcRes.Outputs["isClosed"].Require<bool>("isClosed"));
        Assert.NotEmpty(arcRes.Outputs["generationParamsJson"].Require<string>("generationParamsJson"));
        (arcRes.Outputs["overlay"].Value as VisionImage)?.Dispose();

        // 3. Polygon + Spiral + Parametric
        foreach (var json in new[]
        {
            """{"operator":"genPolygon","row":50,"column":50,"size":15,"sides":5,"closed":true}""",
            """{"operator":"genSpiral","row":50,"column":50,"size":5,"length1":25,"turns":2}""",
            """{"operator":"genParametric","row":50,"column":50,"size":20,"length1":15,"parametricType":"lissajous","freqX":3,"freqY":2}"""
        })
        {
            var r = await gen.ExecuteAsync(emptyCtx,
                new NodeDefinition("g-shape", "jlvision.contourGen", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)),
                CancellationToken.None);
            Assert.True(r.Outputs["count"].Require<long>("count") >= 1);
            (r.Outputs["overlay"].Value as VisionImage)?.Dispose();
        }

        // 4. Sampled points reproducible with same seed
        var sampleJson = """{"operator":"genSamplePoints","row":50,"column":50,"size":20,"samplingMode":"count","sampleCount":16,"seed":123,"noiseSigma":0.5}""";
        var s1 = await gen.ExecuteAsync(emptyCtx, new NodeDefinition("g-s1", "jlvision.contourGen", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(sampleJson)), CancellationToken.None);
        var s2 = await gen.ExecuteAsync(emptyCtx, new NodeDefinition("g-s2", "jlvision.contourGen", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(sampleJson)), CancellationToken.None);
        Assert.Equal(s1.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours")[0].Points,
            s2.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours")[0].Points);
        (s1.Outputs["overlay"].Value as VisionImage)?.Dispose();
        (s2.Outputs["overlay"].Value as VisionImage)?.Dispose();

        // 5. Test shapes: concentricRing (outer+hole) & bowTie (self-intersecting)
        var ringRes = await gen.ExecuteAsync(emptyCtx,
            new NodeDefinition("g-ring", "jlvision.contourGen", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"genTestShape","testPattern":"concentricRing","row":50,"column":50,"size":30,"length1":15}""")),
            CancellationToken.None);
        var ringContours = ringRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
        Assert.Equal(2, ringContours.Count);
        Assert.Single(ringContours, c => c.IsHole);
        (ringRes.Outputs["overlay"].Value as VisionImage)?.Dispose();

        var bowRes = await gen.ExecuteAsync(emptyCtx,
            new NodeDefinition("g-bow", "jlvision.contourGen", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"genTestShape","testPattern":"bowTie","row":50,"column":50,"size":20}""")),
            CancellationToken.None);
        Assert.True(bowRes.Outputs["isSelfIntersecting"].Require<bool>("isSelfIntersecting"));
        Assert.False(bowRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours")[0].IsValid);
        (bowRes.Outputs["overlay"].Value as VisionImage)?.Dispose();

        // 6. Degenerate line rejected
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await gen.ExecuteAsync(emptyCtx,
                new NodeDefinition("g-bad", "jlvision.contourGen", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"genLine","row":10,"column":10,"endRow":10,"endColumn":10}""")),
                CancellationToken.None));
    }

    [Fact]
    public async Task ContourStandardSplitNodesAndContourOp_SupportManagedFallbackValidationAndScope()
    {
        var openPoly = new VisionContour(
            0, [new(0, 0), new(20, 0), new(40, 2), new(60, 0)], -1, false, 0, 60.2, 0,
            new VisionRectangle2D(0, 0, 60, 2), new VisionCircle(30, 1, 30))
        { ContourId = "op-0", Closed = false };
        var sq1 = new VisionContour(
            0, [new(0, 0), new(40, 0), new(40, 40), new(0, 40)], -1, false, 1600, 160, 0.785,
            new VisionRectangle2D(0, 0, 40, 40), new VisionCircle(20, 20, 28.3))
        { ContourId = "sq1", Closed = true };
        var sq2 = new VisionContour(
            0, [new(20, 0), new(60, 0), new(60, 40), new(20, 40)], -1, false, 1600, 160, 0.785,
            new VisionRectangle2D(20, 0, 40, 40), new VisionCircle(40, 20, 28.3))
        { ContourId = "sq2", Closed = true };

        // 1. Dedicated standard nodes
        var smoothRes = await new ContourSmoothNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([openPoly]) }),
            new NodeDefinition("st-smooth", "contour.smooth", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"regressionPoints":3}""")),
            CancellationToken.None);
        Assert.Equal("managed", smoothRes.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
        Assert.Equal("cross-platform", smoothRes.Outputs["platformScope"].Require<string>("platformScope"));

        var closeRes = await new ContourCloseNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([openPoly]) }),
            new NodeDefinition("st-close", "contour.close", null, null, null),
            CancellationToken.None);
        Assert.True(closeRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours")[0].IsClosed);

        var segRes = await new ContourSegmentNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([openPoly]) }),
            new NodeDefinition("st-seg", "contour.segment", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"smoothCount":1,"maxLineDist1":3,"maxLineDist2":3}""")),
            CancellationToken.None);
        Assert.Equal("opencv", segRes.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
        Assert.True(segRes.Outputs["pointCount"].Require<long>("pointCount") < openPoly.Points.Count);

        var parRes = await new ContourParallelNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([sq1]) }),
            new NodeDefinition("st-par", "contour.parallel", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"distance":2}""")),
            CancellationToken.None);
        Assert.Equal(1, parRes.Outputs["count"].Require<long>("count"));

        var clipRes = await new ContourClipNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([sq1]) }),
            new NodeDefinition("st-clip", "contour.clip", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"x":10,"y":10,"width":20,"height":20}""")),
            CancellationToken.None);
        Assert.Equal(400d, clipRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours")[0].Area, 2);

        var boolRes = await new ContourBooleanNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contour1"] = VisionValue.Contours([sq1]), ["contour2"] = VisionValue.Contours([sq2]) }),
            new NodeDefinition("st-bool", "contour.boolean", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operation":"intersection"}""")),
            CancellationToken.None);
        Assert.Equal("opencv", boolRes.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
        Assert.True(boolRes.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours")[0].Area > 700d);

        // 2. jlvision.contourOp managed fallback + explicit rejection + pre-validation
        var op = new JLVisionContourOpNode();
        var managedOpRes = await op.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contour"] = VisionValue.Contours([sq1]), ["contour2"] = VisionValue.Contours([sq2]) }),
            new NodeDefinition("op-diff", "jlvision.contourOp", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"differenceClosedContours","backend":"managed"}""")),
            CancellationToken.None);
        Assert.Equal("opencv", managedOpRes.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
        Assert.Equal("cross-platform", managedOpRes.Outputs["platformScope"].Require<string>("platformScope"));
        (managedOpRes.Outputs["overlay"].Value as VisionImage)?.Dispose();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await op.ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contour"] = VisionValue.Contours([sq1]) }),
                new NodeDefinition("op-bad", "jlvision.contourOp", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"unknownOperatorXYZ"}""")),
                CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await op.ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contour"] = VisionValue.Contours([sq1]) }),
                new NodeDefinition("op-winonly", "jlvision.contourOp", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"addNoiseWhiteContourXld","backend":"managed"}""")),
                CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await op.ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contour"] = VisionValue.Contours([sq1]) }),
                new NodeDefinition("op-preval", "jlvision.contourOp", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"selectShapeXld","min":100,"max":10}""")),
                CancellationToken.None));
    }

    [Fact]
    public async Task FeatureExtract_Supports16BitRoiSubpixelMethodsGradientFilterAndQualityMetrics()
    {
        var node = new JLVisionFeatureExtractNode();

        // 1. 16-bit image with bright circle + local ROI + edgesSubPix + parabolic subpixel + arc fitResidual
        using var mat16 = new Mat(120, 120, MatType.CV_16UC1, Scalar.All(2000));
        Cv2.Circle(mat16, new Point(60, 60), 30, Scalar.All(55000), -1);
        using var img16 = VisionImage.Own(mat16.Clone());
        var roi = new VisionRoi(VisionRoiType.Rectangle, 15, 15, 90, 90);

        var res16 = await node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(img16),
                ["roi"] = VisionValue.Roi(roi)
            }),
            new NodeDefinition("fe-16", "jlvision.featureExtract", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"operator":"edgesSubPix","featureKind":"arc","subpixelMethod":"parabolic","sigma":1.2,"low":5,"high":15}""")),
            CancellationToken.None);

        Assert.True(res16.Outputs["found"].Require<bool>("found"));
        Assert.True(res16.Outputs["count"].Require<long>("count") >= 1);
        Assert.InRange(res16.Outputs["edgeQuality"].Require<double>("edgeQuality"), 0.01, 1.0);
        Assert.True(res16.Outputs["signalToNoise"].Require<double>("signalToNoise") > 1d);
        Assert.True(res16.Outputs["positionUncertainty"].Require<double>("positionUncertainty") > 0d);
        Assert.True(res16.Outputs["fitResidual"].Require<double>("fitResidual") >= 0d);
        Assert.Equal("both", res16.Outputs["polarity"].Require<string>("polarity"));
        Assert.NotEmpty(res16.Outputs["candidateMetricsJson"].Require<string>("candidateMetricsJson"));

        // 2. Dark line centerline with polarity="dark" & gaussian subpixelMethod
        using var lineMat = new Mat(80, 100, MatType.CV_8UC1, Scalar.All(220));
        Cv2.Line(lineMat, new Point(10, 40), new Point(90, 40), Scalar.All(20), 3);
        using var lineImg = VisionImage.Own(lineMat.Clone());

        var lineRes = await node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(lineImg) }),
            new NodeDefinition("fe-line", "jlvision.featureExtract", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"operator":"linesGauss","featureKind":"centerline","subpixelMethod":"gaussian","polarity":"dark","sigma":1.2,"low":2,"high":8}""")),
            CancellationToken.None);

        Assert.True(lineRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("dark", lineRes.Outputs["polarity"].Require<string>("polarity"));
    }

    [Fact]
    public async Task DxfImport_SupportsEntitiesBlocksSplineLayerUnitMismatchHashAndFlipY()
    {
        var tempDxf = Path.Combine(Path.GetTempPath(), $"vswc-dxf-test-{Guid.NewGuid():N}.dxf");
        try
        {
            var dxfContent = string.Join("\n",
            [
                "0", "SECTION", "2", "HEADER",
                "9", "$ACADVER", "1", "AC1027",
                "9", "$INSUNITS", "70", "4",
                "0", "ENDSEC",
                "0", "SECTION", "2", "BLOCKS",
                "0", "BLOCK", "2", "B1", "10", "0", "20", "0",
                "0", "LINE", "8", "L_BLOCK", "10", "0", "20", "0", "11", "10", "21", "0",
                "0", "ENDBLK",
                "0", "ENDSEC",
                "0", "SECTION", "2", "ENTITIES",
                "0", "INSERT", "2", "B1", "8", "0", "10", "100", "20", "50",
                "0", "CIRCLE", "8", "L_MAIN", "10", "20", "20", "30", "40", "10",
                "0", "CIRCLE", "8", "L_MAIN", "10", "20", "20", "30", "40", "10", // duplicate
                "0", "ARC", "8", "L_MAIN", "10", "0", "20", "0", "40", "10", "50", "0", "51", "90",
                "0", "LWPOLYLINE", "8", "L_MAIN", "70", "1", "10", "0", "20", "0", "10", "20", "20", "0", "10", "20", "20", "10", "10", "0", "20", "10",
                "0", "SPLINE", "8", "L_MAIN", "70", "0", "71", "3",
                "40", "0", "40", "0", "40", "0", "40", "0", "40", "1", "40", "1", "40", "1", "40", "1",
                "10", "0", "20", "0", "10", "10", "20", "20", "10", "20", "20", "20", "10", "30", "20", "0",
                "0", "TEXT", "8", "L_MAIN", "10", "5", "20", "5", "1", "NOTE",
                "0", "ENDSEC",
                "0", "EOF"
            ]);
            await File.WriteAllTextAsync(tempDxf, dxfContent);

            var node = new JLVisionDxfImportNode();
            var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>());

            // 1. Unit mismatch rejected (prevent mm vs inch mixing)
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await node.ExecuteAsync(ctx,
                    new NodeDefinition("dxf-mismatch", "jlvision.dxfImport", null, null,
                        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                            JsonSerializer.Serialize(new { path = tempDxf, unit = "inch", scale = 1.0 }))),
                    CancellationToken.None));

            // 2. Full import with autoDetectUnit, block expansion, spline evaluation, flipY, chunked reading
            var res = await node.ExecuteAsync(ctx,
                new NodeDefinition("dxf-ok", "jlvision.dxfImport", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                        JsonSerializer.Serialize(new
                        {
                            path = tempDxf,
                            unit = "unspecified",
                            autoDetectUnit = true,
                            expandBlocks = true,
                            splineSamplesPerSpan = 16,
                            flipY = true,
                            offsetY = 200.0,
                            chunkSize = 128
                        }))),
                CancellationToken.None);

            Assert.True(res.Outputs["found"].Require<bool>("found"));
            Assert.Equal("mm", res.Outputs["unit"].Require<string>("unit"));
            Assert.Equal("mm", res.Outputs["detectedUnit"].Require<string>("detectedUnit"));
            Assert.Equal("AC1027", res.Outputs["dxfVersion"].Require<string>("dxfVersion"));
            Assert.Equal(64, res.Outputs["fileHash"].Require<string>("fileHash").Length);
            Assert.Equal(1, res.Outputs["duplicateEntityCount"].Require<long>("duplicateEntityCount"));
            Assert.Equal(5, res.Outputs["entityCount"].Require<long>("entityCount")); // INSERT->LINE + CIRCLE + ARC + LWPOLYLINE + SPLINE

            var contours = res.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
            Assert.Equal(5, contours.Count);
            // Block-expanded LINE at y=50, flipped with offsetY=200 => y = 150
            Assert.Contains(contours, c => c.Points.Count == 2 && Math.Abs(c.Points[0].X - 100) < 1e-3 && Math.Abs(c.Points[0].Y - 150) < 1e-3);
            // Spline evaluated densely (>= 16 points, not oversimplified to 4 control points)
            Assert.Contains(contours, c => c.SourceId.Contains(":SPLINE:", StringComparison.Ordinal) && c.Points.Count >= 16);
            // Unsupported TEXT entity tracked
            Assert.Contains("\"TEXT\":1", res.Outputs["unsupportedEntitiesJson"].Require<string>("unsupportedEntitiesJson"));

            // 3. Layer filter excludes L_BLOCK
            var layerRes = await node.ExecuteAsync(ctx,
                new NodeDefinition("dxf-layer", "jlvision.dxfImport", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                        JsonSerializer.Serialize(new { path = tempDxf, unit = "mm", layerFilter = "L_MAIN" }))),
                CancellationToken.None);
            Assert.Equal(4, layerRes.Outputs["count"].Require<long>("count"));
        }
        finally
        {
            if (File.Exists(tempDxf)) File.Delete(tempDxf);
        }
    }

    [Fact]
    public async Task DxfExport_SupportsDualModesLayersFittedGeometryValidationHashAndRoundTrip()
    {
        var tempDxf = Path.Combine(Path.GetTempPath(), $"vswc-dxf-exp-{Guid.NewGuid():N}.dxf");
        try
        {
            var outer = new VisionContour(
                0, [new(0, 0), new(50, 0), new(50, 30), new(0, 30)], -1, false, 1500, 160, 0.74,
                new VisionRectangle2D(0, 0, 50, 30), new VisionCircle(25, 15, 29.15))
            { ContourId = "outer-1", Unit = "mm", CoordinateFrame = "world:mm", IsClosed = true };
            var hole = new VisionContour(
                1, [new(15, 10), new(15, 20), new(30, 20), new(30, 10)], 0, true, 150, 50, 0.75,
                new VisionRectangle2D(15, 10, 15, 10), new VisionCircle(22.5, 15, 9))
            { ContourId = "hole-1", Unit = "mm", CoordinateFrame = "world:mm", IsClosed = true };

            var exportNode = new JLVisionDxfExportNode();

            // 1. Pre-export self-intersection rejection
            var bowTie = new VisionContour(
                0, [new(0, 0), new(10, 10), new(10, 0), new(0, 10)], -1, false, 0, 40, 0, default, default)
            { ContourId = "bad", Unit = "mm", CoordinateFrame = "world:mm", IsClosed = true };
            var err = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await exportNode.ExecuteAsync(
                    new NodeExecutionContext(new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours([bowTie]) }),
                    new NodeDefinition("exp-bad", "jlvision.dxfExport", null, null,
                        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(new { path = tempDxf }))),
                    CancellationToken.None));
            Assert.Contains("jlvision.dxf.invalidContour", err.Message);

            // 2. Export geometryWithMeasurementAnnotations + fittedCircle + fittedLine + annotationsJson
            var expRes = await exportNode.ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue>
                {
                    ["contours"] = VisionValue.Contours([outer, hole]),
                    ["fittedCircle"] = VisionValue.Circle(new VisionCircle(25, 15, 8)),
                    ["fittedLine"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(50, 30)))
                }),
                new NodeDefinition("exp-ok", "jlvision.dxfExport", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(new
                    {
                        path = tempDxf,
                        exportMode = "geometryWithMeasurementAnnotations",
                        dxfVersion = "AC1027",
                        layerPolicy = "byContourRole",
                        lineType = "DASHED",
                        annotationsJson = """[{"x":5,"y":5,"text":"PASS"}]""",
                        overwrite = true
                    }))),
                CancellationToken.None);

            Assert.Equal("written", expRes.Outputs["status"].Require<string>("status"));
            Assert.Equal("AC1027", expRes.Outputs["dxfVersion"].Require<string>("dxfVersion"));
            Assert.Equal("geometryWithMeasurementAnnotations", expRes.Outputs["exportMode"].Require<string>("exportMode"));
            Assert.Equal(64, expRes.Outputs["fileHash"].Require<string>("fileHash").Length);
            // 2 polylines + 2 contour TEXT + 1 CIRCLE + 1 LINE + 1 extra TEXT = 7 entities
            Assert.Equal(7, expRes.Outputs["entityCount"].Require<long>("entityCount"));

            var dxfText = await File.ReadAllTextAsync(tempDxf);
            Assert.Contains("OUTER_CONTOUR", dxfText);
            Assert.Contains("HOLE_CONTOUR", dxfText);
            Assert.Contains("ANNOTATIONS", dxfText);
            Assert.Contains("FITTED_GEOMETRY", dxfText);
            Assert.Contains("ID=outer-1", dxfText);
            Assert.Contains("PASS", dxfText);

            // 3. Round-trip back via jlvision.dxfImport
            var impRes = await new JLVisionDxfImportNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue>()),
                new NodeDefinition("imp-rt", "jlvision.dxfImport", null, null,
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                        JsonSerializer.Serialize(new { path = tempDxf, unit = "unspecified", autoDetectUnit = true }))),
                CancellationToken.None);
            Assert.Equal("mm", impRes.Outputs["unit"].Require<string>("unit"));
            Assert.Equal("AC1027", impRes.Outputs["dxfVersion"].Require<string>("dxfVersion"));
            Assert.Equal(expRes.Outputs["fileHash"].Require<string>("fileHash"), impRes.Outputs["fileHash"].Require<string>("fileHash"));
            // 2 polylines + 1 circle + 1 line = 4 geometric contours; 3 TEXT reported in unsupportedEntitiesJson
            Assert.Equal(4, impRes.Outputs["count"].Require<long>("count"));
            Assert.Contains("\"TEXT\":3", impRes.Outputs["unsupportedEntitiesJson"].Require<string>("unsupportedEntitiesJson"));
        }
        finally
        {
            if (File.Exists(tempDxf)) File.Delete(tempDxf);
        }
    }
}
