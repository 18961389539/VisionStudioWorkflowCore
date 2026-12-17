/**
 * 常用节点的任务级说明（2026-12-10）。
 *
 * 目录里的 description 回答"这个节点是什么"，这里回答新用户真正会问的：
 * 适合做什么、需要什么输入、常和谁搭配、做完下一步放什么。
 * 放在 i18n/labels 下：属于本地化教学内容，由节点维护者与词表一起更新。
 */

export type Bilingual = { zh: string; en: string };

export type NodeUsage = {
  purpose: Bilingual;
  inputs: Bilingual;
  /** 常搭配的节点类型（显示名由调用方按当前目录本地化）。 */
  pairs: string[];
  next: Bilingual;
};

const USAGE: Record<string, NodeUsage> = {
  'image.synthetic': {
    purpose: { zh: '不接相机时生成测试图，用来跑通流程。', en: 'Generate a test image without a camera to get a workflow running.' },
    inputs: { zh: '无输入；参数控制尺寸和图形。', en: 'No input; parameters control size and shapes.' },
    pairs: ['image.threshold', 'image.filter'],
    next: { zh: '接阈值或滤波节点，把图像变成可测量的结果。', en: 'Add a threshold or filter node to turn the image into a measurable result.' },
  },
  'image.acquire': {
    purpose: { zh: '从已注册相机取一帧图像。', en: 'Acquire one frame from a registered camera.' },
    inputs: { zh: '需要先注册并连通相机；不需要图像输入。', en: 'A registered and connected camera; no image input.' },
    pairs: ['image.threshold', 'match.shape'],
    next: { zh: '接预处理或定位节点；相机未连通时先看设备状态。', en: 'Add preprocessing or locating; check device state if the camera is offline.' },
  },
  'image.threshold': {
    purpose: { zh: '按灰度把图像分成前景和背景。', en: 'Split an image into foreground and background by gray level.' },
    inputs: { zh: '需要 image 输入；阈值过低会只剩背景。', en: 'Requires an image input; too low a threshold leaves only background.' },
    pairs: ['measure.blobs', 'image.morphology'],
    next: { zh: '接斑点测量或形态学，再把数量/面积交给判定。', en: 'Add blob measurement or morphology, then pass counts/areas to a decision.' },
  },
  'image.filter': {
    purpose: { zh: '降噪或增强，让后续阈值/边缘更稳定。', en: 'Denoise or enhance so thresholding/edges are more stable.' },
    inputs: { zh: '需要 image 输入；核越大越慢。', en: 'Requires an image input; larger kernels are slower.' },
    pairs: ['image.threshold', 'feature.edge'],
    next: { zh: '接阈值或找边；先确认滤波没有抹掉目标。', en: 'Add threshold or edge detection; verify the target is not blurred away.' },
  },
  'image.morphology': {
    purpose: { zh: '去亮点用开运算、补窄缝用闭运算、提细小亮/暗缺陷用白顶帽/黑底帽。', en: 'Open removes bright specks, close bridges narrow gaps, and white/black top-hat extract small bright/dark defects.' },
    inputs: { zh: '通常接在阈值之后；二值清理或灰度特征都可用，顶帽/底帽/梯度要求 8 位输入。', en: 'Usually after thresholding; supports binary cleanup and gray features. Top-hat/bottom-hat/gradient require 8-bit input.' },
    pairs: ['measure.blobs', 'region.connectedComponents', 'region.fillHoles'],
    next: { zh: '只填封闭小孔且不连接相邻工件时改用区域填孔；否则接斑点/连通域统计再判定。', en: 'Use region.fillHoles when only enclosed holes should be filled; otherwise add blob/component statistics and decide on count or area.' },
  },
  'region.fillHoles': {
    purpose: { zh: '只填封闭小孔，不连接相邻工件。', en: 'Fill enclosed small holes without joining nearby parts.' },
    inputs: { zh: '需要区域输入；不要靠加大闭运算核来替代填孔。', en: 'Requires a region input; use it instead of growing a close kernel.' },
    pairs: ['region.connectedComponents', 'measure.blobs'],
    next: { zh: '接区域属性或斑点统计，再判定孔洞数量或面积。', en: 'Add region properties or blob statistics, then decide hole count or area.' },
  },
  'measure.blobs': {
    purpose: { zh: '统计连通域数量、面积和位置，适合计数和最大目标。', en: 'Count components and report area/position; good for counting or the largest target.' },
    inputs: { zh: '需要二值或分割后的 image 输入。', en: 'Requires a binary or segmented image input.' },
    pairs: ['image.threshold', 'value.range', 'flow.result'],
    next: { zh: '接范围判定或结果节点，把 count/area 变成 OK/NG。', en: 'Add a range check or result node to turn count/area into OK/NG.' },
  },
  'feature.edge': {
    purpose: { zh: '在图像中找边缘点或边缘线。', en: 'Find edge points or lines in an image.' },
    inputs: { zh: '需要 image 输入；低对比度图像会不稳定。', en: 'Requires an image input; low-contrast images are unstable.' },
    pairs: ['geometry.lineConstruct', 'measure.caliper'],
    next: { zh: '接几何构造或卡尺测量，再判定尺寸。', en: 'Add geometry construction or caliper measurement, then judge the size.' },
  },
  'feature.circle': {
    purpose: { zh: '在图像中找圆并输出圆心/半径。', en: 'Find a circle and output center/radius.' },
    inputs: { zh: '需要 image 输入；圆被遮挡时可能找不到。', en: 'Requires an image input; occluded circles may not be found.' },
    pairs: ['measure.caliperCircle', 'geometry.distance'],
    next: { zh: '接圆卡尺或距离测量，再判定半径/同心度。', en: 'Add circle caliper or distance measurement, then judge radius/concentricity.' },
  },
  'match.shape': {
    purpose: { zh: '用模板在图中定位目标，输出位姿。', en: 'Locate a target with a template and output its pose.' },
    inputs: { zh: '需要 image 输入；首次使用先训练模板。', en: 'Requires an image input; train a template first.' },
    pairs: ['roi.transform', 'measure.caliper'],
    next: { zh: '接 ROI 变换或测量节点，用定位结果修正测量区域。', en: 'Add ROI transform or measurement to correct the region from the pose.' },
  },
  'measure.caliper': {
    purpose: { zh: '沿搜索线找边缘对，测宽度或间距。', en: 'Find edge pairs along a search line to measure width or gap.' },
    inputs: { zh: '需要 image 输入；搜索线要跨过目标边缘。', en: 'Requires an image input; the search line must cross the target edges.' },
    pairs: ['value.range', 'flow.result'],
    next: { zh: '接范围判定，把宽度/间距变成 OK/NG。', en: 'Add a range check to turn width/gap into OK/NG.' },
  },
  'flow.if': {
    purpose: { zh: '按条件把流程分成两条路径。', en: 'Split the flow into two paths by a condition.' },
    inputs: { zh: '需要控制输入和一个可比较的值。', en: 'Requires a control input and a comparable value.' },
    pairs: ['flow.join', 'flow.result'],
    next: { zh: '两条路径最后用汇合节点收口，再给结果。', en: 'Merge both paths with a join node, then produce a result.' },
  },
  'flow.result': {
    purpose: { zh: '把布尔/判定结果作为流程输出。', en: 'Emit the boolean/disposition as the workflow result.' },
    inputs: { zh: '需要 pass 输入；没有判定时只表示执行成功。', en: 'Requires a pass input; without a decision it only means execution succeeded.' },
    pairs: ['value.range', 'device.writeVisionResult'],
    next: { zh: '接结果写回或保存节点，交给 PLC/追溯。', en: 'Add result write-back or save nodes for PLC/traceability.' },
  },
  'value.range': {
    purpose: { zh: '判断一个数值是否在允许范围内。', en: 'Check whether a value is within an allowed range.' },
    inputs: { zh: '需要一个数值输入；上下限要按工艺设定。', en: 'Requires a numeric input; set limits from the process spec.' },
    pairs: ['flow.result', 'device.writeTag'],
    next: { zh: '接结果节点或写回 PLC。', en: 'Add a result node or write back to the PLC.' },
  },
  'device.writeTag': {
    purpose: { zh: '把值写入 PLC 标签/寄存器。', en: 'Write a value to a PLC tag/register.' },
    inputs: { zh: '需要已注册设备和一个要写入的值；执行时会操作硬件。', en: 'Requires a registered device and a value; operates hardware when run.' },
    pairs: ['value.range', 'flow.result'],
    next: { zh: '接结果节点；先用仿真设备核对地址和数据类型。', en: 'Add a result node; verify address and data type with a simulated device first.' },
  },
  'device.writeVisionResult': {
    purpose: { zh: '把 OK/NG 和坐标写给 PLC，是最常见的产线回写。', en: 'Write OK/NG and coordinates to a PLC; the most common line write-back.' },
    inputs: { zh: '需要已注册设备，以及 pass/坐标输入。', en: 'Requires a registered device plus pass/coordinate inputs.' },
    pairs: ['flow.result', 'device.readTag'],
    next: { zh: '先用仿真设备验证握手时序，再接真实产线。', en: 'Validate handshake timing with a simulated device before the real line.' },
  },
  'output.saveImage': {
    purpose: { zh: '把当前图像保存到指定位置，用于留证/追溯。', en: 'Save the current image for evidence/traceability.' },
    inputs: { zh: '需要 image 输入；确认磁盘空间和路径权限。', en: 'Requires an image input; check disk space and path permissions.' },
    pairs: ['flow.result', 'output.exportResult'],
    next: { zh: '接导出记录或结果节点，形成留证链。', en: 'Add record export or a result node to complete the evidence chain.' },
  },
  'calibration.planar': {
    purpose: { zh: '建立像素坐标到工件坐标的平面变换。', en: 'Build a planar transform from pixel to workpiece coordinates.' },
    inputs: { zh: '需要标定板图像和已知物理尺寸。', en: 'Requires calibration-board images and known physical dimensions.' },
    pairs: ['coordinate.transformAffine', 'measure.caliper'],
    next: { zh: '接坐标变换或测量节点，把像素结果换算成毫米。', en: 'Add a coordinate transform or measurement to convert pixels to millimetres.' },
  },
};

export function nodeUsage(type: string): NodeUsage | undefined {
  return USAGE[type.toLowerCase()];
}
