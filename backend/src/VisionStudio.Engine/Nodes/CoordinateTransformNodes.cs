using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class InverseTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformInverse";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
var input = context.Require<VisionTransform2D>("transform");
        CoordinateValidation.RequireFrame(input.SourceFrame, "transform.sourceFrame");
        CoordinateValidation.RequireFrame(input.TargetFrame, "transform.targetFrame");
        CoordinateValidation.RequireUnit(input.SourceUnit, "transform.sourceUnit");
        CoordinateValidation.RequireUnit(input.TargetUnit, "transform.targetUnit");
        var det = CoordinateValidation.ValidateTransform(input, "transform");
        var threshold = CoordinateValidation.SingularityThreshold(input);
        if (Math.Abs(det) < threshold)
            throw new InvalidOperationException($"coordinate.transformInverse rejects a singular or ill-conditioned transform: determinant={det:0.####}, threshold={threshold:0.####}, matrix=[{string.Join(",",input.Matrix)}].");
        var condition = CoordinateValidation.ConditionNumber(input);
        if (!double.IsFinite(condition) || condition > 1e12)
            throw new InvalidOperationException($"coordinate.transformInverse condition number {condition} exceeds 1e12; determinant={det:0.####}, threshold={threshold:0.####}.");
        var output = VisionTransform2DMath.Inverse(input);
        var outDet = CoordinateValidation.ValidateTransform(output, "inverse transform");
        CoordinateValidation.RequireFrame(output.SourceFrame, "inverse.sourceFrame");
        CoordinateValidation.RequireFrame(output.TargetFrame, "inverse.targetFrame");
        var roundTrip = VisionTransform2DMath.Compose(input, output);
        var roundTripResidual = Math.Max(
            Math.Max(Math.Abs(roundTrip.H00 - 1), Math.Abs(roundTrip.H01)),
            Math.Max(Math.Max(Math.Abs(roundTrip.H10), Math.Abs(roundTrip.H11 - 1)),
                Math.Max(Math.Abs(roundTrip.H02), Math.Abs(roundTrip.H12))));
        if (!double.IsFinite(roundTripResidual))
            throw new InvalidOperationException("coordinate.transformInverse round-trip closure produced a non-finite residual.");
        var diag = CoordinateValidation.Diagnostics(Type,
            ("inputDeterminant", det), ("outputDeterminant", outDet),
            ("sourceFrame", output.SourceFrame), ("targetFrame", output.TargetFrame),
            ("unit", output.TargetUnit), ("inputSourceFrame", input.SourceFrame), ("inputTargetFrame", input.TargetFrame),
            ("singularityThreshold", threshold), ("conditionNumber", condition), ("matrixType", CoordinateValidation.MatrixType(input)),
            ("roundTripResidual", roundTripResidual), ("inputMatrix", input.Matrix), ("outputMatrix", output.Matrix),
            ("convention", "column vectors; active rotation"), ("matrix", input.Matrix));
        var envelope = new CoordinateEnvelope
        {
            SourceFrame = output.SourceFrame, TargetFrame = output.TargetFrame, Unit = output.TargetUnit,
            TransformPath = $"{output.SourceFrame} -> {output.TargetFrame}", ConditionNumber = condition, Residual = roundTripResidual,
            Warnings = CoordinateWarnings.Collect((CoordinateValidation.MatrixType(input) != "rigid", CoordinateWarnings.NonRigidTransform))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type,
            new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["transform"] = VisionValue.Transform(output),
                ["sourceFrame"] = VisionValue.String(output.SourceFrame),
                ["targetFrame"] = VisionValue.String(output.TargetFrame),
                ["determinant"] = VisionValue.Double(outDet),
                ["inputDeterminant"] = VisionValue.Double(det),
                ["roundTripResidual"] = VisionValue.Double(roundTripResidual),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["transform"] = $"{output.SourceFrame} -> {output.TargetFrame}",
                ["determinant"] = outDet,
                ["inputDeterminant"] = det,
                ["roundTripResidual"] = roundTripResidual,
                ["diagnostics"] = diag
            }), envelope));
    }
}
public sealed class ComposeTransformNode : IVisionNodeExecutor
{
    private const int MaxCacheEntries = 64;
    private readonly ConcurrentDictionary<string, CompositionCore> _cache = new(StringComparer.Ordinal);

    private sealed record CompositionCore(
        VisionTransform2D Output,
        int StepCount,
        string ViaFrames,
        string[] Frames,
        string ChainJson,
        string MatrixJson,
        string InputMatricesJson,
        string MatrixComparisonJson,
        double RecomposedResidual,
        double ComposedDeterminant,
        double ComposedConditionNumber);

    public string Type => "coordinate.transformCompose";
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
        var orderInput = node.GetString("order", "outerInner").Trim().ToLowerInvariant();
        if (orderInput is not ("outerinner" or "innerouter"))
            throw new InvalidOperationException("coordinate.transformCompose order must be outerInner or innerOuter.");
        var order = orderInput == "innerouter" ? "innerOuter" : "outerInner";
        var useCache = node.GetBool("useCache", true);

        var transformA = context.Require<VisionTransform2D>("transformA");
        var transformB = context.Require<VisionTransform2D>("transformB");
        var entries = new List<ComposeEntry>();
        AddEntry("transformA", transformA);
        AddEntry("transformB", transformB);
        if (context.TryGetValue("transformC", out var cValue)) AddEntry("transformC", cValue.Require<VisionTransform2D>("transformC"));
        if (context.TryGetValue("transformD", out var dValue)) AddEntry("transformD", dValue.Require<VisionTransform2D>("transformD"));
        var detA = entries[0].Determinant;
        var detB = entries[1].Determinant;
        var conditionA = entries[0].ConditionNumber;
        var conditionB = entries[1].ConditionNumber;

        var ordered = order == "innerOuter" ? entries.AsEnumerable().Reverse().ToList() : entries;
        var cacheKey = BuildCacheKey(order, ordered);
        var cacheHit = false;
        if (!useCache || !_cache.TryGetValue(cacheKey, out var core))
        {
            core = ComposeCore(order, ordered);
            if (useCache)
            {
                if (_cache.Count >= MaxCacheEntries && !_cache.ContainsKey(cacheKey)) _cache.Clear();
                _cache[cacheKey] = core;
            }
        }
        else cacheHit = true;

        var diagnostics = CoordinateValidation.Diagnostics(Type,
            ("determinant", core.ComposedDeterminant), ("inputDeterminantA", detA), ("inputDeterminantB", detB),
            ("order", order), ("sourceFrame", core.Output.SourceFrame), ("viaFrame", core.ViaFrames),
            ("targetFrame", core.Output.TargetFrame), ("unit", core.Output.TargetUnit),
            ("conditionNumber", core.ComposedConditionNumber), ("conditionNumberA", conditionA), ("conditionNumberB", conditionB),
            ("matrixA", transformA.Matrix), ("matrixB", transformB.Matrix), ("matrix", core.Output.Matrix),
            ("stepCount", core.StepCount), ("orderedInputs", ordered.Select(entry => entry.Port).ToArray()),
            ("frames", core.Frames), ("cacheHit", cacheHit), ("cacheEnabled", useCache),
            ("recompositionResidual", core.RecomposedResidual),
            ("convention", "p' = B * A * p (column vectors, row-major matrices); order=outerInner applies transformA then transformB (then C, D); order=innerOuter applies connected inputs in reverse order; adjacent Target -> Source frames and units must match exactly and are never auto-converted"));
        var envelope = new CoordinateEnvelope
        {
            SourceFrame = core.Output.SourceFrame, TargetFrame = core.Output.TargetFrame, Unit = core.Output.TargetUnit,
            TransformPath = string.Join(" -> ", core.Frames), ConditionNumber = core.ComposedConditionNumber,
            Residual = core.RecomposedResidual,
            Warnings = CoordinateWarnings.Collect((CoordinateValidation.MatrixType(core.Output) != "rigid", CoordinateWarnings.NonRigidTransform))
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["transform"] = VisionValue.Transform(core.Output),
            ["sourceFrame"] = VisionValue.String(core.Output.SourceFrame),
            ["targetFrame"] = VisionValue.String(core.Output.TargetFrame),
            ["viaFrame"] = VisionValue.String(core.ViaFrames),
            ["determinant"] = VisionValue.Double(core.ComposedDeterminant),
            ["conditionNumber"] = VisionValue.Double(core.ComposedConditionNumber),
            ["order"] = VisionValue.String(order),
            ["stepCount"] = VisionValue.Integer(core.StepCount),
            ["chainJson"] = VisionValue.String(core.ChainJson),
            ["matrixJson"] = VisionValue.String(core.MatrixJson),
            ["inputMatricesJson"] = VisionValue.String(core.InputMatricesJson),
            ["matrixComparisonJson"] = VisionValue.String(core.MatrixComparisonJson),
            ["cacheHit"] = VisionValue.Boolean(cacheHit),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        var summary = new Dictionary<string, object?>
        {
            ["transform"] = $"{core.Output.SourceFrame} -> {core.Output.TargetFrame}",
            ["via"] = core.ViaFrames,
            ["conditionNumber"] = core.ComposedConditionNumber,
            ["order"] = order,
            ["stepCount"] = core.StepCount,
            ["cacheHit"] = cacheHit,
            ["matrixJson"] = core.MatrixJson,
            ["chainJson"] = core.ChainJson,
            ["inputMatricesJson"] = core.InputMatricesJson,
            ["matrixComparisonJson"] = core.MatrixComparisonJson,
            ["diagnostics"] = diagnostics
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));

        void AddEntry(string port, VisionTransform2D transform)
        {
            var determinant = CoordinateValidation.ValidateTransform(transform, port);
            entries.Add(new ComposeEntry(port, transform, determinant, CoordinateValidation.ConditionNumber(transform)));
        }
    }

    private sealed record ComposeEntry(string Port, VisionTransform2D Transform, double Determinant, double ConditionNumber);

    private CompositionCore ComposeCore(string order, IReadOnlyList<ComposeEntry> ordered)
    {
        var first = ordered[0];
        var acc = first.Transform;
        var frames = new List<string> { first.Transform.SourceFrame, first.Transform.TargetFrame };
        for (var index = 1; index < ordered.Count; index++)
        {
            var previous = ordered[index - 1];
            var next = ordered[index];
            var frameMatch = acc.TargetFrame.Equals(next.Transform.SourceFrame, StringComparison.OrdinalIgnoreCase);
            var unitMatch = acc.TargetUnit.Equals(next.Transform.SourceUnit, StringComparison.OrdinalIgnoreCase);
            if (!frameMatch || !unitMatch)
                throw new InvalidOperationException(
                    $"coordinate.transformCompose order={order}: step {index} ({previous.Port} -> {next.Port}) cannot chain; " +
                    $"expected intermediate='{next.Transform.SourceFrame}' unit='{next.Transform.SourceUnit}', " +
                    $"actual='{acc.TargetFrame}' unit='{acc.TargetUnit}' (frameMatch={frameMatch}, unitMatch={unitMatch}). " +
                    "Adjacent frames must match exactly and units are never auto-converted.");
            acc = VisionTransform2DMath.Compose(acc, next.Transform);
            frames.Add(next.Transform.TargetFrame);
        }

        var composedDet = CoordinateValidation.ValidateTransform(acc, "composed transform");
        var composedCondition = CoordinateValidation.ConditionNumber(acc);
        if (!double.IsFinite(composedCondition) || composedCondition > 1e12)
            throw new InvalidOperationException($"coordinate.transformCompose condition number {composedCondition:0.####e0} exceeds 1e12; composing these transforms amplifies numerical error.");
        var recomposedResidual = ProbeResidual(ordered, acc);
        var viaFrames = string.Join(" -> ", frames.Skip(1).Take(frames.Count - 2));
        var transformPath = string.Join(" -> ", frames);
        var inputs = ordered.Select((entry, index) => new
        {
            index,
            inputPort = entry.Port,
            sourceFrame = entry.Transform.SourceFrame,
            targetFrame = entry.Transform.TargetFrame,
            sourceUnit = entry.Transform.SourceUnit,
            targetUnit = entry.Transform.TargetUnit,
            determinant = entry.Determinant,
            conditionNumber = entry.ConditionNumber,
            matrix2x3 = new[]
            {
                new[] { entry.Transform.H00, entry.Transform.H01, entry.Transform.H02 },
                new[] { entry.Transform.H10, entry.Transform.H11, entry.Transform.H12 }
            },
            matrix3x3 = entry.Transform.Matrix
        }).ToArray();
        var chainJson = JsonSerializer.Serialize(new
        {
            order,
            orderedInputs = ordered.Select(entry => entry.Port).ToArray(),
            stepCount = ordered.Count,
            frames,
            transformPath,
            viaFrames,
            segments = inputs
        });
        var matrixJson = JsonSerializer.Serialize(new
        {
            order = "rowMajor",
            rows = 2,
            cols = 3,
            values = new[] { acc.H00, acc.H01, acc.H02, acc.H10, acc.H11, acc.H12 }
        });
        var inputMatricesJson = JsonSerializer.Serialize(inputs);
        var determinantProduct = 1d;
        foreach (var entry in ordered) determinantProduct *= entry.Determinant;
        double? determinantProductOut = double.IsFinite(determinantProduct) ? determinantProduct : null;
        double? determinantRatio = determinantProductOut is { } product && product != 0 ? composedDet / product : null;
        double? determinantConsistencyError = determinantRatio is { } ratio ? Math.Abs(ratio - 1) : null;
        var comparisonJson = JsonSerializer.Serialize(new
        {
            order,
            stepCount = ordered.Count,
            before = inputs,
            after = new
            {
                sourceFrame = acc.SourceFrame,
                targetFrame = acc.TargetFrame,
                sourceUnit = acc.SourceUnit,
                targetUnit = acc.TargetUnit,
                determinant = composedDet,
                conditionNumber = composedCondition,
                matrix2x3 = new[]
                {
                    new[] { acc.H00, acc.H01, acc.H02 },
                    new[] { acc.H10, acc.H11, acc.H12 }
                },
                matrix3x3 = acc.Matrix
            },
            inputDeterminantProduct = determinantProductOut,
            composedDeterminant = composedDet,
            determinantRatio,
            determinantConsistencyError,
            probePoints = new[] { new { x = 0, y = 0 }, new { x = 1, y = 0 }, new { x = 0, y = 1 } },
            probeResidual = recomposedResidual,
            residualConvention = "max |composed(probe) - sequential(probe)| over (0,0),(1,0),(0,1) in target unit"
        });
        return new CompositionCore(acc, ordered.Count, viaFrames, frames.ToArray(), chainJson, matrixJson, inputMatricesJson, comparisonJson, recomposedResidual, composedDet, composedCondition);
    }

    private static double ProbeResidual(IReadOnlyList<ComposeEntry> ordered, VisionTransform2D composed)
    {
        VisionPoint2D[] probes = [new VisionPoint2D(0, 0), new VisionPoint2D(1, 0), new VisionPoint2D(0, 1)];
        var residual = 0d;
        foreach (var probe in probes)
        {
            var sequential = probe;
            foreach (var entry in ordered) sequential = entry.Transform.Apply(sequential);
            var combined = composed.Apply(probe);
            residual = Math.Max(residual, Math.Max(Math.Abs(sequential.X - combined.X), Math.Abs(sequential.Y - combined.Y)));
        }
        if (!double.IsFinite(residual))
            throw new InvalidOperationException("coordinate.transformCompose produced a non-finite comparison residual between sequential and composed application.");
        return residual;
    }

    private static string BuildCacheKey(string order, IReadOnlyList<ComposeEntry> ordered)
    {
        var builder = new StringBuilder(order);
        foreach (var entry in ordered)
        {
            var transform = entry.Transform;
            builder.Append('|').Append(entry.Port).Append(':')
                .Append(transform.SourceFrame).Append('>').Append(transform.TargetFrame)
                .Append(':').Append(transform.SourceUnit).Append('>').Append(transform.TargetUnit).Append(':');
            foreach (var value in transform.Matrix)
                builder.Append(value.ToString("R", CultureInfo.InvariantCulture)).Append(',');
        }
        return builder.ToString();
    }
}
