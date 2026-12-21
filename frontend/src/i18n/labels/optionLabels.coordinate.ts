// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsCoordinate: Record<string, Record<string, Record<string, string>>> = {
  'coordinate.distance': {
    'metric': {
      'euclidean': '欧氏距离',
      'manhattan': '曼哈顿距离',
      'x': 'X 方向距离',
      'y': 'Y 方向距离',
      'z': 'Z 方向距离',
    },
    'distanceMode': {
      'pointToPoint': '点到点',
      'pointToLine': '点到线（2D）',
      'pointToPlane': '点到平面（3D）',
    },
    'projectionMode': {
      'orthogonal': '正交投影距离',
      'segment': '夹取到有限线段',
    },
  },
  'coordinate.point': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
      'px': '像素 (px)',
    },
    'coordinateSpace': {
      auto: '自动（仅手动模式按单位推断）',
      pixel: '像素坐标',
      physical: '物理坐标',
    },
    'sourceMode': {
      manual: '手动 / x,y 输入',
      detection: '检测结果中心',
      contour: '轮廓质心',
      region: '区域像素质心',
      points: '点列表（批量）',
    },
  },
  'coordinate.point3D': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
    },
    'handedness': {
      rightHanded: '右手坐标系（默认）',
      leftHanded: '左手坐标系（显式，非机器人坐标系）',
    },
    'invalidDepthPolicy': {
      fail: '失败',
      markInvalid: '标记为无效',
    },
  },
  'coordinate.pose': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
    },
  },
  'coordinate.pose3D': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
    },
    'rotationMode': {
      'euler': '欧拉角（度）',
      'quaternion': '四元数（w,x,y,z）',
    },
    'eulerOrder': {
      'ZYX': 'ZYX（轴序 Z→Y→X）',
      'XYZ': 'XYZ（轴序 X→Y→Z）',
      'YXZ': 'YXZ（轴序 Y→X→Z）',
      'ZXY': 'ZXY（轴序 Z→X→Y）',
      'YZX': 'YZX（轴序 Y→Z→X）',
      'XZY': 'XZY（轴序 X→Z→Y）',
    },
    'eulerConvention': {
      'intrinsic': '内旋（随动轴）',
      'extrinsic': '外旋（固定轴）',
    },
  },
  'coordinate.transformAffine': {
    'matrixMode': {
      components: '分量',
      matrix: '矩阵 JSON',
    },
    'matrixOrder': {
      rowMajor: '行主序 [a,b,tx,c,d,ty]',
      columnMajor: '列主序 [a,c,b,d,tx,ty]',
    },
    'yAxisDirection': {
      up: '笛卡尔（+Y 向上，逆时针为正）',
      down: '图像（+Y 向下，屏幕顺时针为正）',
    },
  },
  'coordinate.transformCompose': {
    'order': {
      'innerOuter': '内*外',
      'outerInner': '外*内',
    },
  },
  'coordinate.transformConstant': {
    'unit': {
      'cm': '厘米 (cm)',
      'm': '米 (m)',
      'mm': '毫米 (mm)',
      'px': '像素 (px)',
    },
    'matrixOrder': {
      rowMajor: '行主序 [a,b,tx,c,d,ty]',
      columnMajor: '列主序 [a,c,b,d,tx,ty]',
    },
  },
  'coordinate.transformPose': {
    'rotationDirection': {
      ccw: '逆时针为正（标准数学约定）',
      cw: '顺时针为正（图像模板约定）',
    },
    'angleRange': {
      signed180: '有符号 (-180, 180]',
      unsigned360: '无符号 [0, 360)',
    },
    'pixelConvention': {
      center: '像素中心（OpenCV/JLVision 整数坐标）',
      corner: '像素角点（整数网格角点）',
    },
    'distortionMode': {
      auto: '自动（按标定模型）',
      brownConrady: 'Brown-Conrady（径向/切向/薄棱镜）',
      fisheye: 'OpenCV 鱼眼（4 系数）',
      none: '无（已去畸变）',
    },
    'guidanceMode': {
      Manual: '手动',
      EyeToHand: '眼在手外（EyeToHand）',
      EyeInHand: '眼在手上（EyeInHand）',
    },
  },
  'coordinate.transformPoint': {
    'pixelConvention': {
      center: '像素中心（OpenCV/JLVision 整数坐标）',
      corner: '像素角点（整数网格角点）',
    },
    'distortionMode': {
      auto: '自动（按标定模型）',
      brownConrady: 'Brown-Conrady（径向/切向/薄棱镜）',
      fisheye: 'OpenCV 鱼眼（4 系数）',
      none: '无（已去畸变）',
    },
  },
  'coordinate.transformLine': {
    'lineKind': {
      auto: '自动（默认线段）',
      segment: '有限线段',
      infiniteLine: '无限直线',
    },
    'otherLineKind': {
      segment: '有限线段',
      infiniteLine: '无限直线',
    },
  },
  'coordinate.transformCoordinatePose': {
    'eulerOrder': {
      ZYX: 'ZYX（轴序 Z→Y→X）',
      XYZ: 'XYZ（轴序 X→Y→Z）',
      YXZ: 'YXZ（轴序 Y→X→Z）',
      ZXY: 'ZXY（轴序 Z→X→Y）',
      YZX: 'YZX（轴序 Y→Z→X）',
      XZY: 'XZY（轴序 X→Z→Y）',
    },
    'eulerConvention': {
      intrinsic: '内旋（随动体轴）',
      extrinsic: '外旋（固定轴）',
    },
    'guidanceMode': {
      Manual: '手动',
      EyeToHand: '眼在手外（EyeToHand）',
      EyeInHand: '眼在手上（EyeInHand）',
    },
  },
};
