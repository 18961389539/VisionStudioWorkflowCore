/** 仅用于空/占位 JSON 字段的入门示例；插入后由用户替换为现场数据。 */
export const jsonExamples: Readonly<Record<string, string>> = {
  'measure.metrologyModel.modelJson': JSON.stringify({
    schemaVersion: 1, modelId: 'plate', modelVersion: '1.0.0', unit: 'mm', frameId: 'part', frameFamily: 'part', handedness: 'right', partId: 'PN',
    features: [
      { id: 'edge', kind: 'line', frameId: 'part', frameFamily: 'part', unit: 'mm', handedness: 'right', partId: 'PN', qualityPassed: true, x: 0, y: 0, x2: 10, y2: 0 },
      { id: 'stop', kind: 'point', frameId: 'part', frameFamily: 'part', unit: 'mm', handedness: 'right', partId: 'PN', qualityPassed: true, x: 4, y: 0 },
      { id: 'hole', kind: 'circle', frameId: 'part', frameFamily: 'part', unit: 'mm', handedness: 'right', partId: 'PN', qualityPassed: true, x: 4, y: 2, radius: 5.015, uncertainty: 0.002 }
    ],
    datums: [
      { id: 'A', priority: 'A', kind: 'line', featureId: 'edge' },
      { id: 'B', priority: 'B', kind: 'point', featureId: 'stop' }
    ],
    items: [{ name: 'HoleDiameter', kind: 'bilateral', featureId: 'hole', nominal: 10, lowerTolerance: -0.05, upperTolerance: 0.05 }]
  }, null, 2),
  'measure.metrology.objects': JSON.stringify([
    { type: 'circle', name: 'hole', row: 240, column: 320, radius: 80, measureLength1: 20, measureLength2: 5 },
    { type: 'line', name: 'topEdge', rowBegin: 120, columnBegin: 80, rowEnd: 120, columnEnd: 560 }
  ], null, 2),
  'calibration.planar.pairsJson': JSON.stringify([
    { imageX: 200, imageY: 150, worldX: 0, worldY: 0 },
    { imageX: 600, imageY: 150, worldX: 50, worldY: 0 },
    { imageX: 1000, imageY: 150, worldX: 100, worldY: 0 },
    { imageX: 200, imageY: 450, worldX: 0, worldY: 50 },
    { imageX: 600, imageY: 450, worldX: 50, worldY: 50 },
    { imageX: 1000, imageY: 450, worldX: 100, worldY: 50 },
    { imageX: 200, imageY: 750, worldX: 0, worldY: 100 },
    { imageX: 600, imageY: 750, worldX: 50, worldY: 100 },
    { imageX: 1000, imageY: 750, worldX: 100, worldY: 100 }
  ], null, 2),
  'calibration.handEye2D.samplesJson': JSON.stringify({
    samples: [
      { robot: { x: 0, y: 0, thetaDeg: 0 }, vision: { x: 0, y: 0, thetaDeg: 0 } },
      { robot: { x: 100, y: 0, thetaDeg: 10 }, vision: { x: 10, y: 5, thetaDeg: 8 } },
      { robot: { x: 0, y: 100, thetaDeg: -10 }, vision: { x: -5, y: 12, thetaDeg: -9 } },
      { robot: { x: 100, y: 100, thetaDeg: 20 }, vision: { x: 8, y: 18, thetaDeg: 17 } }
    ]
  }, null, 2),
  'calibration.cameraIntrinsics.calibrationDataJson': JSON.stringify({
    imageWidth: 1280,
    imageHeight: 960,
    views: [
      { objectPoints: [[0, 0, 0], [10, 0, 0], [10, 10, 0], [0, 10, 0]], imagePoints: [[400, 300], [500, 300], [500, 400], [400, 400]] },
      { objectPoints: [[0, 0, 0], [10, 0, 0], [10, 10, 0], [0, 10, 0]], imagePoints: [[380, 320], [520, 310], [530, 430], [390, 440]] },
      { objectPoints: [[0, 0, 0], [10, 0, 0], [10, 10, 0], [0, 10, 0]], imagePoints: [[420, 280], [540, 290], [550, 410], [410, 430]] }
    ]
  }, null, 2)
};

const extraJsonParameters = new Set([
  'measure.metrology.objects',
  'jlvision.worldPlaneDirect.cameraParameters',
  'jlvision.worldPlaneDirect.worldPoseJson',
  'jlvision.worldPlaneMap.cameraParameters',
  'jlvision.worldPlaneMap.worldPoseJson',
  'jlvision.worldPlaneContour.cameraParameters',
  'jlvision.worldPlaneContour.worldPoseJson',
  'jlvision.worldPlaneApply.cameraParameters'
]);

export function isJsonParameter(type: string, parameter: string): boolean {
  return /json$/i.test(parameter) || extraJsonParameters.has(`${type}.${parameter}`);
}

export function jsonExampleFor(type: string, parameter: string): string | undefined {
  return jsonExamples[`${type}.${parameter}`];
}
