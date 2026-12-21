using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class CoordinatePoseNodeTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static double[] ParseArray(VisionValue value) => JsonSerializer.Deserialize<double[]>(value.Require<string>("json"))!;

    private static void AssertClose(double expected, double actual, double tolerance = 1e-9)
        => Assert.InRange(Math.Abs(expected - actual), 0, tolerance);

    private static void AssertMatrixClose(double[] expected, double[] actual, double tolerance = 1e-8)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++) AssertClose(expected[i], actual[i], tolerance);
    }

    [Fact]
    public void Rotation3D_EulerOrderAndConventionAreExplicitAndConsistent()
    {
        // intrinsic ZYX: R = Rz(rz) * Ry(ry) * Rx(rx). With rz=90 deg, X maps to Y.
        var q = VisionRotation3D.EulerToQuaternion("ZYX", VisionRotation3D.Intrinsic, 0, 0, 90);
        AssertClose(Math.Sqrt(0.5), q.W);
        AssertClose(Math.Sqrt(0.5), q.Z);
        AssertMatrixClose([0, -1, 0, 1, 0, 0, 0, 0, 1], VisionRotation3D.QuaternionToRotationMatrix(q.W, q.X, q.Y, q.Z), 1e-12);

        // intrinsic ZYX and extrinsic XYZ describe the same matrix for the same axis-indexed angles.
        var intrinsicZyx = VisionRotation3D.EulerToQuaternion("ZYX", VisionRotation3D.Intrinsic, 25, -40, 110);
        var extrinsicXyz = VisionRotation3D.EulerToQuaternion("XYZ", VisionRotation3D.Extrinsic, 25, -40, 110);
        AssertClose(intrinsicZyx.W, extrinsicXyz.W, 1e-12);
        AssertClose(intrinsicZyx.X, extrinsicXyz.X, 1e-12);
        AssertClose(intrinsicZyx.Y, extrinsicXyz.Y, 1e-12);
        AssertClose(intrinsicZyx.Z, extrinsicXyz.Z, 1e-12);

        // extrinsic ZYX: R = Rx(rx) * Ry(ry) * Rz(rz). With rz=90 then rx=90 applied about fixed axes.
        var extrinsicZyx = VisionRotation3D.EulerToQuaternion("ZYX", VisionRotation3D.Extrinsic, 90, 0, 90);
        AssertMatrixClose([0, -1, 0, 0, 0, -1, 1, 0, 0], VisionRotation3D.QuaternionToRotationMatrix(extrinsicZyx.W, extrinsicZyx.X, extrinsicZyx.Y, extrinsicZyx.Z), 1e-12);
        Assert.Contains("R = Rx * Ry * Rz (extrinsic ZYX)", VisionRotation3D.Composition("ZYX", VisionRotation3D.Extrinsic));
        Assert.Contains("R = Rz * Ry * Rx (intrinsic ZYX)", VisionRotation3D.Composition("ZYX", VisionRotation3D.Intrinsic));

        var rejectOrder = Assert.Throws<InvalidOperationException>(() => VisionRotation3D.RequireEulerOrder("RPY"));
        Assert.Contains("eulerOrder", rejectOrder.Message);
        var rejectConvention = Assert.Throws<InvalidOperationException>(() => VisionRotation3D.RequireEulerConvention("yawPitchRoll"));
        Assert.Contains("eulerConvention", rejectConvention.Message);
    }

    [Fact]
    public void Rotation3D_AllOrdersAndConventionsRoundTripThroughQuaternionAndMatrix()
    {
        var samples = new[]
        {
            (X: 0d, Y: 0d, Z: 0d),
            (X: 10d, Y: 20d, Z: 30d),
            (X: -135d, Y: 47d, Z: 172d),
            (X: 80d, Y: -60d, Z: -179d)
        };
        foreach (var order in VisionRotation3D.EulerOrders)
        {
            foreach (var convention in new[] { VisionRotation3D.Intrinsic, VisionRotation3D.Extrinsic })
            {
                foreach (var sample in samples)
                {
                    var q = VisionRotation3D.EulerToQuaternion(order, convention, sample.X, sample.Y, sample.Z);
                    AssertClose(1, Math.Sqrt(q.W * q.W + q.X * q.X + q.Y * q.Y + q.Z * q.Z), 1e-12);
                    Assert.True(q.W >= 0);
                    var rotation = VisionRotation3D.QuaternionToRotationMatrix(q.W, q.X, q.Y, q.Z);
                    var fromMatrix = VisionRotation3D.RotationMatrixToQuaternion(rotation);
                    AssertClose(q.W, fromMatrix.W, 1e-9);
                    AssertClose(q.X, fromMatrix.X, 1e-9);
                    AssertClose(q.Y, fromMatrix.Y, 1e-9);
                    AssertClose(q.Z, fromMatrix.Z, 1e-9);

                    var (ex, ey, ez) = VisionRotation3D.QuaternionToEuler(q.W, q.X, q.Y, q.Z, order, convention);
                    foreach (var angle in new[] { ex, ey, ez })
                    {
                        Assert.InRange(angle, -180, 180);
                        Assert.True(angle > -180);
                    }
                    var rebuilt = VisionRotation3D.EulerToQuaternion(order, convention, ex, ey, ez);
                    AssertMatrixClose(rotation, VisionRotation3D.QuaternionToRotationMatrix(rebuilt.W, rebuilt.X, rebuilt.Y, rebuilt.Z), 1e-8);
                }
            }
        }
    }

    [Fact]
    public void Rotation3D_GimbalLockKeepsTheSameRotation()
    {
        foreach (var convention in new[] { VisionRotation3D.Intrinsic, VisionRotation3D.Extrinsic })
        {
            foreach (var middle in new[] { 90d, -90d })
            {
                // In order "XYZ" the Y axis is the middle axis for both conventions.
                const string order = "XYZ";
                var q = VisionRotation3D.EulerToQuaternion(order, convention, 35, middle, -20);
                var (ex, ey, ez) = VisionRotation3D.QuaternionToEuler(q.W, q.X, q.Y, q.Z, order, convention);
                AssertClose(middle, ey, 1e-8);
                var rebuilt = VisionRotation3D.EulerToQuaternion(order, convention, ex, ey, ez);
                AssertMatrixClose(
                    VisionRotation3D.QuaternionToRotationMatrix(q.W, q.X, q.Y, q.Z),
                    VisionRotation3D.QuaternionToRotationMatrix(rebuilt.W, rebuilt.X, rebuilt.Y, rebuilt.Z), 1e-8);
            }
        }
    }

    [Fact]
    public void Rotation3D_QuaternionCanonicalizesSignAndRejectsZero()
    {
        var canonical = VisionRotation3D.NormalizeQuaternion(-1, 0, 0, 0);
        Assert.Equal(1, canonical.W);
        Assert.Equal(0, canonical.X);
        var scaled = VisionRotation3D.NormalizeQuaternion(0, 0, 0, -5);
        Assert.Equal(1, scaled.Z);
        Assert.Equal(0, scaled.W);

        var error = Assert.Throws<InvalidOperationException>(() => VisionRotation3D.NormalizeQuaternion(0, 0, 0, 0));
        Assert.Contains("zero length", error.Message);
        var nonFinite = Assert.Throws<InvalidOperationException>(() => VisionRotation3D.NormalizeQuaternion(double.NaN, 0, 0, 1));
        Assert.Contains("finite", nonFinite.Message);

        AssertClose(90, VisionRotation3D.RotationErrorDeg(1, 0, 0, 0, Math.Sqrt(0.5), Math.Sqrt(0.5), 0, 0), 1e-8);
        AssertClose(0, VisionRotation3D.RotationErrorDeg(1, 0, 0, 0, -1, 0, 0, 0), 1e-12);
    }

    [Fact]
    public async Task CoordinatePose2D_EmitsMatricesAngleUnitAndProvenance()
    {
        var result = await new CoordinatePoseNode().ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose", """{"x":1,"y":2,"thetaDeg":90,"frame":"RobotBase","unit":"mm","poseSource":"match.feature:n7","timestamp":"2026-12-18T10:00:00Z"}"""),
            CancellationToken.None);

        Assert.Equal("deg", result.Outputs["angleUnit"].Require<string>("angleUnit"));
        AssertMatrixClose([0, -1, 1, 0], ParseArray(result.Outputs["rotationMatrixJson"]), 1e-12);
        AssertMatrixClose([0, -1, 1, 1, 0, 2, 0, 0, 1], ParseArray(result.Outputs["homogeneousMatrixJson"]), 1e-12);
        Assert.Equal("match.feature:n7", result.Outputs["poseSource"].Require<string>("poseSource"));

        var provenance = result.Outputs["provenanceJson"].Require<string>("provenanceJson");
        using var document = JsonDocument.Parse(provenance);
        Assert.Equal("Pose2D", document.RootElement.GetProperty("poseType").GetString());
        Assert.Equal("match.feature:n7", document.RootElement.GetProperty("poseSource").GetString());
        Assert.Equal("deg", document.RootElement.GetProperty("angleUnit").GetString());
        Assert.Equal("(-180,180]", document.RootElement.GetProperty("angleRange").GetString());
        Assert.Equal("test", document.RootElement.GetProperty("nodeId").GetString());

        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"angleUnit\":\"deg\"", diagnostics);
        Assert.Contains("\"angleInterval\":\"(-180,180]\"", diagnostics);
        Assert.Contains("\"poseSource\":\"match.feature:n7\"", diagnostics);
        Assert.Contains("\"poseType\":\"Pose2D\"", diagnostics);
        Assert.False(result.Outputs.ContainsKey("positionError"));
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["valid"].Require<bool>("valid"));
    }

    [Fact]
    public async Task CoordinatePose2D_ComputesErrorsAgainstReferenceAndRejectsMismatch()
    {
        var node = new CoordinatePoseNode();
        var inputs = new Dictionary<string, VisionValue>
        {
            ["referencePose"] = VisionValue.CoordinatePose(new VisionCoordinatePose2D(7, 16, -170, "RobotBase", "mm")),
            ["poseSource"] = VisionValue.String("calibration:asset-42")
        };
        var result = await node.ExecuteAsync(
            Ctx(inputs),
            Def("coordinate.pose", """{"x":10,"y":20,"thetaDeg":170,"frame":"RobotBase","unit":"mm"}"""),
            CancellationToken.None);

        AssertClose(3, result.Outputs["positionErrorX"].Require<double>("positionErrorX"));
        AssertClose(4, result.Outputs["positionErrorY"].Require<double>("positionErrorY"));
        AssertClose(5, result.Outputs["positionError"].Require<double>("positionError"));
        AssertClose(-20, result.Outputs["signedAngleErrorDeg"].Require<double>("signedAngleErrorDeg"));
        AssertClose(20, result.Outputs["angleErrorDeg"].Require<double>("angleErrorDeg"));
        Assert.Equal("calibration:asset-42", result.Outputs["poseSource"].Require<string>("poseSource"));

        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new()
            {
                ["referencePose"] = VisionValue.CoordinatePose(new VisionCoordinatePose2D(0, 0, 0, "Workpiece", "mm"))
            }),
            Def("coordinate.pose", """{"x":1,"y":1,"thetaDeg":0,"frame":"RobotBase","unit":"mm"}"""),
            CancellationToken.None));
        Assert.Contains("mismatch (frame)", mismatch.Message);

        var unitMismatch = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new()
            {
                ["referencePose"] = VisionValue.CoordinatePose(new VisionCoordinatePose2D(0, 0, 0, "RobotBase", "cm"))
            }),
            Def("coordinate.pose", """{"x":1,"y":1,"thetaDeg":0,"frame":"RobotBase","unit":"mm"}"""),
            CancellationToken.None));
        Assert.Contains("mismatch (unit)", unitMismatch.Message);

        var emptySource = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new() { ["poseSource"] = VisionValue.String("   ") }),
            Def("coordinate.pose", """{"x":1,"y":1,"thetaDeg":0,"frame":"RobotBase","unit":"mm"}"""),
            CancellationToken.None));
        Assert.Contains("poseSource", emptySource.Message);
    }

    [Fact]
    public async Task CoordinatePose3D_ExplicitEulerOrderProducesMatricesQuaternionAndProvenance()
    {
        var result = await new CoordinatePose3DNode().ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"x":1,"y":2,"z":3,"eulerOrder":"ZYX","eulerConvention":"intrinsic","eulerZDeg":90,"frame":"Camera","unit":"mm","poseSource":"match.pose3d:solve"}"""),
            CancellationToken.None);

        Assert.Equal("euler", result.Outputs["rotationMode"].Require<string>("rotationMode"));
        Assert.Equal("ZYX", result.Outputs["eulerOrder"].Require<string>("eulerOrder"));
        Assert.Equal("intrinsic", result.Outputs["eulerConvention"].Require<string>("eulerConvention"));
        Assert.Equal("R = Rz * Ry * Rx (intrinsic ZYX)", result.Outputs["eulerComposition"].Require<string>("eulerComposition"));
        Assert.Equal("deg", result.Outputs["angleUnit"].Require<string>("angleUnit"));
        AssertClose(Math.Sqrt(0.5), result.Outputs["qw"].Require<double>("qw"));
        AssertClose(Math.Sqrt(0.5), result.Outputs["qz"].Require<double>("qz"));
        AssertClose(0, result.Outputs["eulerXDeg"].Require<double>("eulerXDeg"));
        AssertClose(0, result.Outputs["eulerYDeg"].Require<double>("eulerYDeg"));
        AssertClose(90, result.Outputs["eulerZDeg"].Require<double>("eulerZDeg"));
        AssertMatrixClose([0, -1, 0, 1, 0, 0, 0, 0, 1], ParseArray(result.Outputs["rotationMatrixJson"]), 1e-12);
        AssertMatrixClose(
            [0, -1, 0, 1, 1, 0, 0, 2, 0, 0, 1, 3, 0, 0, 0, 1],
            ParseArray(result.Outputs["homogeneousMatrixJson"]), 1e-12);

        var quaternionJson = result.Outputs["quaternionJson"].Require<string>("quaternionJson");
        using var qDoc = JsonDocument.Parse(quaternionJson);
        Assert.Equal("wxyz", qDoc.RootElement.GetProperty("order").GetString());

        var provenance = result.Outputs["provenanceJson"].Require<string>("provenanceJson");
        using var pDoc = JsonDocument.Parse(provenance);
        Assert.Equal("Pose3D", pDoc.RootElement.GetProperty("poseType").GetString());
        Assert.Equal("match.pose3d:solve", pDoc.RootElement.GetProperty("poseSource").GetString());
        Assert.Equal("ZYX", pDoc.RootElement.GetProperty("eulerOrder").GetString());
        Assert.Equal("intrinsic", pDoc.RootElement.GetProperty("eulerConvention").GetString());
        Assert.Equal("Camera", pDoc.RootElement.GetProperty("frame").GetString());

        // Defaults: rotationMode defaults to euler, ZYX intrinsic, identity rotation.
        var defaults = await new CoordinatePose3DNode().ExecuteAsync(Ctx(new()), Def("coordinate.pose3D"), CancellationToken.None);
        Assert.Equal(1d, defaults.Outputs["qw"].Require<double>("qw"));
        Assert.Equal(0d, defaults.Outputs["qx"].Require<double>("qx"));
        Assert.Equal("Workpiece", defaults.Outputs["frame"].Require<string>("frame"));
        Assert.Equal("ZYX", defaults.Outputs["eulerOrder"].Require<string>("eulerOrder"));
        Assert.Equal("intrinsic", defaults.Outputs["eulerConvention"].Require<string>("eulerConvention"));
        AssertMatrixClose([1, 0, 0, 0, 1, 0, 0, 0, 1], ParseArray(defaults.Outputs["rotationMatrixJson"]));
        Assert.True(defaults.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task CoordinatePose3D_ExtrinsicOrderAndQuaternionInputAreExplicit()
    {
        var node = new CoordinatePose3DNode();
        var extrinsic = await node.ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"eulerOrder":"ZYX","eulerConvention":"extrinsic","eulerXDeg":90,"eulerZDeg":90,"frame":"Camera","unit":"mm"}"""),
            CancellationToken.None);
        Assert.Equal("R = Rx * Ry * Rz (extrinsic ZYX)", extrinsic.Outputs["eulerComposition"].Require<string>("eulerComposition"));
        AssertMatrixClose([0, -1, 0, 0, 0, -1, 1, 0, 0], ParseArray(extrinsic.Outputs["rotationMatrixJson"]), 1e-12);
        Assert.Equal("extrinsic", extrinsic.Outputs["eulerConvention"].Require<string>("eulerConvention"));

        // rotationMode=quaternion: unnormalized quaternion is normalized, canonicalized, and decomposed to Euler.
        var quaternion = await node.ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"rotationMode":"quaternion","qw":-1,"qx":0,"qy":0,"qz":-1,"eulerOrder":"ZYX","eulerConvention":"intrinsic","eulerZDeg":123,"eulerXDeg":45,"frame":"Camera","unit":"mm"}"""),
            CancellationToken.None);
        Assert.Equal("quaternion", quaternion.Outputs["rotationMode"].Require<string>("rotationMode"));
        AssertClose(Math.Sqrt(0.5), quaternion.Outputs["qw"].Require<double>("qw"), 1e-12);
        AssertClose(Math.Sqrt(0.5), quaternion.Outputs["qz"].Require<double>("qz"), 1e-12);
        AssertClose(90, quaternion.Outputs["eulerZDeg"].Require<double>("eulerZDeg"), 1e-8);
        AssertClose(0, quaternion.Outputs["eulerXDeg"].Require<double>("eulerXDeg"), 1e-8);
        AssertClose(0, quaternion.Outputs["eulerYDeg"].Require<double>("eulerYDeg"), 1e-8);
        AssertMatrixClose([0, -1, 0, 1, 0, 0, 0, 0, 1], ParseArray(quaternion.Outputs["rotationMatrixJson"]), 1e-12);

        // qw=-1 normalizes to canonical (1,0,0,0): identity rotation, not a 360-degree sign artifact.
        var canonical = await node.ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"rotationMode":"quaternion","qw":-1,"qx":0,"qy":0,"qz":0}"""),
            CancellationToken.None);
        AssertClose(1, canonical.Outputs["qw"].Require<double>("qw"));
        Assert.False(canonical.Outputs.ContainsKey("positionError"));
        AssertMatrixClose([1, 0, 0, 0, 1, 0, 0, 0, 1], ParseArray(canonical.Outputs["rotationMatrixJson"]));

        var zero = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"rotationMode":"quaternion","qw":0,"qx":0,"qy":0,"qz":0}"""),
            CancellationToken.None));
        Assert.Contains("zero length", zero.Message);

        var badOrder = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"eulerOrder":"RPY"}"""),
            CancellationToken.None));
        Assert.Contains("eulerOrder", badOrder.Message);

        var badMode = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"rotationMode":"matrix"}"""),
            CancellationToken.None));
        Assert.Contains("rotationMode", badMode.Message);
    }

    [Fact]
    public async Task CoordinatePose3D_ComputesPositionAndGeodesicAngleErrors()
    {
        var node = new CoordinatePose3DNode();
        var reference = await node.ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"x":1,"y":0,"z":0,"eulerXDeg":90,"frame":"Camera","unit":"mm"}"""),
            CancellationToken.None);
        var referencePose = reference.Outputs["pose"].Require<VisionCoordinatePose3D>("pose");

        var result = await node.ExecuteAsync(
            Ctx(new() { ["referencePose"] = VisionValue.CoordinatePose3D(referencePose) }),
            Def("coordinate.pose3D", """{"x":1,"y":2,"z":2,"frame":"Camera","unit":"mm"}"""),
            CancellationToken.None);

        AssertClose(0, result.Outputs["positionErrorX"].Require<double>("positionErrorX"));
        AssertClose(2, result.Outputs["positionErrorY"].Require<double>("positionErrorY"));
        AssertClose(2, result.Outputs["positionErrorZ"].Require<double>("positionErrorZ"));
        AssertClose(Math.Sqrt(8), result.Outputs["positionError"].Require<double>("positionError"));
        AssertClose(90, result.Outputs["angleErrorDeg"].Require<double>("angleErrorDeg"), 1e-8);

        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new() { ["referencePose"] = VisionValue.CoordinatePose3D(referencePose with { Unit = "cm" }) }),
            Def("coordinate.pose3D", """{"frame":"Camera","unit":"mm"}"""),
            CancellationToken.None));
        Assert.Contains("mismatch (unit)", mismatch.Message);

        var wrongFrame = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new() { ["referencePose"] = VisionValue.CoordinatePose3D(referencePose with { Frame = "RobotBase" }) }),
            Def("coordinate.pose3D", """{"frame":"Camera","unit":"mm"}"""),
            CancellationToken.None));
        Assert.Contains("mismatch (frame)", wrongFrame.Message);
    }

    [Fact]
    public async Task CoordinatePose3D_PortsOverrideParametersAndFrameMetadataIsValidated()
    {
        var node = new CoordinatePose3DNode();
        var result = await node.ExecuteAsync(
            Ctx(new()
            {
                ["x"] = VisionValue.Double(9),
                ["eulerZDeg"] = VisionValue.Double(450),
                ["poseSource"] = VisionValue.String("port:pose")
            }),
            Def("coordinate.pose3D", """{"x":1,"y":8,"z":0,"eulerZDeg":10,"frame":"Workpiece","unit":"mm","poseSource":"parameter:pose","timestamp":"2026-12-18T10:00:00Z","valid":false,"sigmaX":0.5}"""),
            CancellationToken.None);

        AssertClose(9, result.Outputs["x"].Require<double>("x"));
        AssertClose(8, result.Outputs["y"].Require<double>("y"));
        AssertClose(90, result.Outputs["eulerZDeg"].Require<double>("eulerZDeg"));
        Assert.Equal("port:pose", result.Outputs["poseSource"].Require<string>("poseSource"));
        var pose = result.Outputs["pose"].Require<VisionCoordinatePose3D>("pose");
        Assert.Equal(9, pose.X);
        Assert.False(pose.Valid);
        AssertClose(0.5, pose.Uncertainty!.Value.SigmaX);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero), pose.Timestamp);
        Assert.False(result.Outputs["valid"].Require<bool>("valid"));
        Assert.Contains("invalid-coordinate", result.Outputs["diagnostics"].Require<string>("diagnostics"));

        var tree = new VisionFrameTree2D([VisionTransform2DMath.Rigid("Workpiece", "RobotBase", "mm", 0, 0, 0)]);
        var verified = await node.ExecuteAsync(
            Ctx(new() { ["tree"] = VisionValue.FrameTree(tree) }),
            Def("coordinate.pose3D", """{"frame":"RobotBase"}"""),
            CancellationToken.None);
        Assert.Equal("verified", verified.Outputs["frameValidation"].Require<string>("frameValidation"));

        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new() { ["tree"] = VisionValue.FrameTree(tree) }),
            Def("coordinate.pose3D", """{"frame":"Nowhere"}"""),
            CancellationToken.None));
        Assert.Contains("not in the connected frame tree", unknown.Message);

        var unverified = await Assert.ThrowsAsync<InvalidOperationException>(async () => await node.ExecuteAsync(
            Ctx(new()),
            Def("coordinate.pose3D", """{"frame":"Workpiece","requireVerifiedFrame":true}"""),
            CancellationToken.None));
        Assert.Contains("unverified", unverified.Message);
    }

    [Fact]
    public async Task CoordinatePoseNodes_ValidateThroughDispatcherAgainstCatalog()
    {
        var catalogItems = BuiltInNodeCatalog.Items.Where(item => item.Type is "coordinate.pose" or "coordinate.pose3D").ToArray();
        Assert.Equal(2, catalogItems.Length);
        using var registry = new VisionNodeRegistry();
        foreach (var item in catalogItems)
        {
            IVisionNodeExecutor executor = item.Type == "coordinate.pose" ? new CoordinatePoseNode() : new CoordinatePose3DNode();
            registry.Register(item, executor, "test");
        }
        var dispatcher = new VisionNodeDispatcher(registry);

        var pose2d = await dispatcher.ExecuteAsync(
            Def("coordinate.pose", """{"x":3,"y":4,"thetaDeg":30,"frame":"RobotBase","unit":"mm"}"""),
            new Dictionary<string, VisionValue>(),
            null, CancellationToken.None);
        Assert.Equal(VisionDataType.CoordinatePose2D, pose2d.Outputs["pose"].Type);
        Assert.True(pose2d.Outputs.ContainsKey("rotationMatrixJson"));
        Assert.True(pose2d.Outputs.ContainsKey("errorCode"));

        var pose3d = await dispatcher.ExecuteAsync(
            Def("coordinate.pose3D", """{"x":3,"y":4,"z":5,"rotationMode":"quaternion","qw":1,"qx":0,"qy":0,"qz":0,"frame":"Workpiece","unit":"mm"}"""),
            new Dictionary<string, VisionValue>(),
            null, CancellationToken.None);
        Assert.Equal(VisionDataType.CoordinatePose3D, pose3d.Outputs["pose"].Type);
        Assert.Equal(3d, pose3d.Outputs["x"].Require<double>("x"));
        Assert.Equal(1d, pose3d.Outputs["qw"].Require<double>("qw"));
        Assert.True(pose3d.Outputs.ContainsKey("provenanceJson"));
    }
}
