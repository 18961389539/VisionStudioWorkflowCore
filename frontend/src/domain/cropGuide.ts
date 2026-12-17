import type { VisionRoi } from './types';

export type CropGuideRect = { x: number; y: number; width: number; height: number };
export type CropGuideClipping = { left: number; top: number; right: number; bottom: number };

export type CropGuide = {
  requested: CropGuideRect;
  actual: CropGuideRect;
  output?: CropGuideRect;
  clipped: CropGuideClipping;
  partiallyClipped: boolean;
  wholeImage: boolean;
  strict: boolean;
  fixed: boolean;
  tightWidth: number;
  tightHeight: number;
  paddedRight: number;
  paddedBottom: number;
  paddedPixels: number;
  clippedRects: CropGuideRect[];
  paddedRects: CropGuideRect[];
  labels?: { actual?: string; clipped?: string; padded?: string };
};

export type CropGuideInput = {
  roi?: VisionRoi | null;
  wholeImage?: boolean;
  imageWidth: number;
  imageHeight: number;
  /** Fresh run summary of the same crop parameters; stale summaries must not be passed. */
  summary?: Record<string, unknown>;
  boundaryMode?: unknown;
  outputMode?: unknown;
  outputWidth?: unknown;
  outputHeight?: unknown;
};

const finiteNumber = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value);
const summaryNumber = (summary: Record<string, unknown>, key: string) => {
  const value = summary[key];
  return finiteNumber(value) ? value : undefined;
};
const positiveInteger = (value: unknown) => typeof value === 'number' && Number.isFinite(value) && value > 0 ? Math.round(value) : undefined;

/** Match System.Math.Round (midpoints to even) used by the backend ROI rasterizer. */
const roundEven = (value: number) => {
  const lower = Math.floor(value);
  const fraction = value - lower;
  if (fraction < 0.5) return lower;
  if (fraction > 0.5) return lower + 1;
  return lower % 2 === 0 ? lower : lower + 1;
};

type Ltrb = { left: number; top: number; right: number; bottom: number };

export function requestedRoiBounds(roi: VisionRoi): Ltrb | undefined {
  if (roi.type === 'Rectangle') {
    if (!finiteNumber(roi.x) || !finiteNumber(roi.y) || !finiteNumber(roi.width) || !finiteNumber(roi.height)) return undefined;
    return {
      left: Math.ceil(roi.x), top: Math.ceil(roi.y),
      right: Math.ceil(roi.x + roi.width), bottom: Math.ceil(roi.y + roi.height)
    };
  }
  if (roi.type === 'Circle') {
    if (!finiteNumber(roi.x) || !finiteNumber(roi.y) || !finiteNumber(roi.radius)) return undefined;
    const cx = roundEven(roi.x); const cy = roundEven(roi.y); const radius = roundEven(roi.radius);
    return { left: cx - radius, top: cy - radius, right: cx + radius + 1, bottom: cy + radius + 1 };
  }
  if (roi.type === 'Polygon') {
    if (!Array.isArray(roi.points) || roi.points.length === 0) return undefined;
    let minX = Infinity; let minY = Infinity; let maxX = -Infinity; let maxY = -Infinity;
    for (const point of roi.points) {
      if (!point || !finiteNumber(point.x) || !finiteNumber(point.y)) return undefined;
      const x = roundEven(point.x); const y = roundEven(point.y);
      minX = Math.min(minX, x); minY = Math.min(minY, y);
      maxX = Math.max(maxX, x); maxY = Math.max(maxY, y);
    }
    return { left: minX, top: minY, right: maxX + 1, bottom: maxY + 1 };
  }
  if (roi.type === 'Brush') {
    if (!Array.isArray(roi.strokes) || roi.strokes.length === 0) return undefined;
    let minX = Infinity; let minY = Infinity; let maxX = -Infinity; let maxY = -Infinity;
    let hasAddPoint = false;
    for (const stroke of roi.strokes) {
      if (!stroke || stroke.mode !== 'Add' || !finiteNumber(stroke.width)) continue;
      const thickness = Math.max(1, Math.min(1024, roundEven(stroke.width)));
      const halfLow = Math.floor(thickness / 2);
      for (const point of stroke.points ?? []) {
        if (!point || !finiteNumber(point.x) || !finiteNumber(point.y)) return undefined;
        const x = roundEven(point.x); const y = roundEven(point.y);
        minX = Math.min(minX, x - halfLow); maxX = Math.max(maxX, x - halfLow + thickness);
        minY = Math.min(minY, y - halfLow); maxY = Math.max(maxY, y - halfLow + thickness);
        hasAddPoint = true;
      }
    }
    return hasAddPoint ? { left: minX, top: minY, right: maxX, bottom: maxY } : undefined;
  }
  return undefined;
}

function rectangleClampToImage(rect: CropGuideRect, imageWidth: number, imageHeight: number): CropGuideRect {
  const left = Math.max(0, Math.min(imageWidth, rect.x));
  const top = Math.max(0, Math.min(imageHeight, rect.y));
  const right = Math.max(0, Math.min(imageWidth, rect.x + rect.width));
  const bottom = Math.max(0, Math.min(imageHeight, rect.y + rect.height));
  return { x: left, y: top, width: Math.max(0, right - left), height: Math.max(0, bottom - top) };
}

export function buildCropGuide(input: CropGuideInput): CropGuide | undefined {
  const { imageWidth, imageHeight, summary = {} } = input;
  if (!finiteNumber(imageWidth) || !finiteNumber(imageHeight) || imageWidth < 1 || imageHeight < 1) return undefined;
  const wholeImage = input.wholeImage === true || summary.roiSource === 'wholeImage';

  let requested: CropGuideRect | undefined;
  const summaryRequested = summaryNumber(summary, 'requestedX') !== undefined
    && summaryNumber(summary, 'requestedY') !== undefined
    && summaryNumber(summary, 'requestedWidth') !== undefined
    && summaryNumber(summary, 'requestedHeight') !== undefined;
  if (summaryRequested) {
    requested = {
      x: summaryNumber(summary, 'requestedX')!, y: summaryNumber(summary, 'requestedY')!,
      width: summaryNumber(summary, 'requestedWidth')!, height: summaryNumber(summary, 'requestedHeight')!
    };
  } else if (wholeImage) {
    requested = { x: 0, y: 0, width: imageWidth, height: imageHeight };
  } else if (input.roi) {
    const bounds = requestedRoiBounds(input.roi);
    if (!bounds) return undefined;
    requested = { x: bounds.left, y: bounds.top, width: bounds.right - bounds.left, height: bounds.bottom - bounds.top };
  }
  if (!requested || requested.width <= 0 || requested.height <= 0) return undefined;

  const computedClipped: CropGuideClipping = {
    left: Math.max(0, -requested.x),
    top: Math.max(0, -requested.y),
    right: Math.max(0, requested.x + requested.width - imageWidth),
    bottom: Math.max(0, requested.y + requested.height - imageHeight)
  };
  const readClipped = (key: 'clippedLeft' | 'clippedTop' | 'clippedRight' | 'clippedBottom', fallback: number) => {
    const value = summaryNumber(summary, key);
    return value !== undefined && value >= 0 ? value : fallback;
  };
  const clipped: CropGuideClipping = {
    left: readClipped('clippedLeft', computedClipped.left),
    top: readClipped('clippedTop', computedClipped.top),
    right: readClipped('clippedRight', computedClipped.right),
    bottom: readClipped('clippedBottom', computedClipped.bottom)
  };
  const partiallyClipped = clipped.left > 0 || clipped.top > 0 || clipped.right > 0 || clipped.bottom > 0
    || summary.partiallyClipped === true;

  let actual: CropGuideRect;
  if (summaryNumber(summary, 'cropOriginX') !== undefined && summaryNumber(summary, 'cropOriginY') !== undefined) {
    const originX = summaryNumber(summary, 'cropOriginX')!;
    const originY = summaryNumber(summary, 'cropOriginY')!;
    const tightWidth = summaryNumber(summary, 'tightWidth') ?? summaryNumber(summary, 'width');
    const tightHeight = summaryNumber(summary, 'tightHeight') ?? summaryNumber(summary, 'height');
    if (tightWidth === undefined || tightHeight === undefined) return undefined;
    actual = { x: originX, y: originY, width: tightWidth, height: tightHeight };
  } else if (wholeImage) {
    actual = { x: 0, y: 0, width: imageWidth, height: imageHeight };
  } else {
    actual = rectangleClampToImage(requested, imageWidth, imageHeight);
  }

  const outputMode = String(summary.outputMode ?? input.outputMode ?? 'tight').trim().toLowerCase();
  const fixedRequested = outputMode === 'fixed';
  const outputWidth = positiveInteger(summary.outputWidth) ?? positiveInteger(input.outputWidth);
  const outputHeight = positiveInteger(summary.outputHeight) ?? positiveInteger(input.outputHeight);
  const fixed = fixedRequested && outputWidth !== undefined && outputHeight !== undefined;
  const output: CropGuideRect | undefined = fixed
    ? { x: actual.x, y: actual.y, width: outputWidth!, height: outputHeight! }
    : undefined;
  let paddedRight = 0;
  let paddedBottom = 0;
  let paddedPixels = 0;
  const paddedRects: CropGuideRect[] = [];
  if (output) {
    const availableWidth = Math.min(output.width, Math.max(0, imageWidth - output.x));
    const availableHeight = Math.min(output.height, Math.max(0, imageHeight - output.y));
    paddedRight = output.width - availableWidth;
    paddedBottom = output.height - availableHeight;
    paddedPixels = output.width * output.height - availableWidth * availableHeight;
    const outputRight = output.x + output.width;
    const outputBottom = output.y + output.height;
    if (outputRight > imageWidth)
      paddedRects.push({ x: imageWidth, y: output.y, width: outputRight - imageWidth, height: output.height });
    if (outputBottom > imageHeight)
      paddedRects.push({ x: output.x, y: imageHeight, width: output.width, height: outputBottom - imageHeight });
  }

  const clippedRects: CropGuideRect[] = [];
  if (clipped.left > 0)
    clippedRects.push({ x: requested.x, y: requested.y, width: clipped.left, height: requested.height });
  if (clipped.right > 0)
    clippedRects.push({ x: requested.x + requested.width - clipped.right, y: requested.y, width: clipped.right, height: requested.height });
  if (clipped.top > 0)
    clippedRects.push({ x: requested.x, y: requested.y, width: requested.width, height: clipped.top });
  if (clipped.bottom > 0)
    clippedRects.push({ x: requested.x, y: requested.y + requested.height - clipped.bottom, width: requested.width, height: clipped.bottom });

  return {
    requested, actual, output, clipped, partiallyClipped, wholeImage,
    strict: String(summary.boundaryMode ?? input.boundaryMode ?? 'clip').trim().toLowerCase() === 'strict',
    fixed, tightWidth: actual.width, tightHeight: actual.height,
    paddedRight, paddedBottom, paddedPixels, clippedRects, paddedRects
  };
}
