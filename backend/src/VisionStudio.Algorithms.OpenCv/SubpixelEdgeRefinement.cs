namespace VisionStudio.Algorithms;

/// <summary>
/// Pure subpixel edge refinement (HALCON edges_sub_pix idea, scoped): at an integer
/// edge pixel, sample the Sobel gradient magnitude along the local gradient direction
/// at -1/0/+1 px (bilinear) and parabolically interpolate the peak position.
/// Returns the input point unchanged when the neighbourhood is flat or out of bounds.
/// </summary>
public static class SubpixelEdgeRefinement
{
    public static VisionPoint2D Refine(byte[] gray, int width, int height, double x, double y)
    {
        var ix = (int)Math.Round(x); var iy = (int)Math.Round(y);
        if (ix < 1 || iy < 1 || ix >= width - 1 || iy >= height - 1) return new(x, y);
        var (gx, gy) = Gradient(gray, width, ix, iy);
        var magnitude = Math.Sqrt(gx * gx + gy * gy);
        if (magnitude < 1e-9) return new(x, y);
        var dx = gx / magnitude; var dy = gy / magnitude;
        var m0 = GradientMagnitudeAt(gray, width, height, ix - dx, iy - dy);
        var m1 = GradientMagnitudeAt(gray, width, height, ix, iy);
        var m2 = GradientMagnitudeAt(gray, width, height, ix + dx, iy + dy);
        var denominator = m0 - 2 * m1 + m2;
        if (Math.Abs(denominator) < 1e-12) return new(x, y);
        var offset = Math.Clamp(0.5 * (m0 - m2) / denominator, -1, 1);
        return new(ix + dx * offset, iy + dy * offset);
    }

    private static (double Gx, double Gy) Gradient(byte[] gray, int width, int x, int y)
    {
        double At(int px, int py) => gray[py * width + px];
        var gx = -At(x - 1, y - 1) - 2 * At(x - 1, y) - At(x - 1, y + 1) + At(x + 1, y - 1) + 2 * At(x + 1, y) + At(x + 1, y + 1);
        var gy = -At(x - 1, y - 1) - 2 * At(x, y - 1) - At(x + 1, y - 1) + At(x - 1, y + 1) + 2 * At(x, y + 1) + At(x + 1, y + 1);
        return (gx, gy);
    }

    private static double GradientMagnitudeAt(byte[] gray, int width, int height, double x, double y)
    {
        var x0 = Math.Clamp((int)Math.Floor(x), 1, width - 2); var y0 = Math.Clamp((int)Math.Floor(y), 1, height - 2);
        var fx = Math.Clamp(x - x0, 0, 1); var fy = Math.Clamp(y - y0, 0, 1);
        var top = Gradient(gray, width, x0, y0);
        // Bilinear over the four surrounding integer gradients.
        var g00 = Gradient(gray, width, x0, y0); var g10 = Gradient(gray, width, x0 + 1, y0);
        var g01 = Gradient(gray, width, x0, y0 + 1); var g11 = Gradient(gray, width, x0 + 1, y0 + 1);
        _ = top;
        var gx = (g00.Gx * (1 - fx) + g10.Gx * fx) * (1 - fy) + (g01.Gx * (1 - fx) + g11.Gx * fx) * fy;
        var gy = (g00.Gy * (1 - fx) + g10.Gy * fx) * (1 - fy) + (g01.Gy * (1 - fx) + g11.Gy * fx) * fy;
        return Math.Sqrt(gx * gx + gy * gy);
    }

    /// <summary>Angular coverage in degrees of points around a centre (360 minus the largest gap).</summary>
    public static double AngularCoverageDeg(IReadOnlyList<VisionPoint2D> points, double centerX, double centerY)
    {
        if (points.Count < 2) return 0;
        var angles = points.Select(p => Math.Atan2(p.Y - centerY, p.X - centerX) * 180 / Math.PI).OrderBy(a => a).ToArray();
        var maxGap = 0d;
        for (var i = 0; i < angles.Length; i++)
        {
            var next = i + 1 < angles.Length ? angles[i + 1] : angles[0] + 360;
            maxGap = Math.Max(maxGap, next - angles[i]);
        }
        return 360 - maxGap;
    }

    public static class EdgeFailureCategories
    {
        public const string None = "none";
        public const string NoEdgeFound = "no_edge_found";
        public const string LowContrast = "low_contrast";
        public const string OverexposedGlare = "overexposed_glare";
        public const string UnderexposedDark = "underexposed_dark";
        public const string ExposureAnomaly = "exposure_anomaly";
        public const string BlurExcessive = "blur_excessive";
        public const string InsufficientValidCalipers = "insufficient_valid_calipers";
        public const string FitOutlierExceeded = "fit_outlier_exceeded";
    }

    public sealed record LocalExposureResult(
        bool HasOverexposure,
        bool HasUnderexposure,
        bool HasExposureAnomaly,
        bool SevereExposureAnomaly,
        double OverexposedRatio,
        double UnderexposedRatio,
        double DynamicRange,
        double MeanIntensity,
        bool[] AnomalyMask,
        string AnomalyReason);

    public sealed record GlareAnalysisResult(
        double[] SuppressedProfile,
        bool HasGlare,
        bool SevereGlare,
        double SaturatedRatio,
        int GlareSegmentCount,
        bool[] GlareMask);

    public sealed record AutoPolarityResult(
        string Polarity,
        double Confidence,
        double RisingStrength,
        double FallingStrength);

    public sealed record BlurCompensationResult(
        double CompensatedPositionIndex,
        double BlurSigma,
        double EffectiveContrast,
        double PeakGradient,
        bool IsBlurred,
        bool BlurExcessive,
        bool Compensated);

    public sealed record RankedEdgeCandidate(
        int Rank,
        double Position,
        double PositionIndex,
        double Amplitude,
        string Polarity,
        double QualityScore,
        double Confidence,
        double BlurSigma,
        bool GlareContaminated,
        double CompositeScore);

    public sealed record EdgeAssessment(
        double QualityScore,
        double Confidence,
        double PositionUncertaintyPx,
        double SignalToNoise,
        double BlurSigma,
        bool GlareContaminated,
        bool IsStable,
        bool RequiresManualReview,
        string FailureCategory,
        string FailureReason);

    /// <summary>
    /// Detects saturated/specular glare regions on a 1D profile and suppresses isolated glare spikes
    /// by linear interpolation across narrow saturated peaks.
    /// </summary>
    public static GlareAnalysisResult SuppressGlare(double[] profile, double saturationThreshold = 252.0, int maxInterpolatedGlareWidth = 6)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var n = profile.Length;
        var suppressed = (double[])profile.Clone();
        var glareMask = new bool[n];
        if (n == 0)
            return new GlareAnalysisResult(suppressed, false, false, 0, 0, glareMask);

        var finiteCount = 0;
        var saturatedCount = 0;
        for (var i = 0; i < n; i++)
        {
            var v = profile[i];
            if (!double.IsFinite(v)) continue;
            finiteCount++;
            if (v >= saturationThreshold)
            {
                glareMask[i] = true;
                saturatedCount++;
            }
        }

        if (saturatedCount == 0 || finiteCount == 0)
            return new GlareAnalysisResult(suppressed, false, false, 0, 0, glareMask);

        var segmentCount = 0;
        for (var i = 0; i < n;)
        {
            if (!glareMask[i]) { i++; continue; }
            var start = i;
            while (i < n && glareMask[i]) i++;
            var end = i - 1;
            var segLen = end - start + 1;
            segmentCount++;

            if (segLen <= maxInterpolatedGlareWidth && start > 0 && end < n - 1
                && double.IsFinite(profile[start - 1]) && double.IsFinite(profile[end + 1])
                && profile[start - 1] < saturationThreshold && profile[end + 1] < saturationThreshold)
            {
                var left = profile[start - 1];
                var right = profile[end + 1];
                var span = end - start + 2;
                for (var k = start; k <= end; k++)
                {
                    var t = (k - start + 1) / (double)span;
                    suppressed[k] = left + (right - left) * t;
                }
            }
        }

        var ratio = saturatedCount / (double)finiteCount;
        var severe = ratio >= 0.25;
        return new GlareAnalysisResult(suppressed, true, severe, ratio, segmentCount, glareMask);
    }

    public static bool IsEdgeGlareContaminated(bool[] glareMask, double positionIndex, int radius = 3)
    {
        if (glareMask.Length == 0 || !double.IsFinite(positionIndex)) return false;
        var center = (int)Math.Round(positionIndex);
        var start = Math.Max(0, center - radius);
        var end = Math.Min(glareMask.Length - 1, center + radius);
        for (var i = start; i <= end; i++)
        {
            if (glareMask[i]) return true;
        }
        return false;
    }

    /// <summary>
    /// Detects local exposure anomalies on a 1D profile: overexposure saturation,
    /// underexposure dark clipping, and collapsed local dynamic range.
    /// </summary>
    public static LocalExposureResult AnalyzeLocalExposure(
        double[] profile,
        double overexposureThreshold = 252.0,
        double underexposureThreshold = 3.0,
        double minDynamicRange = 12.0)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var n = profile.Length;
        var mask = new bool[n];
        if (n == 0)
            return new LocalExposureResult(false, false, false, false, 0, 0, 0, 0, mask, "empty-profile");

        var finiteCount = 0;
        var overCount = 0;
        var underCount = 0;
        var sum = 0d;
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;

        for (var i = 0; i < n; i++)
        {
            var v = profile[i];
            if (!double.IsFinite(v)) continue;
            finiteCount++;
            sum += v;
            if (v < min) min = v;
            if (v > max) max = v;
            if (v >= overexposureThreshold)
            {
                overCount++;
                mask[i] = true;
            }
            else if (v <= underexposureThreshold)
            {
                underCount++;
                mask[i] = true;
            }
        }

        if (finiteCount == 0)
            return new LocalExposureResult(false, false, false, false, 0, 0, 0, 0, mask, "no-finite-samples");

        var overRatio = overCount / (double)finiteCount;
        var underRatio = underCount / (double)finiteCount;
        var dynamicRange = Math.Max(0, max - min);
        var mean = sum / finiteCount;
        var hasOver = overCount > 0;
        var hasUnder = underCount > 0;
        var collapsedRange = finiteCount >= 4 && dynamicRange < minDynamicRange;
        var hasAnomaly = hasOver || hasUnder || collapsedRange;
        var severe = overRatio >= 0.25 || underRatio >= 0.25 || (finiteCount >= 4 && dynamicRange < minDynamicRange * 0.5);

        var reason = (hasOver, hasUnder, collapsedRange) switch
        {
            (true, true, _) => "over-and-underexposed",
            (true, false, _) => "overexposed-glare",
            (false, true, _) => "underexposed-dark",
            (false, false, true) => "collapsed-dynamic-range",
            _ => "ok"
        };

        return new LocalExposureResult(
            hasOver, hasUnder, hasAnomaly, severe,
            overRatio, underRatio, dynamicRange, mean, mask, reason);
    }

    public static bool IsEdgeExposureContaminated(LocalExposureResult? exposure, double positionIndex, int radius = 3)
        => exposure is not null && IsEdgeGlareContaminated(exposure.AnomalyMask, positionIndex, radius);

    public static int SelectCandidateIndex(
        IReadOnlyList<RankedEdgeCandidate> rankedCandidates,
        double selectedPositionPx,
        double tolerancePx = 1e-3)
    {
        if (rankedCandidates.Count == 0 || !double.IsFinite(selectedPositionPx))
            return 0;
        var bestRank = 0;
        var bestDist = double.PositiveInfinity;
        for (var i = 0; i < rankedCandidates.Count; i++)
        {
            var dist = Math.Abs(rankedCandidates[i].Position - selectedPositionPx);
            if (dist <= tolerancePx)
                return rankedCandidates[i].Rank > 0 ? rankedCandidates[i].Rank : i + 1;
            if (dist < bestDist)
            {
                bestDist = dist;
                bestRank = rankedCandidates[i].Rank > 0 ? rankedCandidates[i].Rank : i + 1;
            }
        }
        return bestRank;
    }

    /// <summary>Automatically determines dominant edge polarity (rising vs falling) from a 1D profile.</summary>
    public static AutoPolarityResult DetectPolarity(IReadOnlyList<double> profile, double minContrast = 4.0)
    {
        if (profile.Count < 2) return new("none", 0, 0, 0);
        var maxRising = 0d;
        var maxFalling = 0d;
        for (var i = 0; i < profile.Count - 1; i++)
        {
            var a = profile[i];
            var b = profile[i + 1];
            if (!double.IsFinite(a) || !double.IsFinite(b)) continue;
            var g = b - a;
            if (g > maxRising) maxRising = g;
            if (-g > maxFalling) maxFalling = -g;
        }

        var total = maxRising + maxFalling;
        if (total < Math.Max(1e-6, minContrast * 0.5))
            return new("none", 0, maxRising, maxFalling);

        var polarity = maxRising >= maxFalling ? "rising" : "falling";
        var dominant = Math.Max(maxRising, maxFalling);
        var marginRatio = Math.Abs(maxRising - maxFalling) / total;
        var contrastFactor = Math.Clamp(dominant / Math.Max(minContrast, 1.0), 0, 1);
        var confidence = Math.Clamp(0.5 * marginRatio + 0.5 * contrastFactor, 0, 1);
        return new(polarity, confidence, maxRising, maxFalling);
    }

    /// <summary>Automatically determines dominant strip polarity (bright vs dark) for caliper pair measurement.</summary>
    public static AutoPolarityResult DetectPairPolarity(IReadOnlyList<double> profile, double minContrast = 4.0)
    {
        if (profile.Count < 4) return new("bright", 0, 0, 0);
        var finite = new List<double>(profile.Count);
        for (var i = 0; i < profile.Count; i++)
            if (double.IsFinite(profile[i])) finite.Add(profile[i]);
        if (finite.Count < 4) return new("bright", 0, 0, 0);

        var sorted = finite.OrderBy(v => v).ToArray();
        var p10 = sorted[(int)(0.1 * (sorted.Length - 1))];
        var p50 = sorted[sorted.Length / 2];
        var p90 = sorted[(int)(0.9 * (sorted.Length - 1))];
        var edgeAvg = 0.5 * (finite[0] + finite[^1]);
        var brightContrast = Math.Max(0, p90 - edgeAvg);
        var darkContrast = Math.Max(0, edgeAvg - p10);
        var total = brightContrast + darkContrast;
        if (total < Math.Max(1e-6, minContrast))
            return new(p90 - p50 >= p50 - p10 ? "bright" : "dark", 0.25, brightContrast, darkContrast);

        var polarity = brightContrast >= darkContrast ? "bright" : "dark";
        var confidence = Math.Clamp(Math.Abs(brightContrast - darkContrast) / total, 0, 1);
        return new(polarity, confidence, brightContrast, darkContrast);
    }

    /// <summary>
    /// Estimates edge blur sigma and performs wide-support Gaussian-weighted gradient centroid compensation
    /// when edge blur exceeds <paramref name="blurThresholdSigma"/>.
    /// </summary>
    public static BlurCompensationResult CompensateBlur(
        double[] profile,
        double positionIndex,
        double spacing = 1.0,
        double blurThresholdSigma = 1.5,
        double maxBlurSigma = 6.0)
    {
        spacing = double.IsFinite(spacing) && spacing > 0 ? spacing : 1.0;
        if (profile.Length < 5 || !double.IsFinite(positionIndex))
            return new(positionIndex, 0.5 * spacing, 0, 0, false, false, false);

        var center = Math.Clamp((int)Math.Round(positionIndex), 0, profile.Length - 1);
        var peakGrad = 0d;
        for (var i = Math.Max(0, center - 4); i <= Math.Min(profile.Length - 2, center + 4); i++)
        {
            if (!double.IsFinite(profile[i]) || !double.IsFinite(profile[i + 1])) continue;
            peakGrad = Math.Max(peakGrad, Math.Abs(profile[i + 1] - profile[i]));
        }

        // Estimate step contrast from wider plateau samples around the edge
        var leftSamples = new List<double>();
        var rightSamples = new List<double>();
        for (var i = Math.Max(0, center - 28); i <= Math.Max(0, center - 10); i++)
            if (double.IsFinite(profile[i])) leftSamples.Add(profile[i]);
        for (var i = Math.Min(profile.Length - 1, center + 10); i <= Math.Min(profile.Length - 1, center + 28); i++)
            if (double.IsFinite(profile[i])) rightSamples.Add(profile[i]);
        if (leftSamples.Count == 0)
            for (var i = Math.Max(0, center - 16); i <= Math.Max(0, center - 4); i++)
                if (double.IsFinite(profile[i])) leftSamples.Add(profile[i]);
        if (rightSamples.Count == 0)
            for (var i = Math.Min(profile.Length - 1, center + 4); i <= Math.Min(profile.Length - 1, center + 16); i++)
                if (double.IsFinite(profile[i])) rightSamples.Add(profile[i]);

        double leftLevel = leftSamples.Count > 0 ? leftSamples.Average() : profile[Math.Max(0, center - 1)];
        double rightLevel = rightSamples.Count > 0 ? rightSamples.Average() : profile[Math.Min(profile.Length - 1, center + 1)];
        if (!double.IsFinite(leftLevel) || !double.IsFinite(rightLevel))
            return new(positionIndex, 0.5 * spacing, 0, peakGrad, false, false, false);

        var effectiveContrast = Math.Abs(rightLevel - leftLevel);
        var sigmaSamples = peakGrad > 1e-6
            ? effectiveContrast / (Math.Sqrt(2.0 * Math.PI) * peakGrad)
            : 0.5;
        sigmaSamples = Math.Clamp(sigmaSamples, 0.35, 15.0);
        var blurSigmaPx = sigmaSamples * spacing;
        var isBlurred = blurSigmaPx > blurThresholdSigma;
        var blurExcessive = blurSigmaPx > maxBlurSigma;

        if (!isBlurred)
            return new(positionIndex, blurSigmaPx, effectiveContrast, peakGrad, false, false, false);

        // Wide-support gradient centroid refinement for blurred edges
        var radius = Math.Clamp((int)Math.Ceiling(2.5 * sigmaSamples), 3, 18);
        var start = Math.Max(0, center - radius);
        var end = Math.Min(profile.Length - 2, center + radius);
        double weightedPos = 0;
        double weightSum = 0;
        var sign = rightLevel >= leftLevel ? 1.0 : -1.0;
        for (var i = start; i <= end; i++)
        {
            if (!double.IsFinite(profile[i]) || !double.IsFinite(profile[i + 1])) continue;
            var g = (profile[i + 1] - profile[i]) * sign;
            if (g <= 0) continue;
            var dist = (i + 0.5) - positionIndex;
            var gaussWeight = Math.Exp(-0.5 * (dist * dist) / Math.Max(1.0, sigmaSamples * sigmaSamples));
            var w = g * gaussWeight;
            weightedPos += (i + 0.5) * w;
            weightSum += w;
        }

        if (weightSum <= 1e-9)
            return new(positionIndex, blurSigmaPx, effectiveContrast, peakGrad, true, blurExcessive, false);

        var compensated = weightedPos / weightSum;
        var maxShift = Math.Max(2.0, 1.5 * sigmaSamples);
        compensated = positionIndex + Math.Clamp(compensated - positionIndex, -maxShift, maxShift);
        return new(compensated, blurSigmaPx, effectiveContrast, peakGrad, true, blurExcessive, true);
    }

    /// <summary>Ranks multiple edge candidates by composite quality, glare contamination, and direction preference.</summary>
    public static IReadOnlyList<RankedEdgeCandidate> RankCandidates(
        double[] profile,
        double spacing,
        IReadOnlyList<(double PositionIndex, double Amplitude)> candidates,
        GlareAnalysisResult? glare = null,
        string direction = "strongest",
        double? centerPosition = null,
        double? expectedPosition = null,
        LocalExposureResult? exposure = null)
    {
        if (candidates.Count == 0) return [];
        spacing = double.IsFinite(spacing) && spacing > 0 ? spacing : 1.0;
        var maxAmp = Math.Max(1e-6, candidates.Max(c => Math.Abs(c.Amplitude)));
        var profileLenPx = Math.Max(1.0, (profile.Length - 1) * spacing);
        var mode = (direction ?? "strongest").Trim().ToLowerInvariant();
        var centerPx = centerPosition ?? 0.5 * profileLenPx;

        var scored = new List<RankedEdgeCandidate>(candidates.Count);
        foreach (var c in candidates)
        {
            var posPx = c.PositionIndex * spacing;
            var assess = AssessEdge(profile, c.PositionIndex, Math.Abs(c.Amplitude), spacing, glare: glare, exposure: exposure);
            var normAmp = Math.Clamp(Math.Abs(c.Amplitude) / maxAmp, 0, 1);
            var posScore = mode switch
            {
                "firstfromstart" => 1.0 - Math.Clamp(posPx / profileLenPx, 0, 1),
                "firstfromend" => Math.Clamp(posPx / profileLenPx, 0, 1),
                "closestcenter" or "center" => 1.0 - Math.Clamp(Math.Abs(posPx - centerPx) / profileLenPx, 0, 1),
                "nearesttheory" or "theoretical" or "expected" when expectedPosition.HasValue
                    => 1.0 - Math.Clamp(Math.Abs(posPx - expectedPosition.Value) / profileLenPx, 0, 1),
                _ => normAmp
            };
            var composite = 0.55 * assess.QualityScore + 0.30 * normAmp + 0.15 * posScore;
            if (assess.GlareContaminated) composite *= 0.4;
            else if (IsEdgeExposureContaminated(exposure, c.PositionIndex)) composite *= 0.5;
            var pol = c.Amplitude >= 0 ? "rising" : "falling";
            scored.Add(new RankedEdgeCandidate(
                0, posPx, c.PositionIndex, c.Amplitude, pol,
                assess.QualityScore, assess.Confidence, assess.BlurSigma, assess.GlareContaminated, composite));
        }

        return scored
            .OrderByDescending(c => c.CompositeScore)
            .ThenByDescending(c => Math.Abs(c.Amplitude))
            .Select((c, idx) => c with { Rank = idx + 1 })
            .ToArray();
    }

    /// <summary>
    /// Evaluates edge quality (0..1), subpixel localization confidence (0..1), uncertainty (px),
    /// and structured failure classification. Unstable edges always yield low confidence and RequiresManualReview=true.
    /// </summary>
    public static EdgeAssessment AssessEdge(
        double[] profile,
        double positionIndex,
        double strength,
        double spacing = 1.0,
        double fitError = double.NaN,
        double? strengthMargin = null,
        double? runnerUpQuality = null,
        GlareAnalysisResult? glare = null,
        double minContrast = 8.0,
        double maxBlurSigma = 6.0,
        double minQualityForPass = 0.45,
        double minConfidenceForPass = 0.50,
        LocalExposureResult? exposure = null)
    {
        spacing = double.IsFinite(spacing) && spacing > 0 ? spacing : 1.0;
        var gradients = new List<double>();
        var idx = (int)Math.Round(positionIndex);
        for (var i = 0; i < profile.Length - 1; i++)
        {
            if (Math.Abs(i - idx) <= 2 || !double.IsFinite(profile[i]) || !double.IsFinite(profile[i + 1])) continue;
            gradients.Add(Math.Abs(profile[i + 1] - profile[i]));
        }

        double noise;
        if (gradients.Count == 0)
        {
            noise = 1.0;
        }
        else
        {
            gradients.Sort();
            var median = gradients[gradients.Count / 2];
            var deviations = gradients.Select(x => Math.Abs(x - median)).Order().ToArray();
            noise = Math.Max(0.25, Math.Max(1.4826 * deviations[deviations.Length / 2], median * 0.5));
        }

        var absStrength = Math.Abs(strength);
        var snr = Math.Max(0, absStrength) / noise;
        var baseQuality = Math.Clamp(1.0 - Math.Exp(-snr / 6.0), 0, 1);

        var blur = CompensateBlur(profile, positionIndex, spacing, blurThresholdSigma: 1.5, maxBlurSigma: maxBlurSigma);
        var blurFactor = blur.BlurSigma <= 2.0
            ? 1.0
            : Math.Clamp(1.0 - (blur.BlurSigma - 2.0) / Math.Max(1.0, maxBlurSigma * 1.2), 0.15, 1.0);

        var glareContaminated = glare is not null && (glare.SevereGlare || IsEdgeGlareContaminated(glare.GlareMask, positionIndex));
        var exposureContaminated = exposure is not null && (exposure.SevereExposureAnomaly || IsEdgeExposureContaminated(exposure, positionIndex));
        var glareFactor = glareContaminated ? 0.30 : (glare?.HasGlare == true ? 0.80 : 1.0);
        var exposureFactor = !glareContaminated && exposureContaminated ? 0.40 : (!glareContaminated && exposure?.HasExposureAnomaly == true ? 0.85 : 1.0);

        var residualFactor = (double.IsFinite(fitError) && fitError >= 0)
            ? Math.Clamp(1.0 - fitError / Math.Max(absStrength, 1.0), 0.25, 1.0)
            : 1.0;

        var qualityScore = Math.Clamp(baseQuality * blurFactor * glareFactor * exposureFactor * residualFactor, 0, 1);

        var contrastAdequacy = Math.Clamp(Math.Max(absStrength, blur.EffectiveContrast) / Math.Max(minContrast * 1.5, 1.0), 0.15, 1.0);
        var ambiguityFactor = 1.0;
        if (strengthMargin is { } margin && double.IsFinite(margin) && absStrength > 1e-6)
        {
            var relMargin = margin / absStrength;
            if (relMargin < 0.25) ambiguityFactor = Math.Clamp(0.45 + relMargin * 2.2, 0.45, 1.0);
        }
        else if (runnerUpQuality is { } rq && double.IsFinite(rq) && qualityScore > 1e-6 && rq > 0.85 * qualityScore)
        {
            ambiguityFactor = 0.65;
        }

        var confidence = Math.Clamp(qualityScore * contrastAdequacy * ambiguityFactor, 0, 1);

        var blurScale = Math.Max(1.0, blur.BlurSigma / 1.5);
        var uncertainty = Math.Clamp((noise / Math.Max(absStrength, 1e-6)) * spacing * blurScale, 0.01, 5.0);
        if (glareContaminated) uncertainty = Math.Clamp(uncertainty * 2.5, 0.05, 5.0);
        else if (exposureContaminated) uncertainty = Math.Clamp(uncertainty * 2.0, 0.04, 5.0);
        if (double.IsFinite(fitError) && fitError > 0)
            uncertainty = Math.Clamp(Math.Sqrt(uncertainty * uncertainty + Math.Pow(fitError / Math.Max(absStrength, 1.0) * spacing, 2)), 0.01, 5.0);

        string failureCategory = EdgeFailureCategories.None;
        string failureReason = "ok";
        if (glareContaminated)
        {
            failureCategory = EdgeFailureCategories.OverexposedGlare;
            failureReason = "overexposed-glare";
            confidence = Math.Min(confidence, 0.35);
        }
        else if (exposureContaminated)
        {
            if (exposure!.HasUnderexposure && !exposure.HasOverexposure)
            {
                failureCategory = EdgeFailureCategories.UnderexposedDark;
                failureReason = "underexposed-dark";
                confidence = Math.Min(confidence, 0.35);
            }
            else
            {
                failureCategory = EdgeFailureCategories.ExposureAnomaly;
                failureReason = exposure.AnomalyReason;
                confidence = Math.Min(confidence, 0.40);
            }
        }
        else if (blur.BlurExcessive)
        {
            failureCategory = EdgeFailureCategories.BlurExcessive;
            failureReason = "blur-excessive";
            confidence = Math.Min(confidence, 0.45);
        }
        else if (snr < 2.5 || (absStrength < minContrast && blur.EffectiveContrast < minContrast) || qualityScore < minQualityForPass)
        {
            failureCategory = EdgeFailureCategories.LowContrast;
            failureReason = "low-contrast";
            confidence = Math.Min(confidence, 0.45);
        }
        else if (confidence < minConfidenceForPass)
        {
            failureCategory = EdgeFailureCategories.LowContrast;
            failureReason = "low-confidence";
        }

        var isStable = failureCategory == EdgeFailureCategories.None;
        var requiresReview = !isStable || qualityScore < minQualityForPass || confidence < minConfidenceForPass;
        return new EdgeAssessment(
            qualityScore, confidence, uncertainty, snr, blur.BlurSigma,
            glareContaminated, isStable, requiresReview, failureCategory, failureReason);
    }
}
