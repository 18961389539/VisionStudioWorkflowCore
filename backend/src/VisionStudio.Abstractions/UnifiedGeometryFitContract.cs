using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionStudio.Abstractions;

public sealed record UnifiedGeometryPoint(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y);

public sealed record UnifiedGeometryUncertainty(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("radius"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Radius = null,
    [property: JsonPropertyName("semiMajor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SemiMajor = null,
    [property: JsonPropertyName("semiMinor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SemiMinor = null,
    [property: JsonPropertyName("angle"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Angle = null,
    [property: JsonPropertyName("offset"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Offset = null);

public sealed record UnifiedGeometryFitResult(
    [property: JsonPropertyName("geometryType")] string GeometryType,
    [property: JsonPropertyName("found")] bool Found,
    [property: JsonPropertyName("center"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnifiedGeometryPoint? Center,
    [property: JsonPropertyName("radius"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Radius,
    [property: JsonPropertyName("semiMajor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SemiMajor,
    [property: JsonPropertyName("semiMinor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SemiMinor,
    [property: JsonPropertyName("angle"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Angle,
    [property: JsonPropertyName("length"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Length,
    [property: JsonPropertyName("startPoint"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnifiedGeometryPoint? StartPoint,
    [property: JsonPropertyName("endPoint"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnifiedGeometryPoint? EndPoint,
    [property: JsonPropertyName("residual")] double Residual,
    [property: JsonPropertyName("maxResidual")] double MaxResidual,
    [property: JsonPropertyName("inlierRatio")] double InlierRatio,
    [property: JsonPropertyName("outlierRatio")] double OutlierRatio,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("uncertainty"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnifiedGeometryUncertainty? Uncertainty,
    [property: JsonPropertyName("pointCount")] int PointCount,
    [property: JsonPropertyName("inlierCount")] int InlierCount,
    [property: JsonPropertyName("outlierCount")] int OutlierCount,
    [property: JsonPropertyName("minValidPoints")] int MinValidPoints,
    [property: JsonPropertyName("maxResidualLimit")] double MaxResidualLimit,
    [property: JsonPropertyName("fitMethod")] string FitMethod,
    [property: JsonPropertyName("isDegenerate")] bool IsDegenerate,
    [property: JsonPropertyName("degenerateReason")] string DegenerateReason,
    [property: JsonPropertyName("failureReason")] string FailureReason,
    [property: JsonPropertyName("coordinateSystem")] string CoordinateSystem,
    [property: JsonPropertyName("calibrationVersion")] string CalibrationVersion,
    [property: JsonPropertyName("pointSource")] string PointSource,
    [property: JsonPropertyName("roiCropped")] bool RoiCropped)
{
    public const string SchemaVersion = "1.0";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static UnifiedGeometryFitResult? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<UnifiedGeometryFitResult>(json, JsonOptions);
    }
}
