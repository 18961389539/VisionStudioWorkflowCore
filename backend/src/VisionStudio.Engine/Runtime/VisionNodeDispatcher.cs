using System.Diagnostics;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// 节点执行入口。
/// </summary>
/// <param name="registry">节点注册表。</param>
/// <param name="durations">
/// 可选的每节点耗时统计。**默认 null**：绝大多数单元测试与嵌入式用法不需要它，
/// 加一个必填参数会逼着几十个调用点凭空构造一个从不使用的对象。
/// 宿主在 DI 里注册 <see cref="NodeDurationStatistics"/> 后它会被自动注入。
/// </param>
public sealed class VisionNodeDispatcher(
    VisionNodeRegistry registry,
    NodeDurationStatistics? durations = null,
    ExecutionConcurrencyLimiter? concurrency = null,
    int defaultQueueTimeoutMs = 0)
{
    private readonly NodePortCompatibility _portCompatibility = new();
    private readonly NodeInputResolver _inputResolver = new(new NodePortCompatibility());
    private readonly NodeExecutorRegistry _executorRegistry = new(registry);
    private readonly NodeTimeoutManager _timeoutManager = new(concurrency, defaultQueueTimeoutMs);

    public IReadOnlyDictionary<string, VisionValue> ResolveInputs(VisionWorkflowData data, NodeDefinition node)
        => _inputResolver.ResolveInputs(data, node, registry);

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeDefinition node,
        IReadOnlyDictionary<string, VisionValue> inputs,
        string? workflowScope,
        CancellationToken cancellationToken)
        => ExecuteAsync(node, inputs, workflowScope, cancellationToken, runId: null);

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeDefinition node,
        IReadOnlyDictionary<string, VisionValue> inputs,
        string? workflowScope,
        CancellationToken cancellationToken,
        string? runId,
        IModelAssetSource? modelAssets = null)
        => ExecuteAsync(node, inputs, workflowScope, cancellationToken, runId, modelAssets, null, false);

    internal async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeDefinition node,
        IReadOnlyDictionary<string, VisionValue> inputs,
        string? workflowScope,
        CancellationToken cancellationToken,
        string? runId,
        IModelAssetSource? modelAssets,
        string? workflowId,
        bool isDebugRun,
        string? enclosingLoopId = null,
        int? loopIteration = null,
        int? loopTotal = null,
        double? loopElapsedMs = null,
        bool dryRun = false,
        int defaultNodeTimeoutMs = 0,
        int queueTimeoutMs = 0,
        Func<IVisionImage>? injectedFrameFactory = null)
    {
        var registration = _executorRegistry.Require(node.Type);
        var ports = _portCompatibility.Ports(registration.Catalog);
        NodeParameterValidator.ValidateInputs(node, registration.Catalog, ports.Inputs, inputs);
        // 标准遥测（2026-11-12）：无监听者时 StartActivity 返回 null，不建对象、不改变控制流。
        // 放在 ValidateInputs 之后：端口校验失败属于"调用方接错线"，不该算一次节点执行。
        using var activity = EngineTelemetry.ActivitySource.StartActivity("node.execute");
        activity?.SetTag("vision.node.id", node.Id);
        activity?.SetTag("vision.node.type", node.Type);
        if (dryRun) activity?.SetTag("vision.node.dry_run", true);
        if (runId is not null) activity?.SetTag("vision.run.id", runId);
        if (workflowScope is not null) activity?.SetTag("vision.scope", workflowScope);
        var started = Stopwatch.GetTimestamp();
        var timeoutMs = _timeoutManager.ResolveTimeoutMs(node, defaultNodeTimeoutMs);
        var timedOut = false;
        var failed = false;
        NodeExecutorResult result;
        try
        {
            if (dryRun)
            {
                result = NodeExecutorRegistry.ExecuteDryRun(node, registration.Catalog, inputs);
            }
            else
            {
                NodeExecutorRegistry.EnsureExecutorAvailable(node.Type);
                cancellationToken.ThrowIfCancellationRequested();
                var context = new NodeExecutionContext(inputs, workflowScope, runId, modelAssets)
                {
                    WorkflowId = workflowId,
                    IsDebugRun = isDebugRun,
                    EnclosingLoopId = enclosingLoopId,
                    LoopIteration = loopIteration,
                    LoopTotal = loopTotal,
                    LoopElapsedMs = loopElapsedMs,
                    InjectedFrameFactory = injectedFrameFactory
                };
                result = await _timeoutManager.ExecuteWithTimeoutAsync(
                    registration,
                    node,
                    context,
                    timeoutMs,
                    queueTimeoutMs,
                    cancellationToken,
                    activity);
            }
        }
        catch (Exception ex) when (!Algorithms.VisionAlgorithmRuntime.SupportsJLVision &&
            NodeExecutorRegistry.IsJlVisionNativeLoadFailure(ex))
        {
            var message = $"Node '{node.Type}' requires JLVision on Windows x64 for this configuration.";
            failed = true;
            activity?.SetStatus(ActivityStatusCode.Error, message);
            throw new PlatformNotSupportedException(message, ex);
        }
        catch (NodeTimeoutException)
        {
            timedOut = true;
            failed = true;
            activity?.SetTag("vision.node.timed_out", true);
            activity?.SetStatus(ActivityStatusCode.Error, "node timeout");
            throw;
        }
        catch (Exception ex)
        {
            failed = true;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            durations?.Record(node.Type, elapsedMs, timeoutMs, timedOut);
            if (!dryRun) ObservabilitySignals.RecordNode(node.Type, elapsedMs, failed, timedOut);
            activity?.SetTag("vision.node.duration_ms", elapsedMs);
        }
        try
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            result = NodeOutputContracts.Telemetry(node, registration.Catalog, result, elapsedMs);
            result = Nodes.DefectContract.PostProcess(node, registration.Catalog, result, elapsedMs);
            result = MeasurementResultContract.Enrich(node, registration.Catalog, result);
            result = AttachImageCoordinateFrames(node, registration.Catalog, inputs, result);
            NodeParameterValidator.ValidateOutputs(node, registration.Catalog, ports.Outputs, result.Outputs);
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            NodeTimeoutManager.DisposeReturnedResources(inputs, result);
            throw;
        }
    }

    private static NodeExecutorResult AttachImageCoordinateFrames(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlyDictionary<string, VisionValue> inputs,
        NodeExecutorResult result)
    {
        // 帧语义来自目录声明（内置与插件同一路径）：宿主不再按节点类型字符串猜测。
        var rule = NodeFrameSemantics.Resolve(node, catalog);
        var imageInputPort = rule?.InputPort ?? "image";
        var inputFrame = TryGetImageFrame(inputs, imageInputPort);
        var outputFrame = NodeFrameSemantics.ImageFrameKey(
            node.Id,
            rule,
            port => TryGetImageFrame(inputs, port),
            port => inputs.TryGetValue(port, out var value) && value.Value is VisionTransform2D transform
                ? transform.TargetFrame
                : null) ?? inputFrame ?? $"image:{node.Id}:source";

        Dictionary<string, VisionValue>? rewrittenOutputs = null;
        var declaredOutputs = catalog.Outputs;
        for (var index = 0; index < declaredOutputs.Count; index++)
        {
            var port = declaredOutputs[index];
            if (port.DataType != VisionDataType.Image) continue;
            if (!result.Outputs.TryGetValue(port.Name, out var value) || value.Value is not VisionImage image)
                continue;
            var inputImage = inputs.TryGetValue(imageInputPort, out var inputValue) ? inputValue.Value : null;
            if (!ReferenceEquals(image, inputImage))
            {
                image.SetCoordinateFrame(outputFrame);
                if (inputImage is VisionImage sourceImage)
                    image.InheritMetadataFrom(sourceImage);
            }
        }

        if (rule is not null
            && rule.Transform != NodeTransformFramePolicy.None
            && result.Outputs.TryGetValue("transform", out var transformValue)
            && transformValue.Value is VisionTransform2D transform)
        {
            var resolved = NodeFrameSemantics.ResolveTransformFrames(
                node.Id,
                rule,
                port => TryGetImageFrame(inputs, port),
                port => TryGetImageFrame(inputs, port),
                outputFrame);

            if (resolved is { } endpoints)
            {
                var framedTransform = transform with
                {
                    SourceFrame = endpoints.SourceFrame,
                    TargetFrame = endpoints.TargetFrame
                };
                rewrittenOutputs = result.Outputs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                rewrittenOutputs["transform"] = VisionValue.Transform(framedTransform);
            }
        }

        return rewrittenOutputs is null ? result : result with { Outputs = rewrittenOutputs };
    }

    private static string? TryGetImageFrame(IReadOnlyDictionary<string, VisionValue> inputs, string port)
    {
        if (!inputs.TryGetValue(port, out var value) || value.Type != VisionDataType.Image)
            return null;
        return value.Value is VisionImage image ? image.CoordinateFrame : "CurrentImage";
    }

    public static bool AreCompatible(VisionDataType source, VisionDataType target)
        => NodePortCompatibility.AreCompatible(source, target);
}
