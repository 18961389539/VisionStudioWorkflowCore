// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const parameterLabelsGeometry: Record<string, string> = {
  'geometry.distance.metric': '距离度量',
  'geometry.fitFromPoints.operation': '运算',
  'geometry.intersections.index': '交点序号',
  'geometry.intersections.operator': '操作',
  'geometry.intersections.parallelTolerance': '平行角度容差（度）',
  'geometry.intersections.endpointTolerance': '端点容差',
  'geometry.intersections.requireWithinSegments': '要求交点位于线段内',
  'geometry.lineConstruct.offset': '偏置量',
  'geometry.lineConstruct.operation': '构造方式',
  'geometry.lineConstruct.spanScale': '长度倍数',
  'geometry.angle.angleToleranceDeg': '角度容差（度）',
  "geometry.fitFromPoints.robust": "稳健 圆 Fit",
  "geometry.distance.sourceFrame": "Coordinate 坐标帧",
  "geometry.distance.sourceUnit": "Coordinate 单位",
};
