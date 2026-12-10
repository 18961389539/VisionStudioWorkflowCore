// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsRoi: Record<string, Record<string, Record<string, string>>> = {
  "roi.fromDetection": {
    "shape": {
      "circle": "圆形（拟合圆）",
      "rectangle": "矩形（外接框）",
    },
    "emptyPolicy": {
      "empty": "选项：Emit empty",
      "fail": "选项：Fail",
    },
  },
  'roi.fromGeometry': {
    'rectangleAnchor': {
      'center': '中心（X/Y 为居中点）',
      'topLeft': '左上角（X/Y 为角点）',
    },
    'shape': {
      'circle': '圆形',
      'polygon': '多边形',
      'rectangle': '矩形',
    },
  },
};
