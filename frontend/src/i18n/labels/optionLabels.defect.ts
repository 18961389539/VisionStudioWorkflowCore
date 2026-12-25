// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsDefect: Record<string, Record<string, Record<string, string>>> = {
  'defect.cluster': {
    'limitPolicy': {
      'fail': '失败',
      'split': '拆分超大簇',
    },
  },
  "defect.dataset": {
    "conflictPolicy": {
      "overwrite": "覆盖",
      "skip": "跳过",
      "suffix": "追加序号（不覆盖）",
    },
    "format": {
      "jpg": "JPEG（更小，有损）",
      "png": "PNG（无损，推荐）",
    },
    "quotaPolicy": {
      "reject": "整次拒绝",
      "stop": "停止导出并保留已保存样本",
    },
    "cropPolicy": {
      "clamp": "裁剪到图像内",
      "skip-clipped": "跳过越界缺陷",
    },
    "samplingStrategy": {
      "detection-order": "选项：Detection order",
      "class-stratified": "选项：Round-robin class strata",
      "severity": "Largest 面积 first",
    },
    "hardSampleKind": {
      "uncertain": "不确定样本",
      "defect": "缺陷样本",
    },
  },
  'defect.filter': {
    'maxCountStrategy': {
      'area': '按面积最大',
      'class-priority': '类别优先再按面积',
      'confidence': '置信度优先再按面积',
    },
  },
  'defect.edgeDefect': {
    'edgeDetector': {
      'canny': 'Canny 边缘',
      'gradientPeak': '梯度峰值',
      'profileFit': '灰度剖面拟合',
      'scharr': 'Scharr 梯度',
      'sobel': 'Sobel 梯度',
      'subpixel': '亚像素抛物线',
    },
    'edgePolarity': {
      'any': '任意过渡',
      'brightToDark': '由亮到暗',
      'darkToBright': '由暗到亮',
    },
    'fittedShape': {
      'auto': '直线或圆，取拟合更好者',
      'circle': '圆',
      'ellipse': '椭圆',
      'line': '直线',
      'polyline': '参考点折线',
    },
    'measurementUnit': {
      'mm': '毫米',
      'px': '像素',
      'um': '微米',
    },
    'polarity': {
      'both': '两侧（崩边与毛刺）',
      'excess': '材料多出（毛刺）',
      'short': '材料缺失（崩边）',
    },
    'referenceMode': {
      'cad': 'CAD 轮廓',
      'fittedGeometry': '稳健拟合几何',
      'goldenImage': '黄金样本轮廓',
      'nominal': '名义直线或圆',
      'previousFrame': '上一帧轮廓',
    },
    'sortBy': {
      'confidence': '按置信度',
      'depth': '按深度',
      'length': '按长度',
      'position': '按轮廓顺序',
      'severity': '按严重度',
    },
  },
  "defect.geometry": {
    "angleMode": {
      "length-weighted": "按长度加权（忽略碎点）",
      "mean": "细长缺陷简单平均",
    },
    "pairingMode": {
      "positional": "列表位置 + 偏移",
      "detection-index": "检测 Index → 轮廓位置",
      "source-index": "检测 SourceIndex → 轮廓位置",
    },
    "selectionStrategy": {
      "first": "选项：First N detections",
      "largest-area": "Largest 面积 N",
    },
  },
  'defect.heatmap': {
    'colormap': {
      'gray': '灰度',
      'heat': '蓝→红热力',
    },
    'duplicateIndexPolicy': {
      'report': '报告并保留首条',
      'reject': '拒绝重复索引',
    },
  },
  'defect.referenceCompare': {
    'compensation': {
      'gainoffset': '增益 + 偏移',
      'none': '无',
      'offset': '仅偏移',
    },
    'polarity': {
      'both': '亮暗缺陷',
      'bright': '亮缺陷',
      'dark': '暗缺陷',
    },
    'registrationMode': {
      'translation': '平移',
      'euclidean': '平移 + 旋转',
      'affine': '仿射（旋转 / 缩放 / 剪切）',
      'homography': '透视（单应）',
      'features': '特征点（ORB）',
      'edges': '边缘 / 梯度',
    },
    'normalization': {
      'none': '无',
      'meanStd': '均值方差匹配',
      'histogramMatch': '直方图匹配',
      'gamma': 'Gamma 校正',
      'flatField': '平场背景去除',
    },
    'compareMode': {
      'absoluteDifference': '绝对灰度差',
      'squaredDifference': '平方差',
      'normalizedDifference': '相对差（%）',
      'gradientDifference': '梯度差',
      'structuralDifference': '结构差异（1-SSIM）',
      'edgeDifference': '边缘差异（Canny）',
      'textureDifference': '局部纹理差异',
    },
    'referenceAggregation': {
      'mean': '多张均值',
      'median': '多张中位数',
    },
  },
  'defect.scratch': {
    'polarity': {
      'dark': '暗划痕',
      'bright': '亮划痕',
      'both': '暗亮双向',
    },
    'orientationMode': {
      'full': '全方向搜索',
      'range': '指定方向范围',
    },
    'enhanceMethod': {
      'hessian': '多尺度 Hessian 脊线',
      'tophat': '线形 Top-hat',
      'log': '多尺度 LoG',
    },
  },
  'defect.trend': {
    'negativePolicy': {
      'reject': '拒绝负值计数',
      'allow': '允许（通用数值序列）',
    },
  },
};
