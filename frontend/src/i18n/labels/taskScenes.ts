/**
 * 工具箱任务场景（2026-12-10）：任务词 → 常用节点与提示。
 * 放在 i18n/labels 下，由节点维护者与界面词表一起更新。
 */
export type TaskScene = {
  key: string;
  labelZh: string;
  labelEn: string;
  hintZh: string;
  hintEn: string;
  keywords: string[];
  /** 该任务的常用节点：只影响排序与提示，不隐藏其他节点。 */
  preferredTypes: string[];
};

export const TASK_SCENES: TaskScene[] = [
  {
    key: 'acquire', labelZh: '取图', labelEn: 'Acquire',
    hintZh: '先拿到图像：相机、合成图或帧组；后续节点都需要 image 输入。',
    hintEn: 'Get an image first: camera, synthetic image or frame set; downstream nodes need an image input.',
    keywords: ['取图', '拍照', '采集', '相机', 'acquire', 'camera', 'capture'],
    preferredTypes: ['image.acquire', 'image.synthetic', 'camera.syncCapture', 'frameset.image'],
  },
  {
    key: 'locate', labelZh: '定位', labelEn: 'Locate',
    hintZh: '在图像里找边、找圆、找线或模板；通常先取图，再把结果交给测量。',
    hintEn: 'Find edges, circles, lines or a template; usually follows an image and feeds a measurement.',
    keywords: ['定位', '找边', '找圆', '找线', '匹配', 'locate', 'edge', 'circle', 'line', 'match'],
    preferredTypes: ['feature.edge', 'feature.circle', 'feature.line', 'match.shape', 'match.template'],
  },
  {
    key: 'measure', labelZh: '测量', labelEn: 'Measure',
    hintZh: '卡尺、斑点、距离和几何量；需要上游图像或定位结果。',
    hintEn: 'Caliper, blobs, distance and geometry; requires an upstream image or located result.',
    keywords: ['测量', '测宽', '测距', '卡尺', '壁厚', '斑点', 'measure', 'caliper', 'width', 'distance'],
    preferredTypes: ['measure.blobs', 'measure.caliper', 'measure.caliperWidth', 'geometry.distance', 'measure.contourThickness'],
  },
  {
    key: 'judge', labelZh: '判定', labelEn: 'Judge',
    hintZh: '把测量值变成 OK/NG：范围、条件分支或最终结果节点。',
    hintEn: 'Turn measurements into OK/NG: range, branches or the final result node.',
    keywords: ['判定', '判断', '公差', '范围', 'judge', 'tolerance', 'range', 'result'],
    preferredTypes: ['value.range', 'flow.if', 'flow.result', 'text.validate'],
  },
  {
    key: 'output', labelZh: '输出 / 写回', labelEn: 'Output',
    hintZh: '把结果写给 PLC、保存图像或导出记录；执行时可能操作现场设备。',
    hintEn: 'Write the result to a PLC, save images or export records; may operate hardware when run.',
    keywords: ['写回', '输出', '保存', 'plc', 'output', 'write', 'save'],
    preferredTypes: ['device.writeTag', 'device.writeVisionResult', 'output.saveImage', 'output.exportResult'],
  },
  {
    key: 'morphology-open', labelZh: '去亮点 / 去毛刺', labelEn: 'Remove bright specks / burrs',
    hintZh: '推荐形态学「开运算」：先腐蚀后膨胀，去掉比结构元素细的亮线、亮点和毛刺；添加节点时会自动选好开运算。',
    hintEn: 'Morphology Open is recommended: erode then dilate removes thin bright lines, specks and burrs; the added node starts with Open selected.',
    keywords: ['去亮点', '去亮斑', '去毛刺', '去除亮点', '去小亮点', '开运算', 'opening'],
    preferredTypes: ['image.morphology'],
  },
  {
    key: 'morphology-close', labelZh: '补窄缝 / 连接窄缺口', labelEn: 'Bridge narrow gaps',
    hintZh: '推荐形态学「闭运算」：先膨胀后腐蚀，连接比结构元素窄的缝隙；添加节点时会自动选好闭运算。若只想填封闭小孔、不连接相邻工件，请用「区域填孔（region.fillHoles）」。',
    hintEn: 'Morphology Close is recommended: dilate then erode bridges gaps narrower than the kernel; the added node starts with Close selected. To fill only enclosed holes without joining nearby parts, use region.fillHoles.',
    keywords: ['补窄缝', '填窄缝', '补缝', '窄缝', '连接窄缝', '连接缺口', '闭运算', 'closing'],
    preferredTypes: ['image.morphology', 'region.fillHoles'],
  },
  {
    key: 'morphology-bright-defect', labelZh: '提取细小亮缺陷', labelEn: 'Extract small bright defects',
    hintZh: '推荐形态学「白顶帽」：原图减开运算，只保留比结构元素小的亮特征；需要 8 位输入，添加节点时会自动选好白顶帽。',
    hintEn: 'Morphology White Top-Hat is recommended: original minus opening keeps bright features smaller than the kernel; requires 8-bit input and is preselected when the node is added.',
    keywords: ['提取细小亮缺陷', '细小亮缺陷', '亮缺陷', '亮瑕疵', '白顶帽', 'top hat'],
    preferredTypes: ['image.morphology'],
  },
  {
    key: 'morphology-dark-defect', labelZh: '提取细小暗缺陷', labelEn: 'Extract small dark defects',
    hintZh: '推荐形态学「黑底帽」：闭运算减原图，只保留比结构元素小的暗特征；需要 8 位输入，添加节点时会自动选好黑底帽。',
    hintEn: 'Morphology Black Bottom-Hat is recommended: closing minus original keeps dark features smaller than the kernel; requires 8-bit input and is preselected when the node is added.',
    keywords: ['提取细小暗缺陷', '细小暗缺陷', '暗缺陷', '暗瑕疵', '黑底帽', 'bottom hat'],
    preferredTypes: ['image.morphology'],
  },
  {
    key: 'fill-holes', labelZh: '只填封闭小孔', labelEn: 'Fill enclosed small holes',
    hintZh: '推荐「区域填孔（region.fillHoles）」：只填封闭小孔、不连接相邻工件。不要靠不断加大闭运算的核，否则相邻工件会被连在一起。',
    hintEn: 'Use region.fillHoles: it fills enclosed small holes without joining nearby parts. Do not grow the close kernel, or adjacent parts will be merged.',
    keywords: ['填封闭小孔', '只填封闭小孔', '填孔', '补孔', '填充小孔', '封闭小孔', '孔洞填充'],
    preferredTypes: ['region.fillHoles'],
  },
];
