using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api.Tests;

public sealed class CameraIntrinsicsWorkingProfileTests
{
    private static CameraCalibrationRequest BuildViews()
    {
        var views = new List<CameraCalibrationView>();
        for (var v = 0; v < 8; v++)
        {
            var rx = (v % 3 - 1) * 0.16; var ry = (v % 4 - 1.5) * 0.12; var rz = (v % 2 == 0 ? 1 : -1) * 0.1;
            var tx = new[] { -120d, -60, 0, 60, 120, -90, 90, 0 }[v];
            var ty = new[] { -70d, 35, -35, 70, 0, -70, 70, 0 }[v];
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
                obj.Add([X, Y, 0]); img.Add([600 * qx / qz + 320, 605 * qy / qz + 240]);
            }
            views.Add(new(obj, img));
        }
        return new(640, 480, views);
    }

    private static CameraWorkingProfile Profile()
        => new("freeRun", "roi", 8, 4, 640, 480, 640, 480, "pinhole", "focal 8 mm, F4, focus locked", LensFocalLengthMm: 8, LensWorkingDistanceMm: 500);

    private static CalibrationWizardService CreateWizard(TempWebHostEnvironment env, SqliteMetadataDatabase db)
        => new(
            new CalibrationWizardSolvers(new CalibrationDetectBoardNode(), new CameraIntrinsicCalibrationNode(), new PlanarHandEyeCalibrationNode(),
                new HandEye3DCalibrationNode(), new DualCameraExtrinsicsNode()),
            new CameraManager(),
            new CalibrationWizardAssetStores(new CameraIntrinsicAssetStore(db)),
            env);

    private static string CreateSessionWithViews(CalibrationWizardService wizard)
    {
        var state = wizard.Create(new CalibrationWizardCreateRequest("chessboard", 8, 6, 22, MinBlurVariance: 0, MinCoverage: 0, ImageWidth: 640, ImageHeight: 480));
        wizard.AddViewJson(state.SessionId, new CalibrationWizardAddViewRequest(CalibrationDataJson: JsonSerializer.Serialize(BuildViews())));
        return state.SessionId;
    }

    [Fact]
    public async Task SolveRecordsWorkingProfileInsightsAndPublishRequiresProfile()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var assets = new CameraIntrinsicAssetStore(db);
        var wizard = CreateWizard(env, db);
        var sessionId = CreateSessionWithViews(wizard);

        var solved = await wizard.SolveAsync(sessionId, new CalibrationWizardSolveRequest(
            CameraModel: "pinhole",
            WorkingProfile: Profile(),
            HeldOutViewIndices: "7",
            CompareCandidates: true), default);
        using var solvedDoc = JsonDocument.Parse(JsonSerializer.Serialize(solved));
        var result = solvedDoc.RootElement.GetProperty("result");
        Assert.True(result.TryGetProperty("coverageHeatmapJson", out var coverage) && coverage.GetString()!.Contains("edgeBlindCells"));
        Assert.True(result.TryGetProperty("heldOutReportJson", out var heldOut) && heldOut.GetString()!.Contains("heldOutViewCount"));
        Assert.True(result.TryGetProperty("candidateComparisonJson", out var candidates) && candidates.GetString()!.Contains("autoSwitched"));
        Assert.Equal("freeRun", result.GetProperty("workingProfile").GetProperty("WorkingMode").GetString());
        Assert.Equal("roi", result.GetProperty("workingProfile").GetProperty("RoiMode").GetString());
        Assert.Equal(8, result.GetProperty("workingProfile").GetProperty("RoiOffsetX").GetInt32());

        // The session model embeds the working profile so downstream consumers are constrained by it.
        var sessionModel = solvedDoc.RootElement.GetProperty("session").GetProperty("Model");
        Assert.Equal("freeRun", sessionModel.GetProperty("WorkingProfile").GetProperty("WorkingMode").GetString());
        Assert.Equal("pinhole", sessionModel.GetProperty("WorkingProfile").GetProperty("LensType").GetString());

        var descriptor = await wizard.CreateIntrinsicAssetAsync(new CreateCameraIntrinsicAssetFromSessionRequest(sessionId, "cam-roi", "Camera ROI"), default);
        Assert.Equal(1, descriptor.LatestVersion);
        await assets.PublishAsync("cam-roi", 1, "Publish", default);
        var published = await assets.GetPublishedAsync("cam-roi", default);
        Assert.NotNull(published.Model.WorkingProfile);
        Assert.Equal("freeRun", published.Model.WorkingProfile!.WorkingMode);
        Assert.Equal("focal 8 mm, F4, focus locked", published.Model.WorkingProfile.LensSetting);

        // Export/import round-trips the working profile with the session document.
        var exported = wizard.Export(sessionId);
        using var exportDoc = JsonDocument.Parse(JsonSerializer.Serialize(exported));
        var documentJson = exportDoc.RootElement.GetProperty("documentJson").GetString()!;
        Assert.Contains("\"WorkingProfile\"", documentJson);
        var imported = wizard.ImportDocument(new CalibrationWizardImportRequest(documentJson));
        Assert.NotNull(imported.WorkingProfile);
        Assert.Equal("roi", imported.WorkingProfile!.RoiMode);
    }

    [Fact]
    public async Task PublishRejectsVersionWithoutWorkingProfile()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var assets = new CameraIntrinsicAssetStore(db);
        var wizard = CreateWizard(env, db);
        var sessionId = CreateSessionWithViews(wizard);

        await wizard.SolveAsync(sessionId, new CalibrationWizardSolveRequest(CameraModel: "pinhole"), default);
        await wizard.CreateIntrinsicAssetAsync(new CreateCameraIntrinsicAssetFromSessionRequest(sessionId, "cam-draft", "Camera Draft"), default);
        var ex = await Assert.ThrowsAsync<ApiConflictException>(() => assets.PublishAsync("cam-draft", 1, "Publish", default));
        Assert.Contains("working profile", ex.Message, StringComparison.OrdinalIgnoreCase);
        var draft = await assets.GetAsync("cam-draft", default);
        Assert.Null(draft!.PublishedVersion);

        // A mismatched lens family is rejected before solving.
        var mismatched = Profile() with { LensType = "fisheye" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => wizard.SolveAsync(sessionId, new CalibrationWizardSolveRequest(CameraModel: "pinhole", WorkingProfile: mismatched), default));
        // A mismatched resolution is rejected before solving.
        var wrongSize = Profile() with { ImageWidth = 320, ImageHeight = 240, RoiWidth = 320, RoiHeight = 240 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => wizard.SolveAsync(sessionId, new CalibrationWizardSolveRequest(CameraModel: "pinhole", WorkingProfile: wrongSize), default));
    }
}
