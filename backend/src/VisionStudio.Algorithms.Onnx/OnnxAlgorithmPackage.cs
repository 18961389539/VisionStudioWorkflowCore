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
            if (requested == "cpu") return new CachedSession(new InferenceSession(path), "cpu", null);
            var candidates = requested == "auto" ? new[] { "cuda", "dml", "cpu" } : new[] { requested };
            var errors = new List<string>();
            foreach (var candidate in candidates)
            {
                if (candidate == "cpu")
                    return new CachedSession(new InferenceSession(path), "cpu", requested == "auto" && errors.Count > 0 ? string.Join("; ", errors) : null);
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
                    errors.Add($"{candidate}: {ex.Message}");
                    if (requested != "auto") break;
                }
            }
            if (requested == "auto")
                return new CachedSession(new InferenceSession(path), "cpu", string.Join("; ", errors));
            throw new InvalidOperationException(
                $"[execution-provider-unavailable] Execution provider '{requested}' is not available in this ONNX Runtime build ({string.Join("; ", errors)}). Use an ONNX Runtime package that ships that provider, or select cpu/auto.");
        }
    }
}
