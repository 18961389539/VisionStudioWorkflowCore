import { describe, expect, it } from 'vitest';
import { iconForNodeType } from '../components/NodeCategoryIcon';
import { fallbackCatalogRaw } from '../domain/catalog';
import { nodeCategory } from '../editor/toolboxModel';

describe('node icon mapping', () => {
  it('distinguishes the image tools that used to share one generic category icon', () => {
    expect(iconForNodeType('image.acquire')).toBe('camera');
    expect(iconForNodeType('image.synthetic')).toBe('sparkles');
    expect(iconForNodeType('image.threshold')).toBe('threshold');
    expect(iconForNodeType('image.crop')).toBe('crop');
    expect(iconForNodeType('image.colorConvert')).toBe('palette');
    expect(iconForNodeType('region.fromRange')).toBe('palette');
  });
  it('uses purpose-specific icons across inspection and workflow steps', () => {
    expect(iconForNodeType('measure.grayHistogram')).toBe('histogram');
    expect(iconForNodeType('measure.caliperLine')).toBe('caliper');
    expect(iconForNodeType('region.skeleton')).toBe('skeleton');
    expect(iconForNodeType('flow.forEach')).toBe('loop');
    expect(iconForNodeType('flow.parallel')).toBe('parallel');
    expect(iconForNodeType('recognition.barcode')).toBe('barcode');
  });
  it('maps every advanced JLVision and defect node to a purpose-specific icon', () => {
    expect(iconForNodeType('jlvision.contourOp')).toBe('contour');
    expect(iconForNodeType('jlvision.dxfImport')).toBe('file');
    expect(iconForNodeType('jlvision.dxfExport')).toBe('file');
    expect(iconForNodeType('jlvision.featureExtract')).toBe('edge');
    expect(iconForNodeType('defect.referenceCompare')).toBe('compare');
    expect(iconForNodeType('jlvision.geometry')).toBe('corner');
    expect(iconForNodeType('jlvision.homMat')).toBe('transform');
    expect(iconForNodeType('jlvision.matrixOp')).toBe('grid');
    expect(iconForNodeType('jlvision.measure1d')).toBe('caliper');
    expect(iconForNodeType('jlvision.contourFeature')).toBe('contour');
    expect(iconForNodeType('jlvision.regionFeature')).toBe('histogram');
    expect(iconForNodeType('jlvision.imageOp')).toBe('sliders');
    expect(iconForNodeType('jlvision.threshold')).toBe('threshold');
    expect(iconForNodeType('jlvision.restoration')).toBe('sharpen');
    expect(iconForNodeType('jlvision.surface')).toBe('surface');
    expect(iconForNodeType('jlvision.regionOp')).toBe('region');
    expect(iconForNodeType('jlvision.regionAnalysis')).toBe('detections');
    expect(iconForNodeType('jlvision.segmentation')).toBe('mask');
    expect(iconForNodeType('jlvision.worldPlaneDirect')).toBe('perspective');
    expect(iconForNodeType('jlvision.worldPlaneMap')).toBe('grid');
    expect(iconForNodeType('jlvision.worldPlaneApply')).toBe('perspective');
    expect(iconForNodeType('jlvision.worldPlaneContour')).toBe('contour');
  });
  it('never falls back to the plugin icon for a builtin catalog node', () => {
    const pluginFallbacks = fallbackCatalogRaw
      .filter((item) => !item.type.startsWith('plugin.') && iconForNodeType(item.type) === 'puzzle')
      .map((item) => item.type);
    expect(pluginFallbacks).toEqual([]);
  });
  it('gives advanced JLVision and defect nodes a real category presentation', () => {
    for (const type of ['jlvision.worldPlaneDirect', 'jlvision.geometry', 'jlvision.measure1d', 'jlvision.imageOp',
      'jlvision.contourOp', 'jlvision.regionOp', 'defect.referenceCompare']) {
      expect(nodeCategory(type)).not.toBe('plugin');
    }
    expect(nodeCategory('jlvision.worldPlaneDirect')).toBe('calibration');
    expect(nodeCategory('jlvision.geometry')).toBe('geometry');
    expect(nodeCategory('jlvision.measure1d')).toBe('measurement');
    expect(nodeCategory('jlvision.imageOp')).toBe('preprocess');
    expect(nodeCategory('jlvision.contourOp')).toBe('feature');
    expect(nodeCategory('jlvision.regionOp')).toBe('feature');
    expect(nodeCategory('defect.referenceCompare')).toBe('measurement');
  });
  it('matches node types case-insensitively and retains category fallbacks', () => {
    expect(iconForNodeType('IMAGE.SYNTHETIC')).toBe('sparkles');
    expect(iconForNodeType('camera.vendorCapture')).toBe('camera');
    expect(iconForNodeType('vendor.specialWidget')).toBe('puzzle');
  });
  // P1（2026-12-11）：曾经误导或过度堆叠的映射。哈希点阵移除后，语义图形是唯一的区分信号，
  // 映射错误会直接变成"图标说的和节点做的不一样"。
  it('does not overload deviceWrite, grid, branch or file with unrelated semantics', () => {
    expect(iconForNodeType('output.httpRequest')).toBe('network');
    expect(iconForNodeType('device.tcpRequest')).toBe('network');
    expect(iconForNodeType('device.udpMessage')).toBe('network');
    expect(iconForNodeType('device.serialPort')).toBe('device');
    expect(iconForNodeType('output.database')).toBe('database');
    expect(iconForNodeType('flow.break')).toBe('exit');
    expect(iconForNodeType('image.load')).toBe('image');
    expect(iconForNodeType('device.readTable')).toBe('grid');
    // 保留的同义复用：写 PLC 仍是写设备、卷积核/矩阵/读表仍是网格、DXF 仍是文件。
    expect(iconForNodeType('device.writeTag')).toBe('deviceWrite');
    expect(iconForNodeType('jlvision.dxfImport')).toBe('file');
    expect(iconForNodeType('jlvision.dxfExport')).toBe('file');
  });
  // 标定域曾有四个节点全落 grid（detectBoard/charuco/planar/dualCamera 走前缀兜底），扫视时无法区分。
  it('tells calibration board detection, dual-camera extrinsics and planar calibration apart', () => {
    expect(iconForNodeType('calibration.detectBoard')).toBe('dotgrid');
    expect(iconForNodeType('calibration.charuco')).toBe('dotgrid');
    expect(iconForNodeType('calibration.dualCameraExtrinsics')).toBe('stereo');
    expect(iconForNodeType('calibration.planar')).toBe('plane');
    // 板检测移出 grid 后，网格仍留给同义的卷积核/矩阵。
    expect(iconForNodeType('image.convolve')).toBe('grid');
    expect(iconForNodeType('jlvision.matrixOp')).toBe('grid');
  });
  // 第二轮拆分：defect 热力图/趋势/导出、频域滤波、异常分数、传送带曾分别落 ruler/histogram/target/transform。
  it('splits defect, frequency-domain, anomaly and conveyor nodes off unrelated glyphs', () => {
    expect(iconForNodeType('defect.heatmap')).toBe('heatmap');
    expect(iconForNodeType('defect.trend')).toBe('trend');
    expect(iconForNodeType('defect.dataset')).toBe('export');
    expect(iconForNodeType('defect.filter')).toBe('sliders');
    expect(iconForNodeType('defect.edgeDefect')).toBe('edge');
    expect(iconForNodeType('image.fftFilter')).toBe('wave');
    expect(iconForNodeType('image.contrastNormalize')).toBe('sliders');
    expect(iconForNodeType('output.exportResult')).toBe('export');
    expect(iconForNodeType('inference.anomaly')).toBe('alert');
    expect(iconForNodeType('calibration.conveyor')).toBe('conveyor');
    // 缺陷几何测量是真测量，保留在 ruler；同义簇仍在。
    expect(iconForNodeType('defect.geometry')).toBe('ruler');
    expect(iconForNodeType('measure.grayHistogram')).toBe('histogram');
    expect(iconForNodeType('match.template')).toBe('target');
  });
});
