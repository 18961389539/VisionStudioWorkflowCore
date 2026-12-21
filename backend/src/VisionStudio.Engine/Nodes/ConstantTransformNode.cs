using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class ConstantTransformNode : IVisionNodeExecutor
{
    private const string Kind = "coordinate.transformConstant";

    private sealed record AssetData(
        string SourceFrame, string TargetFrame, string Unit, string InputMode,
        double X, double Y, double AngleDeg, double ScaleX, double ScaleY,
        double[]? Matrix, string AssetId, string Version,
        DateTimeOffset? ValidFrom, DateTimeOffset? ValidUntil, string? Hash);

    public string Type => Kind;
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
        var assetJson = node.GetString("calibrationAssetJson", "").Trim();
        var matrixJsonParam = node.GetString("matrixJson", "").Trim();
        var matrixOrderRaw = node.GetString("matrixOrder", "rowMajor").Trim().ToLowerInvariant();
        var matrixOrder = matrixOrderRaw switch
        {
            "rowmajor" or "row-major" => "rowMajor",
            "columnmajor" or "column-major" => "columnMajor",
            _ => throw new InvalidOperationException("coordinate.transformConstant matrixOrder must be rowMajor or columnMajor.")
        };

        string sourceFrame, targetFrame, unit, inputMode, assetId, version;
        double x, y, angleDeg, scaleX, scaleY;
        double[]? matrixValues = null;
        var residual = 0d;
        DateTimeOffset? validFrom, validUntil;
        string? assetHash = null;
        var assetSource = "inline";

        if (assetJson.Length > 0)
        {
            var asset = ParseAsset(assetJson);
            RejectConflictsWithAsset(node, asset);
            assetSource = "assetJson";
            sourceFrame = asset.SourceFrame;
            targetFrame = asset.TargetFrame;
            unit = asset.Unit;
            inputMode = asset.InputMode;
            x = asset.X; y = asset.Y; angleDeg = asset.AngleDeg; scaleX = asset.ScaleX; scaleY = asset.ScaleY;
            assetId = MergePin("calibrationAsset", node.GetString("calibrationAsset", "").Trim(), asset.AssetId);
            version = MergePin("version", node.GetString("version", "").Trim(), asset.Version);
            validFrom = MergeValidity("validFrom", ParseTimestamp(node.GetString("validFrom", ""), "validFrom"), asset.ValidFrom);
            validUntil = MergeValidity("validUntil", ParseTimestamp(node.GetString("validUntil", ""), "validUntil"), asset.ValidUntil);
            assetHash = asset.Hash;
            if (asset.Matrix is { } assetMatrix)
            {
                matrixValues = assetMatrix;
                var decomposed = DecomposeMatrix(assetMatrix);
                angleDeg = decomposed.AngleDeg; x = decomposed.X; y = decomposed.Y;
                scaleX = decomposed.ScaleX; scaleY = decomposed.ScaleY;
                residual = decomposed.RecompositionResidual;
            }
        }
        else
        {
            if (matrixJsonParam.Length > 0)
            {
                RejectComponentMixupForMatrix(node);
                inputMode = "matrix";
                var parsed = ParseMatrixJson(matrixJsonParam, matrixOrder);
                matrixValues = parsed.Values;
                residual = parsed.HomogeneousResidual;
                var decomposed = DecomposeMatrix(parsed.Values);
                angleDeg = decomposed.AngleDeg; x = decomposed.X; y = decomposed.Y;
                scaleX = decomposed.ScaleX; scaleY = decomposed.ScaleY;
                residual = Math.Max(residual, decomposed.RecompositionResidual);
            }
            else
            {
                if (matrixOrder == "columnMajor")
                    throw new InvalidOperationException("coordinate.transformConstant matrixOrder must be rowMajor when no matrixJson is supplied (columnMajor applies only to matrix input).");
                inputMode = "components";
                x = CoordinateValidation.RequireFinite(node.GetDouble("x", 0), "x");
                y = CoordinateValidation.RequireFinite(node.GetDouble("y", 0), "y");
                angleDeg = CoordinateValidation.RequireFinite(node.GetDouble("angleDeg", 0), "angleDeg");
                scaleX = CoordinateValidation.RequireFinite(node.GetDouble("scaleX", 1), "scaleX");
                scaleY = CoordinateValidation.RequireFinite(node.GetDouble("scaleY", 1), "scaleY");
            }
            sourceFrame = CoordinateValidation.RequireFrame(node.GetString("sourceFrame", "Workpiece"), "sourceFrame");
            targetFrame = CoordinateValidation.RequireFrame(node.GetString("targetFrame", "RobotBase"), "targetFrame");
            unit = CoordinateValidation.RequireUnit(node.GetString("unit", "mm"), "unit", "px", "mm", "cm", "m");
            assetId = node.GetString("calibrationAsset", "").Trim();
            version = node.GetString("version", "").Trim();
            validFrom = ParseTimestamp(node.GetString("validFrom", ""), "validFrom");
            validUntil = ParseTimestamp(node.GetString("validUntil", ""), "validUntil");
        }

        CoordinateValidation.RequireFrame(sourceFrame, "sourceFrame");
        CoordinateValidation.RequireFrame(targetFrame, "targetFrame");
        CoordinateValidation.RequireUnit(unit, "unit", "px", "mm", "cm", "m");
        CoordinateValidation.RequireFrameAndUnitConsistent(sourceFrame, unit, Type + ".source");
        CoordinateValidation.RequireFrameAndUnitConsistent(targetFrame, unit, Type + ".target");
        if (validFrom is { } fromValue && validUntil is { } untilValue && fromValue >= untilValue)
            throw new InvalidOperationException("coordinate.transformConstant validFrom must be earlier than validUntil.");
        var validFromIso = validFrom?.ToString("O") ?? "";
        var validUntilIso = validUntil?.ToString("O") ?? "";
        var now = DateTimeOffset.UtcNow;
        if (validFrom is { } activatesAt && now < activatesAt)
            throw new InvalidOperationException($"coordinate.transformConstant.notYetValid: calibration '{assetId}' version '{version}' becomes valid at {activatesAt:O}.");
        if (validUntil is { } expiresAt && now >= expiresAt)
            throw new InvalidOperationException($"coordinate.transformConstant.expired: calibration '{assetId}' version '{version}' expired at {expiresAt:O}.");
        var validityStatus = validFrom is not null || validUntil is not null ? "valid" : "unbounded";

        CoordinateValidation.RequireMagnitude(x, "x", 1e12);
        CoordinateValidation.RequireMagnitude(y, "y", 1e12);
        CoordinateValidation.RequireMagnitude(angleDeg, "angleDeg", 1e9);
        CoordinateValidation.RequireMagnitude(scaleX, "scaleX", 1e12);
        CoordinateValidation.RequireMagnitude(scaleY, "scaleY", 1e12);
        VisionTransform2D transform;
        if (matrixValues is { } mv)
        {
            transform = new VisionTransform2D(sourceFrame, targetFrame, unit, mv[0], mv[1], mv[2], mv[3], mv[4], mv[5], 0, 0, 1, unit);
        }
        else
        {
            if (Math.Abs(scaleX) < 1e-12 || Math.Abs(scaleY) < 1e-12)
                throw new InvalidOperationException("coordinate.transformConstant rejects a zero scale: a collapsed axis is not an invertible transform.");
            angleDeg = VisionTransform2D.NormalizeAngleDeg(angleDeg);
            var radians = angleDeg * Math.PI / 180;
            var cos = Math.Cos(radians);
            var sin = Math.Sin(radians);
            transform = new VisionTransform2D(sourceFrame, targetFrame, unit,
                cos * scaleX, -sin * scaleY, x,
                sin * scaleX, cos * scaleY, y,
                0, 0, 1, unit);
        }
        var determinant = CoordinateValidation.ValidateTransform(transform, "transformConstant");
        var conditionNumber = CoordinateValidation.ConditionNumber(transform);
        if (!double.IsFinite(conditionNumber) || conditionNumber > 1e12)
            throw new InvalidOperationException($"coordinate.transformConstant condition number {conditionNumber:0.####e0} exceeds 1e12; scale collapses an axis.");

        var matrix6 = new[] { transform.H00, transform.H01, transform.H02, transform.H10, transform.H11, transform.H12 };
        var hashPayload = string.Join("|", "coordinate.transformConstant", "hash-v1", sourceFrame, targetFrame, unit,
            string.Join(",", matrix6.Select(valueItem => valueItem.ToString("R", CultureInfo.InvariantCulture))),
            version, assetId, validFromIso, validUntilIso);
        var transformHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashPayload))).ToLowerInvariant();
        if (!string.IsNullOrEmpty(assetHash) && !string.Equals(assetHash, transformHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformConstant.assetHashMismatch: calibrationAssetJson hash '{assetHash}' does not match recomputed {transformHash}; the asset content was modified.");
        var expectedHash = node.GetString("expectedHash", "").Trim();
        if (expectedHash.Length > 0 && !string.Equals(expectedHash, transformHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformConstant.hashMismatch: published transform hash {transformHash} does not match expectedHash '{expectedHash}'; parameters or asset changed since publish. Re-publish the constant transform or clear expectedHash deliberately.");
        var hashVerified = expectedHash.Length > 0 || !string.IsNullOrEmpty(assetHash);

        var canonicalMatrixJson = JsonSerializer.Serialize(new
        {
            order = "rowMajor",
            rows = 2,
            cols = 3,
            values = matrix6
        });
        var matrix3x3Json = JsonSerializer.Serialize(transform.Matrix);
        var exportJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            kind = Kind,
            inputMode,
            assetId,
            version,
            sourceFrame,
            targetFrame,
            unit,
            x,
            y,
            angleDeg,
            scaleX,
            scaleY,
            matrix = matrix6,
            matrixOrder = "rowMajor",
            validFrom = validFromIso,
            validUntil = validUntilIso,
            hash = transformHash,
            hashAlgorithm = "SHA-256",
            hashCanonicalization = "coordinate.transformConstant|hash-v1|sourceFrame|targetFrame|unit|matrix2x3 row-major R values|version|assetId|validFrom|validUntil (UTC ISO-8601 or empty)"
        });
        var diag = CoordinateValidation.Diagnostics(Type,
            ("x", x), ("y", y), ("angleDeg", angleDeg), ("normalizedAngleDeg", angleDeg), ("angleInterval", "(-180,180]"),
            ("scaleX", scaleX), ("scaleY", scaleY), ("determinant", determinant), ("conditionNumber", conditionNumber),
            ("sourceFrame", sourceFrame), ("targetFrame", targetFrame), ("unit", unit),
            ("unitContract", "same source and target unit; no unit conversion"),
            ("inputMode", inputMode), ("matrixOrder", matrixOrder), ("assetSource", assetSource),
            ("calibrationAsset", assetId), ("version", version),
            ("validFrom", validFromIso), ("validUntil", validUntilIso), ("validityStatus", validityStatus),
            ("transformHash", transformHash), ("hashAlgorithm", "SHA-256"), ("hashVerified", hashVerified),
            ("residual", residual), ("matrix2x3", new[] { new[] { transform.H00, transform.H01, transform.H02 }, new[] { transform.H10, transform.H11, transform.H12 } }),
            ("matrix3x3", transform.Matrix),
            ("convention", "p'=R(angleDeg)*diag(scaleX,scaleY)*p+t; column vectors; row-major; rotation positive CCW; zero-scale rejected; shear is not configurable here (use coordinate.transformAffine)"));
        var warnings = CoordinateWarnings.Collect((determinant < 0, CoordinateWarnings.HandednessChanged),
            (CoordinateValidation.MatrixType(transform) != "rigid", CoordinateWarnings.NonRigidTransform));
        var envelope = new CoordinateEnvelope
        {
            SourceFrame = sourceFrame, TargetFrame = targetFrame, Unit = unit, TransformPath = $"{sourceFrame} -> {targetFrame}",
            ConditionNumber = conditionNumber, Residual = residual, Warnings = warnings
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["transform"] = VisionValue.Transform(transform),
            ["x"] = VisionValue.Double(x), ["y"] = VisionValue.Double(y), ["angleDeg"] = VisionValue.Double(angleDeg),
            ["scaleX"] = VisionValue.Double(scaleX), ["scaleY"] = VisionValue.Double(scaleY),
            ["determinant"] = VisionValue.Double(determinant), ["conditionNumber"] = VisionValue.Double(conditionNumber),
            ["sourceFrame"] = VisionValue.String(sourceFrame), ["targetFrame"] = VisionValue.String(targetFrame),
            ["unit"] = VisionValue.String(unit),
            ["version"] = VisionValue.String(version), ["calibrationAsset"] = VisionValue.String(assetId),
            ["validFrom"] = VisionValue.String(validFromIso), ["validUntil"] = VisionValue.String(validUntilIso),
            ["validityStatus"] = VisionValue.String(validityStatus),
            ["transformHash"] = VisionValue.String(transformHash), ["hashVerified"] = VisionValue.Boolean(hashVerified),
            ["assetSource"] = VisionValue.String(assetSource),
            ["matrixJson"] = VisionValue.String(canonicalMatrixJson), ["matrix3x3Json"] = VisionValue.String(matrix3x3Json),
            ["exportJson"] = VisionValue.String(exportJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>
        {
            ["transform"] = $"{sourceFrame} -> {targetFrame}",
            ["x"] = x, ["y"] = y, ["angleDeg"] = angleDeg, ["scaleX"] = scaleX, ["scaleY"] = scaleY,
            ["determinant"] = determinant, ["unit"] = unit, ["version"] = version, ["calibrationAsset"] = assetId,
            ["validityStatus"] = validityStatus, ["transformHash"] = transformHash, ["assetSource"] = assetSource,
            ["hashVerified"] = hashVerified, ["exportJson"] = exportJson, ["diagnostics"] = diag
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));
    }

    private static void RejectComponentMixupForMatrix(NodeDefinition node)
    {
        if (node.Parameters is not { } parameters) return;
        foreach (var key in new[] { "x", "y", "angleDeg", "scaleX", "scaleY" })
            if (parameters.Keys.Any(existing => existing.Equals(key, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"coordinate.transformConstant.conflictingInputs: matrixJson supplies the transform definition; remove component parameter '{key}' so components and matrix cannot mix.");
    }

    private static void RejectConflictsWithAsset(NodeDefinition node, AssetData asset)
    {
        if (node.Parameters is not { } parameters) return;
        foreach (var key in new[] { "x", "y", "angleDeg", "scaleX", "scaleY", "matrixJson", "matrixOrder" })
            if (parameters.Keys.Any(existing => existing.Equals(key, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"coordinate.transformConstant.conflictingInputs: calibrationAssetJson supplies the transform definition; remove node parameter '{key}' so the asset cannot be silently overridden.");
        foreach (var (key, assetValue) in new[] { ("sourceFrame", asset.SourceFrame), ("targetFrame", asset.TargetFrame), ("unit", asset.Unit) })
        {
            if (!parameters.Keys.Any(existing => existing.Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
            var nodeValue = node.GetString(key, "").Trim();
            if (!nodeValue.Equals(assetValue, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"coordinate.transformConstant.conflictingInputs: node {key} '{nodeValue}' differs from calibrationAssetJson '{assetValue}'; clear it or match the asset.");
        }
    }

    private static string MergePin(string name, string nodeValue, string assetValue)
    {
        if (nodeValue.Length == 0) return assetValue;
        if (assetValue.Length == 0) return nodeValue;
        if (!string.Equals(nodeValue, assetValue, StringComparison.Ordinal))
            throw new InvalidOperationException($"coordinate.transformConstant.assetMismatch: node {name} '{nodeValue}' differs from calibrationAssetJson '{assetValue}'.");
        return nodeValue;
    }

    private static DateTimeOffset? MergeValidity(string name, DateTimeOffset? nodeValue, DateTimeOffset? assetValue)
    {
        if (nodeValue is null) return assetValue;
        if (assetValue is null) return nodeValue;
        if (nodeValue.Value != assetValue.Value)
            throw new InvalidOperationException($"coordinate.transformConstant.assetMismatch: node {name} '{nodeValue:O}' differs from calibrationAssetJson '{assetValue:O}'.");
        return nodeValue;
    }

    private static DateTimeOffset? ParseTimestamp(string text, string name)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        if (!DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            throw new InvalidOperationException($"coordinate.transformConstant {name} must be an ISO-8601 timestamp.");
        return parsed.ToUniversalTime();
    }

    private sealed record MatrixParseResult(double[] Values, double HomogeneousResidual);

    private static MatrixParseResult ParseMatrixJson(string json, string matrixOrder)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ParseMatrixElement(document.RootElement, matrixOrder, detail => new InvalidOperationException($"coordinate.transformConstant.matrixInvalid: {detail}"));
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"coordinate.transformConstant.matrixInvalid: matrixJson is not valid JSON: {ex.Message}", ex);
        }
    }

    private static MatrixParseResult ParseMatrixElement(JsonElement element, string matrixOrder, Func<string, InvalidOperationException> error)
    {
        if (element.ValueKind != JsonValueKind.Array) throw error("matrix must be a flat JSON array of 6 (2x3) or 9 (3x3 homogeneous) numbers; nested arrays are rejected.");
        var values = new List<double>(9);
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var value) || !double.IsFinite(value) || Math.Abs(value) > 1e9)
                throw error("matrix values must be finite numbers within +/-1e9.");
            values.Add(value);
        }
        if (values.Count is not (6 or 9)) throw error($"matrix has {values.Count} values; expected 6 (2x3) or 9 (3x3 homogeneous).");
        if (values.Count == 6)
        {
            var items = values.ToArray();
            return new MatrixParseResult(matrixOrder == "columnMajor"
                ? [items[0], items[2], items[4], items[1], items[3], items[5]]
                : [items[0], items[1], items[2], items[3], items[4], items[5]], 0d);
        }
        var columnMajor = matrixOrder == "columnMajor";
        double Get(int row, int column) => columnMajor ? values[column * 3 + row] : values[row * 3 + column];
        var m20 = Get(2, 0); var m21 = Get(2, 1); var m22 = Get(2, 2);
        var bottomResidual = Math.Max(Math.Abs(m20), Math.Max(Math.Abs(m21), Math.Abs(m22 - 1)));
        if (bottomResidual > 1e-9)
        {
            double Alt(int row, int column) => columnMajor ? values[row * 3 + column] : values[column * 3 + row];
            var altBottom = Math.Max(Math.Abs(Alt(2, 0)), Math.Max(Math.Abs(Alt(2, 1)), Math.Abs(Alt(2, 2) - 1)));
            if (altBottom <= 1e-9)
                throw error($"matrixOrderMismatch: matrixOrder={matrixOrder} leaves homogeneous row [{m20},{m21},{m22}] but the opposite order is homogeneous; set matrixOrder={(columnMajor ? "rowMajor" : "columnMajor")}.");
            throw error($"3x3 matrix must end with homogeneous row [0,0,1] under matrixOrder={matrixOrder}, got [{m20},{m21},{m22}].");
        }
        return new MatrixParseResult(
            [Get(0, 0), Get(0, 1), Get(0, 2), Get(1, 0), Get(1, 1), Get(1, 2)],
            bottomResidual);
    }

    private static (double AngleDeg, double X, double Y, double ScaleX, double ScaleY, double RecompositionResidual) DecomposeMatrix(double[] matrix)
    {
        var a = matrix[0]; var b = matrix[1]; var tx = matrix[2];
        var c = matrix[3]; var d = matrix[4]; var ty = matrix[5];
        var scaleX = double.Hypot(a, c);
        if (!(scaleX > 0) || !double.IsFinite(scaleX))
            throw new InvalidOperationException("coordinate.transformConstant.degenerate: matrix first column is degenerate.");
        var determinant = a * d - b * c;
        var scaleY = determinant / scaleX;
        if (!(Math.Abs(scaleY) > 0) || !double.IsFinite(scaleY))
            throw new InvalidOperationException("coordinate.transformConstant.degenerate: matrix is singular.");
        var cos = a / scaleX;
        var sin = c / scaleX;
        var shear = (cos * b + sin * d) / scaleY;
        if (!double.IsFinite(shear) || Math.Abs(shear) > 1e-9)
            throw new InvalidOperationException(
                $"coordinate.transformConstant.unsupportedMatrix: matrix contains shear={shear:0.######} (x' = x + shear*y); only rotation, axis scaling and translation are supported here; use coordinate.transformAffine for shear or general affine matrices.");
        var recomposedB = cos * shear * scaleY - sin * scaleY;
        var recomposedD = sin * shear * scaleY + cos * scaleY;
        var residual = Math.Max(Math.Abs(recomposedB - b), Math.Abs(recomposedD - d));
        var angleDeg = VisionTransform2D.NormalizeAngleDeg(Math.Atan2(c, a) * 180 / Math.PI);
        return (angleDeg, tx, ty, scaleX, scaleY, residual);
    }

    private static AssetData ParseAsset(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw AssetError("calibrationAssetJson must be a JSON object.");
            if (TryProperty(root, "schemaVersion", out var schema) && (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var schemaVersion) || schemaVersion != 1))
                throw AssetError("calibrationAssetJson schemaVersion must be 1.");
            if (TryProperty(root, "kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
                && !string.Equals(kindElement.GetString(), Kind, StringComparison.Ordinal))
                throw AssetError($"calibrationAssetJson kind '{kindElement.GetString()}' is not {Kind}.");
            var sourceFrame = RequireAssetString(root, "sourceFrame");
            var targetFrame = RequireAssetString(root, "targetFrame");
            var unit = RequireAssetString(root, "unit");
            var modeText = OptionalAssetString(root, "inputMode");
            var inputMode = !string.IsNullOrEmpty(modeText)
                ? modeText.ToLowerInvariant() switch
                {
                    "components" => "components",
                    "matrix" => "matrix",
                    _ => throw AssetError("inputMode must be components or matrix.")
                }
                : TryProperty(root, "matrix", out _) ? "matrix" : "components";
            var assetId = OptionalAssetString(root, "assetId") ?? OptionalAssetString(root, "calibrationAsset") ?? "";
            var version = OptionalAssetString(root, "version") ?? OptionalAssetString(root, "calibrationVersion") ?? "";
            var validFrom = ParseAssetTimestamp(root, "validFrom");
            var validUntil = ParseAssetTimestamp(root, "validUntil");
            var hash = OptionalAssetString(root, "hash");
            double x = 0; double y = 0; double angleDeg = 0; double scaleX = 1; double scaleY = 1;
            double[]? matrix = null;
            if (inputMode == "matrix")
            {
                if (!TryProperty(root, "matrix", out var matrixElement)) throw AssetError("inputMode=matrix requires a matrix array.");
                var orderText = OptionalAssetString(root, "matrixOrder");
                var order = string.IsNullOrEmpty(orderText) ? "rowMajor" : orderText.Trim().ToLowerInvariant() switch
                {
                    "rowmajor" or "row-major" => "rowMajor",
                    "columnmajor" or "column-major" => "columnMajor",
                    _ => throw AssetError("matrixOrder must be rowMajor or columnMajor.")
                };
                matrix = ParseMatrixElement(matrixElement, order, AssetError).Values;
            }
            else
            {
                x = RequireAssetNumber(root, "x");
                y = RequireAssetNumber(root, "y");
                angleDeg = RequireAssetNumber(root, "angleDeg");
                scaleX = OptionalAssetNumber(root, "scaleX") ?? 1;
                scaleY = OptionalAssetNumber(root, "scaleY") ?? 1;
            }
            return new AssetData(sourceFrame, targetFrame, unit, inputMode, x, y, angleDeg, scaleX, scaleY, matrix, assetId, version, validFrom, validUntil, hash);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"coordinate.transformConstant.assetInvalid: calibrationAssetJson is not valid JSON: {ex.Message}", ex);
        }
    }

    private static InvalidOperationException AssetError(string detail) => new($"coordinate.transformConstant.assetInvalid: {detail}");

    private static bool TryProperty(JsonElement root, string name, out JsonElement value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }

    private static string? OptionalAssetString(JsonElement root, string name)
    {
        if (!TryProperty(root, name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw AssetError($"calibrationAssetJson '{name}' must be a string.");
        return value.GetString()?.Trim() ?? "";
    }

    private static string RequireAssetString(JsonElement root, string name)
    {
        var text = OptionalAssetString(root, name);
        if (string.IsNullOrWhiteSpace(text)) throw AssetError($"calibrationAssetJson requires non-empty '{name}'.");
        return text;
    }

    private static double? OptionalAssetNumber(JsonElement root, string name)
    {
        if (!TryProperty(root, name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number) || Math.Abs(number) > 1e9)
            throw AssetError($"calibrationAssetJson '{name}' must be a finite number within +/-1e9.");
        return number;
    }

    private static double RequireAssetNumber(JsonElement root, string name)
        => OptionalAssetNumber(root, name) ?? throw AssetError($"calibrationAssetJson requires number '{name}'.");

    private static DateTimeOffset? ParseAssetTimestamp(JsonElement root, string name)
    {
        var text = OptionalAssetString(root, name);
        if (string.IsNullOrEmpty(text)) return null;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            throw AssetError($"calibrationAssetJson '{name}' must be an ISO-8601 timestamp.");
        return parsed.ToUniversalTime();
    }
}
