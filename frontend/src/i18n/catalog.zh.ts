/**
 * 中文目录词表（按需加载）。
 *
 * 2026-12-10：按节点领域拆分为 zh/ 下的多个字典，本文件只负责汇总与安装。
 * 这些表只在 lang === 'zh' 时需要；本文件只能通过 dynamic import 加载（main.tsx 首屏 / I18nProvider 切换语言）；
 * 静态 import 会把整份词表重新打进首屏 chunk。
 */

import { optionLabels, parameterLabels, variantLabels } from './catalogLabels';
import { installCatalogData } from './catalog';
import * as jlvision from './zh/jlvision';
import * as measure from './zh/measure';
import * as geometry from './zh/geometry';
import * as image from './zh/image';
import * as region from './zh/region';
import * as contour from './zh/contour';
import * as text from './zh/text';
import * as calibration from './zh/calibration';
import * as defect from './zh/defect';
import * as feature from './zh/feature';
import * as match from './zh/match';
import * as roi from './zh/roi';
import * as tolerance from './zh/tolerance';
import * as recognition from './zh/recognition';
import * as inference from './zh/inference';
import * as flow from './zh/flow';
import * as device from './zh/device';
import * as output from './zh/output';
import * as collection from './zh/collection';
import * as value from './zh/value';
import * as logic from './zh/logic';
import * as frameset from './zh/frameset';
import * as camera from './zh/camera';
import * as coordinate from './zh/coordinate';
import * as robot from './zh/robot';
import * as color from './zh/color';
import * as script from './zh/script';
import * as common from './zh/common';
import * as newCapabilities from './zh/newCapabilities';
import {
  sharedNodeDescriptions, sharedNodeNames, sharedOptionLabels, sharedParameterDescriptions,
  sharedParameterGroups, sharedParameterLabels, sharedPortNames
} from './zh/sharedCatalogFallback';

export const nodeNames: Record<string, string> = {
  ...jlvision.nodeNames,
  ...measure.nodeNames,
  ...geometry.nodeNames,
  ...image.nodeNames,
  ...region.nodeNames,
  ...contour.nodeNames,
  ...text.nodeNames,
  ...calibration.nodeNames,
  ...defect.nodeNames,
  ...feature.nodeNames,
  ...match.nodeNames,
  ...roi.nodeNames,
  ...tolerance.nodeNames,
  ...recognition.nodeNames,
  ...inference.nodeNames,
  ...flow.nodeNames,
  ...device.nodeNames,
  ...output.nodeNames,
  ...collection.nodeNames,
  ...value.nodeNames,
  ...logic.nodeNames,
  ...frameset.nodeNames,
  ...camera.nodeNames,
  ...coordinate.nodeNames,
  ...robot.nodeNames,
  ...color.nodeNames,
  ...script.nodeNames,
  ...common.nodeNames,
  ...newCapabilities.nodeNames,
  ...sharedNodeNames,
};

export const categories: Record<string, string> = {
  ...jlvision.categories,
  ...measure.categories,
  ...geometry.categories,
  ...image.categories,
  ...region.categories,
  ...contour.categories,
  ...text.categories,
  ...calibration.categories,
  ...defect.categories,
  ...feature.categories,
  ...match.categories,
  ...roi.categories,
  ...tolerance.categories,
  ...recognition.categories,
  ...inference.categories,
  ...flow.categories,
  ...device.categories,
  ...output.categories,
  ...collection.categories,
  ...value.categories,
  ...logic.categories,
  ...frameset.categories,
  ...camera.categories,
  ...coordinate.categories,
  ...robot.categories,
  ...color.categories,
  ...script.categories,
  ...common.categories,
};

export const parameterGroups: Record<string, string> = {
  ...jlvision.parameterGroups,
  ...measure.parameterGroups,
  ...geometry.parameterGroups,
  ...image.parameterGroups,
  ...region.parameterGroups,
  ...contour.parameterGroups,
  ...text.parameterGroups,
  ...calibration.parameterGroups,
  ...defect.parameterGroups,
  ...feature.parameterGroups,
  ...match.parameterGroups,
  ...roi.parameterGroups,
  ...tolerance.parameterGroups,
  ...recognition.parameterGroups,
  ...inference.parameterGroups,
  ...flow.parameterGroups,
  ...device.parameterGroups,
  ...output.parameterGroups,
  ...collection.parameterGroups,
  ...value.parameterGroups,
  ...logic.parameterGroups,
  ...frameset.parameterGroups,
  ...camera.parameterGroups,
  ...coordinate.parameterGroups,
  ...robot.parameterGroups,
  ...color.parameterGroups,
  ...script.parameterGroups,
  ...common.parameterGroups,
  ...sharedParameterGroups,
};

export const portNames: Record<string, string> = {
  replay: '回放',
  ...jlvision.portNames,
  ...measure.portNames,
  ...geometry.portNames,
  ...image.portNames,
  ...region.portNames,
  ...contour.portNames,
  ...text.portNames,
  ...calibration.portNames,
  ...defect.portNames,
  ...feature.portNames,
  ...match.portNames,
  ...roi.portNames,
  ...tolerance.portNames,
  ...recognition.portNames,
  ...inference.portNames,
  ...flow.portNames,
  ...device.portNames,
  ...output.portNames,
  ...collection.portNames,
  ...value.portNames,
  ...logic.portNames,
  ...frameset.portNames,
  ...camera.portNames,
  ...coordinate.portNames,
  ...robot.portNames,
  ...color.portNames,
  ...script.portNames,
  ...common.portNames,
  ...newCapabilities.portNames,
  ...sharedPortNames,
};

export const descriptions: Record<string, string> = {
  ...jlvision.descriptions,
  ...measure.descriptions,
  ...geometry.descriptions,
  ...image.descriptions,
  ...region.descriptions,
  ...contour.descriptions,
  ...text.descriptions,
  ...calibration.descriptions,
  ...defect.descriptions,
  ...feature.descriptions,
  ...match.descriptions,
  ...roi.descriptions,
  ...tolerance.descriptions,
  ...recognition.descriptions,
  ...inference.descriptions,
  ...flow.descriptions,
  ...device.descriptions,
  ...output.descriptions,
  ...collection.descriptions,
  ...value.descriptions,
  ...logic.descriptions,
  ...frameset.descriptions,
  ...camera.descriptions,
  ...coordinate.descriptions,
  ...robot.descriptions,
  ...color.descriptions,
  ...script.descriptions,
  ...common.descriptions,
  ...newCapabilities.descriptions,
  ...sharedNodeDescriptions,
};

export const parameterDescriptions: Record<string, string> = {
  ...jlvision.parameterDescriptions,
  ...measure.parameterDescriptions,
  ...geometry.parameterDescriptions,
  ...image.parameterDescriptions,
  ...region.parameterDescriptions,
  ...contour.parameterDescriptions,
  ...text.parameterDescriptions,
  ...calibration.parameterDescriptions,
  ...defect.parameterDescriptions,
  ...feature.parameterDescriptions,
  ...match.parameterDescriptions,
  ...roi.parameterDescriptions,
  ...tolerance.parameterDescriptions,
  ...recognition.parameterDescriptions,
  ...inference.parameterDescriptions,
  ...flow.parameterDescriptions,
  ...device.parameterDescriptions,
  ...output.parameterDescriptions,
  ...collection.parameterDescriptions,
  ...value.parameterDescriptions,
  ...logic.parameterDescriptions,
  ...frameset.parameterDescriptions,
  ...camera.parameterDescriptions,
  ...coordinate.parameterDescriptions,
  ...robot.parameterDescriptions,
  ...color.parameterDescriptions,
  ...script.parameterDescriptions,
  ...common.parameterDescriptions,
  ...newCapabilities.parameterDescriptions,
};

export const statusNames: Record<string, string> = {
  ...jlvision.statusNames,
  ...measure.statusNames,
  ...geometry.statusNames,
  ...image.statusNames,
  ...region.statusNames,
  ...contour.statusNames,
  ...text.statusNames,
  ...calibration.statusNames,
  ...defect.statusNames,
  ...feature.statusNames,
  ...match.statusNames,
  ...roi.statusNames,
  ...tolerance.statusNames,
  ...recognition.statusNames,
  ...inference.statusNames,
  ...flow.statusNames,
  ...device.statusNames,
  ...output.statusNames,
  ...collection.statusNames,
  ...value.statusNames,
  ...logic.statusNames,
  ...frameset.statusNames,
  ...camera.statusNames,
  ...coordinate.statusNames,
  ...robot.statusNames,
  ...color.statusNames,
  ...script.statusNames,
  ...common.statusNames,
};

installCatalogData({
  nodeNames, categories, parameterGroups, portNames, descriptions, parameterDescriptions, statusNames,
  parameterLabels: { ...parameterLabels, ...newCapabilities.parameterLabels },
  optionLabels: (() => {
    const merged: Record<string, Record<string, Record<string, string>>> = { ...optionLabels };
    for (const [nt, byParam] of Object.entries(newCapabilities.optionLabels)) {
      merged[nt] = { ...merged[nt] };
      for (const [pn, byVal] of Object.entries(byParam)) {
        merged[nt][pn] = { ...byVal, ...merged[nt][pn] };
      }
    }
    return merged;
  })(),
  variantLabels,
  sharedParameterLabels, sharedParameterDescriptions, sharedOptionLabels,
  preferredOptionSuffix: '（推荐 {0}）'
});

for (const key of ["image.topHat","image.bottomHat","image.morphGradient","region.skeleton.unionFirst","region.boundary.boundaryMode","region.boundary.unionFirst","region.convexHull.unionFirst","image.morphGradient.kernelHeight","image.morphGradient.kernelWidth","image.bottomHat.kernelHeight","image.bottomHat.kernelWidth","image.topHat.kernelHeight","image.topHat.kernelWidth","region.fromColorRange","image.grayscale","text.match","text.regex","inference.anomaly.scoreOutputName","inference.anomaly.mapOutputName","inference.anomaly.mapLayout","inference.anomaly.useSeparateMapThreshold","inference.anomaly.mapThreshold","inference.anomaly.thresholdMode","inference.anomaly.scoreMargin","inference.anomaly.minAnomalyAreaFraction","inference.anomaly.minMapRange","measure.blob","image.threshold.adaptive","image.blur.gaussian","image.blur.median","image.threshold.otsu","region.fromThreshold"]) delete descriptions[key];
for (const key of ["coordinate.point.requireFinite","coordinate.pose.requireFinite","coordinate.poseToTransform.requireFinite","value.arithmetic.overflowPolicy","image.grayscale.weights","match.shape.levelPolicy","region.fromColorRange.space","text.regex.pattern","region.fromThreshold.minGray","region.fromThreshold.maxGray","image.blur.median.borderType","image.blur.gaussian.borderType","match.template.scoreMapPolicy","match.template.peakPolicy","match.template.maskPolicy","match.shape.signatureSamples","measure.blob.minArea","image.grayscale.mode","feature.line.confidence","inference.detection.layout.yolov5","text.regex.fullMatch","text.regex.ignoreCase","text.regex.trim","text.regex.allowEmpty","text.regex.minMatchedLength","region.fromColorRange.min1","region.fromColorRange.max1","region.fromColorRange.min2","region.fromColorRange.max2","region.fromColorRange.min3","region.fromColorRange.max3","text.match.text","text.match.expected","text.match.mode","text.match.ignoreCase","text.match.trim","text.match.allowEmpty","camera.syncCapture.failOnEmptyGroup","logic.boolean.strictMissingB","robot.j4TcpCompensation.handedness","robot.j4TcpCompensation.outputMode","text.regex.matchMode","text.regex.emptyInputPolicy","text.regex.multiline","text.regex.singleline","flow.parallel.expectedBranches","robot.currentPose.requireFinite","robot.currentPose.maxAgeMs","robot.currentPose.frame","robot.currentPose.unit","region.fromRoi.fillValue","region.fromRoi.requireInsideCanvas","device.readTag.defaultValue","device.readTag.allowMissing","device.writeVisionResult.includeDiagnostics","device.writeVisionResult.maxPayloadBytes","device.writeTag.verifyWrite","device.writeTag.writeTimeoutMs","robot.guidance2d.requireFinite","robot.guidance2d.maxTranslation","text.match.timeoutMs","text.match.captureGroups","text.regex.timeoutMs","text.regex.maxMatches","output.httpRequest.followRedirects","frameset.image.required","frameset.image.fallbackIndex","camera.syncCapture.maxSkewMs","robot.executeTarget.requireFinite","robot.j4TcpCompensation.requireFinite","image.topHat.kernelWidth","image.topHat.kernelHeight","image.topHat.emptyPolicy","image.dynamicThreshold.diagnosticsLevel","image.register.metric","image.threshold.adaptive.blockSize","image.threshold.adaptive.c","image.threshold.adaptive.method","image.threshold.adaptive.invert","image.bottomHat.kernelWidth","image.bottomHat.kernelHeight","image.bottomHat.emptyPolicy","image.blur.gaussian.kernelSize","image.blur.gaussian.sigmaX","image.blur.gaussian.sigmaY","image.blur.median.kernelSize","image.morphGradient.kernelWidth","image.morphGradient.kernelHeight","image.morphGradient.emptyPolicy","image.illuminationNormalize.emptyPolicy","image.threshold.otsu.invert","image.sharpen.emptyPolicy","feature.edge.method","geometry.angle.unit","geometry.angle.orientation","measure.perpendicularity.maxAngleErrorDeg","measure.roundness.reference","region.fromColorRange.emptyPolicy"]) delete parameterDescriptions[key];
