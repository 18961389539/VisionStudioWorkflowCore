namespace VisionStudio.Engine;

internal static class InspectionCatalog
{
    private static PortDescriptor P(string name, VisionDataType type = VisionDataType.Double) => new(name, type);
    internal static readonly NodeCatalogItem[] Items =
    [
        new("measure.fuzzyCaliper", "Fuzzy Edge Pair", "Measurement",
            [P("exec", VisionDataType.Control), P("image", VisionDataType.Image)],
            [P("found", VisionDataType.Boolean), P("width"), P("leftX"), P("rightX"), P("score"), P("next", VisionDataType.Control)],
            [
                new("row", "Row (-1 = center)", "number", -1, -1, 65535, 1, Description: "Center row in pixels. -1 selects the middle row."),
                new("halfHeight", "HalfHeight", "number", 2, 1, 2048, 1, Description: "Rows above and below the center to average."),
                new("threshold", "Threshold", "number", 20, 1, 255, 1, Description: "Minimum absolute gray step."),
                new("expectedWidth", "Expected width (0 = any)", "number", 0, 0, 65535, 1, Description: "Target distance in pixels. Zero disables width weighting."),
                new("tolerance", "Tolerance", "number", 5, 0.01, 65535, 0.01, Description: "Maximum deviation in pixels."),
                new("minScore", "MinScore", "number", 0.2, 0, 1, 0.01, Description: "Minimum weighted edge score from 0 to 1."),
            ], "Score opposite edges in a horizontal band. Width and positions in pixels.", "builtin"),
        new("measure.fuzzyEdge", "Fuzzy Edge Location", "Measurement",
            [P("exec", VisionDataType.Control), P("image", VisionDataType.Image)],
            [P("found", VisionDataType.Boolean), P("x"), P("amplitude"), P("score"), P("next", VisionDataType.Control)],
            [
                new("row", "Row (-1 = center)", "number", -1, -1, 65535, 1, Description: "Center row in pixels. -1 selects the middle row."),
                new("halfHeight", "HalfHeight", "number", 2, 1, 2048, 1, Description: "Rows above and below the center to average."),
                new("threshold", "Threshold", "number", 20, 1, 255, 1, Description: "Minimum absolute gray step."),
                new("expectedX", "Expected X (-1 = any)", "number", -1, -1, 65535, 1, Description: "Target column in pixels. -1 disables position weighting."),
                new("tolerance", "Tolerance", "number", 5, 0.01, 65535, 0.01, Description: "Maximum deviation in pixels."),
                new("minScore", "MinScore", "number", 0.2, 0, 1, 0.01, Description: "Minimum weighted edge score from 0 to 1."),
            ], "Score an edge by strength and proximity to the target X.", "builtin"),
        new("measure.grayProjection", "Gray Projection", "Measurement",
            [P("exec", VisionDataType.Control), P("image", VisionDataType.Image)],
            [P("found", VisionDataType.Boolean), P("profile", VisionDataType.NumberList), P("startX"), P("next", VisionDataType.Control)],
            [
                new("row", "Row (-1 = center)", "number", -1, -1, 65535, 1, Description: "Center row in pixels. -1 selects the middle row."),
                new("halfHeight", "HalfHeight", "number", 2, 1, 2048, 1, Description: "Rows above and below the center to average."),
            ], "Average a horizontal band into a left-to-right intensity profile.", "builtin"),
        new("calibration.gridRectification", "Grid Rectification", "Calibration",
            [P("exec", VisionDataType.Control), P("image", VisionDataType.Image), P("points", VisionDataType.PointList)],
            [P("found", VisionDataType.Boolean), P("image", VisionDataType.Image), P("next", VisionDataType.Control)],
            [
                new("columns", "Columns", "number", 4, 2, 128, 1, Description: "Number of measured points per row."),
                new("rows", "Rows", "number", 4, 2, 128, 1, Description: "Number of measured point rows."),
                new("spacing", "Spacing", "number", 32, 2, 2048, 1, Description: "Output pixel pitch between neighboring points."),
            ], "Rectify using measured grid points in row-major order. Output covers the grid only.", "builtin"),
        new("match.modelQuality", "Template Quality", "Matching",
            [P("exec", VisionDataType.Control), P("image", VisionDataType.Image)],
            [P("found", VisionDataType.Boolean), P("coverage", VisionDataType.NumberList), P("usableLevels", VisionDataType.Integer), P("next", VisionDataType.Control)],
            [
                new("levels", "Levels", "number", 3, 1, 8, 1, Description: "Number of image scales to inspect."),
                new("contrast", "Contrast", "number", 20, 1, 255, 1, Description: "Contrast used to extract template edges."),
                new("minCoverage", "MinCoverage", "number", 0.01, 0, 1, 0.01, Description: "Minimum fraction of feature pixels for a useful level."),
            ], "Measure feature coverage at each pyramid level. Coverage is not match confidence.", "builtin"),
        new("match.contourDistance", "Contour Distance Field Match", "Matching",
            [P("exec", VisionDataType.Control), P("reference", VisionDataType.PointList), P("points", VisionDataType.PointList)],
            [P("found", VisionDataType.Boolean), P("distances", VisionDataType.NumberList), P("meanDistance"), P("maxError"), P("passed", VisionDataType.Boolean), P("next", VisionDataType.Control)],
            [
                new("maxDistance", "MaxDistance", "number", 30, 1, 1024, 1, Description: "Clip distances above this pixel limit. Must exceed tolerance."),
                new("tolerance", "Tolerance", "number", 5, 0.01, 65535, 0.01, Description: "Maximum deviation in pixels."),
            ], "Compare aligned point lists by directed nearest sample distances, clipped to maxDistance.", "builtin"),
        new("defect.glueBead", "Glue Bead Continuity", "Defect",
            [P("exec", VisionDataType.Control), P("image", VisionDataType.Image)],
            [P("found", VisionDataType.Boolean), P("components", VisionDataType.Integer), P("endpoints", VisionDataType.Integer), P("branches", VisionDataType.Integer), P("passed", VisionDataType.Boolean), P("image", VisionDataType.Image), P("next", VisionDataType.Control)],
            [
                new("threshold", "Threshold", "number", 20, 1, 255, 1, Description: "Minimum foreground brightness."),
                new("closed", "Closed loop", "boolean", false, Description: "Require a loop instead of an open bead with two endpoints."),
            ], "Check one bright bead on a dark background for breaks, branches and optional loop closure.", "builtin"),
        new("defect.scratch", "Linear Scratch Detection", "Defect",
            [P("exec", VisionDataType.Control), P("image", VisionDataType.Image)],
            [P("found", VisionDataType.Boolean), P("count", VisionDataType.Integer), P("lengths", VisionDataType.NumberList), P("maxLength"), P("image", VisionDataType.Image), P("next", VisionDataType.Control)],
            [
                new("sigma", "Sigma", "number", 1.5, 0.5, 10, 0.1, Description: "Scale of dark line detection in pixels."),
                new("low", "Low", "number", 3, 0.1, 255, 0.1, Description: "Weak line response threshold."),
                new("high", "High", "number", 8, 0.1, 255, 0.1, Description: "Minimum strong line response."),
                new("minLength", "MinLength", "number", 10, 1, 65535, 1, Description: "Minimum retained scratch length in pixels."),
            ], "Extract dark line candidates and filter by minimum length in pixels.", "builtin"),
    ];
}
