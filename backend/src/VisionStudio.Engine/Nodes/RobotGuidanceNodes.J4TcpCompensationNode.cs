using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class J4TcpCompensationNode : IVisionNodeExecutor
{
    public string Type => "robot.j4TcpCompensation";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        cancellationToken.ThrowIfCancellationRequested();
        var target=context.Require<VisionRobotTarget2D>("target");
        CoordinateValidation.RequireFinite(target.X,"target.x"); CoordinateValidation.RequireFinite(target.Y,"target.y"); CoordinateValidation.RequireFinite(target.RDeg,"target.rDeg");
        CoordinateValidation.RequireFrame(target.Frame,"target.frame"); CoordinateValidation.RequireUnit(target.Unit,"target.unit");
        var offsetFrame=node.GetString("offsetFrame","").Trim();
        var offsetUnit=node.GetString("offsetUnit","").Trim();
        if (offsetFrame.Length>0 && !offsetFrame.Equals(target.Frame,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"robot.j4TcpCompensation offsetFrame '{offsetFrame}' does not match target frame '{target.Frame}'.");
        if (offsetUnit.Length>0 && !offsetUnit.Equals(target.Unit,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"robot.j4TcpCompensation offsetUnit '{offsetUnit}' does not match target unit '{target.Unit}'.");
        var tcpX=CoordinateValidation.RequireFinite(node.GetDouble("tcpOffsetX",0),"tcpOffsetX"); var tcpY=CoordinateValidation.RequireFinite(node.GetDouble("tcpOffsetY",0),"tcpOffsetY");
        var pivotX=CoordinateValidation.RequireFinite(node.GetDouble("j4PivotOffsetX",0),"j4PivotOffsetX"); var pivotY=CoordinateValidation.RequireFinite(node.GetDouble("j4PivotOffsetY",0),"j4PivotOffsetY");
        var zero=CoordinateValidation.RequireFinite(node.GetDouble("angleZeroOffsetDeg",0),"angleZeroOffsetDeg");
        var angleUnit = node.GetString("angleUnit", "deg").Trim().ToLowerInvariant();
        if (angleUnit != "deg")
            throw new InvalidOperationException(
                "robot.j4TcpCompensation.unifiedAngleUnit: angleUnit must be 'deg'. VisionRobotTarget2D.RDeg and angleZeroOffsetDeg always use degrees; convert radians upstream before constructing poses/targets.");
        var maxEccentricity=CoordinateValidation.RequireFinite(node.GetDouble("maxEccentricity",0),"maxEccentricity");
        if (maxEccentricity < 0) throw new InvalidOperationException("robot.j4TcpCompensation maxEccentricity must be >= 0 (0 disables).");
        var maxTranslation=CoordinateValidation.RequireFinite(node.GetDouble("maxTranslation",0),"maxTranslation");
        if (maxTranslation < 0) throw new InvalidOperationException("robot.j4TcpCompensation maxTranslation must be >= 0 (0 disables).");
        var mode = node.GetString("compensationMode", "tcpToPivot").Trim().ToLowerInvariant();
        if (mode is not ("tcptopivot" or "pivottotcp"))
            throw new InvalidOperationException("robot.j4TcpCompensation compensationMode must be tcpToPivot or pivotToTcp.");
        // Traceability: any non-zero offset must reference a calibration asset/version, optionally with an expiry.
        var calibrationAsset = node.GetString("calibrationAsset", "").Trim();
        var calibrationVersion = node.GetString("calibrationVersion", "").Trim();
        var calibrationValidUntilText = node.GetString("calibrationValidUntil", "").Trim();
        var hasOffset = tcpX != 0 || tcpY != 0 || pivotX != 0 || pivotY != 0 || zero != 0;
        if (hasOffset && (calibrationAsset.Length == 0 || calibrationVersion.Length == 0))
            throw new InvalidOperationException(
                "robot.j4TcpCompensation.calibrationRequired: non-zero TCP/J4 offsets or angle zero must reference calibrationAsset and calibrationVersion so the compensation can be traced to a calibration.");
        DateTimeOffset? calibrationValidUntil = null;
        if (calibrationValidUntilText.Length > 0)
        {
            if (!DateTimeOffset.TryParse(calibrationValidUntilText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                throw new InvalidOperationException("robot.j4TcpCompensation calibrationValidUntil must be an ISO-8601 timestamp.");
            if (parsed <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException(
                    $"robot.j4TcpCompensation.calibrationExpired: calibration asset '{calibrationAsset}' version '{calibrationVersion}' expired at {parsed:O}.");
            calibrationValidUntil = parsed;
        }
        var calibrationFingerprint = J4CalibrationFingerprint(tcpX, tcpY, pivotX, pivotY, zero);
        var calibrationStatus = !hasOffset ? "notRequired" : calibrationValidUntil is null ? "bound" : "boundUntil";
        var maxAngleDeg=CoordinateValidation.RequireFinite(node.GetDouble("maxAngleDeg",0),"maxAngleDeg");
        if (maxAngleDeg is < 0 or > 360) throw new InvalidOperationException("robot.j4TcpCompensation maxAngleDeg must be 0 (off) or 0..360.");
        // tcpToPivot: the input is the desired TCP pose, so the command angle is desiredR + zero.
        // pivotToTcp: the input is already the J4 command, so the zero offset is subtracted from the output.
        var rawCommandR=CoordinateValidation.RequireFinite(mode=="tcptopivot"?target.RDeg+zero:target.RDeg,"commandAngle");
        if (maxAngleDeg > 0 && Math.Abs(rawCommandR) > maxAngleDeg)
            throw new InvalidOperationException($"robot.j4TcpCompensation command angle {rawCommandR:0.###} deg exceeds maxAngleDeg {maxAngleDeg:0.###}.");
        var commandR=VisionTransform2D.NormalizeAngleDeg(rawCommandR);
        var tcpR=mode=="pivottotcp"?VisionTransform2D.NormalizeAngleDeg(commandR-zero):target.RDeg;
        var ex=tcpX-pivotX; var ey=tcpY-pivotY; var ecc=Math.Sqrt(ex*ex+ey*ey);
        if (!double.IsFinite(ecc)) throw new InvalidOperationException("robot.j4TcpCompensation eccentricity must be finite.");
        if (maxEccentricity > 0 && ecc > maxEccentricity)
            throw new InvalidOperationException($"robot.j4TcpCompensation eccentricity {ecc:0.###} exceeds maxEccentricity {maxEccentricity:0.###}.");
        if (maxTranslation > 0 && ecc > maxTranslation)
            throw new InvalidOperationException($"robot.j4TcpCompensation translation {ecc:0.###} exceeds maxTranslation {maxTranslation:0.###}.");
        var rad=commandR*Math.PI/180.0; var rotatedX=Math.Cos(rad)*ex-Math.Sin(rad)*ey; var rotatedY=Math.Sin(rad)*ex+Math.Cos(rad)*ey;
        double commandX, commandY, outputR;
        if (mode == "tcptopivot")
        {
            commandX = CoordinateValidation.RequireFinite(target.X - rotatedX, "command.x");
            commandY = CoordinateValidation.RequireFinite(target.Y - rotatedY, "command.y");
            outputR = commandR;
        }
        else
        {
            commandX = CoordinateValidation.RequireFinite(target.X + rotatedX, "command.x");
            commandY = CoordinateValidation.RequireFinite(target.Y + rotatedY, "command.y");
            outputR = CoordinateValidation.RequireFinite(tcpR, "command.r");
        }
        var compensated=target with { X=commandX, Y=commandY, RDeg=outputR };
        var diag=CoordinateValidation.Diagnostics(Type,("desiredX",target.X),("desiredY",target.Y),("desiredRDeg",target.RDeg),("commandX",commandX),("commandY",commandY),("commandRDeg",commandR),("outputRDeg",outputR),("eccentricity",ecc),("eccentricityX",ex),("eccentricityY",ey),("rotatedEccentricityX",rotatedX),("rotatedEccentricityY",rotatedY),("rotationDirection","CCW-positive-degrees"),("angleZeroSign",mode=="tcptopivot"?"added-before-CCW-rotation":"subtracted-from-command-to-recover-tcp"),("inputRole",mode=="tcptopivot"?"desiredTcp":"pivotCommand"),("outputRole",mode=="tcptopivot"?"pivotCommand":"desiredTcp"),("formula",mode=="tcptopivot"?"command=desired-R(angle)*(tcp-pivot)":"tcp=command+R(angle)*(tcp-pivot)"),("maxEccentricity",maxEccentricity),("maxTranslation",maxTranslation),("translation",ecc),("maxAngleDeg",maxAngleDeg),("compensationMode",mode),("angleUnit",angleUnit),("calibrationAsset",calibrationAsset),("calibrationVersion",calibrationVersion),("calibrationValidUntil",calibrationValidUntil?.ToString("O")),("calibrationFingerprint",calibrationFingerprint),("calibrationStatus",calibrationStatus),("calibrationRequired",hasOffset),("offsetFrame",offsetFrame.Length==0?target.Frame:offsetFrame),("offsetUnit",offsetUnit.Length==0?target.Unit:offsetUnit),("frame",target.Frame),("unit",target.Unit));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"target",VisionValue.RobotTarget(compensated)},{"inputTarget",VisionValue.RobotTarget(target)},{"desiredX",VisionValue.Double(target.X)},{"desiredY",VisionValue.Double(target.Y)},{"desiredR",VisionValue.Double(target.RDeg)},{"x",VisionValue.Double(commandX)},{"y",VisionValue.Double(commandY)},{"r",VisionValue.Double(outputR)},{"eccentricity",VisionValue.Double(ecc)},{"eccentricityX",VisionValue.Double(ex)},{"eccentricityY",VisionValue.Double(ey)},{"rotationDirection",VisionValue.String("CCW-positive-degrees")},{"frame",VisionValue.String(target.Frame)},{"unit",VisionValue.String(target.Unit)},{"compensationMode",VisionValue.String(mode)},{"calibrationAsset",VisionValue.String(calibrationAsset)},{"calibrationVersion",VisionValue.String(calibrationVersion)},{"calibrationStatus",VisionValue.String(calibrationStatus)},{"calibrationFingerprint",VisionValue.String(calibrationFingerprint)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"desiredTcp",$"X={target.X:0.###}, Y={target.Y:0.###}, R={target.RDeg:0.###}"},{"commandPivot",$"X={commandX:0.###}, Y={commandY:0.###}, R={outputR:0.###}"},{"eccentricity",$"({ex:0.###},{ey:0.###}) {target.Unit}"},{"rotationDirection","CCW-positive-degrees"},{"calibrationAsset",calibrationAsset},{"calibrationVersion",calibrationVersion},{"calibrationStatus",calibrationStatus},{"calibrationFingerprint",calibrationFingerprint},{"diagnostics",diag}}));
    }

    private static string J4CalibrationFingerprint(double tcpX, double tcpY, double pivotX, double pivotY, double zeroDeg)
    {
        var key = string.Format(CultureInfo.InvariantCulture, "{0:R}:{1:R}:{2:R}:{3:R}:{4:R}", tcpX, tcpY, pivotX, pivotY, zeroDeg);
        var hash = 14695981039346656037UL;
        foreach (var ch in key)
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }
        return $"j4cal-{hash:x16}";
    }
}
