using System.Buffers;
using System.Text.Json;
using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>Structured resource-budget failure for mask conversion.</summary>
internal sealed class RegionMaskResourceException : InvalidOperationException
{
    public object Diagnostics { get; }
    public RegionMaskResourceException(object diagnostics, string message) : base(message) => Diagnostics = diagnostics;
}

/// <summary>连通域预算与溢出策略（region.fromMask，2026-12-18 · 改进建议"掩码预算可配"）。</summary>
internal sealed record MaskComponentBudget(int MaxComponents, long MaxRuns, double MinAreaPixels, string OverflowPolicy)
{
    public const string PolicyFail = "fail";
    public const string PolicyKeepLargest = "keepLargest";

    public static MaskComponentBudget Default { get; } =
        new(VisionRegion.MaxComponents, VisionRegion.MaxRuns, 0, PolicyFail);
}

/// <summary>连通域构建结果：保留部分 + 过滤/截断统计。</summary>
internal sealed record MaskComponentBuild(
    List<VisionRegionComponent> Components,
    long PixelCount,
    int CandidateCount,
    int FilteredComponents,
    int DroppedComponents,
    long DroppedPixels)
{
    public bool Truncated => DroppedComponents > 0;
}

/// <summary>
/// 掩码 → 区域（region.fromMask，2026-10-26 · 缺口分析 P1-17）。
///
/// 背景：`inference.segmentation` 的 `mask` 端口是 Image，此前只能接 `region.fromThreshold` 再阈值一次，
/// 隐含"0/255 二值"的假设，语义晦涩。本节点直接接受掩码图：
/// - `threshold`（默认 1）= "像素值 ≥ 该值即属于区域"，等价于非零判定；
/// - `invert` 取反（深色缺陷掩码、反相输出的模型）；
/// - 输出区域按 **8 邻域连通域** 拆成多个 component，与 native region 的语义一致，
///   下游 region.properties / region.filter 的连通域计数才有意义。
///
/// 预算与溢出（2026-12-18）：`minArea` 先滤噪点，`maxComponents`/`maxRuns` 可在硬上限
/// （VisionRegion 10000 / 1000000）内收紧；`overflowPolicy=fail`（默认）保持原子失败，
/// `keepLargest` 按面积从大到小保留组件直到预算装下，被丢弃的组件连像素一起从输出掩码里抹掉，
/// 保证 region / image / area 三者一致（truncated=true + droppedComponents/droppedPixels 报告损耗）。
/// </summary>
public sealed class RegionFromMaskNode : IVisionNodeExecutor
{
    public string Type => "region.fromMask";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var mask = MaskThreshold.Read(node);
        using var binary = mask.Apply(source.Mat, strictByte: true);
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("region.fromMask maxPixels must be within 1000..500000000.");
        if ((long)binary.Width * binary.Height > maxPixels)
            throw new InvalidOperationException(
                $"region.fromMask.pixelBudgetExceeded: mask is {binary.Width}x{binary.Height} ({(long)binary.Width * binary.Height} px), above maxPixels={maxPixels}; the label image would be allocated before the component budget is checked.");

        var budget = ReadBudget(node);
        MaskComponentBuild build;
        try
        {
            build = BuildComponentsBudgeted(binary, cancellationToken, threshold: mask.Value, budget: budget);
        }
        catch (RegionMaskResourceException ex)
        {
            throw new InvalidOperationException("region.fromMask resource budget failure: " + ex.Message + " " + JsonSerializer.Serialize(ex.Diagnostics), ex);
        }
        var region = new VisionRegion(binary.Width, binary.Height, build.Components);
        // 输出掩码从保留组件的行程渲染，minArea/溢出丢弃的组件不会出现在 image 里，
        // region / image / area 三者口径一致。
        var image = VisionImage.Own(RenderComponents(binary.Width, binary.Height, build.Components));
        return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
        {
            var diagnostics = CoordinateValidation.Diagnostics(
                Type,
                ("maskMode", mask.Mode),
                ("threshold", mask.Value),
                ("invert", mask.Invert),
                ("width", binary.Width),
                ("height", binary.Height),
                ("componentCount", build.Components.Count),
                ("pixelCount", build.PixelCount),
                ("candidateCount", build.CandidateCount),
                ("filteredComponents", build.FilteredComponents),
                ("droppedComponents", build.DroppedComponents),
                ("droppedPixels", build.DroppedPixels),
                ("truncated", build.Truncated),
                ("overflowPolicy", budget.OverflowPolicy),
                ("maxComponents", budget.MaxComponents),
                ("maxRuns", budget.MaxRuns),
                ("minArea", budget.MinAreaPixels));
            return new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["region"] = VisionValue.Region(region),
                    ["image"] = VisionValue.Image(image),
                    ["count"] = VisionValue.Integer(build.Components.Count),
                    ["area"] = VisionValue.Integer(build.PixelCount),
                    ["found"] = VisionValue.Boolean(build.Components.Count > 0),
                    ["truncated"] = VisionValue.Boolean(build.Truncated),
                    ["droppedComponents"] = VisionValue.Integer(build.DroppedComponents),
                    ["droppedPixels"] = VisionValue.Integer(build.DroppedPixels),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                },
                new Dictionary<string, object?>
                {
                    ["componentCount"] = build.Components.Count,
                    ["pixelCount"] = build.PixelCount,
                    ["maskMode"] = mask.Mode,
                    ["threshold"] = mask.Value,
                    ["invert"] = mask.Invert,
                    ["overflowPolicy"] = budget.OverflowPolicy,
                    ["truncated"] = build.Truncated,
                    ["droppedComponents"] = build.DroppedComponents,
                    ["droppedPixels"] = build.DroppedPixels,
                    ["diagnostics"] = diagnostics
                });
        }, cancellationToken));
    }

    private static MaskComponentBudget ReadBudget(NodeDefinition node)
    {
        var maxComponents = node.GetInt("maxComponents", VisionRegion.MaxComponents);
        if (maxComponents is < 1 or > VisionRegion.MaxComponents)
            throw new InvalidOperationException($"region.fromMask maxComponents must be within 1..{VisionRegion.MaxComponents}.");
        var maxRuns = node.GetInt("maxRuns", VisionRegion.MaxRuns);
        if (maxRuns is < 1 or > VisionRegion.MaxRuns)
            throw new InvalidOperationException($"region.fromMask maxRuns must be within 1..{VisionRegion.MaxRuns}.");
        var minArea = node.GetDouble("minArea", 0);
        if (!double.IsFinite(minArea) || minArea < 0)
            throw new InvalidOperationException("region.fromMask minArea must be finite and >= 0.");
        var overflowPolicy = node.GetString("overflowPolicy", MaskComponentBudget.PolicyFail).Trim().ToLowerInvariant() switch
        {
            "fail" => MaskComponentBudget.PolicyFail,
            "keeplargest" => MaskComponentBudget.PolicyKeepLargest,
            _ => throw new InvalidOperationException("region.fromMask overflowPolicy must be fail or keepLargest.")
        };
        return new MaskComponentBudget(maxComponents, maxRuns, minArea, overflowPolicy);
    }

    /// <summary>从保留组件的行程渲染 0/255 输出掩码，保证与 region 内容逐像素一致。</summary>
    private static Mat RenderComponents(int width, int height, IReadOnlyList<VisionRegionComponent> components)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var component in components)
        foreach (var run in component.Runs)
        {
            var length = run.EndColumn - run.StartColumn + 1;
            using var span = new Mat(mat, new Rect(run.StartColumn, run.Row, length, 1));
            span.SetTo(Scalar.All(255));
        }
        return mat;
    }

    /// <summary>
    /// 兼容入口：其余节点（region/contour 链路）沿用硬上限 + 原子失败，不关心丢弃统计。
    /// </summary>
    internal static (List<VisionRegionComponent> Components, long PixelCount) BuildComponents(Mat binary, CancellationToken cancellationToken,
        PixelConnectivity connectivity = PixelConnectivity.Connectivity8, double threshold = 1)
    {
        var build = BuildComponentsBudgeted(binary, cancellationToken, connectivity, threshold);
        return (build.Components, build.PixelCount);
    }

    /// <summary>
    /// 按 8 邻域连通域生成 Region 行程：每个连通域一个 component。
    /// 两遍扫描：第一遍只累计每个标签的像素面积与行程数（不存储行程），让 minArea 过滤与
    /// 溢出策略在全局视角下决策；第二遍只为最终保留的标签收集行程。
    /// 输出组件按标签顺序排列，保证同一掩码两次运行得到相同的 component 顺序。
    /// </summary>
    internal static MaskComponentBuild BuildComponentsBudgeted(Mat binary, CancellationToken cancellationToken,
        PixelConnectivity connectivity = PixelConnectivity.Connectivity8, double threshold = 1,
        MaskComponentBudget? budget = null)
    {
        budget ??= MaskComponentBudget.Default;
        using var labels = new Mat();
        var labelCount = Cv2.ConnectedComponents(binary, labels, connectivity, MatType.CV_32S);
        // 标签数爆炸（每像素一个标签）时按标签分配统计数组会先于任何预算检查耗尽内存；
        // 1_000_000 个连通域已远超 VisionRegion.MaxComponents，此处只做内存护栏。
        if (labelCount - 1 > 1_000_000)
        {
            var sample = FirstForeground(labels);
            var diagnostics = new
            {
                node = "region.fromMask", reason = "component-budget", componentCount = labelCount - 1,
                componentLimit = budget.MaxComponents, runCount = 0L, runLimit = budget.MaxRuns,
                threshold, sample
            };
            throw new RegionMaskResourceException(diagnostics,
                $"region.fromMask found {labelCount - 1} components; the mask is too fragmented to rank (hard guard 1000000). Reduce mask noise before conversion. component budget exceeded; Sample={sample}.");
        }

        var width = labels.Width;
        var height = labels.Height;
        var areas = new int[labelCount];
        var runCounts = new int[labelCount];
        ScanRuns(labels, width, height, cancellationToken, (label, _, start, end) =>
        {
            areas[label] += end - start + 1;
            runCounts[label]++;
        });

        // minArea 先滤噪点：被滤掉的组件不进预算记账，也不进输出。
        var candidates = new List<int>(labelCount);
        var filteredComponents = 0;
        for (var label = 1; label < labelCount; label++)
        {
            if (areas[label] == 0) continue;
            if (areas[label] < budget.MinAreaPixels) { filteredComponents++; continue; }
            candidates.Add(label);
        }
        long candidateRuns = 0;
        foreach (var label in candidates) candidateRuns += runCounts[label];

        HashSet<int> keptSet;
        var droppedComponents = 0;
        long droppedPixels = 0;
        if (budget.OverflowPolicy == MaskComponentBudget.PolicyFail)
        {
            if (candidates.Count > budget.MaxComponents)
            {
                var sample = FirstForeground(labels);
                var diagnostics = new
                {
                    node = "region.fromMask", reason = "component-budget", componentCount = candidates.Count,
                    componentLimit = budget.MaxComponents, runCount = 0L, runLimit = budget.MaxRuns,
                    threshold, sample
                };
                throw new RegionMaskResourceException(diagnostics,
                    $"region.fromMask found {candidates.Count} components; the limit is {budget.MaxComponents}. Reduce mask noise before conversion. component budget exceeded; Sample={sample}.");
            }
            if (candidateRuns > budget.MaxRuns)
            {
                var sample = FirstForeground(labels);
                var diagnostics = new
                {
                    node = "region.fromMask", reason = "run-budget", componentCount = candidates.Count,
                    componentLimit = budget.MaxComponents, runCount = candidateRuns, runLimit = (long)budget.MaxRuns,
                    threshold, sample
                };
                throw new RegionMaskResourceException(diagnostics,
                    $"region.fromMask exceeded the {budget.MaxRuns} run limit. Simplify the mask before conversion. runCount={candidateRuns}; componentCount={candidates.Count}.");
            }
            keptSet = [.. candidates];
        }
        else
        {
            // keepLargest：按面积从大到小贪心保留，直到组件数与行程数都装得下；其余整体丢弃。
            keptSet = [];
            long keptRuns = 0;
            foreach (var label in candidates.OrderByDescending(candidate => areas[candidate]).ThenBy(candidate => candidate))
            {
                if (keptSet.Count < budget.MaxComponents && keptRuns + runCounts[label] <= budget.MaxRuns)
                {
                    keptSet.Add(label);
                    keptRuns += runCounts[label];
                    continue;
                }
                if (keptSet.Count == 0 && runCounts[label] > budget.MaxRuns)
                {
                    var sample = FirstForeground(labels);
                    var diagnostics = new
                    {
                        node = "region.fromMask", reason = "run-budget", componentCount = candidates.Count,
                        componentLimit = budget.MaxComponents, runCount = (long)runCounts[label], runLimit = (long)budget.MaxRuns,
                        threshold, sample
                    };
                    throw new RegionMaskResourceException(diagnostics,
                        $"region.fromMask largest component alone has {runCounts[label]} runs which exceeds maxRuns={budget.MaxRuns}; no component can be kept. Simplify the mask.");
                }
                droppedComponents++;
                droppedPixels += areas[label];
            }
        }

        var runsByLabel = new Dictionary<int, List<VisionRegionRun>>(keptSet.Count);
        long pixelCount = 0;
        ScanRuns(labels, width, height, cancellationToken, (label, row, start, end) =>
        {
            if (!keptSet.Contains(label)) return;
            if (!runsByLabel.TryGetValue(label, out var runs)) runsByLabel[label] = runs = [];
            runs.Add(new VisionRegionRun(row, start, end));
            pixelCount += end - start + 1;
        });

        var components = runsByLabel.OrderBy(pair => pair.Key)
            .Select(pair => new VisionRegionComponent(pair.Value))
            .ToList();
        return new MaskComponentBuild(components, pixelCount, candidates.Count, filteredComponents, droppedComponents, droppedPixels);
    }

    /// <summary>逐行扫描标签图，对每个非零行程回调 (label, row, start, endInclusive)。</summary>
    private static void ScanRuns(Mat labels, int width, int height, CancellationToken cancellationToken, Action<int, int, int, int> onRun)
    {
        if (width <= 0 || height <= 0) return;
        var rowBuffer = ArrayPool<int>.Shared.Rent(width);
        try
        {
            for (var y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(labels.Ptr(y), rowBuffer, 0, width);
                var runStart = -1;
                var runLabel = 0;
                for (var x = 0; x < width; x++)
                {
                    var label = rowBuffer[x];
                    if (label == runLabel)
                    {
                        if (label != 0 && runStart < 0) runStart = x;
                        continue;
                    }

                    // 标签切换：先收束上一段行程。
                    if (runLabel != 0 && runStart >= 0)
                        onRun(runLabel, y, runStart, x - 1);
                    runLabel = label;
                    runStart = label == 0 ? -1 : x;
                }

                if (runLabel != 0 && runStart >= 0)
                    onRun(runLabel, y, runStart, width - 1);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rowBuffer);
        }
    }

    private static object FirstForeground(Mat labels)
    {
        var height = labels.Height;
        var width = labels.Width;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            if (labels.At<int>(y, x) > 0) return new { x, y, label = labels.At<int>(y, x) };
        return new { x = -1, y = -1, label = 0 };
    }
}

/// <summary>
/// 掩码 → 轮廓（contour.fromMask）。用于把分割掩码直接接到测量/拟合链路，
/// 不必先转 Region 再 `region.toDetections`。
///
/// 语义：
/// - `threshold`/`invert` 与 region.fromMask 完全一致（同一条掩码两个出口，参数不该有两套解释）；
/// - `retrieval=external` 只取外轮廓（测量常用）；`all` 保留孔洞层级，ParentIndex 指向输出了的父轮廓；
/// - `minArea` 过滤噪点轮廓，`maxContours`/`maxPoints`/`maxTotalPoints` 是预算上限；
/// - `overflowPolicy`（2026-12-18）：`fail`（默认）超限明确失败而不是静默截断；
///   `keepLargest` 按面积从小到大丢弃轮廓直到预算装下；`decimate` 对单轮廓点数超限均匀抽稀
///   （保留首末点），轮廓数/总点数仍超限时再按面积截断。丢弃与抽稀都显式计数输出。
/// </summary>
public sealed class ContourFromMaskNode : IVisionNodeExecutor
{
    public string Type => "contour.fromMask";

    private const string PolicyFail = "fail";
    private const string PolicyKeepLargest = "keepLargest";
    private const string PolicyDecimate = "decimate";

    private static void ValidateMask(Mat source, MaskThreshold mask, CancellationToken cancellationToken)
    {
        if (mask.Mode != "probability") return;
        if (source.Empty() || (source.Type() != MatType.CV_32FC1 && source.Type() != MatType.CV_64FC1))
            throw new InvalidOperationException($"contour.fromMask stage=mask-validation: probability mode requires non-empty single-channel float32/float64; actual depth={source.Depth()}, channels={source.Channels()}.");
        using var invalid = new Mat();
        Cv2.InRange(source, Scalar.All(0), Scalar.All(1), invalid);
        if (JLVisionOperators.CountNonZero(invalid) == source.Total()) return;
        var rows = source.Rows;
        var cols = source.Cols;
        for (var y = 0; y < rows; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < cols; x++)
            {
                var value = source.Type() == MatType.CV_32FC1 ? source.At<float>(y, x) : source.At<double>(y, x);
                if (!double.IsFinite(value) || value is < 0 or > 1)
                    throw new InvalidOperationException($"contour.fromMask stage=mask-validation: first invalid probability pixel at x={x}, y={y}, value={value}; expected finite and within 0..1.");
            }
        }
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var mask = MaskThreshold.Read(node);
        var strictMask = node.GetBool("strictMask", false);
        ValidateMask(source.Mat, mask, cancellationToken);
        using var binary = mask.Apply(source.Mat, strictByte: strictMask);

        var retrieval = node.GetString("retrieval", "external").Trim().ToLowerInvariant() switch
        {
            "external" => RetrievalModes.External,
            "all" => RetrievalModes.Tree,
            _ => throw new InvalidOperationException("contour.fromMask retrieval must be external or all.")
        };
        var connectivity = node.GetString("connectivity", "8").Trim();
        if (connectivity is not ("8" or "4"))
            throw new InvalidOperationException("contour.fromMask connectivity must be 4 or 8.");
        var approximation = node.GetString("approximation", "simple").Trim().ToLowerInvariant() switch
        {
            "simple" => ContourApproximationModes.ApproxSimple,
            "none" => ContourApproximationModes.ApproxNone,
            _ => throw new InvalidOperationException("contour.fromMask approximation must be simple or none.")
        };
        var minArea = node.GetDouble("minArea", 0);
        if (!double.IsFinite(minArea) || minArea < 0)
            throw new InvalidOperationException("contour.fromMask minArea must be finite and >= 0.");
        var maxContours = node.GetInt("maxContours", 512);
        if (maxContours is < 1 or > 4096)
            throw new InvalidOperationException("contour.fromMask maxContours must be within 1..4096.");
        var maxPoints = node.GetInt("maxPoints", 5000);
        if (maxPoints is < 3 or > 200000)
            throw new InvalidOperationException("contour.fromMask maxPoints must be within 3..200000.");
        var maxTotalPoints = node.GetInt("maxTotalPoints", 2000000);
        if (maxTotalPoints is < 1000 or > 50000000)
            throw new InvalidOperationException("contour.fromMask maxTotalPoints must be within 1000..50000000.");
        var overflowPolicy = node.GetString("overflowPolicy", PolicyFail).Trim().ToLowerInvariant() switch
        {
            "fail" => PolicyFail,
            "keeplargest" => PolicyKeepLargest,
            "decimate" => PolicyDecimate,
            _ => throw new InvalidOperationException("contour.fromMask overflowPolicy must be fail, keepLargest or decimate.")
        };

        ContourNodesHelper.FindContoursWithConnectivity(
            binary,
            retrieval,
            approximation,
            connectivity,
            out var contours,
            out var hierarchy,
            cancellationToken);
        var hierarchyArr = hierarchy ?? Array.Empty<HierarchyIndex>();
        var candidates = new List<(int Original, double Area)>();
        for (var index = 0; index < contours.Length; index++)
        {
            var area = Cv2.ContourArea(contours[index]);
            if (area < minArea) continue;
            candidates.Add((index, area));
        }

        // 总点数只统计通过 minArea 的候选；emitLength 记录每条轮廓最终进入输出的点数。
        static long EmittedPoints(Point[][] contours, int original, bool decimated, int maxPoints)
        {
            var length = contours[original].Length;
            return decimated ? Math.Min(length, maxPoints) : length;
        }

        var decimatedOriginals = new HashSet<int>();
        var droppedOriginals = new HashSet<int>();
        List<(int Original, double Area)> active = candidates;
        long totalPoints = candidates.Sum(item => (long)contours[item.Original].Length);

        if (overflowPolicy == PolicyFail)
        {
            if (candidates.Count > maxContours)
                throw new InvalidOperationException($"contour.fromMask stage=contour-count: contourCount={candidates.Count}, maxContours={maxContours}; no partial contours were emitted. Raise maxContours or tighten minArea={minArea}.");
            if (totalPoints > maxTotalPoints)
                throw new InvalidOperationException($"contour.fromMask stage=total-point-budget: contourCount={candidates.Count}, totalPoints={totalPoints}, maxTotalPoints={maxTotalPoints}; no partial contours were emitted. Tighten minArea, simplify the mask, or raise maxTotalPoints.");
            if (candidates.Any(item => contours[item.Original].Length > maxPoints))
                throw new InvalidOperationException($"contour.fromMask stage=point-count: contourCount={candidates.Count}, totalPoints={totalPoints}, maxPoints={maxPoints}; no partial contours were emitted. Increase maxPoints or simplify the mask.");
        }
        else
        {
            // 单轮廓点数超限：decimate 均匀抽稀（保留首末点），keepLargest 直接丢弃。
            foreach (var item in candidates)
            {
                if (contours[item.Original].Length <= maxPoints) continue;
                if (overflowPolicy == PolicyDecimate) decimatedOriginals.Add(item.Original);
                else droppedOriginals.Add(item.Original);
            }
            active = candidates.Where(item => !droppedOriginals.Contains(item.Original)).ToList();
            totalPoints = active.Sum(item => EmittedPoints(contours, item.Original, decimatedOriginals.Contains(item.Original), maxPoints));

            // 轮廓数 / 总点数仍超限：按面积从小到大丢弃（"按面积截断"）。
            foreach (var item in active.OrderBy(item => item.Area).ThenBy(item => item.Original))
            {
                if (active.Count <= maxContours && totalPoints <= maxTotalPoints) break;
                active.Remove(item);
                droppedOriginals.Add(item.Original);
                totalPoints -= EmittedPoints(contours, item.Original, decimatedOriginals.Contains(item.Original), maxPoints);
            }
        }

        var outputIndexByOriginal = active
            .Select((item, position) => (item.Original, position))
            .ToDictionary(pair => pair.Original, pair => pair.position);
        var depths = Enumerable.Repeat(-1, hierarchyArr.Length).ToArray();
        int Depth(int index)
        {
            var pending = new Stack<int>();
            var current = index;
            while (current >= 0 && depths[current] < 0)
            {
                pending.Push(current);
                current = hierarchyArr[current].Parent;
            }
            var depth = current < 0 ? -1 : depths[current];
            while (pending.TryPop(out var item)) depths[item] = ++depth;
            return depths[index];
        }

        var results = new List<VisionContour>(active.Count);
        var imageSize = new VisionImageSize(source.Mat.Cols, source.Mat.Rows);
        foreach (var (original, _) in active)
        {
            var points = contours[original];
            if (points.Length > maxPoints && overflowPolicy == PolicyFail)
                throw new InvalidOperationException($"contour.fromMask contour {original} has {points.Length} points which exceeds maxPoints={maxPoints}.");
            var parent = hierarchyArr.Length > original ? hierarchyArr[original].Parent : -1;
            // 父轮廓被溢出策略丢弃时，保留下来的孔洞退化为无父（-1），层级信息在 diagnostics 的 dropped 计数里可追溯。
            var parentIndex = parent >= 0 && outputIndexByOriginal.TryGetValue(parent, out var mapped) ? mapped : -1;
            var isHole = hierarchyArr.Length > original && Depth(original) % 2 == 1;
            results.Add(ContourNodesHelper.ToContour(
                points,
                results.Count,
                parentIndex,
                isHole,
                maxPoints,
                sourceId: node.Id,
                sourceImageSize: imageSize,
                pixelOrSubpixel: ContourPrecision.Pixel,
                cancellationToken: cancellationToken));
        }

        var regionArea = (double)JLVisionOperators.CountNonZero(binary);
        var isEmptyMask = regionArea <= 0d;
        var netContourArea = results.Sum(c => c.IsHole ? -c.Area : c.Area);
        var totalPerimeter = results.Sum(c => c.Perimeter);
        var areaDifference = Math.Abs(regionArea - netContourArea);
        var areaRelativeDiff = regionArea > 0d ? areaDifference / regionArea : (netContourArea > 0d ? 1d : 0d);
        var areaTolerance = Math.Max(4d, totalPerimeter * 0.6d + 1d);
        var areaConsistent = isEmptyMask
            ? netContourArea <= 1e-6
            : (droppedOriginals.Count == 0 && minArea <= 0d ? areaDifference <= areaTolerance : areaRelativeDiff <= 0.2d);
        var emptyStatus = isEmptyMask
            ? "empty-mask"
            : results.Count == 0
                ? "filtered-to-empty"
                : "non-empty";
        var foregroundRule = mask.Invert
            ? $"pixel < {mask.Value} (inverted)"
            : $"pixel >= {mask.Value}";

        var areaConsistencyJson = JsonSerializer.Serialize(new
        {
            regionAreaPixels = regionArea,
            netContourArea,
            areaDifference,
            areaRelativeDiff,
            areaTolerance,
            areaConsistent,
            retrieval = retrieval == RetrievalModes.External ? "external" : "all"
        });
        var orientationsJson = JsonSerializer.Serialize(results.Select(c => new
        {
            index = c.Index,
            contourId = c.ContourId,
            isHole = c.IsHole,
            orientation = c.Orientation
        }));

        var emittedTotalPoints = active.Sum(item => EmittedPoints(contours, item.Original, decimatedOriginals.Contains(item.Original), maxPoints));
        var truncated = droppedOriginals.Count > 0 || decimatedOriginals.Count > 0;
        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("maskMode", mask.Mode),
            ("strictMask", strictMask),
            ("threshold", mask.Value),
            ("invert", mask.Invert),
            ("foregroundRule", foregroundRule),
            ("isEmpty", isEmptyMask),
            ("emptyStatus", emptyStatus),
            ("retrieval", retrieval == RetrievalModes.External ? "external" : "all"),
            ("connectivity", connectivity),
            ("approximation", approximation == ContourApproximationModes.ApproxSimple ? "simple" : "none"),
            ("contourCount", results.Count),
            ("regionArea", regionArea),
            ("contourAreaSum", netContourArea),
            ("areaConsistent", areaConsistent),
            ("totalPoints", emittedTotalPoints), ("maxContours", maxContours), ("maxPoints", maxPoints), ("maxTotalPoints", maxTotalPoints),
            ("failurePolicy", overflowPolicy == PolicyFail ? "atomic; no partial contours" : overflowPolicy),
            ("overflowPolicy", overflowPolicy),
            ("droppedContours", droppedOriginals.Count),
            ("decimatedContours", decimatedOriginals.Count),
            ("truncated", truncated),
            ("totalPointsRule", "counts emitted points after minArea and overflow policy"), ("minArea", minArea));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours(results),
                ["count"] = VisionValue.Integer(results.Count),
                ["found"] = VisionValue.Boolean(results.Count > 0),
                ["isEmpty"] = VisionValue.Boolean(isEmptyMask),
                ["regionArea"] = VisionValue.Double(regionArea),
                ["contourAreaSum"] = VisionValue.Double(netContourArea),
                ["areaConsistent"] = VisionValue.Boolean(areaConsistent),
                ["areaConsistencyJson"] = VisionValue.String(areaConsistencyJson),
                ["orientationsJson"] = VisionValue.String(orientationsJson),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["droppedContours"] = VisionValue.Integer(droppedOriginals.Count),
                ["decimatedContours"] = VisionValue.Integer(decimatedOriginals.Count),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["contourCount"] = results.Count,
                ["maskMode"] = mask.Mode,
                ["strictMask"] = strictMask,
                ["threshold"] = mask.Value,
                ["invert"] = mask.Invert,
                ["foregroundRule"] = foregroundRule,
                ["isEmpty"] = isEmptyMask,
                ["emptyStatus"] = emptyStatus,
                ["connectivity"] = connectivity,
                ["regionArea"] = regionArea,
                ["contourAreaSum"] = netContourArea,
                ["areaConsistent"] = areaConsistent,
                ["minArea"] = minArea,
                ["overflowPolicy"] = overflowPolicy,
                ["truncated"] = truncated,
                ["droppedContours"] = droppedOriginals.Count,
                ["decimatedContours"] = decimatedOriginals.Count,
                ["diagnostics"] = diagnostics
            }));
    }
}

/// <summary>Shared inclusive threshold and optional inversion. Output is always a byte mask with values 0 and 255.</summary>
internal sealed record class MaskThreshold(string Mode, double Value, bool Invert)
{
    public static MaskThreshold Read(NodeDefinition node)
    {
        var mode = node.GetString("maskMode", "byte").Trim().ToLowerInvariant();
        var threshold = mode switch
        {
            "byte" => node.GetInt("threshold", 1),
            "probability" => node.GetDouble("probabilityThreshold", 0.5),
            _ => throw new InvalidOperationException("maskMode must be byte or probability.")
        };
        if (mode == "byte" && threshold is < 1 or > 255)
            throw new InvalidOperationException("mask threshold must be within 1..255 (pixels at or above it belong to the region).");
        if (mode == "probability" && (!double.IsFinite(threshold) || threshold is < 0 or > 1))
            throw new InvalidOperationException("probabilityThreshold must be finite and within 0..1.");
        return new(mode, threshold, node.GetBool("invert", false));
    }

    public Mat Apply(Mat source, bool strictByte = false)
    {
        var binary = new Mat();
        try
        {
            if (Mode == "probability")
            {
                if (source.Empty() || (source.Type() != MatType.CV_32FC1 && source.Type() != MatType.CV_64FC1))
                {
                    var actual = source.Empty() ? "empty" : $"depth={source.Depth()},channels={source.Channels()}";
                    throw new InvalidOperationException($"Probability masks require a non-empty, single-channel float32 or float64 image; actual {actual}.");
                }
                Cv2.InRange(source, Scalar.All(0), Scalar.All(1), binary);
                if (JLVisionOperators.CountNonZero(binary) != source.Total())
                    throw new InvalidOperationException("Probability mask pixels must be finite and within 0..1.");
                Cv2.InRange(source, Scalar.All(Value), Scalar.All(1), binary);
            }
            else
            {
                if (strictByte && (source.Empty() || source.Type() != MatType.CV_8UC1))
                {
                    var actual = source.Empty() ? "empty" : $"depth={source.Depth()},channels={source.Channels()}";
                    throw new InvalidOperationException($"Byte masks require a non-empty single-channel 8-bit grayscale image; actual {actual}.");
                }
                using var gray = strictByte ? source.Clone() : RecognitionImageHelpers.ToGray8(source);
                Cv2.Threshold(gray, binary, Value - 1, 255, ThresholdTypes.Binary);
            }
            if (Invert) Cv2.BitwiseNot(binary, binary);
            return binary;
        }
        catch
        {
            binary.Dispose();
            throw;
        }
    }
}
