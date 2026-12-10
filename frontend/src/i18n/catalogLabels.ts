// 语义键目录标签（2026-11-10 由旧英文键翻译表迁移）。
// 键是稳定标识（节点类型 / 参数名 / 选项值 / 变体值），不是英文显示文案：
// 后端改英文原文不会再丢失中文。新增节点或参数时在这里补条目；catalogLabels.test.ts 检查悬空键与覆盖率。

// 2026-12-10：按节点领域拆分为 labels/ 下的多个小字典，降低多人并行新增节点时的合并冲突。
// 导出名与类型保持不变；同键覆盖语义在拆分时已按“后者覆盖前者”去重。

import { parameterLabelsCalibration } from './labels/parameterLabels.calibration';
import { parameterLabelsCamera } from './labels/parameterLabels.camera';
import { parameterLabelsCollection } from './labels/parameterLabels.collection';
import { parameterLabelsColor } from './labels/parameterLabels.color';
import { parameterLabelsContour } from './labels/parameterLabels.contour';
import { parameterLabelsCoordinate } from './labels/parameterLabels.coordinate';
import { parameterLabelsDefect } from './labels/parameterLabels.defect';
import { parameterLabelsDevice } from './labels/parameterLabels.device';
import { parameterLabelsFeature } from './labels/parameterLabels.feature';
import { parameterLabelsFlow } from './labels/parameterLabels.flow';
import { parameterLabelsFrameset } from './labels/parameterLabels.frameset';
import { parameterLabelsGeometry } from './labels/parameterLabels.geometry';
import { parameterLabelsImage } from './labels/parameterLabels.image';
import { parameterLabelsInference } from './labels/parameterLabels.inference';
import { parameterLabelsJlvision } from './labels/parameterLabels.jlvision';
import { parameterLabelsLogic } from './labels/parameterLabels.logic';
import { parameterLabelsMatch } from './labels/parameterLabels.match';
import { parameterLabelsMeasure } from './labels/parameterLabels.measure';
import { parameterLabelsOutput } from './labels/parameterLabels.output';
import { parameterLabelsRecognition } from './labels/parameterLabels.recognition';
import { parameterLabelsRegion } from './labels/parameterLabels.region';
import { parameterLabelsRobot } from './labels/parameterLabels.robot';
import { parameterLabelsRoi } from './labels/parameterLabels.roi';
import { parameterLabelsScript } from './labels/parameterLabels.script';
import { parameterLabelsText } from './labels/parameterLabels.text';
import { parameterLabelsTolerance } from './labels/parameterLabels.tolerance';
import { parameterLabelsValue } from './labels/parameterLabels.value';
import { optionLabelsCalibration } from './labels/optionLabels.calibration';
import { optionLabelsCollection } from './labels/optionLabels.collection';
import { optionLabelsColor } from './labels/optionLabels.color';
import { optionLabelsContour } from './labels/optionLabels.contour';
import { optionLabelsCoordinate } from './labels/optionLabels.coordinate';
import { optionLabelsDefect } from './labels/optionLabels.defect';
import { optionLabelsDevice } from './labels/optionLabels.device';
import { optionLabelsFeature } from './labels/optionLabels.feature';
import { optionLabelsFlow } from './labels/optionLabels.flow';
import { optionLabelsGeometry } from './labels/optionLabels.geometry';
import { optionLabelsImage } from './labels/optionLabels.image';
import { optionLabelsInference } from './labels/optionLabels.inference';
import { optionLabelsJlvision } from './labels/optionLabels.jlvision';
import { optionLabelsLogic } from './labels/optionLabels.logic';
import { optionLabelsMatch } from './labels/optionLabels.match';
import { optionLabelsMeasure } from './labels/optionLabels.measure';
import { optionLabelsOutput } from './labels/optionLabels.output';
import { optionLabelsRecognition } from './labels/optionLabels.recognition';
import { optionLabelsRegion } from './labels/optionLabels.region';
import { optionLabelsRobot } from './labels/optionLabels.robot';
import { optionLabelsRoi } from './labels/optionLabels.roi';
import { optionLabelsText } from './labels/optionLabels.text';
import { optionLabelsTolerance } from './labels/optionLabels.tolerance';
import { optionLabelsValue } from './labels/optionLabels.value';

export const parameterLabels: Record<string, string> = {
  ...parameterLabelsCalibration,
  ...parameterLabelsCamera,
  ...parameterLabelsCollection,
  ...parameterLabelsColor,
  ...parameterLabelsContour,
  ...parameterLabelsCoordinate,
  ...parameterLabelsDefect,
  ...parameterLabelsDevice,
  ...parameterLabelsFeature,
  ...parameterLabelsFlow,
  ...parameterLabelsFrameset,
  ...parameterLabelsGeometry,
  ...parameterLabelsImage,
  ...parameterLabelsInference,
  ...parameterLabelsJlvision,
  ...parameterLabelsLogic,
  ...parameterLabelsMatch,
  ...parameterLabelsMeasure,
  ...parameterLabelsOutput,
  ...parameterLabelsRecognition,
  ...parameterLabelsRegion,
  ...parameterLabelsRobot,
  ...parameterLabelsRoi,
  ...parameterLabelsScript,
  ...parameterLabelsText,
  ...parameterLabelsTolerance,
  ...parameterLabelsValue,
};

export const optionLabels: Record<string, Record<string, Record<string, string>>> = {
  ...optionLabelsCalibration,
  ...optionLabelsCollection,
  ...optionLabelsColor,
  ...optionLabelsContour,
  ...optionLabelsCoordinate,
  ...optionLabelsDefect,
  ...optionLabelsDevice,
  ...optionLabelsFeature,
  ...optionLabelsFlow,
  ...optionLabelsGeometry,
  ...optionLabelsImage,
  ...optionLabelsInference,
  ...optionLabelsJlvision,
  ...optionLabelsLogic,
  ...optionLabelsMatch,
  ...optionLabelsMeasure,
  ...optionLabelsOutput,
  ...optionLabelsRecognition,
  ...optionLabelsRegion,
  ...optionLabelsRobot,
  ...optionLabelsRoi,
  ...optionLabelsText,
  ...optionLabelsTolerance,
  ...optionLabelsValue,
};

export const variantLabels: Record<string, Record<string, Record<string, string>>> = {
  'output.saveImage': {
    'path': {
      'fixed': '完整文件路径',
      'template': '基础路径（仅目录与扩展名）',
      'timestamp': '基础路径（文件名前缀 + 时间戳）',
    },
  },
};
