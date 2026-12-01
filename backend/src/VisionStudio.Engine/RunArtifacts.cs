using System.Security.Cryptography;
using System.Text;
using OpenCvSharp;

namespace VisionStudio.Engine;

public sealed record RunArtifactOptions(
    bool DeferEncoding = false,
    int PreviewSampleEvery = 1,
    int ReplaySampleEvery = 1,
    long MaxRawBytes = 32L * 1024 * 1024);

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

/// <summary>Owned copies of sampled images. The background trace consumer must dispose them after encoding.</summary>
public sealed class RunImageArtifacts : IDisposable
{
    private Mat? _preview;
    private Mat? _replay;
    private readonly string? _sourceNodeId;
    public string? Warning { get; }
    public long RawBytes { get; }

    private RunImageArtifacts(Mat? preview, Mat? replay, string? sourceNodeId, long bytes, string? warning)
        => (_preview, _replay, _sourceNodeId, RawBytes, Warning) = (preview, replay, sourceNodeId, bytes, warning);

    public static RunImageArtifacts Capture(Mat? preview, Mat? replay, string? sourceNodeId, long maxBytes)
    {
        var same = ReferenceEquals(preview, replay);
        var bytes = checked((preview is null ? 0 : preview.Total() * preview.ElemSize())
            + (replay is null || same ? 0 : replay.Total() * replay.ElemSize()));
        if (bytes > maxBytes)
            return new(null, null, sourceNodeId, 0, $"Sampled image artifacts omitted: {bytes} raw bytes exceed the per-run limit {maxBytes}.");
        Mat? previewCopy = null;
        Mat? replayCopy = null;
        try
        {
            previewCopy = preview?.Clone();
            replayCopy = same ? previewCopy : replay?.Clone();
            return new(previewCopy, replayCopy, sourceNodeId, bytes, null);
        }
        catch
        {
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
        if (_preview is not null)
        {
            jpeg = PreviewEncoding.EncodeJpeg(_preview, out previewWidth, out previewHeight);
        }
        if (_replay is not null)
        {
            Cv2.ImEncode(".png", _replay, out var png);
            replayInput = new(png, _sourceNodeId!, _replay.Cols, _replay.Rows);
        }
        return result with
        {
            PreviewJpeg = jpeg,
            PreviewAvailable = jpeg is not null,
            PreviewWidth = previewWidth,
            PreviewHeight = previewHeight,
            ReplayInput = replayInput,
            DeferredArtifacts = null
        };
    }

    public void Dispose()
    {
        var preview = Interlocked.Exchange(ref _preview, null);
        var replay = Interlocked.Exchange(ref _replay, null);
        if (!ReferenceEquals(preview, replay)) replay?.Dispose();
        preview?.Dispose();
    }
}
