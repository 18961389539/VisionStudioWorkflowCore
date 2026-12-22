using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>Blob 分析诊断：面积、连通性、筛选条件。</summary>
public sealed class BlobAnalysisTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "measure.blobs";
    public override string AdvisorId => "blob-analysis";
    public override string Title => "Blob 分析诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["measure.blobs", "region.connectedComponents", "region.filter", "region.properties"];
    public override IReadOnlyList<string> MetricHints =>
        ["blobCount", "expectedMinBlobs", "expectedMaxBlobs", "meanArea", "filteredOutRatio", "touchingRatio", "threshold"];
    public override IReadOnlyList<string> ParameterHints =>
        ["minArea", "maxArea", "maxCount", "threshold", "connectivity", "minCircularity"];
    public override IReadOnlyList<string> Capabilities => ["blob-area", "connectivity", "filter-criteria"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var blobCount = Metric(context, "blobCount") ?? Metric(context, "count");
        var expectedMin = Metric(context, "expectedMinBlobs");
        var expectedMax = Metric(context, "expectedMaxBlobs");
        var meanArea = Metric(context, "meanArea");
        var filteredOutRatio = Metric(context, "filteredOutRatio");
        var touchingRatio = Metric(context, "touchingRatio");
        var minArea = Number(context, "minArea", 100);
        var maxArea = Number(context, "maxArea", 0);
        var threshold = Number(context, "threshold", Metric(context, "threshold", 0));

        draft.Observe($"minArea={Format(minArea)}");
        draft.Observe($"maxArea={Format(maxArea)}");
        if (blobCount is { } count) draft.Observe($"blobCount={Format(count)}");
        if (meanArea is { } area) draft.Observe($"meanArea={Format(area)}");

        if (blobCount is { } countValue && expectedMin is { } minExpected && countValue < minExpected)
        {
            draft.Finding("missing-blobs", "Warning",
                $"检测到 {Format(countValue)} 个 Blob，少于期望下限 {Format(minExpected)}；可能被面积/阈值筛选掉，或目标粘连/对比度不足。");
            draft.Recommend("minArea", Format(minArea), Format(Math.Max(1, Math.Round(minArea * 0.7, 3))),
                "降低最小面积阈值，让较小的目标区域进入结果集。", 0.8, "Low");
            if (context.Parameters?.ContainsKey("threshold") == true && threshold > 0)
                draft.Recommend("threshold", Format(threshold), Format(Math.Max(0, Math.Round(threshold * 0.9, 3))),
                    "阈值偏高会侵蚀小目标；小幅降低阈值后检查噪声与粘连。", 0.68, "Medium");
        }

        if (blobCount is { } many && expectedMax is { } maxExpected && many > maxExpected)
        {
            draft.Finding("too-many-blobs", "Warning",
                $"检测到 {Format(many)} 个 Blob，超过期望上限 {Format(maxExpected)}；可能是噪声碎片、粘连或面积筛选过松。");
            draft.Recommend("minArea", Format(minArea), Format(Math.Round(minArea * 1.5, 3)),
                "提高最小面积阈值以过滤小噪声碎片。", 0.78, "Low");
            if (context.Parameters?.ContainsKey("maxCount") == true)
            {
                var maxCount = Number(context, "maxCount", 20);
                draft.Recommend("maxCount", Format(maxCount), Format(Math.Max(maxExpected, Math.Round(maxExpected * 1.2))),
                    "把最大数量限制收紧到期望范围附近，避免异常批量结果进入下游。", 0.62, "Medium");
            }
        }

        if (filteredOutRatio is { } filtered && filtered > 0.5)
        {
            draft.Finding("over-filtered", "Warning",
                $"超过 {Percent(filtered)} 的候选区域被筛选条件剔除；minArea/maxArea/形状约束可能过严。");
            draft.Recommend("minArea", Format(minArea), Format(Math.Max(1, Math.Round(minArea * 0.7, 3))),
                "放宽最小面积筛选，确认被剔除的是噪声还是真实目标。", 0.74, "Low");
            if (maxArea > 0)
                draft.Recommend("maxArea", Format(maxArea), Format(Math.Round(maxArea * 1.25, 3)),
                    "放宽最大面积上限，避免大目标被误剔除。", 0.62, "Low");
        }

        if (touchingRatio is { } touching && touching > 0.2)
        {
            draft.Finding("touching-components", "Warning",
                $"连通区域粘连比例 {Percent(touching)} 偏高；多个目标连成一块会扭曲面积与数量统计。");
            if (context.Parameters?.ContainsKey("threshold") == true)
                draft.Recommend("threshold", Format(threshold), Format(Math.Round(threshold * 1.1, 3)),
                    "适度提高分割阈值可切断粘连；同时检查光照与目标间隙。", 0.7, "Medium");
            if (context.Parameters?.ContainsKey("connectivity") == true)
            {
                var connectivity = Number(context, "connectivity", 8);
                draft.Recommend("connectivity", Integer(connectivity), connectivity >= 8 ? "4" : "8",
                    "切换连通性（4/8）可改变对角粘连的判定，调整后核对数量是否恢复。", 0.6, "Medium");
            }
        }

        return Finalize(context, draft);
    }
}
