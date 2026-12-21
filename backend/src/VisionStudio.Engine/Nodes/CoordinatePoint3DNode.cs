using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// coordinate.point3D（2026-12-18 扩展）：显式右手/左手约定、深度无效值与负值/工作空间检查、
/// 深度质量与置信度、点云 JSON 批量输入、3D 刚性变换链、完整 3×3 协方差与误差传播。
/// 后续扩展点：法向量、来源帧号、深度采集时间、点云索引。
/// </summary>
public sealed class CoordinatePoint3DNode : IVisionNodeExecutor
{
    private sealed record ChainPlan(
        bool Applied, double[] Matrix, string[] Frames, string FinalFrame, string FinalUnit, int StepCount, double Residual);

    private sealed record PreparedPoint(
        double X, double Y, double Z, bool Valid, bool DepthValid, double? DepthQuality, double? Confidence,
        double[] Covariance, bool CovarianceKnown);

    public string Type => "coordinate.point3D";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var frame = CoordinateValidation.RequireFrame(node.GetString("frame", "Workpiece"), "frame");
        var unit = CoordinateValidation.RequireUnit(node.GetString("unit", "mm"), "unit", "mm", "cm", "m");
        CoordinateValidation.RequireFrameAndUnitConsistent(frame, unit, Type);
        CoordinateLiteral.ValidateFrameInTree(context, frame, Type);
        var frameValidation = CoordinateLiteral.FrameValidationState(context, frame);
        if (frameValidation == "unverified" && node.GetBool("requireVerifiedFrame", false))
            throw new InvalidOperationException(
                $"coordinate.point3D frame '{frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");

        var handedness = node.GetString("handedness", "rightHanded").Trim();
        var handednessNormalized = handedness.ToLowerInvariant() switch
        {
            "righthanded" or "right-handed" => "rightHanded",
            "lefthanded" or "left-handed" => "leftHanded",
            _ => throw new InvalidOperationException("coordinate.point3D handedness must be rightHanded or leftHanded.")
        };
        if (handednessNormalized == "leftHanded" && VisionCoordinateConventions.IsKnownRobotFrameName(frame))
            throw new InvalidOperationException($"coordinate.point3D.robotHandednessConflict: robot frame '{frame}' is right-handed; cannot declare LeftHanded.");

        var invalidDepthValues = ParseDepthSentinels(node.GetString("invalidDepthValuesJson", "[]"));
        var depthPolicy = node.GetString("invalidDepthPolicy", "fail").Trim().ToLowerInvariant() switch
        {
            "fail" => "fail",
            "markinvalid" or "mark-invalid" => "markInvalid",
            _ => throw new InvalidOperationException("coordinate.point3D invalidDepthPolicy must be fail or markInvalid.")
        };
        var allowNegativeZ = node.GetBool("allowNegativeZ", false);
        var minZ = CoordinateValidation.RequireFinite(node.GetDouble("minZ", -1e9), "minZ");
        var maxZ = CoordinateValidation.RequireFinite(node.GetDouble("maxZ", 1e9), "maxZ");
        if (minZ > maxZ) throw new InvalidOperationException("coordinate.point3D minZ must be <= maxZ.");

        bool? explicitValid = null;
        if (context.TryGetValue("valid", out var validValue)) explicitValid = validValue.Require<bool>("valid");
        else if (HasExplicitParameter(node, "valid")) explicitValid = node.GetBool("valid", true);
        var confidence = ReadConfidence(context, node, "confidence");
        var depthQuality = ReadQuality(context, node);
        var covarianceJson = (context.TryGetValue("covarianceJson", out var covValue) ? covValue.Require<string>("covarianceJson") : node.GetString("covarianceJson", "")).Trim();
        var chainJson = (context.TryGetValue("transformChainJson", out var chainValue) ? chainValue.Require<string>("transformChainJson") : node.GetString("transformChainJson", "")).Trim();
        var pointsJson = (context.TryGetValue("pointsJson", out var pointsValue) ? pointsValue.Require<string>("pointsJson") : node.GetString("pointsJson", "")).Trim();

        var metadata = CoordinateLiteral.ReadMetadata(node, frame, unit, Type, explicitValid, confidence);
        if (metadata.FrameContract is { } contract)
        {
            if (handednessNormalized == "rightHanded" && contract.Handedness == VisionCoordinateHandedness.LeftHanded)
                throw new InvalidOperationException($"coordinate.point3D.handednessMismatch: handedness=rightHanded conflicts with frameContractJson handedness LeftHanded for frame '{frame}'.");
            if (handednessNormalized == "leftHanded" && contract.Handedness == VisionCoordinateHandedness.RightHanded)
                throw new InvalidOperationException($"coordinate.point3D.handednessMismatch: handedness=leftHanded conflicts with frameContractJson handedness RightHanded for frame '{frame}'.");
        }
        var frameContractJson = metadata.FrameContract?.ToJson() ?? "";

        // Covariance / uncertainty input: full covariance overrides diagonal sigmas; reject mixing explicit non-zero sigmas.
        double[] covariance;
        var covarianceKnown = false;
        var covarianceProvided = covarianceJson.Length > 0;
        if (covarianceProvided)
        {
            foreach (var sigmaName in new[] { "sigmaX", "sigmaY", "sigmaZ" })
                if (HasExplicitParameter(node, sigmaName) && node.GetDouble(sigmaName, 0) != 0)
                    throw new InvalidOperationException($"coordinate.point3D.conflictingInputs: covarianceJson defines the full covariance; remove explicit {sigmaName} (or set it to 0).");
            covariance = ParseCovariance(covarianceJson);
            covarianceKnown = true;
        }
        else
        {
            var sigmas = metadata.Uncertainty;
            covariance = [sigmas.SigmaX * sigmas.SigmaX, 0, 0, 0, sigmas.SigmaY * sigmas.SigmaY, 0, 0, 0, sigmas.SigmaZ * sigmas.SigmaZ];
            covarianceKnown = sigmas.SigmaX > 0 || sigmas.SigmaY > 0 || sigmas.SigmaZ > 0;
        }

        var chain = ParseChain(chainJson, frame, unit);
        var finalFrame = chain.FinalFrame;
        var finalUnit = chain.FinalUnit;
        var finalCovariance = PropagateCovariance(chain.Matrix, covariance);
        var finalSigmas = new VisionCoordinateUncertainty(
            Math.Sqrt(Math.Max(0, finalCovariance[0])), Math.Sqrt(Math.Max(0, finalCovariance[4])),
            Math.Sqrt(Math.Max(0, finalCovariance[8])), confidence);
        VisionCoordinateUncertainty.RequireWellFormed(finalSigmas, Type);
        var covarianceJsonOutput = SerializeCovariance(finalCovariance);

        if (pointsJson.Length > 0)
            return ValueTask.FromResult(ExecuteBatch(node, context, pointsJson, frame, unit, frameValidation, handednessNormalized,
                finalFrame, finalUnit, chain, finalSigmas, covarianceJsonOutput, covarianceKnown, depthPolicy, invalidDepthValues,
                allowNegativeZ, minZ, maxZ, depthQuality, confidence, explicitValid, metadata.Timestamp, finalFrame == frame && !chain.Applied));

        // Single point mode.
        var x = ReadNumber(context, node, "x", 0);
        var y = ReadNumber(context, node, "y", 0);
        var z = ReadNumber(context, node, "z", 0);
        var (depthValid, depthFailure) = CheckDepth(z, invalidDepthValues, depthPolicy, allowNegativeZ, minZ, maxZ, "point");
        var baseValid = metadata.Valid;
        var valid = baseValid && (depthPolicy == "fail" || depthValid);
        if (depthFailure is not null) throw depthFailure;
        var transformed = ApplyMatrix(chain.Matrix, x, y, z, "transformed point");
        var px = transformed[0]; var py = transformed[1]; var pz = transformed[2];
        var point = new VisionCoordinatePoint3D(px, py, pz, finalFrame, finalUnit, metadata.Timestamp, valid, finalSigmas);
        var xyMagnitude = double.Hypot(px, py);
        var magnitude = double.Hypot(xyMagnitude, pz);
        if (!double.IsFinite(magnitude) || !double.IsFinite(xyMagnitude))
            throw new InvalidOperationException("coordinate.point3D magnitude must be finite.");
        var azimuthDefined = !(px == 0 && py == 0);
        var azimuthDeg = azimuthDefined ? VisionTransform2D.NormalizeAngleDeg(Math.Atan2(py, px) * 180 / Math.PI) : 0;
        var elevationDeg = Math.Atan2(pz, xyMagnitude) * 180 / Math.PI;
        var isOrigin = Math.Abs(px) < 1e-15 && Math.Abs(py) < 1e-15 && Math.Abs(pz) < 1e-15;
        var diagnostics = BuildDiagnostics(context, node, frame, unit, finalFrame, finalUnit, frameValidation,
            handednessNormalized, px, py, pz, magnitude, xyMagnitude, azimuthDeg, azimuthDefined, elevationDeg, isOrigin,
            point, valid, depthValid, depthQuality, confidence, covarianceKnown, covarianceJsonOutput, chain, metadata.Timestamp,
            depthPolicy, allowNegativeZ, minZ, maxZ, invalidDepthValues.Length, covarianceProvided);
        var warnings = CoordinateWarnings.Collect(
            (frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
            (!valid, CoordinateWarnings.InvalidCoordinate),
            (!depthValid, "invalid-depth"),
            (handednessNormalized == "leftHanded", "left-handed-frame"));
        var coordinateJson = point.ToUnified().ToJson();
        var envelope = new CoordinateEnvelope
        {
            Valid = valid, SourceFrame = frame, TargetFrame = finalFrame, Unit = finalUnit,
            TransformPath = string.Join(" -> ", chain.Frames), ConditionNumber = chain.Applied ? 1 : 0,
            Residual = chain.Residual, Warnings = warnings
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.CoordinatePoint3D(point), ["x"] = VisionValue.Double(px), ["y"] = VisionValue.Double(py), ["z"] = VisionValue.Double(pz),
            ["magnitude"] = VisionValue.Double(magnitude), ["xyMagnitude"] = VisionValue.Double(xyMagnitude),
            ["azimuthDeg"] = VisionValue.Double(azimuthDeg), ["azimuthDefined"] = VisionValue.Boolean(azimuthDefined),
            ["elevationDeg"] = VisionValue.Double(elevationDeg),
            ["frame"] = VisionValue.String(finalFrame), ["unit"] = VisionValue.String(finalUnit), ["frameValidation"] = VisionValue.String(frameValidation),
            ["handedness"] = VisionValue.String(handednessNormalized),
            ["depthValid"] = VisionValue.Boolean(depthValid), ["depthQuality"] = VisionValue.Double(depthQuality ?? -1),
            ["depthQualityKnown"] = VisionValue.Boolean(depthQuality is not null),
            ["confidence"] = VisionValue.Double(confidence ?? -1), ["confidenceKnown"] = VisionValue.Boolean(confidence is not null),
            ["covarianceKnown"] = VisionValue.Boolean(covarianceKnown), ["covarianceJson"] = VisionValue.String(covarianceJsonOutput),
            ["pointCount"] = VisionValue.Integer(1), ["chainApplied"] = VisionValue.Boolean(chain.Applied),
            ["chainStepCount"] = VisionValue.Integer(chain.StepCount), ["inputFrame"] = VisionValue.String(frame),
            ["coordinateJson"] = VisionValue.String(coordinateJson), ["frameContractJson"] = VisionValue.String(frameContractJson),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        var summary = new Dictionary<string, object?>
        {
            ["point"] = point, ["magnitude"] = magnitude, ["xyMagnitude"] = xyMagnitude,
            ["azimuthDeg"] = azimuthDeg, ["elevationDeg"] = elevationDeg, ["isOrigin"] = isOrigin,
            ["frame"] = finalFrame, ["unit"] = finalUnit, ["frameValidation"] = frameValidation,
            ["handedness"] = handednessNormalized, ["depthValid"] = depthValid, ["depthQuality"] = depthQuality ?? -1,
            ["confidence"] = confidence ?? -1, ["covarianceKnown"] = covarianceKnown, ["covarianceJson"] = covarianceJsonOutput,
            ["pointCount"] = 1, ["chainApplied"] = chain.Applied, ["chainStepCount"] = chain.StepCount, ["inputFrame"] = frame,
            ["coordinateJson"] = coordinateJson, ["frameContractJson"] = frameContractJson, ["diagnostics"] = diagnostics
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));
    }

    private NodeExecutorResult ExecuteBatch(NodeDefinition node, NodeExecutionContext context, string pointsJson, string frame, string unit,
        string frameValidation, string handedness, string finalFrame, string finalUnit, ChainPlan chain,
        VisionCoordinateUncertainty finalSigmas, string covarianceJsonOutput, bool covarianceKnown, string depthPolicy,
        double[] invalidDepthValues, bool allowNegativeZ, double minZ, double maxZ, double? depthQuality, double? confidence,
        bool? explicitValid, DateTimeOffset? timestamp, bool chainIdentity)
    {
        var entries = ParsePointCloud(pointsJson);
        var jsonArray = new JsonArray();
        var details = new JsonArray();
        var anyInvalid = false; var anyDepthInvalid = false;
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            CoordinateValidation.RequireFinite(entry.X, $"pointsJson[{index}].x");
            CoordinateValidation.RequireFinite(entry.Y, $"pointsJson[{index}].y");
            CoordinateValidation.RequireFinite(entry.Z, $"pointsJson[{index}].z");
            if (Math.Abs(entry.X) > 1e9 || Math.Abs(entry.Y) > 1e9 || Math.Abs(entry.Z) > 1e9)
                throw new InvalidOperationException($"coordinate.point3D pointsJson[{index}] coordinates must be within +/-1e9.");
            var (depthValid, depthFailure) = CheckDepth(entry.Z, invalidDepthValues, depthPolicy, allowNegativeZ, minZ, maxZ, $"pointsJson[{index}]");
            if (depthFailure is not null) throw depthFailure;
            var baseValid = explicitValid ?? entry.Valid ?? true;
            var valid = baseValid && (depthPolicy == "fail" || depthValid);
            if (!valid) anyInvalid = true;
            if (!depthValid) anyDepthInvalid = true;
            var transformed = ApplyMatrix(chain.Matrix, entry.X, entry.Y, entry.Z, $"pointsJson[{index}] transformed point");
            var coordinate = new VisionCoordinatePoint3D(transformed[0], transformed[1], transformed[2], finalFrame, finalUnit,
                timestamp, valid, finalSigmas);
            jsonArray.Add(JsonNode.Parse(coordinate.ToUnified().ToJson()));
            details.Add(new JsonObject
            {
                ["index"] = index,
                ["x"] = transformed[0], ["y"] = transformed[1], ["z"] = transformed[2],
                ["frame"] = finalFrame, ["unit"] = finalUnit, ["valid"] = valid, ["depthValid"] = depthValid,
                ["depthQuality"] = entry.DepthQuality ?? depthQuality ?? -1,
                ["confidence"] = entry.Confidence ?? confidence ?? -1,
                ["covarianceKnown"] = covarianceKnown
            });
        }
        var pointCloudJson = jsonArray.ToJsonString();
        var pointCloudDetailsJson = details.ToJsonString();
        var diagnostics = CoordinateValidation.Diagnostics(Type,
            ("frame", finalFrame), ("unit", finalUnit), ("frameValidation", frameValidation), ("sourceMode", "pointCloud"),
            ("pointCount", entries.Count), ("handedness", handedness), ("depthPolicy", depthPolicy),
            ("invalidDepthValues", invalidDepthValues), ("allowNegativeZ", allowNegativeZ), ("minZ", minZ), ("maxZ", maxZ),
            ("covarianceKnown", covarianceKnown), ("covarianceJson", covarianceJsonOutput),
            ("chainApplied", chain.Applied), ("chainStepCount", chain.StepCount), ("chainPath", string.Join(" -> ", chain.Frames)),
            ("valid", !anyInvalid), ("anyDepthInvalid", anyDepthInvalid),
            ("depthQuality", depthQuality ?? -1), ("confidence", confidence ?? -1),
            ("timestamp", timestamp?.ToString("o") ?? ""),
            ("sources", CoordinateLiteral.Sources(context, "pointsJson", "valid", "confidence", "depthQuality")));
        var warnings = CoordinateWarnings.Collect((frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
            (anyInvalid, CoordinateWarnings.InvalidCoordinate), (anyDepthInvalid, "invalid-depth"),
            (handedness == "leftHanded", "left-handed-frame"));
        var envelope = new CoordinateEnvelope
        {
            Valid = !anyInvalid, SourceFrame = frame, TargetFrame = finalFrame, Unit = finalUnit,
            TransformPath = string.Join(" -> ", chain.Frames), ConditionNumber = chain.Applied ? 1 : 0,
            Residual = chain.Residual, Warnings = warnings
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["pointCloudJson"] = VisionValue.String(pointCloudJson), ["pointCloudDetailsJson"] = VisionValue.String(pointCloudDetailsJson),
            ["pointCount"] = VisionValue.Integer(entries.Count),
            ["frame"] = VisionValue.String(finalFrame), ["unit"] = VisionValue.String(finalUnit), ["frameValidation"] = VisionValue.String(frameValidation),
            ["handedness"] = VisionValue.String(handedness),
            ["covarianceKnown"] = VisionValue.Boolean(covarianceKnown), ["covarianceJson"] = VisionValue.String(covarianceJsonOutput),
            ["chainApplied"] = VisionValue.Boolean(chain.Applied), ["chainStepCount"] = VisionValue.Integer(chain.StepCount),
            ["inputFrame"] = VisionValue.String(frame),
            ["depthQuality"] = VisionValue.Double(depthQuality ?? -1), ["depthQualityKnown"] = VisionValue.Boolean(depthQuality is not null),
            ["confidence"] = VisionValue.Double(confidence ?? -1), ["confidenceKnown"] = VisionValue.Boolean(confidence is not null),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        var summary = new Dictionary<string, object?>
        {
            ["frame"] = finalFrame, ["unit"] = finalUnit, ["frameValidation"] = frameValidation, ["pointCount"] = entries.Count,
            ["pointCloudJson"] = pointCloudJson, ["handedness"] = handedness, ["covarianceKnown"] = covarianceKnown,
            ["chainApplied"] = chain.Applied, ["chainStepCount"] = chain.StepCount, ["inputFrame"] = frame,
            ["depthQuality"] = depthQuality ?? -1, ["confidence"] = confidence ?? -1, ["diagnostics"] = diagnostics
        };
        return CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope);
    }

    private static (bool DepthValid, InvalidOperationException? Failure) CheckDepth(double z, double[] sentinels, string policy,
        bool allowNegativeZ, double minZ, double maxZ, string where)
    {
        var sentinelMatch = sentinels.Any(value => Math.Abs(z - value) <= 1e-12 * Math.Max(1, Math.Abs(value)));
        if (sentinelMatch && policy == "fail")
            throw new InvalidOperationException($"coordinate.point3D.invalidDepth: {where} z={z} matches an invalid depth sentinel ({string.Join(",", sentinels)}); depth is not usable. Set invalidDepthPolicy=markInvalid to emit depthValid=false instead.");
        if (z < 0 && !allowNegativeZ)
            throw new InvalidOperationException($"coordinate.point3D.negativeDepth: {where} z={z} is negative; set allowNegativeZ=true only for frames where negative Z is physically meaningful.");
        if (z < minZ || z > maxZ)
            throw new InvalidOperationException($"coordinate.point3D.outOfWorkspace: {where} z={z} is outside the workspace range [{minZ},{maxZ}].");
        return (!sentinelMatch, null);
    }

    private static double ReadNumber(NodeExecutionContext context, NodeDefinition node, string name, double fallback)
    {
        var value = context.TryGetValue(name, out _) ? context.RequireNumber(name) : node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
            throw new InvalidOperationException($"{name} must be finite and within +/-1e9.");
        return value;
    }

    private static double? ReadConfidence(NodeExecutionContext context, NodeDefinition node, string name)
    {
        double value;
        if (context.TryGetValue(name, out var portValue)) value = portValue.Require<double>(name);
        else value = node.GetDouble(name, -1);
        if (value == -1) return null;
        if (!double.IsFinite(value) || value <= 0 || value > 1)
            throw new InvalidOperationException($"coordinate.point3D {name} must be in (0,1] when provided, or -1/absent for unknown (0 is invalid).");
        return value;
    }

    private static double? ReadQuality(NodeExecutionContext context, NodeDefinition node)
    {
        double value;
        if (context.TryGetValue("depthQuality", out var portValue)) value = portValue.Require<double>("depthQuality");
        else value = node.GetDouble("depthQuality", -1);
        if (value == -1) return null;
        if (!double.IsFinite(value) || value < 0 || value > 1)
            throw new InvalidOperationException("coordinate.point3D depthQuality must be within [0,1] or -1 for unknown.");
        return value;
    }

    private static bool HasExplicitParameter(NodeDefinition node, string name)
        => node.Parameters is { } parameters && parameters.Keys.Any(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static double[] ParseDepthSentinels(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("coordinate.point3D invalidDepthValuesJson must be a JSON array of finite numbers.");
            var values = new List<double>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var number) || !double.IsFinite(number))
                    throw new InvalidOperationException("coordinate.point3D invalidDepthValuesJson must contain only finite numbers.");
                values.Add(number);
            }
            return values.ToArray();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"coordinate.point3D invalidDepthValuesJson must be valid JSON: {ex.Message}", ex);
        }
    }

    private static double[] ParseCovariance(string json)
    {
        double[] values;
        try
        {
            using var document = JsonDocument.Parse(json);
            values = ReadNumbers(document.RootElement, 9, "covarianceJson");
        }
        catch (JsonException ex)
        {
            throw CovarianceError($"covarianceJson is not valid JSON: {ex.Message}");
        }
        catch (InvalidOperationException ex) when (!ex.Message.Contains("covarianceInvalid", StringComparison.OrdinalIgnoreCase))
        {
            throw CovarianceError(ex.Message);
        }
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
            {
                var a = values[i * 3 + j]; var b = values[j * 3 + i];
                if (Math.Abs(a - b) > 1e-9 * Math.Max(1, Math.Max(Math.Abs(a), Math.Abs(b))))
                    throw CovarianceError($"covarianceJson must be symmetric (C[{i},{j}]={a} != C[{j},{i}]={b}).");
            }
        if (values[0] < 0 || values[4] < 0 || values[8] < 0)
            throw CovarianceError("covarianceJson diagonal entries must be non-negative.");
        var m01 = values[0] * values[4] - values[1] * values[1];
        var m02 = values[0] * values[8] - values[2] * values[2];
        var m12 = values[4] * values[8] - values[5] * values[5];
        var det = values[0] * (values[4] * values[8] - values[5] * values[5])
            - values[1] * (values[1] * values[8] - values[5] * values[2])
            + values[2] * (values[1] * values[5] - values[4] * values[2]);
        var eps = 1e-12 * Math.Max(1, Math.Max(Math.Abs(values[0]), Math.Max(Math.Abs(values[4]), Math.Abs(values[8]))));
        if (m01 < -eps || m02 < -eps || m12 < -eps || det < -eps)
            throw CovarianceError("covarianceJson must be positive semi-definite (principal minors/determinant are negative).");
        return values;
    }

    private static InvalidOperationException CovarianceError(string detail) => new($"coordinate.point3D.covarianceInvalid: {detail}");

    private static double[] ReadNumbers(JsonElement element, int expected, string name)
    {
        var flat = new List<double>(expected);
        void Collect(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Array) { foreach (var item in value.EnumerateArray()) Collect(item); return; }
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number) || Math.Abs(number) > 1e18)
                throw new InvalidOperationException($"coordinate.point3D.{name}: values must be finite numbers.");
            flat.Add(number);
        }
        if (element.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"coordinate.point3D.{name} must be a flat or 3x3 nested array of numbers.");
        foreach (var item in element.EnumerateArray()) Collect(item);
        if (flat.Count != expected)
            throw new InvalidOperationException($"coordinate.point3D.{name} has {flat.Count} values; expected {expected}.");
        return flat.ToArray();
    }

    private static double[] PropagateCovariance(double[] matrix, double[] covariance)
    {
        // R C R^T with R = upper-left 3x3 of the composed rigid 4x4 matrix.
        var r = new[] { matrix[0], matrix[1], matrix[2], matrix[4], matrix[5], matrix[6], matrix[8], matrix[9], matrix[10] };
        var temp = new double[9];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
            {
                var sum = 0d;
                for (var k = 0; k < 3; k++) sum += r[i * 3 + k] * covariance[k * 3 + j];
                temp[i * 3 + j] = sum;
            }
        var result = new double[9];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
            {
                var sum = 0d;
                for (var k = 0; k < 3; k++) sum += temp[i * 3 + k] * r[j * 3 + k];
                if (!double.IsFinite(sum)) throw new InvalidOperationException("coordinate.point3D covariance propagation produced a non-finite value.");
                result[i * 3 + j] = sum;
            }
        return result;
    }

    private static string SerializeCovariance(double[] covariance) => JsonSerializer.Serialize(new[]
    {
        new[] { covariance[0], covariance[1], covariance[2] },
        new[] { covariance[3], covariance[4], covariance[5] },
        new[] { covariance[6], covariance[7], covariance[8] }
    });

    private static double[] ApplyMatrix(double[] m, double x, double y, double z, string where)
    {
        var px = m[0] * x + m[1] * y + m[2] * z + m[3];
        var py = m[4] * x + m[5] * y + m[6] * z + m[7];
        var pz = m[8] * x + m[9] * y + m[10] * z + m[11];
        if (!double.IsFinite(px) || !double.IsFinite(py) || !double.IsFinite(pz) || Math.Abs(px) > 1e12 || Math.Abs(py) > 1e12 || Math.Abs(pz) > 1e12)
            throw new InvalidOperationException($"coordinate.point3D.outOfWorkspace: {where} coordinates are non-finite or beyond +/-1e12.");
        return [px, py, pz];
    }

    private static ChainPlan ParseChain(string json, string initialFrame, string initialUnit)
    {
        if (json.Length == 0)
            return new ChainPlan(false, [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], [initialFrame], initialFrame, initialUnit, 0, 0);
        List<(string SourceFrame, string TargetFrame, string Unit, double[] Matrix)> transforms;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array) array = root;
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("transforms", out var transformsElement) && transformsElement.ValueKind == JsonValueKind.Array) array = transformsElement;
            else throw new InvalidOperationException("coordinate.point3D.chainInvalid: transformChainJson must be an array of {sourceFrame,targetFrame,unit,matrix[16]} or {transforms:[...]}.");
            transforms = new List<(string, string, string, double[])>();
            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"coordinate.point3D.chainInvalid: transform[{index}] must be an object.");
                var sourceFrame = RequireChainString(element, "sourceFrame", index);
                var targetFrame = RequireChainString(element, "targetFrame", index);
                var unit = RequireChainString(element, "unit", index);
                CoordinateValidation.RequireFrame(sourceFrame, $"transforms[{index}].sourceFrame");
                CoordinateValidation.RequireFrame(targetFrame, $"transforms[{index}].targetFrame");
                CoordinateValidation.RequireUnit(unit, $"transforms[{index}].unit", "mm", "cm", "m");
                if (!element.TryGetProperty("matrix", out var matrixElement))
                    throw new InvalidOperationException($"coordinate.point3D.chainInvalid: transform[{index}] requires matrix (16 row-major numbers).");
                double[] matrix;
                try { matrix = ReadNumbers(matrixElement, 16, $"transforms[{index}].matrix"); }
                catch (InvalidOperationException ex) when (!ex.Message.Contains("chainInvalid", StringComparison.OrdinalIgnoreCase))
                { throw new InvalidOperationException($"coordinate.point3D.chainInvalid: {ex.Message}", ex); }
                ValidateRigidMatrix(matrix, index);
                transforms.Add((sourceFrame, targetFrame, unit, matrix));
                index++;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"coordinate.point3D.chainInvalid: transformChainJson is not valid JSON: {ex.Message}", ex);
        }
        if (transforms.Count == 0)
            throw new InvalidOperationException("coordinate.point3D.chainInvalid: transformChainJson must contain at least one transform.");
        var first = transforms[0];
        if (!first.SourceFrame.Equals(initialFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.point3D.chainFrameMismatch: point frame '{initialFrame}' does not match first transform sourceFrame '{first.SourceFrame}'.");
        if (!first.Unit.Equals(initialUnit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.point3D.chainUnitMismatch: point unit '{initialUnit}' does not match first transform unit '{first.Unit}'.");
        var frames = new List<string> { initialFrame };
        var composed = transforms[0].Matrix.ToArray();
        for (var index = 1; index < transforms.Count; index++)
        {
            var previous = transforms[index - 1];
            var next = transforms[index];
            if (!previous.TargetFrame.Equals(next.SourceFrame, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.point3D.chainFrameMismatch: transform[{index - 1}] targetFrame '{previous.TargetFrame}' does not match transform[{index}] sourceFrame '{next.SourceFrame}'.");
            if (!previous.Unit.Equals(next.Unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.point3D.chainUnitMismatch: transform[{index - 1}] unit '{previous.Unit}' does not match transform[{index}] unit '{next.Unit}'.");
            composed = Multiply4x4(next.Matrix, composed);
            ValidateRigidMatrix(composed, index);
        }
        foreach (var transform in transforms) frames.Add(transform.TargetFrame);
        var finalFrame = frames[^1];
        var finalUnit = transforms[^1].Unit;
        var residual = ChainProbeResidual(transforms, composed);
        return new ChainPlan(true, composed, frames.ToArray(), finalFrame, finalUnit, transforms.Count, residual);
    }

    private static string RequireChainString(JsonElement element, string name, int index)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidOperationException($"coordinate.point3D.chainInvalid: transform[{index}] requires non-empty '{name}'.");
        return value.GetString()!.Trim();
    }

    private static void ValidateRigidMatrix(double[] matrix, int index)
    {
        var violations = new List<string>();
        var residuals = new[] { matrix[12], matrix[13], matrix[14], matrix[15] - 1 };
        if (residuals.Any(value => Math.Abs(value) > 1e-6)) violations.Add("homogeneous row is not [0,0,0,1]");
        for (var c = 0; c < 3; c++)
        {
            var norm = matrix[c] * matrix[c] + matrix[4 + c] * matrix[4 + c] + matrix[8 + c] * matrix[8 + c];
            if (Math.Abs(norm - 1) > 1e-3) violations.Add($"column {c} norm²={norm:0.####}");
        }
        var det = matrix[0] * (matrix[5] * matrix[10] - matrix[6] * matrix[9])
            - matrix[1] * (matrix[4] * matrix[10] - matrix[6] * matrix[8])
            + matrix[2] * (matrix[4] * matrix[9] - matrix[5] * matrix[8]);
        if (Math.Abs(det - 1) > 1e-3) violations.Add($"determinant={det:0.####} (expected +1)");
        if (violations.Count > 0)
            throw new InvalidOperationException($"coordinate.point3D.chainInvalid: transform[{index}] is not a rigid right-handed transform: {string.Join("; ", violations)}.");
    }

    private static double[] Multiply4x4(double[] left, double[] right)
    {
        var result = new double[16];
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
            {
                var sum = 0d;
                for (var k = 0; k < 4; k++) sum += left[r * 4 + k] * right[k * 4 + c];
                result[r * 4 + c] = sum;
            }
        return result;
    }

    private static double ChainProbeResidual(List<(string SourceFrame, string TargetFrame, string Unit, double[] Matrix)> transforms, double[] composed)
    {
        double[][] probes = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1]];
        var residual = 0d;
        foreach (var probe in probes)
        {
            var sequential = probe;
            foreach (var transform in transforms) sequential = ApplyMatrix(transform.Matrix, sequential[0], sequential[1], sequential[2], "chain probe");
            var combined = ApplyMatrix(composed, probe[0], probe[1], probe[2], "composed probe");
            for (var i = 0; i < 3; i++) residual = Math.Max(residual, Math.Abs(sequential[i] - combined[i]));
        }
        if (!double.IsFinite(residual)) throw new InvalidOperationException("coordinate.point3D.chainInvalid: chain probe residual is non-finite.");
        return residual;
    }

    private static List<(double X, double Y, double Z, bool? Valid, double? DepthQuality, double? Confidence)> ParsePointCloud(string json)
    {
        var result = new List<(double, double, double, bool?, double?, double?)>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("coordinate.point3D.cloudInvalid: pointsJson must be a JSON array of [x,y,z] or {x,y,z,...} objects.");
            var index = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Array)
                {
                    var values = ReadNumbers(item, 3, $"pointsJson[{index}]");
                    result.Add((values[0], values[1], values[2], null, null, null));
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var x = RequirePointNumber(item, "x", index); var y = RequirePointNumber(item, "y", index); var z = RequirePointNumber(item, "z", index);
                    bool? valid = null;
                    if (item.TryGetProperty("valid", out var validElement))
                    {
                        if (validElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new InvalidOperationException($"coordinate.point3D.cloudInvalid: pointsJson[{index}].valid must be boolean.");
                        valid = validElement.GetBoolean();
                    }
                    double? quality = OptionalPointNumber(item, "depthQuality", index);
                    if (quality is { } q && (q < 0 || q > 1)) throw new InvalidOperationException($"coordinate.point3D.cloudInvalid: pointsJson[{index}].depthQuality must be within [0,1].");
                    double? confidence = OptionalPointNumber(item, "confidence", index);
                    if (confidence is { } c && (c <= 0 || c > 1)) throw new InvalidOperationException($"coordinate.point3D.cloudInvalid: pointsJson[{index}].confidence must be within (0,1].");
                    result.Add((x, y, z, valid, quality, confidence));
                }
                else throw new InvalidOperationException($"coordinate.point3D.cloudInvalid: pointsJson[{index}] must be [x,y,z] or an object.");
                index++;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"coordinate.point3D.cloudInvalid: pointsJson is not valid JSON: {ex.Message}", ex);
        }
        catch (InvalidOperationException ex) when (!ex.Message.Contains("cloudInvalid", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"coordinate.point3D.cloudInvalid: {ex.Message}", ex);
        }
        return result;
    }

    private static double RequirePointNumber(JsonElement item, string name, int index)
    {
        var value = OptionalPointNumber(item, name, index);
        if (value is null) throw new InvalidOperationException($"coordinate.point3D.cloudInvalid: pointsJson[{index}] requires finite '{name}'.");
        return value.Value;
    }

    private static double? OptionalPointNumber(JsonElement item, string name, int index)
    {
        if (!item.TryGetProperty(name, out var element)) return null;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value) || !double.IsFinite(value) || Math.Abs(value) > 1e9)
            throw new InvalidOperationException($"coordinate.point3D.cloudInvalid: pointsJson[{index}].{name} must be a finite number within +/-1e9.");
        return value;
    }

    private string BuildDiagnostics(NodeExecutionContext context, NodeDefinition node, string inputFrame, string inputUnit,
        string frame, string unit, string frameValidation, string handedness, double x, double y, double z,
        double magnitude, double xyMagnitude, double azimuthDeg, bool azimuthDefined, double elevationDeg, bool isOrigin,
        VisionCoordinatePoint3D point, bool valid, bool depthValid, double? depthQuality, double? confidence,
        bool covarianceKnown, string covarianceJson, ChainPlan chain, DateTimeOffset? timestamp, string depthPolicy,
        bool allowNegativeZ, double minZ, double maxZ, int sentinelCount, bool covarianceProvided)
    {
        return CoordinateValidation.Diagnostics(Type,
            ("x", x), ("y", y), ("z", z), ("magnitude", magnitude), ("xyMagnitude", xyMagnitude),
            ("azimuthDeg", azimuthDeg), ("elevationDeg", elevationDeg), ("isOrigin", isOrigin),
            ("frame", frame), ("unit", unit), ("frameValidation", frameValidation), ("handedness", handedness),
            ("azimuthDefined", azimuthDefined), ("inputFrame", inputFrame), ("inputUnit", inputUnit),
            ("timestamp", point.Timestamp?.ToString("o") ?? ""), ("valid", valid), ("depthValid", depthValid),
            ("depthQuality", depthQuality ?? -1), ("confidence", confidence ?? -1),
            ("depthPolicy", depthPolicy), ("allowNegativeZ", allowNegativeZ), ("minZ", minZ), ("maxZ", maxZ),
            ("invalidDepthSentinels", sentinelCount), ("covarianceProvided", covarianceProvided),
            ("covarianceKnown", covarianceKnown), ("covarianceJson", covarianceJson),
            ("sigmaX", point.Uncertainty?.SigmaX ?? 0), ("sigmaY", point.Uncertainty?.SigmaY ?? 0), ("sigmaZ", point.Uncertainty?.SigmaZ ?? 0),
            ("chainApplied", chain.Applied), ("chainStepCount", chain.StepCount), ("transformPath", string.Join(" -> ", chain.Frames)),
            ("chainResidual", chain.Residual), ("chainConvention", "row-major 4x4; column vectors; rigid right-handed; covariance C' = R C R^T"),
            ("azimuthConvention", "atan2(Y,X), +X=0, CCW positive, (-180,180]; 0 when XY projection is zero"),
            ("elevationConvention", "atan2(Z,hypot(X,Y)), [-90,90]"),
            ("frameContractDefined", frameContractDefined(node)),
            ("sources", CoordinateLiteral.Sources(context, "x", "y", "z", "valid", "confidence", "depthQuality", "pointsJson", "transformChainJson", "covarianceJson")));
    }

    private static bool frameContractDefined(NodeDefinition node) => node.GetString("frameContractJson", "").Trim().Length > 0;
}
