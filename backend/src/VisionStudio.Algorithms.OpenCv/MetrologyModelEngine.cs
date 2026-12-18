using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

/// <summary>
/// 综合计量模型。把“输入特征 → 预处理 → 基准 → 坐标系 → 构造 → 尺寸 → 公差 → 输出”
/// 拆成显式步骤，而不是塞进一个无法单步复查的参数对象。
/// <para>
/// 几何口径是工件平面：圆柱度、平面度和全跳动给出平面投影值，并标明
/// <c>spatialScope=planar-projection</c>。这不能替代三坐标的三维评定。
/// 计算完成（<c>computed</c>）和放行合格（<c>qualityPassed</c>）分开；
/// 超差、不稳定或保护带不定时仍保留实测值。
/// </para>
/// </summary>
public static partial class MetrologyModelEngine
{
    public const string AlgorithmVersion = "metrology-model-1";
    public const int SchemaVersion = 1;

    public static readonly string[] StepIds =
    [
        "input-features", "feature-preprocess", "datum-establish", "coordinate-transform",
        "geometry-construct", "dimension-compute", "tolerance-evaluate", "result-output"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        WriteIndented = false
    };

    public static MetrologyEvaluationReport Evaluate(MetrologyEvaluationRequest request)
    {
        var issues = new List<MetrologyIssue>();
        if (string.IsNullOrWhiteSpace(request.ModelJson))
        {
            issues.Add(Issue("missing-model", "error", "计量模型 JSON 为空。", "model"));
            return Finish(request, null, [], issues, null, null, null);
        }

        ModelDoc model;
        try
        {
            model = ParseModel(ParseElement(request.ModelJson));
        }
        catch (JsonException ex)
        {
            issues.Add(Issue("schema-unsupported", "error", "计量模型 JSON 无法解析：" + ex.Message, "model"));
            return Finish(request, null, [], issues, null, null, null);
        }

        if (model.SchemaVersion != SchemaVersion)
        {
            issues.Add(Issue("schema-unsupported", "error",
                $"schemaVersion {model.SchemaVersion} 不受支持，当前只接受 {SchemaVersion}。", "schemaVersion"));
            return Finish(request, model, [], issues, null, null, null);
        }

        if (request.Require3D)
        {
            issues.Add(Issue("3d-chain-required", "error",
                "require3D 需要接入点云/3D 标定链路；当前 measure.metrologyModel 只支持二维平面投影计量，拒绝以平面结果冒充三维结果。",
                "model"));
            return Finish(request, model, [], issues, null, null, null);
        }

        var payload = ParsePayload(request.FeaturesJson, issues);
        var instances = ResolveInstances(model, payload, issues);
        var cache = ParseCache(request.CacheJson);
        var outcomes = new List<InstanceOutcome>(instances.Count);
        foreach (var instance in instances)
        {
            if (instance.Missing)
            {
                outcomes.Add(MissingInstance(model, instance));
                if (model.MissingInstance == "fail")
                    issues.Add(Issue("missing-instance", "error", $"实例 {instance.InstanceId} 没有测量特征。", instance.InstanceId));
                continue;
            }

            outcomes.Add(EvaluateInstance(request, model, instance, cache, issues));
        }

        var compatibility = CompareVersions(model, request.PreviousModelJson, issues);
        var spc = ComputeSpc(model, outcomes, request.HistoryJson, issues);
        var replay = CompareGolden(outcomes, request.GoldenJson, issues);
        return Finish(request, model, outcomes, issues, compatibility, spc, replay);
    }

    private static InstanceOutcome EvaluateInstance(
        MetrologyEvaluationRequest request, ModelDoc model, InstanceSpec instance,
        CacheDoc cache, List<MetrologyIssue> issues)
    {
        var outcome = new InstanceOutcome
        {
            InstanceId = instance.InstanceId,
            BatchId = instance.BatchId,
            CameraId = instance.CameraId,
            StationId = instance.StationId,
            PartId = instance.PartId ?? model.PartId,
            Operator = instance.Operator
        };
        var local = new List<MetrologyIssue>();
        var features = MergeFeatures(model, instance, local);
        outcome.Steps.Add(Step("input-features", features.Count == 0 ? "failed" : "ok",
            features.Count == 0 ? "没有输入特征。" : $"特征 {features.Count} 个。"));

        var checkOnly = string.Equals(request.Mode, "check", StringComparison.OrdinalIgnoreCase);
        ValidateFeatures(model, outcome, features, request, checkOnly, local);
        var preprocessFailed = local.Exists(issue => issue.Severity == "error"
            && issue.Code is "nan-or-infinite" or "unit-mismatch" or "frame-mismatch" or "part-mismatch"
                or "handedness-mismatch" or "duplicate-feature" or "quality-gate-failed"
                or "insufficient-support" or "unstable-datum");
        outcome.Steps.Add(Step("feature-preprocess", preprocessFailed ? "failed" : "ok",
            preprocessFailed ? "特征校验未通过。" : "坐标系、单位和数值已检查。"));

        var graph = BuildGraph(model, features, local);
        outcome.Graph = graph;
        var dirty = DirtySet(graph, request.ChangedFeatureIds);
        var cached = cache.Instances.TryGetValue(instance.InstanceId, out var bucket) ? bucket : null;

        if (!checkOnly)
            ConstructFeatures(model, features, graph, dirty, cached, local);
        outcome.Steps.Add(Step("geometry-construct",
            local.Exists(issue => issue.Code is "cycle-dependency" or "construction-failed" or "disconnected-input") ? "failed" : checkOnly ? "skipped" : "ok",
            checkOnly ? "静态检查不构造几何。" : "派生特征已按依赖顺序构造。"));

        FramePose? frame;
        Dictionary<string, object?> datumDiag;
        string datumStatus;
        List<string> remaining;
        if (checkOnly)
        {
            frame = null;
            datumDiag = new Dictionary<string, object?>();
            datumStatus = graph.DatumOrder.Count == 0 ? "unconstrained" : "not-evaluated";
            remaining = ["tx", "ty", "theta"];
        }
        else
        {
            frame = EstablishDatums(model, features, request, local, out datumDiag, out datumStatus, out remaining);
            if (frame is not null) AlignConstructedFrames(model, features, frame);
        }
        outcome.DatumDiagnostics = datumDiag;
        outcome.DatumStatus = datumStatus;
        outcome.Remaining = remaining.Count;
        outcome.RemainingNames = remaining.ToArray();
        outcome.Frame = frame;
        outcome.Steps.Add(Step("datum-establish",
            datumStatus is "unstable" or "over-constrained" ? "failed" : "ok", datumStatus));
        outcome.Steps.Add(Step("coordinate-transform",
            checkOnly ? "skipped" : frame is null ? "failed" : "ok",
            checkOnly ? "静态检查不建立坐标系。" : frame is null ? "没有可用的基准坐标系。" : "已建立平面基准坐标系。"));

        var items = new List<MetrologyItemResult>(model.Items.Count);
        if (!checkOnly)
        {
            foreach (var definition in model.Items)
            {
                MetrologyItemResult result;
                if (cached is not null && !dirty.Contains("item:" + definition.Name)
                    && cached.Items.TryGetValue(definition.Name, out var previous))
                    result = MarkReused(previous);
                else
                    result = EvaluateItem(request, model, features, frame, datumStatus, remaining, definition, local);
                items.Add(result with { InstanceId = instance.InstanceId });
            }
        }
        outcome.Items = items;
        outcome.Steps.Add(Step("dimension-compute", checkOnly ? "skipped" : "ok",
            checkOnly ? "静态检查不计算尺寸。" : $"尺寸项 {items.Count} 个。"));
        outcome.Steps.Add(Step("tolerance-evaluate", checkOnly ? "skipped" : "ok",
            checkOnly ? "静态检查不判定公差。" : "已分开写入计算状态和合格状态。"));
        outcome.Features = features.Values.OrderBy(feature => feature.Id, StringComparer.Ordinal).ToList();
        outcome.Status = InstanceStatus(items, local, checkOnly);
        outcome.Steps.Add(Step("result-output", "ok", outcome.Status));
        foreach (var issue in local)
            issues.Add(issue with { Subject = issue.Subject is null ? instance.InstanceId : instance.InstanceId + ":" + issue.Subject });
        return outcome;
    }

    private static MetrologyEvaluationReport Finish(
        MetrologyEvaluationRequest request, ModelDoc? model, List<InstanceOutcome> outcomes,
        List<MetrologyIssue> issues, MetrologyCompatibilityReport? compatibility,
        MetrologySpcReport? spc, MetrologyReplayReport? replay)
    {
        var items = outcomes.SelectMany(outcome => outcome.Items).ToArray();
        var errors = issues.Where(issue => issue.Severity == "error").Select(issue => issue.Code).Distinct(StringComparer.Ordinal).ToArray();
        var checkOnly = string.Equals(request.Mode, "check", StringComparison.OrdinalIgnoreCase);
        var computed = !checkOnly && items.Length > 0 && items.All(item => item.Computed);
        var anyComputed = items.Any(item => item.Computed);
        var quality = OverallQuality(items, errors, checkOnly, anyComputed);
        var primary = outcomes.FirstOrDefault(outcome => outcome.Frame is not null) ?? outcomes.FirstOrDefault();
        var frame = primary?.Frame;
        var coordinate = frame is null || model is null ? null : new Dictionary<string, object?>
        {
            ["frameId"] = model.FrameId,
            ["unit"] = model.Unit,
            ["handedness"] = model.Handedness,
            ["originX"] = Round(frame.OriginX),
            ["originY"] = Round(frame.OriginY),
            ["angleDeg"] = Round(frame.AngleDeg),
            ["fullyConstrained"] = primary!.Remaining == 0 && primary.DatumStatus == "fully-constrained",
            ["spatialScope"] = "planar"
        };
        var datumDiagnostics = primary?.DatumDiagnostics ?? new Dictionary<string, object?>
        {
            ["datumStatus"] = primary?.DatumStatus ?? "unconstrained",
            ["remainingDegreesOfFreedom"] = primary?.Remaining ?? 3,
            ["remaining"] = primary?.RemainingNames ?? ["tx", "ty", "theta"]
        };
        if (!datumDiagnostics.ContainsKey("datumStatus"))
            datumDiagnostics["datumStatus"] = primary?.DatumStatus ?? "unconstrained";

        var steps = outcomes.FirstOrDefault()?.Steps ?? StepIds.Select(id => Step(id, "skipped", "模型未执行。")).ToList();
        var graph = outcomes.Select(outcome => outcome.Graph).FirstOrDefault();
        var cache = BuildCache(outcomes);
        // 投影口径必须随结果落盘：下游不能把平面投影值当作三坐标（CMM）三维计量。
        var assumptions = new Dictionary<string, object?>
        {
            ["projectionAssumption"] = "2d-planar-projection",
            ["spatialScope"] = "planar-projection",
            ["cmmEquivalent"] = false,
            ["threeDSupported"] = false,
            ["threeDChainRequired"] = new[] { "pointCloud", "3dCalibration" },
            ["require3D"] = request.Require3D,
            ["note"] = "All dimensions, datums and GD&T values are evaluated on the 2D image plane. Cylindricity, flatness and total runout are planar projections and do not replace a CMM report."
        };
        var document = new Dictionary<string, object?>
        {
            ["schemaVersion"] = SchemaVersion,
            ["modelId"] = model?.ModelId ?? "",
            ["modelVersion"] = model?.ModelVersion ?? "",
            ["partId"] = model?.PartId,
            ["calibrationVersion"] = model?.CalibrationVersion,
            ["algorithmVersion"] = model?.AlgorithmVersion ?? AlgorithmVersion,
            ["executedAlgorithmVersion"] = AlgorithmVersion,
            ["createdAt"] = model?.CreatedAt,
            ["updatedAt"] = model?.UpdatedAt,
            ["author"] = model?.Author,
            ["computed"] = computed,
            ["qualityPassed"] = quality.Passed,
            ["overallStatus"] = quality.Status,
            ["datumStatus"] = primary?.DatumStatus ?? "unconstrained",
            ["remainingDegreesOfFreedom"] = primary?.Remaining ?? 3,
            ["coordinateFrame"] = coordinate,
            ["items"] = items,
            ["instances"] = outcomes.Select(InstanceDocument).ToArray(),
            ["steps"] = steps,
            ["issues"] = issues,
            ["errorCodes"] = errors,
            ["graph"] = graph,
            ["compatibility"] = compatibility,
            ["spc"] = spc,
            ["replay"] = replay,
            ["spatialScope"] = "planar",
            ["dimensionalScope"] = "2d-planar-projection",
            ["projectionAssumption"] = "2d-planar-projection",
            ["cmmEquivalent"] = false,
            ["threeDSupported"] = false,
            ["threeDChainRequired"] = new[] { "pointCloud", "3dCalibration" },
            ["assumptions"] = assumptions
        };

        var reportJson = JsonSerializer.Serialize(document, JsonOptions);
        return new MetrologyEvaluationReport
        {
            Computed = computed,
            QualityPassed = quality.Passed,
            OverallStatus = quality.Status,
            DatumStatus = primary?.DatumStatus ?? "unconstrained",
            RemainingDegreesOfFreedom = primary?.Remaining ?? 3,
            ModelValid = errors.Length == 0,
            ReportJson = reportJson,
            ItemsJson = JsonSerializer.Serialize(items, JsonOptions),
            CoordinateFrameJson = JsonSerializer.Serialize(coordinate, JsonOptions),
            DatumDiagnosticsJson = JsonSerializer.Serialize(datumDiagnostics, JsonOptions),
            DiagnosticsJson = JsonSerializer.Serialize(new
            {
                steps, issues, errorCodes = errors, graph, compatibility, replay,
                spatialScope = "planar",
                dimensionalScope = "2d-planar-projection",
                projectionAssumption = "2d-planar-projection",
                cmmEquivalent = false,
                threeDSupported = false,
                threeDChainRequired = new[] { "pointCloud", "3dCalibration" },
                assumptions
            }, JsonOptions),
            AssumptionsJson = JsonSerializer.Serialize(assumptions, JsonOptions),
            SpcJson = JsonSerializer.Serialize(spc, JsonOptions),
            CacheJson = JsonSerializer.Serialize(cache, JsonOptions),
            Items = items,
            Issues = issues,
            InstanceCount = outcomes.Count,
            Overlays = BuildOverlays(outcomes)
        };
    }

    private static (bool? Passed, string Status) OverallQuality(
        IReadOnlyList<MetrologyItemResult> items, IReadOnlyList<string> errors, bool checkOnly, bool anyComputed)
    {
        if (checkOnly) return (null, errors.Count == 0 ? "not-evaluated" : "invalid-input");
        if (errors.Contains("schema-unsupported") || errors.Contains("missing-model")) return (false, "invalid-input");
        if (items.Count == 0) return (null, errors.Count == 0 ? "not-evaluated" : "invalid-input");
        if (items.Any(item => item.EvaluationState == "invalid-input") || errors.Contains("missing-instance"))
            return (false, "invalid-input");
        if (items.Any(item => item.QualityPassed == false || item.EvaluationState is "out-of-tolerance" or "unstable-fit"))
            return (false, "fail");
        if (items.Any(item => item.GuardBandResult == "Indeterminate")) return (null, "indeterminate");
        if (items.All(item => item.QualityPassed == true)) return (true, "pass");
        if (anyComputed) return (null, "partial");
        return (null, "not-evaluated");
    }

    private static string InstanceStatus(IReadOnlyList<MetrologyItemResult> items, List<MetrologyIssue> local, bool checkOnly)
    {
        if (checkOnly) return local.Exists(issue => issue.Severity == "error") ? "invalid-input" : "not-evaluated";
        if (items.Count == 0) return "not-evaluated";
        if (items.Any(item => item.EvaluationState == "invalid-input")) return "invalid-input";
        if (items.Any(item => item.QualityPassed == false)) return "fail";
        if (items.Any(item => item.GuardBandResult == "Indeterminate")) return "indeterminate";
        if (items.All(item => item.QualityPassed == true)) return "pass";
        if (items.Any(item => item.Computed)) return "partial";
        return "not-evaluated";
    }

    private static Dictionary<string, object?> InstanceDocument(InstanceOutcome outcome) => new()
    {
        ["instanceId"] = outcome.InstanceId,
        ["batchId"] = outcome.BatchId,
        ["cameraId"] = outcome.CameraId,
        ["stationId"] = outcome.StationId,
        ["partId"] = outcome.PartId,
        ["operator"] = outcome.Operator,
        ["status"] = outcome.Status,
        ["datumStatus"] = outcome.DatumStatus,
        ["remainingDegreesOfFreedom"] = outcome.Remaining,
        ["items"] = outcome.Items,
        ["features"] = outcome.Features.Select(FeatureDocument).ToArray()
    };

    private static Dictionary<string, object?> FeatureDocument(Feature feature) => new()
    {
        ["id"] = feature.Id,
        ["kind"] = feature.Kind,
        ["frameId"] = feature.FrameId,
        ["unit"] = feature.Unit,
        ["sourceNodeId"] = feature.SourceNodeId,
        ["derived"] = feature.Derived,
        ["sourceFeatures"] = feature.SourceIds,
        ["x"] = feature.X,
        ["y"] = feature.Y,
        ["x2"] = feature.X2,
        ["y2"] = feature.Y2,
        ["radius"] = feature.Radius,
        ["value"] = feature.Value
    };

    private static Dictionary<string, object?> Step(string id, string status, string detail) => new()
    {
        ["id"] = id,
        ["label"] = id switch
        {
            "input-features" => "输入特征",
            "feature-preprocess" => "特征预处理",
            "datum-establish" => "基准建立",
            "coordinate-transform" => "坐标系转换",
            "geometry-construct" => "几何构造",
            "dimension-compute" => "尺寸计算",
            "tolerance-evaluate" => "公差判定",
            _ => "结果输出"
        },
        ["status"] = status,
        ["detail"] = detail
    };

    private static MetrologyIssue Issue(string code, string severity, string message, string? subject) =>
        new(code, severity, message, subject);

    internal static double Round(double value) => Math.Round(value, 9, MidpointRounding.AwayFromZero);

    private static JsonElement ParseElement(string json)
    {
        var element = JsonSerializer.Deserialize<JsonElement>(QuoteNamedNumbers(json), JsonOptions);
        return element.ValueKind == JsonValueKind.String
            ? ParseElement(element.GetString() ?? "null")
            : element;
    }

    /// <summary>System.Text.Json 读到 JsonElement 时不承认裸 NaN。先把值位置上的 NaN / Infinity 收成字符串，再由数值读取识别。</summary>
    private static string QuoteNamedNumbers(string json)
    {
        var builder = new StringBuilder(json.Length);
        var inString = false;
        var escaped = false;
        for (var index = 0; index < json.Length; index++)
        {
            var character = json[index];
            if (inString)
            {
                builder.Append(character);
                if (escaped) escaped = false;
                else if (character == '\\') escaped = true;
                else if (character == '"') inString = false;
                continue;
            }
            if (character == '"')
            {
                inString = true;
                builder.Append(character);
                continue;
            }
            var token = character switch
            {
                'N' when StartsToken(json, index, "NaN") => "NaN",
                'I' when StartsToken(json, index, "Infinity") => "Infinity",
                '-' when StartsToken(json, index, "-Infinity") => "-Infinity",
                _ => null
            };
            if (token is null)
            {
                builder.Append(character);
                continue;
            }
            builder.Append('"').Append(token).Append('"');
            index += token.Length - 1;
        }
        return builder.ToString();
    }

    private static bool StartsToken(string json, int index, string token) =>
        index + token.Length <= json.Length
        && string.CompareOrdinal(json, index, token, 0, token.Length) == 0
        && (index + token.Length == json.Length || !char.IsLetterOrDigit(json[index + token.Length]));
}

public sealed class MetrologyEvaluationRequest
{
    public string ModelJson { get; init; } = "";
    public string? FeaturesJson { get; init; }
    public string? CacheJson { get; init; }
    public string? HistoryJson { get; init; }
    public string? PreviousModelJson { get; init; }
    public string? GoldenJson { get; init; }
    public string Mode { get; init; } = "evaluate";
    public string Propagation { get; init; } = "gum";
    public int MonteCarloSamples { get; init; } = 200;
    public double CoverageFactor { get; init; } = 2;
    public double ConfidenceLevel { get; init; } = 0.95;
    public bool GuardBand { get; init; } = true;
    public bool RequireFullyConstrained { get; init; } = true;
    public bool RequireQualityGate { get; init; } = true;
    public double MaxFitError { get; init; }
    public double MinSupportLength { get; init; }
    public bool Require3D { get; init; }
    public IReadOnlyList<string>? ChangedFeatureIds { get; init; }
}

public sealed class MetrologyEvaluationReport
{
    public bool Computed { get; init; }
    public bool? QualityPassed { get; init; }
    public string OverallStatus { get; init; } = "not-evaluated";
    public string DatumStatus { get; init; } = "unconstrained";
    public int RemainingDegreesOfFreedom { get; init; } = 3;
    public bool ModelValid { get; init; }
    public string ReportJson { get; init; } = "{}";
    public string AssumptionsJson { get; init; } = "{}";
    public string ItemsJson { get; init; } = "[]";
    public string CoordinateFrameJson { get; init; } = "null";
    public string DatumDiagnosticsJson { get; init; } = "{}";
    public string DiagnosticsJson { get; init; } = "{}";
    public string SpcJson { get; init; } = "{}";
    public string CacheJson { get; init; } = "{}";
    public IReadOnlyList<MetrologyItemResult> Items { get; init; } = [];
    public IReadOnlyList<MetrologyIssue> Issues { get; init; } = [];
    public int InstanceCount { get; init; }
    public IReadOnlyList<VisionOverlay> Overlays { get; init; } = [];
}

public sealed record MetrologyIssue(string Code, string Severity, string Message, string? Subject);

public sealed record MetrologyItemResult
{
    public string Name { get; init; } = "";
    public string? InstanceId { get; init; }
    public string ToleranceType { get; init; } = "";
    public double? Nominal { get; init; }
    public double? Measured { get; init; }
    public double? Deviation { get; init; }
    public double? LowerTolerance { get; init; }
    public double? UpperTolerance { get; init; }
    public string EvaluationState { get; init; } = "not-evaluated";
    public bool? Pass { get; init; }
    public string? Reason { get; init; }
    public bool Computed { get; init; }
    public bool? QualityPassed { get; init; }
    public double? Uncertainty { get; init; }
    public double? ExpandedUncertainty { get; init; }
    public double? ConfidenceLevel { get; init; }
    public double? CoverageFactor { get; init; }
    public string GuardBandResult { get; init; } = "NotEvaluated";
    public string Status { get; init; } = "not-evaluated";
    public IReadOnlyList<string> SourceFeatures { get; init; } = [];
    public Dictionary<string, object?> Diagnostics { get; init; } = new();
}

public sealed record MetrologyCompatibilityReport(
    bool CompatibleWorkflow, bool RequiresRecalibration, bool ChangesHistoricalResults,
    bool RequiresRegression, IReadOnlyList<string> Reasons);

public sealed record MetrologySpcReport(IReadOnlyList<MetrologySpcItem> Items);

public sealed record MetrologySpcItem(
    string Name, int Count, double? Mean, double? StdDev, double? Cp, double? Cpk, double? Pp, double? Ppk,
    double? Trend, string? Note, IReadOnlyList<string> Warnings, IReadOnlyList<MetrologySpcSample> Samples);

public sealed record MetrologySpcSample(
    string Name, double Measured, string? BatchId, string? Timestamp, string? StationId, string? Operator,
    string? AlgorithmVersion, string? CalibrationVersion, bool? Pass);

public sealed record MetrologyReplayReport(bool? Passed, int Compared, int Mismatched, IReadOnlyList<string> Mismatches);
