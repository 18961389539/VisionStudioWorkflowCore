// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'color.classify': '颜色聚类 / 分类',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'color.classify': '按颜色对 8 位图像做聚类或分类。cluster 用确定性的 K-means 在 ROI 内学习主色，输出 1..N 的标签图、各类像素数与主导类别；reference 把像素归到给定参考色，容差外标为 0，并统计未匹配像素。输出 image 为单通道标签图，0 表示背景/未匹配。可用 ROI 排除背景。失败：非 8 位图、采样点不足、参考色为空、名称重复或容差非法。algorithmBackend=opencv。',
};

export const parameterDescriptions: Record<string, string> = {
  'color.classify.mode': 'cluster 学习 ROI 内的主色分布；reference 把像素归到给定参考色，超出容差标为 0。',
  'color.classify.colorSpace': '距离与聚类中心的工作空间。Lab 更符合人眼感知，固定容差在不同颜色上更均匀；RGB 便于从取色器复制数值。',
  'color.classify.clusterCount': 'K-means 聚类数量（2..32）。输出标签 1..N，0 保持背景。',
  'color.classify.sampleStride': 'K-means 在 X/Y 方向每隔 N 个像素取样。1 使用全部像素；增大可降低拟合成本，但不改变最终逐像素标签分配。',
  'color.classify.maxSamples': '采样像素硬上限；超过时明确失败而不是静默截断颜色分布。可提高上限或增大采样步长。',
  'color.classify.referenceColorsJson': '参考色 JSON 数组。Lab 模式写 {name,l,a,b,tolerance}；RGB 模式写 {name,r,g,b,tolerance}。省略 tolerance 时使用默认容差。',
  'color.classify.defaultTolerance': '参考色未单独填写容差时使用。Lab 为 ΔE76 距离；RGB 为 0..255 欧氏距离。',
  'color.classify.roi': '只对选区内的像素做聚类/分类；选区外标签保持 0。',
  "color.classify.maxUnmatchedRatio": "执行器读取该参数，用于调优与追溯。原文：Reference mode fails found=false when the fraction of ROI pixels outside every tolerance exceeds this value. Unknown colors remain label 0 and are never assigned to the dominant class.",
};

export const statusNames: Record<string, string> = {
};
