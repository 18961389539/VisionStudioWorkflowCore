using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class JlVisionAdvancedIntegrationTests
{
    private static NodeDefinition Node(IVisionNodeExecutor executor, object parameters) => new("advanced", executor.Type, null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)));
    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor, object parameters, Dictionary<string, VisionValue>? inputs = null) =>
        await executor.ExecuteAsync(new NodeExecutionContext(inputs ?? []), Node(executor, parameters), CancellationToken.None);
    private static void Release(NodeExecutorResult result)
    {
        foreach (var value in result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>().Distinct()) value.Dispose();
    }
    private static VisionRegion Region(int x = 20, int y = 20, int size = 24) => new(96, 96,
        [new(Enumerable.Range(y, size).Select(row => new VisionRegionRun(row, x, x + size - 1)).ToArray())]);
    private static VisionContour Rectangle()
    {
        var points = new List<VisionPoint2D>();
        for (var i = 0; i < 40; i++) points.Add(new(15.25 + i, 20.75));
        for (var i = 0; i < 20; i++) points.Add(new(55.25, 20.75 + i));
        for (var i = 0; i < 40; i++) points.Add(new(55.25 - i, 40.75));
        for (var i = 0; i <= 20; i++) points.Add(new(15.25, 40.75 - i));
        return new(0, points, -1, false, 800, 120, .7, new(15.25, 20.75, 40, 20), new(35.25, 30.75, 23))
        {
            CoordinateFrame = "Image"
        };
    }

    [Theory]
    [InlineData("linesGauss")]
    [InlineData("linesFacet")]
    [InlineData("linesColor")]
    [InlineData("edgesSubPix")]
    [InlineData("edgesColorSubPix")]
    [InlineData("pointsHarris")]
    [InlineData("pointsFoerstner")]
    [InlineData("detectEdgeSegments")]
    public async Task Features_ReturnGeometryOnSyntheticEdges(string operation)
    {
        using var mat = new Mat(96, 96, operation.Contains("Color") ? MatType.CV_8UC3 : MatType.CV_8UC1, Scalar.All(10));
        Cv2.Rectangle(mat, new Rect(20, 20, 50, 40), Scalar.All(230), -1);
        Cv2.Line(mat, new(10, 80), new(80, 80), Scalar.All(240), 3);
        using var image = VisionImage.Own(mat.Clone());
        var parameters = new Dictionary<string, object> { ["operator"] = operation };
        switch (operation)
        {
            case "linesGauss":
            case "linesFacet":
            case "linesColor":
            case "edgesSubPix":
            case "edgesColorSubPix":
                parameters["low"] = 2;
                parameters["high"] = 5;
                break;
            case "pointsHarris":
            case "pointsFoerstner":
                parameters["threshold"] = 1;
                break;
            case "detectEdgeSegments":
                parameters["low"] = 2;
                break;
        }
        var result = await Run(new JLVisionFeatureExtractNode(), parameters, new() { ["image"] = VisionValue.Image(image) });
        try
        {
            Assert.True(result.Outputs["found"].Require<bool>("found"));
            var count = result.Outputs["count"].Require<long>("count");
            Assert.True(count > 0);
            var contours = result.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
            Assert.NotEmpty(result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections"));
            _ = JsonSerializer.Serialize(contours); // Native attributes must also be JSON-safe.
            using var pointsDocument = JsonDocument.Parse(result.Outputs["points"].Require<string>("points"));
            var points = pointsDocument.RootElement.GetProperty("points").EnumerateArray()
                .Select(point => new VisionPoint2D(point.GetProperty("X").GetDouble(), point.GetProperty("Y").GetDouble())).ToArray();
            if (operation is "pointsHarris" or "pointsFoerstner")
            {
                Assert.Empty(contours);
                Assert.Equal(count, points.LongLength);
                Assert.Contains(points, point => point == result.Outputs["point"].Require<VisionPoint2D>("point"));
            }
            else
            {
                Assert.Equal(count, contours.LongCount());
                Assert.Empty(points);
            }
            if (operation == "linesGauss") Assert.Contains(contours, c => c.Attributes?.ContainsKey("width_left") == true);
        }
        finally { Release(result); }
    }

    [Theory]
    [InlineData("watersheds")]
    [InlineData("watershedsMarker")]
    [InlineData("watershedsThreshold")]
    [InlineData("mser")]
    public async Task Segmentation_ReturnsNonemptyRegions(string operation)
    {
        using var mat = new Mat(96, 96, MatType.CV_8UC1, Scalar.All(220));
        Cv2.Circle(mat, new(35, 40), 15, Scalar.All(10), -1); Cv2.Circle(mat, new(65, 60), 12, Scalar.All(30), -1);
        using var image = VisionImage.Own(mat.Clone());
        var result = await Run(new JLVisionSegmentationNode(), new { @operator = operation }, new() { ["image"] = VisionValue.Image(image), ["markers"] = VisionValue.Region(Region(30, 35, 4)) });
        try { Assert.True(result.Outputs["count"].Require<long>("count") > 0); Assert.Equal(96, result.Outputs["region"].Require<VisionRegion>("region").Width); }
        finally { Release(result); }
    }

    [Theory]
    [InlineData("distanceTransform")]
    [InlineData("closestPointTransform")]
    public async Task RegionDistance_UsesNativePixelDistances(string operation)
    {
        var result = await Run(new JLVisionRegionAnalysisNode(), new { @operator = operation, foreground = "false" }, new() { ["region"] = VisionValue.Region(Region()) });
        try
        {
            var image = result.Outputs["image"].Require<VisionImage>("image");
            using var values = new Mat(); image.Mat.ConvertTo(values, MatType.CV_32F);
            Assert.Equal(28, values.At<float>(0, 0)); // Native euclidean distance is quantized to integer pixels. Assert.Equal(0, values.At<float>(30, 30));
            if (operation == "closestPointTransform")
            {
                Assert.InRange(result.Outputs["closestRows"].Require<VisionImage>("closestRows").Mat.At<float>(0, 0), 19.9f, 20.1f);
                Assert.InRange(result.Outputs["closestColumns"].Require<VisionImage>("closestColumns").Mat.At<float>(0, 0), 19.9f, 20.1f);
            }
        }
        finally { Release(result); }
    }

    [Theory]
    [InlineData("spatialRelation")]
    [InlineData("selectRegionSpatial")]
    [InlineData("findNeighbors")]
    public async Task RegionRelations_KeepObjectIndices(string operation)
    {
        var result = await Run(new JLVisionRegionAnalysisNode(), new { @operator = operation, maxDistance = 50, direction = "right" }, new() { ["region"] = VisionValue.Region(Region()), ["region2"] = VisionValue.Region(Region(50, 20, 20)) });
        using var json = JsonDocument.Parse(result.Outputs["relations"].Require<string>("relations"));
        Assert.Equal(0, json.RootElement.GetProperty("indexA")[0].GetDouble());
        Assert.Equal(0, json.RootElement.GetProperty("indexB")[0].GetDouble());
    }

    [Fact]
    public async Task Skeleton_ReturnsEndpointSegments()
    {
        var region = new VisionRegion(96, 96, [new([new(40, 10, 80)])]);
        var result = await Run(new JLVisionRegionAnalysisNode(), new { @operator = "splitSkeletonLines" }, new() { ["region"] = VisionValue.Region(region) });
        Assert.NotEmpty(result.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours"));
    }

    [Fact]
    public async Task RectangleFit_RetainsFractionalCenter()
    {
        var result = await Run(new JLVisionFitRectangleNode(), new { }, new() { ["contours"] = VisionValue.Contours([Rectangle()]) });
        var rectangle = result.Outputs["rectangle"].Require<VisionRectangle2D>("rectangle");
        Assert.InRange(rectangle.X, 35.20, 35.30); Assert.InRange(rectangle.Y, 30.70, 30.80);
        Assert.InRange(rectangle.Width, 39.9, 40.1); Assert.InRange(rectangle.Height, 19.9, 20.1);
    }

    [Theory]
    [InlineData("lineCircle", 2)]
    [InlineData("circles", 2)]
    [InlineData("segments", 1)]
    public async Task Intersections_ProduceExpectedPoints(string operation, int expected)
    {
        var result = await Run(new JLVisionIntersectionsNode(), new { @operator = operation }, new()
        {
            ["line"] = VisionValue.Line(new(new(-10, 0), new(10, 0))), ["line2"] = VisionValue.Line(new(new(0, -10), new(0, 10))),
            ["circle"] = VisionValue.Circle(new(0, 0, 5)), ["circle2"] = VisionValue.Circle(new(5, 0, 5))
        });
        Assert.Equal(expected, result.Outputs["count"].Require<long>("count"));
        if (operation == "segments") Assert.Equal(new VisionPoint2D(0, 0), result.Outputs["point"].Require<VisionPoint2D>("point"));
    }

    [Fact]
    public async Task Dxf_RoundTripPreservesFractionalCoordinates_AndProtectsExistingFile()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".dxf");
        try
        {
            var exported = await Run(new JLVisionDxfExportNode(), new { path }, new() { ["contours"] = VisionValue.Contours([Rectangle()]) });
            Assert.Equal("written", exported.Outputs["status"].Require<string>("status"));
            Assert.False(exported.Outputs.ContainsKey("importSummary"));
            await Assert.ThrowsAsync<IOException>(() => Run(new JLVisionDxfExportNode(), new { path }, new() { ["contours"] = VisionValue.Contours([Rectangle()]) }));
            var result = await Run(new JLVisionDxfImportNode(), new { path });
            var contours = result.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
            Assert.NotEmpty(contours); Assert.Contains(contours.SelectMany(c => c.Points), p => Math.Abs(p.X - 15.25) < .001);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task Dxf_LegacyAliasDispatchesByOperator()
    {
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".dxf");
        try
        {
            await Run(new JLVisionDxfNode(),new{@operator="write",path},new(){["contours"]=VisionValue.Contours([Rectangle()])});
            var result=await Run(new JLVisionDxfNode(),new{@operator="read",path});
            Assert.NotEmpty(result.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours"));
        }
        finally{if(File.Exists(path))File.Delete(path);}
    }

    [Fact]
    public async Task Dxf_ReadAppliesScaleFlipAndOffsetsWithSeparateSummary()
    {
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".dxf");
        try
        {
            await Run(new JLVisionDxfExportNode(),new{path},new(){["contours"]=VisionValue.Contours([Rectangle()])});
            var result=await Run(new JLVisionDxfImportNode(),new{path,scale=2,flipY=true,offsetX=3,offsetY=-4,unit="mm"});
            try
            {
                var points=result.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours").SelectMany(c=>c.Points).ToArray();
                Assert.Contains(points,p=>Math.Abs(p.X-33.5)<.001&&Math.Abs(p.Y+45.5)<.001);
                using var summary=JsonDocument.Parse(result.Outputs["importSummary"].Require<string>("importSummary"));
                Assert.Equal(1,summary.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("imported",summary.RootElement.GetProperty("result").GetString());
                Assert.Equal("mm",summary.RootElement.GetProperty("unit").GetString());
                Assert.Equal(result.Outputs["status"].Require<string>("status"),summary.RootElement.GetProperty("nativeStatus").GetString());
                Assert.False(summary.RootElement.GetProperty("nativeUnitHeaderUsed").GetBoolean());
            }
            finally{Release(result);}
        }
        finally{if(File.Exists(path))File.Delete(path);}
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n\t")]
    public async Task Dxf_EmptyFileReturnsStableEmptySummary(string contents)
    {
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".dxf");
        try
        {
            await File.WriteAllTextAsync(path,contents);
            var result=await Run(new JLVisionDxfImportNode(),new{path});
            Assert.Equal(0L,result.Outputs["count"].Require<long>("count"));
            Assert.False(result.Outputs["found"].Require<bool>("found"));
            Assert.Equal("empty-file",result.Outputs["status"].Require<string>("status"));
            using var summary=JsonDocument.Parse(result.Outputs["importSummary"].Require<string>("importSummary"));
            Assert.Equal("empty",summary.RootElement.GetProperty("result").GetString());
        }
        finally{File.Delete(path);}
    }

    [Theory]
    [InlineData("not-a-dxf")]
    [InlineData("0\nSECTION\n2\nENTITIES\n")]
    public async Task Dxf_CorruptFileFailsBeforeNativeReader(string contents)
    {
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".dxf");
        try
        {
            await File.WriteAllTextAsync(path,contents);
            var error=await Assert.ThrowsAsync<InvalidDataException>(()=>Run(new JLVisionDxfImportNode(),new{path}));
            Assert.StartsWith("jlvision.dxf.corruptFile:",error.Message);
        }
        finally{File.Delete(path);}
    }

    [Theory]
    [InlineData("unspecified")]
    [InlineData("furlongs")]
    public async Task Dxf_UnknownExportUnitIsRejectedDeterministically(string unit)
    {
        var contour=Rectangle() with{Unit=unit};
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".dxf");
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>Run(new JLVisionDxfExportNode(),new{path},new(){["contours"]=VisionValue.Contours([contour])}));
        Assert.Contains("jlvision.dxf.unknownUnit",error.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Dxf_UnknownUnitOnLaterContourIsRejectedBeforeMixedUnitCheck()
    {
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".dxf");
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>Run(new JLVisionDxfExportNode(),new{path},new(){["contours"]=VisionValue.Contours([Rectangle() with{Unit="mm"},Rectangle() with{Unit="furlongs"}])}));
        Assert.Contains("jlvision.dxf.unknownUnit",error.Message); Assert.Contains("contour[1]",error.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Dxf_MixedExportUnitsAreRejectedBeforeWriting()
    {
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".dxf");
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>Run(new JLVisionDxfExportNode(),new{path},new(){["contours"]=VisionValue.Contours([Rectangle() with{Unit="mm"},Rectangle() with{Unit="cm"}])}));
        Assert.Contains("jlvision.dxf.mixedUnits",error.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task FoerstnerDetailsHaveMachineParseableCovarianceOrder()
    {
        using var mat=new Mat(96,96,MatType.CV_8UC1,Scalar.All(10)); Cv2.Rectangle(mat,new(20,20,50,40),Scalar.All(230),-1);
        using var image=VisionImage.Own(mat.Clone());
        var result=await Run(new JLVisionFeatureExtractNode(),new{@operator="pointsFoerstner",threshold=1},new(){["image"]=VisionValue.Image(image)});
        try
        {
            using var details=JsonDocument.Parse(result.Outputs["details"].Require<string>("details"));
            Assert.Equal(1,details.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(new[]{"rr","rc","cc"},details.RootElement.GetProperty("covarianceOrder").EnumerateArray().Select(v=>v.GetString()));
            Assert.Equal("parallel-arrays",details.RootElement.GetProperty("covarianceLayout").GetString());
            Assert.Equal(3,details.RootElement.GetProperty("covarianceJunctions").GetArrayLength());
            Assert.Equal(3,details.RootElement.GetProperty("covarianceAreas").GetArrayLength());
        }
        finally{Release(result);}
    }

    [Fact]
    public void FeatureExtract_CatalogAdvertisesExactSupportedOperatorSet()
    {
        var catalog = BuiltInNodeCatalog.Items.Single(item => item.Type == "jlvision.featureExtract");
        var advertised = catalog.Parameters.Single(parameter => parameter.Name == "operator").Options!
            .Select(option => option.Value).ToArray();
        Assert.Equal(new[]
        {
            "linesGauss", "linesFacet", "linesColor", "edgesSubPix", "edgesColorSubPix",
            "pointsHarris", "pointsFoerstner", "detectEdgeSegments"
        }, advertised);
    }

    [Theory]
    [InlineData("linesGauss")]
    [InlineData("linesFacet")]
    [InlineData("linesColor")]
    [InlineData("edgesSubPix")]
    [InlineData("edgesColorSubPix")]
    [InlineData("detectEdgeSegments")]
    public async Task NonCornerOperatorsIgnoreOnlyDefaultSelectedIndex(string operation)
    {
        using var mat=new Mat(96,96,operation.Contains("Color")?MatType.CV_8UC3:MatType.CV_8UC1,Scalar.All(10)); Cv2.Rectangle(mat,new(20,20,50,40),Scalar.All(230),-1);
        using var image=VisionImage.Own(mat.Clone());
        var parameters=new Dictionary<string,object>{["operator"]=operation,["selectedIndex"]=0,["low"]=2};
        if(operation!="detectEdgeSegments")parameters["high"]=5;
        var result=await Run(new JLVisionFeatureExtractNode(),parameters,new(){["image"]=VisionValue.Image(image)});
        try{using var json=JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));Assert.Equal("ignored-default",json.RootElement.GetProperty("selectedIndexPolicy").GetString());}
        finally{Release(result);}
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>Run(new JLVisionFeatureExtractNode(),new{@operator=operation,selectedIndex=1},new(){["image"]=VisionValue.Image(image)}));
        Assert.Contains("rejects irrelevant",error.Message); Assert.Contains("selectedIndex",error.Message);
    }

    [Theory]
    [InlineData("pointsHarris")]
    [InlineData("pointsFoerstner")]
    public async Task CornerOperatorsConsumeSelectedIndex(string operation)
    {
        using var mat=new Mat(96,96,MatType.CV_8UC1,Scalar.All(10)); Cv2.Rectangle(mat,new(20,20,50,40),Scalar.All(230),-1);
        using var image=VisionImage.Own(mat.Clone());
        var result=await Run(new JLVisionFeatureExtractNode(),new{@operator=operation,threshold=1,selectedIndex=1},new(){["image"]=VisionValue.Image(image)});
        try
        {
            using var points=JsonDocument.Parse(result.Outputs["points"].Require<string>("points"));
            var candidates=points.RootElement.GetProperty("points").EnumerateArray().ToArray();
            Assert.True(candidates.Length>1);
            Assert.Equal(candidates[1].GetProperty("X").GetDouble(),result.Outputs["point"].Require<VisionPoint2D>("point").X,6);
            using var diagnostics=JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));
            Assert.Equal("corner-selection",diagnostics.RootElement.GetProperty("selectedIndexPolicy").GetString());
        }
        finally{Release(result);}
    }

    [Theory]
    [InlineData("pointsHarris")]
    [InlineData("pointsFoerstner")]
    public async Task EmptyCornersFailExplicitlyForBothCornerOperators(string operation)
    {
        using var image=VisionImage.Own(new Mat(32,32,MatType.CV_8UC1,Scalar.All(10)));
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>Run(new JLVisionFeatureExtractNode(),new{@operator=operation,threshold=operation=="pointsFoerstner"?100000:1e9},new(){["image"]=VisionValue.Image(image)}));
        Assert.Contains("jlvision.featureExtract.emptyCorners",error.Message);
        Assert.Contains("candidateCount=0",error.Message);
    }

    [Fact]
    public async Task ContourOperator_PreservesSubpixelCoordinates()
    {
        var result = await Run(new JLVisionContourOpNode(), new { @operator = "closeContours" }, new() { ["contour"] = VisionValue.Contours([Rectangle()]) });
        try { Assert.Contains(result.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours")[0].Points, p => p.X == 15.25 && p.Y == 20.75); }
        finally { Release(result); }
    }

    [Fact]
    public async Task ComposeAndLut_UseIndependentChannelsAndLookupValues()
    {
        using var red = VisionImage.Own(new Mat(8, 8, MatType.CV_8UC1, Scalar.All(10)));
        using var green = VisionImage.Own(new Mat(8, 8, MatType.CV_8UC1, Scalar.All(30)));
        using var blue = VisionImage.Own(new Mat(8, 8, MatType.CV_8UC1, Scalar.All(70)));
        var result = await Run(new JLVisionImageOpNode(), new { @operator = "compose3" }, new() { ["image"] = VisionValue.Image(red), ["image2"] = VisionValue.Image(green), ["image3"] = VisionValue.Image(blue) });
        try { Assert.Equal(new Vec3b(70, 30, 10), result.Outputs["image"].Require<VisionImage>("image").Mat.At<Vec3b>(0, 0)); }
        finally { Release(result); }
        var lut = await Run(new JLVisionImageOpNode(), new { @operator = "lutTrans", lutJson = JsonSerializer.Serialize(Enumerable.Range(0, 256).Select(i => 255 - i)) }, new() { ["image"] = VisionValue.Image(red) });
        try { Assert.Equal(245, lut.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(0, 0)); }
        finally { Release(lut); }
    }

    [Theory]
    [InlineData("harmonic")]
    [InlineData("inpaintingCt")]
    [InlineData("inpaintingMcf")]
    [InlineData("inpaintingCed")]
    [InlineData("inpaintingAniso")]
    public async Task Inpainting_ExecutesOnDefinedMask(string operation)
    {
        using var image = VisionImage.Own(new Mat(96, 96, MatType.CV_8UC1, Scalar.All(100)));
        var result = await Run(new JLVisionRestorationNode(), new { @operator = operation, iterations = 2 }, new() { ["image"] = VisionValue.Image(image), ["region"] = VisionValue.Region(Region(40, 40, 4)) });
        try { var output = result.Outputs["image"].Require<VisionImage>("image"); Assert.Equal(96, output.Width); Assert.Equal(96, output.Height); }
        finally { Release(result); }
    }

    [Theory]
    [InlineData("psfMotion")]
    [InlineData("psfDefocus")]
    public async Task Psf_HasFiniteNormalizedEnergy(string operation)
    {
        var result = await Run(new JLVisionRestorationNode(), new { @operator = operation });
        try { var image = result.Outputs["image"].Require<VisionImage>("image"); Assert.InRange(Cv2.Sum(image.Mat).Val0, .99, 1.01); }
        finally { Release(result); }
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("map")]
    [InlineData("contour")]
    public async Task WorldPlane_UsesCameraAndPlaneCalibration(string operation)
    {
        using var image = VisionImage.Own(new Mat(96, 96, MatType.CV_8UC1, Scalar.All(100)));
        var camera = JsonSerializer.Serialize(new object[] { "area_scan_polynomial", .006, 0, 0, 0, 0, 0, .00001, .00001, 48, 48, 96, 96 });
        IVisionNodeExecutor executor = operation switch
        {
            "map" => new JLVisionWorldPlaneMapNode(),
            "contour" => new JLVisionWorldPlaneContourNode(),
            _ => new JLVisionWorldPlaneDirectNode()
        };
        var result = await Run(executor, new { cameraParameters = camera, worldPoseJson = "[0,0,0.1,0,0,0,0]", width = 32, height = 32 },
            new() { ["image"] = VisionValue.Image(image), ["contours"] = VisionValue.Contours([Rectangle()]) });
        try
        {
            Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
            if (operation == "contour")
            {
                var contour = result.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours")[0];
                Assert.Equal("mm", contour.Unit); Assert.Equal((15.25 - 48) / 6, contour.Points[0].X, 5);
                Assert.Equal((20.75 - 48) / 6, contour.Points[0].Y, 5);
                Assert.Equal("world:advanced:plane:mm", contour.CoordinateFrame);
            }
            else if (operation == "map")
            {
                var reference = result.Outputs["mapRef"].Require<VisionPlaneMap>("mapRef");
                Assert.Equal(32, reference.Width); Assert.Equal(32, reference.Height);
                Assert.Equal(32, result.Outputs["mapRows"].Require<VisionImage>("mapRows").Width);
                Assert.Equal(32, result.Outputs["mapColumns"].Require<VisionImage>("mapColumns").Height);
                Assert.Contains("\"Width\":32", reference.Contract);
            }
            else
            {
                Assert.Equal(32, result.Outputs["image"].Require<VisionImage>("image").Width);
                Assert.Equal(32, result.Outputs["validMask"].Require<VisionImage>("validMask").Width);
            }
        }
        finally { Release(result); }
    }

    [Theory]
    [InlineData("sfsPentland")]
    [InlineData("sfsOrigLr")]
    [InlineData("sfsModLr")]
    [InlineData("shadeHeightField")]
    [InlineData("reconstructGradient")]
    public async Task Surface_ReturnsFiniteHeightField(string operation)
    {
        using var image = VisionImage.Own(new Mat(32, 32, operation.StartsWith("sfs") ? MatType.CV_8UC1 : MatType.CV_32FC1, Scalar.All(operation.StartsWith("sfs") ? 128 : .5)));
        using var columns = VisionImage.Own(new Mat(32, 32, MatType.CV_32FC1, Scalar.All(0)));
        var result = await Run(new JLVisionSurfaceNode(), new { @operator = operation, method = "poisson" }, new() { ["image"] = VisionValue.Image(image), ["gradientColumns"] = VisionValue.Image(columns) });
        try
        {
            var output = result.Outputs["image"].Require<VisionImage>("image");
            Assert.Equal(32, output.Width); Assert.True(Cv2.CheckRange(output.Mat));
        }
        finally { Release(result); }
    }

    [Theory]
    [InlineData("wiener")]
    [InlineData("wienerNi")]
    public async Task Wiener_RestoresInputWithMatchingPsf(string operation)
    {
        using var image = VisionImage.Own(new Mat(96, 96, MatType.CV_8UC1, Scalar.All(100)));
        Cv2.Rectangle(image.Mat, new Rect(10, 10, 20, 30), Scalar.All(150), -1);
        using var smooth = VisionImage.Own(image.Mat.Clone());
        var psf = await Run(new JLVisionRestorationNode(), new { @operator = "psfDefocus", width = 96, height = 96 });
        try
        {
            var result = await Run(new JLVisionRestorationNode(), new { @operator = operation }, new()
            {
                ["image"] = VisionValue.Image(image), ["filteredImage"] = VisionValue.Image(smooth), ["region"] = VisionValue.Region(Region(50, 50, 10)), ["psf"] = psf.Outputs["image"]
            });
            try { Assert.Equal(96, result.Outputs["image"].Require<VisionImage>("image").Width); Assert.True(Cv2.CheckRange(result.Outputs["image"].Require<VisionImage>("image").Mat)); }
            finally { Release(result); }
        }
        finally { Release(psf); }
    }

    [Fact]
    public async Task WorldMap_ApplyMatchesDirectImageProjection()
    {
        using var image = VisionImage.Own(new Mat(96, 96, MatType.CV_8UC1, Scalar.All(100)));
        Cv2.Rectangle(image.Mat, new Rect(52, 52, 20, 20), Scalar.All(200), -1);
        var camera = JsonSerializer.Serialize(new object[] { "area_scan_polynomial", .006, 0, 0, 0, 0, 0, .00001, .00001, 48, 48, 96, 96 });
        var settings = new Dictionary<string, object> { ["cameraParameters"] = camera, ["worldPoseJson"] = "[0,0,0.1,0,0,0,0]", ["width"] = 32, ["height"] = 32 };
        var map = await Run(new JLVisionWorldPlaneMapNode(), settings, new() { ["image"] = VisionValue.Image(image) });
        try
        {
            var applied = await Run(new JLVisionWorldPlaneApplyNode(), new { }, new() { ["image"] = VisionValue.Image(image), ["mapRef"] = map.Outputs["mapRef"] });
            var direct = await Run(new JLVisionWorldPlaneDirectNode(), settings, new() { ["image"] = VisionValue.Image(image) });
            try { Assert.InRange(Cv2.Norm(applied.Outputs["image"].Require<VisionImage>("image").Mat, direct.Outputs["image"].Require<VisionImage>("image").Mat, NormTypes.INF), 0, 1); }
            finally { Release(applied); Release(direct); }
        }
        finally { Release(map); }
    }

    [Fact]
    public async Task WorldMap_ApplyAcceptsTheSameCalibrationUsedToGenerateTheMap()
    {
        using var image = VisionImage.Own(new Mat(96, 96, MatType.CV_8UC1, Scalar.All(100)));
        var camera = JsonSerializer.Serialize(new object[] { "area_scan_polynomial", .006, 0, 0, 0, 0, 0, .00001, .00001, 48, 48, 96, 96 });
        var settings = new Dictionary<string, object>
        {
            ["cameraParameters"] = camera, ["worldPoseJson"] = "[0,0,0.1,0,0,0,0]", ["width"] = 32, ["height"] = 32
        };
        var map = await Run(new JLVisionWorldPlaneMapNode(), settings, new() { ["image"] = VisionValue.Image(image) });
        try
        {
            var applied = await Run(new JLVisionWorldPlaneApplyNode(), new { }, new()
            {
                ["image"] = VisionValue.Image(image),
                ["mapRef"] = map.Outputs["mapRef"],
                ["calibration"] = VisionValue.String(camera)
            });
            try
            {
                Assert.True(applied.Outputs["validPixelCount"].Require<long>("validPixelCount") > 0);
                Assert.True(applied.Outputs["invalidPixelCount"].Require<long>("invalidPixelCount") >= 0);
            }
            finally { Release(applied); }
        }
        finally { Release(map); }
    }

    [Fact]
    public async Task WorldMap_ApplyRejectsATamperedMapReference()
    {
        using var image = VisionImage.Own(new Mat(96, 96, MatType.CV_8UC1, Scalar.All(100)));
        var camera = JsonSerializer.Serialize(new object[] { "area_scan_polynomial", .006, 0, 0, 0, 0, 0, .00001, .00001, 48, 48, 96, 96 });
        var map = await Run(new JLVisionWorldPlaneMapNode(), new { cameraParameters = camera, worldPoseJson = "[0,0,0.1,0,0,0,0]", width = 32, height = 32 },
            new() { ["image"] = VisionValue.Image(image) });
        try
        {
            var reference = map.Outputs["mapRef"].Require<VisionPlaneMap>("mapRef");
            var tampered = new VisionPlaneMap(reference.Rows, reference.Columns, reference.Contract.Replace("\"Width\":32", "\"Width\":16"));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new JLVisionWorldPlaneApplyNode(), new { },
                new() { ["image"] = VisionValue.Image(image), ["mapRef"] = VisionValue.PlaneMap(tampered) }));
            Assert.Contains("mapRef", error.Message);
        }
        finally { Release(map); }
    }

    [Fact]
    public async Task LegacyWorldPlaneAlias_StillAppliesThreePortMapByOperator()
    {
        using var image = VisionImage.Own(new Mat(96, 96, MatType.CV_8UC1, Scalar.All(100)));
        var camera = JsonSerializer.Serialize(new object[] { "area_scan_polynomial", .006, 0, 0, 0, 0, 0, .00001, .00001, 48, 48, 96, 96 });
        var settings = new Dictionary<string, object> { ["operator"] = "map", ["cameraParameters"] = camera, ["worldPoseJson"] = "[0,0,0.1,0,0,0,0]", ["width"] = 32, ["height"] = 32 };
        var map = await Run(new JLVisionWorldPlaneNode(), settings, new() { ["image"] = VisionValue.Image(image) });
        try
        {
            var applied = await Run(new JLVisionWorldPlaneNode(), new { @operator = "applyMap" }, new()
            {
                ["image"] = VisionValue.Image(image),
                ["mapRows"] = map.Outputs["mapRows"],
                ["mapColumns"] = map.Outputs["mapColumns"],
                ["mapInfo"] = map.Outputs["mapInfo"]
            });
            try { Assert.Equal(32, applied.Outputs["image"].Require<VisionImage>("image").Width); }
            finally { Release(applied); }
        }
        finally { Release(map); }
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    public async Task MotionPsf_SupportsAllVelocityProfiles(int type)
    {
        var result = await Run(new JLVisionRestorationNode(), new { @operator = "psfMotion", psfType = type });
        try { Assert.InRange(Cv2.Sum(result.Outputs["image"].Require<VisionImage>("image").Mat).Val0, .999, 1.001); }
        finally { Release(result); }
    }

    [Fact]
    public async Task ContourProperties_DoNotRoundSubpixelCentroid()
    {
        var result = await Run(new ContourPropertiesNode(), new { }, new() { ["contours"] = VisionValue.Contours([Rectangle()]) });
        var properties = result.Outputs["properties"].Require<IReadOnlyList<VisionContourProperties>>("properties");
        Assert.Equal(35.25, properties[0].Centroid.X, 8); Assert.Equal(30.75, properties[0].Centroid.Y, 8);
    }

    [Fact]
    public async Task InvalidLookupTableAndMissingThirdChannel_AreRejected()
    {
        using var image = VisionImage.Own(new Mat(8, 8, MatType.CV_8UC1, Scalar.All(10)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new JLVisionImageOpNode(), new { @operator = "lutTrans", lutJson = "[1,2,3]" }, new() { ["image"] = VisionValue.Image(image) }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new JLVisionImageOpNode(), new { @operator = "compose3" }, new() { ["image"] = VisionValue.Image(image), ["image2"] = VisionValue.Image(image) }));
    }

    [Theory]
    [InlineData("geometry.intersections", "lineCircle", "line")]
    [InlineData("geometry.intersections", "circles", "circle")]
    [InlineData("geometry.intersections", "line", "line")]
    [InlineData("jlvision.dxfExport", "", "contours")]
    [InlineData("jlvision.worldPlaneContour", "", "contours")]
    [InlineData("jlvision.worldPlaneMap", "", "image")]
    [InlineData("jlvision.restoration", "wiener", "image")]
    public void Compiler_RejectsMissingOperationSpecificInputs(string type, string operation, string required)
    {
        var registry = new VisionNodeRegistry();
        IVisionNodeExecutor executor = type switch
        {
            "geometry.intersections" => new JLVisionIntersectionsNode(),
            "jlvision.dxfExport" => new JLVisionDxfExportNode(),
            "jlvision.worldPlaneContour" => new JLVisionWorldPlaneContourNode(),
            "jlvision.worldPlaneMap" => new JLVisionWorldPlaneMapNode(),
            _ => new JLVisionRestorationNode()
        };
        registry.Register(BuiltInNodeCatalog.Items.Single(i => i.Type == type), executor, "test");
        var definition = Node(executor, new { @operator = operation });
        var error = Assert.Throws<InvalidOperationException>(() => new VisionWorkflowCompiler(registry).Compile(new("required", "required", [definition], [])));
        Assert.Contains($"advanced.{required}", error.Message);
    }

    [Fact]
    public async Task Intersections_ZeroIntersectionsAreAValidEmptyResult()
    {
        var result = await Run(new JLVisionIntersectionsNode(), new { @operator = "circles" }, new()
        {
            ["circle"] = VisionValue.Circle(new VisionCircle(0, 0, 1)),
            ["circle2"] = VisionValue.Circle(new VisionCircle(10, 0, 1))
        });
        try
        {
            Assert.False(result.Outputs["found"].Require<bool>("found"));
            Assert.Equal(0L, result.Outputs["count"].Require<long>("count"));
            Assert.False(result.Outputs.ContainsKey("point"));
            Assert.Equal("separated", result.Outputs["intersectionType"].Require<string>("intersectionType"));
        }
        finally { Release(result); }
    }

    [Fact]
    public async Task Intersections_LineModeAbsorbsLegacyLineIntersectionSemantics()
    {
        var result = await Run(new JLVisionIntersectionsNode(), new { @operator = "line" }, new()
        {
            ["line"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))),
            ["line2"] = VisionValue.Line(new VisionLine2D(new(5, -5), new(5, 5)))
        });
        try
        {
            Assert.Equal(new VisionPoint2D(5, 0), result.Outputs["point"].Require<VisionPoint2D>("point"));
            Assert.Equal(5d, result.Outputs["x"].Require<double>("x"));
            Assert.Equal(0.5d, result.Outputs["tA"].Require<double>("tA"));
            Assert.Equal(0.5d, result.Outputs["tB"].Require<double>("tB"));
            Assert.Equal("withinSegments", result.Outputs["intersectionType"].Require<string>("intersectionType"));
            Assert.True(result.Outputs["withinSegments"].Require<bool>("withinSegments"));
            Assert.Equal("line", result.Summary["operator"]?.ToString());
        }
        finally { Release(result); }

        var parallel = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new JLVisionIntersectionsNode(), new { @operator = "line" }, new()
            {
                ["line"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))),
                ["line2"] = VisionValue.Line(new VisionLine2D(new(0, 1), new(10, 1)))
            }));
        Assert.Contains("geometry.intersection.parallel", parallel.Message);

        var outside = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new JLVisionIntersectionsNode(), new { @operator = "line", requireWithinSegments = true }, new()
            {
                ["line"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))),
                ["line2"] = VisionValue.Line(new VisionLine2D(new(20, -5), new(20, 5)))
            }));
        Assert.Contains("geometry.intersection.outsideSegments", outside.Message);
    }

    [Fact]
    public void PsfGenerator_CanCompileWithoutImageInput()
    {
        var executor = new JLVisionRestorationNode(); var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Items.Single(i => i.Type == executor.Type), executor, "test");
        Assert.NotNull(new VisionWorkflowCompiler(registry).Compile(new("psf", "psf", [Node(executor, new { @operator = "psfMotion" })], [])));
    }

    [Fact]
    public async Task Restoration_Category_Denoise_Roi_HallucinationGuard_Confidence_AndTraceability()
    {
        using var noisy = new Mat(48, 48, MatType.CV_8UC1, Scalar.All(120));
        Cv2.Randn(noisy, Scalar.All(120), Scalar.All(25));
        using var srcImg = VisionImage.Own(noisy.Clone());
        var roi = new VisionRoi(VisionRoiType.Rectangle, 0, 0, 24, 24);

        var res = await Run(new JLVisionRestorationNode(),
            new { @operator = "denoiseBilateral", restorationCategory = "denoise", denoiseStrength = 15.0, strengthBlend = 0.8 },
            new() { ["image"] = VisionValue.Image(srcImg), ["roi"] = VisionValue.Roi(roi) });
        using var outImg = res.Outputs["image"].Require<VisionImage>("image");

        Assert.Equal("denoise", res.Outputs["restorationCategory"].Require<string>("restorationCategory"));
        Assert.Contains("denoiseBilateral", res.Outputs["supportedAlgorithmsJson"].Require<string>("supportedAlgorithmsJson"));
        Assert.True(res.Outputs["restorationStrength"].Require<double>("restorationStrength") > 0);
        Assert.InRange(res.Outputs["confidence"].Require<double>("confidence"), 0.0, 1.0);
        Assert.True(res.Outputs["isRestoredDerivative"].Require<bool>("isRestoredDerivative"));
        Assert.Contains("NOT replace", res.Outputs["traceabilityWarning"].Require<string>("traceabilityWarning"));
        Assert.Equal("true", outImg.Metadata["notForRawTraceability"]);
        Assert.True(res.Outputs.ContainsKey("validMask"));
        // Outside ROI (40,40) remains identical to input
        Assert.Equal(noisy.At<byte>(40, 40), outImg.Mat.At<byte>(40, 40));

        // Category mismatch fails
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new JLVisionRestorationNode(), new { @operator = "denoiseNlm", restorationCategory = "deblur" },
                new() { ["image"] = VisionValue.Image(srcImg) }));

        // Hallucination guard fails when textureGain exceeds maxTextureGain=1.0 on inpainting
        using var flat = new Mat(48, 48, MatType.CV_8UC1, Scalar.All(128));
        Cv2.Rectangle(flat, new Rect(16, 16, 16, 16), Scalar.All(250), -1);
        using var flatImg = VisionImage.Own(flat);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new JLVisionRestorationNode(),
                new { @operator = "harmonic", maxTextureGain = 1.0, hallucinationPolicy = "fail" },
                new() { ["image"] = VisionValue.Image(flatImg), ["region"] = VisionValue.Region(Region(20, 20, 4)) }));
    }

    [Fact]
    public async Task Surface_CalibrationCurve_FlatField_Clamp_InvalidPixels_Noise_Version_AndExport()
    {
        using var gray = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(120));
        Cv2.Circle(gray, new Point(16, 16), 8, Scalar.All(200), -1);
        gray.Set(0, 0, (byte)255); // saturated pixel -> invalidCount >= 1
        using var ff = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(128));
        using var srcImg = VisionImage.Own(gray);
        using var ffImg = VisionImage.Own(ff);
        var exportFile = Path.Combine(Path.GetTempPath(), $"surface_test_{Guid.NewGuid():N}.csv");
        try
        {
            var res = await Run(new JLVisionSurfaceNode(),
                new
                {
                    @operator = "sfsPentland",
                    heightUnit = "um",
                    calibrationCurveJson = "[[-10,-10],[0,0],[10,50]]",
                    calibrationVersion = "surf-cal-2.1",
                    enableHeightClamp = true,
                    minHeight = -5.0,
                    maxHeight = 5.0,
                    exportPath = exportFile,
                    exportFormat = "csv"
                },
                new() { ["image"] = VisionValue.Image(srcImg), ["flatField"] = VisionValue.Image(ffImg) });
            using var outImg = res.Outputs["image"].Require<VisionImage>("image");

            Assert.Equal("um", res.Outputs["unit"].Require<string>("unit"));
            Assert.Equal("surf-cal-2.1", res.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
            Assert.Equal("surf-cal-2.1", outImg.Metadata["surfaceCalibrationVersion"]);
            Assert.True(res.Outputs["invalidPixelCount"].Require<long>("invalidPixelCount") >= 1);
            Assert.True(res.Outputs["invalidPixelRatio"].Require<double>("invalidPixelRatio") > 0);
            Assert.True(res.Outputs["surfaceNoise"].Require<double>("surfaceNoise") >= 0);
            Assert.InRange(res.Outputs["heightMin"].Require<double>("heightMin"), -5.001, 5.001);
            Assert.InRange(res.Outputs["heightMax"].Require<double>("heightMax"), -5.001, 5.001);
            Assert.Contains("flatField applied", res.Outputs["intensityToHeightRelation"].Require<string>("intensityToHeightRelation"));
            Assert.Equal(exportFile, res.Outputs["exportedPath"].Require<string>("exportedPath"));
            Assert.True(File.Exists(exportFile));
            Assert.True(res.Outputs.ContainsKey("validMask"));
        }
        finally
        {
            if (File.Exists(exportFile)) File.Delete(exportFile);
        }
    }
}

