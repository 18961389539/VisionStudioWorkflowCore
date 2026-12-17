using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class CameraIntrinsicsImprovementTests
{
    private static CameraCalibrationRequest BuildViews(int viewCount = 8, bool perturbLast = false)
    {
        var views = new List<CameraCalibrationView>();
        for (var v = 0; v < viewCount; v++)
        {
            var rx = (v % 3 - 1) * 0.16; var ry = (v % 4 - 1.5) * 0.12; var rz = (v % 2 == 0 ? 1 : -1) * 0.1;
            var tx = new[] { -120d, -60, 0, 60, 120, -90, 90, 0 }[v % 8];
            var ty = new[] { -70d, 35, -35, 70, 0, -70, 70, 0 }[v % 8];
            var tz = 430 + v * 10;
            var obj = new List<List<double>>(); var img = new List<List<double>>();
            for (var y = 0; y < 6; y++)
            for (var x = 0; x < 8; x++)
            {
                var X = x * 22d - 77; var Y = y * 22d - 55;
                var cx = Math.Cos(ry); var sx = Math.Sin(ry); var cy = Math.Cos(rx); var sy = Math.Sin(rx); var cz = Math.Cos(rz); var sz = Math.Sin(rz);
                var qx = cz * cy * X + (-sz * cx + cz * sy * sx) * Y + tx;
                var qy = sz * cy * X + (cz * cx + sz * sy * sx) * Y + ty;
                var qz = -sy * X + cy * sx * Y + tz;
                var u = 600 * qx / qz + 320; var vCoord = 605 * qy / qz + 240;
                if (perturbLast && v >= viewCount - 2)
                {
                    u += 0.15 * ((y + x) % 3 - 1);
                    vCoord += 0.12 * ((y + x) % 2 == 0 ? 1 : -1);
                }
                obj.Add([X, Y, 0]); img.Add([u, vCoord]);
            }
            views.Add(new(obj, img));
        }
        return new(640, 480, views);
    }

    private static NodeDefinition Node(string type, object parameters)
        => new("n", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)));

    private static async Task<NodeExecutorResult> Execute(object parameters)
        => await new CameraIntrinsicCalibrationNode().ExecuteAsync(new(new Dictionary<string, VisionValue>()),
            Node("calibration.cameraIntrinsics", parameters), default);

    [Fact]
    public async Task IntrinsicCalibrationReportsCoverageHeatmapAndEdgeBlindZones()
    {
        var request = BuildViews();
        var result = await Execute(new { calibrationDataJson = JsonSerializer.Serialize(request), coverageGridColumns = 12, coverageGridRows = 9 });
        var coverage = JsonDocument.Parse(result.Outputs["coverageHeatmapJson"].Require<string>("coverageHeatmapJson")).RootElement;
        Assert.Equal(640, coverage.GetProperty("imageWidth").GetInt32());
        Assert.Equal(12, coverage.GetProperty("gridColumns").GetInt32());
        Assert.Equal(9, coverage.GetProperty("gridRows").GetInt32());
        Assert.Equal(9, coverage.GetProperty("heatmap").GetArrayLength());
        Assert.Equal(12, coverage.GetProperty("heatmap")[0].GetArrayLength());
        Assert.Equal(8, coverage.GetProperty("views").GetArrayLength());
        Assert.True(coverage.GetProperty("coveredCells").GetInt32() > 0);
        Assert.True(coverage.GetProperty("coveredRatio").GetDouble() > 0 && coverage.GetProperty("coveredRatio").GetDouble() <= 1);
        Assert.True(coverage.GetProperty("edgeCoverageRatio").GetDouble() >= 0);
        Assert.True(coverage.TryGetProperty("blindCells", out _));
        Assert.True(coverage.TryGetProperty("edgeBlindCells", out _));
        foreach (var view in coverage.GetProperty("views").EnumerateArray())
        {
            var pointCount = view.GetProperty("pointCount").GetInt32();
            var sum = 0;
            foreach (var row in view.GetProperty("heatmap").EnumerateArray())
                foreach (var cell in row.EnumerateArray()) sum += cell.GetInt32();
            Assert.Equal(pointCount, sum);
            Assert.Equal(pointCount, view.GetProperty("pointCount").GetInt32());
        }

        // A view clustered at the sensor center must leave every edge cell blind.
        var centered = new CameraCalibrationRequest(640, 480,
        [
            new(Enumerable.Range(0, 48).Select(i => new List<double> { i % 8 * 10.0, i / 8 * 10.0, 0 }).ToList(),
                Enumerable.Range(0, 48).Select(i => new List<double> { 290 + i % 8 * 8.0, 210 + i / 8 * 8.0 }).ToList())
        ]);
        var centeredReport = CameraIntrinsicsInsights.BuildCoverageReport(centered, 12, 9);
        Assert.NotEmpty(centeredReport.BlindCells);
        Assert.NotEmpty(centeredReport.EdgeBlindCells);
        Assert.Equal(2 * 12 + 2 * 9 - 4, centeredReport.EdgeCells);
        Assert.Equal(0, centeredReport.CoveredEdgeCells);
    }

    [Fact]
    public async Task HeldOutViewsReportCenterAndEdgeZoneResiduals()
    {
        var request = BuildViews(perturbLast: true);
        var result = await Execute(new
        {
            calibrationDataJson = JsonSerializer.Serialize(request),
            heldOutViewIndices = "6,7",
            zoneEdgeRatio = 0.6,
            maxPoseViewRms = 0
        });
        var report = JsonDocument.Parse(result.Outputs["heldOutReportJson"].Require<string>("heldOutReportJson")).RootElement;
        Assert.Equal(6, report.GetProperty("trainingViewCount").GetInt32());
        Assert.Equal(2, report.GetProperty("heldOutViewCount").GetInt32());
        Assert.Equal(2, report.GetProperty("views").GetArrayLength());
        var aggregate = report.GetProperty("aggregate");
        Assert.True(aggregate.GetProperty("overallRms").GetDouble() > 0);
        Assert.True(aggregate.GetProperty("edge").GetProperty("count").GetInt32() > 0);
        Assert.True(aggregate.GetProperty("center").GetProperty("count").GetInt32() > 0);
        Assert.True(aggregate.GetProperty("edge").GetProperty("rms").GetDouble() > 0);
        Assert.True(result.Outputs.ContainsKey("heldOutRms"));
        Assert.True(result.Outputs.ContainsKey("heldOutCenterRms"));
        Assert.True(result.Outputs.ContainsKey("heldOutEdgeRms"));
        var heldOutEdge = result.Outputs["heldOutEdgeRms"].Require<double>("heldOutEdgeRms");
        Assert.True(heldOutEdge > 0);

        // viewStats marks held-out views and keeps the fitted view count for outlier reporting.
        var viewStats = JsonDocument.Parse(result.Outputs["viewStats"].Require<string>("viewStats")).RootElement;
        Assert.Equal(8, viewStats.GetArrayLength());
        Assert.True(viewStats[7].GetProperty("heldOut").GetBoolean());
        Assert.False(viewStats[0].GetProperty("heldOut").GetBoolean());
        Assert.True(result.Outputs["worstViewIndex"].Require<long>("worstViewIndex") < 6);
        // Fitted-pose metrics are only reported when the fitted pose differs from the
        // planar homography pre-check (identical values are suppressed as redundant).
        if (result.Outputs.TryGetValue("worstPoseViewIndex", out var worstPoseIndex))
            Assert.True(worstPoseIndex.Require<long>("worstPoseViewIndex") < 6);

        // Edge gate rejects when the held-out edge residual is above the limit.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(new
        {
            calibrationDataJson = JsonSerializer.Serialize(request),
            heldOutViewIndices = "[6,7]",
            maxHeldOutEdgeRms = heldOutEdge / 2
        }));
        Assert.Contains("maxHeldOutEdgeRms", ex.Message);

        // Too few training views and out-of-range indexes fail before fitting.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(new
        {
            calibrationDataJson = JsonSerializer.Serialize(request),
            heldOutViewIndices = "0,1,2,3,4,5"
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(new
        {
            calibrationDataJson = JsonSerializer.Serialize(request),
            heldOutViewIndices = "99"
        }));
    }

    [Fact]
    public async Task CandidateComparisonReportsErrorsAndCoverageWithoutReplacingModel()
    {
        var request = BuildViews();
        var result = await Execute(new
        {
            calibrationDataJson = JsonSerializer.Serialize(request),
            cameraModel = "pinhole",
            compareCandidates = true,
            heldOutViewIndices = "7"
        });
        var comparison = JsonDocument.Parse(result.Outputs["candidateComparisonJson"].Require<string>("candidateComparisonJson")).RootElement;
        Assert.Equal("pinhole", comparison.GetProperty("selectedCameraModel").GetString());
        Assert.False(comparison.GetProperty("autoSwitched").GetBoolean());
        var candidates = comparison.GetProperty("candidates").EnumerateArray().ToList();
        Assert.Equal(3, candidates.Count);
        Assert.Equal(new[] { "pinhole", "fisheye", "telecentric" }, candidates.Select(c => c.GetProperty("cameraModel").GetString()).ToArray());
        var pinhole = candidates.Single(c => c.GetProperty("cameraModel").GetString() == "pinhole");
        Assert.True(pinhole.GetProperty("available").GetBoolean());
        Assert.True(pinhole.GetProperty("selected").GetBoolean());
        Assert.True(pinhole.GetProperty("rms").GetDouble() >= 0);
        Assert.True(pinhole.GetProperty("fovCoverageRatio").GetDouble() is > 0 and <= 1);
        Assert.True(pinhole.GetProperty("sensorCornerCoverageRatio").GetDouble() > 0);
        Assert.True(pinhole.TryGetProperty("edge", out _));
        Assert.True(pinhole.TryGetProperty("heldOutEdgeRms", out _));
        foreach (var candidate in candidates.Where(c => c.GetProperty("available").GetBoolean()))
        {
            Assert.True(candidate.GetProperty("fovCoverageRatio").GetDouble() is >= 0 and <= 1);
            Assert.True(candidate.GetProperty("center").GetProperty("count").GetInt32() >= 0);
            Assert.True(candidate.GetProperty("edge").GetProperty("count").GetInt32() >= 0);
        }

        // The emitted model must remain the configured pinhole model (never auto-replaced).
        var model = JsonSerializer.Deserialize<CameraCalibrationModel>(result.Outputs["calibrationJson"].Require<string>("calibrationJson"))!;
        Assert.NotEqual("opencv_fisheye", model.LensModel);
        Assert.NotEqual("area_scan_telecentric_polynomial", model.NativeCameraType);
        Assert.Equal(result.Outputs["rms"].Require<double>("rms"), model.Rms, 6);
    }

    [Fact]
    public async Task WorkingProfileIsValidatedAndEmbeddedIntoPublishedModel()
    {
        var request = BuildViews();
        var profile = new CameraWorkingProfile("freeRun", "fullSensor", 0, 0, 640, 480, 640, 480,
            "pinhole", "focal 8 mm, F4, focus locked", LensFocalLengthMm: 8, LensWorkingDistanceMm: 500);
        var result = await Execute(new
        {
            calibrationDataJson = JsonSerializer.Serialize(request),
            workingProfileJson = JsonSerializer.Serialize(profile)
        });
        var model = JsonSerializer.Deserialize<CameraCalibrationModel>(result.Outputs["calibrationJson"].Require<string>("calibrationJson"))!;
        Assert.NotNull(model.WorkingProfile);
        Assert.Equal("freeRun", model.WorkingProfile!.WorkingMode);
        Assert.Equal("fullSensor", model.WorkingProfile.RoiMode);
        Assert.Equal("pinhole", model.WorkingProfile.LensType);
        Assert.Equal("focal 8 mm, F4, focus locked", model.WorkingProfile.LensSetting);
        Assert.True(result.Outputs.ContainsKey("workingProfileJson"));

        // Resolution mismatch and lens-family mismatch are rejected.
        var wrongResolution = profile with { ImageWidth = 320, ImageHeight = 240, RoiWidth = 320, RoiHeight = 240 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(new
        {
            calibrationDataJson = JsonSerializer.Serialize(request),
            workingProfileJson = JsonSerializer.Serialize(wrongResolution)
        }));
        var wrongLens = profile with { LensType = "fisheye" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(new
        {
            calibrationDataJson = JsonSerializer.Serialize(request),
            workingProfileJson = JsonSerializer.Serialize(wrongLens)
        }));
        // ROI/crop records offset and must match the calibrated resolution.
        var roi = profile with { RoiMode = "roi", RoiOffsetX = 16, RoiOffsetY = 8 };
        Assert.Null(CameraWorkingProfileRules.Validate(roi, 640, 480, "pinhole"));
        Assert.NotNull(CameraWorkingProfileRules.Validate(roi with { RoiOffsetX = -1 }, 640, 480, "pinhole"));
        Assert.NotNull(CameraWorkingProfileRules.Validate(null, 640, 480, "pinhole"));
    }

    [Fact]
    public void ZoneSplitSeparatesCenterAndEdgePoints()
    {
        var points = new List<IReadOnlyList<double>>
        {
            new double[] { 320, 240 }, new double[] { 330, 250 },
            new double[] { 20, 20 }, new double[] { 620, 460 }
        };
        var zones = CameraIntrinsicsInsights.SplitZones(points, [0.1, 0.1, 1.0, 1.0], 640, 480, 0.6);
        Assert.Equal(2, zones.CenterCount);
        Assert.Equal(2, zones.EdgeCount);
        Assert.Equal(0.1, zones.CenterRms!.Value, 6);
        Assert.Equal(1.0, zones.EdgeRms!.Value, 6);
        var combined = CameraIntrinsicsInsights.CombineZones([zones, zones]);
        Assert.Equal(4, combined.CenterCount);
        Assert.Equal(4, combined.EdgeCount);
        Assert.Equal(0.1, combined.CenterRms!.Value, 6);
        Assert.Equal(1.0, combined.EdgeRms!.Value, 6);
    }
}
