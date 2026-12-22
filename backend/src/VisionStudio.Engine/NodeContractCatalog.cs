using System.Globalization;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 节点契约与兼容性版本目录（2026-12-18）。
///
/// 集中声明节点级 <see cref="NodeContractMetadata"/>（schemaVersion、输入/输出端口版本、
/// 最小运行时版本、算法后端、参数迁移标识、默认值/单位/坐标系/算法后端变更记录，以及
/// Windows 与 Linux 结果差异声明）。与 <see cref="NodeMaturityCatalog"/> 采用相同的集中表模式，
/// 避免把兼容性台账散落到 30+ 个目录文件中。
/// </summary>
public static class NodeContractCatalog
{
    public const string CurrentRuntimeVersion = "0.63.0";

    private static readonly NodePlatformVarianceDeclaration OpenCvNumericVariance = new(
        HasVariance: true,
        Summary: "Windows (IPP/MSVC) vs Linux (GCC/libm) OpenCV floating-point rounding may differ within subpixel tolerance.",
        MaxToleranceDelta: 1e-4);

    private static readonly NodePlatformVarianceDeclaration JlVisionFallbackVariance = new(
        HasVariance: true,
        Summary: "Windows executes native JLVisionCore; Linux uses Linux native library or OpenCV/managed fallback.",
        MaxToleranceDelta: 5e-2);

    private static readonly NodePlatformVarianceDeclaration OnnxVariance = new(
        HasVariance: true,
        Summary: "ONNX Runtime execution provider and accumulation order may differ between Windows and Linux.",
        MaxToleranceDelta: 1e-3);

    private static readonly NodePlatformVarianceDeclaration HardwareSdkVariance = new(
        HasVariance: true,
        Summary: "Vendor driver SDK and OS transport stack differ between Windows and Linux.");

    public static IReadOnlyDictionary<string, NodeContractMetadata> Declarations { get; } =
        BuildDeclarations();

    public static NodeCatalogItem Apply(NodeCatalogItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Contract is not null ? item : item with { Contract = Resolve(item) };
    }

    /// <summary>
    /// 解析节点类型对应的算法后端。已声明的契约优先，其余按类型前缀归类，
    /// 供观测里的“算法后端分布”使用，不改变节点执行。
    /// </summary>
    public static string ResolveBackend(string? nodeType)
    {
        if (string.IsNullOrWhiteSpace(nodeType)) return "unspecified";
        if (Declarations.TryGetValue(nodeType, out var declared)
            && !string.IsNullOrWhiteSpace(declared.AlgorithmBackend))
            return declared.AlgorithmBackend;
        return InferBackend(nodeType);
    }

    public static NodeContractMetadata Resolve(NodeCatalogItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Contract is not null) return item.Contract;
        if (Declarations.TryGetValue(item.Type, out var declared)) return declared;

        var backend = InferBackend(item.Type);
        var variance = InferPlatformVariance(item, backend);
        return new NodeContractMetadata(
            NodeType: item.Type,
            SchemaVersion: 1,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: backend,
            PlatformVariance: variance);
    }

    public static int CompareRuntimeVersion(string? left, string? right)
    {
        var a = ParseVersion(left);
        var b = ParseVersion(right);
        var c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        return c != 0 ? c : a.Patch.CompareTo(b.Patch);
    }

    private static (int Major, int Minor, int Patch) ParseVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return (0, 0, 0);
        var clean = version.Trim().TrimStart('v', 'V');
        var dash = clean.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0) clean = clean[..dash];
        var parts = clean.Split('.');
        int Part(int idx) => idx < parts.Length && int.TryParse(parts[idx], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        return (Part(0), Part(1), Part(2));
    }

    private static string InferBackend(string type)
    {
        if (type.StartsWith("jlvision.", StringComparison.OrdinalIgnoreCase)) return "jlvision";
        if (type.StartsWith("inference.", StringComparison.OrdinalIgnoreCase)) return "onnxruntime";
        if (type.StartsWith("flow.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("value.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("text.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("json.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("string.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("collection.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("module.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("script.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("output.", StringComparison.OrdinalIgnoreCase))
            return "managed";
        if (type.StartsWith("camera.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("device.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("robot.", StringComparison.OrdinalIgnoreCase))
            return "sdk";
        if (type.Equals("image.acquire", StringComparison.OrdinalIgnoreCase)) return "sdk";
        if (type.StartsWith("measure.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("image.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("match.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("calibration.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("defect.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("feature.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("contour.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("region.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("recognition.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("geometry.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("roi.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("alignment.", StringComparison.OrdinalIgnoreCase))
            return "opencv";
        return "managed";
    }

    private static NodePlatformVarianceDeclaration? InferPlatformVariance(NodeCatalogItem item, string backend)
    {
        if (item.Maturity == NodeMaturity.Experimental && backend is "jlvision" or "opencv" or "hybrid")
            return JlVisionFallbackVariance;

        return backend switch
        {
            "jlvision" => JlVisionFallbackVariance,
            "onnxruntime" => OnnxVariance,
            "opencv" => OpenCvNumericVariance,
            "sdk" => HardwareSdkVariance,
            _ => null
        };
    }

    private static Dictionary<string, NodeContractMetadata> BuildDeclarations()
    {
        var map = new Dictionary<string, NodeContractMetadata>(StringComparer.OrdinalIgnoreCase);

        void Add(NodeContractMetadata metadata) => map[metadata.NodeType] = metadata;

        // coordinate.point v1→v2：像素来源 + 物理帧名（如 Workpiece + px）从"静默接受"改为运行期/发布期拒绝。
        // 旧配方保留原参数解释，但需显式把 frame 改为 ImagePixel（或经标定链转物理帧）才能继续使用。
        Add(new NodeContractMetadata(
            NodeType: "coordinate.point",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "managed",
            ParameterMigration: "coordinate.point.v1-to-v2",
            CoordinateSystemChanges:
            [
                new("pixel-source frame", "Workpiece", "ImagePixel",
                    "Pixel-source points (sourceMode=detection/contour/region, points+coordinateSpace=pixel, manual+unit=px) " +
                    "now require an image/camera frame and reject physical frames such as Workpiece/World. Old recipes that " +
                    "relied on frame='Workpiece' with pixel coordinates must set frame to ImagePixel or route the pixels " +
                    "through a calibration transform. Enforced identically at runtime (CoordinatePointNode) and publish time.")
            ],
            UnitChanges:
            [
                new("pixel-source unit", "auto", "px",
                    "Pixel-source points always carry unit='px'; pairing them with a physical frame is rejected.")
            ]));

        Add(new NodeContractMetadata(
            NodeType: "measure.caliper",
            SchemaVersion: 3,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.caliper.v2-to-v3",
            ParameterDefaultChanges:
            [
                new("refine", "subpixel/omitted", "none", "Legacy recipes with edgeThreshold without explicit refine preserve refine='none'; newly authored nodes select subpixel/esf explicitly."),
                new("edgeThreshold", "10", "12", "Aligned default minimum edge contrast to 12 normalized 8-bit gray levels.")
            ],
            UnitChanges:
            [
                new("edgeThreshold / contrastUnit", "raw-gray", "normalized-8bit-gray-levels", "16-bit images are normalized to 0..255 float32 gray levels before threshold comparison.")
            ],
            CoordinateSystemChanges:
            [
                new("searchLine / point", "unclamped-image-px", "clamped-image-px-with-roi-frame", "Search line is clamped to image bounds and ROI masks bind to the input image coordinate frame.")
            ],
            AlgorithmBackendChanges:
            [
                new("managed-profile", "opencv", "Migrated profile sampling and subpixel edge refinement (Gaussian sigma=1 + parabolic/ESF) onto OpenCV Mat float32 pipeline.")
            ],
            PlatformVariance: new NodePlatformVarianceDeclaration(
                HasVariance: true,
                Summary: "Windows (IPP/MSVC) vs Linux (GCC/libm) OpenCV floating-point rounding may differ within subpixel tolerance.",
                WindowsBehavior: "Windows x64 OpenCV MSVC/IPP float32 profile & parabolic/ESF kernels.",
                LinuxBehavior: "Linux x64 OpenCV glibc/SIMD float32 profile & parabolic/ESF kernels.",
                MaxToleranceDelta: 1e-4)));

        Add(new NodeContractMetadata(
            NodeType: "measure.caliperWidth",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            UnitChanges:
            [
                new("edgeThreshold / thresholdUnit", "raw-gray", "normalized-8bit-gray-levels", "Reports inputBitDepth and thresholdUnit='normalized-8bit'.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "measure.caliperArray",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            UnitChanges:
            [
                new("edgeThreshold / thresholdUnit", "raw-gray", "normalized-8bit-gray-levels", "Reports per-station profile coordinate contract and normalized-8bit threshold unit.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "measure.caliperCircle",
            SchemaVersion: 2,
            InputPortVersion: 2,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.caliperCircle.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("samplingMode", "step (when angleStepDeg present)", "count", "Legacy recipes with angleStepDeg preserve samplingMode='step'."),
                new("maxFitOutliers", "omitted", "0", "Legacy recipes preserve maxFitOutliers=0 so circle fitting behavior remains unchanged.")
            ],
            CoordinateSystemChanges:
            [
                new("circle + transform", "single-or-double-applied", "single-frame-enforced", "Compiler rejects wiring both corrected circle and transform from roi.transform to prevent double-shift.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "measure.caliperLine",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.caliperLine.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("maxFitOutliers", "omitted", "0", "Legacy recipes preserve maxFitOutliers=0 for deterministic RANSAC/least-squares fit.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "measure.contourThickness",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.contourThickness.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("thicknessMethod", "measurementMode (shortest|innernormal)", "minimumDistance|normal", "Maps legacy measurementMode to explicit thicknessMethod.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "measure.regionIntensity",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.regionIntensity.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("emptyPolicy", "requireNonEmpty=true|false", "fail|zeros", "Replaced legacy requireNonEmpty boolean with explicit emptyPolicy enum.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "measure.metrology",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.metrology.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("debugImagePreviewOnly", "boolean", "removed", "Removed obsolete debugImagePreviewOnly parameter during migration.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "measure.parallelism",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.perpendicularity.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("mode", "separate node measure.perpendicularity", "parallel (migrated='perpendicular')", "Absorbed retired measure.perpendicularity node.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "measure.blobs",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.blob.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("mode", "separate node measure.blob", "all (migrated='largest')", "Absorbed retired measure.blob single-largest node.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "match.shape",
            SchemaVersion: 3,
            InputPortVersion: 2,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "hybrid",
            ParameterMigration: "match.shape.v2-to-v3",
            ParameterDefaultChanges:
            [
                new("modelMode", "legacy (image template)", "trained", "Historical recipes without trainedModelData preserve modelMode='legacy'."),
                new("trainingAngleRangeDeg", "angleRangeDeg / 180", "180", "Restores trainingAngleRangeDeg from shape-v1/shape-v2 trainedModelConfig metadata.")
            ],
            CoordinateSystemChanges:
            [
                new("templateRoi / searchRoi / transform", "image-local", "TemplateToImage-frame-tracked", "Explicit TemplateToImage transform frame semantics and masked template ROI.")
            ],
            AlgorithmBackendChanges:
            [
                new("jlvision-only", "hybrid", "Supports JLVision shape matching on Windows and ManagedShapeMatch OpenCV Sobel fallback across platforms.")
            ],
            PlatformVariance: JlVisionFallbackVariance));

        Add(new NodeContractMetadata(
            NodeType: "image.morphology",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "image.morphology.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("inputMode", "gray", "auto", "Legacy inputMode='gray' maps to 'auto'."),
                new("kernelWidth / kernelHeight", "kernelSize (square)", "15x15 (gray) / kernelSize (binary)", "Replaced square kernelSize with kernelWidth and kernelHeight; absorbed image.topHat/bottomHat/morphGradient.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "image.undistort",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "image.undistort.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("sizeMapping", "scale (implicit)", "strict", "New nodes require matching image/calibration dimensions ('strict'); legacy recipes preserve 'scale' fallback.")
            ],
            CoordinateSystemChanges:
            [
                new("image output", "PreserveInput", "NewFixedFrame(:undistorted)", "Distortion-corrected pixels form a distinct fixed coordinate frame.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "image.fuse",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "image.fuse.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("alignmentPolicy", "legacy (unaligned)", "sameFrame", "New nodes enforce sameFrame coordinate check; legacy recipes preserve 'legacy'.")
            ],
            CoordinateSystemChanges:
            [
                new("multi-input alignment", "unchecked", "sameFrame / prealigned", "Enforces coordinate frame compatibility between fused images.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "image.crop",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "image.crop.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("roi", "scalar x/y/width/height", "VisionRoi Rectangle", "Converts legacy scalar crop parameters into unified ROI object.")
            ],
            CoordinateSystemChanges:
            [
                new("cropped image", "PreserveInput", "NewFixedFrame(:crop)", "Cropped output establishes a shifted child pixel coordinate frame.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "image.difference",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "image.difference.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("mode", "diffMode", "abs", "Renamed legacy diffMode parameter to mode.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "image.filter",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "hybrid",
            ParameterMigration: "image.filter.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("method", "separate blur/bilateral nodes", "gaussian", "Absorbed image.blur.gaussian, image.blur.median, and image.bilateral.")
            ],
            AlgorithmBackendChanges:
            [
                new("jlvision-only", "hybrid", "Uses jlvision for gaussian/median and opencv for bilateral.")
            ],
            PlatformVariance: JlVisionFallbackVariance));

        Add(new NodeContractMetadata(
            NodeType: "image.threshold",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "image.threshold.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("mode", "separate adaptive/otsu nodes", "binary", "Absorbed image.threshold.adaptive and image.threshold.otsu.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "image.channel",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "image.grayscale.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("channel", "image.grayscale.mode (luminance/bt601/average/max)", "gray", "Remapped image.grayscale.mode values onto channel.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "region.fromRange",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "region.fromRange.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("mode", "separate fromThreshold/fromColorRange nodes", "gray", "Absorbed region.fromThreshold and region.fromColorRange.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "contour.merge",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "contour.merge.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("mode", "separate contour.repair/mergeLinear/mergeCircular nodes", "repair", "Absorbed contour.repair, contour.mergeLinear, and contour.mergeCircular.")
            ],
            PlatformVariance: JlVisionFallbackVariance));

        Add(new NodeContractMetadata(
            NodeType: "geometry.intersections",
            SchemaVersion: 2,
            InputPortVersion: 2,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "geometry.intersection.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("operator", "geometry.intersection", "lineCircle (migrated='line')", "Absorbed geometry.intersection and renamed input ports lineA/lineB -> line/line2.")
            ],
            CoordinateSystemChanges:
            [
                new("line/circle inputs", "unchecked", "same-coordinate-frame", "All wired geometry inputs must share the same traceable coordinate frame.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "flow.if",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "managed",
            ParameterMigration: "flow.ifBoolean.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("mode", "separate flow.ifBoolean node", "compare (migrated='boolean')", "Absorbed retired flow.ifBoolean node.")
            ]));

        Add(new NodeContractMetadata(
            NodeType: "text.validate",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "managed",
            ParameterMigration: "text.validate.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("mode / emptyInputPolicy / countMatches", "separate text.match / text.regex nodes", "equals / nomatch / false", "Absorbed text.match and text.regex (text.regex migrates with emptyInputPolicy='fail', countMatches='true').")
            ]));

        Add(new NodeContractMetadata(
            NodeType: "recognition.barcodeQuality",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "recognition.barcodeQuality.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("decodePolicy", "legacy (no decode gate)", "requireDecode", "New nodes require successful barcode decode; legacy recipes preserve 'legacy'.")
            ],
            PlatformVariance: OpenCvNumericVariance));

        Add(new NodeContractMetadata(
            NodeType: "output.saveImage",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "managed",
            ParameterMigration: "output.saveImage.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("namingMode / conflictPolicy", "overwrite boolean", "fixed / fail", "Replaced legacy overwrite flag with explicit namingMode and conflictPolicy.")
            ]));

        Add(new NodeContractMetadata(
            NodeType: "output.exportResult",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "managed",
            ParameterMigration: "output.exportResult.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("conflictPolicy", "overwrite boolean", "fail", "Replaced legacy overwrite flag with conflictPolicy.")
            ]));

        Add(new NodeContractMetadata(
            NodeType: "output.httpRequest",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "managed",
            ParameterMigration: "output.httpRequest.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("retries", "retryPolicy (never|once|backoff)", "0", "Mapped legacy retryPolicy string onto numeric retries count.")
            ]));

        Add(new NodeContractMetadata(
            NodeType: "jlvision.dxfImport",
            SchemaVersion: 2,
            InputPortVersion: 2,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "jlvision",
            ParameterMigration: "jlvision.dxf.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("operator", "read", "removed", "Split from jlvision.dxf; removed unused contours input port.")
            ],
            PlatformVariance: JlVisionFallbackVariance));

        Add(new NodeContractMetadata(
            NodeType: "jlvision.dxfExport",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "jlvision",
            ParameterMigration: "jlvision.dxf.v1-to-v2",
            ParameterDefaultChanges:
            [
                new("operator", "write", "removed", "Split from jlvision.dxf; removed unused importSummary output port.")
            ],
            PlatformVariance: JlVisionFallbackVariance));

        foreach (var planeNode in new[] { "jlvision.worldPlaneDirect", "jlvision.worldPlaneMap", "jlvision.worldPlaneApply", "jlvision.worldPlaneContour" })
        {
            Add(new NodeContractMetadata(
                NodeType: planeNode,
                SchemaVersion: 2,
                InputPortVersion: 2,
                OutputPortVersion: 2,
                MinRuntimeVersion: CurrentRuntimeVersion,
                AlgorithmBackend: "jlvision",
                ParameterMigration: "jlvision.worldPlane.v1-to-v2",
                UnitChanges:
                [
                    new("world coordinates", "px", "mm (calibrated plane)", "World-plane outputs and contours use physical plane units defined by calibration.")
                ],
                CoordinateSystemChanges:
                [
                    new("mapRef / world frame", "mapRows+mapColumns+mapInfo ports", "mapRef / explicit world frame", "Split from jlvision.worldPlane mega-node and collapsed three map ports into mapRef.")
                ],
                PlatformVariance: JlVisionFallbackVariance));
        }

        foreach (var genNode in new[] { "jlvision.regionGen", "jlvision.contourGen" })
        {
            Add(new NodeContractMetadata(
                NodeType: genNode,
                SchemaVersion: 2,
                InputPortVersion: 2,
                OutputPortVersion: 2,
                MinRuntimeVersion: CurrentRuntimeVersion,
                AlgorithmBackend: "jlvision",
                ParameterMigration: $"{genNode}.v1-to-v2",
                CoordinateSystemChanges:
                [
                    new("generator inputs", "mega-node image/region/contour inputs", "zero-input generator", "Split from mega-nodes; pruned legacy unused data input edges and imageGen.transform output.")
                ],
                PlatformVariance: JlVisionFallbackVariance));
        }

        // jlvision.imageGen v2→v3 (2026-12-22 参数契约收口)：执行器一直读取但目录未声明的三个参数
        // （outputBitDepth / outputColorSpace / pixelBudget）补入目录声明。默认值与旧执行器硬编码 fallback
        // 完全一致，旧文档迁移时由 NodeParameterMigration 显式回填，保证历史工作流语义不变。
        Add(new NodeContractMetadata(
            NodeType: "jlvision.imageGen",
            SchemaVersion: 3,
            InputPortVersion: 2,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "jlvision",
            ParameterMigration: "jlvision.imageGen.v2-to-v3",
            ParameterDefaultChanges:
            [
                new("outputBitDepth", null, "auto", "Declared in the catalog with the legacy executor fallback 'auto' (no depth conversion)."),
                new("outputColorSpace", null, "auto", "Declared in the catalog with the legacy executor fallback 'auto' (keep generator channel layout)."),
                new("pixelBudget", null, "64000000", "Declared in the catalog with the legacy executor fallback 64000000; combined with maxOutputPixels via the smaller limit.")
            ],
            CoordinateSystemChanges:
            [
                new("generator inputs", "mega-node image/region/contour inputs", "zero-input generator", "Split from mega-nodes; pruned legacy unused data input edges and imageGen.transform output.")
            ],
            PlatformVariance: JlVisionFallbackVariance));

        foreach (var calNode in new[] { "calibration.planar", "calibration.handEye2D", "calibration.handEye3D" })
        {
            Add(new NodeContractMetadata(
                NodeType: calNode,
                SchemaVersion: 1,
                InputPortVersion: 1,
                OutputPortVersion: 1,
                MinRuntimeVersion: CurrentRuntimeVersion,
                AlgorithmBackend: "opencv",
                UnitChanges:
                [
                    new("calibrated transform", "px", "mm / deg", "Transforms image pixel coordinates into physical calibration asset units.")
                ],
                PlatformVariance: OpenCvNumericVariance));
        }

        return map;
    }
}
