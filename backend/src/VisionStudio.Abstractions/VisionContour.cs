using System.Text.Json.Serialization;

namespace VisionStudio.Abstractions;

public static class ContourOrientation
{
    public const string Cw = "cw";
    public const string Ccw = "ccw";
    public const string None = "none";
}

public static class ContourPrecision
{
    public const string Pixel = "pixel";
    public const string Subpixel = "subpixel";
}

public readonly record struct VisionImageSize(int Width, int Height);

/// <summary>
/// 第五批（2026-10-14 精密定位与测量）· 轮廓数据契约。
/// 与 <see cref="VisionDetection"/>（检测条目）分工：VisionContour 承载**轮廓本身**——
/// 有序点列 + 层级（孔洞归属）+ 基础几何量；提取/筛选/属性三个节点围绕它组合。
/// </summary>
public sealed record VisionContour(
    int Index,
    IReadOnlyList<VisionPoint2D> Points,
    /// <summary>
    /// -1 表示没有在当前输出列表中保留的父轮廓；否则为当前列表中父轮廓的 Index。
    /// 筛选、数量截断或 holes-only 提取省略父轮廓时可为 -1；IsHole 仍表达其孔洞身份。
    /// </summary>
    int ParentIndex,
    bool IsHole,
    double Area,
    double Perimeter,
    double Circularity,
    VisionRectangle2D BoundingBox,
    VisionCircle MinEnclosingCircle)
{
    private readonly string? _contourId;
    private readonly string? _parentId;
    private readonly string? _orientation;
    private readonly int? _pointCount;
    private bool _closed = true;

    public string ContourId
    {
        get => _contourId ?? $"contour-{Index}";
        init => _contourId = value;
    }

    public string SourceId { get; init; } = "unknown";

    /// <summary>Whether the ordered points define a closed boundary. Legacy contour producers default to closed.</summary>
    public bool Closed
    {
        get => _closed;
        init => _closed = value;
    }

    public bool IsClosed
    {
        get => _closed;
        init => _closed = value;
    }

    public string? ParentId
    {
        get => _parentId ?? (ParentIndex >= 0 ? $"contour-{ParentIndex}" : null);
        init => _parentId = value;
    }

    public string Orientation
    {
        get => _orientation ?? ContourCanonicalizer.ComputeOrientation(Points, _closed, IsOrdered, CoordinateFrame);
        init => _orientation = value;
    }

    public int PointCount
    {
        get => _pointCount ?? Points?.Count ?? 0;
        init => _pointCount = value;
    }

    /// <summary>Native per-point numeric attributes, for example line width or edge response.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<double>>? Attributes { get; init; }
    /// <summary>Managed, serializable native snapshot for lossless per-point attributes. Never contains a native handle.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VisionContourNativeSnapshot? NativeSnapshot { get; init; }
    public string Unit { get; init; } = "px";
    public string? CoordinateFrame { get; init; } = "image";
    public string PixelOrSubpixel { get; init; } = ContourPrecision.Pixel;
    public bool IsOrdered { get; init; } = true;
    public bool IsValid { get; init; } = true;
    public double Quality { get; init; } = 1.0;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VisionImageSize? SourceImageSize { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiagnosticsJson { get; init; }
}

public sealed record VisionContourNativeSnapshot(string Format, string Fingerprint, byte[] Data);

/// <summary>
/// 第五批 · 轮廓派生属性（contour.properties 输出）：在 VisionContour 基础量之上
/// 补充质心、最小面积外接旋转矩形、实心度、占比、长短轴比与等效直径。
/// </summary>
public sealed record VisionContourProperties(
    int Index,
    int PointCount,
    double Area,
    double Perimeter,
    double Circularity,
    VisionPoint2D Centroid,
    VisionRectangle2D BoundingBox,
    VisionCircle MinEnclosingCircle,
    VisionRectangle2D MinAreaRect,
    double Solidity,
    double Extent,
    double AspectRatio,
    double EquivalentDiameter)
{
    public bool IsValid { get; init; } = true;
    public IReadOnlyList<string> InvalidFields { get; init; } = [];
    /// <summary>Declared Area/Perimeter/BoundingBox agree with the current point list.</summary>
    public bool MetadataConsistent { get; init; } = true;
    /// <summary>Which geometry the metrics were taken from: contour-metadata | points.</summary>
    public string GeometrySource { get; init; } = "contour-metadata";
    /// <summary>Metadata fields whose declared values disagree with the point list.</summary>
    public IReadOnlyList<string> MetadataMismatches { get; init; } = [];
    public double Rectangularity { get; init; }
    public double MajorAxisLength { get; init; }
    public double MinorAxisLength { get; init; }
    public double PrincipalAngleDeg { get; init; }
    public double MaxCurvature { get; init; }
    public int HoleCount { get; init; }
    public VisionPoint2D StartPoint { get; init; }
    public VisionPoint2D EndPoint { get; init; }
    public bool IsClosed { get; init; } = true;
    public bool IsSelfIntersecting { get; init; }
    public string Orientation { get; init; } = ContourOrientation.None;
    public double PixelArea { get; init; }
    public double GeometricArea { get; init; }
    public double? SubpixelArea { get; init; }
    public double ExternalArea { get; init; }
    public double NetArea { get; init; }
}
