using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 缺陷节点统一目录契约（2026-12-18）——与 <see cref="PreprocessCatalogContract"/> 同构。
///
/// 在目录构建期把统一缺陷端口与参数注入所有 Category=Defect 节点：
/// 输出 found/confirmed/passed/defectCount/defectType/defectLevel/confidence/
/// totalArea/maxArea/maxLength/maxWidth/centroid/boundingBox/contours/mask/
/// severity/quality/diagnosticsJson；
/// 参数统一支持 ROI/mask、最小缺陷面积、合并距离、边界排除、形态学后处理、
/// 像素→物理单位、缺陷等级、置信度、算法版本、样本保存与误报/漏报统计。
/// 节点已有同名端口/参数时不覆盖，保证既有配方语义不变。
/// </summary>
internal static class DefectCatalogContract
{
    private static readonly PortDescriptor[] UnifiedOutputs =
    [
        new("found", VisionDataType.Boolean),
        new("confirmed", VisionDataType.Boolean),
        new("passed", VisionDataType.Boolean),
        new("defectCount", VisionDataType.Integer),
        new("defectType", VisionDataType.String, Required: false),
        new("defectLevel", VisionDataType.String, Required: false),
        new("confidence", VisionDataType.Double),
        new("totalArea", VisionDataType.Double),
        new("maxArea", VisionDataType.Double),
        new("maxLength", VisionDataType.Double),
        new("maxWidth", VisionDataType.Double),
        new("centroid", VisionDataType.Point2D),
        new("boundingBox", VisionDataType.Rectangle2D),
        new("contours", VisionDataType.Contour, Required: false),
        new("mask", VisionDataType.Image, Required: false),
        new("severity", VisionDataType.Double),
        new("quality", VisionDataType.Double),
        new("diagnosticsJson", VisionDataType.String)
    ];

    private static readonly ParameterDescriptor[] UnifiedParameters =
    [
        // ROI / mask
        new("minDefectArea", "Min Defect Area (0=off)", "number", 0, 0, 1e9, 1, Unit: "px²", Group: "Filter",
            Description: "Drop connected defects below this area. 0 disables. Prefer contrast gates first when false positives dominate.")
        { Advanced = true, Integer = true },
        new("mergeDistancePx", "Merge Distance (px)", "number", 0, 0, 100, 1, Unit: "px", Group: "Morphology",
            Description: "Morphological closing distance that merges nearby defect pixels into one region; 0 disables.")
        { Advanced = true },
        new("edgeMarginPx", "Edge Margin (px)", "number", 0, 0, 4096, 1, Unit: "px", Group: "Filter",
            Description: "Exclude defects whose centre lies within this distance of the canvas border; 0 disables. Edge artifacts dominate false positives in most cells.")
        { Advanced = true },
        new("morphologyOpen", "Morphology Open Kernel", "number", 0, 0, 15, 1, Unit: "px", Group: "Morphology",
            Description: "Opening kernel applied to the defect mask before splitting; 0 disables, otherwise 3-15 odd.")
        { Advanced = true, Integer = true },
        new("morphologyClose", "Morphology Close Kernel", "number", 0, 0, 15, 1, Unit: "px", Group: "Morphology",
            Description: "Closing kernel applied after opening; 0 disables, otherwise 3-15 odd.")
        { Advanced = true, Integer = true },
        new("fillHoles", "Fill Holes", "boolean", false, Group: "Morphology",
            Description: "Fill internal holes in thresholded defect regions before connected components.")
        { Advanced = true },

        // 像素 → 物理单位
        new("measurementUnit", "Measurement Unit", "select", "px", Group: "Measurement",
            Options:
            [
                new("Pixels", "px"),
                new("Millimetres", "mm"),
                new("Micrometres", "um"),
                new("Inches", "in")
            ],
            Description: "Unit used for length/depth/area outputs. Positions stay in the sampling coordinate frame.")
        { Advanced = true },
        new("scale", "Pixel Scale", "number", 1, 0, 1000, 0.0001, Group: "Measurement",
            Description: "How many measurementUnit one pixel represents. 0.01 mm/px cameras use 0.01. 1 keeps pixel units.")
        { Advanced = true },
        new("calibrationId", "Calibration Id", "text", string.Empty, Group: "Measurement",
            Description: "Optional calibration record id written into diagnostics for traceability.")
        { Advanced = true },
        new("calibrationVersion", "Calibration Version", "text", string.Empty, Group: "Measurement",
            Description: "Optional calibration version written into diagnostics for traceability.")
        { Advanced = true },

        // 缺陷等级 / 置信度
        new("moderateLevelThreshold", "Moderate Level Threshold", "number", 0, 0, 1e9, 1, Group: "Grading",
            Description: "Severity/area gate at which a defect is graded moderate. 0 keeps the node-native grading.")
        { Advanced = true },
        new("majorLevelThreshold", "Major Level Threshold", "number", 0, 0, 1e9, 1, Group: "Grading",
            Description: "Severity/area gate at which a defect is graded major. 0 keeps the node-native grading.")
        { Advanced = true },
        new("criticalLevelThreshold", "Critical Level Threshold", "number", 0, 0, 1e9, 1, Group: "Grading",
            Description: "Severity/area gate at which a defect is graded critical. 0 keeps the node-native grading.")
        { Advanced = true },
        new("minConfidence", "Min Defect Confidence", "number", 0, 0, 1, 0.01, Group: "Grading",
            Description: "Reject candidates whose confidence is below this value. 0 keeps all.")
        { Advanced = true },

        // 算法后端与版本
        new("algorithmVersion", "Algorithm Version", "text", "1", Group: "Advanced",
            Description: "Version label recorded in diagnosticsJson for backend traceability.")
        { Advanced = true },
        new("thresholdVersion", "Threshold Version", "text", "1", Group: "Advanced",
            Description: "Threshold configuration version associated with detection results and diagnosticsJson.")
        { Advanced = true },

        // 缺陷样本保存
        new("saveSamples", "Save Defect Samples", "boolean", false, Group: "Samples",
            Description: "When enabled, accepted defect crops are written under sampleDirectory and referenced from diagnostics.")
        { Advanced = true },
        new("sampleDirectory", "Sample Directory", "text", "defect-samples", Group: "Samples",
            Description: "Relative working-directory path for defect sample export. Absolute paths and '..' are rejected by the dataset node.")
        { Advanced = true },

        // 误报 / 漏报统计
        new("enableAccuracyStats", "Enable FP/FN Stats", "boolean", false, Group: "Diagnostics",
            Description: "Compare detections against the optional ground-truth JSON and report falsePositiveCount/falseNegativeCount.")
        { Advanced = true },
        new("groundTruthJson", "Ground Truth JSON", "text", string.Empty, Group: "Diagnostics",
            Description: "Optional expected defects JSON used only when enableAccuracyStats is on. Empty skips the comparison.")
        { Advanced = true }
    ];

    public static NodeCatalogItem Apply(NodeCatalogItem item)
    {
        if (!string.Equals(item.Category, "Defect", StringComparison.OrdinalIgnoreCase))
            return item;

        var existingOutputs = item.Outputs.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addedOutputs = UnifiedOutputs.Where(p => !existingOutputs.Contains(p.Name)).ToArray();

        IReadOnlyList<PortDescriptor> outputs = item.Outputs;
        if (addedOutputs.Length > 0)
        {
            // 控制端口 exec/next 保持在末尾，与 PreprocessCatalogContract 一致。
            var nonControl = item.Outputs.Where(p => p.DataType != VisionDataType.Control).ToList();
            var control = item.Outputs.Where(p => p.DataType == VisionDataType.Control).ToList();
            nonControl.AddRange(addedOutputs);
            nonControl.AddRange(control);
            outputs = nonControl.ToArray();
        }

        var existingParams = item.Parameters.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addedParams = UnifiedParameters.Where(p => !existingParams.Contains(p.Name)).ToArray();
        var parameters = addedParams.Length == 0
            ? item.Parameters
            : [.. item.Parameters, .. addedParams];

        return item with { Outputs = outputs, Parameters = parameters };
    }
}
