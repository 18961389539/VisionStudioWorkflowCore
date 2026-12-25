import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import NodeExecutionResult from '../components/NodeExecutionResult';
import type { NodeCatalogItem, RunResult } from '../domain/types';

const catalog: NodeCatalogItem = {
  type: 'measure.caliperLine', displayName: '卡尺找线', category: 'Measurement', pluginId: 'builtin',
  inputs: [], outputs: [{ name: 'found', dataType: 'Boolean' }], parameters: []
};

function result(found: boolean, reason: string): RunResult {
  return {
    runId: 'run-1', success: true, totalDurationMs: 1, previewAvailable: false,
    nodeReports: [{ nodeId: 'caliper', nodeType: catalog.type, success: true, durationMs: 1,
      summary: { found, reason }, outputs: { found: { type: 'Boolean', display: String(found), value: found } } }]
  };
}

function failedResult(error: string): RunResult {
  const run = result(false, 'execution-error');
  run.success = false;
  run.nodeReports[0] = { ...run.nodeReports[0], success: false, error };
  return run;
}

function mount(type = catalog.type, runResult = result(false, 'too-few-edge-points'), parameters = catalog.parameters) {
  const selectedCatalog = { ...catalog, type, parameters };
  return render(<NodeExecutionResult nodeId="caliper" catalog={selectedCatalog} result={runResult} stale={false}
    expanded onExpandedChange={() => {}} />);
}

afterEach(cleanup);

it('lists the participating cameras from a fusion report even when output ports are present', () => {
  const run = result(true, 'ok');
  run.nodeReports[0].nodeType = 'image.fuse';
  run.nodeReports[0].summary = { cameraIds: ['camera-a', 'camera-b'] };
  mount('image.fuse', run);
  expect(screen.getByText('参与融合的相机')).toBeTruthy();
  expect(screen.getByText('camera-a、camera-b')).toBeTruthy();
});

it('shows a result-store conflict warning for a successful reuse', () => {
  const run = result(true, 'ok');
  run.nodeReports[0].nodeType = 'output.database';
  run.nodeReports[0].summary = { reused: true, idempotencyConflict: true };
  mount('output.database', run);
  expect(screen.getByText('幂等冲突')).toBeTruthy();
  expect(screen.getByText('结果落库发生幂等冲突')).toBeTruthy();
  expect(screen.getByText(/已保留并返回首条记录/)).toBeTruthy();
});

it('identifies an unverified legacy barcode verdict and shows how to enable decode verification', () => {
  const run = result(true, 'ok');
  run.nodeReports[0].nodeType = 'recognition.barcodeQuality';
  run.nodeReports[0].summary = { decodeStatus: 'unverified', warning: 'Legacy grading with no decode result' };
  mount('recognition.barcodeQuality', run);
  expect(screen.getByText('条码解码未验证')).toBeTruthy();
  expect(screen.getByText(/兼容策略，仍可输出判定/)).toBeTruthy();
});

describe('NodeExecutionResult measurement status', () => {
  it('explains when an optical profile fails the input gap check', () => {
    const run = result(false, 'profile-input-gap-exceeded');
    run.nodeReports[0].summary.maxObservedInputGap = 4;
    mount('measure.profileFilter', run);
    expect(screen.getByText(/最大间距超过设定上限/)).toBeTruthy();
  });

  it('shows the roughness kernel and short-window Rz indicators', () => {
    const run = result(true, 'ok');
    run.nodeReports[0].summary = { found: true, kernelTruncated: true, rzSamplingLengths: 0 };
    mount('measure.roughness', run);
    expect(screen.getByText('轮廓长度限制了高斯核')).toBeTruthy();
    expect(screen.getByText('Rz 采用整段峰谷差')).toBeTruthy();
  });

  it('distinguishes a rejected interval from a rejected nominal', () => {
    const run = result(true, 'ok');
    run.nodeReports[0].summary = { found: true, gateEnabled: true, gateMode: 'interval', withinTolerance: false };
    mount('tolerance.stackup', run);
    expect(screen.getByText('计算区间至少有一端越界。')).toBeTruthy();
  });

  it.each([
    ['contours-intersect-or-touch', '内外轮廓相交或接触'],
    ['normal-pairing-failed', '部分法向测量线再次穿过孔洞'],
    ['sample-budget-exceeded', '采样数量超出上限']
  ])('explains invalid contour thickness result %s', (reason, message) => {
    mount('measure.contourThickness', result(false, reason));
    expect(screen.getByText('未找到有效结果')).toBeTruthy();
    expect(screen.getByText(new RegExp(message))).toBeTruthy();
  });
  it('separates a valid thickness measurement from a failed tolerance verdict', () => {
    const run = result(true, 'ok');
    run.nodeReports[0].summary = { found: true, withinTolerance: false, minThickness: 14, maxThickness: 40 };
    mount('measure.contourThickness', run);
    expect(screen.getByText('壁厚超出公差')).toBeTruthy();
    expect(screen.queryByText('未找到有效结果')).toBeNull();
    expect(screen.getByLabelText('关键测量结果').textContent).toContain('最小壁厚 14');
  });
  it.each([
    ['no-edge-pair-above-threshold', '没有找到完整的两侧边缘'],
    ['no-pair-within-width-range', '已找到边缘对，但宽度均超出范围']
  ])('explains paired-edge failure %s', (reason, message) => {
    mount('measure.caliperWidth', result(false, reason));
    expect(screen.getByText('未找到有效结果')).toBeTruthy();
    expect(screen.getByText(new RegExp(message))).toBeTruthy();
  });
  it('shows a warning and a useful reason when the caliper ran but found too few edges', () => {
    mount();

    expect(screen.getByText('未找到有效结果')).toBeTruthy();
    expect(screen.getByText('节点已运行，但未检出目标')).toBeTruthy();
    expect(screen.getByText(/找到的边缘点不足 3 个，无法拟合/)).toBeTruthy();
    expect(screen.queryByText('执行成功')).toBeNull();
  });

  it('explains the minimum-valid-caliper gate and shows the fitted count', () => {
    const strictResult = result(false, 'insufficient-valid-calipers');
    strictResult.nodeReports[0].summary = {
      found: false, reason: 'insufficient-valid-calipers', sampleCount: 7, minValidCalipers: 8,
      rejectedCalipers: 2, ignoredByFit: 1
    };
    mount('measure.caliperLine', strictResult);

    expect(screen.getByText(/拟合后保留的有效卡尺数低于“最少有效卡尺数”/)).toBeTruthy();
    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('有效采样数 7');
    expect(summary.textContent).toContain('最少有效卡尺数 8');

    cleanup();
    const circleResult = result(false, 'insufficient-valid-calipers');
    circleResult.nodeReports[0].nodeType = 'measure.caliperCircle';
    circleResult.nodeReports[0].summary = {
      found: false, reason: 'insufficient-valid-calipers', sampleCount: 5, minValidCalipers: 6,
      rejectedSpokes: 4, ignoredByFit: 1
    };
    mount('measure.caliperCircle', circleResult);
    expect(screen.getByLabelText('关键测量结果').textContent).toContain('有效采样数 5');
    expect(screen.getByLabelText('关键测量结果').textContent).toContain('最少有效卡尺数 6');
  });

  it('explains when a fit exceeds its configured quality limit and shows both values', () => {
    const strictResult = result(false, 'fit-error-exceeds-tolerance');
    strictResult.nodeReports[0].summary = {
      found: false, reason: 'fit-error-exceeds-tolerance', fitError: 1.24, maxFitError: 0.8, sampleCount: 9
    };
    mount('measure.caliperLine', strictResult);

    expect(screen.getByText(/最终拟合误差超过“最大拟合误差”门槛/)).toBeTruthy();
    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('拟合误差 1.24');
    expect(summary.textContent).toContain('最大拟合误差 0.8');
  });

  it('shows the nominal radius and tolerance beside a rejected circle fit', () => {
    const circleResult = result(false, 'fitted-radius-outside-tolerance');
    circleResult.nodeReports[0].nodeType = 'measure.caliperCircle';
    circleResult.nodeReports[0].summary = {
      found: false, reason: 'fitted-radius-outside-tolerance', fittedRadius: 14.2,
      nominalRadius: 12, radiusDelta: 2.2, fitRadiusTolerance: 1
    };
    mount('measure.caliperCircle', circleResult);

    expect(screen.getByText(/半径超出允许偏差/)).toBeTruthy();
    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('拟合半径 14.2');
    expect(summary.textContent).toContain('标称半径 12');
    expect(summary.textContent).toContain('半径偏差 2.2');
    expect(summary.textContent).toContain('拟合半径公差 1');
  });

  it('shows how many circle spokes exceeded the configured radius deviation', () => {
    const circleResult = result(false, 'all-spokes-exceed-max-radius-deviation');
    circleResult.nodeReports[0].nodeType = 'measure.caliperCircle';
    circleResult.nodeReports[0].summary = {
      found: false, reason: 'all-spokes-exceed-max-radius-deviation',
      spokesWithEdgeCandidate: 24, rejectedByDeviation: 24, maxRadiusDeviation: 2
    };
    mount('measure.caliperCircle', circleResult);

    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('含边缘候选卡尺数 24');
    expect(summary.textContent).toContain('半径偏差剔除数 24');
    expect(summary.textContent).toContain('最大半径偏差 2');
  });

  it('keeps the successful status when the measurement found an edge', () => {
    mount(catalog.type, result(true, 'ok'));

    expect(screen.getByText('执行成功')).toBeTruthy();
    expect(screen.queryByText('未找到有效结果')).toBeNull();
  });

  it('uses catalog labels for imported port snapshots regardless of port-name casing', () => {
    const runResult = result(true, 'ok');
    runResult.nodeReports[0].inputs = { SEARCHLINE: { type: 'Line2D', display: '[(10, 20), (80, 20)]' } };
    runResult.nodeReports[0].outputs = { FOUND: { type: 'Boolean', display: 'true', value: true } };
    const selectedCatalog = { ...catalog,
      inputs: [{ name: 'searchLine', label: '搜索线', dataType: 'Line2D' }],
      outputs: [{ name: 'found', label: '找到目标', dataType: 'Boolean' }] };

    render(<NodeExecutionResult nodeId="caliper" catalog={selectedCatalog} result={runResult} stale={false}
      expanded onExpandedChange={() => {}} />);

    expect(screen.getByText('[(10, 20), (80, 20)]').closest('table')?.textContent).toContain('搜索线');
    expect(screen.getByText('true').closest('table')?.textContent).toContain('找到目标');
    expect(screen.queryByText('SEARCHLINE')).toBeNull();
    expect(screen.queryByText('FOUND')).toBeNull();
  });

  it('puts the no-result state before empty single-caliper coordinates', () => {
    const caliperResult = result(false, 'no-edge-above-threshold');
    caliperResult.nodeReports[0].summary = { found: false, reason: 'no-edge-above-threshold', x: null, y: null, strength: null };
    mount('measure.caliper', caliperResult);

    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toBe('找到目标 否');
  });

  it('shows finite sample count when a single-caliper ROI fragments the profile', () => {
    const caliperResult = result(false, 'profile-has-insufficient-contiguous-samples');
    caliperResult.nodeReports[0].nodeType = 'measure.caliper';
    caliperResult.nodeReports[0].summary = {
      found: false, reason: 'profile-has-insufficient-contiguous-samples', sampleCount: 3
    };
    mount('measure.caliper', caliperResult);

    expect(screen.getByText(/ROI 将其切成了过短片段/)).toBeTruthy();
    expect(screen.getByLabelText('关键测量结果').textContent).toContain('有效采样数 3');
  });

  it('localizes and prioritizes the fitted radius and roundness metrics', () => {
    const circleResult = result(true, 'ok');
    circleResult.nodeReports[0].nodeType = 'measure.caliperCircle';
    circleResult.nodeReports[0].summary = { found: true, fittedRadius: 12.5, fitError: 0.2, radiusDelta: 0.5, radiusSpread: 1.2 };
    mount('measure.caliperCircle', circleResult);

    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('拟合半径 12.5');
    expect(summary.textContent).toContain('半径偏差 0.5');
    expect(summary.textContent).toContain('半径极差 1.2');
    expect(summary.textContent).toContain('拟合误差 0.2');
    expect(summary.textContent).not.toContain('fittedRadius');
  });

  it('surfaces valid, rejected, and fit-ignored calipers in the line result summary', () => {
    const lineResult = result(true, 'ok');
    lineResult.nodeReports[0].summary = {
      found: true, sampleCount: 8, rejectedCalipers: 1, ignoredByFit: 1, fitError: 0.2
    };
    mount('measure.caliperLine', lineResult);

    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('有效采样数 8');
    expect(summary.textContent).toContain('拒绝卡尺数 1');
    expect(summary.textContent).toContain('拟合剔除点数 1');
    expect(summary.textContent).toContain('拟合误差 0.2');
  });

  it('prioritizes the fragmented-profile counter for caliper line and circle failures', () => {
    const lineResult = result(false, 'profile-has-insufficient-contiguous-samples');
    lineResult.nodeReports[0].summary = {
      found: false, reason: 'profile-has-insufficient-contiguous-samples',
      profilesWithInsufficientContiguousSamples: 3, sampleCount: 0
    };
    mount('measure.caliperLine', lineResult);
    expect(screen.getByLabelText('关键测量结果').textContent).toContain('连续采样不足剖面数 3');

    cleanup();
    const circleResult = result(false, 'profile-has-insufficient-contiguous-samples');
    circleResult.nodeReports[0].nodeType = 'measure.caliperCircle';
    circleResult.nodeReports[0].summary = {
      found: false, reason: 'profile-has-insufficient-contiguous-samples',
      spokesWithInsufficientContiguousSamples: 12, sampleCount: 0
    };
    mount('measure.caliperCircle', circleResult);
    expect(screen.getByLabelText('关键测量结果').textContent).toContain('连续采样不足卡尺数 12');
  });

  it('surfaces confidence, CI, uncertainty, failureReason, releaseBlocked, and version metadata', () => {
    const run = result(true, 'low-confidence');
    run.nodeReports[0].summary = {
      found: true,
      confidence: 0.42,
      confidenceIntervalLower: 11.98,
      confidenceIntervalUpper: 12.04,
      uncertainty: 0.03,
      failureReason: 'low_confidence',
      releaseBlocked: true,
      modelVersion: 'onnx-v2.1',
      templateVersion: 'tpl-v3',
      thresholdVersion: 'thr-v4'
    };
    mount('measure.caliperCircle', run);

    const meta = screen.getByLabelText('算法质量与版本');
    expect(meta.textContent).toContain('阻断放行');
    expect(meta.textContent).toContain('失败原因: low_confidence');
    expect(meta.textContent).toContain('42.0%');
    expect(meta.textContent).toContain('[11.9800, 12.0400]');
    expect(meta.textContent).toContain('±0.0300');
    expect(meta.textContent).toContain('模型 onnx-v2.1');
    expect(meta.textContent).toContain('模板 tpl-v3');
    expect(meta.textContent).toContain('阈值 thr-v4');
  });

  it('explains when the search geometry is clipped or excluded by the ROI', () => {
    mount(catalog.type, result(false, 'search-region-clipped-too-short'));
    expect(screen.getByText(/平行搜索剖面与图像相交的部分不足 2 px/)).toBeTruthy();

    cleanup();
    mount(catalog.type, result(false, 'profile-has-no-finite-samples'));
    expect(screen.getByText(/ROI 可能屏蔽了搜索线/)).toBeTruthy();

    cleanup();
    mount(catalog.type, result(false, 'profile-has-insufficient-contiguous-samples'));
    expect(screen.getByText(/ROI 将其切成了过短片段/)).toBeTruthy();

    cleanup();
    mount('measure.caliperCircle', result(false, 'profile-has-insufficient-contiguous-samples'));
    expect(screen.getByText(/径向剖面有采样点，但 ROI 将其切成了过短片段/)).toBeTruthy();
  });

  it('tailors no-edge guidance to the caliper geometry', () => {
    mount('measure.caliperLine', result(false, 'no-edge-above-threshold'));
    expect(screen.getByText(/沿边缘布置的平行搜索剖面/)).toBeTruthy();
    expect(screen.queryByText(/标称圆/)).toBeNull();

    cleanup();
    mount('measure.caliperCircle', result(false, 'no-edge-above-threshold'));
    expect(screen.getByText(/标称圆的径向搜索弧/)).toBeTruthy();
    expect(screen.queryByText(/搜索线/)).toBeNull();

    cleanup();
    mount('measure.caliper', result(false, 'no-edge-above-threshold'));
    expect(screen.getByText(/搜索线内没有达到最小对比度/)).toBeTruthy();
  });

  it('surfaces the edge threshold and search settings when a single profile finds no edge', () => {
    const caliperResult = result(false, 'no-edge-above-threshold');
    caliperResult.nodeReports[0].summary = {
      found: false, reason: 'no-edge-above-threshold', sampleCount: 64,
      minContrast: 8, polarity: 'rising', direction: 'firstfromstart'
    };
    mount('measure.caliper', caliperResult);

    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('有效采样数 64');
    expect(summary.textContent).toContain('最小对比度 8');
    expect(summary.textContent).toContain('边缘极性 rising');
    expect(summary.textContent).toContain('搜索顺序 firstfromstart');
  });

  it('surfaces rejected caliper counts and contrast when line or circle profiles find no edge', () => {
    const lineResult = result(false, 'no-edge-above-threshold');
    lineResult.nodeReports[0].summary = {
      found: false, reason: 'no-edge-above-threshold', sampleCount: 0,
      rejectedCalipers: 9, caliperCount: 9, minContrast: 8
    };
    mount('measure.caliperLine', lineResult);
    expect(screen.getByLabelText('关键测量结果').textContent).toContain('拒绝卡尺数 9');
    expect(screen.getByLabelText('关键测量结果').textContent).toContain('最小对比度 8');

    cleanup();
    const circleResult = result(false, 'no-edge-above-threshold');
    circleResult.nodeReports[0].nodeType = 'measure.caliperCircle';
    circleResult.nodeReports[0].summary = {
      found: false, reason: 'no-edge-above-threshold', sampleCount: 0,
      rejectedSpokes: 12, spokes: 12, minContrast: 10
    };
    mount('measure.caliperCircle', circleResult);
    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('未采纳卡尺数 12');
    expect(summary.textContent).toContain('径向卡尺数 12');
    expect(summary.textContent).toContain('最小对比度 10');
  });

  it('explains when circle points cannot support a stable fit', () => {
    mount('measure.caliperCircle', result(false, 'degenerate-circle-fit'));

    expect(screen.getByText(/边缘点分布接近直线，无法稳定拟合圆/)).toBeTruthy();

    cleanup();
    mount('measure.caliperCircle', result(false, 'too-few-edge-points'));
    expect(screen.getByText(/增加卡尺数量、扩大搜索弧角范围/)).toBeTruthy();
  });

  it('does not apply caliper detection status to unrelated nodes', () => {
    mount('measure.distance', result(false, 'no-edge-above-threshold'));

    expect(screen.getByText('执行成功')).toBeTruthy();
    expect(screen.queryByText('节点已运行，但未检出目标')).toBeNull();
  });

  it('keeps crop dimensions and the input-image origin visible beside image outputs', () => {
    const cropResult = result(true, 'ok');
    cropResult.nodeReports[0].summary = { roiType: 'Rectangle', width: 120, height: 80, cropOriginX: 25, cropOriginY: 40 };
    mount('image.crop', cropResult);

    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('宽度 120');
    expect(summary.textContent).toContain('高度 80');
    expect(summary.textContent).toContain('裁剪原点 X 25');
    expect(summary.textContent).toContain('裁剪原点 Y 40');
  });

  it('marks a partially clipped crop and explains how much was kept', () => {
    const cropResult = result(true, 'ok');
    cropResult.nodeReports[0].nodeType = 'image.crop';
    cropResult.nodeReports[0].summary = {
      roiType: 'Rectangle', width: 20, height: 50, cropOriginX: 620, cropOriginY: 10,
      tightWidth: 20, tightHeight: 50, requestedWidth: 40, requestedHeight: 50,
      partiallyClipped: true, clippedLeft: 0, clippedTop: 0, clippedRight: 20, clippedBottom: 0,
      boundaryMode: 'clip', outputMode: 'tight'
    };
    mount('image.crop', cropResult);

    expect(screen.getByText('部分越界')).toBeTruthy();
    expect(screen.getByText(/请求 40×50 px，实际只保留 20×50 px/)).toBeTruthy();
    expect(screen.getByText(/右 20 px/)).toBeTruthy();
  });

  it('marks a crop without a configured ROI as using the whole image', () => {
    const cropResult = result(true, 'ok');
    cropResult.nodeReports[0].nodeType = 'image.crop';
    cropResult.nodeReports[0].summary = {
      roiType: 'Rectangle', width: 640, height: 120, cropOriginX: 0, cropOriginY: 0,
      tightWidth: 640, tightHeight: 120, requestedWidth: 640, requestedHeight: 120,
      roiSource: 'wholeImage', partiallyClipped: false, outputMode: 'tight'
    };
    mount('image.crop', cropResult);

    expect(screen.getByText('未设置 ROI，使用整图')).toBeTruthy();
  });

  it('localizes strict-boundary and fixed-size crop failures while keeping raw diagnostics', () => {
    mount('image.crop', failedResult('image.crop.roiClipped: Rectangle ROI bounds (620,10)-(660,60) exceed the input image 640x120 (clipped left=0, top=0, right=20, bottom=0 px) and boundaryMode=strict forbids partial crops.'));
    expect(screen.getByText(/严格边界模式已阻止本次裁剪/)).toBeTruthy();
    expect(screen.getByText(/image.crop.roiClipped/)).toBeTruthy();

    cleanup();
    mount('image.crop', failedResult('image.crop.fixedSizeTooSmall: fixed output 64x64 is smaller than the tight crop 100x80; enlarge outputWidth/outputHeight or shrink the ROI (scaling is never implicit).'));
    expect(screen.getByText(/固定尺寸小于实际裁剪范围/)).toBeTruthy();

    cleanup();
    mount('image.crop', failedResult('image.crop.paddingRequired: fixed output 40x40 at origin (620,0) needs 40 px right padding'));
    expect(screen.getByText(/固定尺寸输出超出输入图像范围/)).toBeTruthy();
  });

  it('shows the corrected angle and pose in the ROI transform result', () => {
    const roiResult = result(true, 'ok');
    roiResult.nodeReports[0].summary = { roiType: 'Polygon', thetaDeg: 12.5, basePose: '100,80,0', currentPose: '130,90,12.5' };
    mount('roi.transform', roiResult);

    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('ROI 类型 Polygon');
    expect(summary.textContent).toContain('角度修正 12.5');
    expect(summary.textContent).toContain('基准位姿 100,80,0');
    expect(summary.textContent).toContain('当前位姿 130,90,12.5');
  });

  it('localizes the debug-image preview state for an ROI transform', () => {
    const roiResult = result(true, 'ok');
    roiResult.nodeReports[0].nodeType = 'roi.transform';
    roiResult.nodeReports[0].summary = { debugImageConnected: true, debugImagePreviewReady: true };
    delete roiResult.nodeReports[0].outputs;
    mount('roi.transform', roiResult);

    const summary = screen.getByLabelText('关键测量结果');
    expect(summary.textContent).toContain('已连接调试图像 是');
    expect(summary.textContent).toContain('调试图像预览就绪 是');
    expect(summary.textContent).not.toContain('debugImagePreviewReady');
  });

  it('summarizes captured reference pixels instead of dumping the image payload into result details', () => {
    const roiResult = result(true, 'ok');
    roiResult.nodeReports[0].nodeType = 'roi.transform';
    const referenceImage = 'encoded-reference-image-'.repeat(20);
    roiResult.nodeReports[0].summary = { referenceCaptured: true, referenceImage, referenceWidth: 640, referenceHeight: 480 };
    delete roiResult.nodeReports[0].outputs;
    mount('roi.transform', roiResult);

    expect(screen.getAllByText(/图像数据已隐藏，\d+ 个 Base64 字符/)).toHaveLength(2);
    expect(screen.queryByText(referenceImage)).toBeNull();
    expect(screen.getByLabelText('关键测量结果').textContent).not.toContain(referenceImage);
  });

  it('localizes common crop and ROI-transform errors while keeping raw diagnostics available', () => {
    mount('image.crop', failedResult('Image crop requires a non-empty image.'));
    expect(screen.getByText('节点执行失败')).toBeTruthy();
    expect(screen.getByText(/裁剪输入图像为空/)).toBeTruthy();
    expect(screen.getByText('Image crop requires a non-empty image.')).toBeTruthy();

    cleanup();
    mount('roi.transform', failedResult('Scene dimensions differ from the saved reference. Capture a new reference before correcting the ROI.'));
    expect(screen.getByText(/当前场景图像尺寸与已保存基准不一致/)).toBeTruthy();
    expect(screen.getByText(/重新获取基准/)).toBeTruthy();
  });

  it('explains invalid caliper geometry and connected circle inputs in Chinese', () => {
    mount('measure.caliperLine', failedResult('The search line is too short (minimum 2 px).'));
    expect(screen.getByText(/搜索线长度不足 2 px/)).toBeTruthy();
    expect(screen.getByText('The search line is too short (minimum 2 px).')).toBeTruthy();

    cleanup();
    mount('measure.caliperCircle', failedResult('The connected circle input must have a finite center and positive radius.'));
    expect(screen.getByText(/上游圆心或半径无效/)).toBeTruthy();

    cleanup();
    mount('measure.caliperCircle', failedResult('Caliper circle center after coordinate correction must be finite and within +/-10000000 pixels.'));
    expect(screen.getByText(/坐标修正后的圆心必须是有效坐标/)).toBeTruthy();
    expect(screen.getByText('Caliper circle center after coordinate correction must be finite and within +/-10000000 pixels.')).toBeTruthy();
  });

  it('uses localized parameter labels for invalid numeric execution errors', () => {
    mount('measure.caliperLine', failedResult("Parameter 'minContrast' must be a finite number."), [
      { name: 'minContrast', label: '最小对比度', type: 'number' }
    ]);
    expect(screen.getByText(/参数“最小对比度”必须是有限数值/)).toBeTruthy();
    expect(screen.getByText("Parameter 'minContrast' must be a finite number.")).toBeTruthy();
  });

  it('localizes invalid caliper choice parameters and lists their allowed choices', () => {
    mount('measure.caliperLine', failedResult("Parameter 'polarity' must be one of [any, rising, falling]."), [
      { name: 'polarity', label: '边缘极性', type: 'select', options: [
        { label: '任意', value: 'Any' }, { label: '由暗到亮', value: 'Rising' }, { label: '由亮到暗', value: 'Falling' }
      ] }
    ]);

    expect(screen.getByText(/参数“边缘极性”的选项值无效/)).toBeTruthy();
    expect(screen.getByText(/任意、由暗到亮、由亮到暗/)).toBeTruthy();
    expect(screen.getByText("Parameter 'polarity' must be one of [any, rising, falling].")).toBeTruthy();
  });

  it.each(['feature.edgeSubpixel', 'measure.caliperLine'])('localizes malformed ROI geometry errors from %s', type => {
    mount(type, failedResult('Polygon ROI requires 3..500000 finite vertices within ±10000000 px.'));

    expect(screen.getByText('多边形 ROI 至少需要 3 个有效顶点，且坐标在允许范围内。')).toBeTruthy();
  });

  it.each(['feature.edgeSubpixel', 'measure.caliper', 'measure.caliperLine', 'measure.caliperCircle'])(
    'explains when %s receives a valid ROI that covers no image pixels', type => {
      mount(type, failedResult('Rectangle ROI does not cover any pixels in the measurement image (128×128). Move the ROI into the image or check its coordinate frame.'));

      expect(screen.getByText('矩形 ROI 在当前测量图像（128×128）中没有覆盖任何像素。请将 ROI 移入图像，或检查坐标系。')).toBeTruthy();
      expect(screen.getByText('Rectangle ROI does not cover any pixels in the measurement image (128×128). Move the ROI into the image or check its coordinate frame.')).toBeTruthy();
    });

  it.each(['feature.edgeSubpixel', 'measure.caliperCircle'])('localizes oversized connected polygon ROI errors from %s', type => {
    mount(type, failedResult('Polygon ROI exceeds the 500000-point limit.'));

    expect(screen.getByText('多边形 ROI 最多允许 500000 个顶点。')).toBeTruthy();
  });

  it('keeps unknown native errors intact for diagnosis', () => {
    const nativeError = 'HALCON error #3022: Wrong size of filter for Gauss in operator measure_pos';
    mount('measure.caliper', failedResult(nativeError));
    expect(screen.getByText(nativeError)).toBeTruthy();
    expect(screen.queryByText('节点执行失败')).toBeNull();
  });
});
