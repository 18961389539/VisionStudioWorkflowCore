using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace VisionStudio.Abstractions;

/// <summary>
/// Graph-visible payload types. Native implementation objects remain in-process behind VisionValue.
/// </summary>
public enum VisionDataType
{
    Control,
    Any,
    Image,
    FrameSet,
    Double,
    Integer,
    Boolean,
    String,
    Point2D,
    Line2D,
    Pose2D,
    Rectangle2D,
    Circle,
    Contour,
    DetectionList,
    Transform2D,
    FrameTree2D,
    CoordinatePoint2D,
    CoordinateLine2D,
    CoordinatePose2D,
    RobotTarget2D,
    DeviceTagValue,
    Measurement,
    // Append new types to preserve numeric values used by existing compiled plugins.
    ContourProperties,
    Roi,
    Region,
    DomainImage,
    Transform3D,
    CoordinatePoint3D,
    MetrologyResults,
    // 2026-10-26：通用列表类型。此前只有 DetectionList 一种集合，导致统计/点集类节点无法在图上传递多值。
    NumberList,
    PointList,
    // 2026-11-10：JSON / 表格 / 文本列表。补齐缺口分析里"列表类型只有 3 个"的结构性缺口。
    StringList,
    Table,
    Json,
    // 2026-12-17：标定平面映射引用。把同源行/列坐标图与契约元数据封成一个可校验值，
    // 生成映射与引用映射各用一个端口，避免 mapRows/mapColumns/mapInfo 三路错接。
    PlaneMap,
    // 2026-12-18：三维位姿（平移 + 单位四元数）。与 Pose2D/CoordinatePose2D 分开声明，
    // 使端口类型本身就能区分二维与三维位姿，不依赖参数约定。
    CoordinatePose3D,
    // 2026-12-18：三维带坐标系直线/线段（两个 CoordinatePoint3D 端点；无限直线由端点定义的基点+方向表示）。
    CoordinateLine3D
}

/// <summary>
/// Engine-neutral image handle. A plugin may reference its own native image package and inspect NativeImage
/// without taking a compile-time dependency on VisionStudio.Engine.
/// </summary>
public interface IVisionImage
{
    int Width { get; }
    int Height { get; }
    object NativeImage { get; }
}


public sealed record VisionFrameSetFrameInfo(
    string CameraId,
    long Sequence,
    DateTimeOffset HostTimestamp,
    long? DeviceTimestampNs,
    long? TriggerId,
    string PixelFormat);

/// <summary>
/// Graph-visible synchronized multi-camera frame set. Implementations own the contained image resources.
/// </summary>
public interface IVisionFrameSet
{
    string GroupId { get; }
    string TimestampBasis { get; }
    double TriggerSkewUs { get; }
    bool WithinTolerance { get; }
    IReadOnlyDictionary<string, IVisionImage> Images { get; }
    IReadOnlyDictionary<string, VisionFrameSetFrameInfo> Frames { get; }
}

public readonly record struct VisionPoint2D(double X, double Y);
public readonly record struct VisionLine2D(VisionPoint2D Start, VisionPoint2D End)
{
    public double Length => double.Hypot(End.X - Start.X, End.Y - Start.Y);
    public double AngleDeg => Math.Atan2(End.Y - Start.Y, End.X - Start.X) * 180.0 / Math.PI;
}
public readonly record struct VisionPose2D(double X, double Y, double ThetaDeg);

public sealed record VisionTransform2D(
    string SourceFrame,
    string TargetFrame,
    string TargetUnit,
    double H00, double H01, double H02,
    double H10, double H11, double H12,
    double H20, double H21, double H22,
    string SourceUnit = "px")
{
    public VisionPoint2D Apply(VisionPoint2D point)
    {
        var denominator = H20 * point.X + H21 * point.Y + H22;
        if (Math.Abs(denominator) < 1e-12)
            throw new InvalidOperationException("Transform2D produced a point at infinity.");
        return new VisionPoint2D(
            (H00 * point.X + H01 * point.Y + H02) / denominator,
            (H10 * point.X + H11 * point.Y + H12) / denominator);
    }

    public double ApplyAngleDeg(VisionPoint2D origin, double angleDeg)
    {
        var radians = angleDeg * Math.PI / 180.0;
        var p0 = Apply(origin);
        var p1 = Apply(new VisionPoint2D(origin.X + Math.Cos(radians), origin.Y + Math.Sin(radians)));
        return NormalizeAngleDeg(Math.Atan2(p1.Y - p0.Y, p1.X - p0.X) * 180.0 / Math.PI);
    }

    public double[] Matrix =>
    [
        H00, H01, H02,
        H10, H11, H12,
        H20, H21, H22
    ];

    public static double NormalizeAngleDeg(double angle)
    {
        while (angle > 180) angle -= 360;
        while (angle <= -180) angle += 360;
        return angle;
    }
}

/// <summary>Rigid row-major 4x4 homogeneous transform that maps coordinates from SourceFrame to TargetFrame.</summary>
public sealed record VisionTransform3D
{
    [JsonConstructor]
    public VisionTransform3D(string sourceFrame, string targetFrame, string unit, ImmutableArray<double> matrix)
    {
        if (matrix.IsDefault)
            throw new ArgumentNullException(nameof(matrix));
        SourceFrame = sourceFrame;
        TargetFrame = targetFrame;
        Unit = unit;
        Matrix = matrix;
    }

    public string SourceFrame { get; init; }
    public string TargetFrame { get; init; }
    public string Unit { get; init; }
    public ImmutableArray<double> Matrix { get; init; }

    public bool Equals(VisionTransform3D? other)
        => other is not null
        && string.Equals(SourceFrame, other.SourceFrame, StringComparison.Ordinal)
        && string.Equals(TargetFrame, other.TargetFrame, StringComparison.Ordinal)
        && string.Equals(Unit, other.Unit, StringComparison.Ordinal)
        && Matrix.AsSpan().SequenceEqual(other.Matrix.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SourceFrame, StringComparer.Ordinal);
        hash.Add(TargetFrame, StringComparer.Ordinal);
        hash.Add(Unit, StringComparer.Ordinal);
        foreach (var entry in Matrix) hash.Add(entry);
        return hash.ToHashCode();
    }
}

/// <summary>
/// Frame-aware planar point. X/Y/Frame/Unit are the historical contract; the trailing fields carry the
/// unified coordinate metadata (Z is 0 for planar points). All new fields are optional so compiled
/// plugins and existing workflows keep working unchanged.
/// </summary>
public readonly record struct VisionCoordinatePoint2D(
    double X, double Y, string Frame, string Unit,
    double Z = 0,
    DateTimeOffset? Timestamp = null,
    bool Valid = true,
    VisionCoordinateUncertainty? Uncertainty = null)
{
    public VisionCoordinate ToUnified() => VisionCoordinate.FromPoint2D(this);
}

/// <summary>Frame-aware 3D point with the same metadata contract as every other coordinate value.</summary>
public readonly record struct VisionCoordinatePoint3D(
    double X, double Y, double Z, string Frame, string Unit,
    DateTimeOffset? Timestamp = null,
    bool Valid = true,
    VisionCoordinateUncertainty? Uncertainty = null)
{
    public VisionCoordinate ToUnified() => VisionCoordinate.FromPoint3D(this);
}

public readonly record struct VisionCoordinateLine2D(VisionCoordinatePoint2D Start, VisionCoordinatePoint2D End)
{
    public double Length => double.Hypot(End.X - Start.X, End.Y - Start.Y);

    /// <summary>A coordinate line is only meaningful when both endpoints share frame/unit/time basis.</summary>
    public bool EndpointsCompatible =>
        string.Equals(Start.Frame, End.Frame, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Start.Unit, End.Unit, StringComparison.OrdinalIgnoreCase) &&
        Start.Timestamp == End.Timestamp;
}

/// <summary>Frame-aware 3D line or segment: both endpoints carry frame, unit and unified coordinate metadata.</summary>
public readonly record struct VisionCoordinateLine3D(VisionCoordinatePoint3D Start, VisionCoordinatePoint3D End)
{
    public double Length
    {
        get
        {
            var dx = End.X - Start.X; var dy = End.Y - Start.Y; var dz = End.Z - Start.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }

    public bool EndpointsCompatible =>
        string.Equals(Start.Frame, End.Frame, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Start.Unit, End.Unit, StringComparison.OrdinalIgnoreCase) &&
        Start.Timestamp == End.Timestamp;
}

/// <summary>Frame-aware 2D pose with the same metadata contract as every other coordinate value.</summary>
public readonly record struct VisionCoordinatePose2D(
    double X, double Y, double ThetaDeg, string Frame, string Unit,
    double Z = 0,
    DateTimeOffset? Timestamp = null,
    bool Valid = true,
    VisionCoordinateUncertainty? Uncertainty = null)
{
    public VisionCoordinate ToUnified() => VisionCoordinate.FromPose2D(this);
}

/// <summary>
/// Frame-aware 3D pose: translation (X/Y/Z in Frame/Unit) plus orientation as a canonical unit quaternion
/// (Qw, Qx, Qy, Qz; Hamilton convention, w first). The quaternion is an active rotation that maps the
/// pose's local axes into the named frame — the same convention as <see cref="VisionCoordinatePose2D"/>'s
/// ThetaDeg (counter-clockwise rotation of the local X axis). All new fields are optional so compiled
/// plugins and existing workflows keep working unchanged.
/// </summary>
public readonly record struct VisionCoordinatePose3D(
    double X, double Y, double Z,
    double Qw, double Qx, double Qy, double Qz,
    string Frame, string Unit,
    DateTimeOffset? Timestamp = null,
    bool Valid = true,
    VisionCoordinateUncertainty? Uncertainty = null)
{
    public VisionCoordinate ToUnified() => VisionCoordinate.FromPose3D(this);
}
/// <summary>
/// Robot target pose. It carries the same unified coordinate metadata as every other coordinate value;
/// the new fields are optional so existing API clients and compiled plugins stay compatible.
/// </summary>
public readonly record struct VisionRobotTarget2D(
    double X,
    double Y,
    double RDeg,
    string Frame,
    string Unit,
    string Robot,
    string GuidanceMode,
    double Z = 0,
    DateTimeOffset? Timestamp = null,
    bool Valid = true,
    VisionCoordinateUncertainty? Uncertainty = null)
{
    public VisionCoordinate ToUnified() =>
        new(X, Y, Z, Frame, Unit, Timestamp, Valid, Uncertainty ?? VisionCoordinateUncertainty.None);
}
public readonly record struct VisionDeviceTagValue(
    string DeviceId,
    string TagId,
    string DataType,
    object? Value,
    string Quality,
    DateTimeOffset Timestamp);
public readonly record struct VisionMeasurement(double Value, string Unit, string Kind)
{
    public string? Start { get; init; }
    public string? End { get; init; }
    public string? Metric { get; init; }
}

public readonly record struct VisionRectangle2D(double X, double Y, double Width, double Height, double AngleDeg = 0);
public readonly record struct VisionCircle(double X, double Y, double Radius);

/// <summary>A metrology object's typed result. Index refers to the authored object order, including failed objects.</summary>
public sealed record VisionMetrologyResult(int Index, string Name, string Kind, bool Found,
    VisionPoint2D? Center = null, VisionCircle? Circle = null, VisionLine2D? Line = null,
    VisionRectangle2D? Rectangle = null, VisionPose2D? Pose = null, double? ResidualPx = null,
    string? QualityStatus = null, bool? QualityKnown = null);

/// <summary>
/// 批次一（2026-10-13 节点补齐）：多目标检测结果条目——DetectionList 的负载元素。
/// Index 为**排序后的 0 基序号**（筛选/排序之后的顺序即下游看到的目标次序）。
/// </summary>
public readonly record struct VisionDetection(
    int Index,
    double X,
    double Y,
    double Width,
    double Height,
    double Area,
    double Perimeter,
    double Circularity,
    VisionCircle Circle,
    VisionRectangle2D BoundingBox,
    double? Confidence = null,
    int? ClassId = null,
    string? CoordinateFrame = null,
    int? SourceIndex = null);

/// <summary>表格值：列名 + 行（单元格保持 CSV 的文本表示）。</summary>
public sealed record VisionTable(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows);

/// <summary>JSON 值：保留原始文本，消费者按需解析。</summary>
public sealed record VisionJson(string Text);

/// <summary>
/// 标定平面映射引用：同源的行/列坐标图与契约元数据封成一个可校验值。
/// 生成映射节点产出它，应用映射节点只接收这一个端口，因此行图、列图与描述无法来自不同映射。
/// 该值拥有行/列图的释放责任；重复释放是安全的（底层图像句柄幂等释放）。
/// </summary>
public sealed class VisionPlaneMap : IDisposable
{
    public VisionPlaneMap(IVisionImage rows, IVisionImage columns, string contract)
    {
        Rows = rows ?? throw new ArgumentNullException(nameof(rows));
        Columns = columns ?? throw new ArgumentNullException(nameof(columns));
        Contract = contract ?? throw new ArgumentNullException(nameof(contract));
    }

    public IVisionImage Rows { get; }
    public IVisionImage Columns { get; }
    /// <summary>版本化 JSON 契约：源尺寸、输出尺寸、单位、像素间距、标定/内容指纹与来源帧。</summary>
    public string Contract { get; }
    public int Width => Rows.Width;
    public int Height => Rows.Height;

    public void Dispose()
    {
        (Rows as IDisposable)?.Dispose();
        (Columns as IDisposable)?.Dispose();
    }
}

/// <summary>Runtime payload tagged with its graph-visible type.</summary>
public sealed record VisionValue
{
    public VisionValue(VisionDataType type, object? value)
    {
        ValidateTagAndPayload(type, value);
        Type = type;
        Value = value;
    }

    public VisionDataType Type { get; init; }
    public object? Value { get; init; }

    public static VisionValue Image(IVisionImage value) => new(VisionDataType.Image, value);
    public static VisionValue FrameSet(IVisionFrameSet value) => new(VisionDataType.FrameSet, value);
    public static VisionValue Double(double value) => new(VisionDataType.Double, value);
    public static VisionValue Integer(long value) => new(VisionDataType.Integer, value);
    public static VisionValue Boolean(bool value) => new(VisionDataType.Boolean, value);
    public static VisionValue String(string value) => new(VisionDataType.String, value);
    public static VisionValue Point(VisionPoint2D value) => new(VisionDataType.Point2D, value);
    public static VisionValue Line(VisionLine2D value) => new(VisionDataType.Line2D, value);
    public static VisionValue Pose(VisionPose2D value) => new(VisionDataType.Pose2D, value);
    public static VisionValue Rectangle(VisionRectangle2D value) => new(VisionDataType.Rectangle2D, value);
    public static VisionValue Circle(VisionCircle value) => new(VisionDataType.Circle, value);
    public static VisionValue Transform(VisionTransform2D value) => new(VisionDataType.Transform2D, value);
    public static VisionValue Transform3D(VisionTransform3D value) => new(VisionDataType.Transform3D, value);
    public static VisionValue CoordinatePoint3D(VisionCoordinatePoint3D value) => new(VisionDataType.CoordinatePoint3D, value);
    public static VisionValue FrameTree(VisionFrameTree2D value) => new(VisionDataType.FrameTree2D, value);
    public static VisionValue CoordinatePoint(VisionCoordinatePoint2D value) => new(VisionDataType.CoordinatePoint2D, value);
    public static VisionValue CoordinateLine(VisionCoordinateLine2D value) => new(VisionDataType.CoordinateLine2D, value);
    public static VisionValue CoordinatePose(VisionCoordinatePose2D value) => new(VisionDataType.CoordinatePose2D, value);
    public static VisionValue CoordinatePose3D(VisionCoordinatePose3D value) => new(VisionDataType.CoordinatePose3D, value);
    public static VisionValue CoordinateLine3D(VisionCoordinateLine3D value) => new(VisionDataType.CoordinateLine3D, value);
    public static VisionValue RobotTarget(VisionRobotTarget2D value) => new(VisionDataType.RobotTarget2D, value);
    public static VisionValue DeviceTag(VisionDeviceTagValue value) => new(VisionDataType.DeviceTagValue, value);
    public static VisionValue Measurement(VisionMeasurement value) => new(VisionDataType.Measurement, value);
    public static VisionValue MetrologyResults(IReadOnlyList<VisionMetrologyResult> value) => new(VisionDataType.MetrologyResults, value);

    /// <summary>批次一：多目标检测列表（DetectionList）。</summary>
    public static VisionValue Detections(IReadOnlyList<VisionDetection> value) => new(VisionDataType.DetectionList, value);

    /// <summary>2026-10-26：数值列表（测量值序列），供统计/趋势/报表类节点消费。</summary>
    public static VisionValue NumberList(IReadOnlyList<double> value) => new(VisionDataType.NumberList, value);

    /// <summary>2026-10-26：点集（二维点序列），供拟合/轮廓重建类节点消费。</summary>
    public static VisionValue PointList(IReadOnlyList<VisionPoint2D> value) => new(VisionDataType.PointList, value);

    /// <summary>2026-11-10：文本列表（多文本/CSV 行/JSON 字符串数组）。</summary>
    public static VisionValue StringList(IReadOnlyList<string> value) => new(VisionDataType.StringList, value);

    /// <summary>2026-11-10：表格（列 + 行），device.readTable 等节点输出。</summary>
    public static VisionValue Table(VisionTable value) => new(VisionDataType.Table, value);

    /// <summary>2026-11-10：JSON 文档（保留原始文本）。</summary>
    public static VisionValue Json(VisionJson value) => new(VisionDataType.Json, value);

    /// <summary>2026-12-17：标定平面映射引用（同源行列坐标图 + 契约元数据）。</summary>
    public static VisionValue PlaneMap(VisionPlaneMap value) => new(VisionDataType.PlaneMap, value);

    /// <summary>第五批：轮廓列表（contour.extract / contour.filter 输出）。</summary>
    public static VisionValue Contours(IReadOnlyList<VisionContour> value) => new(VisionDataType.Contour, value);

    /// <summary>第五批：轮廓派生属性列表（contour.properties 输出）。</summary>
    public static VisionValue ContourProperties(IReadOnlyList<VisionContourProperties> value) => new(VisionDataType.ContourProperties, value);

    /// <summary>第五批：感兴趣区域作为图形数据（roi.transform 输出，可经 roi 端口驱动下游测量节点）。</summary>
    public static VisionValue Roi(VisionRoi value) => new(VisionDataType.Roi, value);

    public static VisionValue Region(VisionRegion value) => new(VisionDataType.Region, value);
    public static VisionValue DomainImage(IVisionDomainImage value) => new(VisionDataType.DomainImage, value);

    public T Require<T>(string port)
    {
        if (Value is T typed && IsTagCompatibleWithTarget<T>(Type)) return typed;
        throw new InvalidOperationException($"Value on '{port}' is {Type}/{Value?.GetType().Name ?? "null"}, expected {typeof(T).Name}.");
    }

    private static void ValidateTagAndPayload(VisionDataType type, object? value)
    {
        if (value is null || type == VisionDataType.Any) return;
        var valid = type switch
        {
            VisionDataType.Control => value is bool,
            VisionDataType.Image => value is IVisionImage,
            VisionDataType.FrameSet => value is IVisionFrameSet,
            VisionDataType.Double => value is double or float or decimal or long or int or short or byte,
            VisionDataType.Integer => value is long or int or short or byte,
            VisionDataType.Boolean => value is bool,
            VisionDataType.String => value is string,
            VisionDataType.Point2D => value is VisionPoint2D,
            VisionDataType.Line2D => value is VisionLine2D,
            VisionDataType.Pose2D => value is VisionPose2D,
            VisionDataType.Rectangle2D => value is VisionRectangle2D,
            VisionDataType.Circle => value is VisionCircle,
            VisionDataType.Contour => value is IReadOnlyList<VisionContour>,
            VisionDataType.ContourProperties => value is IReadOnlyList<VisionContourProperties>,
            VisionDataType.DetectionList => value is IReadOnlyList<VisionDetection>,
            VisionDataType.Transform2D => value is VisionTransform2D,
            VisionDataType.Transform3D => value is VisionTransform3D,
            VisionDataType.FrameTree2D => value is VisionFrameTree2D,
            VisionDataType.CoordinatePoint2D => value is VisionCoordinatePoint2D,
            VisionDataType.CoordinatePoint3D => value is VisionCoordinatePoint3D,
            VisionDataType.CoordinateLine2D => value is VisionCoordinateLine2D,
            VisionDataType.CoordinateLine3D => value is VisionCoordinateLine3D,
            VisionDataType.CoordinatePose2D => value is VisionCoordinatePose2D,
            VisionDataType.CoordinatePose3D => value is VisionCoordinatePose3D,
            VisionDataType.RobotTarget2D => value is VisionRobotTarget2D,
            VisionDataType.DeviceTagValue => value is VisionDeviceTagValue,
            VisionDataType.Measurement => value is VisionMeasurement,
            VisionDataType.MetrologyResults => value is IReadOnlyList<VisionMetrologyResult>,
            VisionDataType.Roi => value is VisionRoi,
            VisionDataType.Region => value is VisionRegion,
            VisionDataType.DomainImage => value is IVisionDomainImage,
            VisionDataType.NumberList => value is IReadOnlyList<double>,
            VisionDataType.PointList => value is IReadOnlyList<VisionPoint2D>,
            VisionDataType.StringList => value is IReadOnlyList<string>,
            VisionDataType.Table => value is VisionTable,
            VisionDataType.Json => value is VisionJson,
            VisionDataType.PlaneMap => value is VisionPlaneMap,
            _ => false
        };
        if (!valid)
            throw new ArgumentException($"VisionValue payload '{value.GetType().Name}' is incompatible with declared VisionDataType.{type}.", nameof(value));
    }

    private static bool IsTagCompatibleWithTarget<T>(VisionDataType type)
    {
        if (type == VisionDataType.Any || typeof(T) == typeof(object)) return true;
        return type switch
        {
            VisionDataType.Control => typeof(T) == typeof(bool),
            VisionDataType.Image => typeof(IVisionImage).IsAssignableFrom(typeof(T)),
            VisionDataType.FrameSet => typeof(IVisionFrameSet).IsAssignableFrom(typeof(T)),
            VisionDataType.Double => typeof(T) == typeof(double) || typeof(T) == typeof(float) || typeof(T) == typeof(decimal),
            VisionDataType.Integer => typeof(T) == typeof(long) || typeof(T) == typeof(int) || typeof(T) == typeof(short) || typeof(T) == typeof(byte),
            VisionDataType.Boolean => typeof(T) == typeof(bool),
            VisionDataType.String => typeof(T) == typeof(string),
            VisionDataType.Point2D => typeof(T) == typeof(VisionPoint2D),
            VisionDataType.Line2D => typeof(T) == typeof(VisionLine2D),
            VisionDataType.Pose2D => typeof(T) == typeof(VisionPose2D),
            VisionDataType.Rectangle2D => typeof(T) == typeof(VisionRectangle2D),
            VisionDataType.Circle => typeof(T) == typeof(VisionCircle),
            VisionDataType.Contour => typeof(IReadOnlyList<VisionContour>).IsAssignableFrom(typeof(T)),
            VisionDataType.ContourProperties => typeof(IReadOnlyList<VisionContourProperties>).IsAssignableFrom(typeof(T)),
            VisionDataType.DetectionList => typeof(IReadOnlyList<VisionDetection>).IsAssignableFrom(typeof(T)),
            VisionDataType.Transform2D => typeof(T) == typeof(VisionTransform2D),
            VisionDataType.Transform3D => typeof(T) == typeof(VisionTransform3D),
            VisionDataType.FrameTree2D => typeof(T) == typeof(VisionFrameTree2D),
            VisionDataType.CoordinatePoint2D => typeof(T) == typeof(VisionCoordinatePoint2D),
            VisionDataType.CoordinatePoint3D => typeof(T) == typeof(VisionCoordinatePoint3D),
            VisionDataType.CoordinateLine2D => typeof(T) == typeof(VisionCoordinateLine2D),
            VisionDataType.CoordinateLine3D => typeof(T) == typeof(VisionCoordinateLine3D),
            VisionDataType.CoordinatePose2D => typeof(T) == typeof(VisionCoordinatePose2D),
            VisionDataType.CoordinatePose3D => typeof(T) == typeof(VisionCoordinatePose3D),
            VisionDataType.RobotTarget2D => typeof(T) == typeof(VisionRobotTarget2D),
            VisionDataType.DeviceTagValue => typeof(T) == typeof(VisionDeviceTagValue),
            VisionDataType.Measurement => typeof(T) == typeof(VisionMeasurement),
            VisionDataType.MetrologyResults => typeof(IReadOnlyList<VisionMetrologyResult>).IsAssignableFrom(typeof(T)),
            VisionDataType.Roi => typeof(T) == typeof(VisionRoi),
            VisionDataType.Region => typeof(T) == typeof(VisionRegion),
            VisionDataType.DomainImage => typeof(IVisionDomainImage).IsAssignableFrom(typeof(T)),
            VisionDataType.NumberList => typeof(IReadOnlyList<double>).IsAssignableFrom(typeof(T)),
            VisionDataType.PointList => typeof(IReadOnlyList<VisionPoint2D>).IsAssignableFrom(typeof(T)),
            VisionDataType.StringList => typeof(IReadOnlyList<string>).IsAssignableFrom(typeof(T)),
            VisionDataType.Table => typeof(T) == typeof(VisionTable),
            VisionDataType.Json => typeof(T) == typeof(VisionJson),
            VisionDataType.PlaneMap => typeof(T) == typeof(VisionPlaneMap),
            _ => false
        };
    }
}
