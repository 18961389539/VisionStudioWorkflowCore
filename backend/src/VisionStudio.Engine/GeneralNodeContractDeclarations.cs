using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

internal static class GeneralNodeContractDeclarations
{
    private const string CurrentRuntimeVersion = NodeContractVersionPolicy.CurrentRuntimeVersion;

    public static void Register(Action<NodeContractMetadata> add)
    {
        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.HybridVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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

        add(new NodeContractMetadata(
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

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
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

        add(new NodeContractMetadata(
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

        add(new NodeContractMetadata(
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

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.JlVisionFallbackVariance));

        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.JlVisionFallbackVariance));

        foreach (var planeNode in new[] { "jlvision.worldPlaneDirect", "jlvision.worldPlaneMap", "jlvision.worldPlaneApply", "jlvision.worldPlaneContour" })
        {
            add(new NodeContractMetadata(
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
                PlatformVariance: NodeBackendResolver.JlVisionFallbackVariance));
        }

        foreach (var genNode in new[] { "jlvision.regionGen", "jlvision.contourGen" })
        {
            add(new NodeContractMetadata(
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
                PlatformVariance: NodeBackendResolver.JlVisionFallbackVariance));
        }

        // jlvision.imageGen v2→v3 (2026-12-22 参数契约收口)：执行器一直读取但目录未声明的三个参数
        // （outputBitDepth / outputColorSpace / pixelBudget）补入目录声明。默认值与旧执行器硬编码 fallback
        // 完全一致，旧文档迁移时由 NodeParameterMigration 显式回填，保证历史工作流语义不变。
        add(new NodeContractMetadata(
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
            PlatformVariance: NodeBackendResolver.JlVisionFallbackVariance));

        add(new NodeContractMetadata(
            NodeType: "defect.dataset",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "defect.dataset.v1-to-v2",
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));

        add(new NodeContractMetadata(
            NodeType: "inference.classification",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "onnx",
            ParameterMigration: "inference.classification.v1-to-v2"));

        add(new NodeContractMetadata(
            NodeType: "inference.obb",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "onnx",
            ParameterMigration: "inference.obb.v1-to-v2"));

        add(new NodeContractMetadata(
            NodeType: "recognition.ocr",
            SchemaVersion: 2,
            InputPortVersion: 1,
            OutputPortVersion: 1,
            MinRuntimeVersion: CurrentRuntimeVersion,
            AlgorithmBackend: "opencv",
            ParameterMigration: "recognition.ocr.v1-to-v2",
            PlatformVariance: NodeBackendResolver.OpenCvNumericVariance));
    }
}
