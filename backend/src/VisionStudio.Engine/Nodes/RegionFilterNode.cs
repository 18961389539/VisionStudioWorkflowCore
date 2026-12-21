using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionFilterNode : IVisionNodeExecutor
{
    public string Type => "region.filter";
    public const string RuleVersion = "region-filter-rules-v1";

    private sealed record FilterRule(string Id, string Field, double? Min, double? Max, bool Negate, bool Legacy);
    private sealed record RuleEvaluation(string RuleId, string Field, double Value, double? Min, double? Max, bool Negate, bool RawPassed, bool Passed, string Reason);
    private sealed record EvaluatedRow(int Index, bool Passed, double SortKey);

    private static string? NormalizeField(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "area" => "area",
            "perimeter" => "perimeter",
            "circularity" => "circularity",
            "rectangularity" => "rectangularity",
            "aspectratio" or "aspect_ratio" => "aspectRatio",
            "anisometry" => "anisometry",
            "convexity" => "convexity",
            "centroidx" or "centerx" => "centroidX",
            "centroidy" or "centery" => "centroidY",
            "bboxx" => "bboxX",
            "bboxy" => "bboxY",
            "bboxwidth" or "width" => "bboxWidth",
            "bboxheight" or "height" => "bboxHeight",
            "holecount" or "holes" => "holeCount",
            "meangray" or "graymean" => "meanGray",
            "orientationdeg" or "orientation" or "angle" => "orientationDeg",
            "regionindex" or "index" => "regionIndex",
            _ => null
        };
    }

    private static void ValidateRuleBounds(FilterRule rule)
    {
        if (rule.Min is null && rule.Max is null)
            throw new InvalidOperationException($"region.filter rule '{rule.Id}' requires at least one of min or max.");
        if (rule.Min is { } min && !double.IsFinite(min))
            throw new InvalidOperationException($"region.filter rule '{rule.Id}' min must be finite.");
        if (rule.Max is { } max && !double.IsFinite(max))
            throw new InvalidOperationException($"region.filter rule '{rule.Id}' max must be finite.");
        if (rule.Min is { } lower && rule.Max is { } upper && lower > upper)
            throw new InvalidOperationException($"region.filter rule '{rule.Id}' has an invalid closed interval [{lower}, {upper}].");
        switch (rule.Field)
        {
            case "circularity":
            case "rectangularity":
            case "convexity":
                if (rule.Min is { } rmin && rmin < 0 || rule.Max is { } rmax && rmax > 1)
                    throw new InvalidOperationException($"region.filter field '{rule.Field}' uses the closed unit interval 0..1.");
                break;
            case "anisometry":
            case "aspectRatio":
                if (rule.Min is { } amin && amin < 1 || rule.Max is { } amax && amax < 1)
                    throw new InvalidOperationException($"region.filter field '{rule.Field}' uses values >= 1.");
                break;
            case "area":
            case "perimeter":
            case "bboxWidth":
            case "bboxHeight":
            case "holeCount":
            case "regionIndex":
                if (rule.Min is { } lmin && lmin < 0 || rule.Max is { } lmax && lmax < 0)
                    throw new InvalidOperationException($"region.filter field '{rule.Field}' bounds must be nonnegative.");
                break;
            case "orientationDeg":
                if (rule.Min is { } omin && omin is < -180 or > 180 || rule.Max is { } omax && omax is < -180 or > 180)
                    throw new InvalidOperationException("region.filter field 'orientationDeg' bounds must be within -180..180.");
                break;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        value = default;
        return false;
    }

    private static double? ReadOptionalNumber(JsonElement element, string name, string ruleId)
    {
        if (!TryGetProperty(element, name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
            throw new InvalidOperationException($"region.filter rule '{ruleId}' {name} must be a finite number.");
        return number;
    }

    private static List<FilterRule> ParseRules(NodeDefinition node, out bool legacyMode, out string legacyFeatureRaw)
    {
        var rulesJson = node.GetString("rulesJson", "").Trim();
        if (rulesJson.Length == 0)
        {
            legacyMode = true;
            legacyFeatureRaw = node.GetString("feature", "area").Trim();
            var field = NormalizeField(legacyFeatureRaw)
                ?? throw new InvalidOperationException($"Unsupported region feature '{legacyFeatureRaw}'.");
            var minimum = node.GetDouble("min", 0);
            var maximum = node.GetDouble("max", 99999999);
            if (!double.IsFinite(minimum) || !double.IsFinite(maximum))
                throw new InvalidOperationException($"region.filter feature '{legacyFeatureRaw}' has a non-finite interval.");
            var rule = new FilterRule("legacy", field, minimum, maximum, false, true);
            ValidateRuleBounds(rule);
            return [rule];
        }

        legacyMode = false;
        legacyFeatureRaw = string.Empty;
        var defaultFeature = node.GetString("feature", "area").Trim();
        var defaultMin = node.GetDouble("min", 0);
        var defaultMax = node.GetDouble("max", 99999999);
        if (!defaultFeature.Equals("area", StringComparison.OrdinalIgnoreCase) || defaultMin != 0 || defaultMax != 99999999)
            throw new InvalidOperationException("region.filter rulesJson conflicts with non-default legacy feature/min/max parameters; reset them or clear rulesJson.");

        JsonDocument document;
        try { document = JsonDocument.Parse(rulesJson); }
        catch (JsonException exception) { throw new InvalidOperationException("region.filter rulesJson must be a JSON array of rule objects.", exception); }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("region.filter rulesJson must be a JSON array of rule objects.");
            var rules = new List<FilterRule>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                index++;
                if (rules.Count >= 64)
                    throw new InvalidOperationException("region.filter rulesJson supports at most 64 rules.");
                if (element.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"region.filter rulesJson entry {index} must be an object.");
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name is not ("field" or "min" or "max" or "negate" or "not" or "id"))
                        throw new InvalidOperationException($"region.filter rulesJson entry {index} has unknown property '{property.Name}'.");
                }
                if (!TryGetProperty(element, "field", out var fieldElement) || fieldElement.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException($"region.filter rulesJson entry {index} requires a string 'field'.");
                var field = NormalizeField(fieldElement.GetString())
                    ?? throw new InvalidOperationException($"region.filter rulesJson entry {index} has unsupported field '{fieldElement.GetString()}'.");
                string id;
                if (TryGetProperty(element, "id", out var idElement))
                {
                    if (idElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idElement.GetString()))
                        throw new InvalidOperationException($"region.filter rulesJson entry {index} id must be a non-empty string.");
                    id = idElement.GetString()!.Trim();
                }
                else id = $"rule{index}";
                if (!ids.Add(id))
                    throw new InvalidOperationException($"region.filter rulesJson has duplicate rule id '{id}'.");
                bool negate = false;
                var hasNegate = TryGetProperty(element, "negate", out var negateElement);
                var hasNot = TryGetProperty(element, "not", out var notElement);
                if (hasNegate && negateElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException($"region.filter rule '{id}' negate must be a boolean.");
                if (hasNot && notElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException($"region.filter rule '{id}' not must be a boolean.");
                if (hasNegate && hasNot && negateElement.GetBoolean() != notElement.GetBoolean())
                    throw new InvalidOperationException($"region.filter rule '{id}' has conflicting negate/not values.");
                if (hasNegate) negate = negateElement.GetBoolean();
                else if (hasNot) negate = notElement.GetBoolean();
                var rule = new FilterRule(id, field, ReadOptionalNumber(element, "min", id), ReadOptionalNumber(element, "max", id), negate, false);
                ValidateRuleBounds(rule);
                rules.Add(rule);
            }
            return rules;
        }
    }

    private static double FiniteOrZero(double value) => double.IsFinite(value) ? value : 0d;

    private static double AspectRatio(VisionRectangle2D rectangle)
    {
        var longSide = Math.Max(rectangle.Width, rectangle.Height);
        var shortSide = Math.Min(rectangle.Width, rectangle.Height);
        if (shortSide > 1e-12) return longSide / shortSide;
        return longSide > 0 ? 1e9 : 1d;
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1) throw new InvalidOperationException("region.filter requires positive canvas dimensions.");
        if (region.Components is null) throw new InvalidOperationException("region.filter region.Components must be non-null.");

        var combineMode = node.GetString("combineMode", "and").Trim().ToLowerInvariant();
        if (combineMode is not ("and" or "or"))
            throw new InvalidOperationException("region.filter combineMode must be and or or.");
        var negate = node.GetBool("negate", false);
        var rules = ParseRules(node, out var legacyMode, out var legacyFeatureRaw);

        var sortByRaw = node.GetString("sortBy", "none").Trim();
        var sortBy = sortByRaw.Equals("none", StringComparison.OrdinalIgnoreCase)
            ? "none"
            : NormalizeField(sortByRaw) ?? throw new InvalidOperationException($"region.filter sortBy '{sortByRaw}' is unsupported.");
        var sortOrder = node.GetString("sortOrder", "asc").Trim().ToLowerInvariant();
        if (sortOrder is not ("asc" or "desc"))
            throw new InvalidOperationException("region.filter sortOrder must be asc or desc.");
        var maxCount = node.GetInt("maxCount", 10_000);
        if (maxCount is < 1 or > VisionRegion.MaxComponents)
            throw new InvalidOperationException($"region.filter maxCount must be within 1..{VisionRegion.MaxComponents}.");

        var measurementUnit = node.GetString("measurementUnit", "px").Trim().ToLowerInvariant();
        if (measurementUnit is not ("px" or "mm" or "um" or "in"))
            throw new InvalidOperationException("region.filter measurementUnit must be px, mm, um or in.");
        var scale = node.GetDouble("scale", 1);
        if (!double.IsFinite(scale) || scale <= 0 || scale > 1_000_000)
            throw new InvalidOperationException("region.filter scale must be finite and within (0, 1000000].");
        if (measurementUnit == "px" && scale != 1)
            throw new InvalidOperationException("region.filter scale is only applied when measurementUnit is not px; keep scale=1 for px.");
        var lengthFactor = measurementUnit == "px" ? 1d : scale;
        var areaFactor = lengthFactor * lengthFactor;

        var imageInput = context.TryGetValue("image", out var imageValue) ? imageValue.Require<VisionImage>("image") : null;
        if (imageInput is not null)
        {
            if (imageInput.Mat.Empty()) throw new InvalidOperationException("region.filter image input must be non-empty.");
            if (imageInput.Mat.Width != region.Width || imageInput.Mat.Height != region.Height)
                throw new InvalidOperationException($"region.filter image size mismatch: region={region.Width}x{region.Height}, image={imageInput.Mat.Width}x{imageInput.Mat.Height}.");
        }

        var neededFields = new HashSet<string>(rules.Select(rule => rule.Field), StringComparer.Ordinal);
        if (sortBy != "none") neededFields.Add(sortBy);
        if (neededFields.Contains("meanGray") && imageInput is null)
            throw new InvalidOperationException("region.filter field 'meanGray' requires the optional image input (same canvas size).");

        var measurements = RegionMeasurements.Read(region, cancellationToken);
        var count = region.Components.Count;
        if (measurements.Count != count)
            throw new InvalidOperationException("region.filter measurement count does not match input component count.");

        double[]? convexity = null; double[]? anisometry = null; int[]? holeCounts = null;
        var needConvexity = neededFields.Contains("convexity");
        var needHoleCount = neededFields.Contains("holeCount");
        var needAnisometry = neededFields.Contains("anisometry");
        if (needConvexity || needAnisometry)
        {
            if (needConvexity) convexity = new double[count];
            if (needAnisometry) anisometry = new double[count];
            if (count > 0)
            {
                using var native = JLVisionRegions.ToNative(region);
                for (var i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var item = native.SelectObj(i + 1);
                    if (needConvexity)
                    {
                        using var value = item.Convexity();
                        convexity![i] = double.IsFinite(value.D) ? Math.Clamp(value.D, 0d, 1d) : 0d;
                    }
                    if (needAnisometry)
                    {
                        var ra = item.EllipticAxis(out double rb, out _);
                        anisometry![i] = ra > 1e-12 && rb > 1e-12 ? Math.Max(ra, rb) / Math.Min(ra, rb) : 0d;
                    }
                }
            }
        }
        if (needHoleCount)
        {
            holeCounts = new int[count];
            for (var i = 0; i < count; i++)
                holeCounts[i] = ComponentLabelOps.MeasureHoles(region.Components[i], cancellationToken).Count;
        }

        double[]? meanGray = null;
        if (neededFields.Contains("meanGray"))
        {
            using var gray8 = RecognitionImageHelpers.ToGray8(imageInput!.Mat);
            meanGray = RegionFilterOps.MeasureMeanGray(gray8, region, cancellationToken);
        }

        double ValueFor(int index, string field)
        {
            var properties = measurements[index];
            return field switch
            {
                "area" => FiniteOrZero(properties.Area) * areaFactor,
                "perimeter" => FiniteOrZero(properties.Perimeter) * lengthFactor,
                "circularity" => FiniteOrZero(properties.Circularity),
                "rectangularity" => FiniteOrZero(properties.Rectangularity),
                "aspectRatio" => AspectRatio(properties.Rectangle),
                "anisometry" => anisometry is null ? 0d : anisometry[index],
                "convexity" => convexity is null ? 0d : convexity[index],
                "centroidX" => FiniteOrZero(properties.Center.X) * lengthFactor,
                "centroidY" => FiniteOrZero(properties.Center.Y) * lengthFactor,
                "bboxX" => FiniteOrZero(properties.Rectangle.X) * lengthFactor,
                "bboxY" => FiniteOrZero(properties.Rectangle.Y) * lengthFactor,
                "bboxWidth" => FiniteOrZero(properties.Rectangle.Width) * lengthFactor,
                "bboxHeight" => FiniteOrZero(properties.Rectangle.Height) * lengthFactor,
                "holeCount" => holeCounts is null ? 0d : holeCounts[index],
                "meanGray" => meanGray is null ? 0d : meanGray[index],
                "orientationDeg" => FiniteOrZero(properties.Orientation),
                "regionIndex" => index,
                _ => throw new InvalidOperationException($"Unsupported region.filter field '{field}'.")
            };
        }

        var ruleMatched = rules.ToDictionary(rule => rule.Id, _ => 0, StringComparer.Ordinal);
        var ruleRejected = rules.ToDictionary(rule => rule.Id, _ => 0, StringComparer.Ordinal);
        var details = new List<Dictionary<string, object?>>(count);
        var evaluated = new List<EvaluatedRow>(count);
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evaluations = new List<RuleEvaluation>(rules.Count);
            var passedCount = 0;
            foreach (var rule in rules)
            {
                var value = ValueFor(i, rule.Field);
                var rawPassed = (!rule.Min.HasValue || value >= rule.Min.Value) && (!rule.Max.HasValue || value <= rule.Max.Value);
                var rulePassed = rule.Negate ? !rawPassed : rawPassed;
                var ruleReason = rulePassed
                    ? rule.Negate ? "accepted-negated" : "accepted"
                    : rule.Negate
                        ? "negated"
                        : rule.Min.HasValue && value < rule.Min.Value
                            ? "below-min"
                            : rule.Max.HasValue && value > rule.Max.Value
                                ? "above-max"
                                : "rejected";
                if (rulePassed) { passedCount++; ruleMatched[rule.Id]++; }
                else ruleRejected[rule.Id]++;
                evaluations.Add(new RuleEvaluation(rule.Id, rule.Field, value, rule.Min, rule.Max, rule.Negate, rawPassed, rulePassed, ruleReason));
            }
            var combined = rules.Count == 0 || (combineMode == "and" ? passedCount == rules.Count : passedCount > 0);
            var finalPassed = negate ? !combined : combined;
            string objectReason;
            if (finalPassed) objectReason = "accepted";
            else if (rules.Count == 0) objectReason = "negated";
            else if (negate) objectReason = "negated";
            else if (combineMode == "or") objectReason = "no-rule-matched";
            else if (legacyMode && rules.Count == 1 && !rules[0].Negate) objectReason = evaluations[0].Reason;
            else objectReason = "failed-rules:" + string.Join(",", evaluations.Where(e => !e.Passed).Select(e => e.RuleId));

            var ruleRows = evaluations.Select(e => new Dictionary<string, object?>
            {
                ["ruleId"] = e.RuleId, ["field"] = e.Field, ["value"] = e.Value,
                ["min"] = e.Min, ["max"] = e.Max, ["negate"] = e.Negate,
                ["rawPassed"] = e.RawPassed, ["passed"] = e.Passed, ["reason"] = e.Reason
            }).ToArray();
            var row = new Dictionary<string, object?>
            {
                ["sourceIndex"] = i,
                ["sourceRegionId"] = measurements[i].SourceRegionId,
                ["accepted"] = finalPassed,
                ["reason"] = objectReason,
                ["rules"] = ruleRows
            };
            if (legacyMode)
            {
                row["feature"] = legacyFeatureRaw;
                row["value"] = evaluations[0].Value;
                row["min"] = evaluations[0].Min;
                row["max"] = evaluations[0].Max;
            }
            details.Add(row);
            evaluated.Add(new EvaluatedRow(i, finalPassed, sortBy == "none" ? i : ValueFor(i, sortBy)));
        }

        var matched = evaluated.Where(item => item.Passed).ToList();
        var matchedCount = matched.Count;
        var rejectedCount = count - matchedCount;
        if (sortBy != "none")
        {
            matched.Sort((a, b) =>
            {
                var comparison = a.SortKey.CompareTo(b.SortKey);
                if (sortOrder == "desc") comparison = -comparison;
                return comparison != 0 ? comparison : a.Index.CompareTo(b.Index);
            });
        }
        else matched.Sort((a, b) => a.Index.CompareTo(b.Index));
        var emitted = matched.Take(maxCount).ToList();
        var truncated = matchedCount > maxCount;
        var truncatedCount = matchedCount - emitted.Count;

        var selectedComponents = emitted.Select(item => region.Components[item.Index]).ToArray();
        var selectedRegion = new VisionRegion(region.Width, region.Height, selectedComponents,
            region.CoordinateSystem, region.SchemaVersion, region.SourceRegionId);
        var baseResult = RegionNodeHelpers.Result(selectedRegion, cancellationToken);
        var detailsJson = JsonSerializer.Serialize(details);
        var originalIndices = emitted.Select(item => (double)item.Index).ToArray();
        var ruleResultsJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, ruleVersion = RuleVersion, legacyMode, combineMode, negate, ruleCount = rules.Count,
            rules = rules.Select(rule => new { ruleId = rule.Id, field = rule.Field, min = rule.Min, max = rule.Max, negate = rule.Negate }),
            perRuleMatched = ruleMatched, perRuleRejected = ruleRejected,
            inputCount = count, matchedCount, rejectedCount, emittedCount = emitted.Count, truncated, truncatedCount,
            sortBy, sortOrder, maxCount, measurementUnit, scale, lengthFactor, areaFactor,
            areaUnit = measurementUnit == "px" ? "px^2" : $"{measurementUnit}^2"
        });
        var enriched = RegionNodeHelpers.EnrichExtras(baseResult, Type,
            ("feature", legacyMode ? legacyFeatureRaw : "rules"),
            ("ruleVersion", RuleVersion), ("ruleCount", rules.Count), ("combineMode", combineMode), ("negate", negate),
            ("inputComponentCount", count), ("inputCount", count), ("matchedCount", matchedCount), ("rejectedCount", rejectedCount),
            ("acceptedCount", matchedCount), ("emittedCount", emitted.Count), ("truncated", truncated), ("truncatedCount", truncatedCount),
            ("sortBy", sortBy), ("sortOrder", sortOrder), ("maxCount", maxCount),
            ("unit", measurementUnit), ("measurementUnit", measurementUnit), ("scale", scale),
            ("areaUnit", measurementUnit == "px" ? "px^2" : $"{measurementUnit}^2"),
            ("originalIndices", originalIndices), ("filterDetails", details),
            ("rules", rules.Select(rule => new { ruleId = rule.Id, field = rule.Field, min = rule.Min, max = rule.Max, negate = rule.Negate }).ToArray()),
            ("coordinateSystem", region.CoordinateSystem), ("schemaVersion", region.SchemaVersion), ("sourceRegionId", region.SourceRegionId));
        var outputs = new Dictionary<string, VisionValue>(enriched.Outputs)
        {
            ["filterDetails"] = VisionValue.String(detailsJson),
            ["ruleResultsJson"] = VisionValue.String(ruleResultsJson),
            ["inputCount"] = VisionValue.Integer(count),
            ["matchedCount"] = VisionValue.Integer(matchedCount),
            ["rejectedCount"] = VisionValue.Integer(rejectedCount),
            ["emittedCount"] = VisionValue.Integer(emitted.Count),
            ["acceptedCount"] = VisionValue.Integer(matchedCount),
            ["truncated"] = VisionValue.Boolean(truncated),
            ["truncatedCount"] = VisionValue.Integer(truncatedCount),
            ["originalIndices"] = VisionValue.NumberList(originalIndices),
            ["ruleVersion"] = VisionValue.String(RuleVersion),
            ["unit"] = VisionValue.String(measurementUnit)
        };
        var summary = new Dictionary<string, object?>(enriched.Summary)
        {
            ["feature"] = legacyMode ? legacyFeatureRaw : "rules",
            ["ruleVersion"] = RuleVersion, ["ruleCount"] = rules.Count, ["combineMode"] = combineMode, ["negate"] = negate,
            ["inputCount"] = count, ["matchedCount"] = matchedCount, ["rejectedCount"] = rejectedCount,
            ["acceptedCount"] = matchedCount, ["emittedCount"] = emitted.Count, ["truncated"] = truncated, ["truncatedCount"] = truncatedCount,
            ["originalIndices"] = originalIndices, ["unit"] = measurementUnit, ["scale"] = scale,
            ["sortBy"] = sortBy, ["sortOrder"] = sortOrder, ["maxCount"] = maxCount,
            ["filterDetails"] = detailsJson, ["ruleResultsJson"] = ruleResultsJson
        };
        return ValueTask.FromResult(enriched with { Outputs = outputs, Summary = summary });
    }
}
