using System.Globalization;
using System.Text.Json;

namespace VisionStudio.Algorithms;

public static partial class MetrologyModelEngine
{
    private static MetrologyItemResult EvaluateItem(
        MetrologyEvaluationRequest request, ModelDoc model, Dictionary<string, Feature> features, FramePose? frame,
        string datumStatus, List<string> remaining, ItemDef definition, List<MetrologyIssue> issues)
    {
        var sources = new List<string>();
        if (!string.IsNullOrWhiteSpace(definition.FeatureId)) sources.Add(definition.FeatureId);
        if (!string.IsNullOrWhiteSpace(definition.FeatureBId)) sources.Add(definition.FeatureBId);
        features.TryGetValue(definition.FeatureId ?? "", out var feature);
        features.TryGetValue(definition.FeatureBId ?? "", out var other);
        var diagnostics = new Dictionary<string, object?>
        {
            ["deviationDefinition"] = DeviationDefinition(definition.Kind),
            ["acceptCondition"] = AcceptCondition(definition.Kind),
            ["datumBasis"] = definition.DatumIds.Length == 0 ? null : string.Join("|", definition.DatumIds),
            ["spatialScope"] = definition.Kind is "flatness" or "cylindricity" or "totalrunout" ? "planar-projection" : "planar",
            ["projectionAssumption"] = "2d-planar-projection",
            ["cmmEquivalent"] = false,
            ["requires3DChain"] = definition.Kind is "flatness" or "cylindricity" or "totalrunout",
            ["reused"] = false
        };
        if (definition.Kind is "cylindricity" or "totalrunout")
            diagnostics["threeDSupported"] = false;

        if (definition.FeatureId is not null && feature is null)
            return Item(definition, sources, diagnostics, "invalid-input", "missing-feature", false, null, null, null, "NotEvaluated", "not-evaluated");
        if (feature?.Blocked == true || other?.Blocked == true)
            return Item(definition, sources, diagnostics, "invalid-input", "invalid-input", false, null, null, null, "NotEvaluated", "not-evaluated");

        if (!TryMeasure(definition, feature, other, frame, diagnostics, out var measured, out var nominal, out var failure))
        {
            var failureState = failure is "datum-not-fully-constrained" or "tolerance-not-configured" ? "not-evaluated" : failure is "type-mismatch" ? "invalid-input" : "insufficient-data";
            if (failure is not null)
                issues.Add(new MetrologyIssue(failureState == "invalid-input" ? "type-mismatch" : "insufficient-data", "error",
                    $"{definition.Name}：{failure}", definition.Name));
            return Item(definition, sources, diagnostics, failureState, failure, false, null, nominal, null, "NotEvaluated", "not-evaluated");
        }

        var uncertainty = Uncertainty(request, definition, feature, other, model, features, measured, diagnostics);
        var expanded = request.CoverageFactor * uncertainty;
        diagnostics["propagation"] = diagnostics.TryGetValue("propagation", out var used) ? used : "gum";
        var guard = Guard(measured, nominal, definition.LowerTolerance, definition.UpperTolerance, expanded, request.GuardBand, out var pass);
        var needsDatum = NeedsDatum(definition.Kind);
        var unstable = feature?.Unstable == true || other?.Unstable == true || datumStatus == "unstable"
            || (needsDatum && datumStatus == "over-constrained");
        var incomplete = needsDatum && request.RequireFullyConstrained && (frame is null || remaining.Count > 0 || datumStatus is not "fully-constrained");
        string state;
        string? reason = null;
        if (unstable)
        {
            state = "unstable-fit";
            reason = "unstable-fit";
            pass = false;
            guard = "Fail";
        }
        else if (incomplete && definition.Kind != "datumreference")
        {
            state = "not-evaluated";
            reason = "datum-not-fully-constrained";
            pass = null;
            guard = "NotEvaluated";
        }
        else if (guard == "Fail")
        {
            state = "out-of-tolerance";
            reason = "out-of-tolerance";
        }
        else if (guard == "NotEvaluated")
        {
            state = "not-evaluated";
            reason = "tolerance-not-configured";
            pass = null;
        }
        else state = "computed";

        var status = guard switch
        {
            "Pass" => "pass",
            "PassWithGuardBand" => "pass-with-guard-band",
            "Fail" => "fail",
            "Indeterminate" => "indeterminate",
            _ => "not-evaluated"
        };
        if (unstable) status = "fail";
        return Item(definition, sources, diagnostics, state, reason, measured is not null, pass, nominal, measured,
            guard, status, uncertainty, expanded, request.ConfidenceLevel, request.CoverageFactor);
    }

    private static bool TryMeasure(
        ItemDef item, Feature? feature, Feature? other, FramePose? frame, Dictionary<string, object?> diagnostics,
        out double? measured, out double? nominal, out string? failure)
    {
        measured = null;
        nominal = item.Nominal;
        failure = null;
        switch (item.Kind)
        {
            case "bilateral":
            case "unilateral":
                if (!TrySize(item, feature, other, out measured)) { failure = "insufficient-data"; return false; }
                if (nominal is null) { failure = "nominal-missing"; return false; }
                return true;
            case "position":
                if (feature?.X is not double px || feature.Y is not double py || frame is not { HasOrigin: true })
                { failure = frame is null ? "datum-not-fully-constrained" : "insufficient-data"; return false; }
                var local = ToLocal(frame, px, py);
                var radial = Math.Sqrt(Math.Pow(local.X - (item.BasicX ?? 0), 2) + Math.Pow(local.Y - (item.BasicY ?? 0), 2));
                measured = item.Zone == "radial" ? radial : radial * 2;
                nominal ??= 0;
                diagnostics["basicX"] = item.BasicX ?? 0;
                diagnostics["basicY"] = item.BasicY ?? 0;
                diagnostics["deviationX"] = Round(local.X - (item.BasicX ?? 0));
                diagnostics["deviationY"] = Round(local.Y - (item.BasicY ?? 0));
                return true;
            case "straightness":
            case "flatness":
                if (!TryFormLine(feature, out measured)) { failure = "insufficient-data"; return false; }
                nominal ??= 0;
                return true;
            case "roundness":
            case "cylindricity":
                if (!TryRoundness(feature, out measured)) { failure = "insufficient-data"; return false; }
                nominal ??= 0;
                return true;
            case "parallelism":
            case "perpendicularity":
                if (feature is null || !IsLine(feature) || frame is not { HasAngle: true } || Length(feature) is not double length)
                { failure = frame is null ? "datum-not-fully-constrained" : "insufficient-data"; return false; }
                var error = Math.Abs(Normalize180(Angle(feature) - frame.AngleDeg));
                error = Math.Min(error, Math.Abs(180 - error));
                if (item.Kind == "perpendicularity") error = Math.Abs(90 - error);
                measured = length * Math.Sin(Radians(error));
                nominal ??= 0;
                diagnostics["angleErrorDeg"] = Round(error);
                return true;
            case "coaxiality":
                if (feature is null || !IsLine(feature) || frame is not { HasOrigin: true, HasAngle: true } || !Segment(feature, out var start, out var end))
                { failure = frame is null ? "datum-not-fully-constrained" : "insufficient-data"; return false; }
                var mid = Midpoint(start, end);
                var axis = ToLocal(frame, mid.X, mid.Y);
                measured = Math.Abs(axis.Y) * 2;
                nominal ??= 0;
                return true;
            case "concentricity":
                if (feature?.Kind != "circle" || feature.X is not double cx || feature.Y is not double cy || frame is not { HasOrigin: true })
                { failure = frame is null ? "datum-not-fully-constrained" : "type-mismatch"; return false; }
                var center = ToLocal(frame, cx, cy);
                measured = 2 * Math.Sqrt(center.X * center.X + center.Y * center.Y);
                nominal ??= 0;
                return true;
            case "circularrunout":
            case "totalrunout":
                if (frame is not { HasOrigin: true } || !TryRunout(feature, frame, item.Kind == "totalrunout" && item.Mode == "axial", out measured, diagnostics))
                { failure = frame is null ? "datum-not-fully-constrained" : "insufficient-data"; return false; }
                nominal ??= 0;
                return true;
            case "profile":
                if (!TryProfile(item, feature, out measured)) { failure = "insufficient-data"; return false; }
                nominal = 0;
                return true;
            case "datumreference":
                measured = frame?.Free.Count ?? 3;
                nominal = 0;
                item.LowerTolerance ??= 0;
                item.UpperTolerance ??= 0;
                return true;
            default:
                failure = "type-mismatch";
                return false;
        }
    }

    private static bool TrySize(ItemDef item, Feature? feature, Feature? other, out double? measured)
    {
        measured = null;
        if (feature is null) return false;
        if (feature.Kind == "circle" && feature.Radius is double radius)
        {
            measured = item.Zone == "radius" ? radius : radius * 2;
            return true;
        }
        if (feature.Kind == "scalar" && feature.Value is double value) { measured = value; return true; }
        if (IsLine(feature) && Length(feature) is double length) { measured = length; return true; }
        if (IsPoint(feature) && other is not null && IsPoint(other) && feature.X is double x && feature.Y is double y && other.X is double x2 && other.Y is double y2)
        {
            measured = Distance(x, y, x2, y2);
            return true;
        }
        if (feature.Value is double scalar) { measured = scalar; return true; }
        return false;
    }

    private static bool TryFormLine(Feature? feature, out double? measured)
    {
        measured = null;
        var points = Points(feature);
        if (points.Count >= 3)
        {
            var mx = points.Average(point => point.X);
            var my = points.Average(point => point.Y);
            double sxx = 0, syy = 0, sxy = 0;
            foreach (var point in points)
            {
                var dx = point.X - mx;
                var dy = point.Y - my;
                sxx += dx * dx; syy += dy * dy; sxy += dx * dy;
            }
            var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
            var direction = (Math.Cos(angle), Math.Sin(angle));
            var residuals = points.Select(point => (point.X - mx) * direction.Item2 - (point.Y - my) * direction.Item1).ToArray();
            measured = residuals.Max() - residuals.Min();
            return true;
        }
        if (feature?.FitError is double fit) { measured = fit; return true; }
        return false;
    }

    private static bool TryRoundness(Feature? feature, out double? measured)
    {
        measured = null;
        if (feature?.X is not double cx || feature.Y is not double cy) return false;
        var points = Points(feature);
        if (points.Count < 4) return feature.FitError is double fit && (measured = fit) is double;
        var radii = points.Select(point => Distance(cx, cy, point.X, point.Y)).ToArray();
        measured = radii.Max() - radii.Min();
        return true;
    }

    private static bool TryRunout(Feature? feature, FramePose frame, bool axial, out double? measured, Dictionary<string, object?> diagnostics)
    {
        measured = null;
        var points = Points(feature);
        if (points.Count < 4) return false;
        var values = points.Select(point =>
        {
            var local = ToLocal(frame, point.X, point.Y);
            return axial ? local.X : Math.Sqrt(local.X * local.X + local.Y * local.Y);
        }).ToArray();
        measured = values.Max() - values.Min();
        diagnostics["runoutMode"] = axial ? "axial" : "radial";
        diagnostics["sampleCount"] = points.Count;
        return true;
    }

    private static bool TryProfile(ItemDef item, Feature? feature, out double? measured)
    {
        measured = null;
        if (item.Nominal is not double nominal || feature?.X is not double cx || feature.Y is not double cy) return false;
        var points = Points(feature);
        if (points.Count < 4) return false;
        measured = points.Max(point => Math.Abs(Distance(cx, cy, point.X, point.Y) - nominal));
        return true;
    }

    private static List<(double X, double Y)> Points(Feature? feature)
    {
        var points = new List<(double X, double Y)>();
        if (feature?.Samples is not { Length: >= 4 } samples) return points;
        for (var index = 0; index + 1 < samples.Length; index += 2)
            if (double.IsFinite(samples[index]) && double.IsFinite(samples[index + 1]))
                points.Add((samples[index], samples[index + 1]));
        return points;
    }

    private static double Uncertainty(
        MetrologyEvaluationRequest request, ItemDef item, Feature? feature, Feature? other, ModelDoc model,
        Dictionary<string, Feature> features, double? measured, Dictionary<string, object?> diagnostics)
    {
        double Standard(Feature? source) => source?.Uncertainty ?? source?.FitError ?? 0;
        var parts = new List<double>();
        var sensitivity = Sensitivity(item, feature);
        var primary = Standard(feature);
        if (primary > 0) parts.Add(primary * sensitivity);
        var secondary = Standard(other);
        if (secondary > 0) parts.Add(secondary);
        if (NeedsDatum(item.Kind))
        {
            var datum = model.Datums.Select(datum => features.TryGetValue(datum.FeatureId, out var source) ? Standard(source) : 0).Sum(value => value * value);
            if (datum > 0) parts.Add(Math.Sqrt(datum));
        }
        if (item.CalibrationError is > 0 and var calibration) parts.Add(calibration);
        if (item.TransformError is > 0 and var transform) parts.Add(transform);
        if (item.ComputationError is > 0 and var computation) parts.Add(computation);
        var gum = parts.Count == 0 ? 0 : Math.Sqrt(parts.Sum(value => value * value));
        diagnostics["gumUncertainty"] = Round(gum);
        diagnostics["contributors"] = new Dictionary<string, object?>
        {
            ["feature"] = primary, ["datum"] = NeedsDatum(item.Kind), ["calibration"] = item.CalibrationError ?? 0,
            ["transform"] = item.TransformError ?? 0, ["computation"] = item.ComputationError ?? 0, ["sensitivity"] = sensitivity
        };
        if (!string.Equals(request.Propagation, "monteCarlo", StringComparison.OrdinalIgnoreCase) || measured is null)
        {
            diagnostics["propagation"] = "gum";
            return gum;
        }
        var samples = Math.Clamp(request.MonteCarloSamples, 20, 2000);
        var random = new SplitMix(Seed(model.ModelId, item.Name));
        var values = new List<double>(samples);
        for (var index = 0; index < samples; index++)
        {
            var clone = features.ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal);
            foreach (var copy in clone.Values) Perturb(copy, random);
            var perturbedFrame = EstablishDatums(model, clone, request, [], out _, out _, out _);
            if (TryMeasure(item, item.FeatureId is null ? null : clone.GetValueOrDefault(item.FeatureId),
                    item.FeatureBId is null ? null : clone.GetValueOrDefault(item.FeatureBId), perturbedFrame, new Dictionary<string, object?>(),
                    out var sample, out _, out _) && sample is double finite && double.IsFinite(finite))
                values.Add(finite);
        }
        if (values.Count < 20)
        {
            diagnostics["propagation"] = "gum-fallback";
            return gum;
        }
        var mean = values.Average();
        var variance = values.Sum(value => (value - mean) * (value - mean)) / (values.Count - 1);
        diagnostics["propagation"] = "monteCarlo";
        diagnostics["monteCarloSamples"] = values.Count;
        return Math.Sqrt(variance);
    }

    private static double Sensitivity(ItemDef item, Feature? feature) => item.Kind switch
    {
        "bilateral" or "unilateral" when feature?.Kind == "circle" && item.Zone != "radius" => 2,
        "position" when item.Zone != "radial" => 2,
        "coaxiality" or "concentricity" => 2,
        _ => 1
    };

    private static void Perturb(Feature feature, SplitMix random)
    {
        var uncertainty = feature.Uncertainty ?? feature.FitError ?? 0;
        if (uncertainty <= 0) return;
        if (feature.X is double x) feature.X = x + random.NextNormal() * uncertainty;
        if (feature.Y is double y) feature.Y = y + random.NextNormal() * uncertainty;
        if (feature.X2 is double x2) feature.X2 = x2 + random.NextNormal() * uncertainty;
        if (feature.Y2 is double y2) feature.Y2 = y2 + random.NextNormal() * uncertainty;
        if (feature.Radius is double radius) feature.Radius = radius + random.NextNormal() * uncertainty;
        if (feature.Value is double value) feature.Value = value + random.NextNormal() * uncertainty;
    }

    private static string Guard(double? measured, double? nominal, double? lowerTolerance, double? upperTolerance,
        double expanded, bool enabled, out bool? pass)
    {
        pass = null;
        if (measured is not double value || !double.IsFinite(value)) return "NotEvaluated";
        double? lower = null;
        double? upper = null;
        if (nominal is double nominalValue)
        {
            if (lowerTolerance is double low) lower = nominalValue + low;
            if (upperTolerance is double high) upper = nominalValue + high;
        }
        else
        {
            lower = lowerTolerance;
            upper = upperTolerance;
        }
        if (lower is null && upper is null) return "NotEvaluated";
        var lowerLimit = lower;
        var upperLimit = upper;
        bool Inside(double sample) =>
            (lowerLimit is null || sample >= lowerLimit.Value - 1e-12)
            && (upperLimit is null || sample <= upperLimit.Value + 1e-12);
        if (!enabled || expanded <= 1e-15)
        {
            pass = Inside(value);
            return pass == true ? "Pass" : "Fail";
        }
        var lowSample = value - expanded;
        var highSample = value + expanded;
        var entirelyInside = Inside(lowSample) && Inside(highSample);
        var below = lowerLimit is double floor && highSample < floor;
        var above = upperLimit is double ceiling && lowSample > ceiling;
        var entirelyOutside = below || above;
        if (entirelyInside) { pass = true; return "PassWithGuardBand"; }
        if (entirelyOutside) { pass = false; return "Fail"; }
        return "Indeterminate";
    }

    private static MetrologyItemResult Item(
        ItemDef definition, List<string> sources, Dictionary<string, object?> diagnostics, string state, string? reason,
        bool computed, bool? pass, double? nominal, double? measured, string guard, string status,
        double? uncertainty = null, double? expanded = null, double? confidence = null, double? coverage = null) => new()
    {
        Name = definition.Name,
        ToleranceType = definition.Kind,
        Nominal = nominal,
        Measured = measured is double finite ? Round(finite) : null,
        Deviation = measured is double sample && nominal is double target ? Round(sample - target) : null,
        LowerTolerance = definition.LowerTolerance,
        UpperTolerance = definition.UpperTolerance,
        EvaluationState = state,
        Pass = pass,
        Reason = reason,
        Computed = computed,
        QualityPassed = pass,
        Uncertainty = uncertainty is double u ? Round(u) : null,
        ExpandedUncertainty = expanded is double eu ? Round(eu) : null,
        ConfidenceLevel = confidence,
        CoverageFactor = coverage,
        GuardBandResult = guard,
        Status = status,
        SourceFeatures = sources,
        Diagnostics = diagnostics
    };

    private static string DeviationDefinition(string kind) => kind switch
    {
        "bilateral" or "unilateral" => "measured - nominal；圆默认取直径。",
        "position" => "基准坐标中相对基本尺寸的径向偏移，默认输出两倍径向（图纸直径带）。",
        "straightness" => "采样点到最佳拟合直线的峰谷偏差。",
        "flatness" => "平面截线采样点到最佳拟合直线的峰谷偏差。",
        "roundness" => "相对圆心的最大半径减最小半径。",
        "cylindricity" => "单截面圆度，作为圆柱度的平面投影，不是三维圆柱度。",
        "parallelism" => "特征相对基准方向的角度误差乘以支撑长度。",
        "perpendicularity" => "特征相对基准垂直方向的角度误差乘以支撑长度。",
        "coaxiality" => "轴线中点到基准轴的距离的两倍。",
        "concentricity" => "圆心相对基准原点距离的两倍。",
        "circularrunout" => "采样点到基准原点距离的最大读数差。",
        "totalrunout" => "平面投影上的最大读数差；totalRunout3DSupported=false。",
        "profile" => "采样半径相对名义半径的最大绝对偏差。",
        "datumreference" => "剩余自由度个数，0 表示完全约束。",
        _ => "未定义。"
    };

    private static string AcceptCondition(string kind) => kind switch
    {
        "datumreference" => "剩余自由度为 0 且基准状态为 fully-constrained。",
        "position" or "straightness" or "flatness" or "roundness" or "cylindricity" or "parallelism"
            or "perpendicularity" or "coaxiality" or "concentricity" or "circularrunout" or "totalrunout" or "profile"
            => "名义值为 0，实测偏差位于 [0, 上偏差]；保护带开启时整段不确定度区间必须落在公差内。",
        _ => "偏差位于 [下偏差, 上偏差]；单侧公差的空边界不设限。靠近边界且扩展不确定度跨出公差时为 Indeterminate。"
    };

    private static MetrologyCompatibilityReport CompareVersions(ModelDoc model, string? previousJson, List<MetrologyIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(previousJson))
            return new(true, false, false, false, ["no-baseline"]);
        ModelDoc previous;
        try { previous = ParseModel(ParseElement(previousJson)); }
        catch (JsonException ex)
        {
            issues.Add(new MetrologyIssue("schema-unsupported", "error", "上一版模型无法解析：" + ex.Message, "previousModel"));
            return new(false, true, true, true, ["invalid-baseline"]);
        }
        var reasons = new List<string>();
        var incompatible = previous.SchemaVersion != model.SchemaVersion;
        if (incompatible) reasons.Add("schema-changed");
        var recalibration = !string.Equals(previous.CalibrationVersion, model.CalibrationVersion, StringComparison.Ordinal);
        if (recalibration) reasons.Add("calibration-changed");
        var algorithm = !string.Equals(previous.AlgorithmVersion ?? AlgorithmVersion, model.AlgorithmVersion ?? AlgorithmVersion, StringComparison.Ordinal);
        if (algorithm) reasons.Add("algorithm-changed");
        var definition = Signature(previous) != Signature(model);
        if (definition) reasons.Add("tolerance-or-datum-changed");
        var historical = algorithm || definition || recalibration;
        if (reasons.Count == 0) reasons.Add("compatible");
        return new(!incompatible, recalibration, historical, historical, reasons);
    }

    private static string Signature(ModelDoc model) => string.Join(";", model.Datums.Select(datum => $"{datum.Id}:{datum.Kind}:{datum.FeatureId}:{datum.Priority}")
        .Concat(model.Items.Select(item => $"{item.Name}:{item.Kind}:{item.Nominal}:{item.LowerTolerance}:{item.UpperTolerance}:{string.Join(",", item.DatumIds)}")));

    private static MetrologyReplayReport? CompareGolden(List<InstanceOutcome> outcomes, string? goldenJson, List<MetrologyIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(goldenJson)) return null;
        List<GoldenSample> samples;
        try { samples = JsonSerializer.Deserialize<List<GoldenSample>>(ParseElement(goldenJson).GetRawText(), JsonOptions) ?? []; }
        catch (JsonException ex)
        {
            issues.Add(new MetrologyIssue("schema-unsupported", "error", "黄金样本无法解析：" + ex.Message, "golden"));
            return new MetrologyReplayReport(false, 0, 0, ["invalid-golden"]);
        }
        var mismatches = new List<string>();
        var compared = 0;
        foreach (var sample in samples)
        {
            var actual = outcomes.SelectMany(outcome => outcome.Items)
                .FirstOrDefault(item => item.Name == sample.Name && (sample.InstanceId is null || item.InstanceId == sample.InstanceId));
            compared++;
            if (actual?.Measured is not double measured || Math.Abs(measured - sample.Measured) > (sample.Tolerance ?? 1e-6))
                mismatches.Add(sample.Name);
        }
        if (mismatches.Count > 0)
            issues.Add(new MetrologyIssue("replay-mismatch", "error", "黄金样本不一致：" + string.Join(", ", mismatches), "golden"));
        return new MetrologyReplayReport(mismatches.Count == 0, compared, mismatches.Count, mismatches);
    }

    private sealed class GoldenSample
    {
        public string Name { get; set; } = "";
        public string? InstanceId { get; set; }
        public double Measured { get; set; }
        public double? Tolerance { get; set; }
    }

    private static MetrologySpcReport ComputeSpc(ModelDoc model, List<InstanceOutcome> outcomes, string? historyJson, List<MetrologyIssue> issues)
    {
        var samples = new List<MetrologySpcSample>();
        if (!string.IsNullOrWhiteSpace(historyJson))
        {
            try
            {
                var root = ParseElement(historyJson);
                var array = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : Array(root, "samples");
                foreach (var element in array)
                    if (Num(element, "measured") is double measured)
                        samples.Add(new MetrologySpcSample(Text(element, "name"), measured, OptionalText(element, "batchId"),
                            OptionalText(element, "timestamp"), OptionalText(element, "stationId"), OptionalText(element, "operator"),
                            OptionalText(element, "algorithmVersion"), OptionalText(element, "calibrationVersion"), Bool(element, "pass")));
            }
            catch (JsonException ex)
            {
                issues.Add(new MetrologyIssue("schema-unsupported", "error", "SPC 历史无法解析：" + ex.Message, "history"));
            }
        }
        foreach (var outcome in outcomes)
            foreach (var item in outcome.Items)
                if (item.Measured is double measured)
                    samples.Add(new MetrologySpcSample(item.Name, measured, outcome.BatchId, null, outcome.StationId, outcome.Operator,
                        model.AlgorithmVersion, model.CalibrationVersion, item.QualityPassed));

        var items = samples.GroupBy(sample => sample.Name, StringComparer.Ordinal).Select(group =>
        {
            var values = group.Select(sample => sample.Measured).ToArray();
            var taken = group.TakeLast(500).ToArray();
            var mean = values.Average();
            var std = SampleStd(values);
            var definition = model.Items.FirstOrDefault(item => item.Name == group.Key);
            var nominal = definition?.Nominal ?? 0;
            double? lower = definition?.LowerTolerance is double low ? nominal + low : null;
            double? upper = definition?.UpperTolerance is double high ? nominal + high : null;
            var groups = group.GroupBy(sample => sample.BatchId ?? "").Where(batch => batch.Count() >= 2).ToArray();
            double? within = null;
            if (groups.Length >= 2)
            {
                double numerator = 0, denominator = 0;
                foreach (var batch in groups)
                {
                    var batchStd = SampleStd(batch.Select(sample => sample.Measured).ToArray());
                    if (batchStd is null) continue;
                    numerator += (batch.Count() - 1) * batchStd.Value * batchStd.Value;
                    denominator += batch.Count() - 1;
                }
                if (denominator > 0) within = Math.Sqrt(numerator / denominator);
            }
            var cp = Capability(upper, lower, mean, within ?? std);
            var pp = Capability(upper, lower, mean, std);
            var warnings = new List<string>();
            if (std is null) warnings.Add("insufficient-samples");
            else if (std == 0) warnings.Add("zero-variance");
            if (within is null) warnings.Add("cp-equals-pp");
            if (cp.Cpk is < 1.33) warnings.Add("cpk-low");
            if (pp.Cpk is < 1.33) warnings.Add("ppk-low");
            if (values.Any(value => lower is double lsl && value < lsl || upper is double usl && value > usl)) warnings.Add("out-of-tolerance");
            if (std is > 0 && Math.Abs(values[^1] - mean) > 3 * std) warnings.Add("three-sigma");
            return new MetrologySpcItem(group.Key, values.Length, Round(mean), std is null ? null : Round(std.Value),
                cp.Cp, cp.Cpk, pp.Cp, pp.Cpk, Trend(values), within is null ? "cp-equals-pp" : "within-batch", warnings, taken);
        }).ToArray();
        return new MetrologySpcReport(items);
    }

    private static (double? Cp, double? Cpk) Capability(double? upper, double? lower, double mean, double? std)
    {
        if (std is null or <= 1e-15) return (null, null);
        var cp = upper is double usl && lower is double lsl ? (usl - lsl) / (6 * std) : null;
        double? cpu = upper is double high ? (high - mean) / (3 * std) : null;
        double? cpl = lower is double low ? (mean - low) / (3 * std) : null;
        var cpk = cpu is null ? cpl : cpl is null ? cpu : Math.Min(cpu.Value, cpl.Value);
        return (cp is null ? null : Round(cp.Value), cpk is null ? null : Round(cpk.Value));
    }

    private static double? SampleStd(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return null;
        var mean = values.Average();
        var variance = values.Sum(value => (value - mean) * (value - mean)) / (values.Count - 1);
        return Math.Sqrt(variance);
    }

    private static double Trend(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return 0;
        var meanX = (values.Count - 1) / 2.0;
        var meanY = values.Average();
        double xx = 0, xy = 0;
        for (var index = 0; index < values.Count; index++)
        {
            var dx = index - meanX;
            xx += dx * dx;
            xy += dx * (values[index] - meanY);
        }
        return xx == 0 ? 0 : Round(xy / xx);
    }

    private static int Seed(string modelId, string name)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var character in modelId + "|" + name)
                hash = (hash ^ character) * 16777619u;
            return (int)hash;
        }
    }

    private sealed class SplitMix
    {
        private ulong _state;
        public SplitMix(int seed) => _state = (ulong)(uint)seed;
        public double NextDouble()
        {
            _state += 0x9E3779B97F4A7C15UL;
            var z = _state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (z >> 11) * (1.0 / (1UL << 53));
        }
        public double NextNormal()
        {
            var u1 = Math.Max(NextDouble(), 1e-12);
            var u2 = NextDouble();
            return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
        }
    }

}
