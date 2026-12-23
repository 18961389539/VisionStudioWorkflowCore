using System.Diagnostics;
using System.Runtime.CompilerServices;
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
    private sealed record PortNameIndex(
        IReadOnlyDictionary<string, PortDescriptor> Inputs,
        IReadOnlyDictionary<string, PortDescriptor> Outputs);

    /// <summary>
    /// 目录条目的端口名索引，按引用弱缓存：每个节点每次执行都要校验输入/输出端口，
    /// 线性查找会为每个端口值付出一次 LINQ 枚举。目录条目是稳定单例，缓存随注册表回收。
    /// </summary>
    private readonly ConditionalWeakTable<NodeCatalogItem, PortNameIndex> _portIndex = new();

    private PortNameIndex Ports(NodeCatalogItem catalog)
        => _portIndex.GetValue(catalog, static item => new PortNameIndex(
            BuildPortIndex(item.Inputs),
            BuildPortIndex(item.Outputs)));

    private static Dictionary<string, PortDescriptor> BuildPortIndex(IReadOnlyList<PortDescriptor> ports)
    {
        var index = new Dictionary<string, PortDescriptor>(ports.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < ports.Count; i++)
        {
            var port = ports[i];
            index[port.Name] = port;
        }
        return index;
    }

    public IReadOnlyDictionary<string, VisionValue> ResolveInputs(VisionWorkflowData data, NodeDefinition node)
        => ResolveInputs(node, data.IncomingDataEdges(node.Id), data.OutputsByNode, registry);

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
        var registration = registry.Require(node.Type);
        var ports = Ports(registration.Catalog);
        ValidateInputs(node, registration.Catalog, ports.Inputs, inputs);
        // 标准遥测（2026-11-12）：无监听者时 StartActivity 返回 null，不建对象、不改变控制流。
        // 放在 ValidateInputs 之后：端口校验失败属于"调用方接错线"，不该算一次节点执行。
        using var activity = EngineTelemetry.ActivitySource.StartActivity("node.execute");
        activity?.SetTag("vision.node.id", node.Id);
        activity?.SetTag("vision.node.type", node.Type);
        if (dryRun) activity?.SetTag("vision.node.dry_run", true);
        if (runId is not null) activity?.SetTag("vision.run.id", runId);
        if (workflowScope is not null) activity?.SetTag("vision.scope", workflowScope);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var timeoutMs = NodeTimeoutPolicy.Resolve(node);
        if (timeoutMs == 0 && defaultNodeTimeoutMs > 0)
            timeoutMs = NodeTimeoutPolicy.Normalize(defaultNodeTimeoutMs);
        var timedOut = false;
        var failed = false;
        NodeExecutorResult result;
        try
        {
            if (dryRun)
            {
                result = DryRunSideEffectExecutor.Execute(node, registration.Catalog, inputs);
            }
            else
            {
                if (!Algorithms.VisionAlgorithmRuntime.SupportsJLVision &&
                    node.Type.StartsWith("jlvision.", StringComparison.OrdinalIgnoreCase))
                    throw new PlatformNotSupportedException($"Node '{node.Type}' requires JLVision on Windows x64.");

                if (Algorithms.VisionAlgorithmRuntime.RequiredPackageForNode(node.Type) is { } requiredPackage)
                {
                    var pkgStatus = AlgorithmPackageRegistry.Default.ListStatuses()
                        .FirstOrDefault(s => s.Id.Equals(requiredPackage, StringComparison.OrdinalIgnoreCase));
                    if (pkgStatus is not null && pkgStatus.State == AlgorithmPackageState.Unlicensed)
                        throw new InvalidOperationException($"[algorithm-license-required] Node '{node.Type}' requires a commercial license for algorithm package '{requiredPackage}': {pkgStatus.LicenseError ?? "unlicensed"}.");
                    if (pkgStatus is not null && pkgStatus.State != AlgorithmPackageState.Loaded)
                        throw new InvalidOperationException($"[algorithm-package-unavailable] Node '{node.Type}' requires algorithm package '{requiredPackage}' (state={pkgStatus.State}): {pkgStatus.LoadError ?? "unavailable"}.");
                }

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
                result = await ExecuteWithTimeoutAsync(
                    registration,
                    node,
                    context,
                    timeoutMs,
                    queueTimeoutMs > 0 ? queueTimeoutMs : defaultQueueTimeoutMs,
                    cancellationToken,
                    activity);
            }
        }
        catch (Exception ex) when (!Algorithms.VisionAlgorithmRuntime.SupportsJLVision &&
            IsJlVisionNativeLoadFailure(ex))
        {
            // Shared executors reach JLVision types on some parameter combinations. Missing native
            // or managed JLVision assemblies are a platform limitation, not a node bug.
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
            // 只统计、不改变任何控制流：耗时样本用于给 __timeoutMs 选值（见 NodeDurationStatistics）。
            // 放在 finally 里是为了把"超时"和"抛异常"两类执行也计入——恰恰是最需要被看到的样本。
            // 干跑不进入统一观测，避免设计器预览把现场耗时分布带偏。
            var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            durations?.Record(
                node.Type,
                elapsedMs,
                timeoutMs,
                timedOut);
            if (!dryRun) ObservabilitySignals.RecordNode(node.Type, elapsedMs, failed, timedOut);
            activity?.SetTag("vision.node.duration_ms", elapsedMs);
        }
        try
        {
            result = NodeOutputContracts.Telemetry(node, registration.Catalog, result, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            // 缺陷统一契约（2026-12-18）：在 ValidateOutputs 之前把 found/confirmed/passed 与几何
            // 汇总补齐到目录声明的统一端口，节点未给出的字段由契约推导，节点已给出的保留原值。
            result = VisionStudio.Engine.Nodes.DefectContract.PostProcess(node, registration.Catalog, result,
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            // 测量统一结果模型（2026-12-18）：在 ValidateOutputs 之前补齐 found/passed/value/unit/...
            // 及 diagnosticsJson，节点已有的同名字段保持原语义。
            result = MeasurementResultContract.Enrich(node, registration.Catalog, result);
            result = AttachImageCoordinateFrames(node, registration.Catalog, inputs, result);
            ValidateOutputs(node, registration.Catalog, ports.Outputs, result.Outputs);
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            // A rejected contract must release returned resources before they enter the run's ownership table.
            var released = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var value in result.Outputs.Values)
                if (value.Value is IDisposable disposable && released.Add(disposable)
                    && !inputs.Values.Any(input => ReferenceEquals(input.Value, disposable)))
                    try { disposable.Dispose(); } catch { /* preserve the contract error */ }
            throw;
        }
    }

    private static bool IsJlVisionNativeLoadFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException) return false;
            if (current is DllNotFoundException or FileNotFoundException or TypeLoadException
                or BadImageFormatException or TypeInitializationException)
            {
                var text = current.Message + " " + current;
                if (text.Contains("JLVisionCore", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("JLVisionLib", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("VisionStudio.Algorithms.JLVision", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 执行一次节点，并在节点声明了 <c>__timeoutMs</c> 时套一层节点级预算。
    ///
    /// 资源调度口径（2026-12 完善）：
    /// - <b>GPU 先行获取</b>：GPU 节点在排队等待显卡期间不占用 CPU 名额，避免 GPU 排队阻塞普通（CPU）节点；
    /// - <b>队列等待超时</b>（queueTimeoutMs）与<b>节点执行超时</b>（timeoutMs）分离：排队有界，
    ///   执行预算只覆盖算法执行本身，不再被排队时间隐性侵蚀；
    /// - <b>逐节点记录</b> QueueTimeMs / ExecutionTimeMs / TotalTimeMs / CpuTimeMs / GpuTimeMs /
    ///   MemoryAllocatedBytes，写入 <c>node.execute</c> span 标签，供 NodeSpanBuffer / OTLP 消费。
    ///
    /// 未注入并发闸门且未声明超时时走原路径，保证既有流程零行为变化。
    /// </summary>
    private async ValueTask<NodeExecutorResult> ExecuteWithTimeoutAsync(
        VisionNodeRegistration registration,
        NodeDefinition node,
        NodeExecutionContext context,
        int timeoutMs,
        int queueTimeoutMs,
        CancellationToken cancellationToken,
        Activity? activity)
    {
        // CPU/GPU 并发闸门：未注入 concurrency 时保持既有“不额外限制”的行为，零开销。
        IExecutionSlot? cpuSlot = null;
        IExecutionSlot? gpuSlot = null;
        var queueStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long cpuHeldAt = 0;
        long gpuHeldAt = 0;
        try
        {
            if (concurrency is not null)
            {
                // GPU 优先：先申请 GPU，GPU 排队期间不持有 CPU 名额；GPU 到手后再申请 CPU 执行槽。
                if (registration.Catalog.Capabilities?.RequiresGpu == true)
                {
                    gpuSlot = await concurrency
                        .AcquireAsync(ExecutionResourceKind.Gpu, cancellationToken, queueTimeoutMs)
                        .ConfigureAwait(false);
                    gpuHeldAt = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                cpuSlot = await concurrency
                    .AcquireAsync(ExecutionResourceKind.Cpu, cancellationToken, queueTimeoutMs)
                    .ConfigureAwait(false);
                cpuHeldAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            var queueMs = System.Diagnostics.Stopwatch.GetElapsedTime(queueStart).TotalMilliseconds;
            activity?.SetTag("vision.node.queue_time_ms", queueMs);

            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var executionStart = System.Diagnostics.Stopwatch.GetTimestamp();
            NodeExecutorResult result;
            if (timeoutMs == 0)
            {
                result = await registration.ExecuteAsync(context, node, cancellationToken);
            }
            else
            {
                using var nodeBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                nodeBudget.CancelAfter(timeoutMs);
                try
                {
                    result = await registration.ExecuteAsync(context, node, nodeBudget.Token);
                    // 同步或未轮询取消令牌的原生调用可能在超时后才返回结果：按节点超时处理并释放产出资源。
                    if (!cancellationToken.IsCancellationRequested && nodeBudget.IsCancellationRequested)
                    {
                        DisposeReturnedResources(context.Inputs, result);
                        throw new NodeTimeoutException(node.Type, timeoutMs, System.Diagnostics.Stopwatch.GetElapsedTime(executionStart));
                    }
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && nodeBudget.IsCancellationRequested)
                {
                    // 只有"外层没取消、我们的预算到期"才归因为节点超时；整轮超时仍走原有的取消路径，
                    // 否则会被误报成某个节点的责任。
                    throw new NodeTimeoutException(node.Type, timeoutMs, System.Diagnostics.Stopwatch.GetElapsedTime(executionStart), ex);
                }
            }

            if (activity is not null)
            {
                var executionMs = System.Diagnostics.Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds;
                var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                activity.SetTag("vision.node.execution_time_ms", executionMs);
                activity.SetTag("vision.node.total_time_ms", queueMs + executionMs);
                activity.SetTag("vision.node.cpu_time_ms",
                    cpuHeldAt > 0 ? System.Diagnostics.Stopwatch.GetElapsedTime(cpuHeldAt).TotalMilliseconds : 0d);
                activity.SetTag("vision.node.gpu_time_ms",
                    gpuHeldAt > 0 ? System.Diagnostics.Stopwatch.GetElapsedTime(gpuHeldAt).TotalMilliseconds : 0d);
                activity.SetTag("vision.node.memory_allocated_bytes", allocatedBytes);
            }
            return result;
        }
        finally
        {
            gpuSlot?.Dispose();
            cpuSlot?.Dispose();
        }
    }

    private static void DisposeReturnedResources(IReadOnlyDictionary<string, VisionValue> inputs, NodeExecutorResult result)
    {
        var released = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var value in result.Outputs.Values)
            if (value.Value is IDisposable disposable && released.Add(disposable)
                && !inputs.Values.Any(input => ReferenceEquals(input.Value, disposable)))
                try { disposable.Dispose(); } catch { /* preserve NodeTimeoutException */ }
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

    private Dictionary<string, VisionValue> ResolveInputs(
        NodeDefinition node,
        IReadOnlyList<EdgeDefinition> incomingDataEdges,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, VisionValue>> outputsByNode,
        VisionNodeRegistry registry)
    {
        var result = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase);
        var targetCatalog = registry.Require(node.Type).Catalog;
        var ports = Ports(targetCatalog).Inputs;

        foreach (var edge in incomingDataEdges)
        {
            if (!ports.TryGetValue(edge.TargetPort, out var expected))
                throw new InvalidOperationException($"Input port '{edge.TargetPort}' does not exist on node type '{node.Type}'.");

            if (!outputsByNode.TryGetValue(edge.SourceNodeId, out var sourceOutputs))
            {
                // 回边（loop condition）在首轮尚未执行：可选输入按"未接线"处理，
                // 必填输入仍然报错，避免把真正的接线错误吞掉。
                if (!expected.IsRequired(node, targetCatalog)) continue;
                throw new InvalidOperationException($"Source node '{edge.SourceNodeId}' has not executed.");
            }
            if (!sourceOutputs.TryGetValue(edge.SourcePort, out var value))
            {
                if (!expected.IsRequired(node, targetCatalog)) continue;
                throw new InvalidOperationException($"Output '{edge.SourcePort}' does not exist on '{edge.SourceNodeId}'.");
            }

            if (!AreCompatible(value.Type, expected.DataType))
                throw new InvalidOperationException($"Runtime type mismatch on {edge.SourceNodeId}.{edge.SourcePort} -> {node.Id}.{edge.TargetPort}: {value.Type} -> {expected.DataType}.");

            if (!result.TryAdd(expected.Name, value))
                throw new InvalidOperationException($"Input '{node.Id}.{expected.Name}' has multiple data sources. One source per data input is required.");
        }

        ValidateInputs(node, targetCatalog, ports, result);
        return result;
    }

    private static void ValidateInputs(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlyDictionary<string, PortDescriptor> portsByName,
        IReadOnlyDictionary<string, VisionValue> inputs)
    {
        var declared = catalog.Inputs;
        for (var index = 0; index < declared.Count; index++)
        {
            var required = declared[index];
            if (required.DataType == VisionDataType.Control || !required.IsRequired(node, catalog)) continue;
            if (!inputs.ContainsKey(required.Name))
                throw new InvalidOperationException($"Required input '{node.Id}.{required.Name}' ({required.DataType}) is not connected.");
        }
        foreach (var input in inputs)
        {
            if (!portsByName.TryGetValue(input.Key, out var port))
                throw new InvalidOperationException($"Input port '{input.Key}' does not exist on node type '{node.Type}'.");
            if (!AreCompatible(input.Value.Type, port.DataType))
                throw new InvalidOperationException($"Runtime type mismatch on {node.Id}.{input.Key}: {input.Value.Type} -> {port.DataType}.");
        }
    }

    private static void ValidateOutputs(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlyDictionary<string, PortDescriptor> portsByName,
        IReadOnlyDictionary<string, VisionValue> outputs)
    {
        var declared = catalog.Outputs;
        for (var index = 0; index < declared.Count; index++)
        {
            var required = declared[index];
            if (required.DataType == VisionDataType.Control || !required.IsRequired(node, catalog)) continue;
            if (!outputs.ContainsKey(required.Name))
                throw new InvalidOperationException($"Executor '{node.Type}' did not return required output '{required.Name}' on node '{node.Id}'.");
        }
        foreach (var output in outputs)
        {
            if (!portsByName.TryGetValue(output.Key, out var port))
                throw new InvalidOperationException($"Executor '{node.Type}' returned undeclared output '{output.Key}'.");
            if (!AreCompatible(output.Value.Type, port.DataType))
                throw new InvalidOperationException($"Executor '{node.Type}' returned {output.Value.Type} on '{output.Key}', catalog declares {port.DataType}.");
            ValidateOutputNumericAndFrameContract(node.Type, node.Id, output.Key, output.Value);
        }
    }

    private static void ValidateOutputNumericAndFrameContract(string nodeType, string nodeId, string portName, VisionValue value)
    {
        void RequireFinite(double number, string label)
        {
            if (!double.IsFinite(number))
                throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted non-finite value {number} on '{label}'. NaN and Infinity cannot pass downstream.");
        }

        void RequireNonEmptyFrame(string? frame, string label)
        {
            if (string.IsNullOrWhiteSpace(frame))
                throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted an empty coordinate frame on '{label}'. Empty string cannot represent a missing coordinate frame.");
        }

        switch (value.Type)
        {
            case VisionDataType.Double:
                RequireFinite(value.Require<double>(portName), portName);
                break;
            case VisionDataType.Point2D:
            {
                var p = value.Require<VisionPoint2D>(portName);
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                break;
            }
            case VisionDataType.Line2D:
            {
                var l = value.Require<VisionLine2D>(portName);
                RequireFinite(l.Start.X, $"{portName}.start.x");
                RequireFinite(l.Start.Y, $"{portName}.start.y");
                RequireFinite(l.End.X, $"{portName}.end.x");
                RequireFinite(l.End.Y, $"{portName}.end.y");
                break;
            }
            case VisionDataType.Pose2D:
            {
                var pose = value.Require<VisionPose2D>(portName);
                RequireFinite(pose.X, $"{portName}.x");
                RequireFinite(pose.Y, $"{portName}.y");
                RequireFinite(pose.ThetaDeg, $"{portName}.thetaDeg");
                break;
            }
            case VisionDataType.Circle:
            {
                var c = value.Require<VisionCircle>(portName);
                RequireFinite(c.X, $"{portName}.x");
                RequireFinite(c.Y, $"{portName}.y");
                RequireFinite(c.Radius, $"{portName}.radius");
                break;
            }
            case VisionDataType.Rectangle2D:
            {
                var r = value.Require<VisionRectangle2D>(portName);
                RequireFinite(r.X, $"{portName}.x");
                RequireFinite(r.Y, $"{portName}.y");
                RequireFinite(r.Width, $"{portName}.width");
                RequireFinite(r.Height, $"{portName}.height");
                RequireFinite(r.AngleDeg, $"{portName}.angleDeg");
                break;
            }
            case VisionDataType.Transform2D:
            {
                var t = value.Require<VisionTransform2D>(portName);
                RequireNonEmptyFrame(t.SourceFrame, $"{portName}.sourceFrame");
                RequireNonEmptyFrame(t.TargetFrame, $"{portName}.targetFrame");
                foreach (var entry in t.Matrix) RequireFinite(entry, $"{portName}.matrix");
                break;
            }
            case VisionDataType.Transform3D:
            {
                var t = value.Require<VisionTransform3D>(portName);
                RequireNonEmptyFrame(t.SourceFrame, $"{portName}.sourceFrame");
                RequireNonEmptyFrame(t.TargetFrame, $"{portName}.targetFrame");
                foreach (var entry in t.Matrix) RequireFinite(entry, $"{portName}.matrix");
                break;
            }
            case VisionDataType.CoordinatePoint2D:
            {
                var p = value.Require<VisionCoordinatePoint2D>(portName);
                RequireNonEmptyFrame(p.Frame, $"{portName}.frame");
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                RequireFinite(p.Z, $"{portName}.z");
                break;
            }
            case VisionDataType.CoordinatePoint3D:
            {
                var p = value.Require<VisionCoordinatePoint3D>(portName);
                RequireNonEmptyFrame(p.Frame, $"{portName}.frame");
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                RequireFinite(p.Z, $"{portName}.z");
                break;
            }
            case VisionDataType.CoordinatePose2D:
            {
                var p = value.Require<VisionCoordinatePose2D>(portName);
                RequireNonEmptyFrame(p.Frame, $"{portName}.frame");
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                RequireFinite(p.Z, $"{portName}.z");
                RequireFinite(p.ThetaDeg, $"{portName}.thetaDeg");
                break;
            }
            case VisionDataType.CoordinatePose3D:
            {
                var p = value.Require<VisionCoordinatePose3D>(portName);
                RequireNonEmptyFrame(p.Frame, $"{portName}.frame");
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                RequireFinite(p.Z, $"{portName}.z");
                RequireFinite(p.Qw, $"{portName}.qw");
                RequireFinite(p.Qx, $"{portName}.qx");
                RequireFinite(p.Qy, $"{portName}.qy");
                RequireFinite(p.Qz, $"{portName}.qz");
                var norm = Math.Sqrt(p.Qw * p.Qw + p.Qx * p.Qx + p.Qy * p.Qy + p.Qz * p.Qz);
                if (Math.Abs(norm - 1) > 1e-6)
                    throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted a non-unit quaternion (|q|={norm:0.######}) on '{portName}'. CoordinatePose3D requires a unit quaternion.");
                break;
            }
            case VisionDataType.CoordinateLine2D:
            {
                var l = value.Require<VisionCoordinateLine2D>(portName);
                RequireNonEmptyFrame(l.Start.Frame, $"{portName}.start.frame");
                RequireNonEmptyFrame(l.End.Frame, $"{portName}.end.frame");
                RequireFinite(l.Start.X, $"{portName}.start.x");
                RequireFinite(l.Start.Y, $"{portName}.start.y");
                RequireFinite(l.End.X, $"{portName}.end.x");
                RequireFinite(l.End.Y, $"{portName}.end.y");
                break;
            }
            case VisionDataType.CoordinateLine3D:
            {
                var l = value.Require<VisionCoordinateLine3D>(portName);
                RequireNonEmptyFrame(l.Start.Frame, $"{portName}.start.frame");
                RequireNonEmptyFrame(l.End.Frame, $"{portName}.end.frame");
                RequireFinite(l.Start.X, $"{portName}.start.x");
                RequireFinite(l.Start.Y, $"{portName}.start.y");
                RequireFinite(l.Start.Z, $"{portName}.start.z");
                RequireFinite(l.End.X, $"{portName}.end.x");
                RequireFinite(l.End.Y, $"{portName}.end.y");
                RequireFinite(l.End.Z, $"{portName}.end.z");
                break;
            }
            case VisionDataType.RobotTarget2D:
            {
                var target = value.Require<VisionRobotTarget2D>(portName);
                RequireNonEmptyFrame(target.Frame, $"{portName}.frame");
                RequireFinite(target.X, $"{portName}.x");
                RequireFinite(target.Y, $"{portName}.y");
                RequireFinite(target.RDeg, $"{portName}.rDeg");
                break;
            }
            case VisionDataType.Measurement:
                RequireFinite(value.Require<VisionMeasurement>(portName).Value, $"{portName}.value");
                break;
            case VisionDataType.NumberList:
            {
                var list = value.Require<IReadOnlyList<double>>(portName);
                for (var i = 0; i < list.Count; i++) RequireFinite(list[i], $"{portName}[{i}]");
                break;
            }
            case VisionDataType.PointList:
            {
                var list = value.Require<IReadOnlyList<VisionPoint2D>>(portName);
                for (var i = 0; i < list.Count; i++)
                {
                    RequireFinite(list[i].X, $"{portName}[{i}].x");
                    RequireFinite(list[i].Y, $"{portName}[{i}].y");
                }
                break;
            }
            case VisionDataType.DetectionList:
            {
                var list = value.Require<IReadOnlyList<VisionDetection>>(portName);
                for (var i = 0; i < list.Count; i++)
                {
                    var d = list[i];
                    RequireFinite(d.X, $"{portName}[{i}].x");
                    RequireFinite(d.Y, $"{portName}[{i}].y");
                    RequireFinite(d.Width, $"{portName}[{i}].width");
                    RequireFinite(d.Height, $"{portName}[{i}].height");
                    RequireFinite(d.Area, $"{portName}[{i}].area");
                    RequireFinite(d.Perimeter, $"{portName}[{i}].perimeter");
                    RequireFinite(d.Circularity, $"{portName}[{i}].circularity");
                    if (d.Confidence is { } conf) RequireFinite(conf, $"{portName}[{i}].confidence");
                    if (d.CoordinateFrame is not null && string.IsNullOrWhiteSpace(d.CoordinateFrame))
                        throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted an empty CoordinateFrame on '{portName}[{i}]'. Use null or a non-empty frame name.");
                }
                break;
            }
            case VisionDataType.Contour:
            {
                var contours = value.Require<IReadOnlyList<VisionContour>>(portName);
                for (var i = 0; i < contours.Count; i++)
                {
                    var c = contours[i];
                    if (c.CoordinateFrame is not null && string.IsNullOrWhiteSpace(c.CoordinateFrame))
                        throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted an empty CoordinateFrame on '{portName}[{i}]'. Use null or a non-empty frame name.");
                    RequireFinite(c.Area, $"{portName}[{i}].area");
                    RequireFinite(c.Perimeter, $"{portName}[{i}].perimeter");
                    RequireFinite(c.Circularity, $"{portName}[{i}].circularity");
                    for (var j = 0; j < c.Points.Count; j++)
                    {
                        RequireFinite(c.Points[j].X, $"{portName}[{i}].points[{j}].x");
                        RequireFinite(c.Points[j].Y, $"{portName}[{i}].points[{j}].y");
                    }
                }
                break;
            }
            case VisionDataType.Region:
                RequireNonEmptyFrame(value.Require<VisionRegion>(portName).CoordinateSystem, $"{portName}.coordinateSystem");
                break;
            case VisionDataType.String when portName is "frame" or "sourceFrame" or "targetFrame" or "coordinateFrame":
                RequireNonEmptyFrame(value.Require<string>(portName), portName);
                break;
        }
    }

    public static bool AreCompatible(VisionDataType source, VisionDataType target)
    {
        if (source == VisionDataType.Control || target == VisionDataType.Control)
            return source == target;
        return source == target || source == VisionDataType.Any || target == VisionDataType.Any ||
            (source == VisionDataType.Integer && target == VisionDataType.Double);
    }
}
