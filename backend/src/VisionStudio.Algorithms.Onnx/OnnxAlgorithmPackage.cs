using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace VisionStudio.Algorithms.Onnx;

public sealed class OnnxAlgorithmPackage : IVisionAlgorithmPackage, IOnnxInferenceBackend
{
    public AlgorithmPackageDescriptor Descriptor { get; } = new(
        Id: AlgorithmPackageIds.Onnx,
        DisplayName: "VisionStudio ONNX Runtime Inference",
        Version: "0.63.0",
        Tier: AlgorithmLicenseTier.Standard,
        RequiresCommercialLicense: false,
        SupportedPlatforms: ["*"],
        Description: "ONNX Runtime deep learning inference backend supporting CPU, CUDA, and DirectML execution providers.");

    public void RegisterBackends(AlgorithmPackageRegistry registry) =>
        registry.SetBackend<IOnnxInferenceBackend>(AlgorithmPackageIds.Onnx, this);

    public string ProbeNativeRuntime() => GetVersionString();

    public string GetVersionString() =>
        typeof(InferenceSession).Assembly.GetName().Version?.ToString() ?? "unknown";

    public static string ComputeFileSha256(string modelPath)
    {
        var fullPath = Path.GetFullPath(modelPath);
        using var stream = File.OpenRead(fullPath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static void VerifyFileSha256(string modelPath, string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
            throw new ArgumentException("Expected SHA256 must not be empty.", nameof(expectedSha256));
        var actual = ComputeFileSha256(modelPath);
        var expected = expectedSha256.Trim();
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"[model-checksum-mismatch] ONNX model '{Path.GetFullPath(modelPath)}' SHA256 mismatch: expected '{expected}', actual '{actual}'. The model file may have been replaced or tampered.");
        }
    }

    public static bool IsVramOrOomException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is OutOfMemoryException) return true;
            var msg = current.Message;
            if (string.IsNullOrEmpty(msg)) continue;
            if (msg.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("OOM", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("VRAM", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("cudaMalloc", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("BFCArena", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Failed to allocate memory", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("insufficient memory", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("DXGI_ERROR_DEVICE_REMOVED", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("E_OUTOFMEMORY", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public IOnnxSessionHandle LoadSession(string modelPath, string executionProvider) =>
        new OnnxSessionHandle(modelPath, executionProvider);

    public OnnxOutputTensorData[] RunInference(
        IOnnxSessionHandle session,
        OnnxPreparedTensor input,
        IReadOnlyList<string>? outputNames,
        string modelPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (session is not OnnxSessionHandle handle)
            throw new InvalidOperationException("ONNX session handle was not created by OnnxAlgorithmPackage.");

        string[] requested;
        if (outputNames is null || outputNames.Count == 0)
        {
            requested = handle.Session.OutputMetadata.Keys.ToArray();
        }
        else
        {
            requested = outputNames.Select(n => n.Trim()).Where(n => n.Length > 0).ToArray();
            if (requested.Length == 0) requested = handle.Session.OutputMetadata.Keys.ToArray();
            foreach (var output in requested)
            {
                if (!handle.Session.OutputMetadata.ContainsKey(output))
                    throw new InvalidOperationException($"ONNX output '{output}' does not exist.");
            }
        }
        if (requested.Length == 0) throw new InvalidOperationException("ONNX model has no outputs.");

        var tensor = new DenseTensor<float>(input.Values, input.Dimensions);
        using var options = new RunOptions();
        using var cancellation = cancellationToken.Register(() => options.Terminate = true);
        try
        {
            using var result = handle.Session.Run(new[] { NamedOnnxValue.CreateFromTensor(input.InputName, tensor) }, requested, options);
            var list = new OnnxOutputTensorData[requested.Length];
            for (var i = 0; i < requested.Length; i++)
            {
                var outTensor = result[i].AsTensor<float>();
                list[i] = new OnnxOutputTensorData(outTensor.ToArray(), outTensor.Dimensions.ToArray(), result[i].Name);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return list;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"ONNX model '{modelPath}' inference failed: {ex.Message}", ex);
        }
    }

    private sealed class OnnxSessionHandle : IOnnxSessionHandle
    {
        private sealed class CachedSession(InferenceSession session, string provider, string? fallbackReason) : IDisposable
        {
            public InferenceSession Session { get; } = session;
            public string Provider { get; } = provider;
            public string? FallbackReason { get; } = fallbackReason;
            public void Dispose() => Session.Dispose();
        }

        private readonly AlgorithmModelCache.Lease _lease;

        public OnnxSessionHandle(string path, string executionProvider)
        {
            ModelPath = path;
            var file = new FileInfo(path);
            ModelSizeBytes = file.Length;
            ModelLastWriteUtc = file.LastWriteTimeUtc;
            using (var stream = File.OpenRead(file.FullName))
            {
                ModelSha256 = Convert.ToHexString(SHA256.HashData(stream));
            }

            var provider = string.IsNullOrWhiteSpace(executionProvider) ? "cpu" : executionProvider.Trim().ToLowerInvariant();
            _lease = AlgorithmModelCache.Acquire(
                $"onnx:{file.FullName}:{file.Length}:{file.LastWriteTimeUtc.Ticks}:{ModelSha256}:provider={provider}",
                () => CreateCachedSession(path, provider));

            var cached = (CachedSession)_lease.Model;
            Session = cached.Session;
            ExecutionProvider = cached.Provider;
            ProviderFallbackReason = cached.FallbackReason;
            InputMetadata = Session.InputMetadata.ToDictionary(
                p => p.Key,
                p => new OnnxTensorMetadata(p.Value.IsTensor, p.Value.ElementType, p.Value.Dimensions));
            OutputMetadata = Session.OutputMetadata.ToDictionary(
                p => p.Key,
                p => new OnnxTensorMetadata(p.Value.IsTensor, p.Value.ElementType, p.Value.Dimensions));
            var mm = Session.ModelMetadata;
            ModelMetadata = new OnnxModelMetadataInfo(
                mm.GraphName,
                mm.ProducerName,
                mm.Version,
                mm.Description,
                new Dictionary<string, string>(mm.CustomMetadataMap));
        }

        public InferenceSession Session { get; }
        public string ModelPath { get; }
        public string ModelSha256 { get; }
        public long ModelSizeBytes { get; }
        public DateTime ModelLastWriteUtc { get; }
        public string ExecutionProvider { get; }
        public string? ProviderFallbackReason { get; }
        public IReadOnlyDictionary<string, OnnxTensorMetadata> InputMetadata { get; }
        public IReadOnlyDictionary<string, OnnxTensorMetadata> OutputMetadata { get; }
        public OnnxModelMetadataInfo ModelMetadata { get; }

        public void Dispose() => _lease.Dispose();

        private static CachedSession CreateCachedSession(string path, string requested)
        {
            var normalized = requested switch
            {
                "cuda:fallback" => "cuda+cpu",
                "dml:fallback" => "dml+cpu",
                _ => requested
            };
            if (normalized == "cpu") return new CachedSession(new InferenceSession(path), "cpu", null);
            var allowFallback = normalized is "auto" or "cuda+cpu" or "dml+cpu";
            var candidates = normalized switch
            {
                "auto" => new[] { "cuda", "dml", "cpu" },
                "cuda+cpu" => new[] { "cuda", "cpu" },
                "dml+cpu" => new[] { "dml", "cpu" },
                _ => new[] { normalized }
            };
            var errors = new List<string>();
            var sawOom = false;
            foreach (var candidate in candidates)
            {
                if (candidate == "cpu")
                {
                    var reason = allowFallback && errors.Count > 0
                        ? $"{(sawOom ? "[vram-oom-fallback] " : string.Empty)}{string.Join("; ", errors)}"
                        : null;
                    return new CachedSession(new InferenceSession(path), "cpu", reason);
                }
                var options = new SessionOptions();
                try
                {
                    if (candidate == "cuda") options.AppendExecutionProvider_CUDA(0);
                    else if (candidate == "dml") options.AppendExecutionProvider_DML(0);
                    else throw new InvalidOperationException($"unknown provider '{candidate}'");
                    var session = new InferenceSession(path, options);
                    options.Dispose();
                    return new CachedSession(session, candidate, null);
                }
                catch (Exception ex)
                {
                    options.Dispose();
                    if (IsVramOrOomException(ex)) sawOom = true;
                    errors.Add($"{candidate}: {ex.Message}");
                    if (!allowFallback) break;
                }
            }
            if (allowFallback)
            {
                var reason = $"{(sawOom ? "[vram-oom-fallback] " : string.Empty)}{string.Join("; ", errors)}";
                return new CachedSession(new InferenceSession(path), "cpu", reason);
            }
            throw new InvalidOperationException(
                $"[execution-provider-unavailable] Execution provider '{requested}' is not available in this ONNX Runtime build ({string.Join("; ", errors)}). Use an ONNX Runtime package that ships that provider, or select cpu/auto.");
        }
    }
}
