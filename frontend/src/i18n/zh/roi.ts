// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
 'roi.transform': '定位修正 ROI',
  'roi.fromGeometry': 'ROI 由几何生成',
  'roi.fromDetection': 'ROI 由检测生成',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'roi.transform': '定位后的刚性 ROI 跟随：先保存基准图与基准位姿，再画基准 ROI；运行时用当前位姿把 ROI 变到工件上。接线：currentPose（或 currentX/Y/Theta）来自匹配；roi 输出接测量区域，transform 接测量 transform；debugImage 用于采基准与叠加。输出变换为 ReferenceImage→CurrentImage；若再裁剪，与 image.crop 的 transform 组合（A=本节点，B=裁剪）。anglePeriodDeg：180° 用于半周对称模板，360° 用于方向唯一。矩形旋转后变为多边形。已修正几何不要重复变换。',
  'roi.fromGeometry': '把矩形 / 圆 / 多边形变成运行时 ROI，接到卡尺、模板、提取区或 region.fromRoi。',
  'roi.fromDetection': '把列表里的一个检测变成 ROI：逐目标测量的关键一环。',
};

export const parameterDescriptions: Record<string, string> = {
  'roi.transform.anglePeriodDeg': '角度周期用于处理定位模型的方向对称性：180° 适用于旋转半圈后外观相同的模板（如实心矩形），360° 适用于方向唯一的模板。',
  'roi.transform.baseX': '绘制基准 ROI 时的基准位姿 X（像素）。与采基准时冻结的定位 X 一致。',
  'roi.transform.baseY': '绘制基准 ROI 时的基准位姿 Y（像素）。与采基准时冻结的定位 Y 一致。',
  'roi.transform.baseThetaDeg': '绘制基准 ROI 时的基准角度（度）。与 anglePeriodDeg 一起处理方向对称。',
  'roi.transform.currentX': '仅当 currentPose 端口未连接时使用的当前 X（像素）。',
  'roi.transform.currentY': '仅当 currentPose 端口未连接时使用的当前 Y（像素）。',
  'roi.transform.currentThetaDeg': '仅当 currentPose 端口未连接时使用的当前角度（度）。',
  'roi.transform.referenceWidth': '采基准时冻结的基准图像宽度（像素），内部资产字段，一般勿手改。',
  'roi.transform.referenceHeight': '采基准时冻结的基准图像高度（像素），内部资产字段，一般勿手改。',
  'roi.transform.captureReference': '一次性动作：把当前 debugImage 与当前位姿冻成新的基准（由采基准命令写入）。',
  'roi.fromGeometry.shape': '要构造哪种 ROI。接上同形状的端口会覆盖下面的数值兜底，所以定位得到的矩形/拟合圆可以直接驱动。',
  'roi.fromGeometry.x': '兜底矩形的左边界（图像像素）。',
  'roi.fromGeometry.y': '兜底矩形的上边界。',
  'roi.fromGeometry.width': '矩形宽度，必须为正。',
  'roi.fromGeometry.height': '矩形高度，必须为正。',
  'roi.fromGeometry.rectangleAnchor': '矩形的 X/Y 指向哪里。目录本身不一致：匹配/ArUco 的框输出左上角，旋转矩形输出中心。按你接线的那一头选。',
  'roi.fromGeometry.centerX': '兜底圆的圆心 X。',
  'roi.fromGeometry.centerY': '兜底圆的圆心 Y。',
  'roi.fromGeometry.radius': '圆半径，必须为正。',
  'roi.fromGeometry.pointsJson': '未接 pointList 时的兜底 [x,y] 序列，3~20000 个点，坐标需有限且在 ±1e8 内。',
  'roi.fromGeometry.expand': '整体外扩（负值收缩）：给后续卡尺搜索留余量，或收紧定位框。',
  'roi.fromDetection.index': '用列表里的第几个检测（0 起），越界返回 found=false。',
  'roi.fromDetection.shape': '矩形用外接框；圆形用拟合圆，没有半径时退化为长边的一半。',
  'roi.fromDetection.expand': '整体外扩（负值收缩），给后续搜索留余量。',
  "roi.transform.maxPoseAngleDeg": "执行器读取该参数，用于调优与追溯。原文：Optional cap on |theta| for a corrupted locator. Finite large angles are still normalized with AnglePeriod before subtraction; 0 keeps that behavior.",
  "roi.transform.minPoseQuality": "执行器读取该参数，用于调优与追溯。原文：When poseQuality is wired, reject a pose below this quality (0..1). No silent fallback to the parameter pose is allowed.",
  "roi.fromDetection.emptyPolicy": "执行器读取该参数，用于调优与追溯。原文：Out-of-range index emits found=false without roi, or fails before downstream caliper/crop nodes.",
};

export const statusNames: Record<string, string> = {
};
