using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Imaging;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Produces type-safe mock outputs for side-effect nodes during debug Dry-Run execution,
/// avoiding real PLC, robot, camera-trigger, HTTP or notification calls while preserving
/// downstream dataflow and catalog output contracts.
/// </summary>
internal static class DryRunSideEffectExecutor
{
    public static NodeExecutorResult Execute(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlyDictionary<string, VisionValue> inputs)
    {
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase);
        var diagnostics = JsonSerializer.Serialize(new
        {
            node = node.Type,
            nodeId = node.Id,
            valid = true,
            dryRun = true,
            sideEffectSkipped = true,
            simulated = true
        });

        foreach (var port in catalog.Outputs)
        {
            if (port.DataType == VisionDataType.Control) continue;
            if (!port.Required && !ShouldIncludeOptionalPort(port.Name)) continue;

            if (inputs.TryGetValue(port.Name, out var passthrough) &&
                VisionNodeDispatcher.AreCompatible(passthrough.Type, port.DataType))
            {
                if (passthrough.Value is VisionImage img)
                    outputs[port.Name] = VisionValue.Image(img.CloneOwned());
                else
                    outputs[port.Name] = passthrough;
                continue;
            }

            outputs[port.Name] = MockPortValue(node, catalog, port, diagnostics);
        }

        if (catalog.Outputs.Any(p => p.Name.Equals("diagnostics", StringComparison.OrdinalIgnoreCase) && p.DataType == VisionDataType.String))
            outputs["diagnostics"] = VisionValue.String(diagnostics);

        var summary = new Dictionary<string, object?>
        {
            ["dryRun"] = true,
            ["sideEffectSkipped"] = true,
            ["simulated"] = true,
            ["nodeType"] = node.Type,
            ["diagnostics"] = diagnostics
        };
        if (outputs.TryGetValue("writeOutcome", out var outcome)) summary["writeOutcome"] = outcome.Value;
        if (outputs.TryGetValue("confirmed", out var confirmed)) summary["confirmed"] = confirmed.Value;
        if (outputs.TryGetValue("commandOutcome", out var cmdOutcome)) summary["commandOutcome"] = cmdOutcome.Value;
        if (outputs.TryGetValue("delivered", out var delivered)) summary["delivered"] = delivered.Value;
        return new NodeExecutorResult(outputs, summary);
    }

    private static bool ShouldIncludeOptionalPort(string name)
        => name.Equals("diagnostics", StringComparison.OrdinalIgnoreCase)
           || name.Equals("warningCount", StringComparison.OrdinalIgnoreCase)
           || name.Equals("attemptCount", StringComparison.OrdinalIgnoreCase)
           || name.Equals("statusCode", StringComparison.OrdinalIgnoreCase);

    private static VisionValue MockPortValue(
        NodeDefinition node,
        NodeCatalogItem catalog,
        PortDescriptor port,
        string diagnostics)
    {
        var name = port.Name;
        return port.DataType switch
        {
            VisionDataType.Boolean => VisionValue.Boolean(MockBoolean(name)),
            VisionDataType.Integer => VisionValue.Integer(MockInteger(name, node)),
            VisionDataType.Double => VisionValue.Double(0d),
            VisionDataType.String => VisionValue.String(MockString(name, node, diagnostics)),
            VisionDataType.Image => VisionValue.Image(VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0)))),
            VisionDataType.FrameSet => MockFrameSet(node, catalog),
            VisionDataType.CoordinatePose2D => VisionValue.CoordinatePose(new VisionCoordinatePose2D(0, 0, 0, "RobotBase", "mm")),
            VisionDataType.CoordinatePose3D => VisionValue.CoordinatePose3D(new VisionCoordinatePose3D(0, 0, 0, 1, 0, 0, 0, "RobotBase", "mm")),
            VisionDataType.CoordinateLine3D => VisionValue.CoordinateLine3D(new VisionCoordinateLine3D(
                new VisionCoordinatePoint3D(0, 0, 0, "RobotBase", "mm"), new VisionCoordinatePoint3D(1, 0, 0, "RobotBase", "mm"))),
            VisionDataType.RobotTarget2D => VisionValue.RobotTarget(new VisionRobotTarget2D(
                0, 0, 0, "RobotBase", "mm", NodeParameterValue.Resolve(node, catalog, "robotId") ?? "dry-run", "DryRun")),
            VisionDataType.DeviceTagValue => VisionValue.DeviceTag(new VisionDeviceTagValue(
                NodeParameterValue.Resolve(node, catalog, "deviceId") ?? "dry-run",
                NodeParameterValue.Resolve(node, catalog, "tagId") ?? "tag",
                "String",
                NodeParameterValue.Resolve(node, catalog, "fallbackValue") ?? "dry-run",
                "Good",
                DateTimeOffset.UtcNow)),
            VisionDataType.Point2D => VisionValue.Point(new VisionPoint2D(0, 0)),
            VisionDataType.CoordinatePoint3D => VisionValue.CoordinatePoint3D(new VisionCoordinatePoint3D(0, 0, 0, "RobotBase", "mm")),
            VisionDataType.StringList => VisionValue.StringList([]),
            VisionDataType.NumberList => VisionValue.NumberList([]),
            VisionDataType.Json => VisionValue.Json(new VisionJson("{}")),
            _ => new VisionValue(port.DataType, null)
        };
    }

    private static bool MockBoolean(string portName)
    {
        if (portName.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            portName.Contains("timedOut", StringComparison.OrdinalIgnoreCase) ||
            portName.Contains("reconciliation", StringComparison.OrdinalIgnoreCase) ||
            portName.Contains("retry", StringComparison.OrdinalIgnoreCase) ||
            portName.Contains("truncated", StringComparison.OrdinalIgnoreCase) ||
            portName.Contains("deduplicated", StringComparison.OrdinalIgnoreCase) ||
            portName.Contains("deadline", StringComparison.OrdinalIgnoreCase) ||
            portName.Contains("conflict", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static long MockInteger(string portName, NodeDefinition node)
    {
        if (portName.Equals("statusCode", StringComparison.OrdinalIgnoreCase)) return 200;
        if (portName.Equals("attemptCount", StringComparison.OrdinalIgnoreCase) ||
            portName.Equals("attempts", StringComparison.OrdinalIgnoreCase) ||
            portName.Equals("tagsWritten", StringComparison.OrdinalIgnoreCase) ||
            portName.Equals("cameraCount", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (portName.Equals("width", StringComparison.OrdinalIgnoreCase) ||
            portName.Equals("height", StringComparison.OrdinalIgnoreCase))
            return 64;
        if (portName.Equals("port", StringComparison.OrdinalIgnoreCase))
            return node.GetInt("port", 0);
        return 0;
    }

    private static string MockString(string portName, NodeDefinition node, string diagnostics)
    {
        if (portName.Equals("diagnostics", StringComparison.OrdinalIgnoreCase)) return diagnostics;
        if (portName.Equals("writeOutcome", StringComparison.OrdinalIgnoreCase))
            return node.Type.Equals(BuiltInNodeTypes.DeviceWriteTag, StringComparison.OrdinalIgnoreCase) ? "confirmed" : "published";
        if (portName.Equals("commandOutcome", StringComparison.OrdinalIgnoreCase)) return "completed";
        if (portName.Equals("requestState", StringComparison.OrdinalIgnoreCase)) return "dryRun";
        if (portName.Equals("state", StringComparison.OrdinalIgnoreCase)) return "InPosition";
        if (portName.Equals("recoveryAction", StringComparison.OrdinalIgnoreCase) ||
            portName.Equals("failureKind", StringComparison.OrdinalIgnoreCase))
            return "none";
        if (portName.Equals("error", StringComparison.OrdinalIgnoreCase) ||
            portName.Equals("warnings", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        if (portName.Equals("timestamp", StringComparison.OrdinalIgnoreCase))
            return DateTimeOffset.UtcNow.ToString("O");
        if (portName.Equals("driver", StringComparison.OrdinalIgnoreCase)) return "dry-run";
        if (portName.Equals("cameraId", StringComparison.OrdinalIgnoreCase)) return node.GetString("cameraId", "dry-run");
        if (portName.Equals("groupId", StringComparison.OrdinalIgnoreCase)) return node.GetString("groupId", "dry-run");
        return "dry-run";
    }

    private static VisionValue MockFrameSet(NodeDefinition node, NodeCatalogItem catalog)
    {
        var groupId = NodeParameterValue.Resolve(node, catalog, "groupId") ?? "dry-run";
        var now = DateTimeOffset.UtcNow;
        var img = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0)));
        var images = new Dictionary<string, IVisionImage>(StringComparer.OrdinalIgnoreCase) { ["camera-1"] = img };
        var frames = new Dictionary<string, VisionFrameSetFrameInfo>(StringComparer.OrdinalIgnoreCase)
        {
            ["camera-1"] = new VisionFrameSetFrameInfo("camera-1", 1, now, null, null, "Mono8")
        };
        return VisionValue.FrameSet(new VisionFrameSet(groupId, "dry-run", 0, true, images, frames));
    }
}
