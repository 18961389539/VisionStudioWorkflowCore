// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsMatch: Record<string, Record<string, Record<string, string>>> = {
  'match.feature': {
    'detector': {
      'orb': 'ORB（快速，二进制描述子）',
      'sift': 'SIFT（旋转 + 缩放，浮点描述子）',
    },
    'transformType': {
      'affine': '仿射变换（含各向异性缩放与错切）',
      'homography': '单应变换（平面透视）',
      'similarity': '相似变换（旋转 + 均匀缩放）',
    },
  },
  'match.homography': {
    'method': {
      'least-squares': '最小二乘（全点参与）',
      'lmeds': 'LMEDS（最小中值）',
      'ransac': 'RANSAC（鲁棒，推荐）',
    },
  },
  'match.pose3d': {
    'solver': {
      'ap3p': 'AP3P（最少 4 点）',
      'ippe': 'IPPE（平面，快）',
      'iterative': '迭代法（LM）',
    },
  },
  'match.shape': {
    'autoTuneProfile': {
      'accuracy': '精度优先（多一层、更细步长）',
      'balanced': '均衡',
      'speed': '速度优先（少一层、更粗步长）',
    },
    'binarize': {
      'auto': 'Otsu 自动阈值',
      'direct': '非零像素',
      'fixed': '固定阈值',
    },
    'diagnosticsLevel': {
      'minimal': '最小',
      'standard': '标准',
      'verbose': '详细',
    },
    'engine': {
      'auto': '自动（仅原生 JLVision）',
      'managedChamfer': '托管倒角匹配（跨平台）',
      'native': '原生 JLVision 形状模型',
    },
    'modelMode': {
      'legacy': '旧模板图像',
      'trained': '训练模型（推荐）',
    },
    'parameterSource': {
      'auto': '自动（训练时由 JLVision 确定）',
      'manual': '手动（工程师填写）',
    },
    'trainingOriginMode': {
      'centroid': '自动目标重心',
      'manual': '手动图像坐标',
    },
  },
  'match.template': {
    'autoTuneProfile': {
      'accuracy': '精度优先（多一层、更细步长）',
      'balanced': '均衡',
      'speed': '速度优先（少一层、更粗步长）',
    },
    'diagnosticsLevel': {
      'minimal': '最小',
      'standard': '标准',
      'verbose': '详细',
    },
    'ignoreMode': {
      'hard': '硬忽略（ReduceDomain）',
      'soft': '软忽略（均值插值 + 得分加权）',
    },
    'method': {
      'ccoeff-normed': '归一化互相关',
      'sqdiff-normed': '归一化平方差',
    },
    'nmsMode': {
      'hard': '硬抑制（丢弃重叠）',
      'soft': '软抑制（线性 Soft-NMS）',
    },
    'nmsSortKey': {
      'score': '仅得分',
      'scoreThenAbsAngle': '先得分后 |角度|',
      'scoreThenScale': '先得分后 |尺度-1|',
    },
    'parameterSource': {
      'auto': '自动（每个模板由 JLVision 确定一次）',
      'manual': '手动（工程师填写）',
    },
    'scoreMapAngleMode': {
      'matched': '最佳匹配角度',
      'searchMid': '搜索窗口中点',
      'stack': '多角度堆叠',
      'zero': '0 度（PD-5）',
    },
    'scoreMapWeighting': {
      'canvas': '画布后处理（PD-5/6）',
      'templateMask': 'OpenCV 模板掩膜',
    },
  },
};
