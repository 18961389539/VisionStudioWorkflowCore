// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsCollection: Record<string, Record<string, Record<string, string>>> = {
  'collection.detectionNumbers': {
    'field': {
      'area': '面积',
      'aspectRatio': '宽高比',
      'circularity': '圆度',
      'classId': '类别 ID',
      'confidence': '置信度',
      'height': '高度',
      'index': '索引',
      'perimeter': '周长',
      'width': '宽度',
      'x': 'X 坐标',
      'y': 'Y 坐标',
    },
  },
  'collection.detections.count': {
    'emptyPolicy': {
      'fail': '失败',
      'zero': '计数为零',
    },
  },
  'collection.detections.filter': {
    'emptyPolicy': {
      'empty': '输出空结果',
      'fail': '失败',
    },
  },
  'collection.detections.sort': {
    'sortBy': {
      'area': '面积',
      'circularity': '圆度',
      'classId': '类别 ID',
      'confidence': '置信度',
      'height': '高度',
      'perimeter': '周长',
      'width': '宽度',
      'x': 'X 坐标',
      'y': 'Y 坐标',
    },
    'sortBy2': {
      'area': '面积',
      'circularity': '圆度',
      'classId': '类别 ID',
      'confidence': '置信度',
      'height': '高度',
      'none': '无',
      'perimeter': '周长',
      'width': '宽度',
      'x': 'X 坐标',
      'y': 'Y 坐标',
    },
    'sortBy3': {
      'area': '面积',
      'circularity': '圆度',
      'classId': '类别 ID',
      'confidence': '置信度',
      'height': '高度',
      'none': '无',
      'perimeter': '周长',
      'width': '宽度',
      'x': 'X 坐标',
      'y': 'Y 坐标',
    },
  },
};
