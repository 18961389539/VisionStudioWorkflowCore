/**
 * 图像调试窗口的集成逻辑（2026-12）：把 imageProbe 的数值核心组装成专业视觉软件的操作：
 * 鼠标位置取样（灰度 + 16 位原始值 + 图像/物理坐标）、放大镜邻域、过/欠曝判定、ROI 精确数值编辑（含夹紧）、
 * 原图与结果图同步缩放。纯函数、无 React 依赖，便于单测；组件见 ImageDebugWindow。
 */
import type { PixelBuffer } from './imagePixels';
import { applyWindowLevel, type RoiRect } from './imageProbe';

export interface Calibration2D {
  mmPerPixelX: number;
  mmPerPixelY: number;
  originXMm?: number;
  originYMm?: number;
}

export interface PhysicalPoint {
  xMm: number;
  yMm: number;
}

export interface PixelReadout {
  x: number;
  y: number;
  gray: number;
  rgb: { r: number; g: number; b: number };
  /** 16 位等原位深的原始像素值（若提供 16 位源）。 */
  rawValue?: number;
  /** 经窗宽窗位映射到 0..255 的显示值（若提供窗参数）。 */
  displayValue?: number;
  /** 图像坐标对应的物理坐标（若提供标定）。 */
  physical?: PhysicalPoint;
}

const clamp = (value: number, min: number, max: number): number => Math.max(min, Math.min(max, value));

/** 取样 8 位 RGBA 缓冲的某个像素（灰度取 RGB 均值），越界返回 null。 */
export function readPixel8(buffer: PixelBuffer, x: number, y: number): PixelReadout | null {
  if (x < 0 || y < 0 || x >= buffer.width || y >= buffer.height) return null;
  const offset = (y * buffer.width + x) * 4;
  const r = buffer.data[offset];
  const g = buffer.data[offset + 1];
  const b = buffer.data[offset + 2];
  return { x, y, gray: Math.round((r + g + b) / 3), rgb: { r, g, b } };
}

/** 取样 16 位灰度原始值（并可经窗宽窗位映射显示值），越界返回 null。 */
export function readPixel16(
  values: Uint16Array | Uint8Array | number[],
  width: number,
  height: number,
  x: number,
  y: number,
  window?: { center: number; width: number; outMax?: number },
): PixelReadout | null {
  if (x < 0 || y < 0 || x >= width || y >= height) return null;
  const raw = Number(values[y * width + x]);
  const display = window ? applyWindowLevel(raw, window.center, window.width, window.outMax ?? 255) : raw;
  const gray = clamp(Math.round(display), 0, 255);
  return { x, y, gray, rgb: { r: gray, g: gray, b: gray }, rawValue: raw, displayValue: display };
}

/** 图像坐标 → 物理坐标（mm）。 */
export function toPhysical(x: number, y: number, calibration?: Calibration2D): PhysicalPoint | undefined {
  if (!calibration || !Number.isFinite(calibration.mmPerPixelX) || !Number.isFinite(calibration.mmPerPixelY)) return undefined;
  return {
    xMm: (calibration.originXMm ?? 0) + x * calibration.mmPerPixelX,
    yMm: (calibration.originYMm ?? 0) + y * calibration.mmPerPixelY,
  };
}

/** 放大镜：以 (cx,cy) 为中心的 size×size 灰度邻域（越界按最近像素夹紧），并给出 min/max。 */
export function magnifier(buffer: PixelBuffer, cx: number, cy: number, size = 9): { size: number; values: number[][]; min: number; max: number } {
  const radius = Math.floor(Math.max(1, size) / 2);
  const values: number[][] = [];
  let min = Infinity;
  let max = -Infinity;
  for (let dy = -radius; dy <= radius; dy += 1) {
    const row: number[] = [];
    for (let dx = -radius; dx <= radius; dx += 1) {
      const px = clamp(cx + dx, 0, buffer.width - 1);
      const py = clamp(cy + dy, 0, buffer.height - 1);
      const offset = (py * buffer.width + px) * 4;
      const gray = Math.round((buffer.data[offset] + buffer.data[offset + 1] + buffer.data[offset + 2]) / 3);
      row.push(gray);
      if (gray < min) min = gray;
      if (gray > max) max = gray;
    }
    values.push(row);
  }
  return { size: values.length, values, min: Number.isFinite(min) ? min : 0, max: Number.isFinite(max) ? max : 0 };
}

export type ExposureKind = 'over' | 'under' | 'normal';

/** 过/欠曝判定：>= max*overRatio 视为过曝，<= max*underRatio 视为欠曝。 */
export function classifyExposure(value: number, maxValue = 255, overRatio = 0.98, underRatio = 0.02): ExposureKind {
  if (!Number.isFinite(value)) return 'normal';
  if (value >= maxValue * overRatio) return 'over';
  if (value <= maxValue * underRatio) return 'under';
  return 'normal';
}

export interface ExposureStats {
  over: number;
  under: number;
  total: number;
  overRatio: number;
  underRatio: number;
}

/** 统计整幅图像（或给定像素集）的过曝/欠曝数量与比例，用于过曝/欠曝显示。 */
export function exposureStats(values: ArrayLike<number>, maxValue = 255, overRatio = 0.98, underRatio = 0.02): ExposureStats {
  let over = 0;
  let under = 0;
  let total = 0;
  for (let i = 0; i < values.length; i += 1) {
    const v = values[i];
    if (!Number.isFinite(v)) continue;
    total += 1;
    const kind = classifyExposure(v, maxValue, overRatio, underRatio);
    if (kind === 'over') over += 1;
    else if (kind === 'under') under += 1;
  }
  return { over, under, total, overRatio: total === 0 ? 0 : over / total, underRatio: total === 0 ? 0 : under / total };
}

/** ROI 夹紧到图像范围（宽高至少 1）。 */
export function clampRoi(roi: RoiRect, imageWidth: number, imageHeight: number): RoiRect {
  const x = clamp(Math.round(roi.x), 0, Math.max(0, imageWidth - 1));
  const y = clamp(Math.round(roi.y), 0, Math.max(0, imageHeight - 1));
  const width = clamp(Math.round(roi.width), 1, Math.max(1, imageWidth - x));
  const height = clamp(Math.round(roi.height), 1, Math.max(1, imageHeight - y));
  return { x, y, width, height };
}

/** ROI 精确数值编辑：设置单个字段后整体夹紧（供界面上的数值输入框使用）。 */
export function editRoiField(
  roi: RoiRect,
  field: 'x' | 'y' | 'width' | 'height',
  value: number,
  imageWidth: number,
  imageHeight: number,
): RoiRect {
  const next: RoiRect = { ...roi, [field]: Number.isFinite(value) ? value : roi[field] };
  return clampRoi(next, imageWidth, imageHeight);
}

export interface Viewport {
  scaleX: number;
  scaleY: number;
  translateX: number;
  translateY: number;
}

/** 原图与结果图同步缩放：linked=true 时结果图沿用原图视口，保证两图逐像素对齐。 */
export function syncViewports(original: Viewport, result: Viewport, linked: boolean): { original: Viewport; result: Viewport } {
  return linked ? { original, result: { ...original } } : { original, result };
}