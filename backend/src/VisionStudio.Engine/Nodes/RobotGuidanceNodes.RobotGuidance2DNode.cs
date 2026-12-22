using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class RobotGuidance2DNode(RobotManager? robots = null) : IVisionNodeExecutor
{
    public string Type => "robot.guidance2d";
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

var pose=CoordinateValidation.RequireFinitePose(context.Require<VisionCoordinatePose2D>("pose"),"pose");
        var expectedFrame=CoordinateValidation.RequireFrame(node.GetString("expectedFrame","RobotBase"),"expectedFrame");
        var configuredFrame=node.GetString("frame","").Trim();
        var outputFrame=configuredFrame.Length==0 ? expectedFrame : CoordinateValidation.RequireFrame(configuredFrame,"frame");
        if (!pose.Frame.Equals(expectedFrame, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"Robot guidance expected pose in '{expectedFrame}', got '{pose.Frame}'. Resolve the frame transform first.");
        if (!outputFrame.Equals(expectedFrame, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"Robot guidance output frame '{outputFrame}' does not match expectedFrame '{expectedFrame}'.");
        var offsetX=CoordinateValidation.RequireFinite(node.GetDouble("offsetX",0),"offsetX"); var offsetY=CoordinateValidation.RequireFinite(node.GetDouble("offsetY",0),"offsetY"); var angleOffset=CoordinateValidation.RequireFinite(node.GetDouble("angleOffsetDeg",0),"angleOffsetDeg");
        var offsetUnit=node.GetString("offsetUnit","").Trim();
        if (offsetUnit.Length>0 && !offsetUnit.Equals(pose.Unit,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"robot.guidance2d offsetUnit '{offsetUnit}' does not match pose unit '{pose.Unit}'.");
        var effectiveOffsetUnit=offsetUnit.Length==0?pose.Unit:offsetUnit;
        var robotText=CoordinateValidation.RequireNonEmpty(node.GetString("robot","ABB"),"robot");
        var robotIdParam=node.GetString("robotId","").Trim();
        var robot=robotText;
        RobotDescriptor? robotSnapshot=null;
        if (robots is not null)
        {
            // Resolve against the same registry robot.executeTarget dispatches to; a free-text label
            // that names no robot must not silently produce an unroutable target.
            if (robotIdParam.Length>0)
            {
                if (!robots.TryGet(robotIdParam, out var registered))
                    throw new InvalidOperationException($"robot.guidance2d.robotUnknown: robotId '{robotIdParam}' is not registered.");
                robotSnapshot=registered;
            }
            else
            {
                robotSnapshot=robots.List().FirstOrDefault(candidate =>
                    new[]{candidate.Id,candidate.Name,candidate.Vendor,candidate.Model}
                        .Any(value=>string.Equals(value,robotText,StringComparison.OrdinalIgnoreCase)));
                if (robotSnapshot is null)
                    throw new InvalidOperationException($"robot.guidance2d.robotUnknown: robot '{robotText}' is not registered; set robotId or use a registered id/name/vendor/model.");
            }
            robot=robotSnapshot.Id;
        }
        var mode=CoordinateValidation.RequireNonEmpty(node.GetString("guidanceMode","EyeToHand"),"guidanceMode");
        if (mode is not ("EyeToHand" or "EyeInHand" or "Manual")) throw new InvalidOperationException($"robot.guidance2d guidanceMode '{mode}' is unsupported; use EyeToHand, EyeInHand or Manual.");
        var poseSource=node.GetString("poseSource","").Trim();
        // 不能再用 guidanceMode 自动生成来源证明：两者来自同一处手填参数时，等于自证。
        if (poseSource.Length==0)
            throw new InvalidOperationException("robot.guidance2d.poseSourceRequired: poseSource must explicitly state where the input pose came from (EyeToHand, EyeInHand, Manual or RobotFrame); guidanceMode cannot attest itself.");
        if (poseSource is not ("EyeToHand" or "EyeInHand" or "Manual" or "RobotFrame"))
            throw new InvalidOperationException($"robot.guidance2d poseSource '{poseSource}' is unsupported.");
        if (!string.Equals(poseSource,mode,StringComparison.OrdinalIgnoreCase)
            && !(poseSource.Equals("RobotFrame",StringComparison.OrdinalIgnoreCase) && mode.Equals("Manual",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"robot.guidance2d pose source '{poseSource}' does not match guidanceMode '{mode}'; refusing coordinate-system mixing.");
        // 标定/变换资产依据：相机来源的位姿进入 expectedFrame 依赖一次标定或帧变换，与
        // robot.j4TcpCompensation 同一口径——依据必须能追溯到资产，否则生成前拒绝。
        var calibrationAsset=node.GetString("calibrationAsset","").Trim();
        var calibrationVersion=node.GetString("calibrationVersion","").Trim();
        var transformAsset=node.GetString("transformAsset","").Trim();
        var calibrationValidUntilText=node.GetString("calibrationValidUntil","").Trim();
        var requiresEvidence=poseSource.Equals("EyeToHand",StringComparison.OrdinalIgnoreCase)||poseSource.Equals("EyeInHand",StringComparison.OrdinalIgnoreCase);
        var hasEvidence=transformAsset.Length>0||(calibrationAsset.Length>0&&calibrationVersion.Length>0);
        if (requiresEvidence&&!hasEvidence)
            throw new InvalidOperationException(
                $"robot.guidance2d.calibrationRequired: poseSource '{poseSource}' resolved the pose into '{expectedFrame}' through a calibration/transform; bind transformAsset or calibrationAsset+calibrationVersion so the guidance can be traced to it.");
        DateTimeOffset? calibrationValidUntil=null;
        if (calibrationValidUntilText.Length>0)
        {
            if (!DateTimeOffset.TryParse(calibrationValidUntilText,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var parsed))
                throw new InvalidOperationException("robot.guidance2d calibrationValidUntil must be an ISO-8601 timestamp.");
            if (parsed<=DateTimeOffset.UtcNow)
                throw new InvalidOperationException(
                    $"robot.guidance2d.calibrationExpired: calibration asset '{calibrationAsset}' version '{calibrationVersion}' expired at {parsed:O}.");
            calibrationValidUntil=parsed;
        }
        var calibrationStatus=!hasEvidence?"notRequired":calibrationValidUntil is null?"bound":"boundUntil";
        var rad=pose.ThetaDeg*Math.PI/180.0; var x=pose.X+Math.Cos(rad)*offsetX-Math.Sin(rad)*offsetY; var y=pose.Y+Math.Sin(rad)*offsetX+Math.Cos(rad)*offsetY;
        CoordinateValidation.RequireFinite(x,"guidance.x"); CoordinateValidation.RequireFinite(y,"guidance.y");
        var r=VisionTransform2D.NormalizeAngleDeg(pose.ThetaDeg+angleOffset); var offsetDistance=Math.Sqrt(offsetX*offsetX+offsetY*offsetY);
        var maxOffsetDistance=CoordinateValidation.RequireFinite(node.GetDouble("maxOffsetDistance",0),"maxOffsetDistance");
        if (maxOffsetDistance<0) throw new InvalidOperationException("robot.guidance2d maxOffsetDistance must be >= 0 (0 disables).");
        if (maxOffsetDistance>0 && offsetDistance>maxOffsetDistance)
            throw new InvalidOperationException($"robot.guidance2d.offsetOutOfRange: pick offset magnitude {offsetDistance:0.###} {effectiveOffsetUnit} exceeds maxOffsetDistance {maxOffsetDistance:0.###}.");
        var enforceWorkspace=node.GetBool("enforceWorkspace",false);
        var workspaceChecked=false;
        if (enforceWorkspace)
        {
            var minX=GuidanceBound(node,"workspaceMinX"); var maxX=GuidanceBound(node,"workspaceMaxX");
            var minY=GuidanceBound(node,"workspaceMinY"); var maxY=GuidanceBound(node,"workspaceMaxY");
            if (minX>=maxX || minY>=maxY)
                throw new InvalidOperationException(
                    $"robot.guidance2d.invalidWorkspace: workspaceMinX={minX}, workspaceMaxX={maxX}, workspaceMinY={minY}, workspaceMaxY={maxY}; each minimum must be strictly below its maximum.");
            if (robotSnapshot is not null)
            {
                if (robotSnapshot.BaseFrame.Length>0 && !outputFrame.Equals(robotSnapshot.BaseFrame,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"robot.guidance2d.workspaceFrameMismatch: guidance frame '{outputFrame}' does not match registered robot base frame '{robotSnapshot.BaseFrame}'.");
                if (robotSnapshot.Unit.Length>0 && !pose.Unit.Equals(robotSnapshot.Unit,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"robot.guidance2d.workspaceUnitMismatch: pose unit '{pose.Unit}' does not match registered robot unit '{robotSnapshot.Unit}'.");
            }
            if (x<minX || x>maxX || y<minY || y>maxY)
                throw new InvalidOperationException(
                    $"robot.guidance2d.workspaceOutOfBounds: final target ({x}, {y}) {pose.Unit} is outside X=[{minX},{maxX}], Y=[{minY},{maxY}].");
            workspaceChecked=true;
        }
        var target=new VisionRobotTarget2D(x,y,r,outputFrame,pose.Unit,robot,mode);
        var diag=CoordinateValidation.Diagnostics(Type,("inputX",pose.X),("inputY",pose.Y),("inputRDeg",pose.ThetaDeg),("x",x),("y",y),("rDeg",r),("offsetDistance",offsetDistance),("maxOffsetDistance",maxOffsetDistance),("offsetUnit",effectiveOffsetUnit),("rotationOrder","rotate-local-offset-by-input-angle-then-add; angleOffsetDeg-is-CCW-add"),("frame",outputFrame),("frameDefault",configuredFrame.Length==0?"expectedFrame":"configured"),("expectedFrame",expectedFrame),("poseSource",poseSource),("calibrationAsset",calibrationAsset),("calibrationVersion",calibrationVersion),("transformAsset",transformAsset),("calibrationValidUntil",calibrationValidUntil?.ToString("O")),("calibrationStatus",calibrationStatus),("unit",pose.Unit),("robot",robot),("requestedRobot",robotText),("robotId",robotSnapshot?.Id),("simulated",robotSnapshot?.Simulated),("driver",robotSnapshot?.Driver),("mode",mode),("enforceWorkspace",enforceWorkspace),("workspaceChecked",workspaceChecked),("maxOffsetDistance",maxOffsetDistance));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"target",VisionValue.RobotTarget(target)},{"inputPose",VisionValue.CoordinatePose(pose)},{"inputX",VisionValue.Double(pose.X)},{"inputY",VisionValue.Double(pose.Y)},{"inputR",VisionValue.Double(pose.ThetaDeg)},{"x",VisionValue.Double(x)},{"y",VisionValue.Double(y)},{"r",VisionValue.Double(r)},{"frame",VisionValue.String(outputFrame)},{"unit",VisionValue.String(pose.Unit)},{"offsetUnit",VisionValue.String(effectiveOffsetUnit)},{"calibrationAsset",VisionValue.String(calibrationAsset)},{"calibrationVersion",VisionValue.String(calibrationVersion)},{"transformAsset",VisionValue.String(transformAsset)},{"calibrationStatus",VisionValue.String(calibrationStatus)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"robot",robot},{"requestedRobot",robotText},{"robotId",robotSnapshot?.Id},{"mode",mode},{"poseSource",poseSource},{"calibrationAsset",calibrationAsset},{"calibrationVersion",calibrationVersion},{"transformAsset",transformAsset},{"calibrationStatus",calibrationStatus},{"inputPose",$"X={pose.X:0.###}, Y={pose.Y:0.###}, R={pose.ThetaDeg:0.###}"},{"target",$"X={x:0.###}, Y={y:0.###}, R={r:0.###}"},{"frame",outputFrame},{"unit",pose.Unit},{"offsetUnit",effectiveOffsetUnit},{"offsetDistance",offsetDistance},{"maxOffsetDistance",maxOffsetDistance},{"enforceWorkspace",enforceWorkspace},{"workspaceChecked",workspaceChecked},{"simulated",robotSnapshot?.Simulated},{"driver",robotSnapshot?.Driver},{"diagnostics",diag}}));
    }

    private static double GuidanceBound(NodeDefinition node, string name)
    {
        var value = node.GetDouble(name, 0);
        if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
            throw new InvalidOperationException($"robot.guidance2d {name} must be finite and within +/-1e9; got {value}.");
        return value;
    }
}
