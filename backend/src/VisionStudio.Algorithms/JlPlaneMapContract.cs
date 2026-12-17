using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

/// <summary>A serializable companion contract binds both coordinate images to one calibrated map.</summary>
internal sealed record JlPlaneMapContract(int Version, string Producer, int SourceWidth, int SourceHeight,
    int Width, int Height, string Unit, double PixelSize, string CalibrationFingerprint, string RowsFingerprint, string ColumnsFingerprint,
    string? CalibrationVersion = null, string? SourceFrame = null)
{
    internal static string Create(string producer, int sourceWidth, int sourceHeight, string unit, double pixelSize,
        string calibration, string pose, Mat rows, Mat columns, string? calibrationVersion = null, string? sourceFrame = null) => JsonSerializer.Serialize(new JlPlaneMapContract(
            1, producer, sourceWidth, sourceHeight, rows.Width, rows.Height, unit, pixelSize,
            // applyMap only has the calibration string; the pose is already bound by RowsFingerprint/ColumnsFingerprint.
            ComputeCalibrationFingerprint(calibration), Fingerprint(rows), Fingerprint(columns),
            calibrationVersion, sourceFrame));

    internal static string ComputeCalibrationFingerprint(string calibration) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(calibration)));

    internal static JlPlaneMapContract Validate(VisionPlaneMap map, Mat source,
        string? currentSourceFrame = null, string? currentCalibrationFingerprint = null, string? currentCalibrationVersion = null)
    {
        if (map.Rows.NativeImage is not Mat rows || map.Columns.NativeImage is not Mat columns)
            throw new InvalidOperationException("mapRef 不包含可用的行列坐标图；请重新生成映射。");
        return Validate(map.Contract, source, rows, columns, currentSourceFrame, currentCalibrationFingerprint, currentCalibrationVersion);
    }

    internal static JlPlaneMapContract Validate(string json, Mat source, Mat rows, Mat columns,
        string? currentSourceFrame = null, string? currentCalibrationFingerprint = null, string? currentCalibrationVersion = null)
    {
        JlPlaneMapContract? info;
        try { info = JsonSerializer.Deserialize<JlPlaneMapContract>(json); }
        catch (JsonException ex) { throw new InvalidOperationException("映射描述无效；请连接生成映射表节点输出的 mapRef。", ex); }
        if (info is null || info.Version != 1 || string.IsNullOrWhiteSpace(info.Producer) ||
            info.Unit is not ("m" or "cm" or "mm" or "um") || !double.IsFinite(info.PixelSize) || info.PixelSize <= 0 ||
            string.IsNullOrWhiteSpace(info.CalibrationFingerprint))
            throw new InvalidOperationException("映射描述缺失或版本无效；请重新生成映射。");
        if (source.Width != info.SourceWidth || source.Height != info.SourceHeight)
            throw new InvalidOperationException($"mapRef source-size mismatch: expected {info.SourceWidth}x{info.SourceHeight}, actual {source.Width}x{source.Height}; regenerate the map for this camera resolution.");
        if (rows.Type() != MatType.CV_32FC1 || columns.Type() != MatType.CV_32FC1)
            throw new InvalidOperationException($"mapRef data-type mismatch: expected CV_32FC1/CV_32FC1, actual {rows.Type()}/{columns.Type()}.");
        if (rows.Width != info.Width || rows.Height != info.Height || columns.Width != info.Width || columns.Height != info.Height)
            throw new InvalidOperationException($"mapRef map-size mismatch: expected {info.Width}x{info.Height}, actual rows {rows.Width}x{rows.Height}, columns {columns.Width}x{columns.Height}.");
        if (currentSourceFrame is not null && !string.Equals(currentSourceFrame, info.SourceFrame, StringComparison.Ordinal))
            throw new InvalidOperationException($"mapRef source-frame mismatch: expected '{info.SourceFrame ?? "missing"}', actual '{currentSourceFrame}'.");
        if (currentCalibrationFingerprint is not null && !string.Equals(currentCalibrationFingerprint, info.CalibrationFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"mapRef calibration-version/fingerprint mismatch: expected '{info.CalibrationFingerprint}', actual '{currentCalibrationFingerprint}'.");
        if (currentCalibrationVersion is not null && info.CalibrationVersion is not null &&
            !string.Equals(currentCalibrationVersion, info.CalibrationVersion, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"mapRef calibration-version mismatch: expected '{info.CalibrationVersion}', actual '{currentCalibrationVersion}'.");
        if (Fingerprint(rows) != info.RowsFingerprint || Fingerprint(columns) != info.ColumnsFingerprint)
            throw new InvalidOperationException("mapRef 内的行列坐标图与契约不匹配，映射引用已损坏或被改写；请重新生成并连接 mapRef。");
        return info;
    }

    private static string Fingerprint(Mat mat)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var row = new byte[checked((int)(mat.Cols * mat.ElemSize()))];
        var rows = mat.Rows;
        for (var y = 0; y < rows; y++)
        {
            Marshal.Copy(mat.Ptr(y), row, 0, row.Length);
            hash.AppendData(row);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
