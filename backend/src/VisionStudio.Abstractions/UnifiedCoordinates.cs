using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionStudio.Abstractions;

/// <summary>
/// Orientation convention of a coordinate frame. This is frame-level metadata, not a per-point property:
/// every point stamped with the same frame name must agree on it.
/// </summary>
public enum VisionCoordinateHandedness
{
    /// <summary>Not declared by the frame contract. Geometry that depends on orientation must not assume one.</summary>
    Unspecified = 0,
    RightHanded = 1,
    LeftHanded = 2
}

/// <summary>
/// 1-sigma uncertainty of a coordinate, expressed in the same unit as the coordinate's X/Y/Z values.
/// SigmaZ is 0 for planar (2D) points. Confidence is optional and, when present, is in (0, 1].
/// </summary>
public readonly record struct VisionCoordinateUncertainty(
    double SigmaX,
    double SigmaY = 0,
    double SigmaZ = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Confidence = null)
{
    /// <summary>No positional uncertainty is known (all sigmas zero).</summary>
    public static VisionCoordinateUncertainty None => default;

    public bool IsWellFormed =>
        double.IsFinite(SigmaX) && SigmaX >= 0 &&
        double.IsFinite(SigmaY) && SigmaY >= 0 &&
        double.IsFinite(SigmaZ) && SigmaZ >= 0 &&
        (Confidence is null || (double.IsFinite(Confidence.Value) && Confidence.Value > 0 && Confidence.Value <= 1));

    public double MaxSigma => Math.Max(SigmaX, Math.Max(SigmaY, SigmaZ));

    public static VisionCoordinateUncertainty RequireWellFormed(VisionCoordinateUncertainty value, string name)
    {
        if (!value.IsWellFormed)
            throw new InvalidOperationException(
                $"{name} uncertainty must have finite non-negative sigmaX/sigmaY/sigmaZ and confidence in (0,1] when present; " +
                $"got sigmaX={value.SigmaX}, sigmaY={value.SigmaY}, sigmaZ={value.SigmaZ}, confidence={value.Confidence}.");
        return value;
    }
}

/// <summary>
/// Definition of a named coordinate frame. Points only carry the frame name; origin, axis directions and
/// handedness are declared once here so that all producers/consumers agree on what the name means.
/// </summary>
public sealed record VisionFrameContract(
    string Name,
    string Unit,
    string Origin,
    string XAxis,
    string YAxis,
    string ZAxis,
    VisionCoordinateHandedness Handedness = VisionCoordinateHandedness.Unspecified,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? UnitPerPixel = null)
{
    public const string SchemaVersion = "1.0";

    public VisionFrameContract Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) throw new InvalidOperationException("frame contract name must be non-empty.");
        if (string.IsNullOrWhiteSpace(Unit)) throw new InvalidOperationException($"frame '{Name}' contract unit must be non-empty.");
        if (string.IsNullOrWhiteSpace(Origin)) throw new InvalidOperationException($"frame '{Name}' contract origin definition must be non-empty.");
        if (string.IsNullOrWhiteSpace(XAxis) || string.IsNullOrWhiteSpace(YAxis) || string.IsNullOrWhiteSpace(ZAxis))
            throw new InvalidOperationException($"frame '{Name}' contract must define X/Y/Z axis directions (use 'n/a' for an unused planar axis).");
        if (Handedness is not (VisionCoordinateHandedness.Unspecified or VisionCoordinateHandedness.RightHanded or VisionCoordinateHandedness.LeftHanded))
            throw new InvalidOperationException($"frame '{Name}' contract has an unknown handedness value {(int)Handedness}.");
        if (UnitPerPixel is { } scale && (!double.IsFinite(scale) || scale <= 0))
            throw new InvalidOperationException($"frame '{Name}' contract unitPerPixel must be finite and > 0 when present.");
        return this;
    }

    public static VisionFrameContract Parse(string? json, string name = "frameContractJson")
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidOperationException($"{name} is required.");
        try
        {
            var contract = JsonSerializer.Deserialize<VisionFrameContract>(json, UnifiedCoordinateContract.Json)
                ?? throw new InvalidOperationException("JSON payload is null.");
            return contract.Validate();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{name} is not valid JSON: {ex.Message}");
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, UnifiedCoordinateContract.Json);
}

/// <summary>
/// Canonical graph/API coordinate contract: x, y, z, frame, unit, timestamp, valid, uncertainty,
/// plus optional calibration provenance (calibrationId, calibrationVersion).
/// Every coordinate-bearing value can be converted to/from this shape; it is the single place where
/// frame/unit/timestamp/validity/uncertainty/calibration provenance are defined so producers cannot
/// silently drop them. The calibration fields are optional (null for uncalibrated literal/pixel points)
/// and omitted from JSON when unset, so existing payloads and clients stay compatible.
/// </summary>
public readonly record struct VisionCoordinate(
    double X,
    double Y,
    double Z,
    string Frame,
    string Unit,
    DateTimeOffset? Timestamp,
    bool Valid,
    VisionCoordinateUncertainty Uncertainty,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CalibrationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CalibrationVersion = null)
{
    public const string SchemaVersion = "1.0";

    public static VisionCoordinate Create(
        double x, double y, double z, string frame, string unit,
        DateTimeOffset? timestamp = null,
        bool valid = true,
        VisionCoordinateUncertainty uncertainty = default) =>
        new(x, y, z, frame, unit, timestamp, valid, uncertainty);

    public static VisionCoordinate FromPoint2D(VisionCoordinatePoint2D point) =>
        new(point.X, point.Y, point.Z, point.Frame, point.Unit, point.Timestamp, point.Valid,
            point.Uncertainty ?? VisionCoordinateUncertainty.None);

    public static VisionCoordinate FromPoint3D(VisionCoordinatePoint3D point) =>
        new(point.X, point.Y, point.Z, point.Frame, point.Unit, point.Timestamp, point.Valid,
            point.Uncertainty ?? VisionCoordinateUncertainty.None);

    public static VisionCoordinate FromPose2D(VisionCoordinatePose2D pose) =>
        new(pose.X, pose.Y, pose.Z, pose.Frame, pose.Unit, pose.Timestamp, pose.Valid,
            pose.Uncertainty ?? VisionCoordinateUncertainty.None);

    public static VisionCoordinate FromPose3D(VisionCoordinatePose3D pose) =>
        new(pose.X, pose.Y, pose.Z, pose.Frame, pose.Unit, pose.Timestamp, pose.Valid,
            pose.Uncertainty ?? VisionCoordinateUncertainty.None);

    public VisionCoordinatePoint2D ToPoint2D() =>
        new(X, Y, Frame, Unit, Z, Timestamp, Valid, Uncertainty);

    public VisionCoordinatePoint3D ToPoint3D() =>
        new(X, Y, Z, Frame, Unit, Timestamp, Valid, Uncertainty);

    public VisionCoordinatePose2D ToPose2D(double thetaDeg) =>
        new(X, Y, thetaDeg, Frame, Unit, Z, Timestamp, Valid, Uncertainty);

    /// <summary>Return a copy with a new timestamp; used by transforms that re-stamp acquisition time.</summary>
    public VisionCoordinate WithTimestamp(DateTimeOffset? timestamp) => this with { Timestamp = timestamp };

    /// <summary>Return a copy with merged uncertainty; used by transform uncertainty propagation.</summary>
    public VisionCoordinate WithUncertainty(VisionCoordinateUncertainty uncertainty) => this with { Uncertainty = uncertainty };

    /// <summary>Return a copy stamped with the calibration provenance that produced/referenced it.</summary>
    public VisionCoordinate WithCalibration(string? calibrationId, string? calibrationVersion) =>
        this with { CalibrationId = calibrationId, CalibrationVersion = calibrationVersion };

    public bool IsWellFormed =>
        double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z) &&
        !string.IsNullOrWhiteSpace(Frame) && !string.IsNullOrWhiteSpace(Unit) &&
        Uncertainty.IsWellFormed &&
        (Timestamp is null || Timestamp.Value.Offset == TimeSpan.Zero);

    public string ToJson() => JsonSerializer.Serialize(this, UnifiedCoordinateContract.Json);

    public static VisionCoordinate Parse(string? json, string name = "coordinate")
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidOperationException($"{name} JSON is required.");
        try
        {
            var coordinate = JsonSerializer.Deserialize<VisionCoordinate?>(json, UnifiedCoordinateContract.Json)
                ?? throw new InvalidOperationException("JSON payload is null.");
            if (!coordinate.IsWellFormed)
                throw new InvalidOperationException($"{name} is not a well-formed unified coordinate: {coordinate}.");
            // valid=false is a recorded observation, not a parse error; geometry consumers call
            // RequireActiveCoordinate explicitly before using it.
            return coordinate;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{name} is not valid JSON: {ex.Message}");
        }
    }

    public VisionCoordinate RequireWellFormed(string name)
    {
        if (!IsWellFormed)
            throw new InvalidOperationException(
                $"{name} is not a well-formed unified coordinate: x={X}, y={Y}, z={Z}, frame='{Frame}', unit='{Unit}', " +
                $"timestamp={Timestamp:o}, valid={Valid}, uncertainty={Uncertainty}.");
        if (!Valid)
            throw new InvalidOperationException($"{name} is marked invalid and cannot be used as a geometry input.");
        return this;
    }
}

/// <summary>Serialization and validation rules shared by all coordinate contract payloads.</summary>
public static class UnifiedCoordinateContract
{
    /// <summary>Web defaults give camelCase names and ISO-8601 timestamps matching the published JSON shape.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public const string ExampleJson =
        """
        {
          "x": 120.5,
          "y": 80.2,
          "z": 0,
          "frame": "camera_1",
          "unit": "px",
          "timestamp": "2026-12-18T10:00:00Z",
          "valid": true,
          "uncertainty": { "sigmaX": 0.02, "sigmaY": 0.02, "sigmaZ": 0.05 }
        }
        """;

    public static VisionCoordinate ParseExample() => VisionCoordinate.Parse(ExampleJson, "example");
}
