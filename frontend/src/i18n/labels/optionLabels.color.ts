// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsColor: Record<string, Record<string, Record<string, string>>> = {
  'color.classify': {
    'colorSpace': {
      'lab': 'CIELAB 色彩空间（L*、a*、b*）',
      'rgb': 'RGB 色彩空间（0–255）',
    },
    'mode': {
      'cluster': 'K-means 聚类',
      'reference': '参考色',
    },
  },
};
