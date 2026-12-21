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

        var key = node.GetString("operator", "genImageGrayRamp").Trim();
        var isManaged = ManagedGenerators.Contains(key);
        if (!isManaged && !JlImageOperations.Resolve(key).IgnoresInput)
            throw new InvalidOperationException($"jlvision.imageGen operator '{key}' is not a generator; use jlvision.imageOp instead.");

        var width = ProtocolFraming.RequireRange(node.GetInt("size", 256), 1, 32768, "jlvision.imageGen size");
        var height = ProtocolFraming.RequireRange(node.GetInt("size2", 256), 1, 32768, "jlvision.imageGen size2");
        var maxOutputPixels = ProtocolFraming.RequireRange(node.GetInt("maxOutputPixels", 100_000_000), 1000, 500_000_000, "jlvision.imageGen maxOutputPixels");
        var pixelBudget = ProtocolFraming.RequireRange(node.GetInt("pixelBudget", 64_000_000), 1000, 500_000_000, "jlvision.imageGen pixelBudget");
        var effectiveBudget = Math.Min(maxOutputPixels, pixelBudget);
        var totalPixels = (long)width * height;
        if (totalPixels > effectiveBudget)
            throw new InvalidOperationException(
                $"jlvision.imageGen.pixelBudgetExceeded: {width}x{height} ({totalPixels} px) exceeds budget ({effectiveBudget} px).");

        var seed = node.GetInt("seed", 42);
        var sampleIndex = ProtocolFraming.RequireRange(node.GetInt("sampleIndex", 0), 0, 1_000_000, "jlvision.imageGen sampleIndex");
        var patternMode = node.GetString("patternMode", "auto").Trim().ToLowerInvariant();
        var defectCount = ProtocolFraming.RequireRange(node.GetInt("defectCount", 3), 0, 100, "jlvision.imageGen defectCount");
        var noiseSigma = node.GetDouble("noiseSigma", 15.0);
        if (!double.IsFinite(noiseSigma) || noiseSigma is < 0 or > 255)
            throw new InvalidOperationException("jlvision.imageGen noiseSigma must be within 0..255.");

        var outputBitDepth = node.GetString("outputBitDepth", "auto").Trim().ToLowerInvariant();
        var outputColorSpace = node.GetString("outputColorSpace", "auto").Trim().ToLowerInvariant();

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
        var finalColorSpace = ApplyColorSpaceAndBitDepth(ref generatedImage, outputColorSpace, outputBitDepth);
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

    private static string ApplyColorSpaceAndBitDepth(ref VisionImage image, string outputColorSpace, string outputBitDepth)
    {
        var current = image.Mat;
        var currentCh = current.Channels();
        var targetColor = outputColorSpace;

        if (targetColor != "auto")
        {
            var colorMat = new Mat();
            try
            {
                if (targetColor is "gray" && currentCh != 1)
                    Cv2.CvtColor(current, colorMat, currentCh == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
                else if (targetColor is "srgb" or "linear" or "bgr" or "rgb" && currentCh == 1)
                    Cv2.CvtColor(current, colorMat, ColorConversionCodes.GRAY2BGR);
                else if (targetColor is "bgra" or "rgba" && currentCh == 1)
                    Cv2.CvtColor(current, colorMat, ColorConversionCodes.GRAY2BGRA);
                else if (targetColor is "bgra" or "rgba" && currentCh == 3)
                    Cv2.CvtColor(current, colorMat, ColorConversionCodes.BGR2BGRA);
                else
                    current.CopyTo(colorMat);

                var old = image;
                image = VisionImage.Own(colorMat);
                old.Dispose();
                current = image.Mat;
            }
            catch
            {
                colorMat.Dispose();
                throw;
            }
        }
        else
        {
            targetColor = currentCh == 1 ? "gray" : currentCh == 4 ? "bgra" : "bgr";
        }

        if (outputBitDepth is "16" or "32f" or "8")
        {
            var targetDepth = outputBitDepth == "16" ? MatType.CV_16U : outputBitDepth == "32f" ? MatType.CV_32F : MatType.CV_8U;
            if (current.Depth() != targetDepth)
            {
                double alpha = 1.0;
                if (current.Depth() == MatType.CV_8U && targetDepth == MatType.CV_16U) alpha = 257.0;
                else if (current.Depth() == MatType.CV_8U && targetDepth == MatType.CV_32F) alpha = 1.0 / 255.0;
                var depthMat = new Mat();
                try
                {
                    current.ConvertTo(depthMat, targetDepth, alpha);
                    var old = image;
                    image = VisionImage.Own(depthMat);
                    old.Dispose();
                }
                catch
                {
                    depthMat.Dispose();
                    throw;
                }
            }
        }

        return targetColor;
    }

    private static void CopyBytesToGrayMat(Mat mat, byte[] buffer, int width, int height)
    {
        for (var y = 0; y < height; y++)
            System.Runtime.InteropServices.Marshal.Copy(buffer, y * width, mat.Ptr(y), width);
    }
}

/// <summary>生成器节点：区域生成（genRectangle2/genEllipse/…），委托 <see cref="JLVisionRegionOpNode"/> 执行。</summary>
public sealed class JLVisionRegionGenNode : IVisionNodeExecutor
{
    public string Type => "jlvision.regionGen";

    private readonly JLVisionRegionOpNode inner = new();

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var key = node.GetString("operator", "genRectangle2").Trim();
        if (!JlRegionOperations.Resolve(key).IgnoresInput)
            throw new InvalidOperationException($"jlvision.regionGen operator '{key}' is not a generator; use jlvision.regionOp instead.");
        return inner.ExecuteAsync(context, node, cancellationToken);
    }
}

/// <summary>生成器节点：XLD 轮廓生成（genCircle/genEllipse/…）与参数化/测试轮廓生成。</summary>
public sealed class JLVisionContourGenNode : IVisionNodeExecutor
{
    public string Type => "jlvision.contourGen";

    private static readonly HashSet<string> ManagedGenerators = new(StringComparer.Ordinal)
    {
        "genLine", "genArc", "genPolygon", "genSpiral", "genParametric", "genSamplePoints", "genTestShape"
    };

    private readonly JLVisionContourOpNode inner = new();

    public async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = node.GetString("operator", "genCircle").Trim();
        var angleUnit = node.GetString("angleUnit", "rad").Trim().ToLowerInvariant();
        if (angleUnit is not ("rad" or "deg"))
            throw new InvalidOperationException("jlvision.contourGen angleUnit must be rad or deg.");
        var samplingMode = node.GetString("samplingMode", "auto").Trim().ToLowerInvariant();
        if (samplingMode is not ("auto" or "spacing" or "count"))
            throw new InvalidOperationException("jlvision.contourGen samplingMode must be auto, spacing or count.");
        var samplingSpacing = node.GetDouble("samplingSpacing", 2d);
        if (!double.IsFinite(samplingSpacing) || samplingSpacing <= 0d)
            throw new InvalidOperationException("jlvision.contourGen samplingSpacing must be finite and > 0.");
        var sampleCount = node.GetInt("sampleCount", 64);
        if (sampleCount is < 2 or > 20000)
            throw new InvalidOperationException("jlvision.contourGen sampleCount must be within 2..20000.");
        var seed = node.GetInt("seed", 42);
        var noiseSigma = node.GetDouble("noiseSigma", 0d);
        if (!double.IsFinite(noiseSigma) || noiseSigma < 0d)
            throw new InvalidOperationException("jlvision.contourGen noiseSigma must be finite and >= 0.");

        var coordinateFrame = node.GetString("coordinateFrame", "ImagePixel").Trim();
        var unit = node.GetString("unit", "px").Trim();
        if (string.IsNullOrWhiteSpace(coordinateFrame) || string.IsNullOrWhiteSpace(unit))
            throw new InvalidOperationException("jlvision.contourGen coordinateFrame and unit must be non-empty.");

        if (!ManagedGenerators.Contains(key))
        {
            if (!JlContourOperations.Resolve(key).IgnoresInput)
                throw new InvalidOperationException($"jlvision.contourGen operator '{key}' is not a generator; use jlvision.contourOp instead.");

            var nativeResult = await inner.ExecuteAsync(context, node, cancellationToken);
            var nativeContours = nativeResult.Outputs["contours"].Require<IReadOnlyList<VisionContour>>("contours");
            var firstNative = nativeContours.FirstOrDefault();
            var nativeStart = firstNative is { Points.Count: > 0 } ? firstNative.Points[0] : default;
            var nativeEnd = firstNative is { Points.Count: > 0 } ? firstNative.Points[^1] : default;
            var nativeSelfInt = nativeContours.Any(c => ContourCanonicalizer.FindSelfIntersection(c.Points, c.IsClosed, cancellationToken) is not null);
            var nativeParamsJson = JsonSerializer.Serialize(new
            {
                @operator = key,
                angleUnit,
                samplingMode,
                samplingSpacing,
                sampleCount,
                seed,
                noiseSigma,
                coordinateFrame,
                unit
            });
            var outputs = new Dictionary<string, VisionValue>(nativeResult.Outputs)
            {
                ["startPoint"] = VisionValue.Point(nativeStart),
                ["endPoint"] = VisionValue.Point(nativeEnd),
                ["isClosed"] = VisionValue.Boolean(firstNative?.IsClosed ?? true),
                ["isSelfIntersecting"] = VisionValue.Boolean(nativeSelfInt),
                ["generationParamsJson"] = VisionValue.String(nativeParamsJson)
            };
            return new NodeExecutorResult(outputs, nativeResult.Summary, nativeResult.Overlays);
        }

        double ToRad(double v) => angleUnit == "deg" ? v * Math.PI / 180d : v;

        var row = node.GetDouble("row", 0d);
        var column = node.GetDouble("column", 0d);
        var size = node.GetDouble("size", 5d);
        var length1 = node.GetDouble("length1", 10d);
        var phi = ToRad(node.GetDouble("phi", 0d));
        if (!double.IsFinite(row) || !double.IsFinite(column) || !double.IsFinite(size) || size < 0d || !double.IsFinite(length1) || length1 < 0d || !double.IsFinite(phi))
            throw new InvalidOperationException("jlvision.contourGen coordinates and sizes must be finite and nonnegative.");

        var hasExplicitClosed = node.Parameters is not null && node.Parameters.ContainsKey("closed");
        var closed = hasExplicitClosed
            ? node.GetBool("closed", true)
            : key is not ("genLine" or "genArc" or "genSpiral");

        if (closed && samplingMode == "count" && sampleCount < 3)
            throw new InvalidOperationException("jlvision.contourGen closed contour requires sampleCount >= 3.");

        var generatedPolys = new List<(VisionPoint2D[] Points, bool IsHole, int ParentIndex, bool Closed)>();

        switch (key)
        {
            case "genLine":
            {
                var endRow = node.GetDouble("endRow", 0d);
                var endCol = node.GetDouble("endColumn", 50d);
                if (!double.IsFinite(endRow) || !double.IsFinite(endCol))
                    throw new InvalidOperationException("jlvision.contourGen genLine end coordinates must be finite.");
                var len = Math.Sqrt((endCol - column) * (endCol - column) + (endRow - row) * (endRow - row));
                if (len <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genLine requires distinct start and end points (degenerate zero-length line).");
                var n = samplingMode switch
                {
                    "count" => sampleCount,
                    "spacing" => Math.Clamp((int)Math.Ceiling(len / samplingSpacing) + 1, 2, 20000),
                    _ => 2
                };
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = n > 1 ? i / (double)(n - 1) : 0d;
                    pts[i] = new VisionPoint2D(column + t * (endCol - column), row + t * (endRow - row));
                }
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genArc":
            {
                if (size <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genArc requires size (radius) > 0.");
                var a0 = ToRad(node.GetDouble("startAngle", 0d));
                var a1 = ToRad(node.GetDouble("endAngle", Math.PI));
                if (!double.IsFinite(a0) || !double.IsFinite(a1) || Math.Abs(a1 - a0) <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genArc requires non-zero angular sweep (startAngle != endAngle).");
                var arcLen = size * Math.Abs(a1 - a0);
                var n = samplingMode switch
                {
                    "count" => sampleCount,
                    "spacing" => Math.Clamp((int)Math.Ceiling(arcLen / samplingSpacing) + 1, 3, 20000),
                    _ => Math.Clamp((int)Math.Ceiling(arcLen / 2d) + 1, 16, 20000)
                };
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = n > 1 ? i / (double)(n - 1) : 0d;
                    var ang = a0 + t * (a1 - a0) + phi;
                    pts[i] = new VisionPoint2D(column + size * Math.Cos(ang), row + size * Math.Sin(ang));
                }
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genPolygon":
            {
                if (size <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genPolygon requires size (radius) > 0.");
                var sides = node.GetInt("sides", 6);
                if (sides is < 3 or > 1000)
                    throw new InvalidOperationException("jlvision.contourGen genPolygon sides must be within 3..1000.");
                var vertices = new VisionPoint2D[sides];
                for (var i = 0; i < sides; i++)
                {
                    var ang = phi + 2d * Math.PI * i / sides;
                    vertices[i] = new VisionPoint2D(column + size * Math.Cos(ang), row + size * Math.Sin(ang));
                }
                var pts = ApplySampling(vertices, closed, samplingMode, samplingSpacing, sampleCount);
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genSpiral":
            {
                var turns = node.GetDouble("turns", 3d);
                if (!double.IsFinite(turns) || turns <= 0d)
                    throw new InvalidOperationException("jlvision.contourGen genSpiral turns must be finite and > 0.");
                if (size <= 1e-9 && length1 <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genSpiral requires positive radius (size or length1 > 0).");
                var a0 = ToRad(node.GetDouble("startAngle", 0d));
                var sweep = 2d * Math.PI * turns;
                var approxLen = 0.5d * (size + length1) * sweep;
                var n = samplingMode switch
                {
                    "count" => sampleCount,
                    "spacing" => Math.Clamp((int)Math.Ceiling(approxLen / samplingSpacing) + 1, 8, 20000),
                    _ => Math.Clamp((int)Math.Ceiling(turns * 48d) + 1, 24, 20000)
                };
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = n > 1 ? i / (double)(n - 1) : 0d;
                    var r = size + t * (length1 - size);
                    var ang = a0 + phi + t * sweep;
                    pts[i] = new VisionPoint2D(column + r * Math.Cos(ang), row + r * Math.Sin(ang));
                }
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genParametric":
            {
                if (size <= 1e-9 || length1 <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genParametric requires size > 0 and length1 > 0.");
                var pType = node.GetString("parametricType", "lissajous").Trim().ToLowerInvariant();
                if (pType is not ("lissajous" or "rose" or "sine"))
                    throw new InvalidOperationException("jlvision.contourGen parametricType must be lissajous, rose or sine.");
                var freqX = node.GetDouble("freqX", 3d);
                var freqY = node.GetDouble("freqY", 2d);
                if (!double.IsFinite(freqX) || freqX <= 0d || !double.IsFinite(freqY) || freqY <= 0d)
                    throw new InvalidOperationException("jlvision.contourGen freqX and freqY must be finite and > 0.");
                var n = samplingMode == "count" ? sampleCount : 128;
                var cosP = Math.Cos(phi);
                var sinP = Math.Sin(phi);
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = (closed || pType != "sine")
                        ? 2d * Math.PI * i / n
                        : 2d * Math.PI * i / Math.Max(1, n - 1);
                    double lx, ly;
                    if (pType == "lissajous")
                    {
                        lx = size * Math.Sin(freqX * t);
                        ly = length1 * Math.Sin(freqY * t);
                    }
                    else if (pType == "rose")
                    {
                        var r = size * Math.Cos(freqX * t);
                        lx = r * Math.Cos(t);
                        ly = r * Math.Sin(t);
                    }
                    else
                    {
                        lx = (t / (2d * Math.PI) - 0.5d) * 2d * size;
                        ly = length1 * Math.Sin(freqX * t);
                    }
                    pts[i] = new VisionPoint2D(column + lx * cosP - ly * sinP, row + lx * sinP + ly * cosP);
                }
                if (samplingMode == "spacing")
                    pts = ApplySampling(pts, closed && pType != "sine", "spacing", samplingSpacing, sampleCount);
                generatedPolys.Add((pts, false, -1, closed && pType != "sine"));
                break;
            }
            case "genSamplePoints":
            {
                if (size <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genSamplePoints requires size > 0.");
                var n = samplingMode == "count"
                    ? sampleCount
                    : samplingMode == "spacing"
                        ? Math.Clamp((int)Math.Ceiling(2d * Math.PI * size / samplingSpacing), 3, 20000)
                        : 64;
                var rx = size;
                var ry = length1 > 1e-9 ? length1 : size;
                var rng = new Random(seed);
                var cosP = Math.Cos(phi);
                var sinP = Math.Sin(phi);
                var pts = new VisionPoint2D[n];
                for (var i = 0; i < n; i++)
                {
                    var t = 2d * Math.PI * i / n;
                    var jitter = noiseSigma > 0d ? NextGaussian(rng) * noiseSigma : 0d;
                    var lx = (rx + jitter) * Math.Cos(t);
                    var ly = (ry + jitter) * Math.Sin(t);
                    pts[i] = new VisionPoint2D(column + lx * cosP - ly * sinP, row + lx * sinP + ly * cosP);
                }
                generatedPolys.Add((pts, false, -1, closed));
                break;
            }
            case "genTestShape":
            {
                if (size <= 1e-9)
                    throw new InvalidOperationException("jlvision.contourGen genTestShape requires size > 0.");
                var pattern = node.GetString("testPattern", "notchedSquare").Trim();
                switch (pattern)
                {
                    case "notchedSquare":
                    {
                        var h = size;
                        var pts = new VisionPoint2D[]
                        {
                            new(column - h, row - h),
                            new(column - h * 0.3, row - h),
                            new(column, row - h * 0.6),
                            new(column + h * 0.3, row - h),
                            new(column + h, row - h),
                            new(column + h, row + h),
                            new(column - h, row + h)
                        };
                        generatedPolys.Add((ApplySampling(pts, closed, samplingMode, samplingSpacing, sampleCount), false, -1, closed));
                        break;
                    }
                    case "chamferedRect":
                    {
                        var hw = size;
                        var hh = length1 > 1e-9 ? length1 : size * 0.6;
                        var c = Math.Min(hw, hh) * 0.25;
                        var pts = new VisionPoint2D[]
                        {
                            new(column - hw + c, row - hh),
                            new(column + hw - c, row - hh),
                            new(column + hw, row - hh + c),
                            new(column + hw, row + hh - c),
                            new(column + hw - c, row + hh),
                            new(column - hw + c, row + hh),
                            new(column - hw, row + hh - c),
                            new(column - hw, row - hh + c)
                        };
                        generatedPolys.Add((ApplySampling(pts, closed, samplingMode, samplingSpacing, sampleCount), false, -1, closed));
                        break;
                    }
                    case "gear":
                    {
                        var teeth = 12;
                        var n = teeth * 4;
                        var pts = new VisionPoint2D[n];
                        var rInner = size * 0.8;
                        var rOuter = size;
                        for (var i = 0; i < n; i++)
                        {
                            var r = (i % 4 is 1 or 2) ? rOuter : rInner;
                            var ang = phi + 2d * Math.PI * i / n;
                            pts[i] = new VisionPoint2D(column + r * Math.Cos(ang), row + r * Math.Sin(ang));
                        }
                        generatedPolys.Add((ApplySampling(pts, closed, samplingMode, samplingSpacing, sampleCount), false, -1, closed));
                        break;
                    }
                    case "bowTie":
                    {
                        var h = size;
                        var pts = new VisionPoint2D[]
                        {
                            new(column - h, row - h),
                            new(column + h, row + h),
                            new(column + h, row - h),
                            new(column - h, row + h)
                        };
                        generatedPolys.Add((pts, false, -1, closed));
                        break;
                    }
                    case "concentricRing":
                    {
                        var rOuter = size;
                        var rInner = length1 > 1e-9 && length1 < size ? length1 : size * 0.5;
                        var n = samplingMode == "count" ? sampleCount : 48;
                        var outerPts = Enumerable.Range(0, n)
                            .Select(i => 2d * Math.PI * i / n)
                            .Select(a => new VisionPoint2D(column + rOuter * Math.Cos(a), row + rOuter * Math.Sin(a)))
                            .ToArray();
                        var innerPts = Enumerable.Range(0, n)
                            .Select(i => -2d * Math.PI * i / n)
                            .Select(a => new VisionPoint2D(column + rInner * Math.Cos(a), row + rInner * Math.Sin(a)))
                            .ToArray();
                        generatedPolys.Add((outerPts, false, -1, true));
                        generatedPolys.Add((innerPts, true, 0, true));
                        break;
                    }
                    default:
                        throw new InvalidOperationException("jlvision.contourGen testPattern must be notchedSquare, chamferedRect, gear, bowTie or concentricRing.");
                }
                break;
            }
        }

        if (noiseSigma > 0d && key != "genSamplePoints")
        {
            var rng = new Random(seed);
            for (var pIdx = 0; pIdx < generatedPolys.Count; pIdx++)
            {
                var poly = generatedPolys[pIdx];
                var noisy = poly.Points
                    .Select(pt => new VisionPoint2D(pt.X + NextGaussian(rng) * noiseSigma, pt.Y + NextGaussian(rng) * noiseSigma))
                    .ToArray();
                generatedPolys[pIdx] = (noisy, poly.IsHole, poly.ParentIndex, poly.Closed);
            }
        }

        var contours = new List<VisionContour>(generatedPolys.Count);
        for (var i = 0; i < generatedPolys.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (pts, isHole, parentIndex, isClosed) = generatedPolys[i];
            var perimeter = 0d;
            for (var k = 1; k < pts.Length; k++)
                perimeter += Math.Sqrt((pts[k].X - pts[k - 1].X) * (pts[k].X - pts[k - 1].X) + (pts[k].Y - pts[k - 1].Y) * (pts[k].Y - pts[k - 1].Y));
            if (isClosed && pts.Length > 2)
                perimeter += Math.Sqrt((pts[0].X - pts[^1].X) * (pts[0].X - pts[^1].X) + (pts[0].Y - pts[^1].Y) * (pts[0].Y - pts[^1].Y));
            var area = isClosed && pts.Length >= 3 ? Math.Abs(ContourCanonicalizer.ComputeSignedArea(pts)) : 0d;
            var minX = pts.Min(p => p.X);
            var minY = pts.Min(p => p.Y);
            var maxX = pts.Max(p => p.X);
            var maxY = pts.Max(p => p.Y);
            var rawContour = new VisionContour(
                i,
                pts,
                parentIndex,
                isHole,
                area,
                perimeter,
                perimeter > 1e-9 ? Math.Min(1d, 4d * Math.PI * area / (perimeter * perimeter)) : 0d,
                new VisionRectangle2D(minX, minY, maxX - minX, maxY - minY),
                new VisionCircle((minX + maxX) / 2d, (minY + maxY) / 2d, Math.Max(maxX - minX, maxY - minY) / 2d))
            {
                ContourId = $"{node.Id}:contour-{i}",
                ParentId = parentIndex >= 0 ? $"{node.Id}:contour-{parentIndex}" : null,
                SourceId = node.Id,
                Closed = isClosed,
                IsClosed = isClosed,
                CoordinateFrame = coordinateFrame,
                Unit = unit,
                PixelOrSubpixel = ContourPrecision.Subpixel
            };
            contours.Add(ContourCanonicalizer.Canonicalize(rawContour, node.Id, ContourPrecision.Subpixel, cancellationToken: cancellationToken));
        }

        var first = contours[0];
        var isSelfIntersecting = contours.Any(c => ContourCanonicalizer.FindSelfIntersection(c.Points, c.IsClosed, cancellationToken) is not null);
        var totalPoints = contours.Sum(c => c.Points.Count);
        var generationParamsJson = JsonSerializer.Serialize(new
        {
            @operator = key,
            row,
            column,
            size,
            length1,
            phiRad = phi,
            angleUnit,
            closed = first.IsClosed,
            samplingMode,
            samplingSpacing,
            sampleCount,
            seed,
            noiseSigma,
            coordinateFrame,
            unit
        });
        var diagnostics = CoordinateValidation.Diagnostics(Type,
            ("operator", key), ("count", contours.Count), ("pointCount", totalPoints),
            ("closed", first.IsClosed), ("angleUnit", angleUnit), ("samplingMode", samplingMode),
            ("seed", seed), ("noiseSigma", noiseSigma), ("isSelfIntersecting", isSelfIntersecting),
            ("coordinateFrame", coordinateFrame), ("unit", unit));

        var overlayMat = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(0));
        var overlayImage = VisionImage.Own(overlayMat);
        var overlays = contours.Select((c, idx) => new VisionOverlay(
            $"gen-{idx}",
            VisionOverlayType.Contour,
            Points: (c.IsClosed ? c.Points.Append(c.Points[0]) : c.Points).Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray())).ToArray();

        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours(contours),
                ["overlay"] = VisionValue.Image(overlayImage),
                ["count"] = VisionValue.Integer(contours.Count),
                ["pointCount"] = VisionValue.Integer(totalPoints),
                ["operator"] = VisionValue.String(key),
                ["startPoint"] = VisionValue.Point(first.Points[0]),
                ["endPoint"] = VisionValue.Point(first.Points[^1]),
                ["isClosed"] = VisionValue.Boolean(first.IsClosed),
                ["isSelfIntersecting"] = VisionValue.Boolean(isSelfIntersecting),
                ["generationParamsJson"] = VisionValue.String(generationParamsJson),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["operator"] = key,
                ["count"] = contours.Count,
                ["pointCount"] = totalPoints,
                ["closed"] = first.IsClosed,
                ["isSelfIntersecting"] = isSelfIntersecting,
                ["coordinateFrame"] = coordinateFrame,
                ["unit"] = unit,
                ["algorithmBackend"] = "managed",
                ["diagnostics"] = diagnostics
            },
            overlays);
    }

    private static double NextGaussian(Random rng)
    {
        var u1 = Math.Max(1e-12, 1d - rng.NextDouble());
        var u2 = 1d - rng.NextDouble();
        return Math.Sqrt(-2d * Math.Log(u1)) * Math.Sin(2d * Math.PI * u2);
    }

    private static VisionPoint2D[] ApplySampling(VisionPoint2D[] points, bool closed, string samplingMode, double spacing, int targetCount)
    {
        if (samplingMode == "auto" || points.Length < 2) return points;
        var segPts = closed ? points.Append(points[0]).ToArray() : points;
        var cum = new double[segPts.Length];
        for (var i = 1; i < segPts.Length; i++)
            cum[i] = cum[i - 1] + Math.Sqrt((segPts[i].X - segPts[i - 1].X) * (segPts[i].X - segPts[i - 1].X) + (segPts[i].Y - segPts[i - 1].Y) * (segPts[i].Y - segPts[i - 1].Y));
        var total = cum[^1];
        if (total <= 1e-12) return points;

        var count = samplingMode == "count"
            ? targetCount
            : Math.Clamp((int)Math.Ceiling(total / spacing) + (closed ? 0 : 1), closed ? 3 : 2, 20000);
        var result = new VisionPoint2D[count];
        var segIdx = 0;
        var denom = closed ? count : Math.Max(1, count - 1);
        for (var i = 0; i < count; i++)
        {
            var s = total * i / denom;
            while (segIdx + 1 < cum.Length - 1 && cum[segIdx + 1] < s)
                segIdx++;
            var segLen = cum[segIdx + 1] - cum[segIdx];
            var t = segLen > 1e-12 ? Math.Clamp((s - cum[segIdx]) / segLen, 0d, 1d) : 0d;
            result[i] = new VisionPoint2D(segPts[segIdx].X + t * (segPts[segIdx + 1].X - segPts[segIdx].X),
                segPts[segIdx].Y + t * (segPts[segIdx + 1].Y - segPts[segIdx].Y));
        }
        return result;
    }
}
