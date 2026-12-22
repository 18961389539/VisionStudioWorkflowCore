/** 三维带坐标系位姿：平移 X/Y/Z + 规范单位四元数（w,x,y,z，Hamilton，主动旋转）。 */
export type CoordinatePose3D = {
  x: number;
  y: number;
  z: number;
  qw: number;
  qx: number;
  qy: number;
  qz: number;
  frame: string;
  unit: string;
  timestamp?: string | null;
  valid?: boolean;
  uncertainty?: {
    sigmaX: number;
    sigmaY?: number;
    sigmaZ?: number;
    confidence?: number | null;
  } | null;
};

/** 三维带坐标系直线/线段：两个带 frame/unit 的 CoordinatePoint3D 端点。 */
export type CoordinateLine3D = {
  start: VisionCoordinatePoint3D;
  end: VisionCoordinatePoint3D;
};

/** UI 视图：数值收窄为 number；后端 sourceUnit 暂未消费，matrix 可空。 */
export type VisionTransform2D = {
  sourceFrame: string;
  targetFrame: string;
  targetUnit: string;
  h00: number; h01: number; h02: number;
  h10: number; h11: number; h12: number;
  h20: number; h21: number; h22: number;
  matrix?: number[] | null;
};

export type VisionTransform3D = {
  sourceFrame: string;
  targetFrame: string;
  unit: string;
  /** Row-major 4x4 homogeneous matrix. */
  matrix: number[];
};

export type VisionCoordinatePoint3D = {
  x: number;
  y: number;
  z: number;
  frame: string;
  unit: string;
  timestamp?: string | null;
  valid?: boolean;
  uncertainty?: {
    sigmaX: number;
    sigmaY?: number;
    sigmaZ?: number;
    confidence?: number | null;
  } | null;
};

export type CalibrationScaleCheckPair = {
  index: number;
  imageAx: number;
  imageAy: number;
  imageBx: number;
  imageBy: number;
  knownLength: number;
  enabled?: boolean;
};
