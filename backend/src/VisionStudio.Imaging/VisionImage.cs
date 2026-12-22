using OpenCvSharp;

// 程序集归属：VisionStudio.Imaging（2026-11-25 从 VisionStudio.Engine 迁出）。
// 算法层只依赖本类型与 VisionRoi，不应反向依赖引擎运行时。

namespace VisionStudio.Imaging;

/// <summary>
/// Workflow-owned image wrapper. It can own a Mat directly or hold a lease to a shared camera frame.
/// </summary>
public sealed class VisionImage : IVisionImage, IDisposable
{
    private static long _cloneOwnedCount;
    [ThreadStatic] private static long _cloneOwnedCountCurrentThread;
    private IDisposable? _owner;
    private readonly bool _ownsMat;
    private Mat? _mat;
    private readonly Dictionary<string, string> _metadata = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>进程内 VisionImage.CloneOwned() 调用次数（性能基准确认图像复制次数的轻量计数）。</summary>
    public static long CloneOwnedCount => Interlocked.Read(ref _cloneOwnedCount);

    /// <summary>当前线程 VisionImage.CloneOwned() 调用次数，并发基准按工位线程隔离统计。</summary>
    public static long CloneOwnedCountForCurrentThread => _cloneOwnedCountCurrentThread;
    internal string CoordinateFrame { get; private set; }

    private VisionImage(Mat mat, bool ownsMat, IDisposable? owner, string coordinateFrame = "CurrentImage")
    {
        _mat = mat;
        _ownsMat = ownsMat;
        _owner = owner;
        CoordinateFrame = coordinateFrame;
    }

    public Mat Mat => _mat ?? throw new ObjectDisposedException(nameof(VisionImage));
    public int Width => Mat.Width;
    public int Height => Mat.Height;
    public object NativeImage => Mat;

    /// <summary>Node-specific provenance that must travel with an owned image without changing pixel storage.</summary>
    public IReadOnlyDictionary<string, string> Metadata => _metadata;

    internal void SetMetadata(IEnumerable<KeyValuePair<string, string>> values)
    {
        _metadata.Clear();
        foreach (var (key, value) in values)
            if (!string.IsNullOrWhiteSpace(key)) _metadata[key] = value;
    }

    internal void InheritMetadataFrom(VisionImage? source)
    {
        if (source is null || ReferenceEquals(source, this) || source._metadata.Count == 0) return;
        foreach (var (key, value) in source._metadata)
            if (!string.IsNullOrWhiteSpace(key) && !_metadata.ContainsKey(key))
                _metadata[key] = value;
    }

    public static VisionImage Own(Mat mat) => new(mat, ownsMat: true, owner: null);
    public static VisionImage Borrow(Mat mat) => new(mat, ownsMat: false, owner: null);

    /// <summary>
    /// 借用外部生命周期管理的像素缓冲（相机帧租约等）。
    /// 调用方把"谁负责释放"一起传进来，因此本层不需要知道租约类型——
    /// 这层是算法与相机实现之间的下沉点，不能反向依赖 CameraFrameLease。
    /// </summary>
    public static VisionImage FromLease(Mat image, IDisposable owner) => new(image, ownsMat: false, owner);
    public VisionImage CloneOwned()
    {
        Interlocked.Increment(ref _cloneOwnedCount);
        _cloneOwnedCountCurrentThread++;
        var clone = new VisionImage(Mat.Clone(), ownsMat: true, owner: null, CoordinateFrame);
        foreach (var (key, value) in _metadata) clone._metadata[key] = value;
        return clone;
    }

    internal void SetCoordinateFrame(string coordinateFrame)
    {
        if (string.IsNullOrWhiteSpace(coordinateFrame))
            throw new ArgumentException("Image coordinate frame cannot be empty.", nameof(coordinateFrame));
        CoordinateFrame = coordinateFrame;
    }

    public void Dispose()
    {
        var mat = Interlocked.Exchange(ref _mat, null);
        if (_ownsMat) mat?.Dispose();
        Interlocked.Exchange(ref _owner, null)?.Dispose();
    }
}
