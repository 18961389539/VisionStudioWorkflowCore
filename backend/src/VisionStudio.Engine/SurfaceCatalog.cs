namespace VisionStudio.Engine;

internal static class SurfaceCatalog
{
    internal static readonly NodeCatalogItem[] Items =
    [
        new("feature.centerline", "Subpixel Centerline", "Feature",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
                new("contrast", "Minimum contrast", "number", 15, 1, 255, 1, Description: "Minimum gray level difference."),
                new("light", "Bright foreground", "boolean", false, Description: "Enable for bright objects on a dark background."),
            ], "Extract horizontal or vertical line centers on a uniform background.", "builtin"),
        new("contour.repair", "Bridge Broken Contours", "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
                new("gap", "Maximum gap", "number", 5, 0, 500, 0.1, Description: "Maximum endpoint separation in pixels."),
            ], "Join nearby endpoints of open contours.", "builtin"),
        new("contour.mergeCircular", "Merge Cocircular Arcs", "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
                new("gap", "Maximum gap", "number", 5, 0, 500, 0.1, Description: "Maximum endpoint separation in pixels."),
                new("radiusTolerance", "Radius tolerance", "number", 2, 0.1, 500, 0.1, Description: "Maximum radius difference in pixels."),
                new("centerTolerance", "Center tolerance", "number", 3, 0.1, 500, 0.1, Description: "Maximum center separation in pixels."),
            ], "Join nearby arcs with similar circles.", "builtin"),
        new("contour.mergeLinear", "Merge Collinear Lines", "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
                new("gap", "Maximum gap", "number", 5, 0, 500, 0.1, Description: "Maximum endpoint separation in pixels."),
                new("angle", "Angle tolerance", "number", 5, 0, 45, 0.1, Description: "Maximum direction difference in degrees."),
                new("shift", "Line offset", "number", 2, 0, 100, 0.1, Description: "Maximum transverse offset in pixels."),
            ], "Join line segments within angle and offset limits.", "builtin"),
        new("image.inpaint", "Masked Image Repair", "Preprocess",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image), new("mask", VisionDataType.Image)],
            [new("image", VisionDataType.Image), new("next", VisionDataType.Control)],
            [
                new("precision", "Precision", "number", 0.01, 0.001, 1, 0.001, Description: "Harmonic solver precision on Windows."),
                new("radius", "Radius", "number", 3, 1, 20, 1, Description: "Portable inpainting radius in pixels."),
            ], "Repair nonzero mask pixels in grayscale.", "builtin"),
        new("defect.localTexture", "Local Texture Anomaly", "Defect",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image)],
            [new("image", VisionDataType.Image), new("count", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
                new("window", "Window size", "number", 9, 3, 63, 2, Description: "Odd square window in pixels."),
                new("minEntropy", "Minimum entropy", "number", 2, 0, 8, 0.1, Description: "Flag neighborhoods below this entropy in bits."),
            ], "Detect low entropy neighborhoods in textured surfaces.", "builtin"),
        new("measure.textureEntropy", "Region Texture Entropy", "Measurement",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image), new("mask", VisionDataType.Image)],
            [new("entropy", VisionDataType.Double), new("count", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
            ], "Measure gray entropy in a nonempty mask.", "builtin"),
        new("region.markerSplit", "Marker Watershed Split", "Region",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image), new("markers", VisionDataType.Image)],
            [new("image", VisionDataType.Image), new("count", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
            ], "Split an elevation image from disconnected nonzero seed components.", "builtin"),
        new("defect.unevenLight", "Uneven Lighting Defects", "Defect",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image)],
            [new("image", VisionDataType.Image), new("count", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
                new("window", "Window size", "number", 9, 3, 63, 2, Description: "Odd square window in pixels."),
                new("contrast", "Minimum contrast", "number", 15, 1, 255, 1, Description: "Minimum gray level difference."),
                new("light", "Bright foreground", "boolean", false, Description: "Enable for bright objects on a dark background."),
            ], "Compare against the local mean and output mask and pixel count.", "builtin"),
    ];
}
