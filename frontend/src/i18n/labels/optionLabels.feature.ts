// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsFeature: Record<string, Record<string, Record<string, string>>> = {
  'feature.corner': {
    'method': {
      'fast': 'FAST（阈值检测）',
      'harris': 'Harris 角点',
      'shi-tomasi': 'Shi-Tomasi（好特征点）',
    },
  },
  'feature.edgeSubpixel': {
    'direction': {
      'firstfromend': '从终点首个边缘',
      'firstfromstart': '从起点首个边缘',
      'strongest': '最强边缘',
    },
    'polarity': {
      'Any': '任意',
      'Falling': '下降沿',
      'Rising': '上升沿',
    },
    'refine': {
      'none': '不做抛物线细化',
      'parabolic': '抛物线亚像素细化',
    },
  },
  'feature.gaborBank': {
    'energyMode': {
      'max': '各方向取最大',
      'sum': '各方向求和',
    },
  },
  'feature.ridge': {
    'lineModel': {
      'bar-shaped': '条形',
      'gaussian': '高斯',
      'parabolic': '抛物线',
    },
    'polarity': {
      'both': '双向',
      'dark': '暗脊线（亮背景）',
      'light': '亮脊线（暗背景）',
    },
  },
};
