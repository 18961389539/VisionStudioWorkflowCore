using System.Globalization;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Optical;

internal sealed class OpticalHardwareApplier
{
    internal const double FocusToleranceMm = 0.05;
    internal const double PolarizerAngleToleranceDeg = 0.5;

    private readonly CameraManager _cameras;
    private readonly LightControllerManager _lights;
    private readonly OpticalActuatorRegistry _actuators;
    private readonly DeviceActionAuthorizationService _authorization;
    private readonly TimeSpan _stabilizationDelay;

    public OpticalHardwareApplier(
        CameraManager cameras,
        LightControllerManager lights,
        OpticalActuatorRegistry actuators,
        DeviceActionAuthorizationService authorization,
        TimeSpan stabilizationDelay)
    {
        _cameras = cameras;
        _lights = lights;
        _actuators = actuators;
        _authorization = authorization;
        _stabilizationDelay = stabilizationDelay;
    }

    public async Task<(ManualRequirement Manual, OpticalHardwareReadback Readback)> ApplyHardwareConfigAsync(
        SessionEntry entry,
        OpticalCandidateConfig candidate,
        bool acknowledgeManual,
        CancellationToken ct)
    {
        var deviceIds = new List<string>();
        if (entry.Baseline.LightControllerId is not null) deviceIds.Add(entry.Baseline.LightControllerId);
        if (entry.Baseline.FocusActuatorId is not null) deviceIds.Add(entry.Baseline.FocusActuatorId);
        if (entry.Baseline.PolarizerId is not null) deviceIds.Add(entry.Baseline.PolarizerId);

        using var commandScope = DeviceCommandOwnership.Enter(entry.Lease);
        using var intent = _authorization.BeginManualIntent(
            "optical.debug.apply",
            deviceIds,
            [],
            [entry.Baseline.CameraId]);

        var issued = false;
        var settled = false;
        try
        {
            var cam = _cameras.Require(entry.Baseline.CameraId);
            if (cam.State == CameraState.Faulted)
                throw new DeviceDisconnectedException($"Camera '{cam.Id}' is faulted: {cam.LastError ?? "unknown error"}.");
            if (cam.State == CameraState.Closed)
                await _cameras.OpenAsync(entry.Baseline.CameraId, ct);

            issued = true;
            var nextSettings = (cam.Settings with
            {
                ExposureUs = candidate.ExposureUs,
                GainDb = candidate.GainDb
            }).Normalize();
            await _cameras.ApplySettingsAsync(entry.Baseline.CameraId, nextSettings, ct);

            if (entry.Baseline.LightControllerId is { } lightId && candidate.LightChannels.Count > 0)
            {
                var light = _lights.Require(lightId);
                if (!light.IsConnected)
                    await light.ConnectAsync(ct);
                await _lights.ApplyChannelsAsync(lightId, candidate.LightChannels, ct);
            }

            var focus = _actuators.FindFocus(entry.Baseline.FocusActuatorId);
            if (candidate.FocusPositionMm is { } targetFocus && focus is not null && focus.IsMotorized)
            {
                if (!focus.IsConnected)
                    throw new DeviceDisconnectedException($"Focus actuator '{focus.Id}' is disconnected.");
                await focus.MoveToAsync(targetFocus, ct);
            }

            var pol = _actuators.FindPolarizer(entry.Baseline.PolarizerId);
            if ((candidate.PolarizerMode.HasValue || candidate.PolarizerAngleDeg.HasValue) && pol is not null && pol.IsMotorized)
            {
                if (!pol.IsConnected)
                    throw new DeviceDisconnectedException($"Polarizer '{pol.Id}' is disconnected.");
                var mode = candidate.PolarizerMode ?? PolarizerMode.LinearAngle;
                var angle = candidate.PolarizerAngleDeg ?? (mode == PolarizerMode.Crossed ? 90.0 : 0.0);
                await pol.SetPolarizationAsync(mode, angle, ct);
            }

            var readback = await ReadHardwareStateAsync(entry, ct);
            var mismatches = new List<string>();

            if (!readback.CameraConnected)
            {
                mismatches.Add("camera is not connected");
            }
            else
            {
                if (!NearlyEqual(readback.CameraSettings.ExposureUs, nextSettings.ExposureUs, 0.5))
                    mismatches.Add($"camera exposure expected {nextSettings.ExposureUs:F1} us, read {readback.CameraSettings.ExposureUs:F1} us");
                if (!NearlyEqual(readback.CameraSettings.GainDb, nextSettings.GainDb, 0.01))
                    mismatches.Add($"camera gain expected {nextSettings.GainDb:F2} dB, read {readback.CameraSettings.GainDb:F2} dB");
            }

            if (candidate.LightChannels.Count > 0 && entry.Baseline.LightControllerId is not null)
            {
                if (readback.LightConnected != true)
                    mismatches.Add("light controller is not connected");
                else
                    mismatches.AddRange(VerifyLightChannels(candidate.LightChannels, readback.LightChannels));
            }

            if (candidate.FocusPositionMm is { } expectedFocus && focus is not null && focus.IsMotorized)
            {
                if (readback.FocusConnected != true)
                    mismatches.Add("focus actuator is not connected");
                else if (readback.FocusPositionMm is null || !NearlyEqual(readback.FocusPositionMm.Value, expectedFocus, FocusToleranceMm))
                    mismatches.Add($"focus expected {expectedFocus:F3} mm, read {readback.FocusPositionMm?.ToString("F3", CultureInfo.InvariantCulture) ?? "null"} mm");
            }

            if ((candidate.PolarizerMode.HasValue || candidate.PolarizerAngleDeg.HasValue) && pol is not null && pol.IsMotorized)
            {
                var mode = candidate.PolarizerMode ?? PolarizerMode.LinearAngle;
                var angle = candidate.PolarizerAngleDeg ?? (mode == PolarizerMode.Crossed ? 90.0 : 0.0);
                mismatches.AddRange(VerifyPolarizer(mode, angle, readback));
            }

            if (mismatches.Count > 0)
            {
                intent.Complete();
                settled = true;
                throw new ApiConflictException("Optical hardware readback mismatch after apply: " + string.Join("; ", mismatches));
            }

            string? manualPrompt = null;
            var requiresManual = false;

            if (candidate.FocusPositionMm is { } requestedFocus && !(focus?.IsMotorized ?? false))
            {
                if (focus is not null && readback.FocusConnected != true)
                {
                    throw new DeviceDisconnectedException($"Focus actuator '{focus.Id}' is disconnected.");
                }

                var actualFocus = readback.FocusPositionMm
                    ?? entry.HardwareReadback?.FocusPositionMm
                    ?? entry.Baseline.FocusPositionMm
                    ?? entry.Current.FocusPositionMm;
                if (actualFocus is null || !NearlyEqual(actualFocus.Value, requestedFocus, FocusToleranceMm))
                {
                    if (!acknowledgeManual)
                    {
                        requiresManual = true;
                        manualPrompt = $"请手动将镜头对焦位置调节至 {requestedFocus:F2} mm 后确认继续。";
                    }
                }
            }

            if (candidate.PolarizerMode.HasValue || candidate.PolarizerAngleDeg.HasValue)
            {
                if (!(pol?.IsMotorized ?? false))
                {
                    if (pol is not null && readback.PolarizerConnected != true)
                    {
                        throw new DeviceDisconnectedException($"Polarizer '{pol.Id}' is disconnected.");
                    }

                    var mode = candidate.PolarizerMode ?? PolarizerMode.LinearAngle;
                    var angle = candidate.PolarizerAngleDeg ?? (mode == PolarizerMode.Crossed ? 90.0 : 0.0);
                    var actualMode = readback.PolarizerMode
                        ?? entry.HardwareReadback?.PolarizerMode
                        ?? entry.Baseline.PolarizerMode
                        ?? entry.Current.PolarizerMode;
                    var actualAngle = readback.PolarizerAngleDeg
                        ?? entry.HardwareReadback?.PolarizerAngleDeg
                        ?? entry.Baseline.PolarizerAngleDeg
                        ?? entry.Current.PolarizerAngleDeg;
                    var mismatch = actualMode != mode
                        || (mode != PolarizerMode.Bypass
                            && (actualAngle is null || !NearlyEqual(actualAngle.Value, ExpectedPolarizerAngle(mode, angle), PolarizerAngleToleranceDeg)));
                    if (mismatch && !acknowledgeManual)
                    {
                        requiresManual = true;
                        var prompt = $"请手动调整偏振配置为 {mode} ({angle:F0}°) 后确认继续。";
                        manualPrompt = string.IsNullOrEmpty(manualPrompt)
                            ? prompt
                            : $"{manualPrompt} 同时调整偏振为 {mode} ({angle:F0}°)。";
                    }
                }
            }

            intent.Complete();
            settled = true;
            return (new ManualRequirement(requiresManual, manualPrompt), readback);
        }
        catch (Exception ex)
        {
            if (!settled)
            {
                if (issued)
                    intent.MarkUnknown($"optical hardware apply failed: {ex.Message}");
                else
                    intent.AbortBeforeIssue();
            }
            throw;
        }
    }

    public async Task<OpticalHardwareReadback> ReadHardwareStateAsync(SessionEntry entry, CancellationToken ct)
    {
        var cam = _cameras.Require(entry.Baseline.CameraId);

        var light = entry.Baseline.LightControllerId is null
            ? null
            : _lights.Require(entry.Baseline.LightControllerId);
        var lightStatus = light is null ? null : await light.GetStatusAsync(ct);

        var focus = _actuators.FindFocus(entry.Baseline.FocusActuatorId);
        var focusStatus = focus is null ? null : await focus.GetStatusAsync(ct);

        var pol = _actuators.FindPolarizer(entry.Baseline.PolarizerId);
        var polStatus = pol is null ? null : await pol.GetStatusAsync(ct);

        return new OpticalHardwareReadback(
            CameraId: entry.Baseline.CameraId,
            CameraSettings: cam.Settings,
            CameraConnected: cam.State is CameraState.Open or CameraState.Streaming,
            LightControllerId: light?.Id,
            LightChannels: lightStatus?.Channels ?? [],
            LightConnected: light is null ? null : lightStatus?.Connected ?? light.IsConnected,
            FocusActuatorId: focus?.Id,
            FocusPositionMm: focusStatus?.PositionMm,
            FocusConnected: focus is null ? null : focusStatus?.Connected ?? focus.IsConnected,
            PolarizerId: pol?.Id,
            PolarizerMode: polStatus?.Mode,
            PolarizerAngleDeg: polStatus?.AngleDeg,
            PolarizerConnected: pol is null ? null : polStatus?.Connected ?? pol.IsConnected,
            ReadAt: DateTimeOffset.UtcNow);
    }

    public async Task DiscardBufferedFramesAndStabilizeAsync(SessionEntry entry, CancellationToken ct)
    {
        var cameraId = entry.Baseline.CameraId;
        if (_cameras.IsAcquisitionActive(cameraId))
            await _cameras.StopAsync(cameraId, ct);

        if (_stabilizationDelay > TimeSpan.Zero)
            await Task.Delay(_stabilizationDelay, ct);
    }

    public async Task<Mat> CaptureFrameOrHdrAsync(
        SessionEntry entry,
        OpticalCandidateConfig config,
        IReadOnlyList<double> multipliers,
        CancellationToken ct)
    {
        var cameraId = entry.Baseline.CameraId;
        var cam = _cameras.Require(cameraId);
        var frames = new List<Mat>(multipliers.Count);
        try
        {
            foreach (var mult in multipliers)
            {
                var expSettings = (cam.Settings with { ExposureUs = config.ExposureUs * mult }).Normalize();
                await _cameras.ApplySettingsAsync(cameraId, expSettings, ct);

                var triggerBeforeGrab = cam.Settings.TriggerMode == CameraTriggerMode.Software;
                using var lease = await _cameras.AcquireAsync(
                    cameraId,
                    CameraFrameMode.Next,
                    TimeSpan.FromSeconds(5),
                    autoStart: true,
                    triggerBeforeGrab: triggerBeforeGrab,
                    cancellationToken: ct);
                frames.Add(lease.Image.Clone());
            }

            if (frames.Count == 1)
            {
                var single = frames[0];
                frames.Clear();
                return single;
            }

            return OpticalMetricsEvaluator.MergeMultiExposureHdr(frames);
        }
        finally
        {
            foreach (var f in frames) f.Dispose();
            if (multipliers.Count > 1)
            {
                var restoreBase = (cam.Settings with { ExposureUs = config.ExposureUs }).Normalize();
                // 调试结束后尽力恢复基准曝光；相机掉线时不应让正常返回变异常。
                try { await _cameras.ApplySettingsAsync(cameraId, restoreBase, CancellationToken.None); } catch { /* best-effort */ }
            }
        }
    }

    public bool IsManualFocus(SessionEntry entry)
    {
        var focus = _actuators.FindFocus(entry.Baseline.FocusActuatorId);
        return focus is null || !focus.IsMotorized;
    }

    public bool IsManualPolarizer(SessionEntry entry)
    {
        var pol = _actuators.FindPolarizer(entry.Baseline.PolarizerId);
        return pol is null || !pol.IsMotorized;
    }

    public static void VerifyBaselineReadback(SessionEntry entry, OpticalCandidateConfig expected, OpticalHardwareReadback readback)
    {
        var mismatches = new List<string>();
        if (!readback.CameraConnected)
        {
            mismatches.Add("camera is not connected");
        }
        else
        {
            if (!NearlyEqual(readback.CameraSettings.ExposureUs, expected.ExposureUs, 0.5))
                mismatches.Add($"camera exposure expected {expected.ExposureUs:F1} us, read {readback.CameraSettings.ExposureUs:F1} us");
            if (!NearlyEqual(readback.CameraSettings.GainDb, expected.GainDb, 0.01))
                mismatches.Add($"camera gain expected {expected.GainDb:F2} dB, read {readback.CameraSettings.GainDb:F2} dB");
        }

        if (expected.LightChannels.Count > 0)
        {
            if (readback.LightConnected != true)
                mismatches.Add("light controller is not connected");
            else
                mismatches.AddRange(VerifyLightChannels(expected.LightChannels, readback.LightChannels));
        }

        if (expected.FocusPositionMm is { } expectedFocus)
        {
            if (entry.Baseline.FocusActuatorId is not null && readback.FocusConnected != true)
                mismatches.Add("focus actuator is not connected");
            else if (readback.FocusPositionMm is null || !NearlyEqual(readback.FocusPositionMm.Value, expectedFocus, FocusToleranceMm))
                mismatches.Add($"focus expected {expectedFocus:F3} mm, read {readback.FocusPositionMm?.ToString("F3", CultureInfo.InvariantCulture) ?? "null"} mm");
        }

        if (expected.PolarizerMode.HasValue || expected.PolarizerAngleDeg.HasValue)
        {
            if (entry.Baseline.PolarizerId is not null && readback.PolarizerConnected != true)
            {
                mismatches.Add("polarizer is not connected");
            }
            else
            {
                var mode = expected.PolarizerMode ?? PolarizerMode.LinearAngle;
                var angle = expected.PolarizerAngleDeg ?? (mode == PolarizerMode.Crossed ? 90.0 : 0.0);
                mismatches.AddRange(VerifyPolarizer(mode, angle, readback));
            }
        }

        if (mismatches.Count > 0)
            throw new ApiConflictException("Optical baseline restore verification failed: " + string.Join("; ", mismatches));
    }

    private static IEnumerable<string> VerifyLightChannels(
        IReadOnlyList<LightChannelState> expected,
        IReadOnlyList<LightChannelState> actual)
    {
        foreach (var want in expected)
        {
            var got = actual.FirstOrDefault(x => x.Channel == want.Channel);
            if (got is null)
            {
                yield return $"light channel {want.Channel} missing in readback";
                continue;
            }
            if (got.Enabled != want.Enabled)
                yield return $"light channel {want.Channel} enabled expected {want.Enabled}, read {got.Enabled}";
            if (got.Intensity != want.Intensity)
                yield return $"light channel {want.Channel} intensity expected {want.Intensity}, read {got.Intensity}";
            if (got.StrobeDurationUs != want.StrobeDurationUs)
                yield return $"light channel {want.Channel} strobe expected {want.StrobeDurationUs} us, read {got.StrobeDurationUs} us";
            if (!string.Equals(got.TriggerSource, want.TriggerSource, StringComparison.OrdinalIgnoreCase))
                yield return $"light channel {want.Channel} trigger source expected {want.TriggerSource}, read {got.TriggerSource}";
        }
    }

    private static IEnumerable<string> VerifyPolarizer(PolarizerMode mode, double angle, OpticalHardwareReadback readback)
    {
        if (readback.PolarizerConnected == false)
        {
            yield return "polarizer is not connected";
            yield break;
        }
        if (readback.PolarizerMode != mode)
            yield return $"polarizer mode expected {mode}, read {readback.PolarizerMode?.ToString() ?? "null"}";
        if (mode != PolarizerMode.Bypass)
        {
            var expectedAngle = ExpectedPolarizerAngle(mode, angle);
            if (readback.PolarizerAngleDeg is null || !NearlyEqual(readback.PolarizerAngleDeg.Value, expectedAngle, PolarizerAngleToleranceDeg))
                yield return $"polarizer angle expected {expectedAngle:F1} deg, read {readback.PolarizerAngleDeg?.ToString("F1", CultureInfo.InvariantCulture) ?? "null"} deg";
        }
    }

    private static double ExpectedPolarizerAngle(PolarizerMode mode, double angle)
        => mode == PolarizerMode.Crossed ? 90.0 : angle;

    private static bool NearlyEqual(double left, double right, double tolerance)
        => Math.Abs(left - right) <= tolerance;
}
