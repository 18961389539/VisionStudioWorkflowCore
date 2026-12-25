using System.Security.Cryptography;
using System.Text;
using OpenCvSharp;

namespace VisionStudio.Engine;

public sealed record RunArtifactOptions(
    bool DeferEncoding = false,
    int PreviewSampleEvery = 1,
    int ReplaySampleEvery = 1,
    long MaxRawBytes = 32L * 1024 * 1024,
    long MaxFrameSetRawBytes = 256L * 1024 * 1024);

public static class RunArtifactSampling
{
    public static bool Include(string runId, string disposition, int every, bool replay = false)
    {
        if (!disposition.Equals("OK", StringComparison.OrdinalIgnoreCase) || every <= 1) return true;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes((replay ? "replay:" : "") + runId));
        return BitConverter.ToUInt32(bytes, 0) % (uint)every == 0;
    }
}

/// <summary>
/// Encodes trace evidence previews with a bounded long edge. Evidence and operator views never need
/// full camera resolution, and a 5 MP JPEG encode on the production trace path is a measurable
/// per-cycle cost. Interactive previews stay full resolution because the viewer derives ROI
/// coordinates from the reported preview size. Aspect ratio is preserved, so trace overlays still map.
/// </summary>
public static class PreviewEncoding
{
    /// <summary>Longest edge of the encoded preview; larger images are downscaled with area interpolation.</summary>
    public const int MaxEdge = 2048;
    public const int JpegQuality = 85;

    public static byte[] EncodeJpeg(Mat source, out int width, out int height)
    {
        Mat? resized = null;
        try
        {
            var longest = Math.Max(source.Width, source.Height);
            var display = source;
            if (longest > MaxEdge)
            {
                var scale = MaxEdge / (double)longest;
                resized = new Mat();
                Cv2.Resize(source, resized, new Size(
                    Math.Max(1, (int)Math.Round(source.Width * scale)),
                    Math.Max(1, (int)Math.Round(source.Height * scale))), 0, 0, InterpolationFlags.Area);
                display = resized;
            }
            Cv2.ImEncode(".jpg", display, out var jpeg, [new ImageEncodingParam(ImwriteFlags.JpegQuality, JpegQuality)]);
            width = display.Width;
            height = display.Height;
            return jpeg;
        }
        finally
        {
            resized?.Dispose();
        }
    }
}

internal sealed record RunFrameSetFrameSource(
    string CameraId,
    long Sequence,
    DateTimeOffset HostTimestamp,
    long? DeviceTimestampNs,
    long? TriggerId,
    string PixelFormat,
    Mat Image);

internal sealed record RunFrameSetSource(
    string SourceNodeId,
    string GroupId,
    string TimestampBasis,
    double TriggerSkewUs,
    bool WithinTolerance,
    IReadOnlyList<string> CameraOrder,
    IReadOnlyList<RunFrameSetFrameSource> Frames);

/// <summary>Owned copies of sampled images. The background trace consumer must dispose them after encoding.</summary>
public sealed class RunImageArtifacts : IDisposable
{
    private Mat? _preview;
    private Mat? _replay;
    private RunFrameSetSource? _frameSet;
    private readonly string? _sourceNodeId;
    public string? Warning { get; }
    public long RawBytes { get; }

    private RunImageArtifacts(Mat? preview, Mat? replay, string? sourceNodeId, long bytes, string? warning, RunFrameSetSource? frameSet = null)
        => (_preview, _replay, _sourceNodeId, RawBytes, Warning, _frameSet) = (preview, replay, sourceNodeId, bytes, warning, frameSet);

    public static RunImageArtifacts Capture(Mat? preview, Mat? replay, string? sourceNodeId, long maxBytes)
        => Capture(preview, replay, sourceNodeId, maxBytes, null);

    internal static RunImageArtifacts Capture(
        Mat? preview,
        Mat? replay,
        string? sourceNodeId,
        long maxBytes,
        RunFrameSetSource? frameSet,
        long? maxFrameSetBytes = null)
    {
        var same = ReferenceEquals(preview, replay);
        var imageBytes = checked((preview is null ? 0 : preview.Total() * preview.ElemSize())
            + (replay is null || same ? 0 : replay.Total() * replay.ElemSize()));
        var frameSetBytes = frameSet is null
            ? 0
            : checked(frameSet.Frames.Sum(frame => frame.Image.Total() * frame.Image.ElemSize()));
        var includeImages = imageBytes <= maxBytes;
        var frameSetLimit = maxFrameSetBytes ?? maxBytes;
        var includeFrameSet = frameSet is not null && frameSetBytes <= frameSetLimit;
        var warnings = new List<string>(2);
        if (!includeImages && imageBytes > 0)
            warnings.Add($"Sampled image artifacts omitted: {imageBytes} raw bytes exceed the per-run limit {maxBytes}.");
        if (frameSet is not null && !includeFrameSet)
            warnings.Add($"Synchronized FrameSet artifacts omitted: {frameSetBytes} raw bytes exceed the per-run limit {frameSetLimit}.");
        if (!includeImages && !includeFrameSet)
            return new(null, null, sourceNodeId, 0, string.Join(" ", warnings));
        var bytes = (includeImages ? imageBytes : 0) + (includeFrameSet ? frameSetBytes : 0);
        Mat? previewCopy = null;
        Mat? replayCopy = null;
        List<RunFrameSetFrameSource>? frameSetCopies = null;
        try
        {
            previewCopy = includeImages ? preview?.Clone() : null;
            replayCopy = !includeImages ? null : same ? previewCopy : replay?.Clone();
            RunFrameSetSource? frameSetCopy = null;
            if (includeFrameSet && frameSet is not null)
            {
                frameSetCopies = new List<RunFrameSetFrameSource>(frameSet.Frames.Count);
                foreach (var frame in frameSet.Frames)
                    frameSetCopies.Add(frame with { Image = frame.Image.Clone() });
                frameSetCopy = frameSet with { Frames = frameSetCopies };
            }
            return new(previewCopy, replayCopy, sourceNodeId, bytes,
                warnings.Count == 0 ? null : string.Join(" ", warnings), frameSetCopy);
        }
        catch
        {
            if (frameSetCopies is not null)
                foreach (var frame in frameSetCopies) frame.Image.Dispose();
            if (!ReferenceEquals(previewCopy, replayCopy)) replayCopy?.Dispose();
            previewCopy?.Dispose();
            throw;
        }
    }

    public WorkflowRunResult Encode(WorkflowRunResult result)
    {
        byte[]? jpeg = null;
        var previewWidth = 0;
        var previewHeight = 0;
        ReplayInputArtifact? replayInput = null;
        ReplayFrameSetArtifact? replayFrameSet = null;
        if (_preview is not null)
        {
            jpeg = PreviewEncoding.EncodeJpeg(_preview, out previewWidth, out previewHeight);
        }
        if (_replay is not null)
        {
            Cv2.ImEncode(".png", _replay, out var png);
            replayInput = new(png, _sourceNodeId!, _replay.Cols, _replay.Rows);
        }
        if (_frameSet is not null)
        {
            var frames = new ReplayFrameSetFrameArtifact[_frameSet.Frames.Count];
            for (var i = 0; i < _frameSet.Frames.Count; i++)
            {
                var frame = _frameSet.Frames[i];
                Cv2.ImEncode(".png", frame.Image, out var png);
                frames[i] = new ReplayFrameSetFrameArtifact(
                    png, frame.CameraId, frame.Sequence, frame.HostTimestamp, frame.DeviceTimestampNs,
                    frame.TriggerId, frame.PixelFormat, frame.Image.Cols, frame.Image.Rows);
            }
            replayFrameSet = new ReplayFrameSetArtifact(
                _frameSet.SourceNodeId, _frameSet.GroupId, _frameSet.TimestampBasis, _frameSet.TriggerSkewUs,
                _frameSet.WithinTolerance, _frameSet.CameraOrder, frames);
        }
        return result with
        {
            PreviewJpeg = jpeg,
            PreviewAvailable = jpeg is not null,
            PreviewWidth = previewWidth,
            PreviewHeight = previewHeight,
            ReplayInput = replayInput,
            ReplayFrameSet = replayFrameSet,
            DeferredArtifacts = null
        };
    }

    public void Dispose()
    {
        var preview = Interlocked.Exchange(ref _preview, null);
        var replay = Interlocked.Exchange(ref _replay, null);
        var frameSet = Interlocked.Exchange(ref _frameSet, null);
        if (frameSet is not null)
            foreach (var frame in frameSet.Frames) frame.Image.Dispose();
        if (!ReferenceEquals(preview, replay)) replay?.Dispose();
        preview?.Dispose();
    }
}
