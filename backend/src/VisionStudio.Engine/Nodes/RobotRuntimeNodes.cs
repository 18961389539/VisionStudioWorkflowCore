using System.Collections.Concurrent;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Engine.Nodes;

public sealed class RobotCurrentPoseNode(RobotManager robots) : IVisionNodeExecutor
{
    public string Type => "robot.currentPose";

    /// <summary>
    /// Last handshake sequence observed per robot. A smaller command id or an older timestamp on a
    /// later read means the status stream went backwards, which a pose snapshot alone cannot show.
    /// Cleared while the robot is disconnected so an adapter restart starts a fresh sequence.
    /// </summary>
    private readonly ConcurrentDictionary<string, (long CommandId, DateTimeOffset UpdatedAt)> _lastHandshake =
        new(StringComparer.OrdinalIgnoreCase);

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");

        cancellationToken.ThrowIfCancellationRequested();

        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
if (context is null) throw new ArgumentNullException(nameof(context));

        var robotId = node.GetString("robotId", "virtual-abb-1").Trim();
        if (string.IsNullOrWhiteSpace(robotId)) throw new InvalidOperationException("robot.currentPose robotId must be non-empty.");
        if (robotId.Length > 128) throw new InvalidOperationException("robot.currentPose robotId must be at most 128 characters.");
        var autoConnect = node.GetBool("autoConnect", false);
        var requireInPosition = node.GetBool("requireInPosition", false);
        var requireNoError = node.GetBool("requireNoError", false);
        var maxDataAgeMs = node.GetDouble("maxDataAgeMs", 0);
        if (!double.IsFinite(maxDataAgeMs) || maxDataAgeMs < 0)
            throw new InvalidOperationException("robot.currentPose maxDataAgeMs must be finite and >= 0 (0 disables).");
        var maxPoseAgeMs = node.GetDouble("maxPoseAgeMs", 0);
        if (!double.IsFinite(maxPoseAgeMs) || maxPoseAgeMs < 0)
            throw new InvalidOperationException("robot.currentPose maxPoseAgeMs must be finite and >= 0 (0 inherits maxDataAgeMs).");
        var maxHandshakeAgeMs = node.GetDouble("maxHandshakeAgeMs", 0);
        if (!double.IsFinite(maxHandshakeAgeMs) || maxHandshakeAgeMs < 0)
            throw new InvalidOperationException("robot.currentPose maxHandshakeAgeMs must be finite and >= 0 (0 inherits maxDataAgeMs).");
        var expectedFrame = node.GetString("expectedFrame", "").Trim();
        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 5000), 50, 120_000, "robot.currentPose timeoutMs");
        var retryPolicy = NodeCompletionGuards.RetryPolicy(node);
        var maxAttempts = NodeCompletionGuards.RetryAttempts(retryPolicy);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        RobotDescriptor snapshot;
        var autoConnected = false;
        var readStage = "snapshot";
        var attempts = 0;
        for (var attempt = 1; ; attempt++)
        {
            attempts = attempt;
            timeoutCts.Token.ThrowIfCancellationRequested();
            try
            {
                snapshot = robots.Get(robotId);
                if (snapshot.ConnectionState != RobotConnectionState.Connected)
                {
                    if (!autoConnect)
                        throw new InvalidOperationException($"Robot '{robotId}' is disconnected and Auto Connect is disabled.");
                    readStage = "connect";
                    await robots.ConnectAsync(robotId, timeoutCts.Token).ConfigureAwait(false);
                    autoConnected = true;
                    readStage = "snapshot";
                    snapshot = robots.Get(robotId);
                }
                break;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new TimeoutException($"robot.currentPose timed out after {timeoutMs} ms for '{robotId}' (attempts={attempts}).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
            {
                if (attempt >= maxAttempts)
                    throw new InvalidOperationException($"robot.currentPose failed for '{robotId}' after {attempts} attempt(s): {ex.Message}", ex);
                try { await Task.Delay(100 * attempt, timeoutCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    throw new TimeoutException($"robot.currentPose timed out after {timeoutMs} ms for '{robotId}' (attempts={attempts}).");
                }
            }
        }

        var pose = snapshot.CurrentPose;
        if (!double.IsFinite(pose.X) || !double.IsFinite(pose.Y) || !double.IsFinite(pose.ThetaDeg))
            throw new InvalidOperationException($"robot.currentPose returned non-finite pose from '{robotId}'.");
        if (expectedFrame.Length > 0 && !string.Equals(pose.Frame, expectedFrame, StringComparison.Ordinal))
            throw new InvalidOperationException($"robot.currentPose expectedFrame '{expectedFrame}' does not match pose frame '{pose.Frame}'.");
        var errorText = snapshot.Error ?? snapshot.Handshake.ErrorCode ?? string.Empty;
        var now = DateTimeOffset.UtcNow;
        var poseAgeMs = snapshot.UpdatedAt == default ? -1d : Math.Max(0d, (now - snapshot.UpdatedAt).TotalMilliseconds);
        var handshakeUpdatedAt = snapshot.Handshake.UpdatedAt;
        var handshakeAgeMs = handshakeUpdatedAt == default ? -1d : Math.Max(0d, (now - handshakeUpdatedAt).TotalMilliseconds);
        var poseMaxAgeMs = maxPoseAgeMs > 0 ? maxPoseAgeMs : maxDataAgeMs;
        var handshakeMaxAgeMs = maxHandshakeAgeMs > 0 ? maxHandshakeAgeMs : maxDataAgeMs;
        // Pose and handshake signals can update independently; stale bits in either stream must fail.
        var poseFresh = snapshot.UpdatedAt != default && snapshot.UpdatedAt <= now.AddSeconds(1)
            && (poseMaxAgeMs <= 0 || poseAgeMs <= poseMaxAgeMs);
        var handshakeFresh = handshakeUpdatedAt != default && handshakeUpdatedAt <= now.AddSeconds(1)
            && (handshakeMaxAgeMs <= 0 || handshakeAgeMs <= handshakeMaxAgeMs);
        var dataFresh = poseFresh && handshakeFresh;
        if (!poseFresh)
            throw new InvalidOperationException($"robot.currentPose pose data is stale or has no valid update timestamp for '{robotId}' (poseAgeMs={poseAgeMs:0}, maxPoseAgeMs={poseMaxAgeMs:0}).");
        if (!handshakeFresh)
            throw new InvalidOperationException($"robot.currentPose handshake data is stale or has no valid update timestamp for '{robotId}' (handshakeAgeMs={handshakeAgeMs:0}, maxHandshakeAgeMs={handshakeMaxAgeMs:0}).");
        var handshakeCommandId = snapshot.Handshake.CommandId;
        if (snapshot.ConnectionState == RobotConnectionState.Connected && handshakeCommandId > 0)
        {
            if (_lastHandshake.TryGetValue(robotId, out var previous))
            {
                if (handshakeCommandId < previous.CommandId)
                    throw new InvalidOperationException(
                        $"robot.currentPose.sequenceRegressed: handshake command id {handshakeCommandId} is older than the last observed id {previous.CommandId} for '{robotId}'.");
                if (handshakeUpdatedAt < previous.UpdatedAt)
                    throw new InvalidOperationException(
                        $"robot.currentPose.timestampRegressed: handshake timestamp {handshakeUpdatedAt:O} is older than the last observed {previous.UpdatedAt:O} for '{robotId}'.");
            }
            _lastHandshake[robotId] = (handshakeCommandId, handshakeUpdatedAt);
        }
        else if (snapshot.ConnectionState != RobotConnectionState.Connected)
        {
            _lastHandshake.TryRemove(robotId, out _);
        }
        var connectionReason = snapshot.ConnectionState == RobotConnectionState.Connected
            ? errorText.Length == 0 ? "connected" : errorText
            : snapshot.Error ?? snapshot.Handshake.ErrorCode ?? snapshot.ConnectionState.ToString();
        if (requireInPosition && !snapshot.InPosition)
            throw new InvalidOperationException($"robot.currentPose requireInPosition rejected robot '{robotId}' (state={snapshot.HandshakeState}).");
        if (requireNoError && (errorText.Length > 0 || snapshot.Handshake.Error))
            throw new InvalidOperationException($"robot.currentPose requireNoError rejected robot '{robotId}': {errorText}");
        var diag = CoordinateValidation.Diagnostics(Type,
            ("robotId", snapshot.Id), ("frame", pose.Frame), ("unit", pose.Unit),
            ("x", pose.X), ("y", pose.Y), ("thetaDeg", pose.ThetaDeg),
            ("busy", snapshot.Busy), ("inPosition", snapshot.InPosition),
            ("state", snapshot.HandshakeState.ToString()), ("connection", snapshot.ConnectionState.ToString()),
            ("autoConnect", autoConnect), ("autoConnected", autoConnected), ("readStage", readStage),
            ("lastUpdated", snapshot.UpdatedAt.ToString("O")), ("poseAgeMs", poseAgeMs), ("poseFresh", poseFresh),
            ("handshakeAgeMs", handshakeAgeMs), ("handshakeFresh", handshakeFresh), ("dataFresh", dataFresh),
            ("maxDataAgeMs", maxDataAgeMs), ("maxPoseAgeMs", poseMaxAgeMs), ("maxHandshakeAgeMs", handshakeMaxAgeMs),
            ("lastCommandId", snapshot.LastCommandId), ("handshakeCommandId", handshakeCommandId),
            ("simulated", snapshot.Simulated), ("driver", snapshot.Driver), ("capabilities", snapshot.Capabilities),
            ("connectionReason", connectionReason), ("timeoutMs", timeoutMs), ("retryPolicy", retryPolicy), ("attemptCount", attempts),
            ("requireInPosition", requireInPosition), ("requireNoError", requireNoError), ("expectedFrame", expectedFrame), ("hasError", errorText.Length > 0));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["pose"] = VisionValue.CoordinatePose(pose),
                ["busy"] = VisionValue.Boolean(snapshot.Busy),
                ["inPosition"] = VisionValue.Boolean(snapshot.InPosition),
                ["targetReady"] = VisionValue.Boolean(snapshot.Handshake.TargetReady),
                ["execute"] = VisionValue.Boolean(snapshot.Handshake.Execute),
                ["complete"] = VisionValue.Boolean(snapshot.Handshake.Complete),
                ["handshakeError"] = VisionValue.Boolean(snapshot.Handshake.Error),
                ["ack"] = VisionValue.Boolean(snapshot.Handshake.Ack),
                ["state"] = VisionValue.String(snapshot.HandshakeState.ToString()),
                ["connection"] = VisionValue.String(snapshot.ConnectionState.ToString()),
                ["error"] = VisionValue.String(errorText),
                ["x"] = VisionValue.Double(pose.X),
                ["y"] = VisionValue.Double(pose.Y),
                ["thetaDeg"] = VisionValue.Double(pose.ThetaDeg),
                ["hasError"] = VisionValue.Boolean(errorText.Length > 0 || snapshot.Handshake.Error),
                ["lastUpdated"] = VisionValue.String(snapshot.UpdatedAt.ToString("O")),
                ["dataAgeMs"] = VisionValue.Double(poseAgeMs),
                ["dataFresh"] = VisionValue.Boolean(dataFresh),
                ["autoConnected"] = VisionValue.Boolean(autoConnected),
                ["connectionReason"] = VisionValue.String(connectionReason),
                ["simulated"] = VisionValue.Boolean(snapshot.Simulated),
                ["driver"] = VisionValue.String(snapshot.Driver),
                ["commandId"] = VisionValue.Integer(handshakeCommandId),
                ["warningCount"] = VisionValue.Integer(0),
                ["attemptCount"] = VisionValue.Integer(attempts),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["robotId"] = snapshot.Id,
                ["pose"] = $"X={pose.X:0.###}, Y={pose.Y:0.###}, R={pose.ThetaDeg:0.###}",
                ["frame"] = pose.Frame,
                ["state"] = snapshot.HandshakeState.ToString(),
                ["connection"] = snapshot.ConnectionState.ToString(),
                ["busy"] = snapshot.Busy,
                ["inPosition"] = snapshot.InPosition,
                ["handshake"] = snapshot.Handshake,
                ["lastUpdated"] = snapshot.UpdatedAt,
                ["dataAgeMs"] = poseAgeMs,
                ["dataFresh"] = dataFresh,
                ["poseAgeMs"] = poseAgeMs,
                ["poseFresh"] = poseFresh,
                ["handshakeAgeMs"] = handshakeAgeMs,
                ["handshakeFresh"] = handshakeFresh,
                ["simulated"] = snapshot.Simulated,
                ["driver"] = snapshot.Driver,
                ["capabilities"] = snapshot.Capabilities,
                ["commandId"] = handshakeCommandId,
                ["connectionReason"] = connectionReason,
                ["diagnostics"] = diag
            });
    }
}

public sealed class RobotExecuteTargetNode(RobotManager robots) : IVisionNodeExecutor
{
    public string Type => "robot.executeTarget";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");

        cancellationToken.ThrowIfCancellationRequested();

        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
if (context is null) throw new ArgumentNullException(nameof(context));

        var target = context.Require<VisionRobotTarget2D>("target");
        if (!double.IsFinite(target.X) || !double.IsFinite(target.Y) || !double.IsFinite(target.RDeg)
            || Math.Abs(target.X) > 1e9 || Math.Abs(target.Y) > 1e9 || Math.Abs(target.RDeg) > 1e6)
            throw new InvalidOperationException(
                $"robot.executeTarget.invalidTarget: X/Y/R must be finite and within +/-1e9 / +/-1e6 degrees; got ({target.X}, {target.Y}, {target.RDeg}).");
        if (string.IsNullOrWhiteSpace(target.Frame) || string.IsNullOrWhiteSpace(target.Unit))
            throw new InvalidOperationException("robot.executeTarget.invalidTarget: target frame and unit are required; an untagged target cannot be dispatched.");
        var robotId = node.GetString("robotId", "virtual-abb-1").Trim();
        if (string.IsNullOrWhiteSpace(robotId)) throw new InvalidOperationException("robot.executeTarget robotId must be non-empty.");
        if (!robots.TryGet(robotId, out var preflight))
            throw new InvalidOperationException($"robot.executeTarget.robotUnknown: robot '{robotId}' is not registered.");
        var allowSimulatedRobot = node.GetBool("allowSimulatedRobot", false);
        if (preflight.Simulated && !allowSimulatedRobot)
            throw new InvalidOperationException(
                $"robot.executeTarget.simulatedDispatchDenied: robot '{robotId}' uses simulated driver '{preflight.Driver}'. " +
                "Production recipes must not dispatch motion to a simulator; set allowSimulatedRobot=true only for an explicit debug station.");
        if (!string.IsNullOrWhiteSpace(target.Robot)
            && !new[] { preflight.Id, preflight.Name, preflight.Vendor, preflight.Model }
                .Any(candidate => string.Equals(candidate, target.Robot, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(
                $"robot.executeTarget.robotMismatch: target was generated for robot '{target.Robot}' but '{robotId}' is '{preflight.Id}' ({preflight.Vendor} {preflight.Model}).");
        var action = node.GetString("action", "Handshake");
        var autoConnect = node.GetBool("autoConnect", true);
        var wait = node.GetBool("waitForInPosition", true);
        var timeoutMs = node.GetDouble("timeoutMs", 5000);
        if (!double.IsFinite(timeoutMs) || timeoutMs is < 50 or > 120000) throw new InvalidOperationException("robot.executeTarget timeoutMs must be between 50 and 120000.");

        var actionKey = action.Trim().ToLowerInvariant();
        var capability = actionKey switch
        {
            "sendtarget" => ("SendTarget", preflight.Capabilities.SendTarget),
            "move" => ("Move2D", preflight.Capabilities.Move2D),
            "handshake" => ("IndustrialHandshake", preflight.Capabilities.IndustrialHandshake),
            _ => (string.Empty, true)
        };
        if (capability.Item1.Length > 0 && !capability.Item2)
            throw new InvalidOperationException(
                $"robot.executeTarget.capabilityDenied: robot '{robotId}' does not declare capability '{capability.Item1}' required by action '{action}'.");

        var enforceWorkspace = node.GetBool("enforceWorkspace", false);
        var workspaceChecked = false;
        if (enforceWorkspace)
        {
            var minX = WorkspaceBound(node, "workspaceMinX");
            var maxX = WorkspaceBound(node, "workspaceMaxX");
            var minY = WorkspaceBound(node, "workspaceMinY");
            var maxY = WorkspaceBound(node, "workspaceMaxY");
            if (minX >= maxX || minY >= maxY)
                throw new InvalidOperationException(
                    $"robot.executeTarget.invalidWorkspace: workspaceMinX={minX}, workspaceMaxX={maxX}, workspaceMinY={minY}, workspaceMaxY={maxY}; each minimum must be strictly below its maximum.");
            if (string.IsNullOrWhiteSpace(preflight.BaseFrame)
                || !string.Equals(target.Frame, preflight.BaseFrame, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"robot.executeTarget.workspaceFrameMismatch: target frame '{target.Frame}' cannot be checked against robot base frame '{preflight.BaseFrame}'; resolve the target into the robot base frame first.");
            if (string.IsNullOrWhiteSpace(preflight.Unit)
                || !string.Equals(target.Unit, preflight.Unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"robot.executeTarget.workspaceUnitMismatch: target unit '{target.Unit}' cannot be checked against robot unit '{preflight.Unit}'; convert the target first.");
            if (target.X < minX || target.X > maxX || target.Y < minY || target.Y > maxY)
                throw new InvalidOperationException(
                    $"robot.executeTarget.workspaceOutOfBounds: target ({target.X}, {target.Y}) {target.Unit} is outside X=[{minX},{maxX}], Y=[{minY},{maxY}] {preflight.Unit}.");
            workspaceChecked = true;
        }

        RobotCommandReceipt receipt;
        RobotDescriptor snapshot;
        RobotCommandExecutionResult? handshakeResult = null;
        var traceId = Guid.NewGuid().ToString("N");
        var attempts = 1;
        try
        {
            if (action.Equals("SendTarget", StringComparison.OrdinalIgnoreCase))
            {
                receipt = await robots.SendTargetAsync(robotId, target, autoConnect, cancellationToken);
                snapshot = robots.Get(robotId);
            }
            else if (action.Equals("Move", StringComparison.OrdinalIgnoreCase))
            {
                receipt = await robots.MoveAsync(robotId, target, autoConnect, wait, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken);
                snapshot = robots.Get(robotId);
            }
            else if (action.Equals("Handshake", StringComparison.OrdinalIgnoreCase))
            {
                var policy = new RobotCommandPolicy(
                    TimeoutMs: (int)timeoutMs,
                    MaxRetries: Math.Clamp((int)node.GetDouble("maxRetries", 1), 0, 10),
                    RetryDelayMs: Math.Clamp((int)node.GetDouble("retryDelayMs", 100), 0, 10000),
                    AutoConnect: autoConnect,
                    WaitForComplete: wait,
                    AutoAck: node.GetBool("autoAck", true));
                var result = await robots.ExecuteHandshakeAsync(robotId, target, policy, cancellationToken);
                handshakeResult = result;
                receipt = result.Receipt;
                snapshot = result.Robot;
                traceId = result.TraceId;
                attempts = result.Attempts;
            }
            else
            {
                throw new InvalidOperationException($"Unsupported robot action '{action}'. Use SendTarget, Move or Handshake.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var failureKind = ClassifyRobotFailure(robots, robotId, ex);
            ex.Data["failureKind"] = failureKind;
            ex.Data["robotId"] = robotId;
            ex.Data["timeoutMs"] = timeoutMs;
            ex.Data["waitForInPosition"] = wait;
            if (robots.TryGet(robotId, out var failedSnapshot))
            {
                ex.Data["connection"] = failedSnapshot.ConnectionState.ToString();
                ex.Data["state"] = failedSnapshot.HandshakeState.ToString();
                ex.Data["inPosition"] = failedSnapshot.InPosition;
                ex.Data["positionTolerance"] = failedSnapshot.Settings.PositionToleranceMm;
                ex.Data["angleTolerance"] = failedSnapshot.Settings.AngleToleranceDeg;
            }
            throw;
        }

        // accepted = the controller took the command; completed = the requested motion/cycle is done.
        // SendTarget deliberately stops at accepted; Move only completes when it waited for InPosition.
        var accepted = receipt.CommandId > 0;
        var completed = actionKey switch
        {
            "move" => wait && snapshot.InPosition,
            "handshake" => handshakeResult?.Completed ?? false,
            _ => false
        };
        var acknowledged = handshakeResult?.Acknowledged ?? false;
        var commandOutcome = !accepted ? "notAccepted" : completed ? "completed" : "accepted";
        var diag = CoordinateValidation.Diagnostics(Type,
            ("robotId", robotId), ("action", action), ("commandId", receipt.CommandId), ("traceId", traceId),
            ("accepted", accepted), ("completed", completed), ("acknowledged", acknowledged), ("commandOutcome", commandOutcome),
            ("attempts", attempts), ("inPosition", snapshot.InPosition), ("state", snapshot.HandshakeState.ToString()),
            ("timeoutMs", timeoutMs), ("waitForInPosition", wait), ("autoConnect", autoConnect),
            ("simulated", snapshot.Simulated), ("driver", snapshot.Driver), ("allowSimulatedRobot", allowSimulatedRobot),
            ("capability", capability.Item1), ("workspaceChecked", workspaceChecked), ("enforceWorkspace", enforceWorkspace),
            ("positionTolerance", snapshot.Settings.PositionToleranceMm), ("angleTolerance", snapshot.Settings.AngleToleranceDeg),
            ("failureKind", "none"));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["target"] = VisionValue.RobotTarget(target),
                ["currentPose"] = VisionValue.CoordinatePose(snapshot.CurrentPose),
                ["commandId"] = VisionValue.Integer(receipt.CommandId),
                ["accepted"] = VisionValue.Boolean(accepted),
                ["completed"] = VisionValue.Boolean(completed),
                ["acknowledged"] = VisionValue.Boolean(acknowledged),
                ["commandOutcome"] = VisionValue.String(commandOutcome),
                ["inPosition"] = VisionValue.Boolean(snapshot.InPosition),
                ["state"] = VisionValue.String(snapshot.HandshakeState.ToString()),
                ["traceId"] = VisionValue.String(traceId),
                ["attempts"] = VisionValue.Integer(attempts),
                ["failureKind"] = VisionValue.String("none"),
                ["simulated"] = VisionValue.Boolean(snapshot.Simulated),
                ["driver"] = VisionValue.String(snapshot.Driver),
                ["workspaceChecked"] = VisionValue.Boolean(workspaceChecked),
                ["positionTolerance"] = VisionValue.Double(snapshot.Settings.PositionToleranceMm),
                ["angleTolerance"] = VisionValue.Double(snapshot.Settings.AngleToleranceDeg),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["robotId"] = robotId,
                ["action"] = action,
                ["commandId"] = receipt.CommandId,
                ["traceId"] = traceId,
                ["accepted"] = accepted,
                ["completed"] = completed,
                ["acknowledged"] = acknowledged,
                ["commandOutcome"] = commandOutcome,
                ["attempts"] = attempts,
                ["state"] = snapshot.HandshakeState.ToString(),
                ["handshake"] = snapshot.Handshake,
                ["inPosition"] = snapshot.InPosition,
                ["simulated"] = snapshot.Simulated,
                ["driver"] = snapshot.Driver,
                ["workspaceChecked"] = workspaceChecked,
                ["failureKind"] = "none",
                ["positionTolerance"] = snapshot.Settings.PositionToleranceMm,
                ["angleTolerance"] = snapshot.Settings.AngleToleranceDeg,
                ["currentPose"] = $"X={snapshot.CurrentPose.X:0.###}, Y={snapshot.CurrentPose.Y:0.###}, R={snapshot.CurrentPose.ThetaDeg:0.###}",
                ["target"] = $"X={target.X:0.###}, Y={target.Y:0.###}, R={target.RDeg:0.###}",
                ["diagnostics"] = diag
            });
    }

    private static double WorkspaceBound(NodeDefinition node, string name)
    {
        var value = node.GetDouble(name, 0);
        if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
            throw new InvalidOperationException($"robot.executeTarget {name} must be finite and within +/-1e9; got {value}.");
        return value;
    }

    private static string ClassifyRobotFailure(RobotManager robots, string robotId, Exception error)    {
        if (robots.TryGet(robotId, out var snapshot))
        {
            if (snapshot.ConnectionState != RobotConnectionState.Connected)
                return snapshot.ConnectionState == RobotConnectionState.Faulted ? "connection-fault" : "connection-lost";
            if (snapshot.Handshake.Error || snapshot.HandshakeState == RobotHandshakeState.Faulted)
                return "robot-error";
        }
        if (error is RobotCommandTimeoutException)
            return error.Message.Contains("InPosition", StringComparison.OrdinalIgnoreCase)
                ? "in-position-timeout" : "completion-timeout";
        if (error is TimeoutException) return "timeout";
        if (error.Message.Contains("disconnected", StringComparison.OrdinalIgnoreCase)) return "connection";
        return "dispatch";
    }
}
