// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsRecognition: Record<string, Record<string, Record<string, string>>> = {
  "recognition.aruco": {
    "cornerRefinement": {
      "contour": "轮廓",
      "none": "无",
      "subpix": "亚像素",
    },
    "dictionary": {
      "Dict4X4_50": "4x4，50 个标记",
      "Dict5X5_100": "5x5，100 个标记",
      "Dict6X6_250": "6x6，250 个标记",
      "Dict7X7_50": "7x7，50 个标记",
      "DictAprilTag_36h10": "AprilTag 36h10 字典",
      "DictAprilTag_36h11": "AprilTag 36h11 字典",
      "DictArucoOriginal": "ArUco 原始字典",
    },
    "markerSizeUnit": {
      "mm": "选项：Millimetres",
      "cm": "选项：Centimetres",
      "m": "选项：Metres",
      "um": "选项：Micrometres",
      "in": "选项：Inches",
    },
  },
  'recognition.barcode': {
    'engine': {
      'auto': '自动（原生优先，托管回退）',
      'zxingcpp': 'zxing-cpp（原生，快）',
      'zxingnet': 'ZXing.Net（托管，旧行为）',
    },
    'mode': {
      '1d': '一维条码',
      '2d': '二维码（DataMatrix/PDF417/Aztec）',
      'all': '全部支持',
      'qr': 'QR 码',
    },
    'preprocess': {
      'adaptive': '自适应阈值',
      'auto': '自动逐级尝试',
      'none': '仅原图',
      'otsu': 'Otsu 阈值',
    },
    'tileSearch': {
      'auto': '自动',
      'off': '关闭',
    },
  },
  'recognition.barcodeQuality': {
    'decodePolicy': {
      'requireDecode': '要求解码结果',
      'legacy': '兼容旧配方（未验证也可输出判定）',
    },
    'gridMode': {
      'cellsize': '按单元尺寸（px）',
      'modules': '按模块行列',
      'whole': '整块 ROI（仅对比度）',
    },
    'minGrade': {
      'A': 'A 级',
      'B': 'B 级',
      'C': 'C 级',
      'D': 'D 级',
    },
    'symbolType': {
      'auto': '自动识别',
      'qr': 'QR Code（二维码）',
      'dataMatrix': 'Data Matrix（数据矩阵码）',
      'generic': '通用（不做 FPD）',
    },
  },
  'recognition.ocr': {
    'arcMode': {
      'none': '关闭',
      'polar': '极坐标展开',
    },
    'preprocessPreset': {
      'dotMatrix': '点阵字符桥接',
      'laserMarked': '激光打标增强',
      'lowContrast': '低对比度（CLAHE）',
      'none': '无',
    },
    'rotationMode': {
      'auto': '自动纠偏',
      'fixed': '固定角度',
      'none': '无',
    },
    'binarize': {
      'adaptive': '自适应高斯',
      'none': '无（灰度）',
      'otsu': 'Otsu 自动',
    },
    'oem': {
      'combined': '传统 + LSTM',
      'default': '默认（LSTM）',
      'legacy': '仅传统引擎',
      'lstm': '仅 LSTM',
    },
    'psm': {
      'auto': '自动',
      'autoOsd': '自动（带方向检测）',
      'singleblock': '单文本块',
      'singlechar': '单个字符',
      'singleline': '单行文本',
      'singleword': '单个词',
      'sparsetext': '稀疏文本',
    },
  },
};
