/**
 * 专业图像调试窗口的计算核心（纯函数、可单测）：
 * 颜色空间转换（RGB/HSV/Lab）、直线灰度剖面、ROI 直方图、16 位窗宽窗位映射、物理尺寸换算。
 * UI（ImageViewer/Readout）只负责显示与交互，这里保证数值可复现、可测试。
 */
import type { PixelBuffer } from './imagePixels';
export type { PixelBuffer } from './imagePixels';

export interface Rgb { r: number; g: number; b: number; }
export interface Hsv { h: number; s: number; v: number; }
export interface Lab { l: number; a: number; b: number; }

const clampByte = (value: number): number => Math.max(0, Math.min(255, value));

export function rgbToHsv(r: number, g: number, b: number): Hsv {
  const rn = clampByte(r) / 255;
  const gn = clampByte(g) / 255;
  const bn = clampByte(b) / 255;
  const max = Math.max(rn, gn, bn);
  const min = Math.min(rn, gn, bn);
  const delta = max - min;
  let h = 0;
  if (delta > 0) {
    if (max === rn) h = ((gn - bn) / delta) % 6;
    else if (max === gn) h = (bn - rn) / delta + 2;
    else h = (rn - gn) / delta + 4;
    h *= 60;
    if (h < 0) h += 360;
  }
  const s = max === 0 ? 0 : delta / max;
  return { h, s, v: max };
}

const srgbToLinear = (value: number): number => {
  const c = clampByte(value) / 255;
  return c <= 0.04045 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
};

export function rgbToLab(r: number, g: number, b: number): Lab {
  const rl = srgbToLinear(r);
  const gl = srgbToLinear(g);
  const bl = srgbToLinear(b);
  // sRGB → XYZ（D65）
  const x = (rl * 0.4124 + gl * 0.3576 + bl * 0.1805) / 0.95047;
  const y = rl * 0.2126 + gl * 0.7152 + bl * 0.0722;
  const z = (rl * 0.0193 + gl * 0.1192 + bl * 0.9505) / 1.08883;
  const f = (t: number): number => (t > 0.008856 ? Math.cbrt(t) : 7.787 * t + 16 / 116);
  const fx = f(x);
  const fy = f(y);
  const fz = f(z);
  return { l: 116 * fy - 16, a: 500 * (fx - fy), b: 200 * (fy - fz) };
}

export type GrayChannel = 'r' | 'g' | 'b' | 'gray';

/** 从 RGBA 像素缓冲抽取单通道灰度值（灰度取 RGB 均值），供剖面/直方图使用。 */
export function extractChannel(buffer: PixelBuffer, channel: GrayChannel = 'gray'): { values: Float64Array; width: number; height: number } {
  const { data, width, height } = buffer;
  const values = new Float64Array(width * height);
  for (let i = 0, p = 0; i < data.length; i += 4, p += 1) {
    const r = data[i];
    const g = data[i + 1];
    const b = data[i + 2];
    values[p] = channel === 'r' ? r : channel === 'g' ? g : channel === 'b' ? b : (r + g + b) / 3;
  }
  return { values, width, height };
}

/** 直线灰度剖面：沿 (x0,y0)→(x1,y1) 最近邻采样 samples 个点。 */
export function sampleLineProfile(
  values: ArrayLike<number>,
  width: number,
  height: number,
  x0: number,
  y0: number,
  x1: number,
  y1: number,
  samples = 100,
): number[] {
  const count = Math.max(2, Math.floor(samples));
  const profile = Array.from({ length: count }, () => 0);
  for (let i = 0; i < count; i += 1) {
    const t = i / (count - 1);
    const x = Math.max(0, Math.min(width - 1, Math.round(x0 + (x1 - x0) * t)));
    const y = Math.max(0, Math.min(height - 1, Math.round(y0 + (y1 - y0) * t)));
    profile[i] = Number(values[y * width + x]);
  }
  return profile;
}

export interface HistogramOptions { bins?: number; min?: number; max?: number; }

export function computeHistogram(values: ArrayLike<number>, options: HistogramOptions = {}): number[] {
  const bins = Math.max(1, Math.floor(options.bins ?? 256));
  let min = options.min;
  let max = options.max;
  if (min === undefined || max === undefined) {
    let dataMin = Infinity;
    let dataMax = -Infinity;
    for (let i = 0; i < values.length; i += 1) {
      const v = values[i];
      if (!Number.isFinite(v)) continue;
      if (v < dataMin) dataMin = v;
      if (v > dataMax) dataMax = v;
    }
    if (min === undefined) min = Number.isFinite(dataMin) ? dataMin : 0;
    if (max === undefined) max = Number.isFinite(dataMax) ? dataMax : 0;
  }
  const histogram = Array.from({ length: bins }, () => 0);
  const span = max - min;
  for (let i = 0; i < values.length; i += 1) {
    const v = values[i];
    if (!Number.isFinite(v) || v < min || v > max) continue;
    const bucket = span <= 0 ? 0 : Math.min(bins - 1, Math.floor(((v - min) / span) * bins));
    histogram[bucket] += 1;
  }
  return histogram;
}

export interface RoiRect { x: number; y: number; width: number; height: number; }

/** ROI 区域直方图（先裁剪区域再统计）。 */
export function computeRoiHistogram(
  values: ArrayLike<number>,
  imageWidth: number,
  imageHeight: number,
  roi: RoiRect,
  options: HistogramOptions = {},
): number[] {
  const x0 = Math.max(0, Math.floor(roi.x));
  const y0 = Math.max(0, Math.floor(roi.y));
  const x1 = Math.min(imageWidth, Math.floor(roi.x + roi.width));
  const y1 = Math.min(imageHeight, Math.floor(roi.y + roi.height));
  const cropped: number[] = [];
  for (let y = y0; y < y1; y += 1) {
    for (let x = x0; x < x1; x += 1) cropped.push(Number(values[y * imageWidth + x]));
  }
  return computeHistogram(cropped, options);
}

/**
 * 16 位（或任意位深）窗宽窗位映射到 0..255 显示值。
 * center: 窗位；width: 窗宽；值落在 [center-width/2, center+width/2] 之外被夹紧。
 */
export function applyWindowLevel(value: number, center: number, width: number, outMax = 255): number {
  if (!Number.isFinite(value) || width <= 0) return 0;
  const lower = center - width / 2;
  const ratio = (value - lower) / width;
  return Math.max(0, Math.min(outMax, Math.round(ratio * outMax)));
}

/** 像素长度换算物理长度（mm），用于物理尺寸显示。 */
export function physicalLength(pixelLength: number, mmPerPixel: number): number {
  if (!Number.isFinite(pixelLength) || !Number.isFinite(mmPerPixel)) return 0;
  return pixelLength * mmPerPixel;
}