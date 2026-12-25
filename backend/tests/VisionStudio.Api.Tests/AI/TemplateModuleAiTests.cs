using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Abstractions;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api.Tests.AI;

public sealed class TemplateModuleAiTests
{
    private sealed class StubOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static async Task<(
        TemplateModuleAiService Service,
        EngineeringTemplateStore TemplateStore,
        WorkflowModuleStore ModuleStore,
        AiInvocationAuditStore AuditStore,
        TempWebHostEnvironment Env)> CreateSutAsync()
    {
        var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();

        var cfg = new ConfigurationBuilder().Build();
        var licOpts = new StubOptionsMonitor<LicenseOptions>(new LicenseOptions { EnforcementMode = LicenseEnforcementMode.Disabled });
        var licSvc = new CommercialLicenseService(db, licOpts, env, cfg, NullLogger<CommercialLicenseService>.Instance);

        var jobs = new JobStore(db);
        var plugins = new PluginManager(new VisionNodeRegistry(), NullLogger<PluginManager>.Instance);
        var cameras = new CameraManager();
        var lights = new LightControllerManager();
        var robots = new RobotManager();

        var templateStore = new EngineeringTemplateStore(db, jobs, plugins, cameras, lights, robots, licSvc);
        var moduleStore = new WorkflowModuleStore(db);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditPath = Path.Combine(env.ContentRootPath, "ai-template-module-audit.json");
        var auditStore = new AiInvocationAuditStore(auditPath);

        var service = new TemplateModuleAiService(templateStore, moduleStore, providers, auditStore);
        return (service, templateStore, moduleStore, auditStore, env);
    }

    private static ClaimsPrincipal CreateEngineerPrincipal(string name = "tm-engineer") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    [Fact]
    public async Task RecommendAsync_KeywordAndIndustryMatch_RanksMatchingTemplateAndModuleFirstAndWritesAudit()
    {
        var (service, templateStore, moduleStore, auditStore, env) = await CreateSutAsync();
        try
        {
            await templateStore.CreateAsync(new CreateEngineeringTemplateRequest(
                Id: "tpl-ocr-pharma",
                Name: "医药包装 OCR 字符与条码识别",
                Description: "用于药盒批号 OCR 字符识别与二维码核验",
                Category: "医药/OCR识别",
                Workflow: new WorkflowDefinition(
                    "wf-ocr",
                    "OCR Workflow",
                    [
                        new NodeDefinition("n1", "ImageSource", "取图", null, new Dictionary<string, JsonElement>()),
                        new NodeDefinition("n2", "OcrRead", "OCR字符读取", null, new Dictionary<string, JsonElement>())
                    ],
                    [new EdgeDefinition("e1", "n1", "image", "n2", "image")]),
                ParametersSchema:
                [
                    new TemplateParameterDefinition("minCharConfidence", "double", JsonSerializer.SerializeToElement(0.75), Required: true, Min: 0.5, Max: 0.99, BindingTarget: "n2.minConfidence"),
                    new TemplateParameterDefinition("exposureUs", "int", JsonSerializer.SerializeToElement(1500), Required: false, Min: 100, Max: 20000, BindingTarget: "n1.exposure")
                ],
                DeviceSlots:
                [
                    new TemplateDeviceSlot("cam-ocr", "Camera", "CAM_01", "n1.cameraId", "高分辨率读码相机", Required: true),
                    new TemplateDeviceSlot("light-ring", "Light", "LIGHT_01", "n1.lightId", "环形无影光源", Required: false)
                ],
                EnvironmentRequirements: new TemplateEnvironmentRequirements(MinCameras: 1, MinLights: 1)),
                "seed-user");

            await templateStore.CreateAsync(new CreateEngineeringTemplateRequest(
                Id: "tpl-3d-semi",
                Name: "半导体 3D 点云共面度测量",
                Description: "激光轮廓 3D 点云高度差与平面度检测",
                Category: "半导体/3D测量",
                Workflow: new WorkflowDefinition(
                    "wf-3d",
                    "3D Workflow",
                    [new NodeDefinition("n1", "PointCloudPlaneFit", "3D平面拟合", null, new Dictionary<string, JsonElement>())],
                    [])),
                "seed-user");

            await moduleStore.CreateAsync(
                id: "mod-ocr-lot",
                name: "批次 OCR 字符读取模块",
                description: "医药包装字符与条码识别可复用子流程",
                workflow: new WorkflowDefinition(
                    "wf-mod-ocr",
                    "OCR Module",
                    [new NodeDefinition("m1", "OcrRead", "OCR节点", null, new Dictionary<string, JsonElement>())],
                    []),
                inputs: [new WorkflowModulePort("Image", VisionDataType.Image, true, "m1", "image")],
                outputs: [new WorkflowModulePort("Text", VisionDataType.String, true, "m1", "text")],
                parameters:
                [
                    new WorkflowModuleParameter("minConfidence", "最小置信度", "double", JsonSerializer.SerializeToElement(0.8), "m1", "minConfidence", Min: 0.5, Max: 1.0)
                ],
                note: "v1",
                ct: CancellationToken.None);

            await moduleStore.CreateAsync(
                id: "mod-caliper-width",
                name: "卡尺尺寸测量模块",
                description: "用于宽度与直径高精度尺寸测量",
                workflow: new WorkflowDefinition(
                    "wf-mod-caliper",
                    "Caliper Module",
                    [new NodeDefinition("c1", "CaliperMeasure", "卡尺测量", null, new Dictionary<string, JsonElement>())],
                    []),
                inputs: [new WorkflowModulePort("Image", VisionDataType.Image, true, "c1", "image")],
                outputs: [new WorkflowModulePort("Width", VisionDataType.Double, true, "c1", "width")],
                parameters:
                [
                    new WorkflowModuleParameter("toleranceMm", "公差(mm)", "double", JsonSerializer.SerializeToElement(0.05), "c1", "tolerance", Min: 0.001, Max: 2.0, Unit: "mm")
                ],
                note: "v1",
                ct: CancellationToken.None);

            var result = await service.RecommendAsync(
                new TemplateRecommendRequest(
                    Requirement: "需要医药包装产线 OCR 字符与条码识别",
                    PreferredIndustry: "医药",
                    MaxResults: 3,
                    UseAiNarrative: false),
                CreateEngineerPrincipal("alice"));

            Assert.Contains("OCR识别", result.ExtractedKeywords);
            Assert.NotEmpty(result.Templates);
            Assert.Equal("tpl-ocr-pharma", result.Templates[0].TemplateId);
            Assert.True(result.Templates[0].MatchScore > 0.3);

            Assert.NotEmpty(result.Modules);
            Assert.Equal("mod-ocr-lot", result.Modules[0].ModuleId);
            Assert.Contains("Image:Image", result.Modules[0].InputPorts);
            Assert.Contains("Text:String", result.Modules[0].OutputPorts);
            Assert.NotEmpty(result.Summary);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("template-module-recommend", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.True(trace.IsLocalProvider);
            Assert.Equal(3, trace.ToolCalls.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task RecommendAsync_ParameterAndDeviceAdaptationSuggestions_PopulatesChecklistAndOverrides()
    {
        var (service, templateStore, moduleStore, _, env) = await CreateSutAsync();
        try
        {
            await templateStore.CreateAsync(new CreateEngineeringTemplateRequest(
                Id: "tpl-align-measure",
                Name: "视觉定位与尺寸测量标准模板",
                Description: "支持形状匹配定位、机器人抓取引导与卡尺尺寸测量",
                Category: "3C/视觉定位",
                Workflow: new WorkflowDefinition(
                    "wf-align",
                    "Align & Measure",
                    [
                        new NodeDefinition("n1", "ShapeMatch", "模板定位", null, new Dictionary<string, JsonElement>()),
                        new NodeDefinition("n2", "CaliperMeasure", "尺寸测量", null, new Dictionary<string, JsonElement>())
                    ],
                    [new EdgeDefinition("e1", "n1", "pose", "n2", "fixture")]),
                ParametersSchema:
                [
                    new TemplateParameterDefinition("matchScoreMin", "double", JsonSerializer.SerializeToElement(0.8), Required: true, Min: 0.6, Max: 0.99, BindingTarget: "n1.minScore"),
                    new TemplateParameterDefinition("caliperWidthMm", "double", JsonSerializer.SerializeToElement(12.5), Required: false, Min: 1.0, Max: 100.0, BindingTarget: "n2.width")
                ],
                DeviceSlots:
                [
                    new TemplateDeviceSlot("cam-main", "Camera", "CAM_DEFAULT", "n1.cameraId", Required: true),
                    new TemplateDeviceSlot("robot-1", "Robot", null, "n1.robotId", Required: true)
                ],
                EnvironmentRequirements: new TemplateEnvironmentRequirements(MinCameras: 1, MinLights: 0, MinRobots: 1)),
                "seed-user");

            await moduleStore.CreateAsync(
                id: "mod-shape-align",
                name: "形状定位引导模块",
                description: "模板匹配定位与坐标输出",
                workflow: new WorkflowDefinition(
                    "wf-mod-align",
                    "Align Module",
                    [new NodeDefinition("a1", "ShapeMatch", "定位", null, new Dictionary<string, JsonElement>())],
                    []),
                inputs: [new WorkflowModulePort("Image", VisionDataType.Image, true, "a1", "image")],
                outputs: [new WorkflowModulePort("Pose", VisionDataType.Pose2D, true, "a1", "pose")],
                parameters:
                [
                    new WorkflowModuleParameter("angleRangeDeg", "角度搜索范围", "double", JsonSerializer.SerializeToElement(30.0), "a1", "angleRange", Min: 0, Max: 180, Unit: "deg")
                ],
                note: "v1",
                ct: CancellationToken.None);

            var result = await service.RecommendAsync(
                new TemplateRecommendRequest(
                    Requirement: "需要视觉定位引导机器人抓取并做尺寸测量",
                    MaxResults: 5,
                    UseAiNarrative: true),
                CreateEngineerPrincipal("bob"));

            Assert.Single(result.Templates);
            var tpl = result.Templates[0];
            Assert.Contains(tpl.ParameterAdaptations, x => x.Contains("matchScoreMin") && x.Contains("必填/需确认"));
            Assert.Contains(tpl.ParameterAdaptations, x => x.Contains("caliperWidthMm") && x.Contains("12.5"));
            Assert.Contains(tpl.DeviceSlotOverrides, x => x.Contains("cam-main") && x.Contains("DeviceOverrideEntry"));
            Assert.Contains(tpl.DeviceSlotOverrides, x => x.Contains("robot-1") && x.Contains("未绑定"));
            Assert.Contains(tpl.DeviceSlotOverrides, x => x.Contains("相机>=1") && x.Contains("机器人>=1"));

            Assert.Single(result.Modules);
            Assert.Contains(result.Modules[0].ParameterAdaptations, x => x.Contains("angleRangeDeg") && x.Contains("deg"));

            Assert.NotEmpty(result.AdaptationChecklist);
            Assert.Contains(result.AdaptationChecklist, x => x.Contains("[模板:tpl-align-measure]"));
            Assert.Contains(result.AdaptationChecklist, x => x.Contains("[模块:mod-shape-align]"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task RecommendAsync_EmptyRequirement_ThrowsValidationException()
    {
        var (service, _, _, _, env) = await CreateSutAsync();
        try
        {
            await Assert.ThrowsAsync<ApiValidationException>(() =>
                service.RecommendAsync(new TemplateRecommendRequest("   ")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }
}
