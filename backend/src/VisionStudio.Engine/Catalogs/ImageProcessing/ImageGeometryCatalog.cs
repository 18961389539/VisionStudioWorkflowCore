namespace VisionStudio.Engine;

/// <summary>
/// 图像几何、梯度与距离变换（2026-10-28）。
///
/// 现场缺口（对照成熟视觉库逐项核对目录后确认，三个能力在 <c>jlvision.*</c> 算子桥里也没有）：
/// 1) 图像级镜像：107 个 <c>jlvision.imageOp</c> 算子中没有 mirror/flip，<c>regionOp.mirrorRegion</c>
///    只作用于区域。相机倒装、镜像工件、与模板对齐时只能 <c>image.rotate</c> 转 180°，或落回 C# 脚本。
/// 2) 梯度方向：桥里只有 <c>sobelAmp</c>（幅值），纹理主方向、各向异性、梯度方向直方图都缺方向分量。
/// 3) 距离变换：只有 <c>regionAnalysis</c> 的"最近点变换"顺带输出距离图，它按区域对象计算，
///    与"掩膜到最近零像素的像素距离"不是同一语义，分割/骨架/壁厚前处理没有直接手段。
///
/// 三个节点都只做像素级一一映射（不改变尺寸），因此沿用输入图像的坐标帧，不额外声明 Frames。
/// </summary>
public static class ImageGeometryCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Image = new("image", VisionDataType.Image);
    private static readonly PortDescriptor Diagnostics = new("diagnostics", VisionDataType.String);

    /// <summary>与既有 image.* 节点一致的输出形状：图像 + 尺寸 + 通道 + 诊断。</summary>
    private static readonly PortDescriptor[] ImageAndSize =
    [
        Image,
        new("width", VisionDataType.Integer),
        new("height", VisionDataType.Integer),
        new("channels", VisionDataType.Integer),
        Diagnostics,
        Next
    ];

    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        new("image.flip", "Mirror Flip", "Preprocess", [Exec, Image, new("roi", VisionDataType.Roi, Required: false)],
            [.. ImageAndSize, new("transform", VisionDataType.Transform2D, Required: false),
             new("transformMatrixJson", VisionDataType.String),
             new("flippedRoi", VisionDataType.Roi, Required: false),
             new("handednessChanged", VisionDataType.Boolean),
             new("axisOrientation", VisionDataType.String)],
            [
                new("mode", "Flip Mode", "select", "horizontal",
                    Options:
                    [
                        new("Horizontal (x -> width-1-x)", "horizontal"),
                        new("Vertical (y -> height-1-y)", "vertical"),
                        new("Both (180 deg)", "both")
                    ],
                    Description: "Mirror axis. Horizontal maps x to width-1-x, vertical maps y to height-1-y, both applies the two together (equivalent to a 180 deg rotation, not a transposition)."),
                new("emptyPolicy", "Empty Image Policy", "select", "fail",
                    Options: [new("Fail", "fail"), new("Passthrough", "passthrough")],
                    Description: "Behavior on an empty input image."),
                new("geometrySyncPolicy", "Geometry Sync Policy", "select", "warn", Group: "Advanced",
                    Options: [new("Warn on image/robot coordinate impact", "warn"), new("Fail if handedness-inverted with calibration", "fail")],
                    Description: "Controls how mirror flips affecting image/robot coordinate handedness or calibration are handled.")
                { Advanced = true }
            ],
            "Mirror flip horizontally, vertically, or both (180 deg). Emits transform, transformMatrixJson, flippedRoi, handednessChanged, axisOrientation, updates calibration metadata, and warns separately on image and robot coordinate handedness impacts.",
            "builtin",
            Capabilities: new(SupportsRoi: true),
            Frames: [new(NodeImageFramePolicy.NewSpatialFrame, FrameLabel: "flipped spatial frame", Transform: NodeTransformFramePolicy.Spatial)]),

        new("image.gradient", "Gradient Magnitude and Direction", "Preprocess", [Exec, Image],
            [
                Image,
                new("direction", VisionDataType.Image, Required: false),
                new("gradX", VisionDataType.Image, Required: false),
                new("gradY", VisionDataType.Image, Required: false),
                new("meanMagnitude", VisionDataType.Double),
                new("maxMagnitude", VisionDataType.Double),
                new("p99Magnitude", VisionDataType.Double),
                new("edgeDensity", VisionDataType.Double),
                new("directionHistogramJson", VisionDataType.String),
                new("edgeQualityJson", VisionDataType.String),
                new("directionUnit", VisionDataType.String),
                Diagnostics,
                Next
            ],
            [
                new("operator", "Gradient Operator", "select", "sobel",
                    Options: [new("Sobel", "sobel"), new("Scharr (3x3, better rotation symmetry)", "scharr"), new("Laplacian (2nd derivative)", "laplacian")],
                    Description: "Derivative operator: Sobel, Scharr (fixed 3x3), or Laplacian (2nd-order magnitude)."),
                new("kernelSize", "Kernel Size", "number", 3, 1, 7, 2,
                    Description: "Odd kernel size in 1..7 (3/5/7). Ignored when operator=scharr."),
                new("scaleMode", "Magnitude Scaling", "select", "none",
                    Options: [new("None (raw, saturated to source depth)", "none"), new("Stretch to 0..255 by P99", "stretch")],
                    Description: "none keeps raw derivative magnitudes (recommended for measurement and Otsu work). stretch divides by the 99th percentile and clamps to 0..255 so weak gradients become visible in the output image; mean/max/p99 metrics are still computed from the raw magnitudes."),
                new("emitDirection", "Emit Direction Image", "boolean", true,
                    Description: "When true, also emits a float32 direction image in degrees measured by atan2(dy,dx)."),
                new("component", "Gradient Component", "select", "magnitude", Group: "Advanced",
                    Options: [new("Total magnitude", "magnitude"), new("Horizontal (|dX|)", "x"), new("Vertical (|dY|)", "y")],
                    Description: "Selects total gradient magnitude, |dX|, or |dY| for the primary output image.")
                { Advanced = true },
                new("angleRange", "Angle Range", "select", "0_360", Group: "Advanced",
                    Options: [new("0..360 deg (signed gradient)", "0_360"), new("0..180 deg (undirected edge)", "0_180")],
                    Description: "Angle range for direction image and orientation histogram.")
                { Advanced = true },
                new("borderType", "Border Type", "select", "reflect101", Group: "Advanced",
                    Options: [new("Reflect 101", "reflect101"), new("Reflect", "reflect"), new("Replicate", "replicate"), new("Constant", "constant")],
                    Description: "Border extrapolation mode used by Sobel/Scharr/Laplacian.")
                { Advanced = true },
                new("histogramBins", "Orientation Histogram Bins", "number", 8, 4, 36, 1, Group: "Advanced",
                    Description: "Number of bins in the magnitude-weighted directionHistogramJson.")
                { Integer = true, Advanced = true },
                new("emitComponents", "Emit gradX / gradY", "boolean", false, Group: "Advanced",
                    Description: "When true, also emits signed float32 gradX and gradY component images.")
                { Advanced = true }
            ],
            "Sobel, Scharr, or Laplacian gradient magnitude, X/Y components, and direction on 8/16-bit or float32 images with configurable angleRange (0..360 or 0..180), borderType, directionHistogramJson, and edgeQualityJson.",
            "builtin"),

        new("image.distanceTransform", "Distance Transform", "Preprocess", [Exec, Image],
            [
                Image,
                new("maxDistance", VisionDataType.Double),
                new("maxDistancePoint", VisionDataType.Point2D),
                new("meanDistance", VisionDataType.Double),
                new("distanceUnit", VisionDataType.String),
                new("foregroundCount", VisionDataType.Integer),
                new("distanceStatsJson", VisionDataType.String),
                Diagnostics,
                Next
            ],
            [
                new("distanceType", "Distance Metric", "select", "l2",
                    Options: [new("Euclidean (L2)", "l2"), new("City block (L1)", "l1"), new("Chessboard (L-inf)", "c")],
                    Description: "Distance metric: L2 (Euclidean), L1 (city-block), or C (chessboard / Chebyshev)."),
                new("maskSize", "Mask Size", "number", 3, 3, 7, 2,
                    Description: "Neighborhood used by the L2 approximation: 3 (exact for small distances) or 5/7 (smoother far field). Fixed at 3 for L1 and C."),
                new("mode", "Measurement Side", "select", "foreground",
                    Options: [new("Inside the mask (foreground to background)", "foreground"), new("Outside the mask (background to foreground)", "background")],
                    Description: "foreground measures each non-zero pixel's distance to the nearest zero pixel (wall thickness, skeleton pruning). background inverts the mask first and measures the free space (clearance, channel width)."),
                new("overflowPolicy", "Integer Output Overflow Policy", "select", "fail", Group: "Advanced",
                    Options: [new("Fail if integer output clips", "fail"), new("Saturate explicitly", "saturate")],
                    Description: "When outputBitDepth is explicitly set to 8 or 16, fail rejects clipping if maxDistance exceeds 255/65535; saturate clamps and records compression.")
                { Advanced = true },
                new("maskPolicy", "Mask Policy", "text", "nonzero", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("padding", "Padding", "text", "background", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "Per-pixel distance to the nearest zero pixel (L2, L1, or Chessboard), emitted as float32 in pixels by default (with optional 8/16-bit output and overflow protection), reporting maxDistancePoint, distanceUnit, and distanceStatsJson.",
            "builtin")
    ];
}
