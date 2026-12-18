import { maskModeLabels } from './optionLabels.shared';

// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsRegion: Record<string, Record<string, Record<string, string>>> = {
  'region.boolean': {
    'operation': {
      'difference': 'A 减去 B',
      'intersection': '交集',
      'union': '并集',
      'xor': '对称差集',
    },
  },
  'region.boundary': {
    'boundaryMode': {
      'inner': '内侧',
      'outer': '外侧',
    },
  },
  "region.connectedComponents": {
    "emptyPolicy": {
      "empty": "输出空结果",
      "fail": "失败",
    },
    "connectivity": {
      "4": "选项：4-connected",
      "8": "选项：8-connected",
    },
  },
  'region.fillHoles': {
    'emptyPolicy': {
      'empty': '输出空结果',
      'fail': '失败',
    },
  },
  'region.filter': {
    'feature': {
      'anisometry': '等效椭圆轴比',
      'area': '面积',
      'circularity': '圆度',
      'height': '高度',
      'rectangularity': '矩形度',
      'width': '宽度',
    },
  },
  'region.fromMask': {
    'maskMode': maskModeLabels,
    'overflowPolicy': {
      'fail': '失败（原子）',
      'keepLargest': '按面积保留最大',
    },
  },
  'region.fromRange': {
    'emptyPolicy': {
      'empty': '输出空结果',
      'fail': '失败',
    },
    'mode': {
      'color': '颜色',
      'gray': '灰度',
    },
    'space': {
      'hsv': 'HSV（角度、0–1、0–1）',
      'lab': 'CIELAB（D65 白点）',
      'rgb': 'sRGB（归一化 0–1）',
    },
  },
  'region.morphology': {
    'emptyPolicy': {
      'empty': '输出空结果',
      'fail': '失败',
    },
    'operation': {
      'close': '闭运算',
      'dilate': '膨胀',
      'erode': '腐蚀',
      'open': '开运算',
    },
  },
  "region.properties": {
    "selectBy": {
      "index": "索引",
      "largest": "最大面积",
    },
    "emptyPolicy": {
      "empty": "选项：Emit empty",
      "fail": "选项：Fail",
    },
  },
  "region.toDetections": {
    "emptyPolicy": {
      "empty": "输出空结果",
      "fail": "失败",
    },
    "sortBy": {
      "area": "面积",
      "x": "X 坐标",
      "y": "Y 坐标",
    },
    "truncationPolicy": {
      "truncate": "选项：Truncate",
      "fail": "选项：Fail",
    },
  },
};
