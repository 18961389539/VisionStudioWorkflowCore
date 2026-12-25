using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class AcquireImageNode(CameraManager cameraManager, IReplayInputResolver? replayInput = null) : IVisionNodeExecutor
{
    public string Type => "image.acquire";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        if (context.InjectedFrameFactory is { } injectedFactory)
        {
            var injected = injectedFactory() as VisionImage
                ?? throw new InvalidOperationException("Injected shadow frame must be a VisionImage.");
            return NodeOutputContracts.CreateOwnedResult(injected, () =>
            {
                // 影子注入帧的来源标识；与节点参数默认相机（virtual-1）解耦，
                // 避免把影子运行上下文误写成 catalog 的参数默认值。
                var shadowCameraId = node.Parameters is not null
                    && node.Parameters.TryGetValue("cameraId", out var configuredCamera)
                    && configuredCamera.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(configuredCamera.GetString())
                        ? configuredCamera.GetString()!
                        : "shadow-shared-frame";
                var shadowTimestamp = DateTimeOffset.UtcNow.ToString("O");
                var shadowDiag = CoordinateValidation.Diagnostics(Type,
                    ("cameraId", shadowCameraId), ("shadowInjected", true),
                    ("width", injected.Width), ("height", injected.Height));
                return new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(injected),
                        ["sequence"] = VisionValue.Integer(0),
                        ["timestamp"] = VisionValue.String(shadowTimestamp),
                        ["cameraId"] = VisionValue.String(shadowCameraId),
                        ["width"] = VisionValue.Integer(injected.Width),
                        ["height"] = VisionValue.Integer(injected.Height),
                        ["diagnostics"] = VisionValue.String(shadowDiag)
                    },
                    new Dictionary<string, object?>
                    {
                        ["camera"] = shadowCameraId,
                        ["size"] = $"{injected.Width}x{injected.Height}",
                        ["shadowInjected"] = true,
                        ["diagnostics"] = shadowDiag
                    });
            }, cancellationToken);
        }

        var replayInputPath = node.GetString("__replayInputPath", string.Empty);
        if (!string.IsNullOrWhiteSpace(replayInputPath))
        {
            // 回放读盘是宿主能力，不是工作流能力：文档里的路径必须由宿主授权器放行，
            // 否则外部导入的流程 JSON 可以借 image.acquire 读取任意本地文件。
            var full = replayInput?.Resolve(replayInputPath)
                ?? throw new InvalidOperationException(
                    "Offline replay input is not authorized for this run. __replayInputPath is injected by the host replay pipeline; a workflow document cannot enable local file reads.");
            if (!File.Exists(full)) throw new FileNotFoundException("Offline replay input image was not found.", full);
            // 回放文件由宿主授权，但授权只说明“可读”，不代表“可无限制解码”：
            // 先按文件体积拦截压缩炸弹，再在解码后立即检查尺寸与总像素，失败路径都释放 Mat。
            var replayMaxBytes = node.GetInt("__replayMaxBytes", 256 * 1024 * 1024);
            if (replayMaxBytes is < 1024 or > 1_000_000_000)
                throw new InvalidOperationException("image.acquire __replayMaxBytes must be within 1024..1000000000.");
            var replayMaxPixels = node.GetInt("__replayMaxPixels", 64_000_000);
            if (replayMaxPixels is < 1000 or > 500_000_000)
                throw new InvalidOperationException("image.acquire __replayMaxPixels must be within 1000..500000000.");
            var replayMaxAxis = node.GetInt("__replayMaxAxis", 32768);
            if (replayMaxAxis is < 1024 or > 65536)
                throw new InvalidOperationException("image.acquire __replayMaxAxis must be within 1024..65536.");
            var replayLength = new FileInfo(full).Length;
            if (replayLength > replayMaxBytes)
                throw new InvalidDataException(
                    $"image.acquire.replayFileBudgetExceeded: replay file '{Path.GetFileName(full)}' is {replayLength} bytes, above __replayMaxBytes={replayMaxBytes}.");
            OpenCvSharp.Mat mat;
            try
            {
                mat = OpenCvSharp.Cv2.ImRead(full, OpenCvSharp.ImreadModes.Unchanged);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidDataException(
                    $"image.acquire.replayDecodeFailed: replay file '{Path.GetFileName(full)}' could not be decoded: {ex.Message}", ex);
            }
            if (mat.Empty())
            {
                mat.Dispose();
                throw new InvalidDataException(
                    $"image.acquire.replayDecodeFailed: replay file '{Path.GetFileName(full)}' is truncated or not a supported image.");
            }
            if (mat.Width > replayMaxAxis || mat.Height > replayMaxAxis || (long)mat.Width * mat.Height > replayMaxPixels)
            {
                var decodedWidth = mat.Width;
                var decodedHeight = mat.Height;
                mat.Dispose();
                throw new InvalidDataException(
                    $"image.acquire.replayPixelBudgetExceeded: replay image is {decodedWidth}x{decodedHeight} ({(long)decodedWidth * decodedHeight} px), above axis limit {replayMaxAxis} or __replayMaxPixels={replayMaxPixels}.");
            }
            var replayImage = VisionImage.Own(mat);
            return NodeOutputContracts.CreateOwnedResult(replayImage, () =>
            {
                var replaySequenceText = node.GetString("__replaySequence", "0");
                var replaySequence = long.TryParse(replaySequenceText, out var parsedReplaySequence) ? parsedReplaySequence : 0L;
                var replayTimestamp = node.GetString("__replayTimestamp", DateTimeOffset.UtcNow.ToString("O"));
                var replayCameraId = node.GetString("__replayCameraId", "offline-replay");
                var replayDiag = CoordinateValidation.Diagnostics(Type,
                    ("cameraId", replayCameraId), ("sequence", replaySequence), ("replay", true),
                    ("width", replayImage.Width), ("height", replayImage.Height), ("source", Path.GetFileName(full)));
                return new NodeExecutorResult(
                    new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(replayImage),
                        ["sequence"] = VisionValue.Integer(replaySequence),
                        ["timestamp"] = VisionValue.String(replayTimestamp),
                        ["cameraId"] = VisionValue.String(replayCameraId),
                        ["width"] = VisionValue.Integer(replayImage.Width),
                        ["height"] = VisionValue.Integer(replayImage.Height),
                        ["diagnostics"] = VisionValue.String(replayDiag)
                    },
                    new Dictionary<string, object?>
                    {
                        ["camera"] = replayCameraId,
                        ["source"] = Path.GetFileName(full),
                        ["size"] = $"{replayImage.Width}x{replayImage.Height}",
                        ["replay"] = true,
                        ["diagnostics"] = replayDiag
                    });
            }, cancellationToken);
        }

        var cameraId = node.GetString("cameraId", "virtual-1");
        if (string.IsNullOrWhiteSpace(cameraId)) throw new InvalidOperationException("Acquire Image requires a non-empty cameraId.");
        var timeoutMs = node.GetInt("timeoutMs", 1500);
        if (timeoutMs is < 50 or > 10000) throw new InvalidOperationException("Acquire Image timeoutMs must be between 50 and 10000 ms.");
        var autoStart = node.GetBool("autoStart", node.GetBool("autoOpen", true));
        var triggerBeforeGrab = node.GetBool("triggerBeforeGrab", false);
        var frameModeText = node.GetString("frameMode", "Latest");
        // Previously an unknown mode silently fell back to Latest, so a typo such as
        // frameMode=NextFrame waited on the wrong frame without any signal.
        if (!Enum.TryParse<CameraFrameMode>(frameModeText, true, out var frameMode) || !Enum.IsDefined(frameMode))
            throw new InvalidOperationException($"Unsupported frameMode '{frameModeText}'. Supported values are: {string.Join(", ", Enum.GetNames<CameraFrameMode>())}.");
        var maxFrameAgeMs = node.GetDouble("maxFrameAgeMs", 0);
        if (!double.IsFinite(maxFrameAgeMs) || maxFrameAgeMs < 0 || maxFrameAgeMs > 600_000)
            throw new InvalidOperationException("Acquire Image maxFrameAgeMs must be finite and between 0 and 600000 ms (0 disables the stale-frame gate).");

        // Optional exposure/gain applied through the real device layer before grabbing.
        // Sentinels keep the historical behaviour: exposureUs=0 and gainDb=-1 leave the
        // camera's current settings untouched.
        var exposureUs = node.GetDouble("exposureUs", 0);
        var gainDb = node.GetDouble("gainDb", -1);
        if (!double.IsFinite(exposureUs) || exposureUs < 0 || exposureUs > 10_000_000)
            throw new InvalidOperationException("Acquire Image exposureUs must be 0 (leave unchanged) or between 10 and 10000000.");
        if (!double.IsFinite(gainDb) || gainDb < -1 || gainDb > 48)
            throw new InvalidOperationException("Acquire Image gainDb must be -1 (leave unchanged) or between 0 and 48.");
        if (exposureUs > 0 || gainDb >= 0)
        {
            var device = cameraManager.Require(cameraId);
            if (exposureUs > 0 && !device.Capabilities.Exposure)
                throw new InvalidOperationException($"Camera '{cameraId}' does not support exposure control; exposureUs was not applied.");
            if (gainDb >= 0 && !device.Capabilities.Gain)
                throw new InvalidOperationException($"Camera '{cameraId}' does not support gain control; gainDb was not applied.");
            var current = device.Settings;
            var applyExposure = exposureUs > 0;
            var applyGain = gainDb >= 0;
            var attemptedExposure = false;
            var attemptedGain = false;
            try
            {
                if (applyExposure)
                {
                    attemptedExposure = true;
                    await cameraManager.ApplySettingsAsync(cameraId, current with { ExposureUs = exposureUs }, cancellationToken);
                }
                if (applyGain)
                {
                    attemptedGain = true;
                    await cameraManager.ApplySettingsAsync(cameraId, current with
                    {
                        ExposureUs = applyExposure ? exposureUs : current.ExposureUs,
                        GainDb = gainDb
                    }, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                var failedSetting = attemptedGain ? "gainDb" : "exposureUs";
                var failedValue = failedSetting == "gainDb" ? gainDb : exposureUs;
                // Rollback ignores the caller token: a cancelled workflow must still restore hardware settings.
                var rollback = await RollbackRequestedSettingsAsync(
                    cameraManager, cameraId, device, current,
                    applyExposure, attemptedExposure, applyGain, attemptedGain, CancellationToken.None);
                if (ex is OperationCanceledException) throw;
                throw new InvalidOperationException(
                    $"Camera '{cameraId}' rejected {failedSetting}={failedValue:0.###} ({ex.Message}). " +
                    $"Rollback results: exposureUs={rollback.Exposure}, gainDb={rollback.Gain}. No frame was acquired.", ex);
            }
        }

        var triggerSequence = triggerBeforeGrab ? cameraManager.GetLatestSequence(cameraId) : (long?)null;
        var triggeredAt = triggerBeforeGrab ? DateTimeOffset.UtcNow : (DateTimeOffset?)null;
        var lease = await cameraManager.AcquireAsync(
            cameraId,
            frameMode,
            TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 50, 10000)),
            autoStart,
            triggerBeforeGrab,
            cancellationToken);

        return NodeOutputContracts.CreateOwnedResult(lease, () =>
        {
            var observedAt = DateTimeOffset.UtcNow;
            var frameTimestampValid = lease.Timestamp != default && lease.Timestamp <= observedAt.AddSeconds(1);
            var frameAgeMs = frameTimestampValid ? Math.Max(0d, (observedAt - lease.Timestamp).TotalMilliseconds) : (double?)null;
            var reuseLatestFrame = frameMode == CameraFrameMode.Latest && !triggerBeforeGrab;
            if (reuseLatestFrame && maxFrameAgeMs > 0)
            {
                if (!frameTimestampValid)
                    throw new InvalidOperationException(
                        $"Camera '{lease.CameraId}' latest frame sequence {lease.Sequence} has a missing or future timestamp ({lease.Timestamp:O}); maxFrameAgeMs={maxFrameAgeMs:0.###} ms cannot be evaluated.");
                if (frameAgeMs > maxFrameAgeMs)
                    throw new InvalidOperationException(
                        $"Camera '{lease.CameraId}' latest frame sequence {lease.Sequence} is {frameAgeMs:0.###} ms old, exceeding maxFrameAgeMs={maxFrameAgeMs:0.###} ms; stale frame rejected and no image was returned.");
            }
            var image = VisionImage.FromLease(lease.Image, lease);
            if (node.GetBool("requireNonEmpty", true) && (image.Width < 1 || image.Height < 1 || image.Mat.Empty()))
                throw new InvalidOperationException($"Acquire Image camera '{lease.CameraId}' returned an empty frame.");
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(image),
                ["sequence"] = VisionValue.Integer(lease.Sequence),
                ["timestamp"] = VisionValue.String(lease.Timestamp.ToString("O")),
                ["cameraId"] = VisionValue.String(lease.CameraId),
                ["width"] = VisionValue.Integer(image.Width),
                ["height"] = VisionValue.Integer(image.Height)
            };
            if (triggerSequence is { } triggerSequenceValue)
                outputs["triggerSequence"] = VisionValue.Integer(triggerSequenceValue);
            var grabCompletedAt = DateTimeOffset.UtcNow;
            var effectiveFrameMode = triggerBeforeGrab ? "Next" : frameMode.ToString();
            var frameReuseRisk = triggerBeforeGrab && frameMode == CameraFrameMode.Latest;
            var triggerToFrameMs = triggeredAt is { } triggerTime
                ? Math.Max(0d, ((frameTimestampValid ? lease.Timestamp : grabCompletedAt) - triggerTime).TotalMilliseconds)
                : (double?)null;
            if (triggerToFrameMs is { } triggerToFrameValue)
                outputs["triggerToFrameMs"] = VisionValue.Double(triggerToFrameValue);
            var diag = CoordinateValidation.Diagnostics(Type,
                ("cameraId", lease.CameraId), ("sequence", lease.Sequence), ("frameMode", frameMode.ToString()),
                ("effectiveFrameMode", effectiveFrameMode), ("triggerBeforeGrab", triggerBeforeGrab),
                ("triggerSequence", triggerSequence), ("triggerToFrameMs", triggerToFrameMs),
                ("frameAgeMs", frameAgeMs), ("maxFrameAgeMs", maxFrameAgeMs),
                ("frameReuseRisk", frameReuseRisk), ("timeoutMs", timeoutMs),
                ("width", image.Width), ("height", image.Height), ("pixelFormat", lease.PixelFormat),
                ("exposureUs", exposureUs), ("gainDb", gainDb));
            outputs["diagnostics"] = VisionValue.String(diag);
            return new NodeExecutorResult(
                outputs,
                new Dictionary<string, object?>
                {
                    ["camera"] = lease.CameraId,
                    ["sequence"] = lease.Sequence,
                    ["triggerSequence"] = triggerSequence,
                    ["timestamp"] = lease.Timestamp.ToString("O"),
                    ["pixelFormat"] = lease.PixelFormat,
                    ["size"] = $"{image.Width}x{image.Height}",
                    ["frameMode"] = frameMode.ToString(),
                    ["effectiveFrameMode"] = effectiveFrameMode,
                    ["triggerBeforeGrab"] = triggerBeforeGrab,
                    ["triggerToFrameMs"] = triggerToFrameMs,
                    ["frameAgeMs"] = frameAgeMs,
                    ["maxFrameAgeMs"] = maxFrameAgeMs,
                    ["frameReuseRisk"] = frameReuseRisk,
                    ["diagnostics"] = diag
                });
        }, cancellationToken);
    }

    private static async Task<(string Exposure, string Gain)> RollbackRequestedSettingsAsync(
        CameraManager cameraManager,
        string cameraId,
        ICameraDevice device,
        CameraSettings original,
        bool applyExposure,
        bool attemptedExposure,
        bool applyGain,
        bool attemptedGain,
        CancellationToken cancellationToken)
    {
        var exposure = !applyExposure ? "not-requested" : !attemptedExposure ? "not-attempted" : (string?)null;
        var gain = !applyGain ? "not-requested" : !attemptedGain ? "not-attempted" : (string?)null;
        if (exposure is null || gain is null)
        {
            try
            {
                await cameraManager.ApplySettingsAsync(cameraId, original, cancellationToken);
                if (exposure is null) exposure = $"restored (original {original.ExposureUs:0.###})";
                if (gain is null) gain = $"restored (original {original.GainDb:0.###})";
            }
            catch (Exception rollback)
            {
                if (exposure is null) exposure = $"failed (original {original.ExposureUs:0.###}: {rollback.Message})";
                if (gain is null)
                {
                    try
                    {
                        await cameraManager.ApplySettingsAsync(cameraId, device.Settings with { GainDb = original.GainDb }, cancellationToken);
                        gain = $"restored (original {original.GainDb:0.###})";
                    }
                    catch (Exception gainRollback)
                    {
                        gain = $"failed (original {original.GainDb:0.###}: {gainRollback.Message})";
                    }
                }
            }
        }
        return (exposure ?? "not-requested", gain ?? "not-requested");
    }
}

public sealed class SynchronizedCaptureNode(ISynchronizedFrameSetService synchronization, IReplayInputResolver? replayInput = null) : IVisionNodeExecutor
{
    public string Type => "camera.syncCapture";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");

        cancellationToken.ThrowIfCancellationRequested();

        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
if (context is null) throw new ArgumentNullException(nameof(context));

        var groupId = node.GetString("groupId", "sync-group-1").Trim();
        if (string.IsNullOrWhiteSpace(groupId)) throw new InvalidOperationException("camera.syncCapture groupId must be non-empty.");
        if (groupId.Length > 128) throw new InvalidOperationException("camera.syncCapture groupId must be at most 128 characters.");
        var scheduled = node.GetBool("scheduled", false);
        var leadTimeMs = node.GetInt("leadTimeMs", 100);
        if (scheduled && leadTimeMs is < 10 or > 60000) throw new InvalidOperationException("camera.syncCapture leadTimeMs must be between 10 and 60000.");
        var timeoutMs = node.GetInt("frameTimeoutMs", 3000);
        if (timeoutMs is < 100 or > 30000) throw new InvalidOperationException("camera.syncCapture frameTimeoutMs must be between 100 and 30000.");
        var requireWithinTolerance = node.GetBool("requireWithinTolerance", false);
        var minCameraCount = node.GetInt("minCameraCount", 1);
        if (minCameraCount is < 1 or > 64) throw new InvalidOperationException("camera.syncCapture minCameraCount must be between 1 and 64.");
        var maxSkewUs = node.GetDouble("maxSkewUs", 0);
        if (!double.IsFinite(maxSkewUs) || maxSkewUs < 0) throw new InvalidOperationException("camera.syncCapture maxSkewUs must be finite and >= 0 (0 disables).");

        var captureAttempts = node.GetInt("captureAttempts", 3);
        if (captureAttempts is < 1 or > 10) throw new InvalidOperationException("camera.syncCapture captureAttempts must be between 1 and 10.");
        var requireGroupedTrigger = node.GetBool("requireGroupedTrigger", true);
        var replayManifestPath = node.GetString("__replayFrameSetManifestPath", string.Empty);
        var replaying = !string.IsNullOrWhiteSpace(replayManifestPath);
        VisionFrameSet? frameSet = null;
        string? consistencyFailure = null;
        var attemptsUsed = 0;
        if (replaying)
        {
            // 离线回放由宿主授权并注入清单；这条路径绝不调用同步采集服务，避免回放触发硬件。
            if (replayInput is null)
                throw new InvalidOperationException(
                    "camera.syncCapture offline replay is not authorized for this run. __replayFrameSetManifestPath is injected by the host replay pipeline; a workflow document cannot enable local file reads.");
            var (resolvedManifestPath, manifest) = await ReplayFrameSetManifest.ReadAsync(replayManifestPath, replayInput, cancellationToken);
            var manifestRoot = Path.GetDirectoryName(resolvedManifestPath);
            if (string.IsNullOrWhiteSpace(manifestRoot))
                throw new InvalidOperationException("camera.syncCapture.framesetManifest[unauthorized]: replay manifest root could not be resolved.");
            var candidate = await ReplayFrameSetManifest.LoadFrameSetAsync(manifestRoot, manifest, replayInput, cancellationToken);
            attemptsUsed = 1;
            consistencyFailure = ValidateGroupConsistency(candidate, requireGroupedTrigger);
            if (consistencyFailure is not null)
            {
                candidate.Dispose();
                throw new InvalidOperationException(
                    $"camera.syncCapture.framesetReplay[mixed-part]: group '{manifest.GroupId}' failed grouped-frame consistency: {consistencyFailure}.");
            }
            frameSet = candidate;
        }
        else
        {
            for (var attempt = 1; attempt <= captureAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                attemptsUsed = attempt;
                VisionFrameSet candidate;
                try
                {
                    candidate = await synchronization.CaptureAsync(new SynchronizedFrameSetCaptureRequest(
                        groupId, scheduled, leadTimeMs, timeoutMs), cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidOperationException(
                        $"camera.syncCapture failed for group '{groupId}' (scheduled={scheduled}, leadTimeMs={leadTimeMs}, frameTimeoutMs={timeoutMs}): {ex.Message}", ex);
                }
                consistencyFailure = ValidateGroupConsistency(candidate, requireGroupedTrigger);
                if (consistencyFailure is null) { frameSet = candidate; break; }
                candidate.Dispose();
            }
        }
        if (frameSet is null)
            throw new InvalidOperationException($"camera.syncCapture.framesetReplay[mixed-part]: group '{groupId}' failed grouped-frame consistency after {captureAttempts} attempt(s): {consistencyFailure}.");

        var frameSetTransferred = false;
        try
        {
        var cameraCount = frameSet.Images.Count;
        if (cameraCount == 0)
            throw new InvalidOperationException($"camera.syncCapture.framesetReplay[missing-frame]: group '{frameSet.GroupId}' returned no frames.");
        if (cameraCount < minCameraCount)
            throw new InvalidOperationException(
                $"camera.syncCapture.framesetReplay[missing-frame]: group '{frameSet.GroupId}' returned {cameraCount} camera(s); minCameraCount={minCameraCount}. Partial capture is treated as failure.");
        if (!double.IsFinite(frameSet.TriggerSkewUs) || frameSet.TriggerSkewUs < 0)
            throw new InvalidOperationException($"camera.syncCapture.framesetReplay[motion-skew]: group '{frameSet.GroupId}' returned invalid skew '{frameSet.TriggerSkewUs}'.");
        var cameraTiming = BuildCameraTiming(frameSet);
        var overTolerance = maxSkewUs > 0
            ? cameraTiming.Where(x => x.DeviationFromMeanUs is { } deviation && Math.Abs(deviation) > maxSkewUs).ToArray()
            : [];
        var overToleranceText = overTolerance.Length == 0
            ? cameraTiming.All(x => x.DeviationFromMeanUs is null) ? "unavailable (device timestamps missing)" : "none"
            : string.Join(",", overTolerance.Select(x => $"{x.CameraId}:{x.DeviationFromMeanUs:0.###}us"));
        if (maxSkewUs > 0 && frameSet.TriggerSkewUs > maxSkewUs)
            throw new InvalidOperationException(
                $"camera.syncCapture.framesetReplay[motion-skew]: group '{frameSet.GroupId}' skew {frameSet.TriggerSkewUs:0.###} us exceeds maxSkewUs {maxSkewUs:0.###} us; overToleranceCameras={overToleranceText}.");
        if (requireWithinTolerance && !frameSet.WithinTolerance)
            throw new InvalidOperationException(
                $"camera.syncCapture.framesetReplay[motion-skew]: group '{frameSet.GroupId}' skew {frameSet.TriggerSkewUs:0.###} us exceeds the configured sync tolerance (requireWithinTolerance=true); overToleranceCameras={overToleranceText}.");

        var warningCount = frameSet.WithinTolerance ? 0 : 1;
        var diag = CoordinateValidation.Diagnostics(Type,
            ("groupId", frameSet.GroupId), ("cameraCount", cameraCount), ("triggerSkewUs", frameSet.TriggerSkewUs),
            ("timestampBasis", frameSet.TimestampBasis), ("withinTolerance", frameSet.WithinTolerance),
            ("scheduled", scheduled), ("leadTimeMs", leadTimeMs), ("frameTimeoutMs", timeoutMs),
            ("requireWithinTolerance", requireWithinTolerance), ("minCameraCount", minCameraCount),
            ("maxSkewUs", maxSkewUs), ("overToleranceCameras", overToleranceText),
            ("cameraTiming", cameraTiming), ("captureAttempts", attemptsUsed),
            ("requireGroupedTrigger", requireGroupedTrigger), ("replay", replaying),
            ("cameras", string.Join(",", frameSet.Frames.Keys.Order())));

        frameSetTransferred = true;
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["frameSet"] = VisionValue.FrameSet(frameSet),
                ["skewUs"] = VisionValue.Double(frameSet.TriggerSkewUs),
                ["timestampBasis"] = VisionValue.String(frameSet.TimestampBasis),
                ["withinTolerance"] = VisionValue.Boolean(frameSet.WithinTolerance),
                ["cameraCount"] = VisionValue.Integer(cameraCount),
                ["cameras"] = VisionValue.String(string.Join(",", frameSet.Frames.Keys.Order())),
                ["skewMs"] = VisionValue.Double(frameSet.TriggerSkewUs / 1000d),
                ["groupId"] = VisionValue.String(groupId),
                ["warningCount"] = VisionValue.Integer(warningCount),
                ["attemptCount"] = VisionValue.Integer(attemptsUsed),
                ["replay"] = VisionValue.Boolean(replaying),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["groupId"] = frameSet.GroupId,
                ["cameraCount"] = cameraCount,
                ["triggerSkewUs"] = frameSet.TriggerSkewUs,
                ["timestampBasis"] = frameSet.TimestampBasis,
                ["withinTolerance"] = frameSet.WithinTolerance,
                ["warningCount"] = warningCount,
                ["attemptCount"] = attemptsUsed,
                ["replay"] = replaying,
                ["overToleranceCameras"] = overToleranceText,
                ["cameras"] = cameraTiming,
                ["diagnostics"] = diag
            });
        }
        finally
        {
            // 校验门限失败时把已采集的 FrameSet 连同其中每张图释放；成功后所有权随输出转移。
            if (!frameSetTransferred) frameSet.Dispose();
        }
    }

    private static string? ValidateGroupConsistency(IVisionFrameSet frameSet, bool requireGroupedTrigger)
    {
        if (frameSet.Images.Count != frameSet.Frames.Count)
            return $"image/metadata member count mismatch ({frameSet.Images.Count}/{frameSet.Frames.Count})";
        var imageKeys = frameSet.Images.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var frameKeys = frameSet.Frames.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!imageKeys.SequenceEqual(frameKeys, StringComparer.OrdinalIgnoreCase))
            return $"image/metadata camera key mismatch (images={string.Join(",", imageKeys)}; metadata={string.Join(",", frameKeys)})";
        foreach (var (key, info) in frameSet.Frames)
            if (!key.Equals(info.CameraId, StringComparison.OrdinalIgnoreCase))
                return $"metadata key '{key}' does not match CameraId '{info.CameraId}'";
        if (frameSet.Images.Values.Any(image => image.Width < 1 || image.Height < 1))
            return "every member image must be non-empty";
        if (frameSet.Images.Values.GroupBy(image => image, ReferenceEqualityComparer.Instance).Any(group => group.Count() > 1))
            return "duplicate frame storage detected across camera members";
        var frames = frameSet.Frames.Values.ToArray();
        if (frames.Any(frame => string.IsNullOrWhiteSpace(frame.CameraId) || frame.Sequence <= 0))
            return "every member must have a camera id and positive sequence";
        var triggerIds = frames.Where(frame => frame.TriggerId.HasValue).Select(frame => frame.TriggerId!.Value).Distinct().ToArray();
        if (requireGroupedTrigger && triggerIds.Length > 0 && (triggerIds.Length != 1 || frames.Any(frame => frame.TriggerId is null)))
            return $"triggerId grouping mismatch ({string.Join(",", frames.Select(frame => $"{frame.CameraId}:{frame.TriggerId}"))})";
        return null;
    }

    private static CameraTiming[] BuildCameraTiming(IVisionFrameSet frameSet)
    {
        var frames = frameSet.Frames.Values.OrderBy(frame => frame.CameraId, StringComparer.Ordinal).ToArray();
        double? meanNs = frames.All(frame => frame.DeviceTimestampNs.HasValue) && frames.Length > 0
            ? frames.Average(frame => (double)frame.DeviceTimestampNs!.Value)
            : null;
        return frames.Select(frame => new CameraTiming(
            frame.CameraId,
            frame.Sequence,
            frame.TriggerId,
            frame.DeviceTimestampNs,
            frame.HostTimestamp.ToString("O"),
            meanNs is { } mean && frame.DeviceTimestampNs is { } device ? (device - mean) / 1000d : null)).ToArray();
    }

    private sealed record CameraTiming(string CameraId, long Sequence, long? TriggerId, long? DeviceTimestampNs,
        string HostTimestamp, double? DeviationFromMeanUs);
    }

public sealed class FrameSetImageNode : IVisionNodeExecutor
{
    public string Type => "frameset.image";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");

        var frameSet = context.Require<IVisionFrameSet>("frameSet");
        // 选中成员之外的成员同样要校验：下游按整个 FrameSet 做融合/拼接时，
        // 一张损坏的空图或键与 CameraId 不一致会在更远的位置以更难定位的错误出现。
        var memberValidation = ValidateMembers(frameSet);
        var availableCameras = FormatAvailableCameras(frameSet);
        var cameraId = ResolveCameraId(context, node);
        if (string.IsNullOrWhiteSpace(cameraId))
            throw new InvalidOperationException(
                $"frameset.image requires a non-empty cameraId. Available cameras: {availableCameras}.");
        if (!frameSet.Images.TryGetValue(cameraId, out var image))
            throw new KeyNotFoundException(
                $"FrameSet '{frameSet.GroupId}' does not contain camera '{cameraId}'. Available cameras: {availableCameras}.");
        if (!frameSet.Frames.TryGetValue(cameraId, out var frame))
            throw new InvalidOperationException(
                $"FrameSet '{frameSet.GroupId}' is missing frame metadata for camera '{cameraId}'. Available cameras: {availableCameras}.");
        if (image.Width < 1 || image.Height < 1)
            throw new InvalidOperationException(
                $"frameset.image camera '{cameraId}' has an empty image. Available cameras: {availableCameras}.");
        var deviceTimestampExpected = frameSet.TimestampBasis.Contains("device", StringComparison.OrdinalIgnoreCase)
            || frameSet.Frames.Values.Any(item => item.DeviceTimestampNs.HasValue);
        var deviceTimestampStatus = frame.DeviceTimestampNs is { } ? "available" : deviceTimestampExpected ? "corrupt" : "unsupported";
        if (deviceTimestampStatus == "corrupt")
            throw new InvalidOperationException(
                $"FrameSet '{frameSet.GroupId}' camera '{cameraId}' is missing deviceTimestampNs although the set uses device timestamps; the acquisition data is corrupted. Available cameras: {availableCameras}.");
        var timestampSource = ResolveTimestampSource(frameSet);
        var frameOffsetUs = ComputeFrameOffsetUs(frameSet, frame, timestampSource);
        var warningCount = deviceTimestampStatus == "unsupported" ? 1 : 0;
        var diag = CoordinateValidation.Diagnostics(Type,
            ("groupId", frameSet.GroupId), ("memberCount", frameSet.Images.Count), ("cameraId", cameraId),
            ("sequence", frame.Sequence), ("width", image.Width), ("height", image.Height),
            ("skewUs", frameSet.TriggerSkewUs), ("triggerSkewUs", frameSet.TriggerSkewUs),
            ("withinTolerance", frameSet.WithinTolerance), ("timestampSource", timestampSource),
            ("frameOffsetUs", frameOffsetUs), ("deviceTimestampStatus", deviceTimestampStatus),
            ("memberValidation", memberValidation), ("warningCount", warningCount));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(image),
                ["sequence"] = VisionValue.Integer(frame.Sequence),
                ["timestamp"] = VisionValue.String(frame.HostTimestamp.ToString("O")),
                ["timestampSource"] = VisionValue.String(timestampSource),
                ["deviceTimestampNs"] = frame.DeviceTimestampNs is { } ns ? VisionValue.Integer(ns) : new VisionValue(VisionDataType.Integer, null),
                ["triggerId"] = frame.TriggerId is { } triggerId ? VisionValue.Integer(triggerId) : new VisionValue(VisionDataType.Integer, null),
                ["cameraId"] = VisionValue.String(cameraId),
                ["memberValidation"] = VisionValue.String(memberValidation),
                ["warningCount"] = VisionValue.Integer(warningCount),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["groupId"] = frameSet.GroupId,
                ["memberCount"] = frameSet.Images.Count,
                ["cameraId"] = cameraId,
                ["sequence"] = frame.Sequence,
                ["timestampSource"] = timestampSource,
                ["frameOffsetUs"] = frameOffsetUs,
                ["deviceTimestampNs"] = frame.DeviceTimestampNs,
                ["deviceTimestampStatus"] = deviceTimestampStatus,
                ["triggerId"] = frame.TriggerId,
                ["skewUs"] = frameSet.TriggerSkewUs,
                ["width"] = image.Width,
                ["height"] = image.Height,
                ["memberValidation"] = memberValidation,
                ["warningCount"] = warningCount,
                ["diagnostics"] = diag
            }));
    }

    private static string ResolveCameraId(NodeExecutionContext context, NodeDefinition node)
    {
        if (!context.TryGetValue("cameraId", out var connected))
            return node.GetString("cameraId", "camera-1").Trim();
        if (connected.Type != VisionDataType.String)
            throw new InvalidOperationException(
                $"frameset.image cameraId input has type {connected.Type}; expected String.");
        return (connected.Value as string ?? string.Empty).Trim();
    }

    private static string FormatAvailableCameras(IVisionFrameSet frameSet)
    {
        var cameraIds = frameSet.Images.Keys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Order(StringComparer.Ordinal)
            .ToArray();
        return cameraIds.Length == 0 ? "<none>" : string.Join(", ", cameraIds);
    }

    private static string ResolveTimestampSource(IVisionFrameSet frameSet)
        => frameSet.Frames.Count > 0 && frameSet.Frames.Values.All(item => item.DeviceTimestampNs.HasValue)
            ? "device"
            : "host";

    private static double? ComputeFrameOffsetUs(IVisionFrameSet frameSet, VisionFrameSetFrameInfo selected, string timestampSource)
    {
        // 帧组基准取同钟源下最早帧的时间戳（与 skewUs 的 max-min 口径一致）；
        // 仅当所有成员都有设备时间戳时按设备时钟计算，否则退回主机到达时间，避免混用两套时钟。
        if (timestampSource == "device")
        {
            if (selected.DeviceTimestampNs is not { } selectedNs) return null;
            var baselineNs = frameSet.Frames.Values.Min(item => item.DeviceTimestampNs!.Value);
            return (selectedNs - baselineNs) / 1000d;
        }
        var hostTimestamps = frameSet.Frames.Values.Select(item => item.HostTimestamp).ToArray();
        if (hostTimestamps.Length == 0 || hostTimestamps.Any(item => item == default)) return null;
        var baseline = hostTimestamps.Min();
        return (selected.HostTimestamp - baseline).Ticks / 10d;
    }

    private static string ValidateMembers(IVisionFrameSet frameSet)
    {
        var errors = new List<string>();
        if (!double.IsFinite(frameSet.TriggerSkewUs) || frameSet.TriggerSkewUs < 0)
            errors.Add($"group:invalid-skew({frameSet.TriggerSkewUs})");
        foreach (var (cameraId, memberImage) in frameSet.Images.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(cameraId)) { errors.Add("<blank-image-key>"); continue; }
            if (memberImage is null) { errors.Add($"{cameraId}:null-image"); continue; }
            if (memberImage.Width < 1 || memberImage.Height < 1) errors.Add($"{cameraId}:empty-image");
            if (!frameSet.Frames.TryGetValue(cameraId, out var info)) { errors.Add($"{cameraId}:missing-metadata"); continue; }
            if (!info.CameraId.Equals(cameraId, StringComparison.OrdinalIgnoreCase))
                errors.Add($"{cameraId}:camera-id-mismatch({info.CameraId})");
            if (info.Sequence <= 0) errors.Add($"{cameraId}:non-positive-sequence");
        }
        foreach (var cameraId in frameSet.Frames.Keys.Where(key => !frameSet.Images.ContainsKey(key)).Order(StringComparer.Ordinal))
            errors.Add($"{cameraId}:missing-image");
        if (errors.Count > 0)
            throw new InvalidOperationException(
                $"frameset.image FrameSet '{frameSet.GroupId}' has invalid members: {string.Join("; ", errors)}.");
        return $"validated={frameSet.Images.Count}";
    }
}
