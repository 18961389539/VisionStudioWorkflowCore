// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsCoordinate: Record<string, Record<string, Record<string, string>>> = {
  'coordinate.distance': {
    'metric': {
      'euclidean': '欧氏距离',
      'manhattan': '曼哈顿距离',
    },
  },
  'coordinate.point': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
    },
  },
  'coordinate.point3D': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
    },
  },
  'coordinate.pose': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
    },
  },
  'coordinate.transformCompose': {
    'order': {
      'innerOuter': '内*外',
      'outerInner': '外*内',
    },
  },
  'coordinate.transformConstant': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
      'px': '像素 (px)',
    },
  },
};
