using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class Pose3dImprovementTests
{
    private static readonly double[] Camera = [800, 0, 320, 0, 800, 240, 0, 0, 1];
    private static readonly double[] Distortion = [0.08, -0.03, 0.001, 0.0005, 0.01];
    private static readonly double[] TrueRvec = [0.10, -0.15, 0.05];
    private static readonly double[] TrueTvec = [10, -20, 500];

    private static readonly Point3f[] NonPlanar =
    [
        new(0, 0, 0), new(100, 0, 0), new(100, 80, 0),
        new(0, 80, 0), new(50, 40, 30), new(20, 60, -25),
        new(80, 20, 15), new(30, 70, 20)
    ];

    private static readonly Point3f[] Planar =
    [
        new(0, 0, 0), new(100, 0, 0), new(100, 80, 0),
        new(0, 80, 0), new(50, 40, 0), new(25, 60, 0)
    ];

    private static readonly Point3f[] Tetrahedron =
    [
        new(0, 0, 0), new(100, 0, 0), new(0, 80, 0), new(0, 0, 60)
    ];

    private static NodeDefinition Def(string json = "{}")
        => new("pose-node", "match.pose3d", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static VisionPoint2D[] Project(Point3f[] objects, double[]? distortion = null)
    {
        var cameraMatrix = new double[3, 3];
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                cameraMatrix[row, column] = Camera[row * 3 + column];
        Cv2.ProjectPoints(objects, TrueRvec, TrueTvec, cameraMatrix, distortion ?? Distortion, out Point2f[] projected, out _, 0);
        return projected.Select(point => new VisionPoint2D(point.X, point.Y)).ToArray();
    }

    private static async Task<NodeExecutorResult> Run(
        IReadOnlyList<VisionPoint2D> imagePoints, string parameters = "{}", string? calibrationJson = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["imagePoints"] = VisionValue.PointList(imagePoints.ToArray())
        };
        if (calibrationJson is not null) inputs["calibrationJson"] = VisionValue.String(calibrationJson);
        return await new PnpPoseNode().ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None);
    }

    private static string BaseParameters(Point3f[] objects, string extra = "", bool useDistortion = true)
    {
        var objectsJson = JsonSerializer.Serialize(objects.Select(point => new[] { (double)point.X, (double)point.Y, (double)point.Z }).ToArray());
        var cameraJson = JsonSerializer.Serialize(Camera);
        var distortionJson = JsonSerializer.Serialize(useDistortion ? Distortion : Array.Empty<double>());
        return $$"""
            {"objectPointsJson":{{objectsJson}},
             "cameraMatrixJson":{{cameraJson}},
             "distortionJson":{{distortionJson}},
             "coordinateSystemConfirmed":true{{extra}}}
            """;
    }

    [Theory]
    [InlineData("epnp")]
    [InlineData("sqpnp")]
    [InlineData("iterative")]
    public async Task Pose3D_SupportsNonPlanarSolvers(string solver)
    {
        var result = await Run(Project(NonPlanar), BaseParameters(NonPlanar, $$""","solver":"{{solver}}" """));

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.InRange(result.Outputs["z"].Require<double>("z"), 495, 505);
        Assert.InRange(result.Outputs["reprojectionRms"].Require<double>("reprojectionRms"), 0, 0.5);
        Assert.Equal(solver, result.Outputs["solver"].Require<string>("solver"));
        Assert.False(result.Outputs["planarPointSet"].Require<bool>("planarPointSet"));
        Assert.True(result.Outputs["nonCoplanar"].Require<bool>("nonCoplanar"));
    }

    [Theory]
    [InlineData("p3p")]
    [InlineData("ap3p")]
    public async Task Pose3D_SupportsMinimalFourPointSolvers(string solver)
    {
        var result = await Run(Project(Tetrahedron), BaseParameters(Tetrahedron, $$""","solver":"{{solver}}" """));

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.InRange(result.Outputs["z"].Require<double>("z"), 495, 505);
        Assert.InRange(result.Outputs["reprojectionRms"].Require<double>("reprojectionRms"), 0, 0.5);
    }

    [Fact]
    public async Task Pose3D_SupportsIppeOnPlanarPointsAndReportsPlanarityAmbiguityFields()
    {
        var result = await Run(Project(Planar), BaseParameters(Planar, ""","solver":"ippe" """));

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.InRange(result.Outputs["z"].Require<double>("z"), 495, 505);
        Assert.True(result.Outputs["planarPointSet"].Require<bool>("planarPointSet"));
        Assert.True(result.Outputs["coplanar"].Require<bool>("coplanar"));
        Assert.False(result.Outputs["nonCoplanar"].Require<bool>("nonCoplanar"));
        Assert.True(result.Outputs.ContainsKey("poseAmbiguous"));
        Assert.True(result.Outputs.ContainsKey("planarPoseAmbiguous"));
        Assert.True(result.Outputs["alternativeSolutionCount"].Require<long>("alternativeSolutionCount") >= 1);
        Assert.True(result.Outputs["poseAmbiguous"].Require<bool>("poseAmbiguous"));
        Assert.True(result.Outputs.ContainsKey("planarAmbiguityRotationDeg"));

        var rejected = await Run(Project(Planar), BaseParameters(Planar, ""","solver":"ippe","rejectAmbiguousPlanar":true """));
        Assert.False(rejected.Outputs["found"].Require<bool>("found"));
        Assert.Contains("ambiguity", rejected.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pose3D_RansacRejectsOutlierAndReportsInlierAndResidualStatistics()
    {
        var imagePoints = Project(NonPlanar);
        imagePoints[7] = new VisionPoint2D(imagePoints[7].X + 60, imagePoints[7].Y - 45);

        var result = await Run(imagePoints, BaseParameters(NonPlanar,
            ""","solver":"ransac","ransacMethod":"epnp","ransacThresholdPx":2,"minInliers":4,"minInlierRatio":0.5"""));

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(7L, result.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.InRange(result.Outputs["inlierRatio"].Require<double>("inlierRatio"), 7.0 / 8 - 1e-9, 7.0 / 8 + 1e-9);
        Assert.InRange(result.Outputs["reprojectionRms"].Require<double>("reprojectionRms"), 0, 0.5);
        Assert.InRange(result.Outputs["maxReprojectionError"].Require<double>("maxReprojectionError"), 0, 2.0);
        Assert.True(result.Outputs["allReprojectionRms"].Require<double>("allReprojectionRms") > result.Outputs["reprojectionRms"].Require<double>("reprojectionRms"));
        var mask = JsonDocument.Parse(result.Outputs["inlierMask"].Require<string>("inlierMask")).RootElement;
        Assert.Equal(8, mask.GetArrayLength());
        Assert.Equal(0, mask[7].GetInt32());
        Assert.All(Enumerable.Range(0, 7), index => Assert.Equal(1, mask[index].GetInt32()));
        var residuals = JsonDocument.Parse(result.Outputs["residualsJson"].Require<string>("residualsJson")).RootElement;
        Assert.Equal(8, residuals.GetArrayLength());
        Assert.True(residuals[7].GetDouble() > 20);
        var detailed = JsonDocument.Parse(result.Outputs["pointResidualsJson"].Require<string>("pointResidualsJson")).RootElement;
        Assert.Equal(8, detailed.GetArrayLength());
        Assert.True(detailed[7].TryGetProperty("errorPx", out _));
        Assert.True(detailed[7].TryGetProperty("dxPx", out _));
        Assert.True(detailed[7].TryGetProperty("dyPx", out _));
        Assert.False(detailed[7].GetProperty("inlier").GetBoolean());
        Assert.True(result.Outputs["useRansac"].Require<bool>("useRansac"));
        Assert.Contains("7", result.Outputs["outlierIndices"].Require<string>("outlierIndices"));

        var forced = await Run(Project(NonPlanar), BaseParameters(NonPlanar,
            ""","solver":"epnp","useRansac":true,"ransacThresholdPx":2"""));
        Assert.True(forced.Outputs["found"].Require<bool>("found"), forced.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(forced.Outputs["useRansac"].Require<bool>("useRansac"));
        Assert.Equal(8L, forced.Outputs["inlierCount"].Require<long>("inlierCount"));
    }

    [Fact]
    public async Task Pose3D_CalibrationJsonBindsAssetVersionDistortionAndRobotFrames()
    {
        var model = new CameraCalibrationModel(640, 480,
            [[800, 0, 320], [0, 800, 240], [0, 0, 1]], Distortion, 0.2, LensModel: "brown_conrady");
        var wrapper = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["assetId"] = "cam-intr-01",
            ["version"] = "3",
            ["model"] = model
        });
        var result = await Run(Project(NonPlanar.Take(6).ToArray()),
            """
            {"objectPointsJson":[[0,0,0],[100,0,0],[100,80,0],[0,80,0],[50,40,30],[20,60,-25]],
             "coordinateSystemConfirmed":true,"calibrationAsset":"cam-intr-01","calibrationVersion":"3",
             "objectFrame":"part","cameraFrame":"cam","robotBaseFrame":"base_link","toolFrame":"tcp","solver":"epnp"}
            """, wrapper);

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.InRange(result.Outputs["reprojectionRms"].Require<double>("reprojectionRms"), 0, 0.05);
        Assert.Equal("cam-intr-01", result.Outputs["calibrationAssetId"].Require<string>("calibrationAssetId"));
        Assert.Equal("cam-intr-01", result.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));
        Assert.Equal("3", result.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
        Assert.Equal("3", result.Outputs["cameraIntrinsicsVersion"].Require<string>("cameraIntrinsicsVersion"));
        Assert.Equal("bound", result.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.False(string.IsNullOrWhiteSpace(result.Outputs["calibrationHash"].Require<string>("calibrationHash")));
        Assert.Equal("brown_conrady", result.Outputs["calibrationLensModel"].Require<string>("calibrationLensModel"));
        Assert.Equal("part", result.Outputs["objectFrame"].Require<string>("objectFrame"));
        Assert.Equal("cam", result.Outputs["cameraFrame"].Require<string>("cameraFrame"));
        Assert.Equal("base_link", result.Outputs["robotBaseFrame"].Require<string>("robotBaseFrame"));
        Assert.Equal("base_link", result.Outputs["baseFrame"].Require<string>("baseFrame"));
        Assert.Equal("tcp", result.Outputs["toolFrame"].Require<string>("toolFrame"));
        Assert.Contains("opencv", result.Outputs["cameraAxisConvention"].Require<string>("cameraAxisConvention"));
        var frames = JsonDocument.Parse(result.Outputs["frameConventionJson"].Require<string>("frameConventionJson")).RootElement;
        Assert.Equal("base_link", frames.GetProperty("robotBaseFrame").GetString());
        Assert.Equal("tcp", frames.GetProperty("toolFrame").GetString());

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Project(NonPlanar.Take(6).ToArray()),
            """
            {"objectPointsJson":[[0,0,0],[100,0,0],[100,80,0],[0,80,0],[50,40,30],[20,60,-25]],
             "coordinateSystemConfirmed":true,"calibrationAsset":"cam-intr-01","calibrationVersion":"2"}
            """, wrapper));
    }

    [Fact]
    public async Task Pose3D_HoldoutValidationReportsMetricsAndRejectsBadHeldOutPoint()
    {
        var clean = Project(NonPlanar);
        var parameters = BaseParameters(NonPlanar,
            ""","solver":"epnp","holdoutCount":2,"maxHoldoutRms":1.0,"maxReprojectionRms":100""");
        var passed = await Run(clean, parameters);
        Assert.True(passed.Outputs["found"].Require<bool>("found"), passed.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(passed.Outputs["holdoutEnabled"].Require<bool>("holdoutEnabled"));
        Assert.Equal(2L, passed.Outputs["holdoutCount"].Require<long>("holdoutCount"));
        Assert.Equal(6L, passed.Outputs["trainingPointCount"].Require<long>("trainingPointCount"));
        Assert.True(passed.Outputs["holdoutPassed"].Require<bool>("holdoutPassed"));
        Assert.InRange(passed.Outputs["holdoutRms"].Require<double>("holdoutRms"), 0, 1.0);
        var indices = JsonDocument.Parse(passed.Outputs["holdoutIndices"].Require<string>("holdoutIndices")).RootElement;
        Assert.Equal([6, 7], indices.EnumerateArray().Select(item => item.GetInt32()).ToArray());

        var corrupted = clean.ToArray();
        corrupted[7] = new VisionPoint2D(corrupted[7].X + 40, corrupted[7].Y - 30);
        var failed = await Run(corrupted, parameters);
        Assert.False(failed.Outputs["found"].Require<bool>("found"));
        Assert.False(failed.Outputs["holdoutPassed"].Require<bool>("holdoutPassed"));
        Assert.True(failed.Outputs["holdoutRms"].Require<double>("holdoutRms") > 1.0);
        Assert.Contains("holdout", failed.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pose3D_ReportsUncertaintyDepthCheiralityAndRequireNonCoplanarGate()
    {
        var imagePoints = Project(NonPlanar);
        for (var index = 0; index < imagePoints.Length; index++)
        {
            imagePoints[index] = new VisionPoint2D(
                imagePoints[index].X + (index % 2 == 0 ? 0.2 : -0.2),
                imagePoints[index].Y + (index % 3 == 0 ? 0.15 : -0.15));
        }
        var result = await Run(imagePoints, BaseParameters(NonPlanar,
            ""","solver":"epnp","maxReprojectionRms":2"""));

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(result.Outputs["translationUncertainty"].Require<double>("translationUncertainty") > 0);
        Assert.True(result.Outputs["rotationUncertainty"].Require<double>("rotationUncertainty") > 0);
        Assert.Equal(3, JsonDocument.Parse(result.Outputs["translationUncertaintyJson"].Require<string>("translationUncertaintyJson")).RootElement.GetArrayLength());
        Assert.Equal(3, JsonDocument.Parse(result.Outputs["rotationUncertaintyJson"].Require<string>("rotationUncertaintyJson")).RootElement.GetArrayLength());
        Assert.Contains("translationStd", result.Outputs["poseUncertaintyJson"].Require<string>("poseUncertaintyJson"));
        Assert.Equal(1.0, result.Outputs["positiveDepthRatio"].Require<double>("positiveDepthRatio"), 6);
        Assert.Equal(8L, result.Outputs["positiveDepthCount"].Require<long>("positiveDepthCount"));
        Assert.True(result.Outputs["depthRange"].Require<double>("depthRange") > 20);
        Assert.True(result.Outputs["depthMin"].Require<double>("depthMin") > 400);
        Assert.True(result.Outputs["cheiralityPassed"].Require<bool>("cheiralityPassed"));
        Assert.True(result.Outputs["rotationDeterminant"].Require<double>("rotationDeterminant") > 0.99);

        var planarResult = await Run(Project(Planar), BaseParameters(Planar,
            ""","solver":"ippe","requireNonCoplanar":true"""));
        Assert.False(planarResult.Outputs["found"].Require<bool>("found"));
        Assert.Contains("coplanar", planarResult.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);
        Assert.True(planarResult.Outputs["planarPointSet"].Require<bool>("planarPointSet"));
    }
}
