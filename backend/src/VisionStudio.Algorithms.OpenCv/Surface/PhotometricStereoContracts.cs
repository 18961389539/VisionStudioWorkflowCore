using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Surface;

public sealed record PhotometricLight(
    string FrameKey,
    double Lx,
    double Ly,
    double Lz,
    double Intensity = 1.0);

public sealed record PhotometricStereoResult(
    Mat NormalX,
    Mat NormalY,
    Mat NormalZ,
    Mat Albedo,
    Mat Residual,
    Mat ValidMask,
    Mat ConfidenceMap,
    double ConditionNumber,
    double ValidRatio,
    int EffectiveBitDepth,
    double EffectiveMaxValue,
    bool HighBitAligned) : IDisposable
{
    private int _ownedMask = 0x7F;
    private bool _disposed;

    public Mat TakeNormalX() => TakeMat(0, NormalX);
    public Mat TakeNormalY() => TakeMat(1, NormalY);
    public Mat TakeNormalZ() => TakeMat(2, NormalZ);
    public Mat TakeAlbedo() => TakeMat(3, Albedo);
    public Mat TakeResidual() => TakeMat(4, Residual);
    public Mat TakeValidMask() => TakeMat(5, ValidMask);
    public Mat TakeConfidenceMap() => TakeMat(6, ConfidenceMap);

    private Mat TakeMat(int bit, Mat mat)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var mask = 1 << bit;
        if ((_ownedMask & mask) == 0)
            throw new InvalidOperationException("Mat ownership has already been transferred.");
        _ownedMask &= ~mask;
        return mat;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if ((_ownedMask & (1 << 0)) != 0) NormalX.Dispose();
        if ((_ownedMask & (1 << 1)) != 0) NormalY.Dispose();
        if ((_ownedMask & (1 << 2)) != 0) NormalZ.Dispose();
        if ((_ownedMask & (1 << 3)) != 0) Albedo.Dispose();
        if ((_ownedMask & (1 << 4)) != 0) Residual.Dispose();
        if ((_ownedMask & (1 << 5)) != 0) ValidMask.Dispose();
        if ((_ownedMask & (1 << 6)) != 0) ConfidenceMap.Dispose();
        _ownedMask = 0;
    }
}
