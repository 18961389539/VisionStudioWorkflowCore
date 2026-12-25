using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.Contracts;
using VisionStudio.Algorithms.ThreeD;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class ThreeDMeasurementTests
{
    public ThreeDMeasurementTests()
    {
        AlgorithmPackageRegistry.Default.SetBackend<IThreeDAlgorithmBackend>(
            AlgorithmPackageIds.ThreeD,
            new ThreeDAlgorithmPackage());
    }

    [Fact]
    public void Parsers_SupportPlyAsciiBinaryStlAsciiBinaryObjAndCsv()
    {
        // 1. ASCII PLY with normals and colors
        var plyAscii = """
            ply
            format ascii 1.0
            element vertex 3
            property float x
            property float y
            property float z
            property float nx
            property float ny
            property float nz
            property uchar red
            property uchar green
            property uchar blue
            end_header
            0 0 0 0 0 1 255 0 0
            1 0 0 0 0 1 0 255 0
            0 1 0 0 0 1 0 0 255
            """;
        var plyParsed = PointCloudParsers.ParsePly(plyAscii);
        Assert.NotNull(plyParsed.PointCloud);
        Assert.Equal(3, plyParsed.PointCloud!.Count);
        Assert.True(plyParsed.PointCloud.HasNormals);
        Assert.True(plyParsed.PointCloud.HasColors);
        Assert.Equal(255, plyParsed.PointCloud.Colors![0].R);

        // 2. Binary little-endian PLY
        var header = Encoding.ASCII.GetBytes(
            "ply\nformat binary_little_endian 1.0\nelement vertex 2\nproperty float x\nproperty float y\nproperty float z\nend_header\n");
        var binPly = new byte[header.Length + 2 * 12];
        header.CopyTo(binPly, 0);
        BinaryPrimitives.WriteSingleLittleEndian(binPly.AsSpan(header.Length + 0), 1.5f);
        BinaryPrimitives.WriteSingleLittleEndian(binPly.AsSpan(header.Length + 4), 2.5f);
        BinaryPrimitives.WriteSingleLittleEndian(binPly.AsSpan(header.Length + 8), 3.5f);
        BinaryPrimitives.WriteSingleLittleEndian(binPly.AsSpan(header.Length + 12), -1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(binPly.AsSpan(header.Length + 16), 0.0f);
        BinaryPrimitives.WriteSingleLittleEndian(binPly.AsSpan(header.Length + 20), 4.0f);
        var binPlyParsed = PointCloudParsers.ParsePly(binPly);
        Assert.Equal(2, binPlyParsed.PointCloud!.Count);
        Assert.Equal(1.5, binPlyParsed.PointCloud.Points[0].X, 4);
        Assert.Equal(4.0, binPlyParsed.PointCloud.Points[1].Z, 4);

        // 3. ASCII STL
        var stlAscii = """
            solid test
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 10 0 0
                  vertex 0 10 0
                endloop
              endfacet
            endsolid test
            """;
        var stlParsed = PointCloudParsers.ParseStl(stlAscii);
        Assert.NotNull(stlParsed.Mesh);
        Assert.Single(stlParsed.Mesh!.Triangles);
        Assert.Equal(50.0, stlParsed.Mesh.TotalArea, 6);

        // 4. Binary STL
        var binStl = new byte[84 + 50];
        BinaryPrimitives.WriteUInt32LittleEndian(binStl.AsSpan(80, 4), 1);
        BinaryPrimitives.WriteSingleLittleEndian(binStl.AsSpan(84 + 8, 4), 1f); // nz
        BinaryPrimitives.WriteSingleLittleEndian(binStl.AsSpan(84 + 24, 4), 2f); // bx
        BinaryPrimitives.WriteSingleLittleEndian(binStl.AsSpan(84 + 40, 4), 3f); // cy
        var binStlParsed = PointCloudParsers.ParseStl(binStl);
        Assert.NotNull(binStlParsed.Mesh);
        Assert.Single(binStlParsed.Mesh!.Triangles);
        Assert.Equal(3.0, binStlParsed.Mesh.TotalArea, 4);

        // 5. OBJ
        var objText = """
            v 0 0 0
            v 1 0 0
            v 1 1 0
            v 0 1 0
            f 1 2 3 4
            """;
        var objParsed = PointCloudParsers.ParseObj(objText);
        Assert.NotNull(objParsed.Mesh);
        Assert.Equal(2, objParsed.Mesh!.Triangles.Count);

        // 6. CSV with header + normals
        var csvText = """
            x,y,z,nx,ny,nz
            1.0,2.0,3.0,0,0,1
            4.0,5.0,6.0,0,0,1
            """;
        var csvCloud = PointCloudParsers.ParseCsv(csvText);
        Assert.Equal(2, csvCloud.Count);
        Assert.True(csvCloud.HasNormals);
        Assert.Equal(5.0, csvCloud.Points[1].Y, 6);
    }

    [Fact]
    public void KdTree3D_MatchesBruteForceNearestAndKnnAndRadius()
    {
        var rng = new Random(123);
        var pts = Enumerable.Range(0, 200)
            .Select(_ => new Vec3d(rng.NextDouble() * 50, rng.NextDouble() * 50, rng.NextDouble() * 50))
            .ToArray();
        var tree = new KdTree3D(pts);
        var query = new Vec3d(25, 25, 25);

        var (nnIdx, nnDistSq) = tree.NearestNeighbor(query);
        var bruteBest = pts.Select((p, i) => (i, d2: Vec3d.DistanceSquared(p, query))).OrderBy(x => x.d2).First();
        Assert.Equal(bruteBest.i, nnIdx);
        Assert.Equal(bruteBest.d2, nnDistSq, 9);

        var knn = tree.KNearestNeighbors(query, 5);
        var bruteKnn = pts.Select((p, i) => (i, d2: Vec3d.DistanceSquared(p, query))).OrderBy(x => x.d2).Take(5).ToArray();
        Assert.Equal(5, knn.Count);
        for (var i = 0; i < 5; i++)
            Assert.Equal(bruteKnn[i].d2, knn[i].DistanceSquared, 9);

        var rad = tree.RadiusSearch(query, 15.0);
        var bruteRad = pts.Where(p => Vec3d.DistanceSquared(p, query) <= 225.0).Count();
        Assert.Equal(bruteRad, rad.Count);
    }

    [Fact]
    public void Registration_RansacPlusIcp_RecoversRigidTransformWithHighQualityScore()
    {
        var reference = CreateAsymmetricSurfaceCloud(10, 10, 2.0);
        // Apply known rigid transform: 15 deg around Z, 8 deg around X, translation (12, -7, 5)
        var groundTruth = BuildRigidMatrix(0.14, -0.09, 0.26, 12.0, -7.0, 5.0);
        var invTruth = InvertRigid(groundTruth);
        var source = reference.Transform(invTruth);

        var result = PointCloudRegistration3D.Register(
            source,
            reference,
            new RegistrationOptions(
                Mode: RegistrationMode.RansacPlusIcp,
                MaxIcpIterations: 60,
                InlierThreshold: 0.5,
                MinInlierRatio: 0.8,
                MinQualityScore: 0.75,
                RandomSeed: 42));

        Assert.True(result.Success, result.Reason);
        Assert.True(result.Converged);
        Assert.Null(result.FailureCategory);
        Assert.True(result.Rmse < 0.05, $"Expected RMSE < 0.05, got {result.Rmse}");
        Assert.True(result.InlierRatio > 0.95, $"Expected InlierRatio > 0.95, got {result.InlierRatio}");
        Assert.True(result.RegistrationQualityScore > 0.85, $"Expected QualityScore > 0.85, got {result.RegistrationQualityScore}");
    }

    [Fact]
    public async Task PointCloudCompare3DNode_DistinguishesPointCloudMissingFromRegistrationFailed()
    {
        var node = new PointCloudCompare3DNode();
        var refCsv = ToCsv(CreateAsymmetricSurfaceCloud(8, 8, 2.0));

        // 1. Missing source point cloud -> failureCategory = "pointcloud_missing"
        var missingRes = await node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            MakeNode("n1", new { pointCloudData = "", referenceData = refCsv }),
            CancellationToken.None);

        Assert.False(missingRes.Outputs["found"].Require<bool>("found"));
        Assert.False(missingRes.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("pointcloud_missing", missingRes.Outputs["failureCategory"].Require<string>("failureCategory"));

        // 2. Completely non-overlapping / incompatible point cloud -> failureCategory = "registration_failed"
        var farPts = new PointCloud3D(Enumerable.Range(0, 30)
            .Select(i => new Vec3d(1000 + i * 0.1, 1000 + (i % 5) * 0.1, 1000))
            .ToArray());
        var regFailRes = await node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()),
            MakeNode("n2", new
            {
                pointCloudData = ToCsv(farPts),
                referenceData = refCsv,
                registrationMode = "icpOnly",
                inlierThreshold = 0.5,
                minInlierRatio = 0.7,
                minRegistrationQualityScore = 0.7
            }),
            CancellationToken.None);

        Assert.False(regFailRes.Outputs["found"].Require<bool>("found"));
        Assert.False(regFailRes.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("registration_failed", regFailRes.Outputs["failureCategory"].Require<string>("failureCategory"));
    }

    [Fact]
    public void DensityAndOcclusion_FlagsHoleRegionAndCoverageRatio()
    {
        var reference = CreateAsymmetricSurfaceCloud(12, 12, 2.0);
        // Remove points in a 6x6 mm hole around (12, 12)
        var holed = new PointCloud3D(reference.Points
            .Where(p => !(p.X >= 9 && p.X <= 15 && p.Y >= 9 && p.Y <= 15))
            .ToArray());

        var report = PointCloudQualityAnalyzer.Analyze(holed, reference, occlusionRadius: 1.5, minDensityRatio: 0.95);
        Assert.True(report.OcclusionCoverageRatio > 0.05);
        Assert.NotEmpty(report.OcclusionRegions);
        Assert.False(report.IsDensityAdequate);
        var mainHole = report.OcclusionRegions[0];
        Assert.InRange(mainHole.Center.X, 8, 16);
        Assert.InRange(mainHole.Center.Y, 8, 16);
    }

    [Fact]
    public void CadDeviationAndHeatmap_ComputesSignedStatsAnomaliesAndHeatmapPayload()
    {
        // Reference plane mesh at z = 0 spanning [0..20] x [0..20]
        var mesh = new TriangleMesh3D(
            [new Vec3d(0, 0, 0), new Vec3d(20, 0, 0), new Vec3d(20, 20, 0), new Vec3d(0, 20, 0)],
            [(0, 1, 2), (0, 2, 3)]);

        var pts = new List<Vec3d>();
        for (var ix = 0; ix <= 10; ix++)
        for (var iy = 0; iy <= 10; iy++)
        {
            var x = ix * 2.0;
            var y = iy * 2.0;
            var z = 0.0;
            if (ix is >= 2 and <= 3 && iy is >= 2 and <= 3) z = 2.5;   // positive bump
            if (ix is >= 7 and <= 8 && iy is >= 7 and <= 8) z = -1.8;  // negative undercut
            pts.Add(new Vec3d(x, y, z));
        }

        var result = CadDeviationAnalyzer.CompareToMesh(
            new PointCloud3D(pts),
            mesh,
            tolerance: 0.5,
            maxHeatmapPoints: 500);

        Assert.False(result.Passed);
        Assert.Equal(2.5, result.MaxDeviation, 4);
        Assert.Equal(2.5, result.MaxPositiveDeviation, 4);
        Assert.Equal(-1.8, result.MaxNegativeDeviation, 4);
        Assert.True(result.StdDeviation > 0.1);
        Assert.Equal(8, result.OutOfToleranceCount);
        Assert.Equal(2, result.AnomalyRegions.Count);
        Assert.Contains(result.AnomalyRegions, r => r.Polarity == "positive_excess");
        Assert.Contains(result.AnomalyRegions, r => r.Polarity == "negative_undercut");
        Assert.Equal(pts.Count, result.Heatmap.SampledPointCount);
        Assert.All(result.Heatmap.Points, hp => Assert.InRange(hp.NormalizedValue, 0.0, 1.0));
    }

    [Fact]
    public void ThreeDUncertainty_PropagatesSensorRegistrationAndCalibration()
    {
        var report = ThreeDUncertaintyAndCalibration.Propagate3DUncertainty(
            sensorNoiseSigma: 0.03,
            registrationRmse: 0.08,
            registrationInlierCount: 64, // sigmaReg = 0.01
            calibrationTranslationRms: 0.04,
            calibrationRotationRmsDeg: 0.0,
            leverArm: 100.0,
            coverageFactor: 2.0,
            unit: "mm");

        // sqrt(0.03^2 + 0.01^2 + 0.04^2) = sqrt(0.0009 + 0.0001 + 0.0016) = sqrt(0.0026) ~= 0.05099
        Assert.Equal(Math.Sqrt(0.0026), report.CombinedStandardUncertainty, 5);
        Assert.Equal(2.0 * report.CombinedStandardUncertainty, report.ExpandedUncertainty, 5);
        var ratioSum = report.SensorContributionRatio + report.RegistrationContributionRatio +
                       report.CalibrationContributionRatio + report.RepeatabilityContributionRatio;
        Assert.Equal(1.0, ratioSum, 6);
    }

    [Fact]
    public async Task PointCloudCompare3DNode_EndToEndWithCalibrationJsonAndStlMesh()
    {
        var stl = """
            solid plate
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 20 0 0
                  vertex 20 20 0
                endloop
              endfacet
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 20 20 0
                  vertex 0 20 0
                endloop
              endfacet
            endsolid plate
            """;

        var cloud = new PointCloud3D(
            Enumerable.Range(0, 100)
                .Select(i => new Vec3d((i % 10) * 2.0 + 1.0, (i / 10) * 2.0 + 1.0, 0.05))
                .ToArray());

        var calJson = JsonSerializer.Serialize(new { translationRms = 0.04, rotationRmsDeg = 0.05 });
        var node = new PointCloudCompare3DNode();
        var res = await node.ExecuteAsync(
            new NodeExecutionContext(
                new Dictionary<string, VisionValue>
                {
                    ["pointCloudData"] = VisionValue.String(ToCsv(cloud)),
                    ["referenceData"] = VisionValue.String(stl),
                    ["calibrationJson"] = VisionValue.String(calJson)
                }),
            MakeNode("cmp1", new
            {
                registrationMode = "icpOnly",
                tolerance = 0.5,
                inlierThreshold = 1.0,
                minInlierRatio = 0.8,
                minRegistrationQualityScore = 0.7,
                occlusionRadius = 3.0,
                minDensityRatio = 0.8
            }),
            CancellationToken.None);

        Assert.True(res.Outputs["found"].Require<bool>("found"));
        Assert.True(res.Outputs["passed"].Require<bool>("passed"));
        Assert.False(res.Outputs.ContainsKey("failureCategory"));
        Assert.True(res.Outputs["registrationQualityScore"].Require<double>("registrationQualityScore") > 0.7);
        Assert.True(res.Outputs["uncertainty"].Require<double>("uncertainty") > 0.04);
        Assert.Contains("Points", res.Outputs["heatmapJson"].Require<string>("heatmapJson"));
    }

    [Fact]
    public void HandEyeQualityReport_ScoresAndGradesCalibration()
    {
        var good = ThreeDUncertaintyAndCalibration.BuildHandEyeQualityReport(
            translationRms: 0.08,
            rotationRmsDeg: 0.12,
            maxTranslationError: 0.15,
            maxRotationErrorDeg: 0.25,
            robotTranslationSpan: 120.0,
            usedSampleCount: 12,
            rejectedSampleCount: 0,
            crossCheckTranslationDelta: 0.1,
            crossCheckAngleDeltaDeg: 0.15);

        Assert.True(good.IsProductionReady);
        Assert.True(good.QualityScore >= 0.85);
        Assert.Equal("Excellent", good.Grade);
        Assert.Empty(good.Warnings);

        var poor = ThreeDUncertaintyAndCalibration.BuildHandEyeQualityReport(
            translationRms: 8.0,
            rotationRmsDeg: 4.5,
            maxTranslationError: 15.0,
            maxRotationErrorDeg: 9.0,
            robotTranslationSpan: 50.0,
            usedSampleCount: 6,
            rejectedSampleCount: 2,
            crossCheckTranslationDelta: 12.0,
            crossCheckAngleDeltaDeg: 6.0,
            unitWarning: "Unit mismatch suspected");

        Assert.False(poor.IsProductionReady);
        Assert.True(poor.QualityScore < 0.5);
        Assert.NotEmpty(poor.Warnings);
        Assert.NotEmpty(poor.Recommendations);
    }

    [Fact]
    public async Task PointCloudCompare3DNode_EmitsProvenanceFramesQualityAndHeightMap()
    {
        var cloud = new PointCloud3D(
            Enumerable.Range(0, 64)
                .Select(i => new Vec3d((i % 8) * 2.0, (i / 8) * 2.0, 0.05 * ((i % 3) - 1)))
                .ToArray());

        var csvWithNan = ToCsv(cloud) + "NaN,1.0,2.0\nInfinity,0.0,0.0\n";
        var calJson = JsonSerializer.Serialize(new
        {
            translationRms = 0.02,
            rotationRmsDeg = 0.03,
            handEye3DAssetId = "he3d-cell-a",
            handEye3DAssetVersion = 7
        });

        var node = new PointCloudCompare3DNode();
        var res = await node.ExecuteAsync(
            new NodeExecutionContext(
                new Dictionary<string, VisionValue>
                {
                    ["pointCloudData"] = VisionValue.String(csvWithNan),
                    ["referenceData"] = VisionValue.String(ToCsv(cloud)),
                    ["calibrationJson"] = VisionValue.String(calJson)
                }),
            MakeNode("cmp-provenance", new
            {
                unit = "mm",
                cameraFrame = "Cam3D_Top",
                workpieceFrame = "Part_Datum_A",
                robotFrame = "UR10_Base",
                cadVersion = "CAD-REV-2026.12",
                registrationMode = "none",
                tolerance = 0.5,
                heightMapMode = "planeFitRelative",
                heightMapGridResolution = 2.0,
                heightMapVoidFill = "idw"
            }),
            CancellationToken.None);

        Assert.True(res.Outputs["found"].Require<bool>("found"));
        Assert.True(res.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("mm", res.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("he3d-cell-a", res.Outputs["calibrationId"].Require<string>("calibrationId"));
        Assert.Equal("7", res.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
        Assert.Equal("CAD-REV-2026.12", res.Outputs["cadVersion"].Require<string>("cadVersion"));
        Assert.Equal(2, res.Outputs["invalidPointCount"].Require<long>("invalidPointCount"));
        Assert.True(res.Outputs["validPointRatio"].Require<double>("validPointRatio") < 1.0);
        Assert.True(res.Outputs["missingPointRatio"].Require<double>("missingPointRatio") > 0.0);
        Assert.True(res.Outputs["pointCloudQualityScore"].Require<double>("pointCloudQualityScore") > 0.5);
        Assert.True(res.Outputs.ContainsKey("registrationMeanError"));
        Assert.True(res.Outputs.ContainsKey("registrationMaxError"));
        Assert.True(res.Outputs.ContainsKey("rmsDeviation"));
        Assert.True(res.Outputs.ContainsKey("p95AbsDeviation"));
        Assert.True(res.Outputs.ContainsKey("withinToleranceCount"));

        var coordJson = res.Outputs["coordinateSystemJson"].Require<string>("coordinateSystemJson");
        Assert.Contains("Cam3D_Top", coordJson);
        Assert.Contains("Part_Datum_A", coordJson);
        Assert.Contains("UR10_Base", coordJson);

        var hmJson = res.Outputs["heightMapJson"].Require<string>("heightMapJson");
        Assert.Contains("planeFitRelative", hmJson);
        Assert.Contains("idw", hmJson);
    }

    [Fact]
    public async Task PointCloudCompare3DNode_RejectsInvalidUnitAndHighOutlierRatio()
    {
        var node = new PointCloudCompare3DNode();
        var badUnitRes = await node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["pointCloudData"] = VisionValue.String("x,y,z\n0,0,0\n1,0,0\n0,1,0\n"),
                ["referenceData"] = VisionValue.String("x,y,z\n0,0,0\n1,0,0\n0,1,0\n")
            }),
            MakeNode("cmp-bad-unit", new { unit = "furlong" }),
            CancellationToken.None);

        Assert.False(badUnitRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("invalid_input", badUnitRes.Outputs["failureCategory"].Require<string>("failureCategory"));
        Assert.Equal("invalid_unit_or_frame", badUnitRes.Outputs["reasonCode"].Require<string>("reasonCode"));

        var pts = Enumerable.Range(0, 30)
            .Select(i => new Vec3d((i % 6) * 1.0, (i / 6) * 1.0, 0.0))
            .ToList();
        pts.Add(new Vec3d(100.0, 100.0, 100.0));
        var outlierCloud = new PointCloud3D(pts);

        var outlierRes = await node.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["pointCloudData"] = VisionValue.String(ToCsv(outlierCloud)),
                ["referenceData"] = VisionValue.String(ToCsv(outlierCloud))
            }),
            MakeNode("cmp-outlier", new
            {
                registrationMode = "none",
                tolerance = 5.0,
                maxOutlierRatio = 0.01
            }),
            CancellationToken.None);

        Assert.True(outlierRes.Outputs["found"].Require<bool>("found"));
        Assert.False(outlierRes.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("pointcloud_quality_failed", outlierRes.Outputs["failureCategory"].Require<string>("failureCategory"));
        Assert.Equal("high_outlier_ratio", outlierRes.Outputs["reasonCode"].Require<string>("reasonCode"));
        Assert.True(outlierRes.Outputs["outlierCount"].Require<long>("outlierCount") >= 1);
    }

    private static NodeDefinition MakeNode(string id, object parameters)
    {
        var json = JsonSerializer.Serialize(parameters);
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        return new NodeDefinition(id, BuiltInNodeTypes.MeasurePointCloudCompare3D, null, null, dict);
    }

    private static PointCloud3D CreateAsymmetricSurfaceCloud(int nx, int ny, double spacing)
    {
        var pts = new List<Vec3d>(nx * ny);
        for (var ix = 0; ix < nx; ix++)
        for (var iy = 0; iy < ny; iy++)
        {
            var x = ix * spacing;
            var y = iy * spacing;
            var z = 2.0 * Math.Sin(x * 0.25) + 1.5 * Math.Cos(y * 0.3) + 0.1 * x;
            pts.Add(new Vec3d(x, y, z));
        }
        return new PointCloud3D(pts);
    }

    private static string ToCsv(PointCloud3D cloud)
    {
        var sb = new StringBuilder();
        sb.AppendLine("x,y,z");
        foreach (var p in cloud.Points)
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0:G9},{1:G9},{2:G9}", p.X, p.Y, p.Z));
        return sb.ToString();
    }

    private static double[] BuildRigidMatrix(double rx, double ry, double rz, double tx, double ty, double tz)
    {
        var cx = Math.Cos(rx); var sx = Math.Sin(rx);
        var cy = Math.Cos(ry); var sy = Math.Sin(ry);
        var cz = Math.Cos(rz); var sz = Math.Sin(rz);
        return
        [
            cz * cy, cz * sy * sx - sz * cx, cz * sy * cx + sz * sx, tx,
            sz * cy, sz * sy * sx + cz * cx, sz * sy * cx - cz * sx, ty,
            -sy,     cy * sx,                cy * cx,                tz,
            0,       0,                      0,                      1
        ];
    }

    private static double[] InvertRigid(double[] m)
    {
        var res = new double[16];
        res[15] = 1;
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++) res[r * 4 + c] = m[c * 4 + r];
            res[r * 4 + 3] = -(res[r * 4] * m[3] + res[r * 4 + 1] * m[7] + res[r * 4 + 2] * m[11]);
        }
        return res;
    }
}
