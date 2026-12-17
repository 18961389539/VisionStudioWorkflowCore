import type { Edge, Node } from '@xyflow/react';
import type { PixelBuffer } from './imagePixels';
import { readPixel } from './imagePixels';
import type { VisionRoi } from './types';

/**
 * Valid-region helpers for nodes that publish a validMask (undistortion and calibrated plane mapping).
 *
 * Such a node emits a validMask whose 255 pixels are fully supported by the source image
 * under the actual resampling kernel. Grid rectification uses the same port for the rectified
 * lattice: 255 means the sample lies inside the source grid, and pixels outside that boundary
 * are not in the output. Downstream ROIs and measurement geometry only stay trustworthy
 * while they remain inside that mask; these helpers trace the pixel frame back to the mask producer
 * and sample the displayed geometry against the mask.
 */

/** Nodes whose image output carries a same-frame validMask output. */
export const VALID_MASK_NODE_TYPES = new Set([
  'image.undistort', 'jlvision.worldplanedirect', 'jlvision.worldplaneapply', 'calibration.gridrectification'
]);

export type ValidRegionGeometry =
  | { type: 'line'; start: { x: number; y: number }; end: { x: number; y: number }; profileWidth?: number }
  | { type: 'circle'; center: { x: number; y: number }; radius: number; band?: number;
      angleStartDeg?: number; angleEndDeg?: number; profileWidth?: number };

export type ValidRegionUsage = {
  roiSamples: number;
  roiInvalid: number;
  geometrySamples: number;
  geometryInvalid: number;
  invalidRatio: number;
  hasOverlap: boolean;
};

type SamplePoint = { x: number; y: number };

/**
 * Walks the pixel-preserving upstream chain from a displayed image node and returns the first
 * node with a same-frame validMask (image.undistort / worldPlaneDirect / worldPlaneApply / gridRectification).
 * Frame-changing steps (crop, resize, warp, a second mask producer, …) stop the walk so a stale
 * mask is never overlaid on a different frame.
 */
export function findUndistortFrameSource(
  imageNodeId: string | undefined,
  nodes: Node[],
  edges: Edge[],
  preservingTypes: ReadonlySet<string>,
  changesFrame?: (node: Node) => boolean,
): string | undefined {
  let currentId = imageNodeId;
  const visited = new Set<string>();
  while (currentId && !visited.has(currentId)) {
    visited.add(currentId);
    const node = nodes.find(item => item.id === currentId);
    if (!node) return undefined;
    const type = String(node.data?.typeKey ?? '').toLowerCase();
    if (VALID_MASK_NODE_TYPES.has(type)) return node.id;
    if (!preservingTypes.has(type) || changesFrame?.(node)) return undefined;
    const edge = edges.find(item => item.target === currentId && (item.targetHandle ?? '').toLowerCase() === 'image');
    currentId = edge?.source;
  }
  return undefined;
}

const maskValueAt = (buffer: PixelBuffer, x: number, y: number, width: number, height: number): boolean => {
  const pixel = readPixel(buffer, Math.floor(x), Math.floor(y), width, height);
  if (!pixel) return false;
  return (pixel.r + pixel.g + pixel.b) / 3 >= 128;
};

function sampleSegment(start: SamplePoint, end: SamplePoint, step: number, out: SamplePoint[], limit = 2048) {
  const dx = end.x - start.x;
  const dy = end.y - start.y;
  const length = Math.hypot(dx, dy);
  if (!Number.isFinite(length) || length <= 0) { out.push({ x: start.x, y: start.y }); return; }
  const count = Math.min(limit, Math.max(1, Math.ceil(length / Math.max(step, 0.5))));
  for (let index = 0; index <= count; index++) {
    const t = index / count;
    out.push({ x: start.x + dx * t, y: start.y + dy * t });
  }
}

function pointInPolygon(x: number, y: number, points: ReadonlyArray<{ x: number; y: number }>): boolean {
  let inside = false;
  for (let i = 0, j = points.length - 1; i < points.length; j = i++) {
    const xi = points[i].x, yi = points[i].y;
    const xj = points[j].x, yj = points[j].y;
    if ((yi > y) !== (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
  }
  return inside;
}

function sampleRoi(roi: VisionRoi, out: SamplePoint[]) {
  if (roi.type === 'Rectangle') {
    const { x, y, width, height } = roi;
    if (![x, y, width, height].every(Number.isFinite) || width <= 0 || height <= 0) return;
    const step = Math.max(1, Math.sqrt(width * height / 1024));
    for (let gy = y + step / 2; gy < y + height; gy += step)
    for (let gx = x + step / 2; gx < x + width; gx += step) out.push({ x: gx, y: gy });
    sampleSegment({ x, y }, { x: x + width, y }, step, out);
    sampleSegment({ x, y: y + height }, { x: x + width, y: y + height }, step, out);
    sampleSegment({ x, y }, { x, y: y + height }, step, out);
    sampleSegment({ x: x + width, y }, { x: x + width, y: y + height }, step, out);
    return;
  }
  if (roi.type === 'Circle') {
    const { x, y, radius } = roi;
    if (![x, y, radius].every(Number.isFinite) || radius <= 0) return;
    const step = Math.max(1, Math.sqrt(Math.PI * radius * radius / 1024));
    for (let gy = y - radius + step / 2; gy < y + radius; gy += step)
    for (let gx = x - radius + step / 2; gx < x + radius; gx += step)
      if (Math.hypot(gx - x, gy - y) <= radius) out.push({ x: gx, y: gy });
    const boundary = Math.min(512, Math.max(24, Math.ceil(2 * Math.PI * radius / step)));
    for (let index = 0; index < boundary; index++) {
      const angle = index / boundary * Math.PI * 2;
      out.push({ x: x + radius * Math.cos(angle), y: y + radius * Math.sin(angle) });
    }
    return;
  }
  if (roi.type === 'Polygon') {
    const points = Array.isArray(roi.points) ? roi.points.filter(point => point && Number.isFinite(point.x) && Number.isFinite(point.y)) : [];
    if (points.length < 3) return;
    const minX = Math.min(...points.map(point => point.x)); const maxX = Math.max(...points.map(point => point.x));
    const minY = Math.min(...points.map(point => point.y)); const maxY = Math.max(...points.map(point => point.y));
    const step = Math.max(1, Math.sqrt((maxX - minX) * (maxY - minY) / 1024));
    for (let gy = minY + step / 2; gy < maxY; gy += step)
    for (let gx = minX + step / 2; gx < maxX; gx += step)
      if (pointInPolygon(gx, gy, points)) out.push({ x: gx, y: gy });
    for (let index = 0; index < points.length; index++)
      sampleSegment(points[index], points[(index + 1) % points.length], step, out);
    return;
  }
  if (roi.type === 'Brush') {
    for (const stroke of Array.isArray(roi.strokes) ? roi.strokes : []) {
      if (!stroke || stroke.mode !== 'Add' || !Number.isFinite(stroke.width) || !Array.isArray(stroke.points) || stroke.points.length === 0) continue;
      const half = Math.max(0.5, stroke.width / 2);
      const centers: SamplePoint[] = [];
      if (stroke.points.length === 1) centers.push(stroke.points[0]);
      for (let index = 1; index < stroke.points.length; index++)
        sampleSegment(stroke.points[index - 1], stroke.points[index], Math.max(1, stroke.width / 2), centers);
      for (let index = 0; index < stroke.points.length; index++) {
        const previous = stroke.points[Math.max(0, index - 1)];
        const next = stroke.points[Math.min(stroke.points.length - 1, index + 1)];
        const dx = next.x - previous.x; const dy = next.y - previous.y; const length = Math.hypot(dx, dy) || 1;
        const nx = -dy / length * half; const ny = dx / length * half;
        const point = stroke.points[index];
        centers.push({ x: point.x + nx, y: point.y + ny }, { x: point.x - nx, y: point.y - ny });
      }
      out.push(...centers);
    }
  }
}

function sampleGeometry(geometry: ValidRegionGeometry, out: SamplePoint[]) {
  if (geometry.type === 'line') {
    const { start, end } = geometry;
    if (![start.x, start.y, end.x, end.y].every(Number.isFinite)) return;
    const length = Math.hypot(end.x - start.x, end.y - start.y);
    const step = Math.max(1, length / 256);
    sampleSegment(start, end, step, out);
    const halfWidth = Math.max(0, geometry.profileWidth ?? 0) / 2;
    if (halfWidth > 0 && length > 0) {
      const nx = -(end.y - start.y) / length * halfWidth;
      const ny = (end.x - start.x) / length * halfWidth;
      sampleSegment({ x: start.x + nx, y: start.y + ny }, { x: end.x + nx, y: end.y + ny }, step, out);
      sampleSegment({ x: start.x - nx, y: start.y - ny }, { x: end.x - nx, y: end.y - ny }, step, out);
    }
    return;
  }
  const { center, radius } = geometry;
  if (![center.x, center.y, radius].every(Number.isFinite) || radius <= 0) return;
  const start = geometry.angleStartDeg ?? -180;
  const end = geometry.angleEndDeg ?? 180;
  let span = end - start;
  if (span >= 359.999) span = 360;
  else { span %= 360; if (span <= 0) span += 360; }
  const step = Math.max(1, radius * Math.abs(span * Math.PI / 180) / 180);
  const radii = [radius];
  const band = Math.max(0, geometry.band ?? 0);
  if (band > 0) radii.push(Math.max(0.5, radius - band), radius + band);
  const halfWidth = Math.max(0, geometry.profileWidth ?? 0) / 2;
  if (halfWidth > 0) radii.push(radius - halfWidth, radius + halfWidth);
  for (const r of radii) {
    const arc = Math.min(720, Math.max(16, Math.ceil(Math.abs(span * Math.PI / 180) * r / step)));
    for (let index = 0; index <= arc; index++) {
      const angle = (start + span * index / arc) * Math.PI / 180;
      out.push({ x: center.x + r * Math.cos(angle), y: center.y + r * Math.sin(angle) });
    }
  }
}

/** Samples an ROI and/or caliper geometry against the valid mask in the same pixel frame. */
export function evaluateValidRegionUsage(
  buffer: PixelBuffer,
  input: { width: number; height: number; roi?: VisionRoi; geometry?: ValidRegionGeometry },
): ValidRegionUsage | undefined {
  if (!buffer.width || !buffer.height || input.width <= 0 || input.height <= 0) return undefined;
  const roiSamples: SamplePoint[] = [];
  const geometrySamples: SamplePoint[] = [];
  if (input.roi) sampleRoi(input.roi, roiSamples);
  if (input.geometry) sampleGeometry(input.geometry, geometrySamples);
  const total = roiSamples.length + geometrySamples.length;
  if (total === 0) return undefined;
  const countInvalid = (samples: SamplePoint[]) => samples.reduce((count, point) =>
    count + (maskValueAt(buffer, point.x, point.y, input.width, input.height) ? 0 : 1), 0);
  const roiInvalid = countInvalid(roiSamples);
  const geometryInvalid = countInvalid(geometrySamples);
  const invalid = roiInvalid + geometryInvalid;
  return {
    roiSamples: roiSamples.length,
    roiInvalid,
    geometrySamples: geometrySamples.length,
    geometryInvalid,
    invalidRatio: invalid / total,
    hasOverlap: invalid > 0
  };
}
