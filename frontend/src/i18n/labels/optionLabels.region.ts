import { maskModeLabels } from './optionLabels.shared';

// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsRegion: Record<string, Record<string, Record<string, string>>> = {
  'region.fromRoi': {
    'roiCoordinateSystem': {
      'imagePixelCenter': '图像像素中心（image-pixel-center-v1）',
      'imagePixelCorner': '图像像素角点（中心 +0.5）',
    },
  },
  'region.markerSplit': {
    'mode': {
      'gradient': '梯度（灰度图）',
      'distanceTransform': '距离变换',
    },
    'seedValidation': {
      'reject': '前景外种子时报错',
      'warn': '警告并继续',
    },
  },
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
      "4": "4 连通",
      "8": "8 连通",
    },
    "sortBy": {
      "none": "原始顺序",
      "area": "按面积",
      "position": "按位置（左上优先）",
      "gray": "按平均灰度（需连接图像）",
    },
    "sortDirection": {
      "asc": "升序",
      "desc": "降序",
    },
  },
  'region.fillHoles': {
    'emptyPolicy': {
      'empty': '输出空结果',
      'fail': '失败',
    },
    'processMode': {
      'union': '合并像素集',
      'perObject': '逐对象处理',
    },
    'fillMode': {
      'all': '全部层级',
      'level': '指定层级及以内',
    },
  },
  'region.filter': {
    'feature': {
      'anisometry': '等效椭圆轴比',
      'area': '面积',
      'aspectRatio': '长宽比',
      'bboxHeight': '外接矩形高度',
      'bboxWidth': '外接矩形宽度',
      'bboxX': '外接矩形 X',
      'bboxY': '外接矩形 Y',
      'centroidX': '重心 X',
      'centroidY': '重心 Y',
      'circularity': '圆度',
      'convexity': '凸度',
      'height': '高度',
      'holeCount': '孔洞数量',
      'meanGray': '灰度均值',
      'orientationDeg': '方向角',
      'perimeter': '周长',
      'rectangularity': '矩形度',
      'regionIndex': '区域编号',
      'width': '宽度',
    },
    'combineMode': {
      'and': 'AND（全部规则）',
      'or': 'OR（任一规则）',
    },
    'sortBy': {
      'none': '不排序（输入顺序）',
      'area': '面积',
      'perimeter': '周长',
      'circularity': '圆度',
      'rectangularity': '矩形度',
      'aspectRatio': '长宽比',
      'convexity': '凸度',
      'centroidX': '重心 X',
      'centroidY': '重心 Y',
      'bboxX': '外接矩形 X',
      'bboxY': '外接矩形 Y',
      'bboxWidth': '外接矩形宽度',
      'bboxHeight': '外接矩形高度',
      'holeCount': '孔洞数量',
      'meanGray': '灰度均值',
      'orientationDeg': '方向角',
      'regionIndex': '区域编号',
      'anisometry': '等效椭圆轴比',
    },
    'sortOrder': {
      'asc': '升序',
      'desc': '降序',
    },
    'measurementUnit': {
      'px': '像素',
      'mm': '毫米',
      'um': '微米',
      'in': '英寸',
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
