using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class FrameTreeNode : IVisionNodeExecutor
{
    private sealed record FrameEdge(
        string SourceFrame, string TargetFrame, string Unit,
        double X, double Y, double AngleDeg,
        string TransformKind, DateTimeOffset? ValidFrom, DateTimeOffset? ValidUntil, int Index);

    public string Type => "coordinate.frameTree";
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
List<FrameEdge> defs;
        var schemaVersion = 1;
        try
        {
            var transformsJson = node.GetString("transformsJson", "[]");
            using var document = JsonDocument.Parse(transformsJson);
            JsonElement array;
            if (document.RootElement.ValueKind == JsonValueKind.Array) array = document.RootElement;
            else if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("schemaVersion", out var version))
            {
                if (!version.TryGetInt32(out schemaVersion) || schemaVersion != 1 || !document.RootElement.TryGetProperty("transforms", out array) || array.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("coordinate.frameTree expects schemaVersion=1 and a transforms array.");
            }
            else throw new InvalidOperationException("coordinate.frameTree expects {schemaVersion:1,transforms:[...]} (legacy bare arrays are accepted).");
            defs = [];
            for (var i = 0; i < array.GetArrayLength(); i++)
            {
                var edge = array[i];
                var location = GetArrayElementLocation(transformsJson, i);
                if (edge.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"transformsJson edge {i}: expected object at line {location.Line}, position {location.Position}.");
                FrameTransformDefinition parsed;
                try { parsed = edge.Deserialize<FrameTransformDefinition>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("null edge"); }
                catch (JsonException ex) { throw new InvalidOperationException($"transformsJson edge {i} ({string.Join(",", edge.EnumerateObject().Select(p => p.Name))}): {ex.Message}; JSON line {ex.LineNumber}, position {ex.BytePositionInLine}.", ex); }
                catch (InvalidOperationException ex) { throw new InvalidOperationException($"transformsJson edge {i}: {ex.Message}", ex); }
                foreach (var field in new[] { "sourceFrame", "targetFrame", "unit", "x", "y", "angleDeg" })
                    if (!edge.TryGetProperty(field, out _)) throw new InvalidOperationException($"transformsJson edge {i}: missing field '{field}' at line {location.Line}, position {location.Position}.");
                var kindText = ReadOptionalString(edge, "transformKind", i) ?? "static";
                var transformKind = kindText.Trim().ToLowerInvariant();
                if (transformKind is not ("static" or "dynamic"))
                    throw new InvalidOperationException($"coordinate.frameTree.invalidTransformKind: edge {i} transformKind '{kindText}' is not supported; allowed: static, dynamic.");
                var validFrom = ParseOptionalUtc(ReadOptionalString(edge, "validFrom", i), $"transformsJson edge {i} validFrom");
                var validUntil = ParseOptionalUtc(ReadOptionalString(edge, "validUntil", i), $"transformsJson edge {i} validUntil");
                if (validFrom is { } from && validUntil is { } until && from > until)
                    throw new InvalidOperationException($"coordinate.frameTree.invalidValidity: edge {i} ({parsed.SourceFrame}->{parsed.TargetFrame}) validFrom {FormatUtc(from)} is later than validUntil {FormatUtc(until)}.");
                defs.Add(new FrameEdge(parsed.SourceFrame, parsed.TargetFrame, parsed.Unit, parsed.X, parsed.Y, parsed.AngleDeg,
                    transformKind, validFrom, validUntil, i));
            }
        }
        catch (JsonException ex) { throw new InvalidOperationException($"coordinate.frameTree transformsJson syntax error at line {ex.LineNumber}, position {ex.BytePositionInLine}: {ex.Message}"); }
        if (defs.Count==0) throw new InvalidOperationException("coordinate.frameTree requires at least one transform in transformsJson.");
        if (defs.Count>256) throw new InvalidOperationException("coordinate.frameTree accepts at most 256 transforms.");
        foreach (var d in defs) { CoordinateValidation.RequireFrame(d.SourceFrame,"transformsJson.sourceFrame"); CoordinateValidation.RequireFrame(d.TargetFrame,"transformsJson.targetFrame"); CoordinateValidation.RequireUnit(d.Unit,"transformsJson.unit","px","mm","cm","m"); CoordinateValidation.RequireFinite(d.X,"transformsJson.x"); CoordinateValidation.RequireFinite(d.Y,"transformsJson.y"); CoordinateValidation.RequireFinite(d.AngleDeg,"transformsJson.angleDeg"); }
        // Duplicate frame name check: case-insensitive frame identity must have one canonical spelling.
        var frameSpellings = new Dictionary<string, List<(string Name, int Edge, string Field)>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < defs.Count; i++)
        {
            foreach (var (name, field) in new[] { (defs[i].SourceFrame, "sourceFrame"), (defs[i].TargetFrame, "targetFrame") })
            {
                if (!frameSpellings.TryGetValue(name, out var variants)) frameSpellings[name] = variants = [];
                if (!variants.Any(v => v.Name.Equals(name, StringComparison.Ordinal))) variants.Add((name, i, field));
            }
        }
        foreach (var group in frameSpellings.Values)
        {
            if (group.Count <= 1) continue;
            throw new InvalidOperationException(
                $"coordinate.frameTree.duplicateFrameName: duplicate coordinate frame name '{group[0].Name}' with different casing: {string.Join(", ", group.Select(v => $"'{v.Name}' (edge {v.Edge} {v.Field})"))}. Frame names are case-insensitive; use one canonical spelling.");
        }
        var edges = new Dictionary<string, FrameEdge>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < defs.Count; i++)
        {
            var d = defs[i]; var key = $"{d.SourceFrame}->{d.TargetFrame}";
            if (edges.TryGetValue(key, out var existing))
            {
                var same = existing.Unit.Equals(d.Unit, StringComparison.OrdinalIgnoreCase)
                    && existing.X.Equals(d.X) && existing.Y.Equals(d.Y)
                    && VisionTransform2D.NormalizeAngleDeg(existing.AngleDeg).Equals(VisionTransform2D.NormalizeAngleDeg(d.AngleDeg))
                    && existing.TransformKind.Equals(d.TransformKind, StringComparison.Ordinal)
                    && existing.ValidFrom == d.ValidFrom && existing.ValidUntil == d.ValidUntil;
                if (!same)
                    throw new InvalidOperationException(
                        $"coordinate.frameTree conflicting duplicate edge {d.SourceFrame}->{d.TargetFrame} at edge {i}; existing transform=({existing.X},{existing.Y},{existing.AngleDeg} {existing.Unit}, kind={existing.TransformKind}, validFrom={FormatUtcOrNull(existing.ValidFrom) ?? "none"}, validUntil={FormatUtcOrNull(existing.ValidUntil) ?? "none"}), incoming=({d.X},{d.Y},{d.AngleDeg} {d.Unit}, kind={d.TransformKind}, validFrom={FormatUtcOrNull(d.ValidFrom) ?? "none"}, validUntil={FormatUtcOrNull(d.ValidUntil) ?? "none"}).");
                continue;
            }
            edges.Add(key, d);
        }
        // Reverse edges must be exact inverses; otherwise path resolution would depend on which edge BFS picks.
        var maxReverseClosureResidual = 0d;
        foreach (var (key, d) in edges)
        {
            var reverseKey = $"{d.TargetFrame}->{d.SourceFrame}";
            if (string.Compare(key, reverseKey, StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (!edges.TryGetValue(reverseKey, out var reverse)) continue;
            if (!d.Unit.Equals(reverse.Unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.frameTree conflicting reverse edges {key} (edge {d.Index}, unit {d.Unit}) and {reverseKey} (edge {reverse.Index}, unit {reverse.Unit}); reverse edges must be inverses and share a unit.");
            var forward = VisionTransform2DMath.Rigid(d.SourceFrame, d.TargetFrame, d.Unit, d.X, d.Y, d.AngleDeg);
            var backward = VisionTransform2DMath.Rigid(reverse.SourceFrame, reverse.TargetFrame, reverse.Unit, reverse.X, reverse.Y, reverse.AngleDeg);
            var composed = VisionTransform2DMath.Compose(forward, backward);
            var closureResidual = Math.Max(Math.Abs(composed.H00 - 1), Math.Max(Math.Abs(composed.H01), Math.Max(Math.Abs(composed.H10), Math.Max(Math.Abs(composed.H11 - 1), Math.Max(Math.Abs(composed.H02), Math.Abs(composed.H12))))));
            if (closureResidual > maxReverseClosureResidual) maxReverseClosureResidual = closureResidual;
            var scale = Math.Max(1, Math.Max(Math.Abs(d.X), Math.Abs(d.Y)));
            var tolerance = 1e-9 * scale;
            var identity = Math.Abs(composed.H00 - 1) <= 1e-9 && Math.Abs(composed.H01) <= 1e-9 && Math.Abs(composed.H11 - 1) <= 1e-9
                && Math.Abs(composed.H10) <= 1e-9 && Math.Abs(composed.H02) <= tolerance && Math.Abs(composed.H12) <= tolerance;
            if (!identity)
                throw new InvalidOperationException($"coordinate.frameTree conflicting reverse edges {key} (edge {d.Index}) and {reverseKey} (edge {reverse.Index}); they are not inverses (residual translation {composed.H02:0.####},{composed.H12:0.####} {d.Unit}).");
        }
        var deduped = edges.Values
            .OrderBy(x => x.SourceFrame, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.TargetFrame, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Index)
            .ToArray();
        var transforms = deduped.Select(x => VisionTransform2DMath.Rigid(x.SourceFrame, x.TargetFrame, x.Unit, x.X, x.Y, x.AngleDeg)).ToArray();
        foreach (var t in transforms) CoordinateValidation.ValidateTransform(t, "frameTree transform");
        var tree = new VisionFrameTree2D(transforms);
        var frames = transforms.SelectMany(x => new[] { x.SourceFrame, x.TargetFrame }).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

        // Parent-child validation: sourceFrame is the child, targetFrame is its parent. Exactly one parent per frame.
        var parentOf = new Dictionary<string, FrameEdge>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in deduped)
        {
            if (edge.SourceFrame.Equals(edge.TargetFrame, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.frameTree.cycleDetected: closed loop detected: {edge.SourceFrame} -> {edge.SourceFrame} (self-parent edge {edge.Index}); a frame cannot be its own parent.");
            if (parentOf.TryGetValue(edge.SourceFrame, out var existingParent) && !existingParent.TargetFrame.Equals(edge.TargetFrame, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"coordinate.frameTree.multipleParents: frame '{edge.SourceFrame}' has multiple parents: '{existingParent.TargetFrame}' (edge {existingParent.Index}) and '{edge.TargetFrame}' (edge {edge.Index}). A frame tree requires exactly one parent per frame.");
            parentOf[edge.SourceFrame] = edge;
        }
        // Cycle detection: follow parent pointers; a repeated frame is a closed loop (including A->B->A reverse pairs).
        var visitState = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in frames)
        {
            if (visitState.GetValueOrDefault(start) == 2) continue;
            var chain = new List<string>();
            var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var current = start;
            while (true)
            {
                if (positions.TryGetValue(current, out var cycleStart))
                {
                    var cycle = new List<string>();
                    for (var index = cycleStart; index < chain.Count; index++) cycle.Add(chain[index]);
                    cycle.Add(current);
                    throw new InvalidOperationException(
                        $"coordinate.frameTree.cycleDetected: closed loop detected: {string.Join(" -> ", cycle)}. Coordinate frame trees must be acyclic; reverse-edge pairs also form a closed loop. Remove the redundant edge.");
                }
                if (visitState.GetValueOrDefault(current) == 2) break;
                positions[current] = chain.Count;
                chain.Add(current);
                visitState[current] = 1;
                if (!parentOf.TryGetValue(current, out var parentEdge)) break;
                current = parentEdge.TargetFrame;
            }
            foreach (var visited in chain) visitState[visited] = 2;
        }
        var roots = frames.Where(frame => !parentOf.ContainsKey(frame)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Length == 0)
            throw new InvalidOperationException("coordinate.frameTree.cycleDetected: closed loop detected: every frame has a parent, so no root frame exists.");
        var allowMultipleRoots = node.GetBool("allowMultipleRoots", false);
        if (roots.Length > 1 && !allowMultipleRoots)
            throw new InvalidOperationException(
                $"coordinate.frameTree.multipleRoots: multiple root frames detected: {string.Join(", ", roots)}. A frame tree must have exactly one root; connect the components or set allowMultipleRoots=true for an intentional forest.");

        var frameTreeVersion = node.GetString("frameTreeVersion", "1").Trim();
        if (frameTreeVersion.Length == 0)
            throw new InvalidOperationException("coordinate.frameTree.frameTreeVersionRequired: frameTreeVersion must be non-empty.");
        if (frameTreeVersion.Length > 128)
            throw new InvalidOperationException("coordinate.frameTree.frameTreeVersionTooLong: frameTreeVersion must be at most 128 characters.");
        var timestamp = CoordinateLiteral.ReadTimestamp(node, Type);
        var asOf = ParseOptionalUtc(node.GetString("asOf", ""), "coordinate.frameTree asOf");
        var validityChecked = asOf is not null;
        if (asOf is { } evaluationTime)
        {
            var invalidDetails = new List<string>();
            var anyExpired = false;
            var anyFuture = false;
            foreach (var edge in deduped)
            {
                if (edge.ValidFrom is { } from && evaluationTime < from)
                {
                    anyFuture = true;
                    invalidDetails.Add($"edge {edge.Index} ({edge.SourceFrame}->{edge.TargetFrame}) not yet valid until {FormatUtc(from)}");
                }
                if (edge.ValidUntil is { } until && evaluationTime > until)
                {
                    anyExpired = true;
                    invalidDetails.Add($"edge {edge.Index} ({edge.SourceFrame}->{edge.TargetFrame}) expired at {FormatUtc(until)}");
                }
            }
            if (invalidDetails.Count > 0)
            {
                var token = anyExpired ? "transformExpired" : "transformNotYetValid";
                var kind = anyExpired && anyFuture ? "expired or not yet valid" : anyExpired ? "expired" : "not yet valid";
                throw new InvalidOperationException(
                    $"coordinate.frameTree.{token}: {invalidDetails.Count} transform(s) are {kind} at asOf {FormatUtc(evaluationTime)}: {string.Join("; ", invalidDetails)}.");
            }
        }
        var staticTransformCount = deduped.Count(e => e.TransformKind == "static");
        var dynamicTransformCount = deduped.Count(e => e.TransformKind == "dynamic");
        var hasDynamicTransforms = dynamicTransformCount > 0;
        var childrenMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var frame in frames) childrenMap[frame] = [];
        foreach (var edge in deduped) childrenMap[edge.TargetFrame].Add(edge.SourceFrame);
        foreach (var list in childrenMap.Values) list.Sort(StringComparer.OrdinalIgnoreCase);
        var depths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var breadthFirst = new Queue<string>();
        foreach (var root in roots) { depths[root] = 0; breadthFirst.Enqueue(root); }
        while (breadthFirst.Count > 0)
        {
            var current = breadthFirst.Dequeue();
            foreach (var child in childrenMap[current])
            {
                if (depths.ContainsKey(child)) continue;
                depths[child] = depths[current] + 1;
                breadthFirst.Enqueue(child);
            }
        }
        foreach (var frame in frames) if (!depths.ContainsKey(frame)) depths[frame] = 0;
        var visualizationNodes = frames
            .OrderBy(frame => depths[frame]).ThenBy(frame => frame, StringComparer.OrdinalIgnoreCase)
            .Select(frame =>
            {
                parentOf.TryGetValue(frame, out var incoming);
                return new
                {
                    name = frame,
                    parent = incoming?.TargetFrame,
                    depth = depths[frame],
                    children = childrenMap[frame].ToArray(),
                    incomingTransformKind = incoming?.TransformKind,
                    validFrom = FormatUtcOrNull(incoming?.ValidFrom),
                    validUntil = FormatUtcOrNull(incoming?.ValidUntil)
                };
            }).ToArray();
        var visualizationJson = JsonSerializer.Serialize(new
        {
            format = "frame-tree-visualization/v1",
            roots,
            rootCount = roots.Length,
            nodes = visualizationNodes,
            edges = deduped.Select(edge => new
            {
                sourceFrame = edge.SourceFrame,
                targetFrame = edge.TargetFrame,
                direction = "source->target (child->parent)",
                transformKind = edge.TransformKind,
                validFrom = FormatUtcOrNull(edge.ValidFrom),
                validUntil = FormatUtcOrNull(edge.ValidUntil),
                label = $"{edge.SourceFrame} -> {edge.TargetFrame} ({edge.TransformKind})"
            }).ToArray()
        });
        var deletionImpactJson = JsonSerializer.Serialize(frames.Select(frame =>
        {
            var remainingFrames = frames.Where(other => !other.Equals(frame, StringComparison.OrdinalIgnoreCase)).ToArray();
            var remainingEdges = deduped.Where(edge => !edge.SourceFrame.Equals(frame, StringComparison.OrdinalIgnoreCase)
                && !edge.TargetFrame.Equals(frame, StringComparison.OrdinalIgnoreCase)).ToArray();
            var removedTransforms = deduped.Where(edge => edge.SourceFrame.Equals(frame, StringComparison.OrdinalIgnoreCase)
                || edge.TargetFrame.Equals(frame, StringComparison.OrdinalIgnoreCase))
                .Select(edge => $"{edge.SourceFrame} -> {edge.TargetFrame}").ToArray();
            var survivingRoots = roots.Where(root => !root.Equals(frame, StringComparison.OrdinalIgnoreCase)).ToArray();
            var adjacency = remainingFrames.ToDictionary(f => f, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var edge in remainingEdges)
            {
                if (!adjacency.ContainsKey(edge.SourceFrame) || !adjacency.ContainsKey(edge.TargetFrame)) continue;
                adjacency[edge.SourceFrame].Add(edge.TargetFrame);
                adjacency[edge.TargetFrame].Add(edge.SourceFrame);
            }
            var reached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var frontier = new Queue<string>();
            foreach (var root in survivingRoots) if (reached.Add(root)) frontier.Enqueue(root);
            while (frontier.Count > 0)
            {
                var current = frontier.Dequeue();
                if (!adjacency.TryGetValue(current, out var neighbors)) continue;
                foreach (var neighbor in neighbors) if (reached.Add(neighbor)) frontier.Enqueue(neighbor);
            }
            var detachedFrames = remainingFrames.Where(other => !reached.Contains(other)).ToArray();
            return new
            {
                frame,
                removedTransformCount = removedTransforms.Length,
                removedTransforms,
                survivingRoots,
                detachedFrameCount = detachedFrames.Length,
                detachedFrames
            };
        }).ToArray());
        var snapshotJson = JsonSerializer.Serialize(new
        {
            snapshotSchemaVersion = 1,
            inputSchemaVersion = schemaVersion,
            frameTreeVersion,
            timestamp = FormatUtc(timestamp),
            hashAlgorithm = "SHA-256",
            roots,
            rootCount = roots.Length,
            staticTransformCount,
            dynamicTransformCount,
            hasDynamicTransforms,
            frames,
            transforms = deduped.Select(edge => new
            {
                sourceFrame = edge.SourceFrame,
                targetFrame = edge.TargetFrame,
                unit = edge.Unit.ToLowerInvariant(),
                x = NormalizeZero(edge.X),
                y = NormalizeZero(edge.Y),
                angleDeg = NormalizeZero(VisionTransform2D.NormalizeAngleDeg(edge.AngleDeg)),
                transformKind = edge.TransformKind,
                validFrom = FormatUtcOrNull(edge.ValidFrom),
                validUntil = FormatUtcOrNull(edge.ValidUntil)
            }).ToArray()
        });
        var treeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson))).ToLowerInvariant();
        var framesJson = JsonSerializer.Serialize(frames);
        var rootsJson = JsonSerializer.Serialize(roots);
        var duplicatesRemoved = defs.Count - deduped.Length;
        var units = transforms.Select(t => t.TargetUnit).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var maxConditionNumber = transforms.Max(t => CoordinateValidation.ConditionNumber(t));
        var diag = CoordinateValidation.Diagnostics(Type,
            ("schemaVersion", schemaVersion), ("frameTreeVersion", frameTreeVersion), ("timestamp", FormatUtc(timestamp)), ("asOf", FormatUtc(asOf)),
            ("duplicateEdgesRemoved", duplicatesRemoved), ("transformCount", transforms.Length), ("frameCount", frames.Length),
            ("frames", frames), ("roots", roots), ("rootCount", roots.Length),
            ("staticTransformCount", staticTransformCount), ("dynamicTransformCount", dynamicTransformCount), ("hasDynamicTransforms", hasDynamicTransforms),
            ("validityChecked", validityChecked), ("units", units), ("maxConditionNumber", maxConditionNumber),
            ("maxReverseClosureResidual", maxReverseClosureResidual), ("cycleCheck", "acyclic"),
            ("parentPolicy", "sourceFrame child -> targetFrame parent; exactly one parent per non-root frame"), ("treeHash", treeHash));
        var envelope = new CoordinateEnvelope
        {
            Unit = units.Length == 1 ? units[0] : "mixed", TransformPath = string.Empty,
            ConditionNumber = maxConditionNumber, Residual = maxReverseClosureResidual,
            Warnings = CoordinateWarnings.Collect((duplicatesRemoved > 0, CoordinateWarnings.DuplicateEdgesRemoved),
                (roots.Length > 1, "multiple-roots"))
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["tree"] = VisionValue.FrameTree(tree),
            ["transformCount"] = VisionValue.Integer(transforms.Length),
            ["frameCount"] = VisionValue.Integer(frames.Length),
            ["frames"] = VisionValue.String(framesJson),
            ["roots"] = VisionValue.String(rootsJson),
            ["rootCount"] = VisionValue.Integer(roots.Length),
            ["frameTreeVersion"] = VisionValue.String(frameTreeVersion),
            ["timestamp"] = VisionValue.String(FormatUtc(timestamp)),
            ["asOf"] = VisionValue.String(FormatUtc(asOf)),
            ["staticTransformCount"] = VisionValue.Integer(staticTransformCount),
            ["dynamicTransformCount"] = VisionValue.Integer(dynamicTransformCount),
            ["hasDynamicTransforms"] = VisionValue.Boolean(hasDynamicTransforms),
            ["validityChecked"] = VisionValue.Boolean(validityChecked),
            ["snapshotJson"] = VisionValue.String(snapshotJson),
            ["treeHash"] = VisionValue.String(treeHash),
            ["visualizationJson"] = VisionValue.String(visualizationJson),
            ["deletionImpactJson"] = VisionValue.String(deletionImpactJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>
        {
            ["schemaVersion"] = schemaVersion, ["frameTreeVersion"] = frameTreeVersion, ["transforms"] = transforms.Length,
            ["frames"] = frames, ["roots"] = roots, ["staticTransformCount"] = staticTransformCount,
            ["dynamicTransformCount"] = dynamicTransformCount, ["validityChecked"] = validityChecked,
            ["treeHash"] = treeHash, ["diagnostics"] = diag
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));
    }

    private static string? ReadOptionalString(JsonElement edge, string name, int index)
    {
        foreach (var property in edge.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind == JsonValueKind.Null) return null;
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException($"coordinate.frameTree transformsJson edge {index} field '{name}' must be a string.");
            return property.Value.GetString();
        }
        return null;
    }

    internal static DateTimeOffset? ParseOptionalUtc(string? text, string label)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0) return null;
        if (!DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var parsed))
            throw new InvalidOperationException($"{label} timestamp '{trimmed}' is not a valid ISO-8601 timestamp.");
        if (parsed.Offset != TimeSpan.Zero)
            throw new InvalidOperationException($"{label} timestamp must be UTC (Z or +00:00); got '{trimmed}'.");
        return parsed.ToUniversalTime();
    }

    internal static string FormatUtc(DateTimeOffset? value)
        => value is null ? string.Empty : value.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    internal static string? FormatUtcOrNull(DateTimeOffset? value)
        => value is null ? null : value.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static double NormalizeZero(double value) => value == 0 ? 0 : value;

    private static (long Line, long Position) GetArrayElementLocation(string json, int elementIndex)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes);
        var targetDepth = -1;
        var currentIndex = -1;
        var transformsProperty = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                transformsProperty = reader.ValueTextEquals("transforms");
                continue;
            }
            if (targetDepth < 0 && reader.TokenType == JsonTokenType.StartArray && (reader.CurrentDepth == 0 || transformsProperty))
            {
                targetDepth = reader.CurrentDepth;
                continue;
            }
            if (targetDepth < 0 || reader.CurrentDepth != targetDepth || reader.TokenType is JsonTokenType.EndArray or JsonTokenType.StartArray or JsonTokenType.EndObject)
                continue;
            transformsProperty = false;
            currentIndex++;
            if (currentIndex != elementIndex) continue;
            long line = 1, position = 0;
            for (var i = 0; i < reader.BytesConsumed; i++)
            {
                if (bytes[i] == (byte)'\n') { line++; position = 0; }
                else position++;
            }
            return (line, position);
        }
        return (0, 0);
    }
}
public sealed class ResolveFrameTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.frameResolve";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
var tree=context.Require<VisionFrameTree2D>("tree");
        var source=CoordinateValidation.RequireFrame(node.GetString("sourceFrame","Workpiece"),"sourceFrame");
        var target=CoordinateValidation.RequireFrame(node.GetString("targetFrame","RobotBase"),"targetFrame");
        var frames=tree.Transforms.SelectMany(x=>new[]{x.SourceFrame,x.TargetFrame}).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToArray();
        var unknown=new[]{source,target}.Where(name=>!frames.Contains(name,StringComparer.OrdinalIgnoreCase)).ToArray();
        if(unknown.Length>0) throw new InvalidOperationException($"coordinate.frameResolve unknown frame(s): {string.Join(",",unknown)}. Available frames: {string.Join(",",frames)}.");
        VisionFrameResolveResult result;
        try { result=tree.Resolve(source,target); }
        catch (InvalidOperationException ex) { throw new InvalidOperationException($"coordinate.frameResolve no path from '{source}' to '{target}'. Available frames: {string.Join(",",frames)}.",ex); }
        var det=CoordinateValidation.ValidateTransform(result.Transform,"resolved transform");
        var path=string.Join(" -> ",result.Path);
        var diag=CoordinateValidation.Diagnostics(Type,("hopCount",Math.Max(0,result.Path.Count-1)),("determinant",det),("path",path),("candidatePaths",result.CandidatePaths),("selectionRule","lexicographically smallest equal-length path"),("unit",result.Transform.TargetUnit));
        var envelope = new CoordinateEnvelope
        {
            SourceFrame = source, TargetFrame = target, Unit = result.Transform.TargetUnit, TransformPath = path,
            ConditionNumber = CoordinateValidation.ConditionNumber(result.Transform),
            Warnings = CoordinateWarnings.Collect((CoordinateValidation.MatrixType(result.Transform) != "rigid", CoordinateWarnings.NonRigidTransform))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(result.Transform)},{"path",VisionValue.String(path)},{"hopCount",VisionValue.Integer(Math.Max(0,result.Path.Count-1))},{"sourceFrame",VisionValue.String(source)},{"targetFrame",VisionValue.String(target)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"path",path},{"sourceUnit",result.Transform.SourceUnit},{"targetUnit",result.Transform.TargetUnit},{"diagnostics",diag}}), envelope));
    }
}
public sealed class CoordinatePoseNode : IVisionNodeExecutor
{
    public string Type => "coordinate.pose";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var rawTheta = context.TryGetValue("thetaDeg", out _) ? context.RequireNumber("thetaDeg") : node.GetDouble("thetaDeg", 0);
        CoordinateValidation.RequireFinite(rawTheta, "thetaDeg");
        var literal = CoordinateLiteral.Pose(context, node, 500, 200, 0, "RobotBase");
        var metadata = CoordinateLiteral.ReadMetadata(node, literal.Frame, literal.Unit, Type);
        var pose = literal with
        {
            Timestamp = metadata.Timestamp,
            Valid = metadata.Valid,
            Uncertainty = metadata.Uncertainty
        };
        CoordinateValidation.RequireFinitePose(pose, "pose");
        if (Math.Abs(pose.X) > 1e9 || Math.Abs(pose.Y) > 1e9)
            throw new InvalidOperationException("coordinate.pose translation must be within +/-1e9.");
        var frameValidation = CoordinateLiteral.FrameValidationState(context, pose.Frame);
        if (frameValidation == "unverified" && node.GetBool("requireVerifiedFrame", false))
            throw new InvalidOperationException(
                $"coordinate.pose frame '{pose.Frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");
        var poseSource = CoordinateLiteral.PoseSource(context, node, Type);

        // 2D pose matrices are explicit row-major flat arrays with the same active/column-vector
        // convention as the 3D node, so pose -> transform conversions cannot flip rotation direction silently.
        var radians = pose.ThetaDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var rotationMatrixJson = JsonSerializer.Serialize(new[] { cos, -sin, sin, cos });
        var homogeneousMatrixJson = JsonSerializer.Serialize(new[] { cos, -sin, pose.X, sin, cos, pose.Y, 0d, 0d, 1d });
        const string rotationConvention = "active; column-vector; R = [[cos,-sin],[sin,cos]] maps local pose axes to frame axes";
        const string matrixLayout = "row-major flat";

        var outputs = new Dictionary<string, VisionValue>
        {
            ["pose"] = VisionValue.CoordinatePose(pose),
            ["x"] = VisionValue.Double(pose.X),
            ["y"] = VisionValue.Double(pose.Y),
            ["thetaDeg"] = VisionValue.Double(pose.ThetaDeg),
            ["frame"] = VisionValue.String(pose.Frame),
            ["unit"] = VisionValue.String(pose.Unit),
            ["frameValidation"] = VisionValue.String(frameValidation),
            ["angleUnit"] = VisionValue.String("deg"),
            ["rotationMatrixJson"] = VisionValue.String(rotationMatrixJson),
            ["homogeneousMatrixJson"] = VisionValue.String(homogeneousMatrixJson),
            ["poseSource"] = VisionValue.String(poseSource),
            ["coordinateJson"] = VisionValue.String(pose.ToUnified().ToJson()),
            ["frameContractJson"] = VisionValue.String(metadata.FrameContract?.ToJson() ?? ""),
            ["diagnostics"] = VisionValue.String("")
        };
        var diagnosticFields = new List<(string Key, object? Value)>
        {
            ("x", pose.X), ("y", pose.Y), ("thetaDeg", rawTheta), ("normalizedThetaDeg", pose.ThetaDeg),
            ("frame", pose.Frame), ("unit", pose.Unit), ("frameValidation", frameValidation),
            ("poseType", "Pose2D"), ("poseSource", poseSource),
            ("sources", CoordinateLiteral.Sources(context, "x", "y", "thetaDeg", "poseSource")),
            ("angleUnit", "deg"), ("angleInterval", "(-180,180]"),
            ("rotationConvention", rotationConvention), ("matrixLayout", matrixLayout),
            ("timestamp", pose.Timestamp?.ToString("o") ?? ""), ("valid", pose.Valid),
            ("frameContractDefined", metadata.FrameContract is not null)
        };
        if (context.TryGetValue("referencePose", out var referenceValue))
        {
            var reference = CoordinateValidation.RequireFinitePose(
                referenceValue.Require<VisionCoordinatePose2D>("referencePose"), "referencePose");
            var mismatches = new List<string>();
            if (!string.Equals(reference.Frame, pose.Frame, StringComparison.OrdinalIgnoreCase)) mismatches.Add("frame");
            if (!string.Equals(reference.Unit, pose.Unit, StringComparison.OrdinalIgnoreCase)) mismatches.Add("unit");
            if (mismatches.Count > 0)
                throw new InvalidOperationException(
                    $"coordinate.pose.referenceMismatch mismatch ({string.Join(",", mismatches)}): reference frame='{reference.Frame}' unit='{reference.Unit}' differs from pose frame='{pose.Frame}' unit='{pose.Unit}'. Automatic conversion is not allowed.");
            var positionErrorX = pose.X - reference.X;
            var positionErrorY = pose.Y - reference.Y;
            var positionError = double.Hypot(positionErrorX, positionErrorY);
            var signedAngleErrorDeg = VisionTransform2D.NormalizeAngleDeg(pose.ThetaDeg - reference.ThetaDeg);
            var angleErrorDeg = Math.Abs(signedAngleErrorDeg);
            if (!double.IsFinite(positionError) || !double.IsFinite(angleErrorDeg))
                throw new InvalidOperationException("coordinate.pose produced a non-finite position or angle error.");
            outputs["positionError"] = VisionValue.Double(positionError);
            outputs["positionErrorX"] = VisionValue.Double(positionErrorX);
            outputs["positionErrorY"] = VisionValue.Double(positionErrorY);
            outputs["angleErrorDeg"] = VisionValue.Double(angleErrorDeg);
            outputs["signedAngleErrorDeg"] = VisionValue.Double(signedAngleErrorDeg);
            diagnosticFields.AddRange([
                ("referenceProvided", true),
                ("referenceX", reference.X), ("referenceY", reference.Y), ("referenceThetaDeg", reference.ThetaDeg),
                ("positionErrorX", positionErrorX), ("positionErrorY", positionErrorY), ("positionError", positionError),
                ("angleErrorDeg", angleErrorDeg), ("signedAngleErrorDeg", signedAngleErrorDeg),
                ("positionErrorConvention", "pose - reference"),
                ("angleErrorConvention", "pose - reference wrapped to (-180,180]; angleErrorDeg is |signedAngleErrorDeg|")
            ]);
        }
        else
        {
            diagnosticFields.Add(("referenceProvided", false));
        }
        var diag = CoordinateValidation.Diagnostics(Type, [.. diagnosticFields]);
        outputs["diagnostics"] = VisionValue.String(diag);
        var coordinateJson = pose.ToUnified().ToJson();
        var frameContractJson = metadata.FrameContract?.ToJson() ?? "";
        var provenanceJson = JsonSerializer.Serialize(new
        {
            poseType = "Pose2D",
            poseSource,
            nodeId = node.Id,
            nodeType = Type,
            frame = pose.Frame,
            unit = pose.Unit,
            frameValidation,
            angleUnit = "deg",
            angleRange = "(-180,180]",
            rotationConvention,
            matrixLayout,
            inputSources = CoordinateLiteral.Sources(context, "x", "y", "thetaDeg", "poseSource"),
            timestamp = pose.Timestamp?.ToString("o") ?? "",
            valid = pose.Valid
        });
        outputs["provenanceJson"] = VisionValue.String(provenanceJson);
        var summary = new Dictionary<string, object?>
        {
            ["pose"] = $"X={pose.X:0.###}, Y={pose.Y:0.###}, R={pose.ThetaDeg:0.###}",
            ["frame"] = pose.Frame, ["unit"] = pose.Unit, ["frameValidation"] = frameValidation,
            ["angleUnit"] = "deg", ["poseSource"] = poseSource,
            ["coordinateJson"] = coordinateJson, ["frameContractJson"] = frameContractJson,
            ["provenanceJson"] = provenanceJson, ["diagnostics"] = diag
        };
        if (outputs.TryGetValue("positionError", out var positionErrorValue)) summary["positionError"] = positionErrorValue.Value;
        if (outputs.TryGetValue("angleErrorDeg", out var angleErrorValue)) summary["angleErrorDeg"] = angleErrorValue.Value;
        var envelope = new CoordinateEnvelope
        {
            Valid = pose.Valid, SourceFrame = pose.Frame, TargetFrame = pose.Frame, Unit = pose.Unit, TransformPath = pose.Frame,
            Warnings = CoordinateWarnings.Collect((frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
                (!pose.Valid, CoordinateWarnings.InvalidCoordinate))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));
    }
}

public sealed class PoseToTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.poseToTransform";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
var pose=CoordinateValidation.RequireFinitePose(context.Require<VisionCoordinatePose2D>("pose"),"pose");
        CoordinateValidation.RequireMagnitude(pose.X,"pose.x",1e12);
        CoordinateValidation.RequireMagnitude(pose.Y,"pose.y",1e12);
        var sourceFrame=CoordinateValidation.RequireFrame(node.GetString("sourceFrame","Tool"),"sourceFrame");
        if (sourceFrame.Equals(pose.Frame,StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("coordinate.poseToTransform sourceFrame must differ from the pose frame.");
        var frameValidation = "unverified";
        if (context.TryGetValue("tree", out var treeValue))
        {
            var tree = treeValue.Require<VisionFrameTree2D>("tree");
            var known = tree.Transforms
                .SelectMany(transform => new[] { transform.SourceFrame, transform.TargetFrame })
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var unknown = new[] { sourceFrame, pose.Frame }
                .Where(name => !known.Contains(name, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (unknown.Length > 0)
                throw new InvalidOperationException(
                    $"coordinate.poseToTransform unknown frame(s): {string.Join(",", unknown)}. Known frames: {string.Join(",", known)}.");
            frameValidation = "verified";
        }
        var transform=VisionTransform2DMath.Rigid(sourceFrame,pose.Frame,pose.Unit,pose.X,pose.Y,pose.ThetaDeg); var det=CoordinateValidation.ValidateTransform(transform,"pose transform");
        var diag=CoordinateValidation.Diagnostics(Type,("x",pose.X),("y",pose.Y),("thetaDeg",pose.ThetaDeg),("determinant",det),("sourceFrame",sourceFrame),("targetFrame",pose.Frame),("unit",pose.Unit),("frameValidation",frameValidation),("direction",$"{sourceFrame} -> {pose.Frame}"),("semantics","pose is expressed in its parent target frame"),("unitContract","pose unit reused without conversion"));
        var envelope = new CoordinateEnvelope
        {
            Valid = pose.Valid, SourceFrame = sourceFrame, TargetFrame = pose.Frame, Unit = pose.Unit,
            TransformPath = $"{sourceFrame} -> {pose.Frame}", ConditionNumber = CoordinateValidation.ConditionNumber(transform),
            Warnings = CoordinateWarnings.Collect((frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
                (!pose.Valid, CoordinateWarnings.InvalidCoordinate))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(transform)},{"x",VisionValue.Double(pose.X)},{"y",VisionValue.Double(pose.Y)},{"thetaDeg",VisionValue.Double(pose.ThetaDeg)},{"sourceFrame",VisionValue.String(sourceFrame)},{"targetFrame",VisionValue.String(pose.Frame)},{"unit",VisionValue.String(pose.Unit)},{"frameValidation",VisionValue.String(frameValidation)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"transform",$"{sourceFrame} -> {pose.Frame}"},{"x",pose.X},{"y",pose.Y},{"angleDeg",pose.ThetaDeg},{"unit",pose.Unit},{"frameValidation",frameValidation},{"diagnostics",diag}}), envelope));
    }
}
public sealed class TransformCoordinatePointNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformCoordinatePoint";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
var point = CoordinateValidation.RequireFinitePoint(context.Require<VisionCoordinatePoint2D>("point"), "point");
        CoordinateValidation.RequireFrame(point.Frame, "point.frame");
        CoordinateValidation.RequireUnit(point.Unit, "point.unit");
        var transform = context.Require<VisionTransform2D>("transform");
        var det = CoordinateValidation.ValidateTransform(transform, "transform");
        var singularityThreshold = CoordinateValidation.SingularityThreshold(transform);
        if (Math.Abs(det) < singularityThreshold)
            throw new InvalidOperationException(
                $"coordinate.transformCoordinatePoint rejects a near-degenerate transform: |det|={Math.Abs(det):0.####e0} < threshold {singularityThreshold:0.####e0}.");
        var conditionNumber = CoordinateValidation.ConditionNumber(transform);
        if (!double.IsFinite(conditionNumber) || conditionNumber > 1e12)
            throw new InvalidOperationException(
                $"coordinate.transformCoordinatePoint condition number {conditionNumber:0.####e0} exceeds 1e12; frame/unit scaling is not numerically stable.");
        CoordinateValidation.RequireFrameUnitMatch(point.Frame,point.Unit,transform.SourceFrame,transform.SourceUnit,"coordinate.transformCoordinatePoint");
        // VisionTransform2DMath.Apply preserves timestamp/valid/z and propagates uncertainty through the Jacobian.
        var transformedPoint = VisionTransform2DMath.Apply(transform, point);
        CoordinateValidation.RequireFinitePoint(transformedPoint, "transformed point");
        CoordinateValidation.RequireMagnitude(transformedPoint.X,"transformed point.x",1e12); CoordinateValidation.RequireMagnitude(transformedPoint.Y,"transformed point.y",1e12);
        CoordinateValidation.RequireFrame(transformedPoint.Frame, "transformed.frame");
        CoordinateValidation.RequireUnit(transformedPoint.Unit, "transformed.unit");
        var diag = CoordinateValidation.Diagnostics(Type,
            ("inputX", point.X), ("inputY", point.Y), ("sourceFrame", point.Frame),
            ("outputX", transformedPoint.X), ("outputY", transformedPoint.Y), ("determinant", det),
            ("singularityThreshold", singularityThreshold), ("conditionNumber", conditionNumber),
            ("targetFrame", transformedPoint.Frame), ("unit", transformedPoint.Unit),
            ("timestamp", transformedPoint.Timestamp?.ToString("o") ?? ""), ("valid", transformedPoint.Valid),
            ("uncertaintyPropagated", point.Uncertainty is not null));
        var envelope = new CoordinateEnvelope
        {
            Valid = transformedPoint.Valid, SourceFrame = point.Frame, TargetFrame = transformedPoint.Frame, Unit = transformedPoint.Unit,
            TransformPath = $"{point.Frame} -> {transformedPoint.Frame}", ConditionNumber = conditionNumber,
            Warnings = CoordinateWarnings.Collect((!transformedPoint.Valid, CoordinateWarnings.InvalidCoordinate),
                (CoordinateValidation.MatrixType(transform) != "rigid", CoordinateWarnings.NonRigidTransform))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type,
            new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["point"] = VisionValue.CoordinatePoint(transformedPoint),
                ["x"] = VisionValue.Double(transformedPoint.X),
                ["y"] = VisionValue.Double(transformedPoint.Y),
                ["frame"] = VisionValue.String(transformedPoint.Frame),
                ["unit"] = VisionValue.String(transformedPoint.Unit),
                ["sourceFrame"] = VisionValue.String(point.Frame),
                ["determinant"] = VisionValue.Double(det),
                ["conditionNumber"] = VisionValue.Double(conditionNumber),
                ["coordinateJson"] = VisionValue.String(transformedPoint.ToUnified().ToJson()),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["point"] = $"({transformedPoint.X:0.###},{transformedPoint.Y:0.###}) {transformedPoint.Unit}",
                ["frame"] = transformedPoint.Frame,
                ["sourceFrame"] = point.Frame,
                ["determinant"] = det,
                ["conditionNumber"] = conditionNumber,
                ["coordinateJson"] = transformedPoint.ToUnified().ToJson(),
                ["diagnostics"] = diag
            }), envelope));
    }
}
public sealed class TransformCoordinatePoseNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformCoordinatePose";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => CoordinatePoseTransformImplementation.ExecuteAsync(context, node, cancellationToken);
}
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
