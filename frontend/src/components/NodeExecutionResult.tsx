import { useId } from 'react';
import { Alert, Tag } from 'antd';
import type { NodeCatalogItem, RunResult, VisionValueSnapshot } from '../domain/types';
import ExecutionStatus from './ExecutionStatus';
import MatchingAutoTuneReport from './MatchingAutoTuneReport';
import { portDisplayName } from '../i18n/catalog';
import { pickSummaryKeys } from '../domain/summaryText';
import { useI18n } from '../i18n/provider';
import type { Lang } from '../i18n/lang';

const measurementNodeTypes = new Set(['feature.edgeSubpixel', 'measure.caliper', 'measure.caliperWidth', 'measure.contourThickness', 'measure.caliperLine', 'measure.caliperCircle', 'measure.profileFilter', 'measure.roughness']);
const geometryResultNodeTypes = new Set(['image.crop', 'roi.transform', 'tolerance.stackup', ...measurementNodeTypes]);

function measurementNotFoundMessage(type: string, summary: Record<string, unknown> | undefined, lang: Lang) {
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  if (!measurementNodeTypes.has(type) || summary?.found !== false) return undefined;
  const reason = typeof summary.reason === 'string' ? summary.reason : '';
  if (reason === 'no-edge-above-threshold') {
    const noEdgeMessages: Record<string, string> = {
      'feature.edgeSubpixel': text('搜索线内没有达到最小对比度的边缘。检查搜索线是否横穿目标边缘，并核对最小对比度、边缘极性、搜索方向和 ROI。', 'No edge reaches the minimum contrast inside the search line. Check that the search line crosses the target edge, and verify the minimum contrast, edge polarity, search direction and ROI.'),
      'measure.caliper': text('搜索线内没有达到最小对比度的边缘。检查搜索线是否横穿目标边缘，并核对最小对比度、边缘极性、搜索方向和 ROI。', 'No edge reaches the minimum contrast inside the search line. Check that the search line crosses the target edge, and verify the minimum contrast, edge polarity, search direction and ROI.'),
      'measure.caliperLine': text('沿边缘布置的平行搜索剖面没有检出达到最小对比度的边缘。检查搜索线、沿边缘跨度、最小对比度、极性、搜索方向和 ROI。', 'None of the parallel search profiles placed along the edge detected an edge reaching the minimum contrast. Check the search line, the span along the edge, the minimum contrast, polarity, search direction and ROI.'),
      'measure.caliperCircle': text('标称圆的径向搜索弧内没有达到最小对比度的边缘。检查标称圆、圆弧范围、径向搜索带、最小对比度、极性、搜索方向和 ROI。', 'No edge reaches the minimum contrast inside the radial search arcs of the nominal circle. Check the nominal circle, the arc range, the radial search band, the minimum contrast, polarity, search direction and ROI.')
    };
    return noEdgeMessages[type] ?? text('搜索范围内没有达到最小对比度的边缘。请检查搜索几何、最小对比度、边缘极性、搜索方向和 ROI。', 'No edge reaches the minimum contrast within the search region. Check the search geometry, the minimum contrast, edge polarity, search direction and ROI.');
  }
  const messages: Record<string, string> = {
    'insufficient-points': text('输入轮廓或点集的有效点不足。请检查输入和轮廓索引。', 'The input contour or point set has too few valid points. Check the input and the contour index.'),
    'profile-input-gap-exceeded': text('原始点投影后的最大间距超过设定上限。请补足轮廓采样后再运行。', 'The maximum spacing between projected source points exceeds the configured limit. Densify the contour sampling and run again.'),
    'insufficient-gaussian-support': text('轮廓太短，丢弃受端部影响的样本后没有足够的可用区间。请检查轮廓长度和截止波长。', 'The contour is too short: after discarding samples affected by the ends, no usable interval remains. Check the contour length and the cutoff wavelength.'),
    'insufficient-evaluation-samples': text('实际评定区间少于 3 个样本。请检查评定长度与采样步距。', 'The actual evaluation interval holds fewer than 3 samples. Check the evaluation length and the sampling step.'),
    'missing-or-insufficient-contour': text('内轮廓或外轮廓缺失，或不足 3 个有效点。请检查输入列表和轮廓索引。', 'The inner or outer contour is missing or has fewer than 3 valid points. Check the input list and the contour index.'),
    'open-contour': text('壁厚测量需要闭合轮廓。当前输入为开放路径，请连接完整的内外边界。', 'Wall thickness measurement requires closed contours. The current input is an open path; connect the complete inner and outer boundaries.'),
    'self-intersecting-contour': text('输入轮廓存在自交或自接触，无法可靠定义内外关系。请检查轮廓提取结果。', 'The input contour self-intersects or touches itself, so the inside/outside relation cannot be defined reliably. Check the contour extraction result.'),
    'degenerate-contour': text('轮廓面积过小或退化，无法进行壁厚测量。', 'The contour area is too small or degenerate, so wall thickness cannot be measured.'),
    'contours-intersect-or-touch': text('内外轮廓相交或接触，无法作为完整壁厚结构测量。请检查缺口或轮廓选择。', 'The inner and outer contours intersect or touch, so they cannot be measured as a complete wall thickness structure. Check for a gap or the contour selection.'),
    'inner-contour-not-contained': text('内轮廓未被外轮廓包含。请核对两侧索引和图像坐标系。', 'The inner contour is not contained in the outer contour. Verify the indices of both sides and the image coordinate frame.'),
    'sample-budget-exceeded': text('采样数量超出上限。节点保留原始顶点，不会静默丢弃细节；请增大采样步长或每侧最大采样数。', 'The sample count exceeds the limit. The node keeps the original vertices and never silently drops detail; increase the sampling step or the maximum samples per side.'),
    'geometry-work-budget-exceeded': text('轮廓与采样组合超出运算预算。请先合理简化轮廓，或增大采样步长。', 'The contour and sampling combination exceeds the compute budget. Simplify the contour first, or increase the sampling step.'),
    'normal-pairing-failed': text('部分法向测量线再次穿过孔洞，或找不到可靠的外侧交点。请检查凹形结构与测量方式。', 'Some normal measurement lines cross a hole again or find no reliable outer intersection. Check concave structures and the measurement mode.'),
    'shortest-pairing-failed': text('部分最短测量线穿过孔洞或离开外边界，无法作为可靠的壁厚配对。请检查轮廓结构或改用法向模式。', 'Some shortest measurement lines cross a hole or leave the outer boundary and cannot act as reliable wall thickness pairs. Check the contour structure or switch to normal mode.'),
    'no-edge-pair-above-threshold': text('没有找到完整的两侧边缘。请让搜索线横穿目标两侧，并检查亮条/暗槽极性、边缘阈值和 ROI。', 'No complete pair of edges was found. Make the search line cross both sides of the target, and check the bright-bar/dark-groove polarity, the edge threshold and the ROI.'),
    'no-pair-within-width-range': text('已找到边缘对，但宽度均超出范围。请核对最小/最大宽度，以及搜索线是否垂直于被测边界。', 'Edge pairs were found, but every width is out of range. Verify the minimum/maximum width and that the search line is perpendicular to the measured boundary.'),
    'search-line-outside-image': text('搜索线完全位于输入图像之外。请调整搜索线，或检查图像裁剪和坐标变换。', 'The search line lies completely outside the input image. Adjust the search line, or check the image crop and coordinate transform.'),
    'search-region-outside-image': text('所有卡尺都落在输入图像之外。请移动搜索区域，或检查图像裁剪和坐标变换。', 'All calipers lie outside the input image. Move the search region, or check the image crop and coordinate transform.'),
    'search-line-clipped-too-short': text('搜索线与图像只有很短的交集，裁切后不足 2 px。请调整线的位置或方向。', 'The search line intersects the image only briefly and falls below 2 px after clipping. Adjust the position or direction of the line.'),
    'search-region-clipped-too-short': type === 'measure.caliperCircle'
      ? text('径向搜索线与图像相交的部分不足 2 px。请调整标称圆心和半径，让搜索弧落入图像。', 'The part of the radial search line that intersects the image is shorter than 2 px. Adjust the nominal center and radius so the search arc falls inside the image.')
      : text('平行搜索剖面与图像相交的部分不足 2 px。请把搜索线移入图像，或缩小沿边缘跨度。', 'The part of the parallel search profiles that intersects the image is shorter than 2 px. Move the search line into the image, or reduce the span along the edge.'),
    'profile-has-no-finite-samples': type === 'measure.caliperCircle'
      ? text('有效径向采样点不足，ROI 可能屏蔽了搜索弧。请检查 ROI、标称圆和径向搜索带。', 'Too few valid radial samples; the ROI may be masking the search arcs. Check the ROI, the nominal circle and the radial search band.')
      : text('有效采样点不足，ROI 可能屏蔽了搜索线，或线段落在图像边缘之外。请检查 ROI 和搜索线。', 'Too few valid samples; the ROI may be masking the search line, or the segment lies outside the image edge. Check the ROI and the search line.'),
    'profile-has-insufficient-contiguous-samples': type === 'measure.caliperCircle'
      ? text('径向剖面有采样点，但 ROI 将其切成了过短片段，无法可靠定位边缘。请放宽 ROI 或调整标称圆和径向搜索带。', 'The radial profile has samples, but the ROI cuts it into segments too short to locate an edge reliably. Widen the ROI, or adjust the nominal circle and the radial search band.')
      : type === 'measure.caliperLine'
        ? text('卡尺剖面有采样点，但 ROI 将其切成了过短片段，无法可靠定位边缘。请放宽 ROI，或调整搜索线和沿边缘跨度。', 'The caliper profile has samples, but the ROI cuts it into segments too short to locate an edge reliably. Widen the ROI, or adjust the search line and the span along the edge.')
        : text('搜索剖面有采样点，但 ROI 将其切成了过短片段，无法可靠定位边缘。请放宽 ROI 或调整搜索线。', 'The search profile has samples, but the ROI cuts it into segments too short to locate an edge reliably. Widen the ROI or adjust the search line.'),
    'too-few-edge-points': type === 'measure.caliperCircle'
      ? text('找到的边缘点不足 3 个，无法拟合圆。请增加卡尺数量、扩大搜索弧角范围，或改善边缘对比度。', 'Fewer than 3 edge points were found, so no circle can be fitted. Increase the caliper count, widen the search arc angle range, or improve edge contrast.')
      : text('找到的边缘点不足 3 个，无法拟合。请增加卡尺数量、扩大沿边缘跨度，或改善边缘对比度。', 'Fewer than 3 edge points were found, so no fit is possible. Increase the caliper count, widen the span along the edge, or improve edge contrast.'),
    'insufficient-valid-calipers': text('拟合后保留的有效卡尺数低于“最少有效卡尺数”。请增加卡尺数量、扩大有效边缘覆盖，或降低门槛。', 'The number of valid calipers kept after fitting is below "minimum valid calipers". Increase the caliper count, extend the valid edge coverage, or lower the threshold.'),
    'fit-error-exceeds-tolerance': text('最终拟合误差超过“最大拟合误差”门槛，候选几何未作为有效结果输出。请检查边缘形状、误检点和拟合误差门槛。', 'The final fit error exceeds the "maximum fit error" limit, so the candidate geometry is not output as a valid result. Check the edge shape, false detections and the fit error limit.'),
    'degenerate-line-fit': text('边缘点无法形成有效直线。请检查搜索线是否横穿目标边缘，并减少误检或扩大采样跨度。', 'The edge points cannot form a valid straight line. Check that the search line crosses the target edge, reduce false detections, or widen the sampling span.'),
    'degenerate-circle-fit': text('检出的边缘点分布接近直线，无法稳定拟合圆。请扩大搜索弧角范围或检查标称圆、径向搜索带和误检点。', 'The detected edge points are nearly collinear, so a stable circle fit is not possible. Widen the search arc angle range, or check the nominal circle, the radial search band and false detections.'),
    'all-spokes-exceed-max-radius-deviation': text('所有候选边缘都超出最大半径偏差。请检查标称圆和搜索带，或放宽最大半径偏差。', 'Every candidate edge exceeds the maximum radius deviation. Check the nominal circle and the search band, or relax the maximum radius deviation.'),
    'fitted-radius-outside-tolerance': text('已拟合出候选圆，但半径超出允许偏差。请查看候选圆叠加，核对标称半径和拟合半径公差。', 'A candidate circle was fitted, but its radius is outside the allowed deviation. Check the candidate circle overlay and verify the nominal radius and the fit radius tolerance.')
  };
  return messages[reason] ?? text(`没有找到有效测量结果${reason ? `（${reason}）` : ''}。请检查搜索几何、ROI 和边缘阈值。`, `No valid measurement result was found${reason ? ` (${reason})` : ''}. Check the search geometry, the ROI and the edge threshold.`);
}

function executionErrorMessage(catalog: NodeCatalogItem, error: string, lang: Lang): string | undefined {
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const type = catalog.type;
  const common: Record<string, string> = {
    'The search line is too short (minimum 2 px).': text('搜索线长度不足 2 px。请把搜索线拉长后重试。', 'The search line is shorter than 2 px. Lengthen the search line and retry.'),
    'Search line coordinates must be finite and within +/-10000000 pixels.': text('搜索线坐标必须是有限数值，且绝对值不超过 10000000 px。请检查上游几何或坐标变换。', 'Search line coordinates must be finite and must not exceed 10000000 px in absolute value. Check the upstream geometry or the coordinate transform.'),
    'Search line parameters must be finite numbers.': text('搜索线参数必须是有效数值。请检查起点和终点坐标。', 'Search line parameters must be valid numbers. Check the start and end coordinates.'),
    'The connected search line has non-finite endpoints.': text('上游搜索线包含无效坐标。请检查提供搜索线的节点输出。', 'The upstream search line contains invalid coordinates. Check the output of the node that provides the search line.'),
    'Cannot clip a search line to an empty image.': text('无法将搜索线裁剪到空图像。请检查输入图像尺寸和上游输出。', 'Cannot clip a search line to an empty image. Check the input image size and the upstream output.'),
    'Measurement transform must be a finite, orientation-preserving rigid px-to-px transform (translation and rotation only).': text('测量变换必须是有效的像素坐标刚性变换，只能包含平移和旋转。请检查 transform 输入。', 'The measurement transform must be a finite, orientation-preserving rigid px-to-px transform (translation and rotation only). Check the transform input.')
  };
  if (common[error] && ['feature.edgeSubpixel', 'measure.caliper', 'measure.caliperWidth', 'measure.contourThickness', 'measure.caliperLine', 'measure.caliperCircle'].includes(type))
    return common[error];
  const invalidParameter = error.match(/^Parameter '([^']+)' must be a finite number\.$/);
  if (invalidParameter && ['feature.edgeSubpixel', 'measure.caliper', 'measure.caliperWidth', 'measure.contourThickness', 'measure.caliperLine', 'measure.caliperCircle', 'roi.transform'].includes(type)) {
    const name = invalidParameter[1];
    const label = catalog.parameters.find(parameter => parameter.name === name)?.label ?? name;
    return text(`参数“${label}”必须是有限数值。请检查并修正后重试。`, `Parameter "${label}" must be a finite number. Check and correct it, then retry.`);
  }
  const invalidChoice = error.match(/^Parameter '([^']+)' must be one of \[([^\]]+)\]\.$/);
  if (invalidChoice && ['feature.edgeSubpixel', 'measure.caliper', 'measure.caliperWidth', 'measure.contourThickness', 'measure.caliperLine', 'measure.caliperCircle'].includes(type)) {
    const [, name, rawChoices] = invalidChoice;
    const parameter = catalog.parameters.find(item => item.name === name);
    const label = parameter?.label ?? name;
    const choices = rawChoices.split(',').map(value => value.trim()).filter(Boolean).map(value =>
      parameter?.options?.find(option => option.value.toLowerCase() === value.toLowerCase())?.label ?? value);
    const separator = lang === 'en' ? ', ' : '、';
    return text(`参数“${label}”的选项值无效。可选项：${choices.join(separator)}。`, `The option value of parameter "${label}" is invalid. Allowed values: ${choices.join(separator)}.`);
  }
  if (error === 'Polygon ROI exceeds the 500000-point limit.'
    && ['image.crop', 'roi.transform', 'feature.edgeSubpixel', 'measure.caliper', 'measure.caliperWidth', 'measure.contourThickness', 'measure.caliperLine', 'measure.caliperCircle'].includes(type))
    return text('多边形 ROI 最多允许 500000 个顶点。', 'A polygon ROI allows at most 500000 vertices.');
  if (['feature.edgeSubpixel', 'measure.caliper', 'measure.caliperWidth', 'measure.contourThickness', 'measure.caliperLine', 'measure.caliperCircle'].includes(type)) {
    const emptyRasterRoi = error.match(/^(Rectangle|Circle|Polygon|Brush) ROI does not cover any pixels in the measurement image \((\d+)×(\d+)\)\. Move the ROI into the image or check its coordinate frame\.$/);
    if (emptyRasterRoi) {
      const roiName: Record<string, string> = { Rectangle: text('矩形', 'Rectangle'), Circle: text('圆形', 'Circle'), Polygon: text('多边形', 'Polygon'), Brush: text('笔刷', 'Brush') };
      return text(`${roiName[emptyRasterRoi[1]]} ROI 在当前测量图像（${emptyRasterRoi[2]}×${emptyRasterRoi[3]}）中没有覆盖任何像素。请将 ROI 移入图像，或检查坐标系。`, `The ${roiName[emptyRasterRoi[1]]} ROI does not cover any pixels in the current measurement image (${emptyRasterRoi[2]}×${emptyRasterRoi[3]}). Move the ROI into the image, or check the coordinate frame.`);
    }
    if (error.startsWith('Rectangle ROI requires finite coordinates'))
      return text('矩形 ROI 必须具有有限坐标和正宽高，且边界在允许范围内。', 'A rectangle ROI requires finite coordinates, positive width and height, and boundaries within the allowed range.');
    if (error.startsWith('Circle ROI requires finite center coordinates'))
      return text('圆形 ROI 必须具有有限圆心坐标和正半径，且坐标在允许范围内。', 'A circle ROI requires finite center coordinates and a positive radius, with coordinates within the allowed range.');
    if (error.startsWith('Polygon ROI requires 3..'))
      return text('多边形 ROI 至少需要 3 个有效顶点，且坐标在允许范围内。', 'A polygon ROI requires at least 3 finite vertices, with coordinates within the allowed range.');
    if (error === 'Polygon ROI vertices must enclose a finite non-zero area.')
      return text('多边形 ROI 顶点必须围成有限且非零的面积。', 'The polygon ROI vertices must enclose a finite, non-zero area.');
    if (error === 'Brush ROI requires 1..10000 strokes and at least one add stroke.')
      return text('笔刷 ROI 需要 1 至 10000 笔有效笔迹，并至少包含一笔添加选区。', 'A brush ROI requires 1 to 10000 valid strokes and at least one add-selection stroke.');
    if (error.startsWith('Brush ROI strokes require a valid mode'))
      return text('笔刷 ROI 的笔迹模式、坐标或宽度无效。请检查 ROI 笔迹。', 'The brush ROI strokes have an invalid mode, coordinates or width. Check the ROI strokes.');
    if (error === 'Brush ROI may contain at most 500000 points.')
      return text('笔刷 ROI 最多允许 500000 个坐标点。', 'A brush ROI may contain at most 500000 points.');
    const unsupportedRoi = error.match(/^ROI type '(.+)' is not supported\.$/);
    if (unsupportedRoi) return text(`不支持此 ROI 类型（${unsupportedRoi[1]}）。请使用矩形、圆形、多边形或笔刷 ROI。`, `This ROI type (${unsupportedRoi[1]}) is not supported. Use a rectangle, circle, polygon or brush ROI.`);
  }

  const messages: Record<string, Record<string, string>> = {
    'image.crop': {
      'Image crop requires a non-empty image.': text('裁剪输入图像为空。请检查 image 输入和上游节点输出。', 'The crop input image is empty. Check the image input and the upstream node output.')
    },
    'roi.transform': {
      'Connect a non-empty debugImage before capturing the reference.': text('获取基准前，请先连接有效的调试图像。', 'Connect a valid debug image before capturing the reference.'),
      'Scene dimensions differ from the saved reference. Capture a new reference before correcting the ROI.': text('当前场景图像尺寸与已保存基准不一致。请重新获取基准后再执行 ROI 修正。', 'The current scene image size differs from the saved reference. Capture a new reference before correcting the ROI.'),
      "ROI transform requires either a connected 'roi' input or a 'roi' parameter.": text('定位修正 ROI 需要连接 roi 输入，或在节点中绘制基准 ROI。', 'ROI correction requires either a connected roi input or a reference ROI drawn in the node.'),
      'Base/current pose components must be finite (non-finite pose received).': text('基准位姿或当前位姿包含无效数值。请检查定位节点的位姿输出。', 'The base or current pose contains invalid values. Check the pose output of the locating node.'),
      'Angle period must be greater than 0 and at most 360 degrees.': text('角度周期必须大于 0° 且不超过 360°。', 'The angle period must be greater than 0° and at most 360°.'),
      'The circle ROI radius must be non-negative.': text('圆形 ROI 半径不能为负数。', 'The circle ROI radius must not be negative.'),
      'The polygon ROI needs at least 3 points.': text('多边形 ROI 至少需要 3 个顶点。', 'The polygon ROI needs at least 3 vertices.'),
      'The rectangle ROI width/height must be non-negative.': text('矩形 ROI 的宽度和高度不能为负数。', 'The rectangle ROI width and height must not be negative.'),
      'The brush ROI needs 1..10000 strokes.': text('笔刷 ROI 需要 1 至 10000 笔有效笔迹。', 'The brush ROI needs 1 to 10000 valid strokes.'),
      'The brush ROI needs finite points in at least one add stroke.': text('笔刷 ROI 至少需要一笔包含有效坐标的添加笔迹。', 'The brush ROI needs at least one add stroke with finite points.'),
      'Brush ROI strokes need a valid mode, positive width and points.': text('笔刷笔迹的模式、宽度或坐标无效。请检查 ROI 笔迹。', 'The brush strokes need a valid mode, a positive width and valid points. Check the ROI strokes.')
    },
    'measure.caliper': {
      'Caliper measurement requires a non-empty image.': text('卡尺输入图像为空。请检查 image 输入和上游节点输出。', 'The caliper input image is empty. Check the image input and the upstream node output.')
    },
    'measure.caliperWidth': {
      'Caliper width measurement requires a non-empty image.': text('卡尺测宽输入图像为空。请检查 image 输入。', 'The caliper width measurement input image is empty. Check the image input.'),
      'Edge threshold must be within 0..255.': text('边缘阈值必须在 0 至 255 之间。', 'The edge threshold must be within 0..255.'),
      'Width limits must satisfy 0 <= minWidth <= maxWidth; maxWidth=0 disables the upper limit.': text('最小宽度不能为负；最大宽度必须为 0（不限）或不小于最小宽度。', 'The minimum width must not be negative; the maximum width must be 0 (unlimited) or not less than the minimum width.'),
      'Nominal width must be positive when selecting the closest width.': text('按标称宽度选择时，标称宽度必须大于 0。', 'The nominal width must be greater than 0 when selecting by nominal width.')
    },
    'measure.contourThickness': {
      'Thickness sampleStep must be within 0.1..1000000 px.': text('壁厚采样步长必须在 0.1 至 1000000 px 之间。', 'The thickness sampling step must be within 0.1..1000000 px.'),
      'Thickness maxSamplesPerBoundary must be an integer within 8..4096.': text('每侧最大采样数必须为 8 至 4096 之间的整数。', 'The maximum samples per side must be an integer within 8..4096.'),
      'Thickness limits must satisfy 0 <= minThickness <= maxThickness; maxThickness=0 disables the upper limit.': text('最小合格壁厚不能为负；最大合格壁厚必须为 0（不限）或不小于最小合格壁厚。', 'The minimum passable wall thickness must not be negative; the maximum passable wall thickness must be 0 (unlimited) or not less than the minimum.')
    },
    'measure.caliperLine': {
      'Caliper line measurement requires a non-empty image.': text('卡尺找线的输入图像为空。请检查 image 输入和上游节点输出。', 'The caliper line input image is empty. Check the image input and the upstream node output.')
    },
    'feature.edgeSubpixel': {
      'Subpixel edge detection requires a non-empty image.': text('亚像素边缘检测的输入图像为空。请检查 image 输入和上游节点输出。', 'The subpixel edge detection input image is empty. Check the image input and the upstream node output.')
    },
    'measure.caliperCircle': {
      'Caliper circle measurement requires a non-empty image.': text('卡尺找圆的输入图像为空。请检查 image 输入和上游节点输出。', 'The caliper circle input image is empty. Check the image input and the upstream node output.'),
      'The connected circle input must have a finite center and positive radius.': text('上游圆心或半径无效。请检查圆几何输出，半径必须为正数。', 'The upstream circle input has an invalid center or radius. Check the circle geometry output; the radius must be positive.'),
      'Caliper circle requires a finite center and a positive radius.': text('标称圆心必须是有效坐标，半径必须为正数。', 'The nominal center must be finite and the radius must be positive.'),
      'Caliper circle coordinates and radius must be within 10000000 pixels.': text('标称圆坐标和半径的绝对值不能超过 10000000 px。请检查上游几何和坐标系。', 'The nominal circle coordinates and radius must not exceed 10000000 px in absolute value. Check the upstream geometry and the coordinate frame.'),
      'Caliper circle center after coordinate correction must be finite and within +/-10000000 pixels.': text('坐标修正后的圆心必须是有效坐标，且绝对值不能超过 10000000 px。请检查圆心、transform 和图像坐标系。', 'The circle center after coordinate correction must be finite and within +/-10000000 px. Check the center, the transform and the image coordinate frame.')
    }
  };
  const exact = messages[type]?.[error];
  if (exact) return exact;

  if (type === 'image.crop') {
    if (error.startsWith('image.crop.roiClipped:'))
      return text('裁剪区域越出输入图像边界，严格边界模式已阻止本次裁剪。请将 ROI 移入图像，或把边界模式改回“允许裁切”。',
        'The crop region extends beyond the input image, and strict boundary mode blocked this crop. Move the ROI inside the image or switch boundary mode back to "Allow clipping".');
    if (error.startsWith('image.crop.fixedSizeTooSmall:'))
      return text('固定尺寸小于实际裁剪范围，为避免隐式缩放或截掉目标已停止。请增大输出宽高或缩小 ROI。',
        'The fixed output size is smaller than the tight crop. It stopped instead of scaling or truncating the target; enlarge output width/height or shrink the ROI.');
    if (error.startsWith('image.crop.paddingRequired:'))
      return text('固定尺寸输出超出输入图像范围，且未启用贴边补边。请启用“贴边补边”、减小输出宽高或移动 ROI。',
        'The fixed-size output extends beyond the input image and edge padding is disabled. Enable edge padding, reduce the output size or move the ROI.');
    if (error.startsWith('image.crop.invalidBoundaryMode:'))
      return text('边界模式无效，只能是允许裁切或严格边界。', 'Invalid boundary mode; use clip or strict.');
    if (error.startsWith('image.crop.invalidOutputMode:'))
      return text('输出模式无效，只能是紧包围框或固定尺寸。', 'Invalid output mode; use tight or fixed.');
    if (error.startsWith('image.crop.invalidOutputSize:'))
      return text('固定输出宽高必须为 1 至 16384 之间的整数。', 'Fixed output width and height must be integers between 1 and 16384.');
    if (error.startsWith('image.crop.pixelBudgetExceeded:'))
      return text('固定尺寸输出像素数过大，请减小输出宽高。', 'The fixed output contains too many pixels; reduce output width or height.');
  }

  if (type === 'roi.transform') {
    const boundedPose = error.match(/^Base\/current pose coordinates must be within ±([\d.]+) px\.$/);
    if (boundedPose) return text(`基准位姿和当前位姿坐标必须在 ±${boundedPose[1]} px 范围内。`, `The base and current pose coordinates must be within ±${boundedPose[1]} px.`);
    const invalidRoi = error.match(/^Unsupported ROI type '(.+)'\.$/);
    if (invalidRoi) return text(`不支持此 ROI 类型（${invalidRoi[1]}）。请使用矩形、圆形、多边形或笔刷 ROI。`, `This ROI type (${invalidRoi[1]}) is not supported. Use a rectangle, circle, polygon or brush ROI.`);
    if (error.startsWith('Brush ROI strokes need a valid mode, finite points within '))
      return text('笔刷 ROI 笔迹包含无效坐标、模式或宽度。请检查笔迹，并将笔宽设在 1 至 1024 px 之间。', 'The brush ROI strokes contain invalid coordinates, mode or width. Check the strokes and set the brush width within 1..1024 px.');
    if (error === 'The brush ROI may contain at most 500000 points.') return text('笔刷 ROI 最多允许 500000 个坐标点。', 'The brush ROI may contain at most 500000 points.');
    if (error === 'The polygon ROI must enclose a finite non-zero area.') return text('多边形 ROI 必须围成有限且非零的面积。', 'The polygon ROI must enclose a finite, non-zero area.');
    if (error.startsWith('The rectangle ROI needs positive dimensions and coordinates within '))
      return text('矩形 ROI 必须具有正宽高，且坐标需在允许范围内。', 'The rectangle ROI needs positive width and height, and coordinates within the allowed range.');
    if (error.startsWith('The circle ROI needs a positive radius and coordinates within '))
      return text('圆形 ROI 必须具有正半径，且坐标需在允许范围内。', 'The circle ROI needs a positive radius, and coordinates within the allowed range.');
    if (error.startsWith('The polygon ROI needs at least three finite points within '))
      return text('多边形 ROI 至少需要 3 个有效顶点，且坐标需在允许范围内。', 'The polygon ROI needs at least 3 finite vertices, and coordinates within the allowed range.');
  }
  return undefined;
}

type Props = {
  nodeId: string;
  catalog: NodeCatalogItem;
  result?: RunResult;
  receivedAt?: string;
  stale: boolean;
  draftResult?: boolean;
  expanded: boolean;
  onExpandedChange: (expanded: boolean) => void;
  requestError?: string;
};

function valueText(value: unknown, lang: Lang): string {
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  if (value === undefined || value === null) return '—';
  if (typeof value === 'boolean') return value ? text('是', 'Yes') : text('否', 'No');
  return typeof value === 'object' ? JSON.stringify(value) : String(value);
}

function summaryForDisplay(summary: Record<string, unknown>, lang: Lang) {
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return Object.fromEntries(Object.entries(summary).map(([key, value]) => [key,
    key === 'referenceImage' && typeof value === 'string' && value.length > 0
      ? text(`[图像数据已隐藏，${value.length.toLocaleString()} 个 Base64 字符]`, `[Image data hidden, ${value.length.toLocaleString()} Base64 characters]`)
      : value]));
}

function summaryJsonForDisplay(summary: Record<string, unknown>, lang: Lang) {
  return JSON.stringify(summaryForDisplay(summary, lang), null, 2);
}

function Values({ values, catalog, input = false }: { values: Record<string, VisionValueSnapshot>; catalog: NodeCatalogItem; input?: boolean }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const ports = input ? catalog.inputs : catalog.outputs;
  const labelForPort = (name: string) => {
    const port = ports.find((item) => item.name.toLowerCase() === name.toLowerCase());
    return port ? portDisplayName(port.name, port.label) : portDisplayName(name);
  };
  return <div className="node-result-table-wrap"><table className="node-info-table node-result-table">
    <thead><tr><th scope="col">{text('名称', 'Name')}</th><th scope="col">{text('类型', 'Type')}</th><th scope="col">{text('值', 'Value')}</th></tr></thead>
    <tbody>{Object.entries(values).map(([name, value]) => <tr key={name}>
      <td>{labelForPort(name)}</td>
      <td>{value.type}</td><td><span>{value.display || valueText(value.value, lang)}</span></td>
    </tr>)}</tbody>
  </table></div>;
}

export default function NodeExecutionResult({ nodeId, catalog, result, receivedAt, stale, draftResult, expanded, onExpandedChange, requestError }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const bodyId = useId();
  const reports = (result?.nodeReports ?? []).filter((report) => report.nodeId === nodeId);
  const report = reports[reports.length - 1];
  const notFound = Boolean(report?.success && report.summary.found === false && measurementNodeTypes.has(catalog.type));
  const idempotencyConflict = catalog.type === 'output.database' && report?.success && report.summary.idempotencyConflict === true;
  const fuseCameraIds = catalog.type === 'image.fuse' && report?.success && Array.isArray(report.summary.cameraIds)
    ? report.summary.cameraIds.filter((id): id is string => typeof id === 'string') : [];
  const notFoundMessage = measurementNotFoundMessage(catalog.type, report?.summary, lang);
  const reportErrorMessage = report?.error ? executionErrorMessage(catalog, report.error, lang) : undefined;
  const cropSummary = catalog.type === 'image.crop' && report?.success ? report.summary : undefined;
  const cropNumber = (key: string) => typeof cropSummary?.[key] === 'number' && Number.isFinite(cropSummary[key]) ? cropSummary[key] as number : undefined;
  const cropClippedDetail = cropSummary?.partiallyClipped === true ? (() => {
    const requestedWidth = cropNumber('requestedWidth');
    const requestedHeight = cropNumber('requestedHeight');
    const actualWidth = cropNumber('tightWidth') ?? cropNumber('width');
    const actualHeight = cropNumber('tightHeight') ?? cropNumber('height');
    const sides: string[] = [];
    const clippedLeft = cropNumber('clippedLeft') ?? 0;
    const clippedTop = cropNumber('clippedTop') ?? 0;
    const clippedRight = cropNumber('clippedRight') ?? 0;
    const clippedBottom = cropNumber('clippedBottom') ?? 0;
    if (clippedLeft > 0) sides.push(text(`左 ${clippedLeft} px`, `left ${clippedLeft} px`));
    if (clippedTop > 0) sides.push(text(`上 ${clippedTop} px`, `top ${clippedTop} px`));
    if (clippedRight > 0) sides.push(text(`右 ${clippedRight} px`, `right ${clippedRight} px`));
    if (clippedBottom > 0) sides.push(text(`下 ${clippedBottom} px`, `bottom ${clippedBottom} px`));
    if (requestedWidth === undefined || requestedHeight === undefined || actualWidth === undefined || actualHeight === undefined || sides.length === 0)
      return text('请求的 ROI 超出输入图像边界，只保留了图像内的部分像素。',
        'The requested ROI extends beyond the input image, so only pixels inside the image were kept.');
    return text(`请求 ${requestedWidth}×${requestedHeight} px，实际只保留 ${actualWidth}×${actualHeight} px；越界截掉：${sides.join('、')}。`,
      `Requested ${requestedWidth}×${requestedHeight} px, only ${actualWidth}×${actualHeight} px kept; clipped: ${sides.join(', ')}.`);
  })() : undefined;
  const reportSummaryKeys = report && geometryResultNodeTypes.has(catalog.type)
    ? pickSummaryKeys(report.summary, catalog.type,
      ['measure.caliperLine', 'measure.caliperCircle', 'measure.caliper'].includes(catalog.type) ? 5 : 4) : [];
  const insufficientSamplesKey = report?.summary.reason === 'profile-has-insufficient-contiguous-samples'
    ? catalog.type === 'measure.caliperLine' ? 'profilesWithInsufficientContiguousSamples'
      : catalog.type === 'measure.caliperCircle' ? 'spokesWithInsufficientContiguousSamples'
        : undefined
    : undefined;
  const prominentSummaryKeys = insufficientSamplesKey
    ? ['found', insufficientSamplesKey, ...reportSummaryKeys.filter(key => !['found', 'x', 'y', 'edgeX', 'edgeY', 'strength', insufficientSamplesKey, 'reason'].includes(key))].slice(0, 5)
    : report?.summary.reason === 'no-edge-above-threshold'
    ? catalog.type === 'measure.caliperLine'
      ? ['found', 'sampleCount', 'rejectedCalipers', 'caliperCount', 'minContrast'].filter(key => key in report.summary).slice(0, 5)
      : catalog.type === 'measure.caliperCircle'
        ? ['found', 'sampleCount', 'rejectedSpokes', 'spokes', 'minContrast'].filter(key => key in report.summary).slice(0, 5)
        : ['found', 'sampleCount', 'minContrast', 'polarity', 'direction'].filter(key => key in report.summary).slice(0, 5)
    : report?.summary.reason === 'insufficient-valid-calipers'
    ? ['found', 'sampleCount', 'minValidCalipers', catalog.type === 'measure.caliperCircle' ? 'rejectedSpokes' : 'rejectedCalipers', 'ignoredByFit']
      .filter(key => key in report.summary).slice(0, 5)
    : report?.summary.reason === 'fit-error-exceeds-tolerance'
    ? ['found', 'fitError', 'maxFitError', 'sampleCount', 'ignoredByFit'].filter(key => key in report.summary).slice(0, 5)
    : report?.summary.reason === 'fitted-radius-outside-tolerance'
    ? ['found', 'fittedRadius', 'nominalRadius', 'radiusDelta', 'fitRadiusTolerance'].filter(key => key in report.summary).slice(0, 5)
    : report?.summary.reason === 'all-spokes-exceed-max-radius-deviation'
    ? ['found', 'spokesWithEdgeCandidate', 'rejectedByDeviation', 'maxRadiusDeviation'].filter(key => key in report.summary).slice(0, 5)
    : catalog.type === 'measure.caliper' && report?.summary.found === false
    ? ['found', ...reportSummaryKeys.filter(key => !['found', 'x', 'y', 'strength', 'reason'].includes(key))].slice(0, 4)
    : reportSummaryKeys;
  return <section className="node-execution-result" aria-label={text('本节点运行结果', 'Node run result')}>
    <button type="button" className="node-result-heading" aria-label={text('本节点运行结果', 'Node run result')} aria-expanded={expanded}
      aria-controls={bodyId} onClick={() => onExpandedChange(!expanded)}>
      <span aria-hidden="true">{expanded ? '▾' : '▸'}</span><strong>{text('本节点运行结果', 'Node run result')}</strong>
      {requestError && <Tag color="error">{text('本次测试未完成', 'This test did not complete')}</Tag>}
      {report && <>{notFound
        ? <Tag color="warning">{text('未找到有效结果', 'No valid result found')}</Tag>
        : <Tag color={report.success ? 'success' : 'error'}><ExecutionStatus status={report.success ? (report.phase === 'Warmup' ? 'warmup' : 'ok') : 'error'} label={`${requestError ? text('上次', 'Previous: ') : ''}${report.success ? (report.phase === 'Warmup' ? text('预热成功', 'warmup succeeded') : text('执行成功', 'run succeeded')) : text('执行失败', 'run failed')}`} /></Tag>}
        {idempotencyConflict && <Tag color="warning">{text('幂等冲突', 'Idempotency conflict')}</Tag>}
        {cropSummary?.partiallyClipped === true && <Tag color="orange">{text('部分越界', 'Partially clipped')}</Tag>}
        {cropSummary?.roiSource === 'wholeImage' && <Tag>{text('未设置 ROI，使用整图', 'No ROI set; using the whole image')}</Tag>}
        {cropSummary?.outputMode === 'fixed' && <Tag color="blue">{text(`固定尺寸 ${cropNumber('width') ?? '—'}×${cropNumber('height') ?? '—'}`, `Fixed ${cropNumber('width') ?? '—'}×${cropNumber('height') ?? '—'}`)}</Tag>}
        <span>{report.durationMs.toFixed(2)} {text('毫秒', 'ms')}</span></>}
      {!result && !requestError && <span>{text('尚无结果', 'No result yet')}</span>}
      {result && !report && <Tag color={result.success ? 'default' : 'error'}>{result.success ? text('本节点未执行', 'This node did not run') : text('运行失败', 'Run failed')}</Tag>}
      {stale && result && <Tag color="gold"><ExecutionStatus status="stale" label={text('已过期 · 当前参数待运行', 'Stale · current parameters not yet run')} /></Tag>}
      <span className="node-result-toggle-label">{expanded ? text('收起', 'Collapse') : text('展开', 'Expand')}</span>
    </button>
    <div id={bodyId} hidden={!expanded} className="node-result-content">
    {requestError && <Alert type="error" showIcon title={text('本次节点测试未完成', 'This node test did not complete')} description={requestError} />}
    {!result ? <p className="node-info-muted">{text('尚无运行结果。可使用暂存参数运行此节点；测试会预热上游输入。', 'No run result yet. You can run this node with the staged parameters; the test warms up the upstream inputs.')}</p> : <>
      <p className="node-result-time">{draftResult ? text('暂存参数测试', 'Staged-parameter test') : text('流程运行结果', 'Flow run result')}{receivedAt ? ` · ${text('更新于', 'Updated')} ${new Date(receivedAt).toLocaleString()}` : ''}{reports.length > 1 ? ` · ${text(`显示最近一次（共 ${reports.length} 次）`, `showing the latest of ${reports.length} runs`)}` : ''}</p>
      {!report && <Alert type={result.success ? 'info' : 'error'} showIcon title={text('本次运行未产生此节点的报告', 'This run produced no report for this node')} description={result.error ?? result.haltReason ?? text('该节点未执行，请检查上游输入或分支条件。', 'This node did not run; check the upstream inputs or the branch conditions.')} />}
      {report?.error && <Alert type="error" showIcon title={reportErrorMessage ? text('节点执行失败', 'Node execution failed') : report.error}
        description={reportErrorMessage && <div><p>{reportErrorMessage}</p><details><summary>{text('查看原始诊断', 'View raw diagnostic')}</summary><pre>{report.error}</pre></details></div>} />}
      {notFoundMessage && <Alert type="warning" showIcon title={text('节点已运行，但未检出目标', 'The node ran but did not detect the target')} description={notFoundMessage} />}
      {cropClippedDetail && <Alert type="warning" showIcon title={text('裁剪区域部分越界', 'Crop region partially outside the image')} description={cropClippedDetail} />}
      {idempotencyConflict && <Alert type="warning" showIcon title={text('结果落库发生幂等冲突', 'Idempotency conflict while persisting the result')}
        description={text('本次提交的业务键或结果与首条记录不同。已保留并返回首条记录。', 'The business key or result of this submission differs from the first record. The first record was kept and returned.')} />}
      {(catalog.type === 'measure.profileFilter' || catalog.type === 'measure.roughness') && report?.success && report.summary.kernelTruncated === true
        && <Alert type="warning" showIcon title={text('轮廓长度限制了高斯核', 'Contour length limited the Gaussian kernel')}
          description={text('轮廓长度不足以覆盖指定截止波长对应的完整滤波核。报告已标记此结果。', 'The contour is too short to cover the full filter kernel for the specified cutoff wavelength. The report has flagged this result.')} />}
      {catalog.type === 'measure.roughness' && report?.success && report.summary.rzSamplingLengths === 0
        && <Alert type="info" showIcon title={text('Rz 采用整段峰谷差', 'Rz uses the full-segment peak-to-valley difference')}
          description={text('实际评定窗口不足以划分五个取样段。', 'The actual evaluation window is too short to divide into five sampling segments.')} />}
      {catalog.type === 'tolerance.stackup' && report?.success && report.summary.gateEnabled === true
        && report.summary.withinTolerance === false && <Alert type="warning" showIcon title={text('尺寸链超出目标公差', 'The stack-up exceeds the target tolerance')}
          description={report.summary.gateMode === 'interval' ? text('计算区间至少有一端越界。', 'At least one end of the computed interval is out of bounds.') : text('闭合名义值越界。', 'The closing nominal value is out of bounds.')} />}
      {catalog.type === 'recognition.barcodeQuality' && report?.success && report.summary.decodeStatus === 'unverified'
        && <Alert type="warning" showIcon title={text('条码解码未验证', 'Barcode decode not verified')}
          description={report.summary.warning
            ? text('当前使用旧配方的兼容策略，仍可输出判定。将条码识别的 found 接到 decodeOk，再选择「要求解码结果」。', 'A legacy-compatible strategy is in use and a verdict is still emitted. Connect the found output of the barcode reader to decodeOk, then choose "Require decode result".')
            : text('如需合格判定，请启用等级，并将条码识别的 found 接到 decodeOk。', 'To emit a pass/fail verdict, enable grading and connect the found output of the barcode reader to decodeOk.')} />}
      {catalog.type === 'measure.contourThickness' && report?.success && report.summary.found === true
        && report.summary.withinTolerance === false && <Alert type="warning" showIcon title={text('壁厚超出公差', 'Wall thickness out of tolerance')}
          description={text('已得到有效测量结果，但壁厚超出设定范围。请查看红色测量线和最薄处标注。', 'A valid measurement was obtained, but the wall thickness is outside the configured range. Check the red measurement line and the thinnest-point marker.')} />}
      {report && <>
        <MatchingAutoTuneReport summary={report.summary} />
        {(() => {
          const s = report.summary ?? {};
          const num = (k: string) => (typeof s[k] === 'number' && Number.isFinite(s[k]) ? s[k] as number : undefined);
          const str = (k: string) => (typeof s[k] === 'string' && s[k] ? s[k] as string : undefined);
          const confidence = num('confidence');
          const ciLower = num('confidenceIntervalLower');
          const ciUpper = num('confidenceIntervalUpper');
          const uncertainty = num('uncertainty');
          const failureReason = str('failureReason');
          const releaseBlocked = s.releaseBlocked === true;
          const modelVersion = str('modelVersion');
          const templateVersion = str('templateVersion');
          const thresholdVersion = str('thresholdVersion');
          const hasContractMeta = confidence !== undefined || ciLower !== undefined || ciUpper !== undefined ||
            uncertainty !== undefined || failureReason !== undefined || releaseBlocked ||
            modelVersion !== undefined || templateVersion !== undefined || thresholdVersion !== undefined;
          if (!hasContractMeta) return null;
          return (
            <div className="node-result-scalars" aria-label={text('算法质量与版本', 'Algorithm quality & versions')}>
              {releaseBlocked && <Tag color="error">{text('阻断放行', 'Release blocked')}</Tag>}
              {failureReason && <Tag color="warning">{text(`失败原因: ${failureReason}`, `Failure reason: ${failureReason}`)}</Tag>}
              {confidence !== undefined && <span><b>{text('置信度', 'Confidence')}</b> {(confidence * 100).toFixed(1)}%</span>}
              {ciLower !== undefined && ciUpper !== undefined && (
                <span><b>{text('置信区间', 'CI')}</b> [{ciLower.toFixed(4)}, {ciUpper.toFixed(4)}]</span>
              )}
              {uncertainty !== undefined && <span><b>{text('不确定度', 'Uncertainty')}</b> ±{uncertainty.toFixed(4)}</span>}
              {modelVersion && <Tag color="blue">{text(`模型 ${modelVersion}`, `Model ${modelVersion}`)}</Tag>}
              {templateVersion && <Tag color="cyan">{text(`模板 ${templateVersion}`, `Template ${templateVersion}`)}</Tag>}
              {thresholdVersion && <Tag color="purple">{text(`阈值 ${thresholdVersion}`, `Threshold ${thresholdVersion}`)}</Tag>}
            </div>
          );
        })()}
        {fuseCameraIds.length > 0 && <div className="node-result-scalars">
          <span><b>{text('参与融合的相机', 'Cameras in the fusion')}</b> {fuseCameraIds.join(lang === 'en' ? ', ' : '、')}</span>
        </div>}
        {prominentSummaryKeys.length > 0 && <div className="node-result-scalars" aria-label={text('关键测量结果', 'Key measurement results')}>
          {prominentSummaryKeys.map(key => <span key={key}><b>{portDisplayName(key)}</b> {valueText(report.summary[key], lang)}</span>)}
        </div>}
        {report.outputs && Object.keys(report.outputs).length > 0 ? <Values values={report.outputs} catalog={catalog} />
          : <div className="node-result-scalars">{Object.entries(summaryForDisplay(report.summary, lang)).map(([key, value]) => <span key={key}><b>{portDisplayName(key)}</b> {valueText(value, lang)}</span>)}</div>}
        {report.inputs && Object.keys(report.inputs).length > 0 && <details><summary>{text('本次运行的输入', 'Inputs of this run')}</summary><Values values={report.inputs} catalog={catalog} input /></details>}
        <details><summary>{text('完整摘要', 'Full summary')}</summary><pre className="debug-json">{summaryJsonForDisplay(report.summary, lang)}</pre></details>
      </>}
    </>}
    </div>
  </section>;
}
