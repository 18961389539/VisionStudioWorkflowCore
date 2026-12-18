// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsTolerance: Record<string, Record<string, Record<string, string>>> = {
  'tolerance.position': {
    'featureType': {
      'hole': '孔 / 内表面（尺寸变大补偿增加）',
      'pin': '轴 / 外表面（尺寸变小补偿增加）',
    },
    'zoneType': {
      'diameter': '圆形公差带（⌖ Ø）',
      'rectangular': '矩形公差带（±X/±Y）',
    },
  },
  'tolerance.profile': {
    'mode': {
      'bilateral': '双侧（公差带跨理论轮廓）',
      'unilateralInside': '单侧内侧（型腔侧）',
      'unilateralOutside': '单侧外侧（材料侧）',
    },
  },
  'tolerance.runout': {
    'mode': {
      'axial': '轴向（端面）',
      'radial': '径向（圆柱面）',
    },
  },
  'tolerance.stackup': {
    'gateMode': {
      'interval': '整段计算区间',
      'nominal': '仅名义值',
    },
    'method': {
      'rss': '统计法（RSS）',
      'monteCarlo': '蒙特卡洛（相关正态）',
      'worstCase': '最坏情况（算术）',
    },
  },
};
