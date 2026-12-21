using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// image.register 的重采样、点集拟合与配准质量评估算法层。
/// 节点执行器只负责参数、坐标系与元数据契约，OpenCV 调用集中在这里。
/// </summary>
internal static class ImageRegistrationAlgorithms
{
    internal enum RegistrationInterpolation { Nearest, Linear, Cubic }
    internal enum RegistrationBorder { Constant, Replicate, Reflect, Reflect101, Wrap }

    internal sealed record WarpResult(
        Mat Image, Mat ValidMask, int ValidPixelCount, double OverlapRatio,
        int Width, int Height, int TileCount, int TileColumns, int TileRows,
        int TileWidth, int TileHeight);

    internal sealed record PhotoErrorResult(
        double Rms, double MeanAbsError, double Ncc, int ValidPixels, bool Available);

    internal sealed record PointFitResult(
        double[] Matrix, double Rms, double MaxError, int PointCount, double[] PointErrors);

    internal static WarpResult Warp(
        Mat source, double[] forwardMatrix, int width, int height,
        RegistrationInterpolation interpolation, RegistrationBorder borderMode, double[] borderValue,
        int tileWidth, int tileHeight, CancellationToken cancellationToken)
    {
        if (source is null || source.Empty())
            throw new InvalidOperationException("image.register.warpSourceEmpty: warp requires a non-empty source image.");
        var depth = source.Depth();
        if (depth != MatType.CV_8U && depth != MatType.CV_16U && depth != MatType.CV_32F && depth != MatType.CV_64F)
            throw new InvalidOperationException($"image.register.unsupportedDepth: warp supports 8U, 16U, 32F and 64F source images, got {depth}.");
        var channels = source.Channels();
        if (channels is < 1 or > 4)
            throw new InvalidOperationException($"image.register.unsupportedChannels: warp supports 1..4 channels, got {channels}.");
        if (width < 1 || height < 1)
            throw new InvalidOperationException("image.register.invalidOutputSize: output width and height must be positive.");
        if (!TryInvert(forwardMatrix, out var inverse))
            throw new InvalidOperationException("image.register.transformSingular: registration matrix is singular or non-finite and cannot be inverted for resampling.");

        Mat? convertedSource = null;
        Mat? workOutput = null;
        Mat? validMask = null;
        try
        {
            var sourceMat = source;
            if (depth == MatType.CV_64F)
            {
                convertedSource = new Mat();
                source.ConvertTo(convertedSource, MatType.CV_32FC(channels));
                sourceMat = convertedSource;
            }
            workOutput = new Mat(height, width, sourceMat.Type());
            validMask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
            var border = ToBorderType(borderMode);
            var interp = ToInterpolation(interpolation);
            var scalar = ToScalar(borderValue);
            var tw = tileWidth > 0 ? tileWidth : width;
            var th = tileHeight > 0 ? tileHeight : height;
            var columns = (width + tw - 1) / tw;
            var rows = (height + th - 1) / th;
            var tileCount = 0;
            for (var rowStart = 0; rowStart < height; rowStart += th)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tileH = Math.Min(th, height - rowStart);
                for (var columnStart = 0; columnStart < width; columnStart += tw)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tileW = Math.Min(tw, width - columnStart);
                    using var mapX = new Mat(tileH, tileW, MatType.CV_32FC1);
                    using var mapY = new Mat(tileH, tileW, MatType.CV_32FC1);
                    var mx = new float[tileW * tileH];
                    var my = new float[tileW * tileH];
                    var maskBytes = new byte[tileW * tileH];
                    for (var row = 0; row < tileH; row++)
                    {
                        var y = rowStart + row;
                        for (var column = 0; column < tileW; column++)
                        {
                            var x = columnStart + column;
                            var denominator = inverse[6] * x + inverse[7] * y + inverse[8];
                            var index = row * tileW + column;
                            if (!double.IsFinite(denominator) || Math.Abs(denominator) < 1e-12)
                            {
                                mx[index] = -1e6f;
                                my[index] = -1e6f;
                                continue;
                            }
                            var sx = (inverse[0] * x + inverse[1] * y + inverse[2]) / denominator;
                            var sy = (inverse[3] * x + inverse[4] * y + inverse[5]) / denominator;
                            if (!double.IsFinite(sx) || !double.IsFinite(sy) || Math.Abs(sx) > 1e7 || Math.Abs(sy) > 1e7)
                            {
                                mx[index] = -1e6f;
                                my[index] = -1e6f;
                            }
                            else
                            {
                                mx[index] = (float)sx;
                                my[index] = (float)sy;
                                if (sx >= 0 && sx <= source.Cols - 1 && sy >= 0 && sy <= source.Rows - 1)
                                    maskBytes[index] = 255;
                            }
                        }
                    }
                    mapX.SetArray(mx);
                    mapY.SetArray(my);
                    using var tileImage = new Mat();
                    Cv2.Remap(sourceMat, tileImage, mapX, mapY, interp, border, scalar);
                    using var imageRoi = new Mat(workOutput, new Rect(columnStart, rowStart, tileW, tileH));
                    tileImage.CopyTo(imageRoi);
                    using var tileMask = new Mat(tileH, tileW, MatType.CV_8UC1);
                    tileMask.SetArray(maskBytes);
                    using var maskRoi = new Mat(validMask, new Rect(columnStart, rowStart, tileW, tileH));
                    tileMask.CopyTo(maskRoi);
                    tileCount++;
                }
            }
            var validPixelCount = Cv2.CountNonZero(validMask);
            var overlapRatio = width * (long)height > 0 ? validPixelCount / (double)((long)width * height) : 0d;
            Mat finalImage;
            if (convertedSource is not null)
            {
                finalImage = new Mat();
                workOutput.ConvertTo(finalImage, MatType.CV_64FC(channels));
                workOutput.Dispose();
                workOutput = null;
            }
            else
            {
                finalImage = workOutput;
                workOutput = null;
            }
            var resultMask = validMask;
            validMask = null;
            return new WarpResult(finalImage, resultMask, validPixelCount, overlapRatio,
                width, height, tileCount, columns, rows, tw, th);
        }
        catch
        {
            workOutput?.Dispose();
            validMask?.Dispose();
            throw;
        }
        finally
        {
            convertedSource?.Dispose();
        }
    }

    internal static PhotoErrorResult Compare(
        Mat warped, Mat reference, Mat validMask, CancellationToken cancellationToken)
    {
        if (warped.Empty() || reference.Empty() || warped.Width != reference.Width || warped.Height != reference.Height ||
            warped.Channels() != reference.Channels())
            return new PhotoErrorResult(0, 0, 0, 0, false);
        var channels = warped.Channels();
        using var warped64 = new Mat();
        using var reference64 = new Mat();
        warped.ConvertTo(warped64, MatType.CV_64FC(channels));
        reference.ConvertTo(reference64, MatType.CV_64FC(channels));
        using var warpedFlat = warped64.Reshape(1);
        using var referenceFlat = reference64.Reshape(1);
        warpedFlat.GetArray(out double[] w);
        referenceFlat.GetArray(out double[] r);
        validMask.GetArray(out byte[] mask);
        var width = warped.Width;
        var height = warped.Height;
        long sampleCount = 0;
        long validPixels = 0;
        double sumAbs = 0, sumSq = 0, sumW = 0, sumR = 0, sumWW = 0, sumRR = 0, sumWR = 0;
        for (var y = 0; y < height; y++)
        {
            if ((y & 0x3F) == 0) cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                if (mask[y * width + x] == 0) continue;
                validPixels++;
                var baseIndex = (y * width + x) * channels;
                for (var channel = 0; channel < channels; channel++)
                {
                    var wv = w[baseIndex + channel];
                    var rv = r[baseIndex + channel];
                    if (!double.IsFinite(wv) || !double.IsFinite(rv)) continue;
                    var diff = wv - rv;
                    sumAbs += Math.Abs(diff);
                    sumSq += diff * diff;
                    sumW += wv;
                    sumR += rv;
                    sumWW += wv * wv;
                    sumRR += rv * rv;
                    sumWR += wv * rv;
                    sampleCount++;
                }
            }
        }
        if (validPixels == 0 || sampleCount == 0)
            return new PhotoErrorResult(0, 0, 0, (int)validPixels, false);
        var rms = Math.Sqrt(sumSq / sampleCount);
        var mae = sumAbs / sampleCount;
        var numerator = sampleCount * sumWR - sumW * sumR;
        var denominator = Math.Sqrt(Math.Max(0, sampleCount * sumWW - sumW * sumW)) *
                          Math.Sqrt(Math.Max(0, sampleCount * sumRR - sumR * sumR));
        double ncc;
        if (denominator < 1e-12) ncc = rms < 1e-12 ? 1d : 0d;
        else ncc = Math.Clamp(numerator / denominator, -1d, 1d);
        return new PhotoErrorResult(rms, mae, ncc, (int)validPixels, true);
    }

    internal static double EstimateOverlapRatio(
        double[] forwardMatrix, int sourceWidth, int sourceHeight, int outputWidth, int outputHeight,
        int gridX = 256, int gridY = 256)
    {
        if (sourceWidth < 1 || sourceHeight < 1 || outputWidth < 1 || outputHeight < 1) return 0;
        if (!TryInvert(forwardMatrix, out var inverse)) return 0;
        gridX = Math.Clamp(gridX, 16, 1024);
        gridY = Math.Clamp(gridY, 16, 1024);
        var valid = 0;
        for (var gy = 0; gy < gridY; gy++)
        {
            var y = (gy + 0.5) * outputHeight / gridY - 0.5;
            for (var gx = 0; gx < gridX; gx++)
            {
                var x = (gx + 0.5) * outputWidth / gridX - 0.5;
                var denominator = inverse[6] * x + inverse[7] * y + inverse[8];
                if (!double.IsFinite(denominator) || Math.Abs(denominator) < 1e-12) continue;
                var sx = (inverse[0] * x + inverse[1] * y + inverse[2]) / denominator;
                var sy = (inverse[3] * x + inverse[4] * y + inverse[5]) / denominator;
                if (double.IsFinite(sx) && double.IsFinite(sy) &&
                    sx >= 0 && sx <= sourceWidth - 1 && sy >= 0 && sy <= sourceHeight - 1)
                    valid++;
            }
        }
        return valid / (double)(gridX * gridY);
    }

    internal static PointFitResult FitTransform(
        IReadOnlyList<VisionPoint2D> sourcePoints, IReadOnlyList<VisionPoint2D> targetPoints,
        string model, CancellationToken cancellationToken)
    {
        if (sourcePoints.Count != targetPoints.Count)
            throw new InvalidOperationException($"image.register.pointCountMismatch: sourcePoints has {sourcePoints.Count}, targetPoints has {targetPoints.Count}.");
        for (var i = 0; i < sourcePoints.Count; i++)
        {
            if (!double.IsFinite(sourcePoints[i].X) || !double.IsFinite(sourcePoints[i].Y) ||
                !double.IsFinite(targetPoints[i].X) || !double.IsFinite(targetPoints[i].Y))
                throw new InvalidOperationException($"image.register.nonFinitePoint: correspondence {i} is not finite.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedModel = NormalizeModelName(model);
        if (normalizedModel == "auto")
            normalizedModel = sourcePoints.Count >= 4 ? "perspective" : "affine";
        if (sourcePoints.Count < 2)
            throw new InvalidOperationException("image.register.tooFewPoints: transform fitting needs at least 2 point correspondences.");
        double[] matrix;
        if (normalizedModel == "perspective")
        {
            var solution = MatchingGeometryAlgorithms.Homography(sourcePoints, targetPoints,
                HomographyMethods.None, 2.0, 1000, 0.99, 4, true, cancellationToken, out var reason);
            if (solution is null)
                throw new InvalidOperationException($"image.register.fitFailed: {reason}");
            matrix = solution.Matrix.ToArray();
        }
        else if (normalizedModel == "rigid" || normalizedModel == "similarity")
        {
            matrix = FitRigidOrSimilarity(sourcePoints, targetPoints, normalizedModel == "similarity");
        }
        else
        {
            if (sourcePoints.Count < 3)
                throw new InvalidOperationException("image.register.tooFewPoints: affine fitting needs at least 3 point correspondences.");
            matrix = FitAffine(sourcePoints, targetPoints);
        }
        if (!NormalizeMatrix(matrix, out matrix))
            throw new InvalidOperationException("image.register.fitDegenerate: fitted registration matrix is singular or non-finite.");
        var (rms, maxError, errors) = EvaluatePointErrors(matrix, sourcePoints, targetPoints);
        return new PointFitResult(matrix, rms, maxError, sourcePoints.Count, errors);
    }

    internal static (double Rms, double MaxError, double[] Errors) EvaluatePointErrors(
        double[] matrix, IReadOnlyList<VisionPoint2D> sourcePoints, IReadOnlyList<VisionPoint2D> targetPoints)
    {
        var errors = new double[sourcePoints.Count];
        double sumSquares = 0, maxError = 0;
        for (var i = 0; i < sourcePoints.Count; i++)
        {
            if (!TryApply(matrix, sourcePoints[i], out var mapped))
                throw new InvalidOperationException($"image.register.pointAtInfinity: matrix maps correspondence {i} to infinity.");
            var dx = mapped.X - targetPoints[i].X;
            var dy = mapped.Y - targetPoints[i].Y;
            var error = Math.Sqrt(dx * dx + dy * dy);
            errors[i] = error;
            sumSquares += error * error;
            if (error > maxError) maxError = error;
        }
        var rms = sourcePoints.Count > 0 ? Math.Sqrt(sumSquares / sourcePoints.Count) : 0;
        return (rms, maxError, errors);
    }

    internal static VisionPoint2D[] TransformPoints(
        double[] matrix, IReadOnlyList<VisionPoint2D> points, CancellationToken cancellationToken)
    {
        var result = new VisionPoint2D[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            if ((i & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!double.IsFinite(points[i].X) || !double.IsFinite(points[i].Y))
                throw new InvalidOperationException($"image.register.nonFinitePoint: points[{i}] is not finite.");
            if (!TryApply(matrix, points[i], out var mapped))
                throw new InvalidOperationException($"image.register.pointAtInfinity: matrix maps points[{i}] to infinity.");
            if (!double.IsFinite(mapped.X) || !double.IsFinite(mapped.Y) ||
                Math.Abs(mapped.X) > 1e12 || Math.Abs(mapped.Y) > 1e12)
                throw new InvalidOperationException($"image.register.transformedPointOutOfRange: points[{i}] maps beyond +/-1e12.");
            result[i] = mapped;
        }
        return result;
    }

    internal static bool TryApply(double[] matrix, VisionPoint2D point, out VisionPoint2D mapped)
    {
        var denominator = matrix[6] * point.X + matrix[7] * point.Y + matrix[8];
        if (!double.IsFinite(denominator) || Math.Abs(denominator) < 1e-12)
        {
            mapped = default;
            return false;
        }
        var x = (matrix[0] * point.X + matrix[1] * point.Y + matrix[2]) / denominator;
        var y = (matrix[3] * point.X + matrix[4] * point.Y + matrix[5]) / denominator;
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            mapped = default;
            return false;
        }
        mapped = new VisionPoint2D(x, y);
        return true;
    }

    internal static bool TryInvert(double[] matrix, out double[] inverse)
    {
        inverse = new double[9];
        if (matrix is null || matrix.Length != 9 || matrix.Any(value => !double.IsFinite(value))) return false;
        var a = matrix[0]; var b = matrix[1]; var c = matrix[2];
        var d = matrix[3]; var e = matrix[4]; var f = matrix[5];
        var g = matrix[6]; var h = matrix[7]; var i = matrix[8];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-15) return false;
        var invDet = 1d / det;
        inverse[0] = (e * i - f * h) * invDet;
        inverse[1] = (c * h - b * i) * invDet;
        inverse[2] = (b * f - c * e) * invDet;
        inverse[3] = (f * g - d * i) * invDet;
        inverse[4] = (a * i - c * g) * invDet;
        inverse[5] = (c * d - a * f) * invDet;
        inverse[6] = (d * h - e * g) * invDet;
        inverse[7] = (b * g - a * h) * invDet;
        inverse[8] = (a * e - b * d) * invDet;
        return inverse.All(double.IsFinite);
    }

    internal static bool NormalizeMatrix(double[] matrix, out double[] normalized)
    {
        normalized = new double[9];
        if (matrix is null || matrix.Length != 9 || matrix.Any(value => !double.IsFinite(value))) return false;
        var divisor = Math.Abs(matrix[8]) > 1e-12 ? matrix[8] : Math.Sqrt(matrix.Sum(value => value * value));
        if (!double.IsFinite(divisor) || Math.Abs(divisor) < 1e-15) return false;
        for (var i = 0; i < 9; i++) normalized[i] = matrix[i] / divisor;
        if (normalized.Any(value => !double.IsFinite(value))) return false;
        return TryInvert(normalized, out _);
    }

    internal static string ClassifyModel(double[] matrix)
    {
        var scale = Math.Max(1d, Math.Max(Math.Abs(matrix[0]), Math.Max(Math.Abs(matrix[1]), Math.Max(Math.Abs(matrix[3]), Math.Abs(matrix[4])))));
        var affineTolerance = 1e-7 * scale;
        if (Math.Abs(matrix[6]) <= affineTolerance && Math.Abs(matrix[7]) <= affineTolerance)
        {
            var lenA = Math.Sqrt(matrix[0] * matrix[0] + matrix[3] * matrix[3]);
            var lenB = Math.Sqrt(matrix[1] * matrix[1] + matrix[4] * matrix[4]);
            var dot = matrix[0] * matrix[1] + matrix[3] * matrix[4];
            var det2 = matrix[0] * matrix[4] - matrix[1] * matrix[3];
            if (lenA > 1e-12 && lenB > 1e-12 && det2 > 0)
            {
                var orthogonality = Math.Abs(dot) / (lenA * lenB);
                var equalScale = Math.Abs(lenA - lenB) / Math.Max(lenA, lenB);
                if (orthogonality <= 1e-5 && equalScale <= 1e-5)
                {
                    if (Math.Abs(lenA - 1) <= 1e-4 && Math.Abs(lenB - 1) <= 1e-4)
                        return "rigid";
                    return "similarity";
                }
            }
            return "affine";
        }
        return "perspective";
    }

    internal static string ValidateModel(double[] matrix, string requestedModel)
    {
        var normalized = NormalizeModelName(requestedModel);
        var detected = ClassifyModel(matrix);
        if (normalized == "auto") return detected;
        var scale = Math.Max(1d, Math.Max(Math.Abs(matrix[0]), Math.Max(Math.Abs(matrix[1]), Math.Max(Math.Abs(matrix[3]), Math.Abs(matrix[4])))));
        var affineTolerance = 1e-7 * scale;
        if (normalized is "rigid" or "similarity" or "affine")
        {
            if (Math.Abs(matrix[6]) > affineTolerance || Math.Abs(matrix[7]) > affineTolerance)
                throw new InvalidOperationException($"image.register.transformModelMismatch: requested model={normalized} but matrix has non-zero perspective terms ({matrix[6]}, {matrix[7]}); detected {detected}.");
        }
        if (normalized is "rigid" or "similarity")
        {
            var lenA = Math.Sqrt(matrix[0] * matrix[0] + matrix[3] * matrix[3]);
            var lenB = Math.Sqrt(matrix[1] * matrix[1] + matrix[4] * matrix[4]);
            var dot = matrix[0] * matrix[1] + matrix[3] * matrix[4];
            var det2 = matrix[0] * matrix[4] - matrix[1] * matrix[3];
            if (lenA < 1e-12 || lenB < 1e-12 || det2 <= 0)
                throw new InvalidOperationException($"image.register.transformModelMismatch: requested model={normalized} requires an orientation-preserving non-degenerate linear part.");
            if (Math.Abs(dot) / (lenA * lenB) > 1e-4)
                throw new InvalidOperationException($"image.register.transformModelMismatch: requested model={normalized} but matrix linear part is not orthogonal (detected {detected}).");
            if (Math.Abs(lenA - lenB) / Math.Max(lenA, lenB) > 1e-4)
                throw new InvalidOperationException($"image.register.transformModelMismatch: requested model={normalized} requires uniform scale (lenA={lenA:0.######}, lenB={lenB:0.######}).");
            if (normalized == "rigid" && (Math.Abs(lenA - 1) > 1e-3 || Math.Abs(lenB - 1) > 1e-3))
                throw new InvalidOperationException($"image.register.transformModelMismatch: requested model=rigid requires unit scale (lenA={lenA:0.######}, lenB={lenB:0.######}).");
        }
        return normalized;
    }

    internal static string NormalizeModelName(string? model)
    {
        var text = (model ?? string.Empty).Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");
        return text switch
        {
            "" or "auto" => "auto",
            "rigid" or "rigid2d" or "rigidtransform" or "rigidtransform2d" or "euclidean" or "euclidean2d" or "translationrotation" => "rigid",
            "similarity" or "similar" or "similarity2d" or "similaritytransform" or "similaritytransform2d" => "similarity",
            "affine" or "affine2d" or "affinetransform" or "affinetransform2d" => "affine",
            "perspective" or "perspective2d" or "projective" or "projective2d" or "homography" or "homography2d" or "perspectivetransform" => "perspective",
            _ => throw new InvalidOperationException($"image.register.modelUnsupported: unsupported transform model '{model}'; use auto, rigid, similarity, affine or perspective.")
        };
    }

    private static double[] FitRigidOrSimilarity(
        IReadOnlyList<VisionPoint2D> source, IReadOnlyList<VisionPoint2D> target, bool similarity)
    {
        double sourceCx = 0, sourceCy = 0, targetCx = 0, targetCy = 0;
        for (var i = 0; i < source.Count; i++)
        {
            sourceCx += source[i].X; sourceCy += source[i].Y;
            targetCx += target[i].X; targetCy += target[i].Y;
        }
        sourceCx /= source.Count; sourceCy /= source.Count;
        targetCx /= target.Count; targetCy /= target.Count;
        double denominator = 0, dot = 0, cross = 0;
        for (var i = 0; i < source.Count; i++)
        {
            var sx = source[i].X - sourceCx;
            var sy = source[i].Y - sourceCy;
            var tx = target[i].X - targetCx;
            var ty = target[i].Y - targetCy;
            denominator += sx * sx + sy * sy;
            dot += sx * tx + sy * ty;
            cross += sx * ty - sy * tx;
        }
        if (denominator < 1e-12)
            throw new InvalidOperationException("image.register.fitDegenerate: source points coincide; cannot fit rigid/similarity transform.");
        double a, b;
        if (similarity)
        {
            a = dot / denominator;
            b = cross / denominator;
            if (Math.Abs(a) + Math.Abs(b) < 1e-12)
                throw new InvalidOperationException("image.register.fitDegenerate: similarity fit collapsed to zero scale.");
        }
        else
        {
            var angle = Math.Atan2(cross, dot);
            a = Math.Cos(angle);
            b = Math.Sin(angle);
        }
        var tx0 = targetCx - (a * sourceCx - b * sourceCy);
        var ty0 = targetCy - (b * sourceCx + a * sourceCy);
        return [a, -b, tx0, b, a, ty0, 0, 0, 1];
    }

    private static double[] FitAffine(IReadOnlyList<VisionPoint2D> source, IReadOnlyList<VisionPoint2D> target)
    {
        var normal = new double[3, 3];
        var rhsX = new double[3];
        var rhsY = new double[3];
        for (var i = 0; i < source.Count; i++)
        {
            double[] row = [source[i].X, source[i].Y, 1];
            for (var r = 0; r < 3; r++)
            {
                for (var c = 0; c < 3; c++) normal[r, c] += row[r] * row[c];
                rhsX[r] += row[r] * target[i].X;
                rhsY[r] += row[r] * target[i].Y;
            }
        }
        if (!Solve3(normal, rhsX, out var px) || !Solve3(normal, rhsY, out var py))
            throw new InvalidOperationException("image.register.fitDegenerate: source points are collinear; affine fitting needs at least 3 non-collinear points.");
        return [px[0], px[1], px[2], py[0], py[1], py[2], 0, 0, 1];
    }

    private static bool Solve3(double[,] matrix, double[] rhs, out double[] solution)
    {
        solution = new double[3];
        var a = new double[3, 4];
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++) a[r, c] = matrix[r, c];
            a[r, 3] = rhs[r];
        }
        for (var column = 0; column < 3; column++)
        {
            var pivot = column;
            for (var row = column + 1; row < 3; row++)
                if (Math.Abs(a[row, column]) > Math.Abs(a[pivot, column])) pivot = row;
            if (Math.Abs(a[pivot, column]) < 1e-12) return false;
            if (pivot != column)
                for (var c = column; c < 4; c++) (a[column, c], a[pivot, c]) = (a[pivot, c], a[column, c]);
            var divisor = a[column, column];
            for (var c = column; c < 4; c++) a[column, c] /= divisor;
            for (var row = 0; row < 3; row++)
            {
                if (row == column) continue;
                var factor = a[row, column];
                if (Math.Abs(factor) < 1e-15) continue;
                for (var c = column; c < 4; c++) a[row, c] -= factor * a[column, c];
            }
        }
        solution[0] = a[0, 3]; solution[1] = a[1, 3]; solution[2] = a[2, 3];
        return solution.All(double.IsFinite);
    }

    private static InterpolationFlags ToInterpolation(RegistrationInterpolation interpolation) => interpolation switch
    {
        RegistrationInterpolation.Nearest => InterpolationFlags.Nearest,
        RegistrationInterpolation.Linear => InterpolationFlags.Linear,
        RegistrationInterpolation.Cubic => InterpolationFlags.Cubic,
        _ => throw new InvalidOperationException($"image.register.interpolationUnsupported: unsupported interpolation {interpolation}.")
    };

    private static BorderTypes ToBorderType(RegistrationBorder border) => border switch
    {
        RegistrationBorder.Constant => BorderTypes.Constant,
        RegistrationBorder.Replicate => BorderTypes.Replicate,
        RegistrationBorder.Reflect => BorderTypes.Reflect,
        RegistrationBorder.Reflect101 => BorderTypes.Reflect101,
        RegistrationBorder.Wrap => BorderTypes.Wrap,
        _ => throw new InvalidOperationException($"image.register.borderModeUnsupported: unsupported border mode {border}.")
    };

    private static Scalar ToScalar(double[] values)
    {
        if (values is null || values.Length == 0) return Scalar.All(0);
        return values.Length switch
        {
            1 => Scalar.All(values[0]),
            2 => new Scalar(values[0], values[1], 0, 0),
            3 => new Scalar(values[0], values[1], values[2], 0),
            _ => new Scalar(values[0], values[1], values[2], values[3])
        };
    }
}
