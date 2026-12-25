// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsMatch: Record<string, Record<string, Record<string, string>>> = {
  'match.contourDistance': {
    'direction': {
      'forward': '正向（待测 → 参考）',
      'reverse': '反向（参考 → 待测）',
      'bidirectional': '双向（对称）',
    },
    'distanceMetric': {
      'max': '最大值 / Hausdorff',
      'hausdorff': 'Hausdorff 距离',
      'chamfer': 'Chamfer 距离',
      'percentile': '鲁棒百分位距离',
      'mean': '平均距离',
    },
  },
  'match.feature': {
    'detector': {
      'akaze': 'AKAZE（非线性尺度空间，二进制描述子）',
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
      'dlt': '归一化 DLT（全点最小二乘）',
      'least-squares': '归一化 DLT 最小二乘（全点参与）',
      'lmeds': 'LMEDS（最小中值）',
      'magsac': 'MAGSAC（MAGSAC++ 鲁棒估计）',
      'ransac': 'RANSAC（鲁棒，推荐）',
      'usac': 'USAC（默认）',
      'usac-magsac': 'USAC-MAGSAC（MAGSAC++ 鲁棒估计）',
    },
  },
  'match.pose3d': {
    'ransacMethod': {
      'ap3p': 'AP3P（4 点）',
      'epnp': 'EPnP（默认内层）',
      'ippe': 'IPPE（平面）',
      'ippe-square': 'IPPE Square（平面）',
      'iterative': '迭代法（LM）',
      'p3p': 'P3P（4 点）',
      'sqpnp': 'SQPnP（全局）',
    },
    'solver': {
      'ap3p': 'AP3P（最少 4 点）',
      'epnp': 'EPnP（非共面，4+ 点）',
      'ippe': 'IPPE（平面，快）',
      'iterative': '迭代法（LM）',
      'p3p': 'P3P（最少 4 点）',
      'ransac': 'RANSAC-PnP（鲁棒）',
      'ransac-pnp': 'RANSAC-PnP（别名）',
      'sqpnp': 'SQPnP（全局求解）',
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
    'nmsMode': {
      'hard': '硬抑制（丢弃重叠）',
      'soft': '软抑制（分数 × (1 - IoU)）',
    },
    'polarityMode': {
      'auto': '自动（跟随忽略极性）',
      'positive': '正极性（亮/暗方向与模板一致）',
      'negative': '负极性（反转模板极性）',
      'bidirectional': '双极性（两种极性均可匹配）',
    },
    'parameterSource': {
      'auto': '自动（训练时由 JLVision 确定）',
      'manual': '手动（工程师填写）',
    },
    'trainingOriginMode': {
      'centroid': '自动目标重心',
      'manual': '手动图像坐标',
    },
    'sortBy': {
      'calibratedScore': '校准评分',
      'score': '原始评分',
      'position': '行列位置优先',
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
      'ccoeff-normed': 'ZNCC（零均值归一化互相关）',
      'zncc': '旧别名：ZNCC',
      'ncc': 'NCC（原始灰度归一化互相关）',
      'sqdiff': 'SQDIFF（1 − 归一化平方差）',
      'sqdiff-normed': '旧别名：SQDIFF',
    },
    'templateMode': {
      'gray': '灰度模板',
      'edge': '边缘模板（Canny）',
    },
    'lowTexturePolicy': {
      'downgrade': '降权（拒绝零方差并惩罚低纹理）',
      'error': '报错（退化模板直接失败）',
      'allow': '允许（不做保护）',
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
