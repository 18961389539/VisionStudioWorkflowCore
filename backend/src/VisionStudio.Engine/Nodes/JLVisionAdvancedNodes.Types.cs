using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class AdvancedJl
{
    internal sealed class OwnedOutputs : Dictionary<string, VisionValue>, IDisposable
    {
        internal bool Transferred { get; set; }
        public void Dispose()
        {
            if (Transferred) return;
            foreach (var owner in Values.Select(v => v.Value).OfType<IDisposable>().Distinct()) owner.Dispose();
        }
    }
    internal static double Number(NodeDefinition node, string name, double fallback, double min = -1e9, double max = 1e9)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || value < min || value > max)
            throw new InvalidOperationException($"{name} 必须在 {min}..{max} 范围内且为有限数值。");
        return value;
    }
    internal static int Integer(NodeDefinition node, string name, int fallback, int min = 0, int max = 100000)
    {
        var value = Number(node, name, fallback, min, max);
        if (value != Math.Truncate(value)) throw new InvalidOperationException($"{name} 必须为整数。");
        return (int)value;
    }
    internal static int OddInteger(NodeDefinition node, string name, int fallback, int min, int max)
    {
        var value = Integer(node, name, fallback, min, max);
        if (value % 2 == 0) throw new InvalidOperationException($"{name} 必须为 {min}..{max} 内的奇数，不会自动更改窗口尺寸。");
        return value;
    }
    internal static string Choice(NodeDefinition node, string name, string fallback, params string[] choices)
    {
        var value = node.GetString(name, fallback).Trim();
        if (!choices.Contains(value, StringComparer.Ordinal)) throw new InvalidOperationException($"{name}: {string.Join(" / ", choices)}。");
        return value;
    }
    internal static VisionValue Image(JlImage image) => VisionValue.Image(VisionImage.Own(JLVisionImages.ToMat(image)));
    internal static JlImage Source(NodeExecutionContext context, bool color = false)
    {
        var source = context.RequireImage("image");
        var image = JLVisionImages.FromMat(source.Mat);
        try
        {
            using var channels = image.CountChannels();
            if (color && channels.I != 3) throw new InvalidOperationException("此操作需要三通道彩色图像。");
            if (!color && channels.I == 3) { var gray = image.Rgb1ToGray(); image.Dispose(); return gray; }
            return image;
        }
        catch { image.Dispose(); throw; }
    }
    internal static string Json(object value) => JsonSerializer.Serialize(value);
    internal static NodeExecutorResult Result(NodeDefinition node, string operation, Dictionary<string, VisionValue> outputs)
    {
        if (!outputs.ContainsKey("diagnostics")) outputs["diagnostics"] = VisionValue.String(Json(new { operation, backend = "jlvision" }));
        var result = new NodeExecutorResult(outputs, new Dictionary<string, object?> { ["algorithmBackend"] = "jlvision", ["operator"] = operation });
        if (outputs is OwnedOutputs owned) owned.Transferred = true;
        return result;
    }
    internal static VisionPoint2D[] Points(JlTuple rows, JlTuple columns)
    {
        if (rows.Length != columns.Length || rows.Length > 2000000) throw new InvalidOperationException("原生点坐标数量无效或超出预算。");
        var points = Enumerable.Range(0, rows.Length).Select(i => new VisionPoint2D(columns[i].D, rows[i].D)).ToArray();
        if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) throw new InvalidOperationException("原生算法返回非有限坐标。");
        return points;
    }
    internal static double[] TupleNumbers(JlTuple tuple) => Enumerable.Range(0, tuple.Length).Select(i => tuple[i].D).ToArray();
    internal static JlTuple Tuple(string json, string name, bool mixed = false)
    {
        JsonElement[] values;
        try { values = JsonSerializer.Deserialize<JsonElement[]>(json) ?? []; }
        catch (JsonException ex) { throw new InvalidOperationException($"{name} 必须为 JSON 数组。", ex); }
        if (values.Length == 0 || values.Length > 10000) throw new InvalidOperationException($"{name} 不能为空，最多 10000 项。");
        return new JlTuple(values.Select(v => v.ValueKind == JsonValueKind.String && mixed ? (object)v.GetString()! :
            v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? (object)n :
            throw new InvalidOperationException($"{name} 含有无效元素。")).ToArray());
    }
}
