using System.Globalization;
using System.Text.Json;

namespace VisionStudio.Algorithms;

public static partial class MetrologyModelEngine
{
    private sealed class Feature
    {
        public string Id = "";
        public string Kind = "";
        public string? FrameId;
        public string? FrameFamily;
        public string? Unit;
        public double? Scale;
        public string? TransformVersion;
        public string? SourceNodeId;
        public string? PartId;
        public string? Handedness;
        public bool? QualityPassed;
        public double? FitError;
        public double? Uncertainty;
        public double? SupportLength;
        public int? SampleCount;
        public double? X;
        public double? Y;
        public double? X2;
        public double? Y2;
        public double? Radius;
        public double? AngleDeg;
        public double? Value;
        public double[]? Samples;
        public List<string> SourceIds = [];
        public bool Derived;
        public bool Blocked;
        public bool Unstable;
        public Feature Clone()
        {
            var copy = (Feature)MemberwiseClone();
            copy.SourceIds = [.. SourceIds];
            copy.Samples = Samples?.ToArray();
            return copy;
        }
    }

    private sealed class DatumDef
    {
        public string Id = "";
        public string Priority = "A";
        public string Kind = "";
        public string FeatureId = "";
        public string? ConstraintDirection;
        public bool FlipAxis;
    }

    private sealed class ConstructDef
    {
        public string Id = "";
        public string Op = "";
        public string? A;
        public string? B;
        public double? Distance;
    }

    private sealed class ItemDef
    {
        public string Name = "";
        public string Kind = "";
        public string? FeatureId;
        public string? FeatureBId;
        public double? Nominal;
        public double? LowerTolerance;
        public double? UpperTolerance;
        public string[] DatumIds = [];
        public string? Zone;
        public double? BasicX;
        public double? BasicY;
        public double? CalibrationError;
        public double? TransformError;
        public double? ComputationError;
        public string? Mode;
    }

    private sealed class InstanceDef
    {
        public string InstanceId = "";
        public string? BatchId;
        public string? CameraId;
        public string? StationId;
        public string? PartId;
        public string? Operator;
    }

    private sealed class InstanceSpec
    {
        public string InstanceId = "1";
        public string? BatchId;
        public string? CameraId;
        public string? StationId;
        public string? PartId;
        public string? Operator;
        public List<Feature> Features = [];
        public bool Missing;
    }

    private sealed class ModelDoc
    {
        public int SchemaVersion = 1;
        public string ModelId = "";
        public string ModelVersion = "";
        public string? CalibrationVersion;
        public string? AlgorithmVersion;
        public string? CreatedAt;
        public string? UpdatedAt;
        public string? Author;
        public string Unit = "mm";
        public string FrameId = "part";
        public string FrameFamily = "part";
        public string Handedness = "right";
        public string? PartId;
        public string InstanceMatch = "byName";
        public string MissingInstance = "fail";
        public List<Feature> Features = [];
        public List<DatumDef> Datums = [];
        public List<ConstructDef> Constructions = [];
        public List<ItemDef> Items = [];
        public List<InstanceDef> Instances = [];
    }

    private sealed class FramePose
    {
        public double OriginX;
        public double OriginY;
        public double AngleDeg;
        public bool HasOrigin;
        public bool HasAngle;
        public bool OverConstrained;
        public HashSet<string> Free = new(StringComparer.Ordinal) { "tx", "ty", "theta" };
        public List<Dictionary<string, object?>> Datums = [];
    }

    private sealed class GraphDoc
    {
        public List<string> Order = [];
        public List<string> Cycles = [];
        public List<string> Unreachable = [];
        public List<Dictionary<string, string>> Edges = [];
        public List<string> DatumOrder = [];
    }

    private sealed class InstanceOutcome
    {
        public string InstanceId = "1";
        public string? BatchId;
        public string? CameraId;
        public string? StationId;
        public string? PartId;
        public string? Operator;
        public string Status = "not-evaluated";
        public string DatumStatus = "unconstrained";
        public int Remaining = 3;
        public string[] RemainingNames = ["tx", "ty", "theta"];
        public FramePose? Frame;
        public List<MetrologyItemResult> Items = [];
        public Dictionary<string, object?> DatumDiagnostics = new();
        public List<Feature> Features = [];
        public GraphDoc? Graph;
        public List<Dictionary<string, object?>> Steps = [];
    }

    private sealed class CacheDoc
    {
        public Dictionary<string, CacheBucket> Instances = new(StringComparer.Ordinal);
    }

    private sealed class CacheBucket
    {
        public Dictionary<string, Feature> Features = new(StringComparer.Ordinal);
        public Dictionary<string, MetrologyItemResult> Items = new(StringComparer.Ordinal);
    }

    private sealed class Payload
    {
        public List<Feature>? Features;
        public List<InstanceSpec>? Instances;
    }

    private static ModelDoc ParseModel(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("计量模型必须是 JSON 对象。");
        var model = new ModelDoc
        {
            SchemaVersion = Int(root, "schemaVersion") ?? SchemaVersion,
            ModelId = Text(root, "modelId"),
            ModelVersion = Text(root, "modelVersion"),
            CalibrationVersion = OptionalText(root, "calibrationVersion"),
            AlgorithmVersion = OptionalText(root, "algorithmVersion"),
            CreatedAt = OptionalText(root, "createdAt"),
            UpdatedAt = OptionalText(root, "updatedAt"),
            Author = OptionalText(root, "author"),
            Unit = Text(root, "unit", "mm"),
            FrameId = Text(root, "frameId", "part"),
            FrameFamily = Text(root, "frameFamily", "part"),
            Handedness = Text(root, "handedness", "right"),
            PartId = OptionalText(root, "partId"),
            InstanceMatch = Text(root, "instanceMatch", "byName"),
            MissingInstance = Text(root, "missingInstance", "fail")
        };
        model.Features = Array(root, "features").Select(ParseFeature).ToList();
        model.Datums = Array(root, "datums").Select(ParseDatum).ToList();
        model.Constructions = Array(root, "constructions").Select(ParseConstruction).ToList();
        model.Items = Array(root, "items").Select(ParseItem).ToList();
        model.Instances = Array(root, "instances").Select(element => new InstanceDef
        {
            InstanceId = Text(element, "instanceId", Text(element, "id")),
            BatchId = OptionalText(element, "batchId"),
            CameraId = OptionalText(element, "cameraId"),
            StationId = OptionalText(element, "stationId"),
            PartId = OptionalText(element, "partId"),
            Operator = OptionalText(element, "operator")
        }).Where(instance => instance.InstanceId.Length > 0).ToList();
        return model;
    }

    private static Payload ParsePayload(string? json, List<MetrologyIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Payload();
        try
        {
            var root = ParseElement(json);
            if (root.ValueKind == JsonValueKind.Array)
                return new Payload { Features = root.EnumerateArray().Select(ParseFeature).ToList() };
            if (root.ValueKind != JsonValueKind.Object) return new Payload();
            return new Payload
            {
                Features = Array(root, "features").Select(ParseFeature).ToList(),
                Instances = Array(root, "instances").Select(ParseInstance).ToList()
            };
        }
        catch (JsonException ex)
        {
            issues.Add(new MetrologyIssue("invalid-input", "error", "测量特征 JSON 无法解析：" + ex.Message, "features"));
            return new Payload();
        }
    }

    private static InstanceSpec ParseInstance(JsonElement element) => new()
    {
        InstanceId = Text(element, "instanceId", Text(element, "id", "1")),
        BatchId = OptionalText(element, "batchId"),
        CameraId = OptionalText(element, "cameraId"),
        StationId = OptionalText(element, "stationId"),
        PartId = OptionalText(element, "partId"),
        Operator = OptionalText(element, "operator"),
        Features = Array(element, "features").Select(ParseFeature).ToList()
    };

    private static Feature ParseFeature(JsonElement element)
    {
        var feature = new Feature
        {
            Id = Text(element, "id", Text(element, "name")),
            Kind = Text(element, "kind", Text(element, "type")).ToLowerInvariant(),
            FrameId = OptionalText(element, "frameId"),
            FrameFamily = OptionalText(element, "frameFamily"),
            Unit = OptionalText(element, "unit"),
            Scale = Num(element, "scale"),
            TransformVersion = OptionalText(element, "transformVersion"),
            SourceNodeId = OptionalText(element, "sourceNodeId"),
            PartId = OptionalText(element, "partId"),
            Handedness = OptionalText(element, "handedness"),
            QualityPassed = Bool(element, "qualityPassed"),
            FitError = Num(element, "fitError"),
            Uncertainty = Num(element, "uncertainty"),
            SupportLength = Num(element, "supportLength"),
            SampleCount = Int(element, "sampleCount"),
            X = Num(element, "x"),
            Y = Num(element, "y"),
            X2 = Num(element, "x2"),
            Y2 = Num(element, "y2"),
            Radius = Num(element, "radius"),
            AngleDeg = Num(element, "angleDeg"),
            Value = Num(element, "value") ?? Num(element, "measured")
        };
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("samples", out var samples) && samples.ValueKind == JsonValueKind.Array)
            feature.Samples = samples.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.Number ? value.GetDouble() : double.NaN).ToArray();
        if (feature.Kind is "edge" or "segment") feature.Kind = "line";
        return feature;
    }

    private static DatumDef ParseDatum(JsonElement element) => new()
    {
        Id = Text(element, "id", Text(element, "name")),
        Priority = Text(element, "priority", Text(element, "id", "A")).ToUpperInvariant(),
        Kind = Text(element, "kind", Text(element, "type")).ToLowerInvariant(),
        FeatureId = Text(element, "featureId"),
        ConstraintDirection = OptionalText(element, "constraintDirection"),
        FlipAxis = Bool(element, "flipAxis") == true
    };

    private static ConstructDef ParseConstruction(JsonElement element) => new()
    {
        Id = Text(element, "id"),
        Op = Text(element, "op", Text(element, "kind")).ToLowerInvariant(),
        A = OptionalText(element, "a") ?? OptionalText(element, "featureA"),
        B = OptionalText(element, "b") ?? OptionalText(element, "featureB"),
        Distance = Num(element, "distance")
    };

    private static ItemDef ParseItem(JsonElement element) => new()
    {
        Name = Text(element, "name", Text(element, "id")),
        Kind = Text(element, "kind", Text(element, "type", "bilateral")).ToLowerInvariant(),
        FeatureId = OptionalText(element, "featureId"),
        FeatureBId = OptionalText(element, "featureBId"),
        Nominal = Num(element, "nominal"),
        LowerTolerance = Num(element, "lowerTolerance"),
        UpperTolerance = Num(element, "upperTolerance"),
        DatumIds = element.ValueKind == JsonValueKind.Object && element.TryGetProperty("datumIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Select(id => id.GetString() ?? "").Where(id => id.Length > 0).ToArray() : [],
        Zone = OptionalText(element, "zone"),
        BasicX = Num(element, "basicX"),
        BasicY = Num(element, "basicY"),
        CalibrationError = Num(element, "calibrationError"),
        TransformError = Num(element, "transformError"),
        ComputationError = Num(element, "computationError"),
        Mode = OptionalText(element, "mode")
    };

    private static List<InstanceSpec> ResolveInstances(ModelDoc model, Payload payload, List<MetrologyIssue> issues)
    {
        var incoming = payload.Instances ?? [];
        if (model.Instances.Count == 0 && incoming.Count == 0)
        {
            return [new InstanceSpec
            {
                InstanceId = "1",
                PartId = model.PartId,
                Features = payload.Features ?? []
            }];
        }

        if (model.Instances.Count == 0) return incoming;
        var byId = incoming.ToDictionary(instance => instance.InstanceId, StringComparer.Ordinal);
        var resolved = new List<InstanceSpec>();
        foreach (var expected in model.Instances)
        {
            if (byId.TryGetValue(expected.InstanceId, out var found))
            {
                found.BatchId ??= expected.BatchId;
                found.CameraId ??= expected.CameraId;
                found.StationId ??= expected.StationId;
                found.PartId ??= expected.PartId;
                found.Operator ??= expected.Operator;
                resolved.Add(found);
                byId.Remove(expected.InstanceId);
            }
            else if (model.MissingInstance != "skip")
            {
                resolved.Add(new InstanceSpec
                {
                    InstanceId = expected.InstanceId,
                    BatchId = expected.BatchId,
                    CameraId = expected.CameraId,
                    StationId = expected.StationId,
                    PartId = expected.PartId,
                    Operator = expected.Operator,
                    Missing = true
                });
            }
        }
        foreach (var extra in byId.Values) resolved.Add(extra);
        if (resolved.Count == 0)
            issues.Add(new MetrologyIssue("missing-instance", "error", "声明的实例全部缺失。", "instances"));
        return resolved;
    }

    private static InstanceOutcome MissingInstance(ModelDoc model, InstanceSpec instance) => new()
    {
        InstanceId = instance.InstanceId,
        BatchId = instance.BatchId,
        CameraId = instance.CameraId,
        StationId = instance.StationId,
        PartId = instance.PartId ?? model.PartId,
        Operator = instance.Operator,
        Status = model.MissingInstance == "hold" ? "not-evaluated" : "invalid-input",
        Steps = StepIds.Select(id => Step(id, "skipped", "实例缺失。")).ToList()
    };

    private static Dictionary<string, Feature> MergeFeatures(ModelDoc model, InstanceSpec instance, List<MetrologyIssue> issues)
    {
        var map = new Dictionary<string, Feature>(StringComparer.Ordinal);
        foreach (var feature in model.Features.Select(feature => feature.Clone()))
            AddFeature(map, feature, issues);
        var incoming = instance.Features;
        if (string.Equals(model.InstanceMatch, "byIndex", StringComparison.OrdinalIgnoreCase))
        {
            var templates = map.Values.Where(feature => !feature.Derived).ToList();
            for (var index = 0; index < incoming.Count && index < templates.Count; index++)
                Overlay(templates[index], incoming[index]);
        }
        else
        {
            foreach (var feature in incoming)
            {
                if (map.TryGetValue(feature.Id, out var existing)) Overlay(existing, feature);
                else AddFeature(map, feature, issues);
            }
        }
        return map;
    }

    private static void AddFeature(Dictionary<string, Feature> map, Feature feature, List<MetrologyIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(feature.Id))
        {
            issues.Add(new MetrologyIssue("missing-feature", "error", "特征缺少 id。", "(blank)"));
            return;
        }
        if (!map.TryAdd(feature.Id, feature))
            issues.Add(new MetrologyIssue("duplicate-feature", "error", $"特征 {feature.Id} 重复。", feature.Id));
    }

    private static void Overlay(Feature target, Feature incoming)
    {
        if (!string.IsNullOrWhiteSpace(incoming.Kind)) target.Kind = incoming.Kind;
        target.FrameId = incoming.FrameId ?? target.FrameId;
        target.FrameFamily = incoming.FrameFamily ?? target.FrameFamily;
        target.Unit = incoming.Unit ?? target.Unit;
        target.Scale = incoming.Scale ?? target.Scale;
        target.TransformVersion = incoming.TransformVersion ?? target.TransformVersion;
        target.SourceNodeId = incoming.SourceNodeId ?? target.SourceNodeId;
        target.PartId = incoming.PartId ?? target.PartId;
        target.Handedness = incoming.Handedness ?? target.Handedness;
        target.QualityPassed = incoming.QualityPassed ?? target.QualityPassed;
        target.FitError = incoming.FitError ?? target.FitError;
        target.Uncertainty = incoming.Uncertainty ?? target.Uncertainty;
        target.SupportLength = incoming.SupportLength ?? target.SupportLength;
        target.SampleCount = incoming.SampleCount ?? target.SampleCount;
        target.X = incoming.X ?? target.X;
        target.Y = incoming.Y ?? target.Y;
        target.X2 = incoming.X2 ?? target.X2;
        target.Y2 = incoming.Y2 ?? target.Y2;
        target.Radius = incoming.Radius ?? target.Radius;
        target.AngleDeg = incoming.AngleDeg ?? target.AngleDeg;
        target.Value = incoming.Value ?? target.Value;
        target.Samples = incoming.Samples ?? target.Samples;
    }

    private static void ValidateFeatures(
        ModelDoc model, InstanceOutcome outcome, Dictionary<string, Feature> features,
        MetrologyEvaluationRequest request, bool checkOnly, List<MetrologyIssue> issues)
    {
        foreach (var feature in features.Values)
        {
            if (!checkOnly && HasNonFinite(feature))
            {
                feature.Blocked = true;
                issues.Add(new MetrologyIssue("nan-or-infinite", "error", $"特征 {feature.Id} 含有 NaN 或无穷值。", feature.Id));
            }
            if (feature.Unit is { Length: > 0 } unit && !unit.Equals(model.Unit, StringComparison.OrdinalIgnoreCase))
            {
                feature.Blocked = true;
                var mix = IsPixel(unit) != IsPixel(model.Unit) ? "px 与 mm 不能混用。" : "单位不一致。";
                issues.Add(new MetrologyIssue("unit-mismatch", "error", $"特征 {feature.Id} 的单位 {unit} 与模型 {model.Unit} 不一致。{mix}", feature.Id));
            }
            if (feature.FrameId is { Length: > 0 } frame && !frame.Equals(model.FrameId, StringComparison.OrdinalIgnoreCase))
            {
                feature.Blocked = true;
                issues.Add(new MetrologyIssue("frame-mismatch", "error", $"特征 {feature.Id} 的坐标系 {frame} 与模型 {model.FrameId} 不一致。", feature.Id));
            }
            if (feature.FrameFamily is { Length: > 0 } family && !family.Equals(model.FrameFamily, StringComparison.OrdinalIgnoreCase))
            {
                feature.Blocked = true;
                issues.Add(new MetrologyIssue("frame-mismatch", "error",
                    $"特征 {feature.Id} 的坐标系族 {family} 与模型 {model.FrameFamily} 不一致（相机、工件、机械坐标系不能混用）。", feature.Id));
            }
            if (feature.Handedness is { Length: > 0 } hand && !hand.Equals(model.Handedness, StringComparison.OrdinalIgnoreCase))
            {
                feature.Blocked = true;
                issues.Add(new MetrologyIssue("handedness-mismatch", "error", $"特征 {feature.Id} 的手性 {hand} 与模型 {model.Handedness} 不一致。", feature.Id));
            }
            var part = feature.PartId ?? outcome.PartId;
            if (feature.PartId is { Length: > 0 } && model.PartId is { Length: > 0 } && !feature.PartId.Equals(model.PartId, StringComparison.Ordinal))
            {
                feature.Blocked = true;
                issues.Add(new MetrologyIssue("part-mismatch", "error", $"特征 {feature.Id} 属于工件 {feature.PartId}，模型工件是 {model.PartId}。", feature.Id));
            }
            else if (part is { Length: > 0 } && model.PartId is { Length: > 0 } && !part.Equals(model.PartId, StringComparison.Ordinal))
            {
                feature.Blocked = true;
                issues.Add(new MetrologyIssue("part-mismatch", "error", $"实例工件 {part} 与模型工件 {model.PartId} 不一致。", feature.Id));
            }
            if (!checkOnly && request.RequireQualityGate && feature.QualityPassed != true && !feature.Derived)
            {
                feature.Unstable = true;
                issues.Add(new MetrologyIssue("quality-gate-failed", "error", $"特征 {feature.Id} 未通过上游质量门限。", feature.Id));
            }
            var support = feature.SupportLength ?? Length(feature);
            if (!checkOnly && request.MinSupportLength > 0 && feature.Kind is "line" or "axis" or "plane"
                && support is double supportLength && supportLength < request.MinSupportLength)
            {
                feature.Unstable = true;
                issues.Add(new MetrologyIssue("insufficient-support", "error", $"特征 {feature.Id} 的支撑长度不足以建立基准。", feature.Id));
            }
            if (!checkOnly && request.MaxFitError > 0 && feature.FitError is double fit && fit > request.MaxFitError)
            {
                feature.Unstable = true;
                issues.Add(new MetrologyIssue("unstable-datum", "error", $"特征 {feature.Id} 的拟合误差超过门限。", feature.Id));
            }
        }
        var versions = features.Values.Select(feature => feature.TransformVersion).Where(version => !string.IsNullOrWhiteSpace(version)).Distinct(StringComparer.Ordinal).ToArray();
        if (versions.Length > 1)
            issues.Add(new MetrologyIssue("frame-mismatch", "error", "特征的 transformVersion 不一致：" + string.Join(", ", versions), "transformVersion"));
        var scales = features.Values.Select(feature => feature.Scale).Where(scale => scale is not null).Distinct().ToArray();
        if (scales.Length > 1)
            issues.Add(new MetrologyIssue("unit-mismatch", "error", "特征的 scale 不一致。", "scale"));
    }

    private static bool HasNonFinite(Feature feature) =>
        NonFinite(feature.X) || NonFinite(feature.Y) || NonFinite(feature.X2) || NonFinite(feature.Y2)
        || NonFinite(feature.Radius) || NonFinite(feature.Value) || NonFinite(feature.FitError) || NonFinite(feature.Uncertainty)
        || feature.Samples is { } samples && samples.Any(value => !double.IsFinite(value));

    private static bool NonFinite(double? value) => value is double number && !double.IsFinite(number);
    private static bool IsPixel(string unit) => unit.Equals("px", StringComparison.OrdinalIgnoreCase) || unit.Equals("pixel", StringComparison.OrdinalIgnoreCase);

    private static CacheDoc ParseCache(string? json)
    {
        var cache = new CacheDoc();
        if (string.IsNullOrWhiteSpace(json)) return cache;
        try
        {
            var root = ParseElement(json);
            if (!root.TryGetProperty("instances", out var instances) || instances.ValueKind != JsonValueKind.Object) return cache;
            foreach (var property in instances.EnumerateObject())
            {
                var bucket = new CacheBucket();
                if (property.Value.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Object)
                    foreach (var feature in features.EnumerateObject())
                        bucket.Features[feature.Name] = ParseFeature(feature.Value);
                if (property.Value.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
                    foreach (var item in items.EnumerateObject())
                        bucket.Items[item.Name] = JsonSerializer.Deserialize<MetrologyItemResult>(item.Value.GetRawText(), JsonOptions) ?? new MetrologyItemResult();
                cache.Instances[property.Name] = bucket;
            }
        }
        catch (JsonException)
        {
            return new CacheDoc();
        }
        return cache;
    }

    private static object BuildCache(List<InstanceOutcome> outcomes) => new
    {
        schemaVersion = SchemaVersion,
        instances = outcomes.ToDictionary(outcome => outcome.InstanceId, outcome => new
        {
            features = outcome.Features.ToDictionary(feature => feature.Id, FeatureDocument),
            items = outcome.Items.ToDictionary(item => item.Name, item => item)
        }, StringComparer.Ordinal)
    };

    private static string Text(JsonElement element, string name, string fallback = "") =>
        OptionalText(element, name) ?? fallback;

    private static string? OptionalText(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static double? Num(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (string.Equals(text, "NaN", StringComparison.OrdinalIgnoreCase)) return double.NaN;
            if (string.Equals(text, "Infinity", StringComparison.OrdinalIgnoreCase)) return double.PositiveInfinity;
            if (string.Equals(text, "-Infinity", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return null;
    }

    private static int? Int(JsonElement element, string name) =>
        Num(element, name) is double number && double.IsFinite(number) ? (int)number : null;

    private static bool? Bool(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];
}
