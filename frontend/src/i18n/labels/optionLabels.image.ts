// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsImage: Record<string, Record<string, Record<string, string>>> = {
  'image.acquire': {
    'frameMode': {
      'Latest': '最新帧',
      'Next': '下一帧',
    },
  },
  'image.channel': {
    'channel': {
      'average': '通道均值灰度',
      'blue': '蓝色',
      'gray': '灰度',
      'green': '绿色',
      'hue': '色相',
      'max': '通道最大值灰度',
      'red': '红色',
      'saturation': '饱和度',
      'value': '明度',
    },
    'weights': {
      'avg': '通道均值',
      'bt601': 'BT.601 亮度',
      'bt709': 'BT.709 亮度',
    },
  },
  'image.clahe': {
    'colorMode': {
      'gray': '输出灰度',
      'luminance': '仅亮度（保留彩色）',
    },
  },
  'image.colorConvert': {
    'channelOrder': {
      'bgr': 'BGR 通道',
      'rgb': 'RGB 通道',
    },
    'space': {
      'hsv': 'HSV（角度、0–1、0–1）',
      'lab': 'CIELAB（D65 白点）',
      'rgb': 'sRGB（归一化 0–1）',
    },
  },
  'image.contrastNormalize': {
    'emptyPolicy': {
      'fail': '失败',
      'passthrough': '透传',
    },
  },
  'image.crop': {
    'boundaryMode': {
      'clip': '允许裁切（默认）',
      'strict': '严格边界（越界即失败）',
    },
    'outputMode': {
      'fixed': '固定尺寸',
      'tight': '紧包围框',
    },
  },
  'image.register': {
    'operation': {
      'auto': '自动',
      'generateMatrix': '生成配准矩阵',
      'transformImage': '变换图像',
      'transformCoordinates': '变换坐标',
    },
    'model': {
      'auto': '自动检测',
      'rigid': '刚性',
      'similarity': '相似',
      'affine': '仿射',
      'perspective': '透视',
    },
    'direction': {
      'forward': '正向（源 → 目标）',
      'inverse': '反向（目标 → 源）',
    },
    'interpolation': {
      'nearest': '最近邻',
      'linear': '双线性',
      'cubic': '双三次',
    },
    'borderMode': {
      'constant': '常数填充',
      'replicate': '复制边缘',
      'reflect': '镜像',
      'reflect101': '镜像 101',
      'wrap': '环绕',
    },
  },
  'image.undistort': {
    'sizeMapping': {
      'strict': '严格匹配标定尺寸',
      'scale': '等比缩放（旧配方兼容）',
      'crop': '裁切偏移',
      'cameraRoi': '相机 ROI / Binning',
    },
  },
  'image.convolve': {
    'borderType': {
      'constant': '常数 0',
      'reflect': '镜像',
      'reflect101': '镜像 101（默认）',
      'replicate': '复制边缘',
    },
  },
  'image.denoise': {
    'mode': {
      'auto': '自动（按通道数）',
      'color': '彩色（BGR）',
      'gray': '灰度',
    },
  },
  "image.depthScale": {
    "outputBits": {
      "8": "8 位",
      "16": "16 位",
    },
    "overflowPolicy": {
      "fail": "选项：Fail before writing",
      "saturate": "选项：Saturate explicitly",
    },
  },
  "image.difference": {
    "diagnosticsLevel": {
      "minimal": "最小",
      "standard": "标准",
      "verbose": "详细",
    },
    "mode": {
      "absolute": "绝对差分",
      "normalized": "归一化差分",
      "signed": "带符号差分（图像减参考图）",
    },
    "multiReferenceMode": {
      "mean": "均值",
      "median": "中值",
      "trimmedMean": "截尾均值",
    },
    "outputType": {
      "byte": "8 位（饱和到 0..255）",
      "real": "Float32（保留带符号值）",
    },
    "referenceAlignmentMode": {
      "none": "不配准",
      "phaseCorrelation": "相位相关",
      "subpixelTranslation": "亚像素平移",
      "translation": "平移",
    },
    "registrationMode": {
      "affine": "仿射（ECC）",
      "auto": "自动（沿用旧容差行为）",
      "ecc": "ECC 精细平移",
      "none": "禁用",
      "phaseCorrelation": "相位相关定位",
      "rotation": "小角度旋转（ECC 欧氏）",
      "subpixelTranslation": "亚像素平移",
      "translation": "平移（MAD 搜索）",
    },
    "valueDomain": {
      "output": "输出表示",
      "raw": "原始缩放差分",
    },
  },
  'image.distanceTransform': {
    'distanceType': {
      'l1': '城市街区距离（L1）',
      'l2': '欧氏距离（L2）',
    },
    'mode': {
      'background': '掩膜外部（背景到前景）',
      'foreground': '掩膜内部（前景到背景）',
    },
  },
  'image.dynamicThreshold': {
    'backgroundMode': {
      'gaussian': '高斯背景',
      'localMeanStdDev': '局部均值+标准差（局部纹理）',
      'mean': '局部均值',
      'median': '局部中值',
      'model': '固定模型图像',
      'morphologicalClosing': '形态学闭运算（暗缺陷）',
      'morphologicalOpening': '形态学开运算（亮缺陷）',
      'polynomialSurface': '多项式曲面（大面积渐变）',
      'rollingBall': '滚球（不均匀照明）',
      'sauvola': 'Sauvola（低对比度字符）',
    },
    'outputMode': {
      'mask': '掩膜图像',
      'region': '区域',
    },
    'polarity': {
      'both': '亮暗缺陷',
      'bright': '亮缺陷',
      'dark': '暗缺陷',
    },
  },
  'image.fftFilter': {
    'filter': {
      'bandpass': '带通（只保留该周期）',
      'bandstop': '带阻（去掉该周期）',
      'highpass': '高通（保留细节）',
      'lowpass': '低通（保留大结构）',
    },
    'outputMode': {
      'filtered': '滤波结果',
      'removed': '被滤掉的成分（输入 − 滤波）',
    },
  },
  'image.filter': {
    'borderType': {
      'constant': '常量',
      'default': '默认',
      'reflect': '镜像',
      'replicate': '复制边缘',
      'wrap': '环绕',
    },
    'method': {
      'bilateral': '双边',
      'gaussian': '高斯',
      'median': '中值',
    },
  },
  'image.flatFieldCorrect': {
    'darkPolicy': {
      'fail': '失败',
      'skip': '跳过暗场',
    },
    'diagnosticsLevel': {
      'minimal': '最小',
      'standard': '标准',
      'verbose': '详细',
    },
    'outputType': {
      'byte': '8 位灰度（0–255）',
      'real': '浮点灰度（不截断）',
    },
    'referenceMode': {
      'gain': '仅增益',
      'gainOffset': '增益+偏移',
      'offset': '仅偏移',
    },
  },
  'image.flip': {
    'emptyPolicy': {
      'fail': '失败',
      'passthrough': '透传',
    },
    'mode': {
      'both': '双向（等价旋转 180°）',
      'horizontal': '水平（左右镜像）',
      'vertical': '垂直（上下镜像）',
    },
  },
  'image.fuse': {
    'alignmentPolicy': {
      'sameFrame': '要求同一图像坐标系',
      'prealigned': '使用已配准输入',
      'legacy': '兼容旧配方（跳过对齐校验）',
    },
    'mode': {
      'max': '最大值（最亮）',
      'mean': '均值（随机噪声 / √N）',
      'median': '中值（去掉瞬时亮点）',
      'min': '最小值（最暗）',
    },
    'sourceMode': {
      'frameSet': '同步帧组',
      'images': '图像端口（image1..image8）',
    },
  },
  'image.gradient': {
    'operator': {
      'scharr': 'Scharr（3×3，旋转对称性更好）',
      'sobel': 'Sobel 梯度',
    },
    'scaleMode': {
      'none': '不缩放（原始值，按源位深饱和）',
      'stretch': '按 P99 拉伸到 0..255',
    },
  },
  'image.load': {
    'colorMode': {
      'color': '颜色',
      'gray': '灰度',
      'preserve': '保持原样',
    },
    'exifOrientation': {
      'auto': '自动（沿用原有行为）',
      'apply': '按 EXIF 方向校正',
      'ignore': '忽略 EXIF 方向',
    },
    'indexPolicy': {
      'fail': '失败',
      'wrap': '环绕',
    },
    'pathMode': {
      'auto': '自动识别',
      'directory': '目录',
      'file': '文件',
      'manifest': '已保存清单',
    },
  },
  'image.morphology': {
    'inputMode': {
      'auto': '保留灰度值',
      'binary': '严格二值（归一到 0/255）',
    },
    'maskSemantics': {
      'binaryOnly': '严格二值（最多一个非零值）',
      'nonzero': '非零语义（不校验二值）',
    },
    'operation': {
      'blackBottomHat': '黑底帽（暗特征）',
      'close': '闭运算（先膨胀后腐蚀）',
      'dilate': '膨胀',
      'erode': '腐蚀',
      'gradient': '梯度（局部灰度范围）',
      'open': '开运算（先腐蚀后膨胀）',
      'whiteTopHat': '白顶帽（亮特征）',
    },
    'shape': {
      'cross': '十字',
      'ellipse': '椭圆',
      'rect': '矩形',
    },
  },
  'image.perspective': {
    'interpolation': {
      'cubic': '三次插值',
      'linear': '双线性',
      'nearest': '最近邻',
    },
  },
  'image.polarUnwrap': {
    'direction': {
      'clockwise': '顺时针',
      'counterClockwise': '逆时针',
    },
    'interpolation': {
      'cubic': '三次插值',
      'linear': '双线性',
      'nearest': '最近邻',
    },
  },
  'image.reduceDomain': {
    'emptyPolicy': {
      'fail': '失败',
      'passthrough': '透传',
    },
  },
  'image.resize': {
    'interpolation': {
      'area': '面积',
      'cubic': '三次插值',
      'linear': '双线性',
      'nearest': '最近邻',
    },
  },
  'image.stitch': {
    'mode': {
      'panorama': '全景',
      'scans': '文档扫描',
    },
    'sourceMode': {
      'frameSet': '同步帧组',
      'images': '图像端口（image1..image8）',
    },
  },
  'image.synthetic': {
    'placementMode': {
      'fixed': '固定',
      'randomEachRun': '每次运行随机',
      'seededRandom': '固定种子随机',
      'sequence': '按序移动',
    },
  },
  'image.threshold': {
    'computeDomain': {
      'native': '原始输入样本',
      'normalized8': '8 位归一化（兼容旧配方）',
    },
    'inputBitDepth': {
      '10': '10 位',
      '12': '12 位',
      '14': '14 位',
      '16': '16 位',
      '8': '8 位',
      'auto': '自动（满 16 位）',
    },
    'method': {
      'gaussian': '高斯',
      'mean': '均值',
    },
    'mode': {
      'adaptive': '自适应',
      'manual': '手动',
      'otsu': 'Otsu 自动',
    },
  },
  'image.warpAffine': {
    'interpolation': {
      'linear': '双线性',
      'nearest': '最近邻',
    },
  },
  'image.whiteBalance': {
    'mode': {
      'grayWorld': '灰度世界（通道均值）',
      'locked': '锁定增益（原样套用）',
      'manual': '手动增益',
      'whitePatch': '白块（亮参考像素）',
    },
    'roiMode': {
      'estimateAndApply': 'ROI 取样，仅校正 ROI',
      'estimateAndApplyFullImage': 'ROI 取样，校正整图',
      'estimateOnly': '只估算，不改图',
    },
    'qualityPolicy': {
      'fail': '质量不合格则失败',
      'report': '只记录提示，不中断',
    },
  },
  "image.qualityMetrics": {
    "uint16Alignment": {
      "low": "选项：Low aligned (0..2^bits-1)",
      "high": "选项：High aligned (left shifted)",
    },
    "qualityPolicy": {
      "pass": "始终通过并输出状态",
      "warn": "仅记录告警",
      "fail": "失败并中断",
    },
  },
};
