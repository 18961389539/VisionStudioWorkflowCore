// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsGeometry: Record<string, Record<string, Record<string, string>>> = {
  'geometry.distance': {
    'metric': {
      'euclidean': '欧氏距离',
      'manhattan': '曼哈顿距离',
    },
  },
  'geometry.fitFromPoints': {
    'operation': {
      'circle': '圆（代数拟合）',
      'line': '直线（总体最小二乘）',
    },
  },
  'geometry.intersections': {
    'operator': {
      'circles': '圆与圆',
      'line': '直线与直线',
      'lineCircle': '直线与圆',
      'segments': '线段与线段',
    },
  },
  'geometry.lineConstruct': {
    'operation': {
      'bisector': '角平分线',
      'midline': '中线',
      'parallel': '平行偏置',
      'perpendicular': '过点作垂线',
      'tangent': '过点作切线',
    },
  },
};
