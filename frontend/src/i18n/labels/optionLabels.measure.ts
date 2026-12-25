// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsMeasure: Record<string, Record<string, Record<string, string>>> = {
  'measure.concentricity': {
    'eccentricityMode': {
      'radial': '半径制偏心量（圆心距）',
      'diametral': '直径制同心度（2×圆心距）',
      'coaxial': '轴线同轴度（2×轴线径向偏移）',
    },
  },
  'measure.bestFitAlign': {
    'fitMode': {
      'rigid': '刚体（旋转 + 平移）',
      'similarity': '相似（增加均匀缩放）',
      'affine': '仿射（全 2x3 矩阵）',
    },
    'alignmentMode': {
      'contourICP': '轮廓 ICP（最近折线段）',
      'pointSetICP': '点集 ICP（最近顶点）',
      'procrustes': '有序点对（Procrustes）',
    },
    'outlierMethod': {
      'trim': '裁剪最差比例',
      'mad': 'MAD 残差阈值',
      'none': '不剔除',
    },
  },
  'measure.blobs': {
    'mode': {
      'all': '所有斑点',
      'largest': '最大斑点',
    },
    'sortBy': {
      'area': '面积',
      'circularity': '圆度',
      'x': 'X（从左到右）',
      'y': 'Y（从上到下）',
    },
  },
  'measure.caliper': {
    'diagnosticsLevel': {
      'minimal': '最小',
      'standard': '标准',
      'verbose': '详细',
    },
    'direction': {
      'firstfromend': '从终点首个边缘',
      'firstfromstart': '从起点首个边缘',
      'strongest': '最强边缘',
      'closestcenter': '最接近剖面中心',
      'nearesttheory': '最接近理论位置',
      'historical': '最接近历史位置',
      'continuity': '连续性提示位置',
    },
    'polarity': {
      'Any': '任意',
      'Falling': '下降沿',
      'Rising': '上升沿',
    },
    'refine': {
      'none': '不做抛物线细化',
      'parabolic': '抛物线亚像素细化',
      'esf': 'ESF（误差函数拟合）',
      'centroid': '梯度质心',
      'gaussian': '高斯梯度拟合',
      'sigmoid': 'Sigmoid 拟合',
      'adaptive': '自适应模型选择',
      'auto': '自动模型选择',
    },
  },
  'measure.caliperArray': {
    'direction': {
      'closestwidth': '最接近标称宽度',
      'firstfromend': '从终点首个边缘',
      'firstfromstart': '从起点首个边缘',
      'strongest': '最强边缘',
      'continuity': '连续性（上一站宽度）',
      'historical': '历史宽度',
      'nearesttheory': '最接近理论宽度',
    },
    'polarity': {
      'any': '任意',
      'bright': '亮条（暗→亮→暗）',
      'dark': '暗槽（亮→暗→亮）',
    },
    'edgeModel': {
      'legacy': '兼容旧版',
      'none': '不精修',
      'parabolic': '抛物线',
      'centroid': '梯度质心',
      'gaussian': '高斯梯度拟合',
      'esf': 'ESF（误差函数拟合）',
      'sigmoid': 'Sigmoid 拟合',
      'adaptive': '自适应模型选择',
      'auto': '自动模型选择',
      'jointESF': '联合 ESF',
    },
  },
  "measure.caliperCircle": {
    "polarity": {
      "Any": "任意",
      "Falling": "下降沿",
      "Rising": "上升沿",
    },
    "samplingMode": {
      "count": "按数量均匀分布",
      "step": "按角度步长（兼容）",
    },
    "searchDirection": {
      "firstfromend": "从终点首个边缘",
      "firstfromstart": "从起点首个边缘",
      "strongest": "最强边缘",
    },
    "inputBitDepth": {
      "8": "选项：8 bit",
      "10": "选项：10 bit",
      "12": "选项：12 bit",
      "14": "选项：14 bit",
      "16": "选项：16 bit",
      "auto": "选项：Auto (UInt16 full range)",
    },
    "acceptanceMetric": {
      "all": "All points (最大 残差)",
      "robust": "稳健 inliers (RMS)",
    },
  },
  "measure.caliperLine": {
    "direction": {
      "firstfromend": "从终点首个边缘",
      "firstfromstart": "从起点首个边缘",
      "strongest": "最强边缘",
    },
    "polarity": {
      "Any": "任意",
      "Falling": "下降沿",
      "Rising": "上升沿",
    },
    "refine": {
      "none": "不做抛物线细化",
      "parabolic": "抛物线亚像素细化",
    },
    "acceptanceMetric": {
      "all": "All points (最大 残差)",
      "robust": "稳健 inliers (RMS)",
    },
  },
  'measure.caliperWidth': {
    'direction': {
      'closestwidth': '最接近标称宽度',
      'firstfromend': '从终点首个边缘',
      'firstfromstart': '从起点首个边缘',
      'strongest': '最强边缘',
    },
    'polarity': {
      'any': '任意',
      'bright': '亮条（暗→亮→暗）',
      'dark': '暗槽（亮→暗→亮）',
    },
    'edgeModel': {
      'legacy': '兼容旧版',
      'none': '不精修',
      'parabolic': '抛物线',
      'centroid': '梯度质心',
      'gaussian': '高斯梯度拟合',
      'esf': 'ESF（误差函数拟合）',
      'sigmoid': 'Sigmoid 拟合',
      'adaptive': '自适应模型选择',
      'auto': '自动模型选择',
      'jointESF': '联合 ESF',
    },
  },
  "measure.contourDistance": {
    "mode": {
      "deviation": "偏差（最远距离）",
      "gap": "间隙（最近距离）",
    },
    "direction": {
      "aToB": "A → B (contours to 参考)",
      "bToA": "B → A (参考 to contours)",
      "symmetric": "选项：Symmetric (worst of both)",
    },
  },
  'measure.contourThickness': {
    'measurementMode': {
      'innernormal': '沿内轮廓法向',
      'shortest': '最短轮廓距离',
    },
    'thicknessMethod': {
      'radial': '径向（自内轮廓中心）',
      'normal': '内轮廓法线',
      'minimumDistance': '最小距离',
      'pairedPoint': '对应点配对',
    },
    'outlierFilter': {
      'none': '不过滤',
      'mad': 'MAD 中位绝对偏差',
      'huber': 'Huber 稳健估计',
      'medianWindow': '循环中值窗口',
    },
    'regionMode': {
      'single': '单个轮廓对',
      'allInnerPairs': '全部内轮廓配对',
    },
  },
  'measure.wallThickness': {
    'thicknessMode': {
      'radial': '径向壁厚',
      'diametral': '直径差',
    },
    'outlierFilter': {
      'none': '不过滤',
      'mad': 'MAD 中位绝对偏差',
      'huber': 'Huber 稳健估计',
      'medianWindow': '循环中值窗口',
    },
  },
  'measure.fitEllipse': {
    'selectBy': {
      'first': '第一个',
      'index': '按索引',
      'largest': '最大面积',
      'last': '最后一个',
      'smallest': '最小面积',
    },
    'fitMethod': {
      'auto': '自动（RANSAC + 几何精修）',
      'ransac': 'RANSAC + 几何精修',
      'taubin': 'Taubin 代数 + 几何精修',
      'ams': 'AMS 代数 + 几何精修',
      'fitzgibbon': 'Fitzgibbon 代数 + 几何精修',
      'geometric': '仅几何精修',
      'legacy': '旧版原生拟合',
    },
    'loss': {
      'huber': 'Huber 稳健损失',
      'tukey': 'Tukey 稳健损失',
      'none': '最小二乘',
    },
  },
  'measure.fitRectangle': {
    'mode': {
      'edgeFit': '边缘几何鲁棒拟合',
      'minAreaRect': '最小外接旋转矩形',
    },
    'algorithm': {
      'huber': 'Huber 稳健拟合',
      'regression': '回归拟合',
      'tukey': 'Tukey 稳健拟合',
    },
  },
  "measure.lineSpacing": {
    "direction": {
      "angle": "指定角度",
      "normal": "垂直于 A",
    },
    "toleranceMode": {
      "mean": "选项：Mean only",
      "allSamples": "Every 采样",
    },
  },
  'measure.metrologyModel': {
    mode: {
      check: '静态检查',
      evaluate: '执行计量',
    },
    propagation: {
      gum: 'GUM 解析传播',
      monteCarlo: '蒙特卡洛传播',
    },
  },
  'measure.metrology': {
    'alignMode': {
      'fixed': '固定行/列/角度',
      'none': '无（几何已在图像坐标）',
      'pose': '位姿输入（动态 ROI）',
    },
    'select': {
      'all': '全部',
      'first': '从起点首个边缘',
      'last': '起点方向最后一条',
    },
    'transition': {
      'all': '全部',
      'negative': '由亮到暗',
      'positive': '由暗到亮',
    },
  },
  'measure.mzCircle': {
    'mode': {
      'maximumInscribed': '最大内切（MIC）',
      'minZone': '最小区域（MZ）',
      'minimumCircumscribed': '最小外接（MCCI）',
    },
  },
  'measure.parallelism': {
    'mode': {
      'parallel': '平行（相对 0° 的角度误差）',
      'perpendicular': '垂直（相对 90° 的角度误差）',
    },
  },
  "measure.profileFilter": {
    "endEffect": {
      "discard": "丢弃端部",
      "reflect": "端部镜像",
    },
    "nominalForm": {
      "none": "不扣除（按名义直线）",
      "line": "拟合扣除直线",
      "circle": "拟合扣除圆弧",
      "spline": "拟合扣除三次样条",
    },
    "reflectTruncationPolicy": {
      "report": "选项：Report",
      "fail": "选项：Fail",
    },
  },
  "measure.gear": {
    "helixHand": {
      "right": "右旋",
      "left": "左旋",
    },
  },
  'measure.regionIntensity': {
    'diagnosticsLevel': {
      'minimal': '最小',
      'standard': '标准',
      'verbose': '详细',
    },
    'emptyPolicy': {
      'fail': '报错并停止执行',
      'zeros': '返回零统计并判为不合格',
    },
  },
  'measure.thread': {
    'polarity': {
      'inverted': '牙顶在对侧',
      'profile': '牙顶在输入侧',
    },
  },
  'measure.roughness': {
    'endEffect': {
      'discard': '丢弃受端部影响的样本',
      'reflect': '镜像保留全长',
    },
  },
  "measure.arcFit": {
    "fitModel": {
      "arcGap": "选项：Arc with largest gap",
      "fullCircle": "Full 圆",
    },
  },
  'measure.pointCloudCompare3D': {
    'pointCloudFormat': {
      'auto': '自动检测',
      'ply': 'PLY 格式',
      'stl': 'STL 格式',
      'obj': 'OBJ 格式',
    },
    'referenceFormat': {
      'auto': '自动检测',
      'stl': 'STL 格式',
      'obj': 'OBJ 格式',
      'ply': 'PLY 格式',
    },
    'registrationMode': {
      'ransacPlusIcp': 'RANSAC 粗配准 + ICP 精配准',
      'icpOnly': '仅 ICP 精配准',
      'none': '不配准（单位变换）',
    },
    'colorScale': {
      'coolwarm': 'Coolwarm（蓝-白-红）',
      'jet': 'Jet 彩虹色阶',
    },
    'heightMapMode': {
      'cadNormalDeviation': 'CAD 法向偏差',
      'orthographicZ': '正交 Z 投影',
      'planeFitRelative': '平面拟合相对高度',
    },
    'heightMapVoidFill': {
      'none': '不填充（保留空值）',
      'idw': '反距离加权（IDW）',
    },
  },
  "measure.colorDifference": {
    "metric": {
      "CIE76": "选项：CIE76 (Lab Euclidean, legacy)",
      "CIEDE2000": "选项：CIEDE2000 (perceptual)",
    },
  },
  "measure.fitLine": {
    "lineSelection": {
      "maxSupport": "支持点最多",
      "longest": "支撑跨度最长",
      "bestRms": "RMS 最小",
      "expectedAngle": "最接近期望角度",
      "expectedPosition": "最接近期望位置",
      "expected": "期望条件综合最佳",
    },
    "directionMode": {
      "legacy": "兼容旧版（按输入点序）",
      "leftToRight": "固定从左到右",
      "topToBottom": "固定从上到下",
      "referenceDirection": "接近参考方向",
      "previousDirection": "接近上一次有效方向",
      "normalVector": "按指定法向量确定正侧",
    },
    "duplicatePointPolicy": {
      "report": "保留并报告重复点",
      "dedupe": "精确去重后拟合",
    },
    "fitMethod": {
      "ols": "普通最小二乘（OLS）",
      "tls": "正交 TLS（总最小二乘）",
      "huber": "Huber 鲁棒拟合",
      "tukey": "Tukey 鲁棒拟合（默认，兼容旧流程）",
      "ransac": "确定性 RANSAC",
      "theilSen": "Theil-Sen 中位斜率",
    },
  },
  "measure.fitCircle": {
    "fitMethod": {
      "taubin": "Taubin 初始 + 几何精修",
      "pratt": "Pratt 初始 + 几何精修",
      "geometric": "Kasa 几何拟合（兼容旧版）",
      "levenbergMarquardt": "Levenberg-Marquardt 阻尼迭代",
      "ransacGeometric": "RANSAC + 几何精修",
    },
    "outlierMethod": {
      "mad": "自适应 MAD",
      "huber": "Huber 迭代加权",
      "tukey": "Tukey 迭代加权",
      "ransac": "RANSAC 共识集",
      "none": "不剔除",
    },
    "circleSelection": {
      "maxSupport": "支持点最多",
      "largestRadius": "半径最大",
      "smallestRadius": "半径最小",
      "leftmost": "圆心最左",
      "rightmost": "圆心最右",
      "topmost": "圆心最上",
      "bottommost": "圆心最下",
      "bestRms": "RMS 最小",
    },
    "smallArcPolicy": {
      "auto": "自动（<45° 且无有效先验时拒绝）",
      "allow": "允许（不按小圆弧额外拦截）",
      "warn": "仅告警并标记 Review",
      "requirePrior": "要求先验（<90° 必须提供）",
      "reject": "拒绝 <45° 小圆弧",
      "strict": "严格（<90° 要求先验并严格评价）",
    },
  },
  "measure.grayHistogram": {
    "percentileMethod": {
      "nearestRank": "最近秩（8 位灰度箱）",
      "linear": "CDF 线性插值",
    },
  },
  "measure.pointLineDistance": {
    "pixelUnitPolicy": {
      "warn": "告警 (warn)",
      "reject": "拒绝 (reject)",
    },
  },
  "measure.straightness": {
    "evaluationMode": {
      "leastSquares": "选项：Least squares peak-to-peak",
      "minimumZone": "最小 zone (最小 containing strip)",
    },
  },
  "measure.circleSpacing": {
    "zeroRadiusPolicy": {
      "reject": "拒绝点圆间隙",
      "allowPointCircle": "允许点圆",
    },
    "spacingMode": {
      "auto": "自动（单对 pair / 多圆 nearest）",
      "pair": "指定圆对（indexA/indexB）",
      "nearest": "最近邻圆对",
      "index": "指定索引圆对",
      "adjacent": "相邻圆对（阵列）",
    },
    "sortBy": {
      "input": "输入顺序",
      "x": "X 升序",
      "y": "Y 升序",
      "radius": "半径升序",
      "axis": "沿阵列方向",
    },
  },
  "measure.fitCircleFixedRadius": {
    "outlierMethod": {
      "none": "不剔除（使用全部正权重点）",
      "ransac": "RANSAC 固定半径共识",
    },
  },
};
