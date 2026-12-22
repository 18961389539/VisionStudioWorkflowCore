using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ImageRegisterNode
{

    private static double[] ParseMatrixJson(string text)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(text); }
        catch (JsonException ex) { throw new InvalidOperationException($"image.register.matrixInvalid: transformMatrixJson is not valid JSON: {ex.Message}", ex); }
        using (document)
        {
            var root = document.RootElement;
            double[] values;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var items = root.EnumerateArray().ToArray();
                if (items.Length == 9 && items.All(item => item.ValueKind == JsonValueKind.Number))
                    values = items.Select(item => item.GetDouble()).ToArray();
                else if (items.Length == 6 && items.All(item => item.ValueKind == JsonValueKind.Number))
                {
                    var flat = items.Select(item => item.GetDouble()).ToArray();
                    values = [flat[0], flat[1], flat[2], flat[3], flat[4], flat[5], 0, 0, 1];
                }
                else if (items.Length is 2 or 3 && items.All(item => item.ValueKind == JsonValueKind.Array))
                {
                    var rows = items.Select(row => row.EnumerateArray().ToArray()).ToArray();
                    if (rows.All(row => row.All(item => item.ValueKind == JsonValueKind.Number)))
                    {
                        if (rows.Length == 3 && rows.All(row => row.Length == 3))
                            values = rows.SelectMany(row => row.Select(item => item.GetDouble())).ToArray();
                        else if (rows.Length == 2 && rows.All(row => row.Length == 3))
                        {
                            var flat = rows.SelectMany(row => row.Select(item => item.GetDouble())).ToArray();
                            values = [flat[0], flat[1], flat[2], flat[3], flat[4], flat[5], 0, 0, 1];
                        }
                        else throw new InvalidOperationException("image.register.matrixInvalid: nested transformMatrixJson must be 2x3 (affine) or 3x3 (homography).");
                    }
                    else throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson must contain finite numbers.");
                }
                else throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson must be a flat 6/9 number array or 2x3/3x3 nested array.");
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("matrix", out var matrixElement) ||
                    root.TryGetProperty("homography", out matrixElement) ||
                    root.TryGetProperty("transformMatrix", out matrixElement))
                    return ParseMatrixJson(matrixElement.GetRawText());
                if (root.TryGetProperty("row0", out var row0) && root.TryGetProperty("row1", out var row1) && root.TryGetProperty("row2", out var row2))
                {
                    static double[] Row(JsonElement row)
                    {
                        if (row.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("image.register.matrixInvalid: matrix row must be an array.");
                        var values = row.EnumerateArray().ToArray();
                        if (values.Length != 3 || values.Any(item => item.ValueKind != JsonValueKind.Number))
                            throw new InvalidOperationException("image.register.matrixInvalid: matrix row must contain 3 finite numbers.");
                        return values.Select(item => item.GetDouble()).ToArray();
                    }
                    values = [.. Row(row0), .. Row(row1), .. Row(row2)];
                }
                else throw new InvalidOperationException("image.register.matrixInvalid: object transformMatrixJson must contain matrix/homography or row0/row1/row2.");
            }
            else throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson must be a JSON array or object.");
            if (values.Length != 9 || values.Any(value => !double.IsFinite(value)))
                throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson must contain 9 finite numbers.");
            if (!ImageRegistrationAlgorithms.NormalizeMatrix(values, out var normalized))
                throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson is singular or cannot be normalized.");
            return normalized;
        }
    }

    private static IReadOnlyList<VisionPoint2D> ParsePointsJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("image.register.pointsInvalid: pointsJson must be a JSON array.");
            var result = new List<VisionPoint2D>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                double x;
                double y;
                if (item.ValueKind == JsonValueKind.Array)
                {
                    var values = item.EnumerateArray().ToArray();
                    if (values.Length < 2 || values[0].ValueKind != JsonValueKind.Number || values[1].ValueKind != JsonValueKind.Number)
                        throw new InvalidOperationException("image.register.pointsInvalid: each point array must contain [x,y] finite numbers.");
                    x = values[0].GetDouble();
                    y = values[1].GetDouble();
                }
                else if (item.ValueKind == JsonValueKind.Object &&
                         (item.TryGetProperty("x", out var xElement) || item.TryGetProperty("X", out xElement)) &&
                         (item.TryGetProperty("y", out var yElement) || item.TryGetProperty("Y", out yElement)) &&
                         xElement.ValueKind == JsonValueKind.Number && yElement.ValueKind == JsonValueKind.Number)
                {
                    x = xElement.GetDouble();
                    y = yElement.GetDouble();
                }
                else throw new InvalidOperationException("image.register.pointsInvalid: each point must be [x,y] or {x,y} with finite numbers.");
                if (!double.IsFinite(x) || !double.IsFinite(y))
                    throw new InvalidOperationException("image.register.pointsInvalid: point coordinates must be finite.");
                result.Add(new VisionPoint2D(x, y));
            }
            return result;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"image.register.pointsInvalid: pointsJson is not valid JSON: {ex.Message}", ex);
        }
    }

    private static bool HasParameter(NodeDefinition node, string name)
    {
        if (node.Parameters is null) return false;
        foreach (var key in node.Parameters.Keys)
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static JsonElement? RawParameter(NodeDefinition node, params string[] names)
    {
        if (node.Parameters is null) return null;
        foreach (var name in names)
        {
            if (node.Parameters.TryGetValue(name, out var exact)) return exact;
            foreach (var pair in node.Parameters)
                if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        }
        return null;
    }

    private static string? RawString(NodeDefinition node, params string[] names)
    {
        var raw = RawParameter(node, names);
        if (raw is null) return null;
        return raw.Value.ValueKind switch
        {
            JsonValueKind.String => raw.Value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => raw.Value.GetRawText()
        };
    }

    private static bool? RawBool(NodeDefinition node, params string[] names)
    {
        var raw = RawParameter(node, names);
        if (raw is null) return null;
        if (raw.Value.ValueKind == JsonValueKind.True) return true;
        if (raw.Value.ValueKind == JsonValueKind.False) return false;
        if (raw.Value.ValueKind == JsonValueKind.String && bool.TryParse(raw.Value.GetString(), out var parsed)) return parsed;
        return null;
    }

    private static double? RawDouble(NodeDefinition node, params string[] names)
    {
        var raw = RawParameter(node, names);
        if (raw is null) return null;
        if (raw.Value.ValueKind == JsonValueKind.Number && raw.Value.TryGetDouble(out var number)) return number;
        if (raw.Value.ValueKind == JsonValueKind.String && double.TryParse(raw.Value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static int? RawInt(NodeDefinition node, params string[] names)
    {
        var value = RawDouble(node, names);
        if (value is null || !double.IsFinite(value.Value)) return null;
        return (int)Math.Round(value.Value);
    }

    private static string ResolveAliasIfCanonicalAbsent(NodeDefinition node, string canonicalName, string canonicalValue, params string[] aliases)
    {
        if (HasParameter(node, canonicalName)) return canonicalValue;
        var alias = RawString(node, aliases);
        return string.IsNullOrWhiteSpace(alias) ? canonicalValue : alias;
    }

    private TemplateOutcome RunTemplateRegistration(
        NodeDefinition node, VisionImage source, VisionImage reference, CancellationToken cancellationToken)
    {
        var x = node.GetInt("x", 0); var y = node.GetInt("y", 0);
        var width = node.GetInt("width", 0); var height = node.GetInt("height", 0);
        if (width == 0) width = reference.Width - x;
        if (height == 0) height = reference.Height - y;
        var range = node.GetDouble("angleRangeDeg", 15); var step = node.GetDouble("angleStepDeg", 1); var score = node.GetDouble("minScore", .7);
        if (x < 0 || y < 0 || width < 8 || height < 8 || (long)x + width > reference.Width || (long)y + height > reference.Height || width > source.Width || height > source.Height)
            throw new InvalidOperationException("Reference patch must be at least 8x8, inside the reference, and fit in the scene.");
        if (!double.IsFinite(range) || range is < 0 or > 180 || !double.IsFinite(step) || step is < .1 or > 30 || !double.IsFinite(score) || score is <= 0 or > 1)
            throw new InvalidOperationException("Invalid registration angle range, step or minimum score.");
        using var referenceNative = JLVisionImages.FromMat(reference.Mat);
        using var patchNative = referenceNative.CropRectangle1(y, x, y + height - 1, x + width - 1);
        using var patch = VisionImage.Own(JLVisionImages.ToMat(patchNative));
        using (var native = JLVisionImages.FromMat(patch.Mat))
        using (var channels = native.CountChannels())
        using (var gray = channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray())
        using (var domain = gray.GetDomain())
        {
            _ = gray.Intensity(domain, out double deviation);
            if (deviation < 1e-6)
                return new TemplateOutcome(false, 0, null, 0, 0, 0, $"{x},{y},{width},{height}", x, y, width, height, range, step, 0, 0, false, double.NaN, null,
                    Missing("reference-patch-has-no-texture", x, y, width, height, range, step), null);
        }
        var parameters = new Dictionary<string, JsonElement>
        {
            ["angleRangeDeg"] = JsonSerializer.SerializeToElement(range), ["angleStepDeg"] = JsonSerializer.SerializeToElement(step),
            ["minScore"] = JsonSerializer.SerializeToElement(score)
        };
        var match = JLVisionMatching.Execute(new(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source), ["template"] = VisionValue.Image(patch) }),
            new NodeDefinition(node.Id, "match.template", null, null, parameters), false, cancellationToken);
        if (!match.Outputs["found"].Require<bool>("found"))
        {
            var reason = "angle-window-no-candidate";
            if (match.Summary.TryGetValue("rawCandidateCount", out var raw) && Convert.ToInt64(raw) > 0)
                reason = "score-below-minimum";
            else
            {
                var diagnosticParameters = new Dictionary<string, JsonElement>(parameters) { ["minScore"] = JsonSerializer.SerializeToElement(0d) };
                var diagnostic = JLVisionMatching.Execute(
                    new(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source), ["template"] = VisionValue.Image(patch) }),
                    new NodeDefinition(node.Id, "match.template", null, null, diagnosticParameters), false, cancellationToken);
                if (diagnostic.Outputs["found"].Require<bool>("found") ||
                    diagnostic.Summary.TryGetValue("rawCandidateCount", out var diagnosticRaw) && Convert.ToInt64(diagnosticRaw) > 0)
                    reason = "score-below-minimum";
            }
            return new TemplateOutcome(false, 0, null, 0, 0, 0, $"{x},{y},{width},{height}", x, y, width, height, range, step, 0, 0, false, double.NaN, null,
                Missing(reason, x, y, width, height, range, step), null);
        }
        var angle = match.Outputs["angle"].Require<double>("angle") * Math.PI / 180;
        var c = Math.Cos(angle); var s = Math.Sin(angle);
        var halfX = (width - 1) / 2d; var halfY = (height - 1) / 2d;
        var centerX = match.Outputs["x"].Require<double>("x") + Math.Abs(c) * halfX + Math.Abs(s) * halfY;
        var centerY = match.Outputs["y"].Require<double>("y") + Math.Abs(s) * halfX + Math.Abs(c) * halfY;
        var refineOffsetX = 0d; var refineOffsetY = 0d; var refined = false;
        var refinementScore = double.NaN; string? refineRejectedReason = null;
        if (node.GetBool("subpixelRefine", false) && Math.Abs(match.Outputs["angle"].Require<double>("angle")) <= 5)
        {
            using var sceneGray = RecognitionImageHelpers.ToGray8(source.Mat);
            using var patchGray = RecognitionImageHelpers.ToGray8(patch.Mat);
            sceneGray.GetArray(out byte[] sceneBytes); patchGray.GetArray(out byte[] patchBytes);
            var originX = (int)Math.Round(match.Outputs["x"].Require<double>("x"));
            var originY = (int)Math.Round(match.Outputs["y"].Require<double>("y"));
            var refinement = RegistrationRefinement.Refine(sceneBytes, source.Width, patchBytes, width, height, originX, originY);
            refinementScore = refinement.RecomputedScore;
            if (!refinement.LocalMaximum)
                refineRejectedReason = "peak-not-local-maximum";
            else if (refinement.RecomputedScore < score - 1e-12)
                refineRejectedReason = "refined-score-below-minimum";
            else if (refinement.PeakScore > 0)
            {
                refineOffsetX = refinement.OffsetX; refineOffsetY = refinement.OffsetY; refined = true;
                centerX += refineOffsetX; centerY += refineOffsetY;
            }
        }
        var transform = new VisionTransform2D("CurrentImage", "ReferenceImage", "px", c, -s, x + halfX - c * centerX + s * centerY,
            s, c, y + halfY - s * centerX - c * centerY, 0, 0, 1);
        cancellationToken.ThrowIfCancellationRequested();
        return new TemplateOutcome(true, match.Outputs["score"].Require<double>("score"), transform,
            match.Outputs["angle"].Require<double>("angle"), centerX, centerY, $"{x},{y},{width},{height}",
            x, y, width, height, range, step, refineOffsetX, refineOffsetY, refined, refinementScore, refineRejectedReason, null, match.Overlays);
    }

    private static NodeExecutorResult Missing(string reason, int x, int y, int width, int height, double range, double step)
    {
        var templateBox = $"{x},{y},{width},{height}";
        var diag = CoordinateValidation.Diagnostics("image.register", ("found", false), ("reason", reason),
            ("templateBox", templateBox), ("patchX", x), ("patchY", y), ("patchWidth", width), ("patchHeight", height),
            ("angleRangeDeg", range), ("angleStepDeg", step), ("angleWindowCoveredDeg", range * 2));
        return new(new Dictionary<string, VisionValue>
        { ["found"] = VisionValue.Boolean(false), ["score"] = VisionValue.Double(0), ["reason"] = VisionValue.String(reason),
          ["templateBox"] = VisionValue.String(templateBox), ["diagnostics"] = VisionValue.String(diag) },
        new Dictionary<string, object?> { ["found"] = false, ["reason"] = reason, ["templateBox"] = templateBox,
            ["angleRangeDeg"] = range, ["angleStepDeg"] = step, ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag });
    }
}
