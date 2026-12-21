using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Imaging;

namespace VisionStudio.Engine.Tests;

public sealed class ImageRegisterImprovementTests
{
    private static VisionImage PatternImage(int width = 64, int height = 48, int channels = 1, string frame = "CameraFrame", Dictionary<string, string>? metadata = null)
    {
        var mat = new Mat(height, width, channels == 1 ? MatType.CV_8UC1 : MatType.CV_8UC3);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (channels == 1)
                    mat.Set(y, x, (byte)((x * 7 + y * 11 + x * y) % 251));
                else
                    mat.Set(y, x, new Vec3b((byte)((x * 5 + y * 3) % 256), (byte)((x * 7 + y * 13) % 256), (byte)((x * 11 + y * 17) % 256)));
            }
        }
        var image = VisionImage.Own(mat);
        image.SetCoordinateFrame(frame);
        if (metadata is not null) image.SetMetadata(metadata);
        return image;
    }

    private static NodeDefinition Def(string json)
        => new("register-node", "image.register", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, string parameters)
        => await new ImageRegisterNode().ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None);

    private static double[] ParseMatrix(NodeExecutorResult result, string key = "transformMatrixJson")
        => JsonSerializer.Deserialize<double[]>(result.Outputs[key].Require<string>(key))!;

    [Fact]
    public async Task GenerateMatrix_FromExplicitAffine_DoesNotGenerateImageAndReportsFramesAndOverlap()
    {
        var source = PatternImage(metadata: new Dictionary<string, string> { ["camera"] = "cam-1", ["version"] = "2" });
        var result = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"generateMatrix","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]","model":"affine",
             "sourceFrame":"CameraFrame","targetFrame":"WorldFrame"}
            """);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("affine", result.Outputs["modelType"].Require<string>("modelType"));
        Assert.Equal("affine", result.Outputs["transformType"].Require<string>("transformType"));
        Assert.Equal("forward", result.Outputs["mappingDirection"].Require<string>("mappingDirection"));
        Assert.Equal("CameraFrame", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("WorldFrame", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.Equal("CameraFrame", result.Outputs["sourceCoordinateFrame"].Require<string>("sourceCoordinateFrame"));
        Assert.Equal("WorldFrame", result.Outputs["targetCoordinateFrame"].Require<string>("targetCoordinateFrame"));
        Assert.False(result.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
        Assert.False(result.Outputs["warpPerformed"].Require<bool>("warpPerformed"));
        Assert.False(result.Outputs.ContainsKey("image"));
        Assert.False(result.Outputs.ContainsKey("validMask"));
        var matrix = ParseMatrix(result);
        Assert.Equal([1, 0, 10, 0, 1, 5, 0, 0, 1], matrix);
        var transform = result.Outputs["transform"].Require<VisionTransform2D>("transform");
        Assert.Equal("CameraFrame", transform.SourceFrame);
        Assert.Equal("WorldFrame", transform.TargetFrame);
        Assert.InRange(result.Outputs["overlapRatio"].Require<double>("overlapRatio"), 0.70, 0.80);
        Assert.Contains("camera", result.Outputs["metadataJson"].Require<string>("metadataJson"));
        Assert.Equal(2L, result.Outputs["preservedMetadataKeys"].Require<long>("preservedMetadataKeys"));
    }

    [Fact]
    public async Task TransformImage_IdentityPreservesPixelsMetadataFramesAndReportsZeroError()
    {
        var metadata = new Dictionary<string, string> { ["camera"] = "cam-1", ["calibrationVersion"] = "v3" };
        var source = PatternImage(64, 48, 3, "CameraFrame", metadata);
        var reference = PatternImage(64, 48, 3, "CameraFrame");
        var result = await Run(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(source),
            ["reference"] = VisionValue.Image(reference)
        },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]","model":"affine"}
            """);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
        Assert.True(result.Outputs["warpPerformed"].Require<bool>("warpPerformed"));
        var output = result.Outputs["image"].Require<VisionImage>("image");
        var mask = result.Outputs["validMask"].Require<VisionImage>("validMask");
        Assert.Equal(64, output.Width);
        Assert.Equal(48, output.Height);
        Assert.Equal("CameraFrame", output.CoordinateFrame);
        Assert.Equal("cam-1", output.Metadata["camera"]);
        Assert.Equal("v3", output.Metadata["calibrationVersion"]);
        Assert.Equal("CameraFrame", mask.CoordinateFrame);
        Assert.Equal(1.0, result.Outputs["overlapRatio"].Require<double>("overlapRatio"), 6);
        Assert.Equal(3072L, result.Outputs["validPixelCount"].Require<long>("validPixelCount"));
        Assert.Equal(0.0, result.Outputs["registrationError"].Require<double>("registrationError"), 6);
        Assert.True(result.Outputs["registrationErrorAvailable"].Require<bool>("registrationErrorAvailable"));
        Assert.Equal("intensity-rms", result.Outputs["registrationErrorUnit"].Require<string>("registrationErrorUnit"));
        Assert.Equal(1.0, result.Outputs["score"].Require<double>("score"), 5);
        Assert.Equal(source.Mat.At<Vec3b>(10, 20), output.Mat.At<Vec3b>(10, 20));
        Assert.Equal(255, mask.Mat.At<byte>(0, 0));
        Assert.Equal(255, mask.Mat.At<byte>(47, 63));
        Assert.Equal(2L, result.Outputs["preservedMetadataKeys"].Require<long>("preservedMetadataKeys"));
        Assert.Contains("calibrationVersion", result.Outputs["metadataJson"].Require<string>("metadataJson"));

        var matrixOnly = await Run(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(source),
            ["reference"] = VisionValue.Image(reference)
        },
            """
            {"operation":"generateMatrix","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]"}
            """);
        Assert.True(matrixOnly.Outputs["found"].Require<bool>("found"));
        Assert.False(matrixOnly.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
        Assert.False(matrixOnly.Outputs["warpPerformed"].Require<bool>("warpPerformed"));
        Assert.False(matrixOnly.Outputs.ContainsKey("image"));
        Assert.True(matrixOnly.Outputs["registrationErrorAvailable"].Require<bool>("registrationErrorAvailable"));
        Assert.Equal(0.0, matrixOnly.Outputs["registrationError"].Require<double>("registrationError"), 6);
        Assert.Equal("intensity-rms", matrixOnly.Outputs["registrationErrorUnit"].Require<string>("registrationErrorUnit"));
    }

    [Fact]
    public async Task TransformImage_TranslationReportsOverlapMaskBorderAndTiledMatchesFullPass()
    {
        var source = PatternImage(64, 48);
        var parameters = """
            {"operation":"transformImage","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]","model":"affine",
             "interpolation":"nearest","borderMode":"constant","borderValue":200}
            """;
        var full = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) }, parameters);
        var tiled = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]","model":"affine",
             "interpolation":"nearest","borderMode":"constant","borderValue":200,"tileSize":16}
            """);

        Assert.True(full.Outputs["found"].Require<bool>("found"));
        Assert.Equal(200, full.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(0, 0));
        Assert.Equal(source.Mat.At<byte>(0, 0), full.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(5, 10));
        var mask = full.Outputs["validMask"].Require<VisionImage>("validMask");
        Assert.Equal(0, mask.Mat.At<byte>(0, 0));
        Assert.Equal(255, mask.Mat.At<byte>(5, 10));
        Assert.Equal(255, mask.Mat.At<byte>(47, 63));
        var expectedValid = 54L * 43;
        Assert.Equal(expectedValid, full.Outputs["validPixelCount"].Require<long>("validPixelCount"));
        Assert.Equal(expectedValid / (64.0 * 48), full.Outputs["overlapRatio"].Require<double>("overlapRatio"), 6);
        Assert.Equal(expectedValid / (64.0 * 48), full.Outputs["validRatio"].Require<double>("validRatio"), 6);
        Assert.Equal(expectedValid / (64.0 * 48), full.Outputs["validPixelRatio"].Require<double>("validPixelRatio"), 6);
        Assert.False(full.Outputs["tiled"].Require<bool>("tiled"));
        Assert.False(full.Outputs["registrationErrorAvailable"].Require<bool>("registrationErrorAvailable"));
        Assert.Equal(0.0, full.Outputs["registrationError"].Require<double>("registrationError"));

        Assert.True(tiled.Outputs["tiled"].Require<bool>("tiled"));
        Assert.Equal(12L, tiled.Outputs["tileCount"].Require<long>("tileCount"));
        Assert.Equal(4L, tiled.Outputs["tileColumns"].Require<long>("tileColumns"));
        Assert.Equal(3L, tiled.Outputs["tileRows"].Require<long>("tileRows"));
        Assert.Equal(16L, tiled.Outputs["tileSize"].Require<long>("tileSize"));
        var fullImage = full.Outputs["image"].Require<VisionImage>("image");
        var tiledImage = tiled.Outputs["image"].Require<VisionImage>("image");
        var fullMask = full.Outputs["validMask"].Require<VisionImage>("validMask");
        var tiledMask = tiled.Outputs["validMask"].Require<VisionImage>("validMask");
        for (var y = 0; y < 48; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                Assert.Equal(fullImage.Mat.At<byte>(y, x), tiledImage.Mat.At<byte>(y, x));
                Assert.Equal(fullMask.Mat.At<byte>(y, x), tiledMask.Mat.At<byte>(y, x));
            }
        }
        Assert.Equal(full.Outputs["overlapRatio"].Require<double>("overlapRatio"), tiled.Outputs["overlapRatio"].Require<double>("overlapRatio"), 12);
    }

    [Fact]
    public async Task TransformImage_SupportsInterpolationAndBorderModes()
    {
        var source = PatternImage(32, 24);
        foreach (var interpolation in new[] { "nearest", "bilinear", "bicubic" })
        {
            var result = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
                $$"""
                {"operation":"transformImage","transformMatrixJson":"[1,0,0.5,0,1,0.5,0,0,1]","interpolation":"{{interpolation}}"}
                """);
            Assert.True(result.Outputs["found"].Require<bool>("found"), interpolation);
            Assert.Equal(32, result.Outputs["image"].Require<VisionImage>("image").Width);
            Assert.True(result.Outputs["validPixelCount"].Require<long>("validPixelCount") > 0);
        }
        foreach (var mode in new[] { "replicate", "reflect", "reflect101", "wrap" })
        {
            var result = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
                $$"""
                {"operation":"transformImage","transformMatrixJson":"[1,0,6,0,1,4,0,0,1]","interpolation":"nearest","borderMode":"{{mode}}"}
                """);
            Assert.True(result.Outputs["found"].Require<bool>("found"), mode);
            Assert.True(result.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
            Assert.False(result.Outputs["registrationErrorAvailable"].Require<bool>("registrationErrorAvailable"));
        }
        var replicated = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,6,0,1,4,0,0,1]","interpolation":"nearest","borderMode":"replicate"}
            """);
        Assert.Equal(source.Mat.At<byte>(0, 0), replicated.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(0, 0));
        var wrapped = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,6,0,1,4,0,0,1]","interpolation":"nearest","borderMode":"wrap"}
            """);
        Assert.Equal(source.Mat.At<byte>(20, 26), wrapped.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(0, 0));
    }

    [Fact]
    public async Task TransformImage_SupportsPerspectiveAndInverseDirection()
    {
        var source = PatternImage(64, 48);
        var perspective = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","model":"perspective",
             "transformMatrixJson":"[1.05,0.02,2,-0.01,1.0,1,0.0005,0.0002,1]"}
            """);
        Assert.True(perspective.Outputs["found"].Require<bool>("found"));
        Assert.Equal("perspective", perspective.Outputs["modelType"].Require<string>("modelType"));
        Assert.True(perspective.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
        Assert.True(perspective.Outputs["validPixelCount"].Require<long>("validPixelCount") > 0);
        Assert.InRange(perspective.Outputs["overlapRatio"].Require<double>("overlapRatio"), 0.01, 1.0);

        var inverse = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","direction":"inverse","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]",
             "interpolation":"nearest","borderMode":"constant","borderValue":0}
            """);
        Assert.True(inverse.Outputs["found"].Require<bool>("found"));
        Assert.Equal("inverse", inverse.Outputs["mappingDirection"].Require<string>("mappingDirection"));
        var inverseImage = inverse.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(source.Mat.At<byte>(5, 10), inverseImage.Mat.At<byte>(0, 0));
        Assert.Equal(0, inverseImage.Mat.At<byte>(47, 63));
        Assert.Equal(54L * 43, inverse.Outputs["validPixelCount"].Require<long>("validPixelCount"));
    }

    [Fact]
    public async Task TransformCoordinates_DoesNotGenerateImageAndSupportsPointsCoordinatesAndInverse()
    {
        var source = PatternImage(64, 48, 1, "CameraFrame", new Dictionary<string, string> { ["calibrationVersion"] = "v7" });
        var points = new[] { new VisionPoint2D(1, 2), new VisionPoint2D(10, 20) };
        var result = await Run(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(source),
            ["points"] = VisionValue.PointList(points)
        },
            """
            {"operation":"transformCoordinates","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]",
             "sourceFrame":"CameraFrame","targetFrame":"WorldFrame"}
            """);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.False(result.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
        Assert.False(result.Outputs["warpPerformed"].Require<bool>("warpPerformed"));
        Assert.False(result.Outputs.ContainsKey("image"));
        Assert.False(result.Outputs.ContainsKey("validMask"));
        Assert.Equal("coordinates", result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("CameraFrame", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("WorldFrame", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        var transformed = result.Outputs["transformedPoints"].Require<IReadOnlyList<VisionPoint2D>>("transformedPoints");
        Assert.Equal(2, transformed.Count);
        Assert.Equal(11, transformed[0].X, 9);
        Assert.Equal(7, transformed[0].Y, 9);
        Assert.Equal(20, transformed[1].X, 9);
        Assert.Equal(25, transformed[1].Y, 9);
        Assert.Equal(2L, result.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.Contains("v7", result.Outputs["metadataJson"].Require<string>("metadataJson"));
        Assert.Equal(1L, result.Outputs["preservedMetadataKeys"].Require<long>("preservedMetadataKeys"));

        var autoCoordinates = await Run(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(source),
            ["points"] = VisionValue.PointList(points)
        },
            """
            {"transformMatrixJson":"[1,0,10,0,1,5,0,0,1]","sourceFrame":"CameraFrame","targetFrame":"WorldFrame"}
            """);
        Assert.False(autoCoordinates.Outputs.ContainsKey("image"));
        Assert.False(autoCoordinates.Outputs["imageGenerated"].Require<bool>("imageGenerated"));

        var single = await Run(new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(3, 4))
        },
            """
            {"operation":"transformCoordinates","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]"}
            """);
        Assert.Equal(13, single.Outputs["transformedPoint"].Require<VisionPoint2D>("transformedPoint").X, 9);
        Assert.Equal(9, single.Outputs["transformedPoint"].Require<VisionPoint2D>("transformedPoint").Y, 9);

        var timestamp = DateTimeOffset.Parse("2026-12-18T10:00:00+08:00");
        var coordinatePoint = new VisionCoordinatePoint2D(1, 2, "CameraFrame", "px", 0, timestamp, true);
        var coordinate = await Run(new Dictionary<string, VisionValue>
        {
            ["coordinatePoint"] = VisionValue.CoordinatePoint(coordinatePoint)
        },
            """
            {"operation":"transformCoordinates","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]",
             "sourceFrame":"CameraFrame","targetFrame":"WorldFrame"}
            """);
        var transformedCoordinate = coordinate.Outputs["transformedCoordinatePoint"].Require<VisionCoordinatePoint2D>("transformedCoordinatePoint");
        Assert.Equal(11, transformedCoordinate.X, 9);
        Assert.Equal(7, transformedCoordinate.Y, 9);
        Assert.Equal("WorldFrame", transformedCoordinate.Frame);
        Assert.Equal("px", transformedCoordinate.Unit);
        Assert.Equal(timestamp, transformedCoordinate.Timestamp);
        Assert.False(coordinate.Outputs.ContainsKey("image"));

        var inverse = await Run(new Dictionary<string, VisionValue>
        {
            ["points"] = VisionValue.PointList([new VisionPoint2D(11, 7)])
        },
            """
            {"operation":"transformCoordinates","direction":"inverse","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]",
             "sourceFrame":"CameraFrame","targetFrame":"WorldFrame"}
            """);
        var inversePoints = inverse.Outputs["transformedPoints"].Require<IReadOnlyList<VisionPoint2D>>("transformedPoints");
        Assert.Equal(1, inversePoints[0].X, 9);
        Assert.Equal(2, inversePoints[0].Y, 9);
        Assert.Equal("WorldFrame", inverse.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("CameraFrame", inverse.Outputs["targetFrame"].Require<string>("targetFrame"));
    }

    [Fact]
    public async Task GenerateMatrix_FromPointCorrespondences_SupportsRigidSimilarityAffineAndPerspective()
    {
        var source = new[] { new VisionPoint2D(0, 0), new VisionPoint2D(40, 5), new VisionPoint2D(10, 35), new VisionPoint2D(45, 40), new VisionPoint2D(20, 20) };
        foreach (var model in new[] { "rigid", "similarity", "affine", "perspective" })
        {
            double[] h = model switch
            {
                "rigid" => [Math.Cos(0.3), -Math.Sin(0.3), 5, Math.Sin(0.3), Math.Cos(0.3), -3, 0, 0, 1],
                "similarity" => [1.5 * Math.Cos(0.2), -1.5 * Math.Sin(0.2), 7, 1.5 * Math.Sin(0.2), 1.5 * Math.Cos(0.2), -2, 0, 0, 1],
                "affine" => [1.2, 0.3, 5, -0.2, 0.9, -2, 0, 0, 1],
                _ => [1.1, 0.05, 3, -0.02, 0.95, 2, 0.001, 0.0005, 1]
            };
            var target = source.Select(point =>
            {
                var w = h[6] * point.X + h[7] * point.Y + h[8];
                return new VisionPoint2D((h[0] * point.X + h[1] * point.Y + h[2]) / w, (h[3] * point.X + h[4] * point.Y + h[5]) / w);
            }).ToArray();
            var result = await Run(new Dictionary<string, VisionValue>
            {
                ["sourcePoints"] = VisionValue.PointList(source),
                ["targetPoints"] = VisionValue.PointList(target)
            },
                $$"""
                {"operation":"generateMatrix","model":"{{model}}","sourceFrame":"CameraFrame","targetFrame":"WorldFrame"}
                """);

            Assert.True(result.Outputs["found"].Require<bool>("found"), model);
            Assert.Equal(model, result.Outputs["modelType"].Require<string>("modelType"));
            Assert.False(result.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
            Assert.False(result.Outputs.ContainsKey("image"));
            Assert.Equal("CameraFrame", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
            Assert.Equal("WorldFrame", result.Outputs["targetFrame"].Require<string>("targetFrame"));
            Assert.InRange(result.Outputs["reprojectionRms"].Require<double>("reprojectionRms"), 0, 1e-6);
            Assert.InRange(result.Outputs["registrationError"].Require<double>("registrationError"), 0, 1e-6);
            Assert.Equal("pixel-rms", result.Outputs["registrationErrorUnit"].Require<string>("registrationErrorUnit"));
            Assert.True(result.Outputs["registrationErrorAvailable"].Require<bool>("registrationErrorAvailable"));
            Assert.Equal(5L, result.Outputs["pointCount"].Require<long>("pointCount"));
            Assert.Equal(5L, result.Outputs["inlierCount"].Require<long>("inlierCount"));
            var residuals = JsonDocument.Parse(result.Outputs["residualsJson"].Require<string>("residualsJson")).RootElement;
            Assert.Equal(5, residuals.GetArrayLength());
            Assert.All(residuals.EnumerateArray(), item => Assert.InRange(item.GetDouble(), 0, 1e-6));
            var transform = result.Outputs["transform"].Require<VisionTransform2D>("transform");
            var matrix = ParseMatrix(result);
            Assert.Equal(9, matrix.Length);
            foreach (var point in source)
            {
                var mapped = transform.Apply(point);
                var w = h[6] * point.X + h[7] * point.Y + h[8];
                Assert.Equal((h[0] * point.X + h[1] * point.Y + h[2]) / w, mapped.X, 5);
                Assert.Equal((h[3] * point.X + h[4] * point.Y + h[5]) / w, mapped.Y, 5);
            }
        }
    }

    [Fact]
    public async Task Validation_RejectsModelMismatchSingularMatrixAndUnsupportedParameters()
    {
        var source = PatternImage(32, 24);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"generateMatrix","model":"rigid","transformMatrixJson":"[1,0.2,0,0,1,0,0.01,0,1]"}
            """));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"generateMatrix","transformMatrixJson":"[0,0,0,0,0,0,0,0,1]"}
            """));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"unknownMode","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]"}
            """));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","direction":"sideways","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]"}
            """));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","interpolation":"lanczos","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]"}
            """));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","borderMode":"mirrorX","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]"}
            """));
    }

    [Fact]
    public async Task TransformImage_QualityGatesOutputSizePreserveSizeAndEmitImageFlag()
    {
        var source = PatternImage(64, 48);
        var lowOverlap = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,10,0,1,5,0,0,1]","minOverlapRatio":0.9}
            """);
        Assert.False(lowOverlap.Outputs["found"].Require<bool>("found"));
        Assert.Equal("overlap-below-minimum", lowOverlap.Outputs["reason"].Require<string>("reason"));
        Assert.True(lowOverlap.Outputs.ContainsKey("image"));
        Assert.True(lowOverlap.Outputs["imageGenerated"].Require<bool>("imageGenerated"));

        var reference = PatternImage(64, 48);
        for (var y = 0; y < 48; y++)
            for (var x = 0; x < 64; x++)
                reference.Mat.Set(y, x, (byte)(255 - source.Mat.At<byte>(y, x)));
        var highError = await Run(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(source),
            ["reference"] = VisionValue.Image(reference)
        },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]","maxRegistrationError":1}
            """);
        Assert.False(highError.Outputs["found"].Require<bool>("found"));
        Assert.Equal("registration-error-above-maximum", highError.Outputs["reason"].Require<string>("reason"));
        Assert.True(highError.Outputs["registrationError"].Require<double>("registrationError") > 1);

        var resized = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]","outputWidth":80,"outputHeight":60}
            """);
        Assert.Equal(80L, resized.Outputs["outputWidth"].Require<long>("outputWidth"));
        Assert.Equal(60L, resized.Outputs["outputHeight"].Require<long>("outputHeight"));
        Assert.Equal(80L, resized.Outputs["width"].Require<long>("width"));
        Assert.Equal(60L, resized.Outputs["height"].Require<long>("height"));
        Assert.Equal(80, resized.Outputs["image"].Require<VisionImage>("image").Width);
        Assert.Equal(60, resized.Outputs["image"].Require<VisionImage>("image").Height);

        var preserved = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]","preserveSize":true,
             "outputWidth":100,"outputHeight":100}
            """);
        Assert.Equal(64, preserved.Outputs["image"].Require<VisionImage>("image").Width);
        Assert.Equal(48, preserved.Outputs["image"].Require<VisionImage>("image").Height);

        var legacySize = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]","width":80,"height":60}
            """);
        Assert.Equal(80, legacySize.Outputs["image"].Require<VisionImage>("image").Width);
        Assert.Equal(60, legacySize.Outputs["image"].Require<VisionImage>("image").Height);

        var matrixOnly = await Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","emitImage":false,"transformMatrixJson":"[1,0,0,0,1,0,0,0,1]"}
            """);
        Assert.False(matrixOnly.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
        Assert.False(matrixOnly.Outputs["warpPerformed"].Require<bool>("warpPerformed"));
        Assert.False(matrixOnly.Outputs.ContainsKey("image"));
        Assert.False(matrixOnly.Outputs.ContainsKey("validMask"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source) },
            """
            {"operation":"transformImage","transformMatrixJson":"[1,0,0,0,1,0,0,0,1]","outputWidth":1000,"outputHeight":1000,"maxPixels":10000}
            """));
    }

    [Fact]
    public async Task TransformImage_TemplateRegistrationModeWarpAndReportsError()
    {
        var reference = PatternImage(96, 96, 1, "ReferenceFrame");
        var source = PatternImage(96, 96, 1, "CurrentFrame");
        var result = await Run(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(source),
            ["reference"] = VisionValue.Image(reference)
        },
            """
            {"operation":"transformImage","x":0,"y":0,"width":96,"height":96,"minScore":0.7}
            """);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["imageGenerated"].Require<bool>("imageGenerated"));
        Assert.True(result.Outputs["warpPerformed"].Require<bool>("warpPerformed"));
        Assert.Equal("rigid", result.Outputs["modelType"].Require<string>("modelType"));
        Assert.Equal("CurrentFrame", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("ReferenceFrame", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.Equal(96, result.Outputs["image"].Require<VisionImage>("image").Width);
        Assert.True(result.Outputs["overlapRatio"].Require<double>("overlapRatio") > 0.9);
        Assert.True(result.Outputs["registrationErrorAvailable"].Require<bool>("registrationErrorAvailable"));
        Assert.True(result.Outputs["registrationError"].Require<double>("registrationError") < 1.0);
        Assert.True(result.Outputs.ContainsKey("validMask"));
        Assert.True(result.Outputs.ContainsKey("templateBox"));
    }
}
