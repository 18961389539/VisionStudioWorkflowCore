// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsDefect: Record<string, Record<string, Record<string, string>>> = {
  'defect.cluster': {
    'limitPolicy': {
      'fail': '失败',
      'split': '拆分超大簇',
    },
  },
  "defect.dataset": {
    "conflictPolicy": {
      "overwrite": "覆盖",
      "skip": "跳过",
      "suffix": "追加序号（不覆盖）",
    },
    "format": {
      "jpg": "JPEG（更小，有损）",
      "png": "PNG（无损，推荐）",
    },
    "quotaPolicy": {
      "reject": "整次拒绝",
      "stop": "停止导出并保留已保存样本",
    },
    "cropPolicy": {
      "clamp": "裁剪到图像内",
      "skip-clipped": "跳过越界缺陷",
    },
    "samplingStrategy": {
      "detection-order": "选项：Detection order",
      "class-stratified": "选项：Round-robin class strata",
      "severity": "Largest 面积 first",
    },
  },
  'defect.filter': {
    'maxCountStrategy': {
      'area': '按面积最大',
      'class-priority': '类别优先再按面积',
      'confidence': '置信度优先再按面积',
    },
  },
  'defect.edgeDefect': {
    'polarity': {
      'both': '两侧（崩边与毛刺）',
      'excess': '材料多出（毛刺）',
      'short': '材料缺失（崩边）',
    },
  },
  "defect.geometry": {
    "angleMode": {
      "length-weighted": "按长度加权（忽略碎点）",
      "mean": "细长缺陷简单平均",
    },
    "pairingMode": {
      "positional": "列表位置 + 偏移",
      "detection-index": "检测 Index → 轮廓位置",
      "source-index": "检测 SourceIndex → 轮廓位置",
    },
    "selectionStrategy": {
      "first": "选项：First N detections",
      "largest-area": "Largest 面积 N",
    },
  },
  'defect.heatmap': {
    'colormap': {
      'gray': '灰度',
      'heat': '蓝→红热力',
    },
    'duplicateIndexPolicy': {
      'report': '报告并保留首条',
      'reject': '拒绝重复索引',
    },
  },
  'defect.referenceCompare': {
    'compensation': {
      'gainoffset': '增益 + 偏移',
      'none': '无',
      'offset': '仅偏移',
    },
    'polarity': {
      'both': '亮暗缺陷',
      'bright': '亮缺陷',
      'dark': '暗缺陷',
    },
  },
  'defect.trend': {
    'negativePolicy': {
      'reject': '拒绝负值计数',
      'allow': '允许（通用数值序列）',
    },
  },
};
