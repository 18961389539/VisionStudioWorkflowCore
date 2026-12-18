using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

public sealed record NodeParameterDiff(
    string Parameter,
    string ChangeKind,
    string? BeforeJson,
    string? AfterJson,
    string? Reason = null);

public sealed record NodeConfigSnapshot(
    string NodeId,
    string BeforeType,
    int? BeforeSchemaVersion,
    IReadOnlyDictionary<string, JsonElement> BeforeParameters,
    string AfterType,
    int AfterSchemaVersion,
    IReadOnlyDictionary<string, JsonElement> AfterParameters,
    string? MigrationRuleId,
    IReadOnlyList<NodeParameterDiff> ParameterChanges,
    IReadOnlyList<string> PortChanges,
    IReadOnlyList<string> Advisories);

public sealed record MigrationBlockingReason(
    string Code,
    string Severity,
    string DocumentId,
    string? NodeId,
    string? NodeType,
    string Message,
    string Remediation);

public sealed record WorkflowContractMigrationResult(
    string DocumentId,
    bool Compatible,
    bool NeedsMigration,
    bool Blocked,
    WorkflowDefinition MigratedWorkflow,
    IReadOnlyList<NodeConfigSnapshot> NodeSnapshots,
    IReadOnlyList<MigrationBlockingReason> BlockingReasons,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 节点契约迁移与阻断评估引擎（2026-12-18）。
///
/// 统一收口「类型合并/拆分（<see cref="NodeTypeMigration"/>）+ 参数级契约迁移 + 端口版本/连线兼容校验 +
/// 前后配置快照 + 无法迁移时的明确阻断原因」，供升级前兼容报告、批量契约迁移与现场核对清单复用。
/// </summary>
public static class NodeContractMigrator
{
    private static readonly IReadOnlyDictionary<string, NodeCatalogItem> BuiltInMap =
        BuiltInNodeCatalog.Items.ToDictionary(x => x.Type, StringComparer.OrdinalIgnoreCase);

    public static WorkflowContractMigrationResult Migrate(
        string documentId,
        WorkflowDefinition workflow,
        IReadOnlyDictionary<string, NodeCatalogItem>? catalogByType = null,
        string currentRuntimeVersion = NodeContractCatalog.CurrentRuntimeVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(workflow);
        var catalog = catalogByType ?? BuiltInMap;

        var blocking = new List<MigrationBlockingReason>();
        var warnings = new List<string>();
        var snapshots = new List<NodeConfigSnapshot>();

        if (workflow.SchemaVersion > WorkflowDocumentSchema.CurrentVersion)
        {
            blocking.Add(new MigrationBlockingReason(
                Code: "NEWER_DOCUMENT_SCHEMA",
                Severity: "Blocking",
                DocumentId: documentId,
                NodeId: null,
                NodeType: null,
                Message: $"Workflow document schema v{workflow.SchemaVersion} is newer than host supported v{WorkflowDocumentSchema.CurrentVersion}.",
                Remediation: "Upgrade the VisionStudio runtime to at least the version that authored this workflow before editing or migrating."));
            return new WorkflowContractMigrationResult(
                documentId, Compatible: false, NeedsMigration: false, Blocked: true,
                workflow, snapshots, blocking, warnings);
        }

        var migratedNodes = new List<NodeDefinition>(workflow.Nodes.Count);
        var legacyTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var targetTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nodePortChanges = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in workflow.Nodes)
        {
            var beforeParams = CloneParameters(node.Parameters);
            var working = node;
            string? ruleId = null;
            var advisories = new List<string>();

            if (!CheckLegacySelectorBlockers(documentId, node, blocking))
            {
                migratedNodes.Add(node);
                targetTypes[node.Id] = node.Type;
                continue;
            }

            if (NodeTypeMigration.TryMigrate(node, out var typeMigrated))
            {
                legacyTypes[node.Id] = node.Type;
                working = typeMigrated;
                ruleId = $"{node.Type}->{typeMigrated.Type}";
            }

            if (!catalog.TryGetValue(working.Type, out var item))
            {
                blocking.Add(new MigrationBlockingReason(
                    Code: "UNKNOWN_NODE_TYPE",
                    Severity: "Blocking",
                    DocumentId: documentId,
                    NodeId: node.Id,
                    NodeType: working.Type,
                    Message: $"Node '{node.Id}' references unknown or unloaded node type '{working.Type}'.",
                    Remediation: "Install/enable the plugin package providing this node type, or replace the node in the workflow editor."));
                migratedNodes.Add(node);
                targetTypes[node.Id] = node.Type;
                continue;
            }

            var contract = NodeContractCatalog.Resolve(item);
            if (node.SchemaVersion is { } nodeSchema && nodeSchema > contract.SchemaVersion)
            {
                blocking.Add(new MigrationBlockingReason(
                    Code: "NEWER_NODE_SCHEMA_VERSION",
                    Severity: "Blocking",
                    DocumentId: documentId,
                    NodeId: node.Id,
                    NodeType: working.Type,
                    Message: $"Node '{node.Id}' ({working.Type}) uses contract schemaVersion {nodeSchema}, newer than runtime contract v{contract.SchemaVersion}.",
                    Remediation: "Upgrade VisionStudio or the owning plugin package before loading or migrating this recipe."));
                migratedNodes.Add(node);
                targetTypes[node.Id] = working.Type;
                continue;
            }

            if (NodeContractCatalog.CompareRuntimeVersion(currentRuntimeVersion, contract.MinRuntimeVersion) < 0)
            {
                blocking.Add(new MigrationBlockingReason(
                    Code: "MIN_RUNTIME_VERSION_NOT_MET",
                    Severity: "Blocking",
                    DocumentId: documentId,
                    NodeId: node.Id,
                    NodeType: working.Type,
                    Message: $"Node '{node.Id}' ({working.Type}) requires runtime >= {contract.MinRuntimeVersion}, current runtime is {currentRuntimeVersion}.",
                    Remediation: $"Upgrade host runtime to at least {contract.MinRuntimeVersion}."));
                migratedNodes.Add(node);
                targetTypes[node.Id] = working.Type;
                continue;
            }

            var workingParams = CloneParameters(working.Parameters);
            var paramRule = ApplyParameterContractMigration(documentId, working, contract, workingParams, blocking, advisories);
            ruleId ??= paramRule;
            if (paramRule is not null && ruleId != paramRule) ruleId = $"{ruleId}+{paramRule}";

            AppendContractAdvisories(contract, advisories);

            var updatedNode = working with
            {
                Parameters = workingParams,
                SchemaVersion = contract.SchemaVersion
            };
            migratedNodes.Add(updatedNode);
            targetTypes[node.Id] = updatedNode.Type;

            var paramDiffs = ComputeParameterDiffs(beforeParams, workingParams, ruleId);
            var schemaChanged = !string.Equals(node.Type, updatedNode.Type, StringComparison.OrdinalIgnoreCase)
                || node.SchemaVersion != updatedNode.SchemaVersion
                || paramDiffs.Count > 0;

            if (schemaChanged)
            {
                snapshots.Add(new NodeConfigSnapshot(
                    NodeId: node.Id,
                    BeforeType: node.Type,
                    BeforeSchemaVersion: node.SchemaVersion,
                    BeforeParameters: beforeParams,
                    AfterType: updatedNode.Type,
                    AfterSchemaVersion: contract.SchemaVersion,
                    AfterParameters: CloneParameters(workingParams),
                    MigrationRuleId: ruleId ?? contract.ParameterMigration,
                    ParameterChanges: paramDiffs,
                    PortChanges: [],
                    Advisories: advisories));
            }
            else if (contract.PlatformVariance?.HasVariance == true)
            {
                warnings.Add($"Node '{node.Id}' ({updatedNode.Type}): {contract.PlatformVariance.Summary}");
            }
        }

        var migratedEdges = MigrateAndValidateEdges(
            documentId, workflow, migratedNodes, legacyTypes, targetTypes, catalog, nodePortChanges, blocking, warnings);

        if (nodePortChanges.Count > 0)
        {
            for (var i = 0; i < snapshots.Count; i++)
            {
                if (nodePortChanges.TryGetValue(snapshots[i].NodeId, out var changes) && changes.Count > 0)
                    snapshots[i] = snapshots[i] with { PortChanges = changes };
            }
        }

        var hasBlocking = blocking.Any(b => string.Equals(b.Severity, "Blocking", StringComparison.OrdinalIgnoreCase));
        var needsMigration = snapshots.Count > 0 || nodePortChanges.Count > 0;
        var resultWorkflow = hasBlocking || !needsMigration
            ? workflow
            : workflow with { Nodes = migratedNodes, Edges = migratedEdges };

        return new WorkflowContractMigrationResult(
            DocumentId: documentId,
            Compatible: !hasBlocking,
            NeedsMigration: needsMigration,
            Blocked: hasBlocking,
            MigratedWorkflow: resultWorkflow,
            NodeSnapshots: snapshots,
            BlockingReasons: blocking,
            Warnings: warnings.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static bool CheckLegacySelectorBlockers(
        string documentId,
        NodeDefinition node,
        List<MigrationBlockingReason> blocking)
    {
        if (string.IsNullOrWhiteSpace(node.Type))
        {
            blocking.Add(new MigrationBlockingReason(
                "MISSING_NODE_TYPE", "Blocking", documentId, node.Id, null,
                $"Node '{node.Id}' has an empty node type.",
                "Restore or replace the corrupted node definition."));
            return false;
        }

        var parameters = node.Parameters;
        if (node.Type.Equals("image.grayscale", StringComparison.OrdinalIgnoreCase) && parameters is not null
            && parameters.TryGetValue("mode", out var gsMode))
        {
            var valid = gsMode.ValueKind == JsonValueKind.String && gsMode.GetString()?.Trim().ToLowerInvariant() is
                "luminance" or "bt601" or "gray" or "average" or "mean" or "max";
            if (!valid)
            {
                blocking.Add(new MigrationBlockingReason(
                    "UNSUPPORTED_SELECTOR", "Blocking", documentId, node.Id, node.Type,
                    $"Node '{node.Id}' (image.grayscale) has unsupported mode '{gsMode.GetRawText()}', cannot remap to image.channel.",
                    "Set mode to luminance, bt601, gray, average, mean, or max, or replace with image.channel."));
                return false;
            }
        }

        if (node.Type.Equals("jlvision.dxf", StringComparison.OrdinalIgnoreCase) && parameters is not null
            && parameters.TryGetValue("operator", out var dxfOp))
        {
            var valid = dxfOp.ValueKind == JsonValueKind.String
                && dxfOp.GetString()?.Trim().ToLowerInvariant() is "read" or "write" or "";
            if (!valid)
            {
                blocking.Add(new MigrationBlockingReason(
                    "UNSUPPORTED_SELECTOR", "Blocking", documentId, node.Id, node.Type,
                    $"Node '{node.Id}' (jlvision.dxf) has unsupported operator '{dxfOp.GetRawText()}', cannot determine dxfImport vs dxfExport.",
                    "Specify operator as 'read' or 'write', or replace with jlvision.dxfImport / jlvision.dxfExport."));
                return false;
            }
        }

        if (node.Type.Equals("jlvision.worldPlane", StringComparison.OrdinalIgnoreCase) && parameters is not null
            && parameters.TryGetValue("operator", out var wpOp))
        {
            var valid = wpOp.ValueKind == JsonValueKind.String
                && wpOp.GetString()?.Trim().ToLowerInvariant() is "image" or "map" or "applymap" or "contour" or "";
            if (!valid)
            {
                blocking.Add(new MigrationBlockingReason(
                    "UNSUPPORTED_SELECTOR", "Blocking", documentId, node.Id, node.Type,
                    $"Node '{node.Id}' (jlvision.worldPlane) has unsupported operator '{wpOp.GetRawText()}'.",
                    "Specify operator as image, map, applyMap, or contour, or replace with the target worldPlane node."));
                return false;
            }
        }

        if (node.Type.Equals("text.regex", StringComparison.OrdinalIgnoreCase) && parameters is not null
            && parameters.TryGetValue("pattern", out var pattern)
            && (pattern.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pattern.GetString())))
        {
            blocking.Add(new MigrationBlockingReason(
                "AMBIGUOUS_PARAMETER_MIGRATION", "Blocking", documentId, node.Id, node.Type,
                $"Node '{node.Id}' (text.regex) has an empty regex pattern; legacy execution rejected empty patterns while text.validate allows them.",
                "Provide a non-empty regex pattern or switch explicitly to text.validate."));
            return false;
        }

        return true;
    }

    private static string? ApplyParameterContractMigration(
        string documentId,
        NodeDefinition node,
        NodeContractMetadata contract,
        Dictionary<string, JsonElement> parameters,
        List<MigrationBlockingReason> blocking,
        List<string> advisories)
    {
        var type = node.Type;
        string? applied = null;

        if (type.Equals("measure.caliper", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("refine") && parameters.ContainsKey("edgeThreshold"))
            {
                parameters["refine"] = JsonSerializer.SerializeToElement("none");
                applied = contract.ParameterMigration ?? "measure.caliper.v2-to-v3";
                advisories.Add("Preserved refine='none' for legacy measure.caliper node with explicit edgeThreshold.");
            }
        }
        else if (type.Equals("match.shape", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("modelMode") && !parameters.ContainsKey("trainedModelData"))
            {
                parameters["modelMode"] = JsonSerializer.SerializeToElement("legacy");
                applied = contract.ParameterMigration ?? "match.shape.v2-to-v3";
            }
            if (!parameters.ContainsKey("trainingAngleRangeDeg")
                && parameters.TryGetValue("trainedModelConfig", out var cfg)
                && cfg.ValueKind == JsonValueKind.String
                && cfg.GetString() is { } cfgText
                && (cfgText.StartsWith("shape-v1|", StringComparison.Ordinal) || cfgText.StartsWith("shape-v2|", StringComparison.Ordinal)))
            {
                var angle = parameters.TryGetValue("angleRangeDeg", out var angleEl) && angleEl.ValueKind == JsonValueKind.Number
                    ? angleEl.GetDouble()
                    : 180d;
                parameters["trainingAngleRangeDeg"] = JsonSerializer.SerializeToElement(angle);
                applied = contract.ParameterMigration ?? "match.shape.v2-to-v3";
            }
        }
        else if (type.Equals("image.morphology", StringComparison.OrdinalIgnoreCase))
        {
            if (TryGetString(parameters, "inputMode", out var mode) && string.Equals(mode, "gray", StringComparison.OrdinalIgnoreCase))
            {
                parameters["inputMode"] = JsonSerializer.SerializeToElement("auto");
                applied = "image.morphology.v1-to-v2";
            }
            var op = TryGetString(parameters, "operation", out var opVal) ? opVal.ToLowerInvariant() : "open";
            var isGray = op is "whitetophat" or "blackbottomhat" or "gradient";
            if (parameters.TryGetValue("kernelSize", out var legacyKernel))
            {
                if (!isGray && legacyKernel.ValueKind == JsonValueKind.Number)
                {
                    var k = legacyKernel.GetDouble();
                    if ((TryGetNumber(parameters, "kernelWidth", out var kw) && Math.Abs(kw - k) > 1e-6)
                        || (TryGetNumber(parameters, "kernelHeight", out var kh) && Math.Abs(kh - k) > 1e-6))
                    {
                        blocking.Add(new MigrationBlockingReason(
                            "AMBIGUOUS_PARAMETER_MIGRATION", "Blocking", documentId, node.Id, type,
                            $"Node '{node.Id}' (image.morphology) defines both legacy kernelSize={k} and conflicting kernelWidth/kernelHeight.",
                            "Remove obsolete kernelSize or align kernelWidth/kernelHeight before migrating."));
                        return null;
                    }
                    parameters["kernelWidth"] = JsonSerializer.SerializeToElement(k);
                    parameters["kernelHeight"] = JsonSerializer.SerializeToElement(k);
                }
                else if (isGray)
                {
                    parameters.TryAdd("kernelWidth", JsonSerializer.SerializeToElement(15));
                    parameters.TryAdd("kernelHeight", JsonSerializer.SerializeToElement(15));
                }
                parameters.Remove("kernelSize");
                applied = "image.morphology.v1-to-v2";
            }
        }
        else if (type.Equals("measure.caliperCircle", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("samplingMode") && parameters.ContainsKey("angleStepDeg"))
            {
                parameters["samplingMode"] = JsonSerializer.SerializeToElement("step");
                applied = "measure.caliperCircle.v1-to-v2";
            }
            if (!parameters.ContainsKey("maxFitOutliers"))
            {
                parameters["maxFitOutliers"] = JsonSerializer.SerializeToElement(0);
                applied = "measure.caliperCircle.v1-to-v2";
            }
        }
        else if (type.Equals("measure.caliperLine", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("maxFitOutliers"))
            {
                parameters["maxFitOutliers"] = JsonSerializer.SerializeToElement(0);
                applied = "measure.caliperLine.v1-to-v2";
            }
        }
        else if (type.Equals("measure.contourThickness", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("thicknessMethod") && TryGetString(parameters, "measurementMode", out var mm))
            {
                parameters["thicknessMethod"] = JsonSerializer.SerializeToElement(
                    mm.Equals("innernormal", StringComparison.OrdinalIgnoreCase) ? "normal" : "minimumDistance");
                applied = "measure.contourThickness.v1-to-v2";
            }
        }
        else if (type.Equals("measure.regionIntensity", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("emptyPolicy") && parameters.TryGetValue("requireNonEmpty", out var req))
            {
                var isTrue = (req.ValueKind == JsonValueKind.True)
                    || (req.ValueKind == JsonValueKind.String && string.Equals(req.GetString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase));
                parameters["emptyPolicy"] = JsonSerializer.SerializeToElement(isTrue ? "fail" : "zeros");
                parameters.Remove("requireNonEmpty");
                applied = "measure.regionIntensity.v1-to-v2";
            }
        }
        else if (type.Equals("image.difference", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("mode") && parameters.TryGetValue("diffMode", out var diffMode))
            {
                parameters["mode"] = diffMode.Clone();
                parameters.Remove("diffMode");
                applied = "image.difference.v1-to-v2";
            }
        }
        else if (type.Equals("image.undistort", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("sizeMapping"))
            {
                parameters["sizeMapping"] = JsonSerializer.SerializeToElement("scale");
                applied = "image.undistort.v1-to-v2";
            }
        }
        else if (type.Equals("image.fuse", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("alignmentPolicy"))
            {
                parameters["alignmentPolicy"] = JsonSerializer.SerializeToElement("legacy");
                applied = "image.fuse.v1-to-v2";
            }
        }
        else if (type.Equals("recognition.barcodeQuality", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("decodePolicy"))
            {
                parameters["decodePolicy"] = JsonSerializer.SerializeToElement("legacy");
                applied = "recognition.barcodeQuality.v1-to-v2";
            }
        }
        else if (type.Equals("output.saveImage", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("namingMode"))
            {
                parameters["namingMode"] = JsonSerializer.SerializeToElement("fixed");
                applied = "output.saveImage.v1-to-v2";
            }
            if (!parameters.ContainsKey("conflictPolicy") && parameters.TryGetValue("overwrite", out var ow))
            {
                parameters["conflictPolicy"] = JsonSerializer.SerializeToElement(ow.ValueKind == JsonValueKind.True ? "overwrite" : "fail");
                parameters.Remove("overwrite");
                applied = "output.saveImage.v1-to-v2";
            }
        }
        else if (type.Equals("output.exportResult", StringComparison.OrdinalIgnoreCase))
        {
            if (parameters.TryGetValue("overwrite", out var ow))
            {
                parameters.TryAdd("conflictPolicy", JsonSerializer.SerializeToElement(ow.ValueKind == JsonValueKind.True ? "overwrite" : "fail"));
                parameters.Remove("overwrite");
                applied = "output.exportResult.v1-to-v2";
            }
        }
        else if (type.Equals("output.httpRequest", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("retries") && TryGetString(parameters, "retryPolicy", out var policy))
            {
                var retries = policy.ToLowerInvariant() switch { "backoff" => 2, "once" => 1, _ => 0 };
                parameters["retries"] = JsonSerializer.SerializeToElement(retries);
                parameters.Remove("retryPolicy");
                applied = "output.httpRequest.v1-to-v2";
            }
        }
        else if (type.Equals("measure.metrology", StringComparison.OrdinalIgnoreCase))
        {
            if (parameters.Remove("debugImagePreviewOnly"))
                applied = "measure.metrology.v1-to-v2";
        }
        else if (type.Equals("image.crop", StringComparison.OrdinalIgnoreCase))
        {
            if (!parameters.ContainsKey("roi")
                && parameters.ContainsKey("x") && parameters.ContainsKey("y")
                && parameters.ContainsKey("width") && parameters.ContainsKey("height"))
            {
                if (!TryGetNumber(parameters, "x", out var x) || !TryGetNumber(parameters, "y", out var y)
                    || !TryGetNumber(parameters, "width", out var w) || !TryGetNumber(parameters, "height", out var h)
                    || !double.IsFinite(x) || !double.IsFinite(y) || w <= 0 || h <= 0)
                {
                    blocking.Add(new MigrationBlockingReason(
                        "AMBIGUOUS_PARAMETER_MIGRATION", "Blocking", documentId, node.Id, type,
                        $"Node '{node.Id}' (image.crop) has invalid legacy crop dimensions (x/y/width/height); cannot construct valid Rectangle ROI.",
                        "Fix crop x/y/width/height to positive finite dimensions before migrating."));
                    return null;
                }
                parameters["roi"] = JsonSerializer.SerializeToElement(new { type = "Rectangle", x, y, width = w, height = h });
                applied = "image.crop.v1-to-v2";
            }
        }

        return applied;
    }

    private static IReadOnlyList<EdgeDefinition> MigrateAndValidateEdges(
        string documentId,
        WorkflowDefinition workflow,
        List<NodeDefinition> migratedNodes,
        Dictionary<string, string> legacyTypes,
        Dictionary<string, string> targetTypes,
        IReadOnlyDictionary<string, NodeCatalogItem> catalog,
        Dictionary<string, List<string>> nodePortChanges,
        List<MigrationBlockingReason> blocking,
        List<string> warnings)
    {
        var normalized = NodeTypeMigration.Normalize(workflow with { Nodes = workflow.Nodes }, recordTelemetry: false);
        var byId = migratedNodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        void RecordPortChange(string nodeId, string note)
        {
            if (!nodePortChanges.TryGetValue(nodeId, out var list))
            {
                list = [];
                nodePortChanges[nodeId] = list;
            }
            if (!list.Contains(note, StringComparer.Ordinal)) list.Add(note);
        }

        // 检测被 NodeTypeMigration 剪除或改名的边，并在原边无法自动映射时阻断。
        var normalizedById = normalized.Edges.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var oldEdge in workflow.Edges)
        {
            if (!byId.ContainsKey(oldEdge.SourceNodeId) || !byId.ContainsKey(oldEdge.TargetNodeId))
            {
                blocking.Add(new MigrationBlockingReason(
                    "INCOMPATIBLE_PORT_WIRING", "Blocking", documentId, oldEdge.TargetNodeId,
                    targetTypes.GetValueOrDefault(oldEdge.TargetNodeId),
                    $"Edge '{oldEdge.Id}' ({oldEdge.SourceNodeId}.{oldEdge.SourcePort} -> {oldEdge.TargetNodeId}.{oldEdge.TargetPort}) references a missing node.",
                    "Remove the dangling edge in the workflow editor."));
                continue;
            }

            if (normalizedById.TryGetValue(oldEdge.Id, out var newEdge))
            {
                if (!string.Equals(oldEdge.SourcePort, newEdge.SourcePort, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(oldEdge.TargetPort, newEdge.TargetPort, StringComparison.OrdinalIgnoreCase))
                {
                    RecordPortChange(newEdge.TargetNodeId,
                        $"Rewired {oldEdge.SourceNodeId}.{oldEdge.SourcePort} -> {newEdge.TargetNodeId}.{newEdge.TargetPort} (was {oldEdge.TargetPort})");
                }
            }
            else
            {
                if (targetTypes.TryGetValue(oldEdge.TargetNodeId, out var tt)
                    && tt.Equals("jlvision.worldPlaneApply", StringComparison.OrdinalIgnoreCase)
                    && oldEdge.TargetPort.ToLowerInvariant() is "maprows" or "mapcolumns" or "mapinfo"
                    && !(targetTypes.TryGetValue(oldEdge.SourceNodeId, out var st) && st.Equals("jlvision.worldPlaneMap", StringComparison.OrdinalIgnoreCase)))
                {
                    blocking.Add(new MigrationBlockingReason(
                        "INCOMPATIBLE_PORT_WIRING", "Blocking", documentId, oldEdge.TargetNodeId, tt,
                        $"Edge '{oldEdge.Id}' wires legacy map port '{oldEdge.TargetPort}' from non-worldPlaneMap node '{oldEdge.SourceNodeId}'.",
                        "Rewire mapRef from a jlvision.worldPlaneMap node manually."));
                }
                else
                {
                    RecordPortChange(oldEdge.TargetNodeId,
                        $"Pruned removed legacy port edge {oldEdge.SourceNodeId}.{oldEdge.SourcePort} -> {oldEdge.TargetNodeId}.{oldEdge.TargetPort}");
                }
            }
        }

        // 校验迁移后所有剩余边的端口是否存在及 measure.caliperCircle 双重变换冲突。
        foreach (var edge in normalized.Edges)
        {
            if (!byId.TryGetValue(edge.SourceNodeId, out var src) || !byId.TryGetValue(edge.TargetNodeId, out var dst))
                continue;
            if (!catalog.TryGetValue(src.Type, out var srcCat) || !catalog.TryGetValue(dst.Type, out var dstCat))
                continue;

            var srcPort = srcCat.Outputs.FirstOrDefault(p => p.Name.Equals(edge.SourcePort, StringComparison.OrdinalIgnoreCase));
            var dstPort = dstCat.Inputs.FirstOrDefault(p => p.Name.Equals(edge.TargetPort, StringComparison.OrdinalIgnoreCase));
            if (srcPort is null || dstPort is null)
            {
                blocking.Add(new MigrationBlockingReason(
                    "INCOMPATIBLE_PORT_WIRING", "Blocking", documentId,
                    dstPort is null ? dst.Id : src.Id,
                    dstPort is null ? dst.Type : src.Type,
                    $"Edge '{edge.Id}' connects {(srcPort is null ? $"missing output '{src.Id}.{edge.SourcePort}'" : $"{src.Id}.{edge.SourcePort}")} to {(dstPort is null ? $"missing input '{dst.Id}.{edge.TargetPort}'" : $"{dst.Id}.{edge.TargetPort}")}.",
                    "Rewire the edge to valid input/output ports for the new node contract version."));
            }
        }

        foreach (var circle in migratedNodes.Where(n => n.Type.Equals("measure.caliperCircle", StringComparison.OrdinalIgnoreCase)))
        {
            var cEdge = normalized.Edges.FirstOrDefault(e => e.TargetNodeId.Equals(circle.Id, StringComparison.OrdinalIgnoreCase) && e.TargetPort.Equals("circle", StringComparison.OrdinalIgnoreCase));
            var tEdge = normalized.Edges.FirstOrDefault(e => e.TargetNodeId.Equals(circle.Id, StringComparison.OrdinalIgnoreCase) && e.TargetPort.Equals("transform", StringComparison.OrdinalIgnoreCase));
            if (cEdge is not null && tEdge is not null
                && cEdge.SourceNodeId.Equals(tEdge.SourceNodeId, StringComparison.OrdinalIgnoreCase)
                && byId.TryGetValue(cEdge.SourceNodeId, out var roiNode)
                && roiNode.Type.Equals("roi.transform", StringComparison.OrdinalIgnoreCase))
            {
                blocking.Add(new MigrationBlockingReason(
                    "INCOMPATIBLE_PORT_WIRING", "Blocking", documentId, circle.Id, circle.Type,
                    $"Node '{circle.Id}' receives both corrected 'circle' and 'transform' from roi.transform '{roiNode.Id}', which would shift coordinates twice.",
                    "Disconnect the redundant 'transform' input on measure.caliperCircle."));
            }
        }

        if (legacyTypes.Count > 0 && warnings.Count == 0)
            warnings.Add($"Rewrote {legacyTypes.Count} legacy node type(s) to canonical catalog types.");

        return normalized.Edges;
    }

    private static void AppendContractAdvisories(NodeContractMetadata contract, List<string> advisories)
    {
        if (contract.UnitChanges is { Count: > 0 })
            foreach (var u in contract.UnitChanges)
                advisories.Add($"Unit change [{u.Target}]: {u.FromUnit} -> {u.ToUnit}");
        if (contract.CoordinateSystemChanges is { Count: > 0 })
            foreach (var c in contract.CoordinateSystemChanges)
                advisories.Add($"Coordinate change [{c.Scope}]: {c.FromFrame} -> {c.ToFrame}");
        if (contract.AlgorithmBackendChanges is { Count: > 0 })
            foreach (var b in contract.AlgorithmBackendChanges)
                advisories.Add($"Backend change: {b.FromBackend} -> {b.ToBackend}");
        if (contract.PlatformVariance?.HasVariance == true)
            advisories.Add($"Windows/Linux variance: {contract.PlatformVariance.Summary}");
    }

    private static IReadOnlyList<NodeParameterDiff> ComputeParameterDiffs(
        Dictionary<string, JsonElement> before,
        Dictionary<string, JsonElement> after,
        string? ruleId)
    {
        var diffs = new List<NodeParameterDiff>();
        var keys = before.Keys.Union(after.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var hasBefore = before.TryGetValue(key, out var bv);
            var hasAfter = after.TryGetValue(key, out var av);
            if (!hasBefore && hasAfter)
            {
                diffs.Add(new NodeParameterDiff(key, "added", null, av.GetRawText(), ruleId));
            }
            else if (hasBefore && !hasAfter)
            {
                diffs.Add(new NodeParameterDiff(key, "removed", bv.GetRawText(), null, ruleId));
            }
            else if (hasBefore && hasAfter && !JsonElementEquals(bv, av))
            {
                diffs.Add(new NodeParameterDiff(key, "updated", bv.GetRawText(), av.GetRawText(), ruleId));
            }
        }
        return diffs;
    }

    private static bool JsonElementEquals(JsonElement a, JsonElement b) =>
        string.Equals(a.GetRawText(), b.GetRawText(), StringComparison.Ordinal);

    private static Dictionary<string, JsonElement> CloneParameters(Dictionary<string, JsonElement>? source)
    {
        var copy = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (source is null) return copy;
        foreach (var (key, value) in source)
            copy[key] = value.Clone();
        return copy;
    }

    private static bool TryGetString(IReadOnlyDictionary<string, JsonElement> parameters, string key, out string value)
    {
        if (parameters.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { } s)
        {
            value = s.Trim();
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetNumber(IReadOnlyDictionary<string, JsonElement> parameters, string key, out double value)
    {
        if (parameters.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
            return true;
        value = 0;
        return false;
    }
}
