using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OpenCvSharp;

namespace VisionStudio.Imaging;

/// <summary>
/// 只读共享、引用计数的不可变图像帧包装器（用于 Shadow Mode 同帧并行验证）。
/// 底层 <see cref="Mat"/> 在创建时只克隆一次；每次分发只增加引用计数并通过
/// <see cref="VisionImage.FromLease"/> 借出只读视图，所有租约释放后才释放原生内存。
/// </summary>
public sealed class SharedImageFrame : IDisposable
{
    private Mat? _mat;
    private int _refCount;
    private readonly Lazy<string> _contentHash;

    private SharedImageFrame(Mat ownedMat)
    {
        _mat = ownedMat ?? throw new ArgumentNullException(nameof(ownedMat));
        Width = ownedMat.Width;
        Height = ownedMat.Height;
        Channels = ownedMat.Channels();
        MatTypeValue = (int)ownedMat.Type();
        _refCount = 1;
        _contentHash = new Lazy<string>(() => ComputeContentHash(ownedMat), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public int MatTypeValue { get; }
    public int ReferenceCount => Volatile.Read(ref _refCount);

    /// <summary>基于图像宽高、像素类型与逐行像素字节计算的 SHA-256 内容指纹。</summary>
    public string ContentHash => _contentHash.Value;

    public static SharedImageFrame FromMat(Mat source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Empty())
            throw new ArgumentException("Cannot create SharedImageFrame from an empty Mat.", nameof(source));
        return new SharedImageFrame(source.Clone());
    }

    public static SharedImageFrame FromRawGray8(byte[] pixels, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Width and height must be positive.");
        if (pixels.Length < width * height)
            throw new ArgumentException($"Expected at least {width * height} bytes, got {pixels.Length}.", nameof(pixels));

        var mat = new Mat(height, width, MatType.CV_8UC1);
        try
        {
            Marshal.Copy(pixels, 0, mat.Data, width * height);
            return new SharedImageFrame(mat);
        }
        catch
        {
            mat.Dispose();
            throw;
        }
    }

    /// <summary>尝试增加引用计数并返回租约句柄；若帧已释放则返回 null。</summary>
    public IDisposable? TryAcquireLease()
    {
        while (true)
        {
            var current = Volatile.Read(ref _refCount);
            if (current <= 0) return null;
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                return new Lease(this);
        }
    }

    /// <summary>获取只读共享的 <see cref="VisionImage"/> 租约视图，不发生像素拷贝。</summary>
    public VisionImage AcquireVisionImage()
    {
        var lease = TryAcquireLease()
            ?? throw new ObjectDisposedException(nameof(SharedImageFrame));
        var mat = _mat ?? throw new ObjectDisposedException(nameof(SharedImageFrame));
        return VisionImage.FromLease(mat, lease);
    }

    /// <summary>计算任意 <see cref="Mat"/> 的内容指纹，用于对比正式配方与候选配方输入一致性。</summary>
    public static string ComputeContentHash(Mat mat)
    {
        ArgumentNullException.ThrowIfNull(mat);
        if (mat.Empty()) return string.Empty;

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<int> header = [mat.Width, mat.Height, (int)mat.Type(), mat.Channels()];
        hasher.AppendData(MemoryMarshal.AsBytes(header));

        var rowBytes = mat.Cols * mat.ElemSize();
        if (mat.IsContinuous())
        {
            var total = rowBytes * mat.Rows;
            var buffer = new byte[total];
            Marshal.Copy(mat.Data, buffer, 0, total);
            hasher.AppendData(buffer);
        }
        else
        {
            var rowBuffer = new byte[rowBytes];
            var step = (long)mat.Step();
            for (var r = 0; r < mat.Rows; r++)
            {
                Marshal.Copy(IntPtr.Add(mat.Data, (int)(r * step)), rowBuffer, 0, rowBytes);
                hasher.AppendData(rowBuffer);
            }
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    public void Dispose() => ReleaseRef();

    private void ReleaseRef()
    {
        var remaining = Interlocked.Decrement(ref _refCount);
        if (remaining == 0)
        {
            Interlocked.Exchange(ref _mat, null)?.Dispose();
        }
    }

    private sealed class Lease(SharedImageFrame owner) : IDisposable
    {
        private SharedImageFrame? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseRef();
        }
    }
}
