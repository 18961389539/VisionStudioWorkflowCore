using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

internal static class MeasurementNodeContractDeclarations
{
    private const string CurrentRuntimeVersion = NodeContractVersionPolicy.CurrentRuntimeVersion;

    public static void Register(Action<NodeContractMetadata> add)
    {
        // coordinate.point v1→v2：像素来源 + 物理帧名（如 Workpiece + px）从"静默接受"改为运行期/发布期拒绝。
        // 旧配方保留原参数解释，但需显式把 frame 改为 ImagePixel（或经标定链转物理帧）才能继续使用。
        add(new NodeContractMetadata(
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

        add(new NodeContractMetadata(
            NodeType: "measure.caliper",
            SchemaVersion: 4,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.caliper.v3-to-v4",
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

        add(new NodeContractMetadata(
            NodeType: "measure.caliperWidth",
            SchemaVersion: 3,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.caliperWidth.v2-to-v3",
            UnitChanges:
            [
                new("edgeThreshold / thresholdUnit", "raw-gray", "normalized-8bit-gray-levels", "Reports inputBitDepth and thresholdUnit='normalized-8bit'.")
            ],
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
            NodeType: "measure.caliperArray",
            SchemaVersion: 3,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.caliperArray.v2-to-v3",
            UnitChanges:
            [
                new("edgeThreshold / thresholdUnit", "raw-gray", "normalized-8bit-gray-levels", "Reports per-station profile coordinate contract and normalized-8bit threshold unit.")
            ],
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
            NodeType: "measure.caliperCircle",
            SchemaVersion: 3,
            InputPortVersion: 2,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.caliperCircle.v2-to-v3",
            ParameterDefaultChanges:
            [
                new("samplingMode", "step (when angleStepDeg present)", "count", "Legacy recipes with angleStepDeg preserve samplingMode='step'."),
                new("maxFitOutliers", "omitted", "0", "Legacy recipes preserve maxFitOutliers=0 so circle fitting behavior remains unchanged.")
            ],
            CoordinateSystemChanges:
            [
                new("circle + transform", "single-or-double-applied", "single-frame-enforced", "Compiler rejects wiring both corrected circle and transform from roi.transform to prevent double-shift.")
            ],
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
            NodeType: "measure.caliperLine",
            SchemaVersion: 3,
            InputPortVersion: 1,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "measure.caliperLine.v2-to-v3",
            ParameterDefaultChanges:
            [
                new("maxFitOutliers", "omitted", "0", "Legacy recipes preserve maxFitOutliers=0 for deterministic RANSAC/least-squares fit.")
            ],
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
            NodeType: "match.shape",
            SchemaVersion: 4,
            InputPortVersion: 2,
            OutputPortVersion: 2,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "hybrid",
            ParameterMigration: "match.shape.v3-to-v4",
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
            PlatformVariance: NodeBackendResolver.HybridVariance));

        foreach (var calNode in new[] { "calibration.planar", "calibration.handEye2D", "calibration.handEye3D" })
        {
            add(new NodeContractMetadata(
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
                PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));
        }
    }
}
