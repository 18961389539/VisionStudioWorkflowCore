// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'geometry.intersections': '几何求交',
 'geometry.fitFromPoints': '点集拟合',
  'geometry.angle': '直线夹角',
 'geometry.intersection': '直线交点',
 'geometry.distance': '点间距离',
  'geometry.lineConstruct': '线段构造',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
  Optics: '光学',
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'geometry.angle': '计算两条非退化 Line2D 的锐角（0–90°）与有符号角（-180..180°），同时输出两条线长、平行/垂直标志（JSON 诊断）和用于目视调试的叠加线。',
  "geometry.intersection": "求两条 Line2D 的交点，并用归一化方向向量做尺度无关的平行检测。区分平行与重合，输出 intersectionType、线段归一化参数 tA/tB、交点到每条线段最近端点的距离，以及交点是否位于两条有限线段内。endpointDistance 始终是到任意端点的最小距离；endpointTolerance 控制端点分类和有限线段接收，requireWithinSegments=false 时延长线求交。",
  'geometry.distance': '计算两个 Point2D 的欧氏距离，并输出 dx/dy、中点、方向角与 diagnostics。接线：pointA + pointB → distance。坐标非有限时确定失败，避免 NaN 流入下游。若需要毫米等物理单位，请先在上游完成标定或坐标变换。',
  'geometry.fitFromPoints': '用点集拟合直线或圆。直线用点云主方向（总体最小二乘），竖直方向的线同样稳定，返回覆盖全部点的线段；圆用 Kåsa 代数拟合再加平均半径收尾，至少需要 3 个不共线的点。residualPx 是各点到拟合几何的正交距离均方根，两种模式都输出。点共线时圆拟合直接失败，而不是给出任意圆心。',
  'geometry.intersections': '直线与圆连接 line/circle（直线无限延长）；圆圆连接 circle/circle2；线段求交连接 line/line2（限制在端点间）。points 是全部交点 JSON，无交点返回 found=false；重合情况使用 overlapping 判断。',
  'geometry.lineConstruct': '构造线段：过点垂线、平行偏置、中线、角平分线、过点切线。',
};

export const parameterDescriptions: Record<string, string> = {
  'geometry.fitFromPoints.operation': '直线用点云主方向（总体最小二乘），竖直方向同样稳定；圆用 Kåsa 代数拟合后取平均半径。',
  'geometry.angle.unit': '输出角度的单位。',
  'geometry.angle.orientation': '几何夹角的计算方式。',
  "geometry.intersection.parallelTolerance": "将方向向量夹角不超过该值的两条线判为平行的最大角度，单位为度。比较归一化方向，尺度变化不会改变判定。",
  "geometry.intersection.requireWithinSegments": "true 时只接受位于两条有限线段内的交点；false 时返回无限直线的交点，并用 tA/tB 与 withinSegments 说明位置。",
  'geometry.distance.metric': '两点之间的距离度量。',
  'geometry.intersections.operator': '选择算法；界面仅显示此操作使用的设置。必要输入缺失时明确报错。',
  'geometry.intersections.index': '从零开始选择 point 端口输出的交点。',
  'geometry.lineConstruct.operation': '垂线/平行/中线/角平分线/切线五选一，缺对应输入会直接报错而不是给退化线。',
  'geometry.lineConstruct.offset': '平行偏置的有符号法向距离（正值偏左）。接线给出点时忽略。',
  'geometry.lineConstruct.spanScale': '构造线段相对源线的长度倍数，只影响长度不影响方向。',
  "geometry.fitFromPoints.robust": "执行器读取该参数，用于调优与追溯。原文：Iteratively rejects radial outliers using a MAD cutoff and refits the circle. Residuals and counts are computed from inliers only; inlierIndices contains the original zero-based point indices.",
  "geometry.angle.angleToleranceDeg": "执行器读取该参数，用于调优与追溯。原文：Tolerance for the parallel/perpendicular flags. A fixed 1e-9 comparison is almost always false for noisy measured lines; 0.01 deg classifies near-axis lines consistently.",
  "geometry.intersection.endpointTolerance": "输入坐标单位下的端点分类与有限线段接收容差；交点在任一线段外超过该值时，requireWithinSegments=true 会拒绝。",
  "geometry.distance.sourceFrame": "执行器读取该参数，用于调优与追溯。原文：Frame recorded in diagnostics. A non-Image frame with pixel units is rejected to prevent silent pixel-to-millimeter interpretation.",
  "geometry.distance.sourceUnit": "执行器读取该参数，用于调优与追溯。原文：Unit of the input coordinates and emitted distance. Physical units must be produced by an explicit upstream conversion.",
};

export const statusNames: Record<string, string> = {
};
