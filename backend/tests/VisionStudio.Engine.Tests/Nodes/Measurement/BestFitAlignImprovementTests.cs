using System.Text.Json;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.bestFitAlign 增强回归：仿射对齐、点权重、离群点剔除、最大偏差点、
/// 基准点约束、点集/有序轮廓模式与镜像开关。
/// </summary>
public sealed class BestFitAlignImprovementTests
{
    private static NodeDefinition Def(string json = "{}") => new("test", "measure.bestFitAlign", null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new BestFitAlignNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);

    private static Dictionary<string, VisionValue> Inputs(VisionPoint2D[] measured, VisionPoint2D[] reference)
        => new()
        {
            ["measured"] = VisionValue.PointList(measured),
            ["reference"] = VisionValue.PointList(reference)
        };

    private static VisionPoint2D[] Transform(
        VisionPoint2D[] points, double rotationDeg, double scale, double dx, double dy)
    {
        var radians = rotationDeg * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        return points.Select(point => new VisionPoint2D(
            scale * (cos * point.X - sin * point.Y) + dx,
            scale * (sin * point.X + cos * point.Y) + dy)).ToArray();
    }

    private static VisionPoint2D[] InverseAffine(
        VisionPoint2D[] points, double a, double b, double c, double d, double tx, double ty)
    {
        var det = a * d - b * c;
        return points.Select(point =>
        {
            var x = point.X - tx;
            var y = point.Y - ty;
            return new VisionPoint2D((d * x - b * y) / det, (-c * x + a * y) / det);
        }).ToArray();
    }

    private static VisionPoint2D[] SamplePolygon((double X, double Y)[] vertices, int perEdge)
    {
        var points = new List<VisionPoint2D>();
        for (var edge = 0; edge < vertices.Length; edge++)
        {
            var a = vertices[edge];
            var b = vertices[(edge + 1) % vertices.Length];
            for (var slot = 0; slot < perEdge; slot++)
            {
                var t = slot / (double)perEdge;
                points.Add(new VisionPoint2D(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
            }
        }
        return points.ToArray();
    }

    private static (double X, double Y)[] Rectangle(double cx, double cy, double width, double height)
        => [(cx - width / 2, cy - height / 2), (cx + width / 2, cy - height / 2),
            (cx + width / 2, cy + height / 2), (cx - width / 2, cy + height / 2)];

    [Fact]
    public async Task AffineMode_RecoversTranslationAnisotropicScaleAndShear()
    {
        // T 把实测点映射回参考点：q = L·p + t，其中 L=[[1.1,0.15],[-0.05,0.9]]。
        const double a = 1.1, b = 0.15, c = -0.05, d = 0.9, tx = 12, ty = -7;
        var reference = SamplePolygon(Rectangle(150, 140, 120, 80), 16);
        var measured = InverseAffine(reference, a, b, c, d, tx, ty);

        var result = await Run(Inputs(measured, reference),
            """{"fitMode":"affine","alignmentMode":"contourICP","autoInitialRotation":false,"maxIterations":80,"trimFraction":0}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal("affine", result.Outputs["fitMode"].Require<string>("fitMode"));
        Assert.InRange(result.Outputs["rmsError"].Require<double>("rmsError"), 0, 0.05);
        Assert.InRange(result.Outputs["deltaX"].Require<double>("deltaX"), tx - 0.2, tx + 0.2);
        Assert.InRange(result.Outputs["deltaY"].Require<double>("deltaY"), ty - 0.2, ty + 0.2);
        Assert.InRange(result.Outputs["scaleX"].Require<double>("scaleX"), 1.08, 1.12);
        Assert.InRange(result.Outputs["scaleY"].Require<double>("scaleY"), 0.88, 0.93);
        Assert.InRange(result.Outputs["shear"].Require<double>("shear"), 0.05, 0.15);
        Assert.InRange(result.Outputs["determinant"].Require<double>("determinant"), 0.985, 1.01);
        Assert.False(result.Outputs["mirrorApplied"].Require<bool>("mirrorApplied"));
        Assert.False(result.Outputs["allowMirror"].Require<bool>("allowMirror"));
        Assert.False(result.Outputs["rigidScaleEnforced"].Require<bool>("rigidScaleEnforced"));
    }

    [Fact]
    public async Task PointWeights_ShiftFitTowardWeightedPointsAndReportMetadata()
    {
        var reference = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0),
            new VisionPoint2D(100, 60), new VisionPoint2D(0, 60)
        };
        var measured = reference.Select(point => new VisionPoint2D(point.X + 10, point.Y + 5)).ToArray();
        // 第三个点严重偏离；给它极小权重，使刚体变换由其余三个点决定。
        measured[2] = new VisionPoint2D(measured[2].X + 25, measured[2].Y + 18);
        var inputs = Inputs(measured, reference);

        var unweighted = await Run(inputs, """{"fitMode":"rigid","alignmentMode":"procrustes","outlierMethod":"none"}""");
        Assert.True(unweighted.Outputs["found"].Require<bool>("found"));
        Assert.False(unweighted.Outputs["weightedFit"].Require<bool>("weightedFit"));
        Assert.True(Math.Abs(unweighted.Outputs["deltaX"].Require<double>("deltaX") + 10) > 1.0);

        inputs["weights"] = VisionValue.NumberList([1.0, 1.0, 0.001, 1.0]);
        var weighted = await Run(inputs, """{"fitMode":"rigid","alignmentMode":"procrustes","outlierMethod":"none"}""");
        Assert.True(weighted.Outputs["found"].Require<bool>("found"));
        Assert.True(weighted.Outputs["weightedFit"].Require<bool>("weightedFit"));
        Assert.Equal(4, weighted.Outputs["weightedPointCount"].Require<long>("weightedPointCount"));
        Assert.InRange(weighted.Outputs["weightSum"].Require<double>("weightSum"), 3.000, 3.002);
        Assert.InRange(weighted.Outputs["deltaX"].Require<double>("deltaX"), -10.2, -9.8);
        Assert.InRange(weighted.Outputs["deltaY"].Require<double>("deltaY"), -5.2, -4.8);
        Assert.InRange(weighted.Outputs["rotationDeg"].Require<double>("rotationDeg"), -0.2, 0.2);
        Assert.True(weighted.Outputs["weightedRmsError"].Require<double>("weightedRmsError") <
            weighted.Outputs["rmsError"].Require<double>("rmsError"));

        inputs["weights"] = VisionValue.NumberList([1.0, 1.0]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(inputs));
        inputs["weights"] = VisionValue.NumberList([1.0, 1.0, -0.1, 1.0]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(inputs));
        inputs["weights"] = VisionValue.NumberList([0.0, 0.0, 0.0, 0.0]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(inputs));
    }

    [Fact]
    public async Task OutlierRejection_MarksOutlierAndReportsMaxDeviationPoint()
    {
        const int outlierIndex = 40;
        var reference = SamplePolygon(Rectangle(120, 120, 100, 70), 10); // 40 点
        var clean = Transform(reference, 12, 1.0, -8, 6);
        var measured = clean.Append(new VisionPoint2D(210, 230)).ToArray();
        Assert.Equal(outlierIndex + 1, measured.Length);
        var inputs = Inputs(measured, reference);

        var trimmed = await Run(inputs,
            """{"fitMode":"rigid","alignmentMode":"contourICP","outlierMethod":"trim","trimFraction":0.1,"autoInitialRotation":false,"maxIterations":80}""");
        Assert.True(trimmed.Outputs["found"].Require<bool>("found"));
        Assert.Equal("trim", trimmed.Outputs["outlierMethod"].Require<string>("outlierMethod"));
        Assert.True(trimmed.Outputs["outlierCount"].Require<long>("outlierCount") >= 1);
        Assert.True(trimmed.Outputs["inlierRatio"].Require<double>("inlierRatio") < 1);
        Assert.Equal(measured.Length, trimmed.Outputs["inlierCount"].Require<long>("inlierCount")
            + trimmed.Outputs["outlierCount"].Require<long>("outlierCount"));
        Assert.Equal(outlierIndex, trimmed.Outputs["maxDeviationSourceIndex"].Require<long>("maxDeviationSourceIndex"));
        var maxPoint = trimmed.Outputs["maxDeviationPoint"].Require<VisionPoint2D>("maxDeviationPoint");
        var aligned = trimmed.Outputs["alignedPoints"].Require<IReadOnlyList<VisionPoint2D>>("alignedPoints");
        Assert.Equal(aligned[outlierIndex].X, maxPoint.X, 6);
        Assert.Equal(aligned[outlierIndex].Y, maxPoint.Y, 6);
        Assert.Equal(trimmed.Outputs["maxError"].Require<double>("maxError"),
            trimmed.Outputs["maxDeviationDistance"].Require<double>("maxDeviationDistance"), 9);
        using (var indexJson = JsonDocument.Parse(trimmed.Outputs["outlierIndicesJson"].Require<string>("outlierIndicesJson")))
            Assert.Contains(indexJson.RootElement.EnumerateArray().Select(item => item.GetInt32()), index => index == outlierIndex);
        using (var residuals = JsonDocument.Parse(trimmed.Outputs["residualsJson"].Require<string>("residualsJson")))
        {
            var rows = residuals.RootElement.EnumerateArray().ToArray();
            Assert.True(rows.Length > 0);
            Assert.True(rows.All(row => row.TryGetProperty("sourceIndex", out _) && row.TryGetProperty("weight", out _)
                && row.TryGetProperty("inlier", out _) && row.TryGetProperty("distance", out _)));
        }

        var mad = await Run(inputs,
            """{"fitMode":"rigid","alignmentMode":"contourICP","outlierMethod":"mad","outlierMadScale":3,"autoInitialRotation":false,"maxIterations":80}""");
        Assert.True(mad.Outputs["found"].Require<bool>("found"));
        Assert.True(mad.Outputs["outlierCount"].Require<long>("outlierCount") >= 1);
        Assert.Equal(outlierIndex, mad.Outputs["maxDeviationSourceIndex"].Require<long>("maxDeviationSourceIndex"));
        Assert.True(mad.Outputs["outlierThresholdPx"].Require<double>("outlierThresholdPx") <
            mad.Outputs["maxDeviationDistance"].Require<double>("maxDeviationDistance"));

        var none = await Run(inputs,
            """{"fitMode":"rigid","alignmentMode":"contourICP","outlierMethod":"none","autoInitialRotation":false,"maxIterations":80}""");
        Assert.Equal(0, none.Outputs["outlierCount"].Require<long>("outlierCount"));
        Assert.Equal(measured.Length, none.Outputs["inlierCount"].Require<long>("inlierCount"));
    }

    [Fact]
    public async Task DatumPointConstraints_AreProtectedAndReported()
    {
        var reference = SamplePolygon(Rectangle(100, 100, 100, 60), 10);
        var clean = Transform(reference, 15, 1.0, 20, -10);
        var measured = clean.Select(point => new VisionPoint2D(point.X, point.Y)).ToArray();
        // 扰动大量非基准点，使无约束拟合偏离真实刚体变换。
        for (var index = 0; index < measured.Length; index++)
            if (index % 5 != 0) measured[index] = new VisionPoint2D(measured[index].X + 2.5, measured[index].Y - 1.8);
        var datumSource = new[] { measured[0], measured[10] };
        var datumTarget = new[] { reference[0], reference[10] };
        var inputs = Inputs(measured, reference);

        var withoutDatum = await Run(inputs,
            """{"fitMode":"rigid","alignmentMode":"procrustes","outlierMethod":"none"}""");
        Assert.False(withoutDatum.Outputs["datumApplied"].Require<bool>("datumApplied"));

        inputs["datumMeasured"] = VisionValue.PointList(datumSource);
        inputs["datumReference"] = VisionValue.PointList(datumTarget);
        var withDatum = await Run(inputs,
            """{"fitMode":"rigid","alignmentMode":"procrustes","outlierMethod":"none","datumWeight":5000}""");
        Assert.True(withDatum.Outputs["found"].Require<bool>("found"));
        Assert.True(withDatum.Outputs["datumApplied"].Require<bool>("datumApplied"));
        Assert.Equal(2, withDatum.Outputs["datumCount"].Require<long>("datumCount"));
        Assert.Equal(5000, withDatum.Outputs["datumWeight"].Require<double>("datumWeight"), 6);
        Assert.InRange(withDatum.Outputs["datumRmsError"].Require<double>("datumRmsError"), 0, 0.05);
        Assert.InRange(withDatum.Outputs["datumMaxError"].Require<double>("datumMaxError"), 0, 0.08);
        Assert.InRange(withDatum.Outputs["rotationDeg"].Require<double>("rotationDeg"), -15.2, -14.8);

        // ICP 迭代路径同样携带基准点约束并保持受保护。
        var icpInputs = new Dictionary<string, VisionValue>(inputs);
        var icp = await Run(icpInputs,
            """{"fitMode":"rigid","alignmentMode":"contourICP","datumWeight":100,"autoInitialRotation":false,"maxIterations":80}""");
        Assert.True(icp.Outputs["found"].Require<bool>("found"));
        Assert.True(icp.Outputs["datumApplied"].Require<bool>("datumApplied"));
        Assert.InRange(icp.Outputs["datumMaxError"].Require<double>("datumMaxError"), 0, 0.5);

        var mismatch = new Dictionary<string, VisionValue>(inputs)
        {
            ["datumReference"] = VisionValue.PointList([reference[0]])
        };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(mismatch));
        var onlyOne = Inputs(measured, reference);
        onlyOne["datumMeasured"] = VisionValue.PointList(datumSource);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(onlyOne));
        var zeroWeight = new Dictionary<string, VisionValue>(inputs);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(zeroWeight,
            """{"fitMode":"rigid","alignmentMode":"procrustes","datumWeight":0}"""));
    }

    [Fact]
    public async Task PointSetIcpAndProcrustes_AlignOrderedAndUnorderedInputs()
    {
        var basePoints = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(20, 0), new VisionPoint2D(90, 10),
            new VisionPoint2D(110, 50), new VisionPoint2D(70, 90), new VisionPoint2D(25, 70),
            new VisionPoint2D(10, 35), new VisionPoint2D(55, 30), new VisionPoint2D(45, 55)
        };
        var reference = basePoints;
        var measured = Transform(reference, 25, 1, 15, -8);

        var ordered = await Run(Inputs(measured, reference),
            """{"fitMode":"similarity","alignmentMode":"procrustes","autoInitialRotation":false}""");
        Assert.True(ordered.Outputs["found"].Require<bool>("found"));
        Assert.Equal("procrustes", ordered.Outputs["alignmentMode"].Require<string>("alignmentMode"));
        Assert.Equal(1, ordered.Outputs["iterations"].Require<long>("iterations"));
        Assert.True(ordered.Outputs["converged"].Require<bool>("converged"));
        Assert.InRange(ordered.Outputs["rmsError"].Require<double>("rmsError"), 0, 1e-6);
        Assert.InRange(ordered.Outputs["rotationDeg"].Require<double>("rotationDeg"), -25.2, -24.8);
        Assert.InRange(ordered.Outputs["scale"].Require<double>("scale"), 0.999, 1.001);
        Assert.InRange(ordered.Outputs["deltaX"].Require<double>("deltaX"), -10.4, -10.0);
        Assert.InRange(ordered.Outputs["deltaY"].Require<double>("deltaY"), 13.3, 13.9);

        // 打乱顺序后按无序点集 ICP 对齐。
        var shuffled = measured.OrderBy(point => (point.X * 37 + point.Y * 91) % 101).ToArray();
        var pointSet = await Run(Inputs(shuffled, reference),
            """{"fitMode":"similarity","alignmentMode":"pointSetICP","autoInitialRotation":true,"maxIterations":80}""");
        Assert.True(pointSet.Outputs["found"].Require<bool>("found"), pointSet.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal("pointSetICP", pointSet.Outputs["alignmentMode"].Require<string>("alignmentMode"));
        Assert.Equal("index", pointSet.Outputs["thinningMethod"].Require<string>("thinningMethod"));
        Assert.InRange(pointSet.Outputs["rmsError"].Require<double>("rmsError"), 0, 0.05);
        Assert.InRange(pointSet.Outputs["rotationDeg"].Require<double>("rotationDeg"), -25.3, -24.7);

        var unequal = Inputs(measured.Take(5).ToArray(), reference);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(unequal,
            """{"fitMode":"rigid","alignmentMode":"procrustes"}"""));
    }

    [Fact]
    public async Task MirrorIsExplicit_ReportedAndGatedForRigidSimilarityAndAffine()
    {
        var reference = SamplePolygon([(0, 0), (90, 0), (90, 30), (30, 30), (30, 80), (0, 80)], 8);
        // 以 y 轴镜像后再平移，得到手性相反的零件。
        var mirrored = reference.Select(point => new VisionPoint2D(-point.X + 140, point.Y + 20)).ToArray();

        var rejectedContour = await Run(Inputs(mirrored, reference),
            """{"fitMode":"rigid","alignmentMode":"contourICP","allowMirror":false,"autoInitialRotation":true,"maxIterations":60}""");
        Assert.False(rejectedContour.Outputs["mirrorApplied"].Require<bool>("mirrorApplied"));
        Assert.True(rejectedContour.Outputs["determinant"].Require<double>("determinant") > 0);
        Assert.True(rejectedContour.Outputs["rmsError"].Require<double>("rmsError") > 1);

        var allowedContour = await Run(Inputs(mirrored, reference),
            """{"fitMode":"rigid","alignmentMode":"contourICP","allowMirror":true,"autoInitialRotation":true,"maxIterations":80}""");
        Assert.True(allowedContour.Outputs["found"].Require<bool>("found"), allowedContour.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(allowedContour.Outputs["mirrorApplied"].Require<bool>("mirrorApplied"));
        Assert.True(allowedContour.Outputs["determinant"].Require<double>("determinant") < -0.99);
        Assert.InRange(allowedContour.Outputs["rmsError"].Require<double>("rmsError"), 0, 0.1);

        var affineRejected = await Run(Inputs(mirrored, reference),
            """{"fitMode":"affine","alignmentMode":"procrustes","allowMirror":false}""");
        Assert.False(affineRejected.Outputs["found"].Require<bool>("found"));
        Assert.True(affineRejected.Outputs["mirrorApplied"].Require<bool>("mirrorApplied"));
        Assert.Equal("mirror-not-allowed", affineRejected.Outputs["reason"].Require<string>("reason"));

        var affineAllowed = await Run(Inputs(mirrored, reference),
            """{"fitMode":"affine","alignmentMode":"procrustes","allowMirror":true}""");
        Assert.True(affineAllowed.Outputs["found"].Require<bool>("found"));
        Assert.True(affineAllowed.Outputs["mirrorApplied"].Require<bool>("mirrorApplied"));
        Assert.InRange(affineAllowed.Outputs["determinant"].Require<double>("determinant"), -1.01, -0.99);
        Assert.InRange(affineAllowed.Outputs["rmsError"].Require<double>("rmsError"), 0, 1e-6);
    }
}
