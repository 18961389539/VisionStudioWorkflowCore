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
