import type { NodeCatalogItem, PortDescriptor } from '../domain/types';
import { portsCompatible } from '../domain/validation';
import { pinyinInitials } from '../domain/pinyinSearch';
import { installedNodeName, sourceDisplayName } from '../i18n/catalog';
import { TASK_SCENES, type TaskScene } from '../i18n/labels/taskScenes';
export type { TaskScene };

export type NodeCategory = 'acquisition' | 'preprocess' | 'feature' | 'measurement' | 'geometry' | 'calibration' | 'coordinate' | 'flow' | 'device' | 'robot' | 'script' | 'plugin';
export type PortRecommendation = { dataType: string; direction: 'source' | 'target' };
// 12 个类别各占一色（2026-12-11 P2）：此前 measurement=geometry、calibration=coordinate、
// device=robot 三对同色且在工具箱里相邻分组，颜色编码扫视时失效。
const categories: Record<NodeCategory, { order: number; color: string }> = {
  acquisition: { order: 0, color: '#52a9dc' }, preprocess: { order: 1, color: '#54b6ad' },
  feature: { order: 2, color: '#7896e8' }, measurement: { order: 3, color: '#c49a54' },
  geometry: { order: 4, color: '#c46f8b' }, calibration: { order: 5, color: '#b48ad7' },
  coordinate: { order: 6, color: '#79a85c' }, flow: { order: 7, color: '#9e8cde' },
  device: { order: 8, color: '#cd8d73' }, robot: { order: 9, color: '#b06aa5' },
  script: { order: 10, color: '#c9a86a' }, plugin: { order: 11, color: '#8e9baa' }
};
export function nodeCategory(type: string): NodeCategory {
  const normalized = type.trim().toLowerCase();
  if (['image.acquire', 'image.synthetic', 'camera.syncCapture', 'frameset.image'].includes(normalized)) return 'acquisition';
  if (['jlvision.worldplanedirect', 'jlvision.worldplanemap', 'jlvision.worldplaneapply', 'jlvision.worldplanecontour'].includes(normalized)) return 'calibration';
  if (['jlvision.geometry', 'jlvision.hommat', 'jlvision.matrixop'].includes(normalized)) return 'geometry';
  if (['jlvision.measure1d', 'jlvision.contourfeature', 'jlvision.regionfeature'].includes(normalized)) return 'measurement';
  if (['jlvision.imageop', 'jlvision.imagegen', 'jlvision.threshold', 'jlvision.restoration', 'jlvision.surface'].includes(normalized)) return 'preprocess';
  if (normalized.startsWith('jlvision.')) return 'feature';
  if (normalized.startsWith('defect.')) return 'measurement';
  const prefix = normalized.split('.')[0];
  return ({ image: 'preprocess', color: 'preprocess', feature: 'feature', measure: 'measurement', geometry: 'geometry',
    calibration: 'calibration', coordinate: 'coordinate', flow: 'flow', device: 'device', robot: 'robot', script: 'script',
    match: 'feature', value: 'flow', logic: 'flow', output: 'device', http: 'device',
    recognition: 'feature', text: 'feature', ai: 'feature', inference: 'feature', contour: 'feature', region: 'feature', roi: 'measurement', collection: 'flow' } as Record<string, NodeCategory>)[prefix] ?? 'plugin';
}
export function nodePresentation(type: string) {
  const category = nodeCategory(type);
  return { category, ...categories[category] };
}
/**
 * Collects the search keywords of one node type. Aliases are query input and are never
 * rendered: Chinese keywords serve Chinese queries and pinyin initials, the English
 * keywords (where present) serve English queries, and both stay active in either
 * language. The i18n coverage guard reads any line carrying Chinese as missing copy, so
 * these bilingual data rows are marked with `text(...)`.
 */
const text = (...keywords: string[]) => keywords;
const aliases: Record<string, string[]> = {
  'image.acquire': text('相机', '拍照', '取图', 'camera', 'capture'), 'image.synthetic': text('测试图', '模拟图', 'synthetic'),
  'image.filter': text('图像滤波', '高斯滤波', '中值滤波', '双边滤波', '保边降噪', 'gaussian', 'median', 'bilateral', 'blur'),
  'image.morphology': text('形态学', '开运算', '闭运算', '顶帽', '底帽', '形态学梯度', '去亮点', '去亮斑', '去毛刺', '去除亮点', '去小亮点', '补窄缝', '填窄缝', '补缝', '窄缝', '连接窄缝', '提取细小亮缺陷', '细小亮缺陷', '亮缺陷', '提取细小暗缺陷', '细小暗缺陷', '暗缺陷', 'white top hat', 'black bottom hat', 'morphology', 'opening', 'closing'),
  'region.fillHoles': text('区域填孔', '填孔', '补孔', '填充小孔', '填封闭小孔', '只填封闭小孔', '封闭小孔', '孔洞填充', 'fill holes'),
  'text.validate': text('文本校验', '字符串校验', '正则', 'OCR 校验', 'barcode validation'),
  'image.threshold': text('二值化', '阈值', '分割', '固定阈值', '自适应阈值', 'otsu', 'binarize', 'binary', 'threshold'),
  'image.channel': text('灰度', '灰度转换', '通道提取', 'channel', 'grayscale'),
  'region.fromRange': text('灰度范围', '颜色范围', '区域范围分割', '阈值区域', '颜色分割', 'range segmentation'),
  'measure.blobs': text('斑点', '连通域', '最大斑点', 'blob', 'largest blob'),
  'feature.edge': text('边缘', '找边', 'canny'), 'feature.circle': text('找圆', '圆检测', 'circle'),
  'feature.line': text('找线', '直线', 'line'), 'measure.blob': text('斑点', '连通域', 'blob'),
  'measure.contourThickness': text('壁厚', '最薄', '凹陷', 'thickness', 'wall'),
  'measure.caliper': text('卡尺', 'caliper'), 'measure.caliperWidth': text('卡尺', '测宽', '线宽', '槽宽', '间隙', 'width', 'gap'), 'geometry.distance': text('测距', '距离', 'distance'),
  'flow.if': text('条件', '分支', 'if'), 'flow.parallel': text('并行', 'parallel'),
  'flow.join': text('汇合', '合并', 'join'), 'flow.result': text('判定', '结果', 'ok', 'ng'),
  'device.readTag': text('plc', '读取', 'read'), 'device.writeTag': text('plc', '写入', 'write'),
  'camera.syncCapture': text('多相机', '同步', 'sync'), 'calibration.planar': text('标定', 'calibrate'),
  'color.classify': text('颜色', '色彩', '聚类', '分类', 'color', 'kmeans'),
  'image.denoise': text('降噪', '去噪', 'denoise', 'nlm'),
  'image.stitch': text('拼接', '全景', 'stitch', 'panorama'),
  'recognition.aruco': text('aruco', '标记', '定位标记', 'apriltag'),
  'contour.convexity': text('凸度', '凸性', '实心度', 'solidity'),
  'contour.toPoints': text('轮廓转点列', '轮廓转点集', '边界采样'),
  'contour.matchXld': text('轮廓匹配', 'xld 匹配', '轮廓定位'),
  'contour.merge': text('轮廓合并', '断口连接', '断裂轮廓修复', '共线轮廓合并', '共圆轮廓合并', 'contour merge', 'collinear', 'cocircular'),
  'coordinate.transformAffine': text('仿射坐标', '仿射矩阵', 'affine transform'),
  'feature.superpixel': text('超像素', 'slic', 'seeds'),
  'geometry.lineConstruct': text('两点画线', '两点构线', '生成直线'),
  'measure.arcFit': text('圆弧拟合', '拟合圆弧', 'arc fit'),
  'measure.curvature': text('曲率', '轮廓弯曲', 'curvature'),
  'measure.contourDistance': text('轮廓间距', '轮廓测距', '豪斯多夫距离', 'hausdorff'),
  'tolerance.drf': text('基准交点', '基准框架', 'datum reference frame'),
  'measure.mzCircle': text('最小区域圆度', '最小区域法', 'minimum zone circle'),
  'measure.profileFilter': text('轮廓滤波', '波纹度滤波', '高斯轮廓滤波'),
  'measure.roughness': text('粗糙度', 'ra rq rz', 'roughness'),
  'measure.gear': text('齿轮测量', '直齿轮', '节圆直径', 'spur gear'),
  'measure.thread': text('螺距', '估算中径', '螺纹中径', '牙型角', 'thread measurement'),
  'tolerance.stackup': text('公差叠加', '尺寸链', 'rss', 'tolerance stack-up'),
  'image.channelMix': text('通道混合', '通道加权', 'rgb 加权'),
  'image.clahe': text('局部直方图均衡', '局部对比度增强', 'clahe'),
  'image.depthScale': text('位深转换', '16 位转 8 位', 'depth scale'),
  'image.qualityMetrics': text('图像质量', '清晰度检测', '模糊检测', 'image quality'),
  'image.polarUnwrap': text('极坐标展开', '环形展开', '圆环展开', 'polar unwrap'),
  'image.whiteBalance': text('色温校正', '白平衡', 'white balance'),
  'region.fromContour': text('轮廓转区域', '轮廓栅格化', '轮廓填充'),
  'region.toMask': text('区域转掩膜', '区域转掩码', '生成蒙版'),
  'region.fromMask': text('掩膜转区域', '概率图转区域'),
  'contour.fromMask': text('掩膜转轮廓', '概率图转轮廓'),
  'roi.fromDetection': text('检测框转 roi', '目标框转选区', '目标裁剪区域'),
  'roi.fromGeometry': text('几何转 roi', '图形转选区', '几何生成选区'),
  'jlvision.dxfImport': text('dxf 导入', '导入轮廓', 'cad 轮廓', 'dxf import'),
  'jlvision.dxfExport': text('dxf 导出', '导出轮廓', 'dxf export'),
  'jlvision.imageGen': text('生成图像', '生成灰度斜坡', '造图', '合成图像', 'generate image', 'gray ramp'),
  'jlvision.regionGen': text('生成区域', '画矩形区域', '生成圆区域', 'generate region', 'gen rectangle'),
  'jlvision.contourGen': text('生成轮廓', '画圆轮廓', '生成矩形轮廓', 'generate contour', 'gen circle'),
  'jlvision.worldPlaneDirect': text('标定平面', '平面映射', '图像映射到平面', 'world plane', 'plane map'),
  'jlvision.worldPlaneMap': text('映射表', '生成映射表', '映射图', 'plane map', 'generate map'),
  'jlvision.worldPlaneApply': text('应用映射表', '应用映射', '映射引用', 'apply plane map'),
  'jlvision.worldPlaneContour': text('轮廓投影', '平面投影', '轮廓映射', 'contour projection'),
  'script.csharp': text('脚本', 'script', 'c#', '代码', 'code')
};
const mergedLegacyTypes = new Set([
  'image.blur.gaussian', 'image.blur.median', 'image.bilateral', 'image.topHat', 'image.bottomHat', 'image.morphGradient',
  'text.match', 'text.regex',
  'image.threshold.adaptive', 'image.threshold.otsu', 'image.grayscale',
  'region.fromThreshold', 'region.fromColorRange', 'measure.blob',
  'contour.repair', 'contour.mergeLinear', 'contour.mergeCircular', 'jlvision.dxf', 'jlvision.worldPlane'
]);
/**
 * 万能算子节点（几十种算子共用一个节点，operator 下拉切换）。它们是原生算子全集入口，
 * 大量算子与标准 image.* / region.* / contour.* 节点重复（重复项在下拉里标 "prefer X"），
 * 因此搜索/浏览降权，让标准入口排在前面。按职责拆分的 jlvision.* 节点（dxf/worldPlane/
 * segmentation/restoration 等）不算万能节点，不降权。与后端 JlVisionPreferredEntries 同步维护。
 */
const multiOperatorTypes = new Set([
  'jlvision.imageOp', 'jlvision.regionOp', 'jlvision.regionFeature', 'jlvision.contourOp', 'jlvision.contourFeature',
  'jlvision.threshold', 'jlvision.geometry', 'jlvision.matrixOp', 'jlvision.homMat', 'jlvision.measure1d'
]);
export function isMultiOperatorEntry(type: string): boolean {
  return multiOperatorTypes.has(type.trim());
}
export function matchTaskScenes(query: string): TaskScene[] {
  const keyword = query.trim().toLowerCase();
  if (keyword.length < 2) return [];
  return TASK_SCENES.filter((scene) => scene.keywords.some((word) => keyword.includes(word) || word.includes(keyword)));
}
function namedScore(value: string | undefined, keyword: string, exact: number, starts: number, includes: number): number {
  const name = value?.trim().toLowerCase();
  if (!name) return 0;
  if (name === keyword) return exact;
  if (name.startsWith(keyword)) return starts;
  return name.includes(keyword) ? includes : 0;
}

function score(item: NodeCatalogItem, keyword: string): number {
  const name = item.displayName.toLowerCase();
  const type = item.type.toLowerCase();
  const initials = pinyinInitials(item.displayName);
  const source = sourceDisplayName(item.type);
  const localized = installedNodeName(item.type);
  if (name === keyword) return 100;
  if (name.startsWith(keyword)) return 90;
  const alternate = localized && localized.toLowerCase() !== name ? namedScore(localized, keyword, 94, 87, 78) : 0;
  if (alternate) return alternate;
  if (initials === keyword) return 88;
  if (initials.startsWith(keyword)) return 85;
  const english = source && source.toLowerCase() !== name ? namedScore(source, keyword, 93, 84, 52) : 0;
  if (english >= 84) return english;
  if (name.includes(keyword)) return 80;
  if (initials.includes(keyword)) return 76;
  if ((aliases[item.type] ?? []).some((alias) => alias === keyword)) return 70;
  if ((aliases[item.type] ?? []).some((alias) => pinyinInitials(alias) === keyword)) return 68;
  if ((aliases[item.type] ?? []).some((alias) => pinyinInitials(alias).startsWith(keyword))) return 64;
  if ((aliases[item.type] ?? []).some((alias) => alias.includes(keyword))) return 60;
  if ((aliases[item.type] ?? []).some((alias) => pinyinInitials(alias).includes(keyword))) return 58;
  if (type === keyword) return 55;
  if (english) return english;
  if (type.includes(keyword)) return 50;
  if (item.category.toLowerCase().includes(keyword)) return 30;
  return (item.description ?? '').toLowerCase().includes(keyword) ? 20 : 0;
}
export function searchTools(catalog: NodeCatalogItem[], query: string): NodeCatalogItem[] {
  const keyword = query.trim().toLowerCase();
  const scenes = matchTaskScenes(query);
  return catalog.map((item, index) => {
    const base = keyword ? score(item, keyword) : 1;
    // 万能算子节点降权 0.2：重复算子的搜索词优先命中标准入口（"高斯滤波"→image.filter 而不是
    // jlvision.imageOp），无关键词浏览时也排在同类别标准节点之后。
    const demoted = multiOperatorTypes.has(item.type) ? base * 0.8 : base;
    // 任务词（取图/定位/测量/判定）不是节点名：优先给出该任务常用节点，但仍排在精确名称之后。
    const sceneRank = keyword ? scenes.findIndex((scene) => scene.preferredTypes.includes(item.type)) : -1;
    const boosted = sceneRank >= 0 ? Math.max(demoted, 46 - sceneRank * 4) : demoted;
    return { item, index, score: boosted };
  })
    .filter((entry) => entry.score > 0 && !mergedLegacyTypes.has(entry.item.type))
    .sort((a, b) => b.score - a.score || nodePresentation(a.item.type).order - nodePresentation(b.item.type).order || a.index - b.index)
    .map((entry) => entry.item);
}
export function compatiblePorts(item: NodeCatalogItem, connection: PortRecommendation): PortDescriptor[] {
  const ports = connection.direction === 'source' ? item.inputs : item.outputs;  // Control ports must never be suggested for an Any data port.
  return ports.filter((port) => (port.dataType === 'Control') === (connection.dataType === 'Control') &&
    (connection.direction === 'source' ? portsCompatible(connection.dataType, port.dataType) : portsCompatible(port.dataType, connection.dataType)));
}
