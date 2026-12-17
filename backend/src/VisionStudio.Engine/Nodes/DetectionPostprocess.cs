namespace VisionStudio.Engine;

/// <summary>
/// 检测框在后处理阶段的统一表示：<c>Left/Top/Right/Bottom</c> 为源图（经 letterbox/stretch 反变换并裁剪到图像内）像素坐标，
/// <c>Input*</c> 为模型输入张量空间坐标（NMS 在输入空间计算 IoU，不受图像边缘裁剪影响）。
/// <c>Gate</c> 是该类别生效的置信度门限（全局阈值或类别规则覆盖），Soft-NMS 衰减后低于它即丢弃。
/// </summary>
internal sealed record DetectionBox(
    double Left, double Top, double Right, double Bottom,
    double Score, int ClassId,
    double InputLeft, double InputTop, double InputRight, double InputBottom,
    double Gate)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
    public double Area => Width * Height;
    public double CenterX => (Left + Right) / 2;
    public double CenterY => (Top + Bottom) / 2;
}

/// <summary>检测后处理：IoU/DIoU/CIoU、贪心/Soft-NMS（可类别无关）与结果排序。</summary>
internal static class DetectionPostprocess
{
    public static double IoU(DetectionBox a, DetectionBox b)
    {
        var intersection = Intersection(a, b);
        var union = InputArea(a) + InputArea(b) - intersection;
        return union <= 0 ? 0 : intersection / union;
    }

    /// <summary>Distance-IoU：IoU 减去中心点归一化距离（惩罚中心错位的重叠框）。</summary>
    public static double Diou(DetectionBox a, DetectionBox b)
    {
        var iou = IoU(a, b);
        var (encloseWidth, encloseHeight) = EnclosingSize(a, b);
        return iou - CenterDistanceSquared(a, b) / Math.Max(encloseWidth * encloseWidth + encloseHeight * encloseHeight, double.Epsilon);
    }

    /// <summary>Complete-IoU：DIoU 再减去宽高比一致性项。长宽比差异大的框在 IoU 相近时更容易被保留。</summary>
    public static double Ciou(DetectionBox a, DetectionBox b)
    {
        var iou = IoU(a, b);
        var (encloseWidth, encloseHeight) = EnclosingSize(a, b);
        var diou = iou - CenterDistanceSquared(a, b) / Math.Max(encloseWidth * encloseWidth + encloseHeight * encloseHeight, double.Epsilon);
        var aspectA = Math.Atan(InputWidth(a) / Math.Max(InputHeight(a), double.Epsilon));
        var aspectB = Math.Atan(InputWidth(b) / Math.Max(InputHeight(b), double.Epsilon));
        var v = 4 * Math.Pow(aspectA - aspectB, 2) / (Math.PI * Math.PI);
        var alpha = v / Math.Max(1 - iou + v, double.Epsilon);
        return diou - alpha * v;
    }

    /// <summary>
    /// 对按分数排序的候选做抑制并截断到 <paramref name="maxCount"/>。
    /// 返回 <c>PostNmsCount</c> 为截断前的存活数（与历史 preNmsCount/postNmsCount 语义一致）；
    /// <c>Truncated</c> 表示存活数超过硬上限。
    /// </summary>
    public static (List<DetectionBox> Kept, bool Truncated, int PostNmsCount) Suppress(
        IReadOnlyList<DetectionBox> ordered,
        int maxCount,
        bool applyNms,
        string variant,
        bool classAgnostic,
        double nmsThreshold,
        double softSigma,
        CancellationToken cancellationToken)
    {
        if (!applyNms)
            return (ordered.Take(maxCount).ToList(), ordered.Count > maxCount, ordered.Count);

        var survivors = new List<DetectionBox>(ordered.Count);
        if (variant == "soft")
        {
            SoftSuppress(ordered, classAgnostic, nmsThreshold, softSigma, survivors, cancellationToken);
        }
        else
        {
            var suppression = variant switch
            {
                "diou" => (Func<DetectionBox, DetectionBox, double>)Diou,
                "ciou" => Ciou,
                _ => IoU
            };
            InferenceNmsCap.Fill(ordered, int.MaxValue, survivors,
                (existing, candidate) => existing.Any(x =>
                    (classAgnostic || x.ClassId == candidate.ClassId) && suppression(x, candidate) > nmsThreshold),
                cancellationToken);
        }

        return (survivors.Take(maxCount).ToList(), survivors.Count > maxCount, survivors.Count);
    }

    private static void SoftSuppress(
        IReadOnlyList<DetectionBox> ordered, bool classAgnostic, double nmsThreshold, double softSigma,
        List<DetectionBox> survivors, CancellationToken cancellationToken)
    {
        // 高斯 Soft-NMS：每轮取当前最高分，对与它重叠超阈值的同类候选按 exp(-iou^2/sigma) 衰减，
        // 衰减后低于自身置信度门限的候选直接淘汰；被选中的框不再参与后续衰减。
        var active = ordered.ToList();
        while (active.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bestIndex = 0;
            for (var i = 1; i < active.Count; i++)
                if (active[i].Score > active[bestIndex].Score) bestIndex = i;
            var best = active[bestIndex];
            active.RemoveAt(bestIndex);
            if (best.Score < best.Gate) continue;
            survivors.Add(best);
            for (var i = active.Count - 1; i >= 0; i--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var other = active[i];
                if (!classAgnostic && other.ClassId != best.ClassId) continue;
                var iou = IoU(best, other);
                if (iou <= nmsThreshold) continue;
                var decayed = other with { Score = other.Score * Math.Exp(-(iou * iou) / softSigma) };
                if (decayed.Score < decayed.Gate) active.RemoveAt(i);
                else active[i] = decayed;
            }
        }
    }

    public static List<DetectionBox> Sort(IReadOnlyList<DetectionBox> boxes, string sortBy, string sortDirection)
    {
        var descending = sortDirection != "asc";
        IOrderedEnumerable<DetectionBox> ordered = (sortBy, descending) switch
        {
            ("area", true) => boxes.OrderByDescending(x => x.Area),
            ("area", false) => boxes.OrderBy(x => x.Area),
            ("centerx", true) => boxes.OrderByDescending(x => x.CenterX),
            ("centerx", false) => boxes.OrderBy(x => x.CenterX),
            ("centery", true) => boxes.OrderByDescending(x => x.CenterY),
            ("centery", false) => boxes.OrderBy(x => x.CenterY),
            ("classid", true) => boxes.OrderByDescending(x => x.ClassId),
            ("classid", false) => boxes.OrderBy(x => x.ClassId),
            (_, true) => boxes.OrderByDescending(x => x.Score),
            _ => boxes.OrderBy(x => x.Score)
        };
        return ordered
            .ThenBy(x => x.ClassId).ThenBy(x => x.Left).ThenBy(x => x.Top).ThenBy(x => x.Right).ThenBy(x => x.Bottom)
            .ToList();
    }

    private static double Intersection(DetectionBox a, DetectionBox b)
    {
        var width = Math.Max(0, Math.Min(a.InputRight, b.InputRight) - Math.Max(a.InputLeft, b.InputLeft));
        var height = Math.Max(0, Math.Min(a.InputBottom, b.InputBottom) - Math.Max(a.InputTop, b.InputTop));
        return width * height;
    }

    private static double InputArea(DetectionBox box) =>
        Math.Max(0, box.InputRight - box.InputLeft) * Math.Max(0, box.InputBottom - box.InputTop);
    private static double InputWidth(DetectionBox box) => Math.Max(0, box.InputRight - box.InputLeft);
    private static double InputHeight(DetectionBox box) => Math.Max(0, box.InputBottom - box.InputTop);

    private static double CenterDistanceSquared(DetectionBox a, DetectionBox b)
    {
        var dx = (a.InputLeft + a.InputRight) / 2 - (b.InputLeft + b.InputRight) / 2;
        var dy = (a.InputTop + a.InputBottom) / 2 - (b.InputTop + b.InputBottom) / 2;
        return dx * dx + dy * dy;
    }

    private static (double Width, double Height) EnclosingSize(DetectionBox a, DetectionBox b) =>
        (Math.Max(a.InputRight, b.InputRight) - Math.Min(a.InputLeft, b.InputLeft),
         Math.Max(a.InputBottom, b.InputBottom) - Math.Min(a.InputTop, b.InputTop));
}

/// <summary>检测节点稳定原因码：失败信息统一带 <c>[code]</c> 前缀，便于日志与上位机区分失败类型。</summary>
internal static class DetectionReasons
{
    public const string ModelNotFound = "model-not-found";
    public const string ModelLoadFailed = "model-load-failed";
    public const string InputShapeMismatch = "input-shape-mismatch";
    public const string OutputShapeMismatch = "output-shape-mismatch";
    public const string LabelCountMismatch = "label-count-mismatch";
    public const string UnsupportedLayout = "unsupported-layout";
    public const string InvalidImage = "invalid-image";
    public const string InvalidParameters = "invalid-parameters";
    public const string InvalidClassRules = "invalid-class-rules";
    public const string InferenceTimeout = "inference-timeout";
    public const string ExecutionProviderUnavailable = "execution-provider-unavailable";

    public const string NoDetections = "no-detections";
    public const string BelowMinCount = "below-min-count";
    public const string ClassCountBelowMin = "class-count-below-min";
    public const string ClassCountAboveMax = "class-count-above-max";
    public const string SpacingViolation = "spacing-violation";
    public const string Ok = "ok";

    public static InvalidOperationException Error(string code, string message) => new($"[{code}] {message}");
}
