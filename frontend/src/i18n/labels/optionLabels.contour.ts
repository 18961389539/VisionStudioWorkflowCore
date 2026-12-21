import { maskModeLabels } from './optionLabels.shared';

// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsContour: Record<string, Record<string, Record<string, string>>> = {
  'contour.extract': {
    'binarize': {
      'auto': 'Otsu 自动阈值',
      'direct': '非零像素',
      'fixed': '固定阈值',
    },
    'mode': {
      'all': '外轮廓及孔洞',
      'external': '仅外轮廓',
      'holes': '仅孔洞',
    },
  },
  'contour.filter': {
    'hierarchy': {
      'any': '任意',
      'external': '仅外轮廓',
      'holes': '仅孔洞',
    },
  },
  'contour.fromMask': {
    'maskMode': maskModeLabels,
    'approximation': {
      'none': '无',
      'simple': '简化',
    },
    'retrieval': {
      'all': '含孔洞',
      'external': '仅外轮廓',
    },
    'overflowPolicy': {
      'fail': '失败（原子）',
      'keepLargest': '按面积保留最大',
      'decimate': '点数抽稀',
    },
  },
  'contour.matchXld': {
    'operation': {
      'match': '运行时匹配',
      'createModel': '仅创建轮廓模型',
    },
    'polarityMode': {
      'any': '任意极性',
      'positive': '正绕向',
      'negative': '负绕向',
    },
  },
  'contour.merge': {
    'mode': {
      'repair': '断口连接',
      'linear': '共线合并',
      'circular': '共圆合并',
    },
  },
  'contour.properties': {
    'selectBy': {
      'first': '第一个',
      'index': '按索引',
      'largest': '最大面积',
      'last': '最后一个',
      'smallest': '最小面积',
    },
    'metadataPolicy': {
      'report': '报告不一致',
      'reject': '拒绝不一致',
    },
  },
  'contour.toPoints': {
    'resample': {
      'arcLength': '等弧长间隔',
      'everyPoint': '保留全部点',
      'uniform': '按序号均匀抽稀',
    },
  },
};
