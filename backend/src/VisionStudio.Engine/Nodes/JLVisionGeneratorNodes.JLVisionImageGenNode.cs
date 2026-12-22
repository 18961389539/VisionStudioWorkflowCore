using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 生成器节点（jlvision.imageGen / regionGen / contourGen）：从万能算子节点拆出的无输入入口
/// （2026-12-18 P2，沿用 jlvision.dxf/worldPlane 的拆分先例）。
///
/// 执行逻辑委托给对应的万能算子执行器——算子表（JlImageOperations 等）不拆，
/// 生成器仍是表里的 IgnoresInput 条目，拆分的价值在目录端口（没有用不上的输入口）与
/// 工具箱入口（不用在上百个下拉项里找 gen*），不在执行语义。委托前显式校验算子确实是
/// 生成器，拒绝把 imageGen 当 imageOp 用（目录下拉不会出现，但手工 JSON/未迁移文档可能）。
/// </summary>
public sealed class JLVisionImageGenNode : IVisionNodeExecutor
{
    public string Type => "jlvision.imageGen";

    private static readonly HashSet<string> ManagedGenerators = new(StringComparer.Ordinal)
    {
        "genGeometricShapes", "genNoise", "genTestTexture", "genDefectSample"
    };

    private readonly JLVisionImageOpNode inner = new();

    public async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        // 所有参数经统一解析器读取：节点显式值优先，缺省值只来自目录 schema（默认值唯一来源）。
        // outputBitDepth / outputColorSpace / pixelBudget 已在目录声明，读取未声明参数会抛契约异常。
        var parameters = NodeParameterResolver.For(Type, node);
        var key = parameters.String("operator").Trim();
        var isManaged = ManagedGenerators.Contains(key);
        if (!isManaged && !JlImageOperations.Resolve(key).IgnoresInput)
            throw new InvalidOperationException($"jlvision.imageGen operator '{key}' is not a generator; use jlvision.imageOp instead.");

        var width = ProtocolFraming.RequireRange(parameters.Int("size"), 1, 32768, "jlvision.imageGen size");
        var height = ProtocolFraming.RequireRange(parameters.Int("size2"), 1, 32768, "jlvision.imageGen size2");
        var maxOutputPixels = ProtocolFraming.RequireRange(parameters.Int("maxOutputPixels"), 1000, 500_000_000, "jlvision.imageGen maxOutputPixels");
        var pixelBudget = ProtocolFraming.RequireRange(parameters.Int("pixelBudget"), 1000, 500_000_000, "jlvision.imageGen pixelBudget");
        var effectiveBudget = Math.Min(maxOutputPixels, pixelBudget);
        var totalPixels = (long)width * height;
        if (totalPixels > effectiveBudget)
            throw new InvalidOperationException(
                $"jlvision.imageGen.pixelBudgetExceeded: {width}x{height} ({totalPixels} px) exceeds budget ({effectiveBudget} px).");

        var seed = parameters.Int("seed");
        var sampleIndex = ProtocolFraming.RequireRange(parameters.Int("sampleIndex"), 0, 1_000_000, "jlvision.imageGen sampleIndex");
        var patternMode = parameters.String("patternMode").Trim().ToLowerInvariant();
        var defectCount = ProtocolFraming.RequireRange(parameters.Int("defectCount"), 0, 100, "jlvision.imageGen defectCount");
        var noiseSigma = parameters.Double("noiseSigma");
        if (!double.IsFinite(noiseSigma) || noiseSigma is < 0 or > 255)
            throw new InvalidOperationException("jlvision.imageGen noiseSigma must be within 0..255.");

        var outputBitDepth = parameters.String("outputBitDepth").Trim().ToLowerInvariant();
        var outputColorSpace = parameters.String("outputColorSpace").Trim().ToLowerInvariant();

        VisionImage generatedImage;
        VisionImage overlayImage;
        string backend;
        string baseDiagnostics;

        if (!isManaged)
        {
            var nativeResult = await inner.ExecuteAsync(context, node, cancellationToken);
            generatedImage = nativeResult.Outputs["image"].Require<VisionImage>("image");
            overlayImage = nativeResult.Outputs["overlay"].Require<VisionImage>("overlay");
            backend = nativeResult.Summary.TryGetValue("algorithmBackend", out var b) ? Convert.ToString(b) ?? "jlvision" : "jlvision";
            baseDiagnostics = nativeResult.Outputs.TryGetValue("diagnostics", out var d) ? d.Require<string>("diagnostics") : "{}";
        }
        else
        {
            var effectiveSeed = unchecked(seed + sampleIndex * 1_000_003);
            var rng = new Random(effectiveSeed);
            using var rawMat = GenerateManagedMat(key, width, height, patternMode, defectCount, noiseSigma, rng);
            var mat8 = rawMat.Clone();
            generatedImage = VisionImage.Own(mat8);
            overlayImage = VisionImage.Own(mat8.Clone());
            backend = "opencv-synthetic";
            baseDiagnostics = JsonSerializer.Serialize(new { nodeType = Type, @operator = key, width, height, seed, sampleIndex, effectiveSeed, patternMode });
        }

        // Apply optional color space & bit depth conversion
        var finalColorSpace = JlVisionGeneratorAlgorithms.ApplyColorSpaceAndBitDepth(ref generatedImage, outputColorSpace, outputBitDepth);
        var testTags = new[]
        {
            new KeyValuePair<string, string>("isTestData", "true"),
            new KeyValuePair<string, string>("dataOrigin", "synthetic-test-only"),
            new KeyValuePair<string, string>("seed", seed.ToString()),
            new KeyValuePair<string, string>("sampleIndex", sampleIndex.ToString()),
            new KeyValuePair<string, string>("generatorOperator", key),
            new KeyValuePair<string, string>("colorSpace", finalColorSpace)
        };
        generatedImage.SetMetadata(testTags);

        var generationParamsJson = JsonSerializer.Serialize(new
        {
            @operator = key,
            width,
            height,
            seed,
            sampleIndex,
            effectiveSeed = unchecked(seed + sampleIndex * 1_000_003),
            patternMode,
            defectCount = key == "genDefectSample" ? defectCount : 0,
            noiseSigma,
            outputBitDepth,
            outputColorSpace = finalColorSpace,
            isTestData = true,
            dataOrigin = "synthetic-test-only"
        });

        using var ctx = PreprocessContract.PrepareFromImage(context, node, Type, generatedImage,
            new PreprocessOptions(AllowRoi: false, DefaultBackend: backend),
            cancellationToken: cancellationToken);

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["image"] = VisionValue.Image(generatedImage),
            ["overlay"] = VisionValue.Image(overlayImage),
            ["operator"] = VisionValue.String(key),
            ["width"] = VisionValue.Integer(generatedImage.Width),
            ["height"] = VisionValue.Integer(generatedImage.Height),
            ["seed"] = VisionValue.Integer(seed),
            ["sampleIndex"] = VisionValue.Integer(sampleIndex),
            ["isTestData"] = VisionValue.Boolean(true),
            ["generationParamsJson"] = VisionValue.String(generationParamsJson),
            ["diagnostics"] = VisionValue.String(baseDiagnostics)
        };

        return PreprocessContract.Finish(ctx, new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["operator"] = key,
                ["width"] = generatedImage.Width,
                ["height"] = generatedImage.Height,
                ["seed"] = seed,
                ["sampleIndex"] = sampleIndex,
                ["isTestData"] = true,
                ["algorithmBackend"] = backend,
                ["diagnostics"] = baseDiagnostics
            }), outputImage: generatedImage, outputColorSpace: finalColorSpace, algorithmBackend: backend);
    }

    private static Mat GenerateManagedMat(string key, int width, int height, string patternMode, int defectCount, double noiseSigma, Random rng)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(128));
        try
        {
            switch (key)
            {
                case "genGeometricShapes":
                {
                    mat.SetTo(Scalar.All(24));
                    var cx = width / 2 + rng.Next(-Math.Max(1, width / 8), Math.Max(2, width / 8));
                    var cy = height / 2 + rng.Next(-Math.Max(1, height / 8), Math.Max(2, height / 8));
                    var radius = Math.Max(4, Math.Min(width, height) / 4);
                    if (patternMode is "rectangle")
                        Cv2.Rectangle(mat, new Rect(Math.Max(0, cx - radius), Math.Max(0, cy - radius), Math.Min(width, radius * 2), Math.Min(height, radius * 2)), Scalar.All(220), -1);
                    else if (patternMode is "grid")
                    {
                        var step = Math.Max(8, Math.Min(width, height) / 8);
                        for (var x = 0; x < width; x += step) Cv2.Line(mat, new Point(x, 0), new Point(x, height - 1), Scalar.All(200), 1);
                        for (var y = 0; y < height; y += step) Cv2.Line(mat, new Point(0, y), new Point(width - 1, y), Scalar.All(200), 1);
                    }
                    else
                    {
                        Cv2.Circle(mat, new Point(cx, cy), radius, Scalar.All(220), -1);
                        Cv2.Rectangle(mat, new Rect(Math.Max(0, width / 10), Math.Max(0, height / 10), Math.Max(4, width / 5), Math.Max(4, height / 5)), Scalar.All(160), 2);
                    }
                    break;
                }
                case "genNoise":
                {
                    var buffer = new byte[width * height];
                    if (patternMode == "uniform")
                    {
                        var span = Math.Max(1, (int)Math.Round(noiseSigma * 2.0));
                        for (var i = 0; i < buffer.Length; i++)
                            buffer[i] = (byte)Math.Clamp(128 + rng.Next(-span, span + 1), 0, 255);
                    }
                    else if (patternMode == "saltpepper")
                    {
                        var prob = Math.Clamp(noiseSigma / 255.0, 0.01, 0.5);
                        for (var i = 0; i < buffer.Length; i++)
                        {
                            var u = rng.NextDouble();
                            buffer[i] = u < prob * 0.5 ? (byte)0 : u < prob ? (byte)255 : (byte)128;
                        }
                    }
                    else
                    {
                        for (var i = 0; i < buffer.Length; i++)
                        {
                            var u1 = Math.Max(1e-12, 1.0 - rng.NextDouble());
                            var u2 = 1.0 - rng.NextDouble();
                            var z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
                            buffer[i] = (byte)Math.Clamp((int)Math.Round(128.0 + z * noiseSigma), 0, 255);
                        }
                    }
                    CopyBytesToGrayMat(mat, buffer, width, height);
                    break;
                }
                case "genTestTexture":
                {
                    var buffer = new byte[width * height];
                    var period = Math.Max(8, Math.Min(width, height) / 8);
                    for (var y = 0; y < height; y++)
                    {
                        for (var x = 0; x < width; x++)
                        {
                            byte val;
                            if (patternMode == "sinusoid")
                                val = (byte)Math.Clamp((int)Math.Round(127.5 + 127.5 * Math.Sin(2.0 * Math.PI * x / period)), 0, 255);
                            else if (patternMode == "rings")
                            {
                                var r = Math.Sqrt((x - width * 0.5) * (x - width * 0.5) + (y - height * 0.5) * (y - height * 0.5));
                                val = (byte)Math.Clamp((int)Math.Round(127.5 + 127.5 * Math.Sin(2.0 * Math.PI * r / period)), 0, 255);
                            }
                            else // checkerboard
                            {
                                var bx = (x / period) % 2;
                                var by = (y / period) % 2;
                                val = (bx ^ by) == 0 ? (byte)230 : (byte)25;
                            }
                            buffer[y * width + x] = val;
                        }
                    }
                    CopyBytesToGrayMat(mat, buffer, width, height);
                    break;
                }
                case "genDefectSample":
                {
                    // Clean background + seeded background noise + synthetic scratches/spots
                    mat.SetTo(Scalar.All(160));
                    if (noiseSigma > 0)
                    {
                        var buffer = new byte[width * height];
                        for (var i = 0; i < buffer.Length; i++)
                        {
                            var u1 = Math.Max(1e-12, 1.0 - rng.NextDouble());
                            var u2 = 1.0 - rng.NextDouble();
                            var z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
                            buffer[i] = (byte)Math.Clamp((int)Math.Round(160.0 + z * (noiseSigma * 0.25)), 0, 255);
                        }
                        CopyBytesToGrayMat(mat, buffer, width, height);
                    }
                    for (var i = 0; i < defectCount; i++)
                    {
                        var isScratch = patternMode == "scratch" || (patternMode != "spot" && i % 2 == 0);
                        if (isScratch)
                        {
                            var p1 = new Point(rng.Next(0, width), rng.Next(0, height));
                            var p2 = new Point(Math.Clamp(p1.X + rng.Next(-width / 3, width / 3 + 1), 0, width - 1),
                                               Math.Clamp(p1.Y + rng.Next(-height / 3, height / 3 + 1), 0, height - 1));
                            Cv2.Line(mat, p1, p2, Scalar.All(i % 3 == 0 ? 30 : 245), Math.Max(1, Math.Min(width, height) / 128));
                        }
                        else
                        {
                            var center = new Point(rng.Next(4, Math.Max(5, width - 4)), rng.Next(4, Math.Max(5, height - 4)));
                            var r = rng.Next(2, Math.Max(3, Math.Min(width, height) / 16));
                            Cv2.Circle(mat, center, r, Scalar.All(i % 2 == 0 ? 25 : 245), -1);
                        }
                    }
                    break;
                }
            }
            return mat;
        }
        catch
        {
            mat.Dispose();
            throw;
        }
    }

    private static void CopyBytesToGrayMat(Mat mat, byte[] buffer, int width, int height)
    {
        for (var y = 0; y < height; y++)
            System.Runtime.InteropServices.Marshal.Copy(buffer, y * width, mat.Ptr(y), width);
    }
}
