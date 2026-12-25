using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class UnifiedGeometryFitAcceptanceTests
{
    private static NodeDefinition Node(string type, object parameters) =>
        new("n1", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)));

    private static VisionPoint2D[] CirclePoints(double cx, double cy, double r, int count, double startDeg = 0, double spanDeg = 360) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var a = (startDeg + spanDeg * i / count) * Math.PI / 180.0;
            return new VisionPoint2D(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
        }).ToArray();

    private static VisionPoint2D[] EllipsePoints(double cx, double cy, double a, double b, double angleDeg, int count)
    {
        var rad = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        return Enumerable.Range(0, count).Select(i =>
        {
            var t = 2 * Math.PI * i / count;
            var lx = a * Math.Cos(t);
            var ly = b * Math.Sin(t);
            return new VisionPoint2D(cx + lx * cos - ly * sin, cy + lx * sin + ly * cos);
        }).ToArray();
    }

    private static VisionPoint2D[] LinePoints(double x0, double y0, double angleDeg, double length, int count)
    {
        var rad = angleDeg * Math.PI / 180.0;
        var ux = Math.Cos(rad);
        var uy = Math.Sin(rad);
        return Enumerable.Range(0, count).Select(i =>
        {
            var s = count == 1 ? 0 : length * i / (count - 1);
            return new VisionPoint2D(x0 + ux * s, y0 + uy * s);
        }).ToArray();
    }

    private static VisionPoint2D[] TransformPoints(IReadOnlyList<VisionPoint2D> pts, double tx, double ty, double rotDeg, double scale)
    {
        var rad = rotDeg * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        return pts.Select(p =>
        {
            var sx = p.X * scale;
            var sy = p.Y * scale;
            return new VisionPoint2D(sx * cos - sy * sin + tx, sx * sin + sy * cos + ty);
        }).ToArray();
    }

    [Fact]
    public async Task NormalPointSets_ProduceUnifiedContract_AcrossAllGeometryTypes()
    {
        using var registry = new VisionNodeRegistry();
        var fitGeomCatalog = BuiltInNodeCatalog.Require(BuiltInNodeTypes.MeasureFitGeometry);
        var fitCircleCatalog = BuiltInNodeCatalog.Require("measure.fitCircle");
        registry.Register(fitGeomCatalog, new FitGeometryNode(), "builtin");
        registry.Register(fitCircleCatalog, new FitCircleNode(), "builtin");
        Assert.True(registry.IsRegistered(BuiltInNodeTypes.MeasureFitGeometry));

        // 1. Circle via measure.fitGeometry (+ MeasurementResultContract.Enrich)
        var circleNode = Node(BuiltInNodeTypes.MeasureFitGeometry, new
        {
            geometryType = "circle",
            fitMethod = "taubin",
            coordinateSystem = "world",
            calibrationVersion = "cal-v2.1",
            pointSource = "edge-caliper",
            roiCropped = true
        });
        var circleRes = MeasurementResultContract.Enrich(
            circleNode,
            fitGeomCatalog,
            await new FitGeometryNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(CirclePoints(100.2, 88.4, 25.1, 36)) }),
                circleNode,
                default));

        Assert.True(circleRes.Outputs["found"].Require<bool>("found"));
        var circleFit = UnifiedGeometryFitResult.TryParse(circleRes.Outputs["geometryFitJson"].Require<string>("geometryFitJson"));
        Assert.NotNull(circleFit);
        Assert.Equal("circle", circleFit!.GeometryType);
        Assert.NotNull(circleFit.Center);
        Assert.InRange(circleFit.Center!.X, 100.19, 100.21);
        Assert.InRange(circleFit.Center.Y, 88.39, 88.41);
        Assert.InRange(circleFit.Radius!.Value, 25.09, 25.11);
        Assert.True(circleFit.Residual < 1e-6);
        Assert.Equal(1.0, circleFit.InlierRatio, 6);
        Assert.NotNull(circleFit.Uncertainty);
        Assert.NotNull(circleFit.Uncertainty!.Radius);
        Assert.Equal("world", circleFit.CoordinateSystem);
        Assert.Equal("cal-v2.1", circleFit.CalibrationVersion);
        Assert.Equal("edge-caliper", circleFit.PointSource);
        Assert.True(circleFit.RoiCropped);

        // 2. Line via measure.fitGeometry
        var lineRes = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(LinePoints(10, 20, 35, 100, 20)) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "line", fitMethod = "tls" }),
            default);
        var lineFit = UnifiedGeometryFitResult.TryParse(lineRes.Outputs["geometryFitJson"].Require<string>("geometryFitJson"));
        Assert.NotNull(lineFit);
        Assert.True(lineFit!.Found);
        Assert.Equal("line", lineFit.GeometryType);
        Assert.InRange(lineFit.Length!.Value, 99.9, 100.1);
        Assert.True(lineFit.Residual < 1e-6);

        // 3. Ellipse via measure.fitGeometry
        var ellipseRes = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(EllipsePoints(200, 150, 60, 30, 25, 48)) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "ellipse", fitMethod = "huber" }),
            default);
        var ellipseFit = UnifiedGeometryFitResult.TryParse(ellipseRes.Outputs["geometryFitJson"].Require<string>("geometryFitJson"));
        Assert.NotNull(ellipseFit);
        Assert.True(ellipseFit!.Found);
        Assert.Equal("ellipse", ellipseFit.GeometryType);
        Assert.InRange(ellipseFit.SemiMajor!.Value, 59.9, 60.1);
        Assert.InRange(ellipseFit.SemiMinor!.Value, 29.9, 30.1);

        // 4. Existing fitLine / fitCircle / fitEllipse also emit geometryFitJson
        var legacyCircle = await new FitCircleNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(CirclePoints(50, 60, 20, 24)) }),
            Node("measure.fitCircle", new { fitMethod = "taubin" }),
            default);
        var legacyCircleFit = UnifiedGeometryFitResult.TryParse(legacyCircle.Outputs["geometryFitJson"].Require<string>("geometryFitJson"));
        Assert.NotNull(legacyCircleFit);
        Assert.Equal("circle", legacyCircleFit!.GeometryType);
        Assert.InRange(legacyCircleFit.Radius!.Value, 19.99, 20.01);
    }

    [Theory]
    [InlineData("ransac")]
    [InlineData("huber")]
    [InlineData("tukey")]
    public async Task FixedOutlierRatio_RemainsControlled_UnderRansacAndMEstimators(string method)
    {
        var inliers = CirclePoints(120, 90, 40, 30);
        var outliers = Enumerable.Range(0, 10).Select(i => new VisionPoint2D(250 + i * 5, 250 - i * 3)).ToArray(); // 25% outliers
        var combined = inliers.Concat(outliers).ToArray();

        var res = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(combined) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new
            {
                geometryType = "circle",
                fitMethod = method,
                seedInlierThreshold = 1.5,
                maxResidualLimit = 1.0,
                maxOutlierRatio = 0.35,
                minValidPoints = 20
            }),
            default);

        var fit = UnifiedGeometryFitResult.TryParse(res.Outputs["geometryFitJson"].Require<string>("geometryFitJson"));
        Assert.NotNull(fit);
        Assert.True(fit!.Found);
        Assert.InRange(fit.Center!.X, 119.0, 121.0);
        Assert.InRange(fit.Center.Y, 89.0, 91.0);
        Assert.InRange(fit.Radius!.Value, 39.0, 41.0);
        Assert.InRange(fit.InlierRatio, 0.70, 0.85);
        Assert.True(fit.Residual < 1.0);
    }

    [Fact]
    public async Task InsufficientPoints_ReturnsStructuredFailure_WithClearReason()
    {
        var fitGeom = new FitGeometryNode();

        var lineFail = await fitGeom.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList([new(1, 2)]) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "line" }),
            default);
        Assert.False(lineFail.Outputs["found"].Require<bool>("found"));
        Assert.Equal("insufficient-points", lineFail.Outputs["failureReason"].Require<string>("failureReason"));

        var circleFail = await fitGeom.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList([new(0, 0), new(10, 0)]) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "circle" }),
            default);
        Assert.False(circleFail.Outputs["found"].Require<bool>("found"));
        Assert.Equal("insufficient-points", circleFail.Outputs["failureReason"].Require<string>("failureReason"));

        var ellipseFail = await fitGeom.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(CirclePoints(0, 0, 10, 4)) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "ellipse" }),
            default);
        Assert.False(ellipseFail.Outputs["found"].Require<bool>("found"));
        Assert.Equal("insufficient-points", ellipseFail.Outputs["failureReason"].Require<string>("failureReason"));

        // minValidPoints gate
        var minValidFail = await fitGeom.ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(CirclePoints(0, 0, 10, 6)) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "circle", minValidPoints = 10 }),
            default);
        Assert.False(minValidFail.Outputs["found"].Require<bool>("found"));
        Assert.Equal("insufficient-inliers", minValidFail.Outputs["failureReason"].Require<string>("failureReason"));
    }

    [Fact]
    public async Task CollinearPoints_FittingCircleAndEllipse_DetectsDegeneracy()
    {
        var collinear = Enumerable.Range(0, 15).Select(i => new VisionPoint2D(10 + i * 4.0, 20 + i * 2.0)).ToArray();

        var circleRes = await new FitCircleNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(collinear) }),
            Node("measure.fitCircle", new { }),
            default);
        Assert.False(circleRes.Outputs["found"].Require<bool>("found"));
        Assert.True(circleRes.Outputs["isDegenerate"].Require<bool>("isDegenerate"));
        Assert.Equal("collinear-points", circleRes.Outputs["failureReason"].Require<string>("failureReason"));

        var geomCircleRes = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(collinear) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "circle" }),
            default);
        Assert.False(geomCircleRes.Outputs["found"].Require<bool>("found"));
        Assert.True(geomCircleRes.Outputs["isDegenerate"].Require<bool>("isDegenerate"));
        Assert.Equal("collinear-points", geomCircleRes.Outputs["failureReason"].Require<string>("failureReason"));

        var geomEllipseRes = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(collinear) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "ellipse" }),
            default);
        Assert.False(geomEllipseRes.Outputs["found"].Require<bool>("found"));
        Assert.True(geomEllipseRes.Outputs["isDegenerate"].Require<bool>("isDegenerate"));
        Assert.Equal("near-collinear", geomEllipseRes.Outputs["failureReason"].Require<string>("failureReason"));
    }

    [Fact]
    public async Task RotationTranslationAndScaling_TransformGeometryEquivariantly()
    {
        var baseCircle = CirclePoints(10, -5, 20, 36);
        const double tx = 135.5;
        const double ty = -42.25;
        const double rotDeg = 37.0;
        const double scale = 2.5;
        var transformed = TransformPoints(baseCircle, tx, ty, rotDeg, scale);

        var rad = rotDeg * Math.PI / 180.0;
        var expectedCx = (10 * scale) * Math.Cos(rad) - (-5 * scale) * Math.Sin(rad) + tx;
        var expectedCy = (10 * scale) * Math.Sin(rad) + (-5 * scale) * Math.Cos(rad) + ty;
        var expectedR = 20 * scale;

        var res = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(transformed) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "circle", fitMethod = "taubin" }),
            default);
        var fit = UnifiedGeometryFitResult.TryParse(res.Outputs["geometryFitJson"].Require<string>("geometryFitJson"));
        Assert.NotNull(fit);
        Assert.True(fit!.Found);
        Assert.InRange(fit.Center!.X, expectedCx - 1e-6, expectedCx + 1e-6);
        Assert.InRange(fit.Center.Y, expectedCy - 1e-6, expectedCy + 1e-6);
        Assert.InRange(fit.Radius!.Value, expectedR - 1e-6, expectedR + 1e-6);

        // Also check ellipse rotation + scaling
        var baseEllipse = EllipsePoints(0, 0, 30, 12, 15, 48);
        var transformedEllipse = TransformPoints(baseEllipse, 50, 80, 40, 1.5);
        var eRes = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(transformedEllipse) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "ellipse", fitMethod = "taubin" }),
            default);
        var eFit = UnifiedGeometryFitResult.TryParse(eRes.Outputs["geometryFitJson"].Require<string>("geometryFitJson"));
        Assert.NotNull(eFit);
        Assert.True(eFit!.Found);
        Assert.InRange(eFit.Center!.X, 49.99, 50.01);
        Assert.InRange(eFit.Center.Y, 79.99, 80.01);
        Assert.InRange(eFit.SemiMajor!.Value, 44.99, 45.01);
        Assert.InRange(eFit.SemiMinor!.Value, 17.99, 18.01);
        Assert.InRange(eFit.Angle!.Value, 54.9, 55.1);
    }

    [Fact]
    public async Task DeterministicManagedMath_IsReproducibleWithinCrossPlatformTolerance()
    {
        const double tolerance = 1e-9;
        var pts = CirclePoints(100.2, 88.4, 25.1, 40)
            .Concat([new VisionPoint2D(300, 300), new VisionPoint2D(-100, -100)])
            .ToArray();

        var r1 = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(pts) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "circle", fitMethod = "ransac", seedInlierThreshold = 1.0 }),
            default);
        var r2 = await new FitGeometryNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(pts) }),
            Node(BuiltInNodeTypes.MeasureFitGeometry, new { geometryType = "circle", fitMethod = "ransac", seedInlierThreshold = 1.0 }),
            default);

        var f1 = UnifiedGeometryFitResult.TryParse(r1.Outputs["geometryFitJson"].Require<string>("geometryFitJson"))!;
        var f2 = UnifiedGeometryFitResult.TryParse(r2.Outputs["geometryFitJson"].Require<string>("geometryFitJson"))!;

        Assert.InRange(Math.Abs(f1.Center!.X - f2.Center!.X), 0, tolerance);
        Assert.InRange(Math.Abs(f1.Center.Y - f2.Center.Y), 0, tolerance);
        Assert.InRange(Math.Abs(f1.Radius!.Value - f2.Radius!.Value), 0, tolerance);
        Assert.InRange(Math.Abs(f1.Residual - f2.Residual), 0, tolerance);
        Assert.InRange(Math.Abs(f1.InlierRatio - f2.InlierRatio), 0, tolerance);
    }
}
