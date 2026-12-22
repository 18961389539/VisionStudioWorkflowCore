using System.Security.Cryptography;
using System.Text;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Benchmark.Cli;

/// <summary>
/// 节点性能基准的固定合成数据集（node-bench-v1）。
/// 不依赖磁盘大图：按分辨率/像素格式用固定种子确定性生成梯度纹理 + 中央亮带（供卡尺测宽）+ 几何图形，
/// 相同分辨率/格式永远得到相同像素，数据集指纹记录生成器版本与规格供基线审计。
/// </summary>
internal static class NodeBenchmarkImages
{
    public const string DatasetVersion = "node-bench-v1";
    public const int Seed = 20261222;

    public static readonly IReadOnlyList<(string Name, int Width, int Height)> Resolutions =
    [
        ("640x480", 640, 480),
        ("1920x1080", 1920, 1080),
        ("2448x2048", 2448, 2048),
        ("4096x3000", 4096, 3000),
        ("5472x3648", 5472, 3648),
        ("7680x4320", 7680, 4320)
    ];

    public static readonly IReadOnlyList<string> Formats = ["gray8", "gray16", "bgr8"];

    private static readonly string Fingerprint = ComputeFingerprint();

    public static string DatasetFingerprint => Fingerprint;

    public static string ResolutionName(int width, int height) => $"{width}x{height}";

    public static Mat Create(string format, int width, int height)
    {
        format = format.Trim().ToLowerInvariant();
        return format switch
        {
            "gray8" => BuildPlane(width, height, 101),
            "gray16" => To16(BuildPlane(width, height, 101)),
            "bgr8" => BuildBgr(width, height),
            _ => throw new ArgumentException($"Unsupported node benchmark pixel format '{format}'.")
        };
    }

    private static Mat BuildBgr(int width, int height)
    {
        // 三通道使用不同种子与轻微色差（背景与中央亮带亮度不同），形成真实 BGR 彩色输入。
        using var b = BuildPlane(width, height, 101, channel: 0);
        using var g = BuildPlane(width, height, 207, channel: 1);
        using var r = BuildPlane(width, height, 313, channel: 2);
        var merged = new Mat();
        Cv2.Merge(new[] { b, g, r }, merged);
        return merged;
    }

    private static Mat To16(Mat plane)
    {
        var output = new Mat();
        plane.ConvertTo(output, MatType.CV_16UC1, 257d);
        plane.Dispose();
        return output;
    }

    private static Mat BuildPlane(int width, int height, int seed, int channel = 0)
    {
        using var tile = MakeTile(64, seed);
        var plane = new Mat();
        try
        {
            Cv2.Resize(tile, plane, new Size(width, height), 0, 0, InterpolationFlags.Linear);
            var bandValue = 232 - channel * 16;
            var background = 30 + channel * 6;
            // 中央竖直亮带：卡尺水平搜索线横穿两条强对比边缘，保证测宽节点有稳定几何响应。
            var bandLeft = (int)(width * 0.42);
            var bandWidth = Math.Max(4, (int)(width * 0.16));
            Cv2.Rectangle(plane, new Rect(bandLeft, 0, bandWidth, height), Scalar.All(bandValue), -1);
            var edgeThickness = Math.Max(1, width / 2048);
            Cv2.Line(plane, new Point(bandLeft, 0), new Point(bandLeft, height), Scalar.All(background), edgeThickness);
            Cv2.Line(plane, new Point(bandLeft + bandWidth, 0), new Point(bandLeft + bandWidth, height), Scalar.All(background), edgeThickness);
            // 多尺度几何结构（圆/矩形/斜线），给模糊、阈值、边缘类算法稳定的空间频率。
            var circleRadius = Math.Max(4, Math.Min(width, height) / 12);
            Cv2.Circle(plane, new Point((int)(width * 0.18), (int)(height * 0.28)), circleRadius, Scalar.All(210 - channel * 8), -1);
            Cv2.Circle(plane, new Point((int)(width * 0.80), (int)(height * 0.72)), circleRadius / 2, Scalar.All(40 + channel * 8), -1);
            Cv2.Rectangle(plane, new Rect((int)(width * 0.08), (int)(height * 0.62), (int)(width * 0.20), (int)(height * 0.20)), Scalar.All(185), Math.Max(1, width / 1024));
            Cv2.Line(plane, new Point((int)(width * 0.68), (int)(height * 0.10)), new Point((int)(width * 0.94), (int)(height * 0.36)), Scalar.All(170), Math.Max(1, width / 1500));
            return plane;
        }
        catch
        {
            plane.Dispose();
            throw;
        }
    }

    private static Mat MakeTile(int size, int seed)
    {
        var data = new byte[size * size];
        uint state = unchecked((uint)seed * 747796405u + 2891336453u);
        for (var index = 0; index < data.Length; index++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            var x = index % size;
            var y = index / size;
            var gradient = (x * 2 + y) * 255 / (3 * size);
            var value = 44 + gradient * 0.55 + (state & 0xFF) * 0.28;
            data[index] = (byte)Math.Clamp(value, 0, 255);
        }
        var tile = new Mat(size, size, MatType.CV_8UC1);
        tile.SetArray(data);
        return tile;
    }

    /// <summary>大尺寸 ROI（单个覆盖 90% 面积的矩形）或 4×4 多 ROI 区域。</summary>
    public static VisionRegion CreateRegion(int width, int height, bool multiRoi)
    {
        var components = new List<VisionRegionComponent>();
        if (!multiRoi)
        {
            AddRectangle(components, width, height, (int)(width * 0.05), (int)(height * 0.05), (int)(width * 0.90), (int)(height * 0.90));
            return new VisionRegion(width, height, components);
        }
        var cellWidth = width / 4;
        var cellHeight = height / 4;
        for (var row = 0; row < 4; row++)
        for (var column = 0; column < 4; column++)
        {
            var x = column * cellWidth + cellWidth / 6;
            var y = row * cellHeight + cellHeight / 6;
            var w = Math.Max(2, cellWidth * 2 / 3);
            var h = Math.Max(2, cellHeight * 2 / 3);
            AddRectangle(components, width, height, x, y, w, h);
        }
        return new VisionRegion(width, height, components);
    }

    private static void AddRectangle(List<VisionRegionComponent> components, int imageWidth, int imageHeight,
        int x, int y, int width, int height)
    {
        var x0 = Math.Clamp(x, 0, imageWidth - 1);
        var y0 = Math.Clamp(y, 0, imageHeight - 1);
        var x1 = Math.Clamp(x + width - 1, x0, imageWidth - 1);
        var y1 = Math.Clamp(y + height - 1, y0, imageHeight - 1);
        var runs = new List<VisionRegionRun>();
        for (var row = y0; row <= y1; row++) runs.Add(new VisionRegionRun(row, x0, x1));
        components.Add(new VisionRegionComponent(runs));
    }

    private static string ComputeFingerprint()
    {
        var text = $"{DatasetVersion}|seed={Seed}|formats={string.Join(',', Formats)}|" +
                   $"resolutions={string.Join(',', Resolutions.Select(r => r.Name))}|" +
                   "pattern=gradient64+central-band16%+edge-lines+shapes|roi=large90%,multi4x4";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
