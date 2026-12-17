// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsCalibration: Record<string, Record<string, Record<string, string>>> = {
  'calibration.cameraIntrinsics': {
    'cameraModel': {
      'fisheye': '鱼眼（OpenCV Kannala-Brandt）',
      'pinhole': '针孔（JLVision 多项式）',
      'telecentric': '物方远心（JLVision 多项式）',
    },
  },
  'calibration.charuco': {
    'dictionary': {
      'Dict4X4_50': '4x4，50 个标记',
      'Dict5X5_100': '5x5，100 个标记',
      'Dict6X6_250': '6x6，250 个标记',
      'Dict7X7_50': '7x7，50 个标记',
      'DictAprilTag_36h10': 'AprilTag 36h10 字典',
      'DictAprilTag_36h11': 'AprilTag 36h11 字典',
      'DictArucoOriginal': 'ArUco 原始字典',
    },
  },
  "calibration.conveyor": {
    "compensationSign": {
      "add": "相加（工件继续前进）",
      "subtract": "相减（线体反向）",
    },
    "lineDirection": {
      "unconfirmed": "选项：Unconfirmed",
      "forward": "选项：Forward",
      "reverse": "选项：Reverse",
    },
    "speedDirection": {
      "unknown": "选项：Unknown",
      "forward": "选项：Forward",
      "reverse": "选项：Reverse",
    },
    "motionState": {
      "unknown": "选项：Unknown",
      "steady": "选项：Steady",
      "decelerating": "选项：Decelerating",
      "reversing": "选项：Reversing",
      "stopped": "选项：Stopped",
    },
    "counterPolicy": {
      "strict": "严格（回退即报错）",
      "wrap": "量程感知（区分回绕与设备重置）",
      "ignore": "忽略（仅报告，不阻断）",
    },
  },
  'calibration.detectBoard': {
    'pattern': {
      'chessboard': '棋盘格内角点',
      'circles': '对称圆点阵',
    },
  },
  'calibration.dualCameraExtrinsics': {
    'inputMode': {
      'points': '标定点 + 内参',
      'poses': '位姿对（targetToCamera 4×4）',
    },
    'method': {
      'average': '相对位姿平均',
      'stereoCalibrate': 'OpenCV 立体标定',
    },
  },
  'calibration.handEye2D': {
    'mode': {
      'eyeInHand': '眼在手上（相机随工具）',
      'eyeToHand': '眼在手外（固定相机）',
    },
    'robustLoss': {
      'none': '无（最小二乘）',
      'tukey': 'Tukey 双权（剔除坏样本）',
    },
  },
  'calibration.handEye3D': {
    'crossCheckMethod': {
      'NONE': '无',
      'ANDREFF': 'Andreff 算法',
      'DANIILIDIS': 'Daniilidis（对偶四元数）',
      'HORAUD': 'Horaud 算法',
      'PARK': 'Park 算法',
      'TSAI': 'Tsai 算法',
    },
    'method': {
      'ANDREFF': 'Andreff 算法',
      'DANIILIDIS': 'Daniilidis（对偶四元数）',
      'HORAUD': 'Horaud 算法',
      'PARK': 'Park 算法',
      'TSAI': 'Tsai 算法',
    },
    'mode': {
      'eyeInHand': '眼在手上（相机随工具）',
      'eyeToHand': '眼在手外（固定相机）',
    },
    'outlierRejection': {
      'none': '无（用全部样本）',
      'iterative': '迭代剔除坏样本并重拟合',
    },
  },
  'calibration.planar': {
    'targetUnit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
      'px': '像素',
    },
  },
};
