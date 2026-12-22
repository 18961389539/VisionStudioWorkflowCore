using System.Text.Json;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal readonly record struct PixelRect(int X, int Y, int Width, int Height);

internal enum RegionGeometryKind { Rect, Component }

internal sealed record RegionGeometry(RegionGeometryKind Kind, PixelRect Rect, int ComponentIndex);

internal sealed record RegionOverrideSpec(
    int Index, string Name, double? Offset, string Polarity, string? RequestedPolarity,
    bool Disabled, RegionGeometry? Geometry, string? Error);

internal sealed record ParsedRegionThresholds(
    IReadOnlyList<RegionOverrideSpec> Specs,
    IReadOnlyList<Dictionary<string, object?>> InvalidEntries,
    IReadOnlyList<string> Warnings);

internal static class DynamicThresholdRegionParser
{
    public static ParsedRegionThresholds Parse(
        string json, int width, int height, VisionRegion? suppliedRegion, string globalPolarity)
    {
        var specs = new List<RegionOverrideSpec>();
        var invalidEntries = new List<Dictionary<string, object?>>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
            return new ParsedRegionThresholds(specs, invalidEntries, warnings);
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            var warning = $"regionThresholdsJson-invalid:{ex.Message}";
            warnings.Add(warning);
            invalidEntries.Add(new Dictionary<string, object?>
            {
                ["index"] = -1, ["name"] = "regionThresholdsJson", ["status"] = "invalid-json", ["reason"] = ex.Message
            });
            return new ParsedRegionThresholds(specs, invalidEntries, warnings);
        }
        using (document)
        {
            var root = document.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array) array = root;
            else if (root.ValueKind == JsonValueKind.Object
                     && TryGetProperty(root, "regions", out var regions)
                     && regions.ValueKind == JsonValueKind.Array) array = regions;
            else
            {
                const string reason = "regionThresholdsJson-must-be-an-array";
                warnings.Add(reason);
                invalidEntries.Add(new Dictionary<string, object?>
                {
                    ["index"] = -1, ["name"] = "regionThresholdsJson", ["status"] = "skipped", ["reason"] = reason
                });
                return new ParsedRegionThresholds(specs, invalidEntries, warnings);
            }

            var index = 0;
            foreach (var item in array.EnumerateArray())
            {
                var currentIndex = index++;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    const string reason = "entry-must-be-object";
                    warnings.Add($"region[{currentIndex}]: skipped:{reason}");
                    invalidEntries.Add(new Dictionary<string, object?>
                    {
                        ["index"] = currentIndex, ["name"] = $"region-{currentIndex}", ["status"] = "skipped", ["reason"] = reason
                    });
                    continue;
                }
                ParseEntry(item, currentIndex, width, height, suppliedRegion, globalPolarity, specs, invalidEntries, warnings);
            }
        }
        return new ParsedRegionThresholds(specs, invalidEntries, warnings);
    }

    private static void ParseEntry(
        JsonElement item, int index, int width, int height, VisionRegion? suppliedRegion, string globalPolarity,
        List<RegionOverrideSpec> specs, List<Dictionary<string, object?>> invalidEntries, List<string> warnings)
    {
        var name = ReadString(item, "name") ?? ReadString(item, "id");
        if (string.IsNullOrWhiteSpace(name)) name = $"region-{index}";
        var disabled = IsDisabled(item);
        var requestedPolarity = ReadString(item, "polarity")?.Trim().ToLowerInvariant();
        var polarity = globalPolarity;
        string? error = null;
        if (!string.IsNullOrWhiteSpace(requestedPolarity))
        {
            switch (requestedPolarity)
            {
                case "bright" or "light": polarity = "bright"; break;
                case "dark": polarity = "dark"; break;
                case "both" or "bidirectional": polarity = "both"; break;
                case "none" or "off" or "disabled" or "ignore": disabled = true; polarity = "none"; break;
                default: error = "invalid-polarity"; break;
            }
        }
        var hasOffset = TryReadDouble(item, out var offsetValue, "offset", "threshold", "delta");
        if (error is null)
        {
            if (hasOffset)
            {
                if (!double.IsFinite(offsetValue) || offsetValue < 0) error = "offset-must-be-finite-and->=0";
            }
            else if (!disabled && (HasProperty(item, "offset") || HasProperty(item, "threshold") || HasProperty(item, "delta")))
            {
                error = "invalid-offset";
            }
            else if (!disabled) error = "missing-offset";
        }
        RegionGeometry? geometry = null;
        if (error is null)
        {
            var geometryResult = ResolveGeometry(item, width, height, suppliedRegion);
            geometry = geometryResult.Geometry;
            error = geometryResult.Error;
        }
        if (error is not null)
        {
            var offsetText = hasOffset && double.IsFinite(offsetValue) ? $" offset={offsetValue:0.###}" : "";
            warnings.Add($"{name}:{offsetText} skipped:{error}");
            invalidEntries.Add(new Dictionary<string, object?>
            {
                ["index"] = index, ["name"] = name, ["status"] = "skipped", ["reason"] = error,
                ["offset"] = hasOffset && double.IsFinite(offsetValue) ? offsetValue : null,
                ["polarity"] = string.IsNullOrWhiteSpace(requestedPolarity) ? null : requestedPolarity
            });
            return;
        }
        specs.Add(new RegionOverrideSpec(index, name, hasOffset ? offsetValue : null, polarity, requestedPolarity,
            disabled, geometry, null));
    }
    private static (RegionGeometry? Geometry, string? Error) ResolveGeometry(
        JsonElement item, int width, int height, VisionRegion? suppliedRegion)
    {
        if (TryReadInteger(item, out var componentIndex, "componentIndex", "regionIndex", "component"))
            return ResolveComponent(componentIndex, suppliedRegion);
        if (TryGetProperty(item, "componentIndex", out _) || TryGetProperty(item, "regionIndex", out _)
            || TryGetProperty(item, "component", out _))
            return (null, "invalid-component-index");
        if (TryGetProperty(item, "region", out var regionEl))
        {
            if (regionEl.ValueKind == JsonValueKind.Number)
            {
                if (regionEl.TryGetInt32(out var numericIndex)) return ResolveComponent(numericIndex, suppliedRegion);
                return (null, "invalid-component-index");
            }
            if (regionEl.ValueKind == JsonValueKind.String)
            {
                var reference = regionEl.GetString()?.Trim().ToLowerInvariant();
                if (reference is "full" or "all" or "image")
                    return (new RegionGeometry(RegionGeometryKind.Rect, new PixelRect(0, 0, width, height), 0), null);
                if (int.TryParse(reference, out var stringIndex)) return ResolveComponent(stringIndex, suppliedRegion);
                return (null, "unsupported-region-reference");
            }
        }
        if (TryReadRectGeometry(item, width, height, out var rect, out var rectError))
            return rectError is null
                ? (new RegionGeometry(RegionGeometryKind.Rect, rect, 0), null)
                : (null, rectError);
        if (suppliedRegion is not null && TryReadInteger(item, out var ordinalIndex, "index"))
            return ResolveComponent(ordinalIndex, suppliedRegion);
        if (suppliedRegion is not null && suppliedRegion.Components.Count == 1)
            return ResolveComponent(0, suppliedRegion);
        return (null, "missing-geometry");
    }

    private static (RegionGeometry? Geometry, string? Error) ResolveComponent(int index, VisionRegion? suppliedRegion)
    {
        if (index < 0) return (null, "component-index-out-of-range");
        if (suppliedRegion is null) return (null, "component-index-without-region-input");
        if (index >= suppliedRegion.Components.Count) return (null, "component-index-out-of-range");
        var component = suppliedRegion.Components[index];
        if (component.Runs.Count == 0) return (null, "empty-component");
        var minRow = component.Runs[0].Row;
        var maxRow = component.Runs[^1].Row;
        var minCol = component.Runs.Min(run => run.StartColumn);
        var maxCol = component.Runs.Max(run => run.EndColumn);
        return (new RegionGeometry(RegionGeometryKind.Component,
            new PixelRect(minCol, minRow, maxCol - minCol + 1, maxRow - minRow + 1), index), null);
    }

    private static bool TryReadRectGeometry(JsonElement item, int width, int height, out PixelRect rect, out string? error)
    {
        rect = default;
        error = null;
        foreach (var nested in new[] { "rect", "bounds", "roi", "box", "rectangle", "region" })
        {
            if (!TryGetProperty(item, nested, out var element)) continue;
            if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                if (nested == "region") continue;
                error = "invalid-rect";
                return true;
            }
            if (!TryParseRectElement(element, out var x, out var y, out var w, out var h))
            {
                error = "invalid-rect";
                return true;
            }
            return TryClampRect(x, y, w, h, width, height, out rect, out error);
        }
        var hasDirect = HasAny(item, "x", "y", "width", "height", "w", "h", "x1", "y1", "x2", "y2", "left", "top", "right", "bottom");
        if (!hasDirect) return false;
        if (TryParseDirectRect(item, out var dx, out var dy, out var dw, out var dh))
            return TryClampRect(dx, dy, dw, dh, width, height, out rect, out error);
        error = "invalid-rect";
        return true;
    }

    private static bool TryParseRectElement(JsonElement element, out double x, out double y, out double w, out double h)
    {
        x = y = w = h = 0;
        if (element.ValueKind == JsonValueKind.Array)
        {
            var values = new List<double>(4);
            foreach (var value in element.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
                    return false;
                values.Add(number);
            }
            if (values.Count != 4) return false;
            x = values[0]; y = values[1]; w = values[2]; h = values[3];
            return true;
        }
        if (element.ValueKind != JsonValueKind.Object) return false;
        return TryParseDirectRect(element, out x, out y, out w, out h);
    }

    private static bool TryParseDirectRect(JsonElement item, out double x, out double y, out double w, out double h)
    {
        x = y = w = h = 0;
        if (TryReadDouble(item, out var rx, "x") && TryReadDouble(item, out var ry, "y")
            && TryReadDouble(item, out var rw, "width") && TryReadDouble(item, out var rh, "height"))
        {
            x = rx; y = ry; w = rw; h = rh;
            return true;
        }
        if (TryReadDouble(item, out rx, "x") && TryReadDouble(item, out ry, "y")
            && TryReadDouble(item, out rw, "w") && TryReadDouble(item, out rh, "h"))
        {
            x = rx; y = ry; w = rw; h = rh;
            return true;
        }
        if (TryReadDouble(item, out var x1, "x1") && TryReadDouble(item, out var y1, "y1")
            && TryReadDouble(item, out var x2, "x2") && TryReadDouble(item, out var y2, "y2"))
        {
            x = x1; y = y1; w = x2 - x1 + 1; h = y2 - y1 + 1;
            return true;
        }
        if (TryReadDouble(item, out var left, "left") && TryReadDouble(item, out var top, "top")
            && TryReadDouble(item, out var right, "right") && TryReadDouble(item, out var bottom, "bottom"))
        {
            x = left; y = top; w = right - left + 1; h = bottom - top + 1;
            return true;
        }
        if (TryReadDouble(item, out left, "left") && TryReadDouble(item, out top, "top")
            && TryReadDouble(item, out var widthFromLeft, "width") && TryReadDouble(item, out var heightFromTop, "height"))
        {
            x = left; y = top; w = widthFromLeft; h = heightFromTop;
            return true;
        }
        return false;
    }

    private static bool TryClampRect(double x, double y, double w, double h, int width, int height,
        out PixelRect rect, out string? error)
    {
        rect = default; error = null;
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(w) || !double.IsFinite(h)
            || w <= 0 || h <= 0)
        {
            error = "invalid-rect-size";
            return true;
        }
        var left = Math.Max(0d, Math.Floor(x));
        var top = Math.Max(0d, Math.Floor(y));
        var right = Math.Min(width, Math.Ceiling(x + w));
        var bottom = Math.Min(height, Math.Ceiling(y + h));
        if (right <= left || bottom <= top)
        {
            error = "rect-outside-image";
            return true;
        }
        var x0 = (int)left; var y0 = (int)top;
        var w0 = Math.Min(width - x0, (int)Math.Ceiling(right - left));
        var h0 = Math.Min(height - y0, (int)Math.Ceiling(bottom - top));
        if (w0 <= 0 || h0 <= 0)
        {
            error = "rect-outside-image";
            return true;
        }
        rect = new PixelRect(x0, y0, w0, h0);
        return true;
    }

    private static bool IsDisabled(JsonElement item)
    {
        if (TryReadBool(item, out var disabled, "disabled") && disabled) return true;
        if (TryReadBool(item, out var enabled, "enabled") && !enabled) return true;
        if (TryReadBool(item, out var skip, "skip") && skip) return true;
        if (TryReadBool(item, out var ignore, "ignore") && ignore) return true;
        var mode = ReadString(item, "mode")?.Trim().ToLowerInvariant();
        if (mode is "disabled" or "off" or "ignore" or "none") return true;
        foreach (var offsetKey in new[] { "offset", "threshold", "delta" })
        {
            if (!TryGetProperty(item, offsetKey, out var offsetEl)) continue;
            if (offsetEl.ValueKind == JsonValueKind.Null) return true;
            if (offsetEl.ValueKind == JsonValueKind.String
                && offsetEl.GetString()?.Trim().ToLowerInvariant() is "disabled" or "off" or "none") return true;
        }
        return false;
    }

    private static bool HasProperty(JsonElement item, string name)
        => TryGetProperty(item, name, out _);

    private static bool HasAny(JsonElement item, params string[] names)
    {
        foreach (var name in names) if (TryGetProperty(item, name, out _)) return true;
        return false;
    }

    private static bool TryGetProperty(JsonElement item, string name, out JsonElement value)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            if (item.TryGetProperty(name, out value)) return true;
            foreach (var property in item.EnumerateObject())
            {
                if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement item, string name)
        => TryGetProperty(item, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool TryReadBool(JsonElement item, out bool result, params string[] names)
    {
        result = false;
        foreach (var name in names)
        {
            if (!TryGetProperty(item, name, out var value)) continue;
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                result = value.GetBoolean();
                return true;
            }
            return false;
        }
        return false;
    }

    private static bool TryReadDouble(JsonElement item, out double result, params string[] names)
    {
        result = 0;
        foreach (var name in names)
        {
            if (!TryGetProperty(item, name, out var value)) continue;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out result)) return false;
            return double.IsFinite(result);
        }
        return false;
    }

    private static bool TryReadInteger(JsonElement item, out int result, params string[] names)
    {
        result = 0;
        if (!TryReadDouble(item, out var number, names)) return false;
        if (number != Math.Truncate(number) || number < int.MinValue || number > int.MaxValue) return false;
        result = (int)number;
        return true;
    }
}

internal sealed class DynamicThresholdRegionReport
{
    private readonly List<Dictionary<string, object?>> _entries = new();
    private readonly List<Dictionary<string, object?>> _invalidEntries;

    public DynamicThresholdRegionReport(IReadOnlyList<Dictionary<string, object?>> invalidEntries, IReadOnlyList<string> warnings)
    {
        _invalidEntries = new List<Dictionary<string, object?>>(invalidEntries);
        Warnings = new List<string>(warnings);
    }

    public List<string> Warnings { get; }
    public int AppliedCount => _entries.Count(entry => Equals(entry["status"], "applied"));
    public int DisabledCount => _entries.Count(entry => Equals(entry["status"], "disabled"));
    public int SkippedCount => _entries.Count(entry => Equals(entry["status"], "skipped")) + _invalidEntries.Count;

    public void AddApplied(RegionOverrideSpec spec, PixelRect rect, bool disabled,
        RegionOverrideStats stats, string warning)
    {
        var geometry = new Dictionary<string, object?>
        {
            ["type"] = spec.Geometry?.Kind == RegionGeometryKind.Component ? "component" : "rect",
            ["x"] = rect.X, ["y"] = rect.Y, ["width"] = rect.Width, ["height"] = rect.Height
        };
        if (spec.Geometry?.Kind == RegionGeometryKind.Component)
            geometry["componentIndex"] = spec.Geometry.ComponentIndex;
        var entry = new Dictionary<string, object?>
        {
            ["index"] = spec.Index,
            ["name"] = spec.Name,
            ["status"] = disabled ? "disabled" : "applied",
            ["offset"] = spec.Offset is { } offset && double.IsFinite(offset) ? Math.Round(offset, 6) : null,
            ["polarity"] = spec.Polarity,
            ["requestedPolarity"] = spec.RequestedPolarity,
            ["disabled"] = disabled,
            ["geometry"] = geometry,
            ["pixelCount"] = stats.PixelCount,
            ["clearedDetectedPixels"] = stats.ClearedPixels,
            ["detectedPixels"] = stats.DetectedPixels,
            ["effectiveThresholdMin"] = RoundFinite(stats.MinEffectiveThreshold),
            ["effectiveThresholdMax"] = RoundFinite(stats.MaxEffectiveThreshold),
            ["effectiveThresholdMean"] = RoundFinite(stats.MeanEffectiveThreshold),
            ["warning"] = warning
        };
        _entries.Add(entry);
        Warnings.Add(warning);
    }

    public string BuildJson(double globalOffset, string globalPolarity, string backgroundEstimator,
        long globalDetectedPixels, long finalDetectedPixels, double finalArea, long finalCount)
    {
        var allEntries = new List<Dictionary<string, object?>>(_entries.Count + _invalidEntries.Count);
        allEntries.AddRange(_entries);
        allEntries.AddRange(_invalidEntries);
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["globalOffset"] = RoundFinite(globalOffset),
            ["globalPolarity"] = globalPolarity,
            ["backgroundEstimator"] = backgroundEstimator,
            ["globalDetectedPixels"] = globalDetectedPixels,
            ["finalDetectedPixels"] = finalDetectedPixels,
            ["finalRegionArea"] = RoundFinite(finalArea),
            ["finalRegionCount"] = finalCount,
            ["regionCount"] = allEntries.Count,
            ["appliedRegionCount"] = AppliedCount,
            ["disabledRegionCount"] = DisabledCount,
            ["skippedRegionCount"] = SkippedCount,
            ["regions"] = allEntries
        };
        return JsonSerializer.Serialize(payload);
    }

    private static double? RoundFinite(double value)
        => double.IsFinite(value) ? Math.Round(value, 6) : null;
}