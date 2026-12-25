using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api.Tests;

public sealed class CalibrationAiAdvisorTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    [Fact]
    public async Task DiagnoseAsync_IntrinsicsWithConcentratedFrontalViewsAndHighRms_DetectsAnomaliesAndWritesAudit()
    {
        using var env = new TempWebHostEnvironment();
        var (intrinsicsRepo, handEyeStore, handEye3DStore) = CreateStores(env.ContentRootPath);
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit.json"));
        var providers = CreateOfflineProviders();

        var session = intrinsicsRepo.Create(new CalibrationIntrinsicsWizard.BoardConfig("chessboard", 4, 3, 10));
        session.SetImageSize(1280, 1024);

        // 3 组集中在中心且近乎正对（无透视倾斜）的视图
        for (var i = 0; i < 3; i++)
        {
            var view = CreateFrontalCenteredView(offsetX: 540 + i * 5, offsetY: 420 + i * 5, width: 200, height: 150);
            var quality = CalibrationViewQuality.Evaluate(view.ImagePoints, 1280, 1024, 12, blurVariance: 120);
            session.AddView(view, quality, label: $"center-{i}", enable: true);
        }

        // 模拟求解结果：RMS 超标且存在离群视图
        var model = new CameraCalibrationModel(
            1280,
            1024,
            [[1000, 0, 640], [0, 1000, 512], [0, 0, 1]],
            [-0.12, 0.05, 0, 0, 0],
            Rms: 1.28);
        session.StoreSolveResult(model, new
        {
            rms = 1.28,
            worstViewRms = 2.65,
            worstViewIndex = 1,
            outlierViewIndex = 1
        });
        intrinsicsRepo.Persist(session);

        var advisor = new CalibrationAiAdvisorService(handEyeStore, handEye3DStore, intrinsicsRepo, providers, auditStore);
        var user = CreateUser("calib-engineer", "Engineer");

        var response = await advisor.DiagnoseAsync(
            new CalibrationAiDiagnoseRequest(session.SessionId, "Intrinsics", UseAiNarrative: true),
            user);

        Assert.Equal("Intrinsics", response.Kind);
        Assert.Equal(3, response.SampleCount);
        Assert.Equal(3, response.EnabledSampleCount);
        Assert.False(response.AiUsed);
        Assert.Equal("local-rules", response.ProviderId);

        Assert.Contains(response.Findings, f => f.Category == "InsufficientSamples");
        Assert.Contains(response.Findings, f => f.Category == "ConcentratedDistribution");
        Assert.Contains(response.Findings, f => f.Category == "MissingHighTilt");
        Assert.Contains(response.Findings, f => f.Category == "HighReprojectionError" && f.Severity == "Critical");
        Assert.Contains(response.Findings, f => f.Category == "OutlierViewDetected");
        Assert.NotEmpty(response.CaptureGuidance);
        Assert.Contains("相机内参标定诊断报告", response.Narrative);

        // 严格只读：不改变会话视图启用状态
        Assert.Equal(3, intrinsicsRepo.Resolve(session.SessionId).Snapshot().EnabledCount);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("calibration-ai-diagnose", trace!.Purpose);
        Assert.Equal("calib-engineer", trace.Actor);
        Assert.Equal("Engineer", trace.Role);
        Assert.Equal("Completed", trace.FinalStatus);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "IntrinsicsWizardSessionRepository.Resolve");
    }

    [Fact]
    public async Task DiagnoseAsync_PlanarHandEyeWithLowSpanAndHighResidual_ReturnsFindingsAndGuidance()
    {
        using var env = new TempWebHostEnvironment();
        var (intrinsicsRepo, handEyeStore, handEye3DStore) = CreateStores(env.ContentRootPath);
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit.json"));
        var providers = CreateOfflineProviders();

        var handEyeReq = new HandEyeRequest(
        [
            new HandEyeSample(new VisionPose2D(100, 200, 0), new VisionPose2D(10, 20, 0)),
            new HandEyeSample(new VisionPose2D(104, 203, 3), new VisionPose2D(14, 23, 3)),
            new HandEyeSample(new VisionPose2D(107, 205, 6), new VisionPose2D(17, 25, 6)),
            new HandEyeSample(new VisionPose2D(110, 207, 9), new VisionPose2D(20, 27, 9))
        ]);
        var summaryJson = JsonSerializer.Serialize(new
        {
            translationRms = 1.65,
            angleRmsDeg = 0.82,
            maxTranslationError = 3.10,
            maxAngleErrorDeg = 1.45,
            worstSampleIndex = 2,
            converged = true
        });
        var doc = new HandEyeWizardSessionDocument(
            HandEyeWizardSessionDocument.CurrentVersion,
            "he-2d-01",
            "planar-test",
            DateTimeOffset.UtcNow.ToString("O"),
            JsonSerializer.Serialize(handEyeReq, JsonOptions),
            "eyeInHand",
            50,
            1,
            "none",
            0,
            0,
            "Camera",
            "Robot",
            "mm",
            "mm",
            summaryJson);
        handEyeStore.Put(doc);

        var advisor = new CalibrationAiAdvisorService(handEyeStore, handEye3DStore, intrinsicsRepo, providers, auditStore);

        var response = await advisor.DiagnoseAsync(
            new CalibrationAiDiagnoseRequest("he-2d-01", "HandEye", UseAiNarrative: false),
            CreateUser("robot-tech", "Operator"));

        Assert.Equal("HandEye", response.Kind);
        Assert.Equal(4, response.SampleCount);
        Assert.Contains(response.Findings, f => f.Category == "InsufficientSamples");
        Assert.Contains(response.Findings, f => f.Category == "ConcentratedDistribution");
        Assert.Contains(response.Findings, f => f.Category == "InsufficientRotationAxis");
        Assert.Contains(response.Findings, f => f.Category == "HighHandEyeResidual");
        Assert.NotEmpty(response.CaptureGuidance);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("calibration-ai-diagnose", trace!.Purpose);
        Assert.Equal("robot-tech", trace.Actor);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "WizardSessionStore<HandEye>.Get");
    }

    [Fact]
    public async Task DiagnoseAsync_HandEye3DSingleAxisDegenerateWithOnlineLlm_UsesNarrativeClientAndDetectsAxisDegeneracy()
    {
        using var env = new TempWebHostEnvironment();
        var (intrinsicsRepo, handEyeStore, handEye3DStore) = CreateStores(env.ContentRootPath);
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit.json"));

        var handler = new StubLlmHttpHandler("检测到 3D 手眼存在单轴旋转退化，请补充绕 X/Y 轴 25°~40° 倾斜姿态。");
        using var httpClient = new HttpClient(handler);
        var providers = new AiProviderRegistry(new AiProviderOptions
        {
            Enabled = true,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Enabled = true,
                BaseUrl = "http://127.0.0.1:11434/v1",
                Model = "qwen2.5:7b",
                IsLocalEndpoint = true
            }
        }, httpClient);

        // 仅绕 Z 轴旋转的 5 组样本（单轴退化）
        var samples = new List<HandEye3DSample>();
        for (var i = 0; i < 5; i++)
        {
            var angleRad = i * 12.0 * Math.PI / 180.0;
            samples.Add(new HandEye3DSample(
                RobotToBase: RotateZMatrix(angleRad, tx: i * 5.0, ty: i * 4.0, tz: 300.0),
                TargetToCamera: RotateZMatrix(angleRad, tx: 10.0, ty: 20.0, tz: 400.0)));
        }

        var doc = new HandEye3DWizardSessionDocument(
            HandEye3DWizardSessionDocument.CurrentVersion,
            "he-3d-01",
            "3d-single-axis",
            DateTimeOffset.UtcNow.ToString("O"),
            JsonSerializer.Serialize(new HandEye3DRequest(samples), JsonOptions),
            "eyeInHand",
            "DANIILIDIS",
            50,
            "none",
            "TSAI",
            0,
            0,
            0,
            "Camera",
            "Flange",
            "mm",
            null);
        handEye3DStore.Put(doc);

        var advisor = new CalibrationAiAdvisorService(handEyeStore, handEye3DStore, intrinsicsRepo, providers, auditStore);
        var response = await advisor.DiagnoseAsync(
            new CalibrationAiDiagnoseRequest("he-3d-01", "HandEye3D", UseAiNarrative: true),
            CreateUser("vision-lead", "Admin"));

        Assert.Equal("HandEye3D", response.Kind);
        Assert.Equal(5, response.SampleCount);
        Assert.True(response.AiUsed);
        Assert.Equal("openai-compatible", response.ProviderId);
        Assert.Equal("qwen2.5:7b", response.ModelVersion);
        Assert.Contains("单轴旋转退化", response.Narrative);

        Assert.Contains(response.Findings, f => f.Category == "InsufficientRotationAxis" && f.Severity == "Critical");
        Assert.Contains(response.Findings, f => f.Category == "InsufficientSamples");
        Assert.Contains(response.Findings, f => f.Category == "ConcentratedDistribution");
        Assert.NotEmpty(response.CaptureGuidance);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("openai-compatible", trace!.ProviderId);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "AiNarrativeClient.CompleteAsync" && t.Status == "Success");
    }

    [Fact]
    public async Task DiagnoseAsync_MissingSessionOrInvalidKind_ThrowsExpectedApiExceptions()
    {
        using var env = new TempWebHostEnvironment();
        var (intrinsicsRepo, handEyeStore, handEye3DStore) = CreateStores(env.ContentRootPath);
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit.json"));
        var advisor = new CalibrationAiAdvisorService(handEyeStore, handEye3DStore, intrinsicsRepo, CreateOfflineProviders(), auditStore);

        await Assert.ThrowsAsync<ApiNotFoundException>(() =>
            advisor.DiagnoseAsync(new CalibrationAiDiagnoseRequest("missing-id", "Intrinsics"), null));

        await Assert.ThrowsAsync<ApiNotFoundException>(() =>
            advisor.DiagnoseAsync(new CalibrationAiDiagnoseRequest("missing-id", "HandEye"), null));

        await Assert.ThrowsAsync<ApiNotFoundException>(() =>
            advisor.DiagnoseAsync(new CalibrationAiDiagnoseRequest("missing-id", "HandEye3D"), null));

        await Assert.ThrowsAsync<ApiValidationException>(() =>
            advisor.DiagnoseAsync(new CalibrationAiDiagnoseRequest("any", "UnknownKind"), null));
    }

    private static (
        IntrinsicsWizardSessionRepository Intrinsics,
        WizardSessionStore<HandEyeWizardSessionDocument> HandEye,
        WizardSessionStore<HandEye3DWizardSessionDocument> HandEye3D) CreateStores(string root)
    {
        var intrinsics = new IntrinsicsWizardSessionRepository(Path.Combine(root, "intrinsics"), JsonOptions, JsonOptions, null);
        var handEye = new WizardSessionStore<HandEyeWizardSessionDocument>(
            Path.Combine(root, "handeye"),
            "Hand-eye wizard",
            HandEyeWizardSessionDocument.CurrentVersion,
            d => d.SessionId,
            d => d.FormatVersion,
            d => d.UpdatedAt,
            (d, id) => d with { SessionId = id },
            JsonOptions,
            JsonOptions);
        var handEye3D = new WizardSessionStore<HandEye3DWizardSessionDocument>(
            Path.Combine(root, "handeye3d"),
            "3D hand-eye wizard",
            HandEye3DWizardSessionDocument.CurrentVersion,
            d => d.SessionId,
            d => d.FormatVersion,
            d => d.UpdatedAt,
            (d, id) => d with { SessionId = id },
            JsonOptions,
            JsonOptions);
        return (intrinsics, handEye, handEye3D);
    }

    private static AiProviderRegistry CreateOfflineProviders() => new(new AiProviderOptions
    {
        Enabled = true,
        OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = false }
    });

    private static ClaimsPrincipal CreateUser(string name, string role)
        => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, name),
            new Claim(ClaimTypes.Role, role)
        ], "TestAuth"));

    private static CameraCalibrationView CreateFrontalCenteredView(double offsetX, double offsetY, double width, double height)
    {
        var objectPoints = new List<List<double>>(12);
        var imagePoints = new List<List<double>>(12);
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 4; c++)
            {
                objectPoints.Add([c * 10.0, r * 10.0, 0.0]);
                imagePoints.Add([offsetX + c * (width / 3.0), offsetY + r * (height / 2.0)]);
            }
        }
        return new CameraCalibrationView(objectPoints, imagePoints);
    }

    private static double[] RotateZMatrix(double angleRad, double tx, double ty, double tz)
    {
        var c = Math.Cos(angleRad);
        var s = Math.Sin(angleRad);
        return
        [
            c, -s, 0, tx,
            s,  c, 0, ty,
            0,  0, 1, tz,
            0,  0, 0, 1
        ];
    }

    private sealed class StubLlmHttpHandler(string replyText) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"qwen2.5:7b\"}]}", Encoding.UTF8, "application/json")
                });
            }

            var payload = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { message = new { role = "assistant", content = replyText } }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }
}
