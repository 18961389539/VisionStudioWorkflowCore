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
];
