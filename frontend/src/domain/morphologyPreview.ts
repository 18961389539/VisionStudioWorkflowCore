/** 形态学面板的小图前后示意：用小型合成图演示抹掉的细线与连上的缝隙，不替代实际运行结果。 */

import type { MorphologyKernelShape, MorphologyOperation } from './morphology';

export const MORPHOLOGY_PREVIEW_WIDTH = 26;
export const MORPHOLOGY_PREVIEW_HEIGHT = 12;
const MAX_PREVIEW_KERNEL = 31;

export type MorphologyPreview = {
  width: number;
  height: number;
  before: boolean[];
  after: boolean[];
  removedCount: number;
  addedCount: number;
};

function samplePattern(): boolean[] {
  const width = MORPHOLOGY_PREVIEW_WIDTH;
  const height = MORPHOLOGY_PREVIEW_HEIGHT;
  const grid = Array.from({ length: width * height }, () => false);
  const set = (x: number, y: number, value = true) => {
    if (x >= 0 && x < width && y >= 0 && y < height) grid[y * width + x] = value;
  };
  // 左侧亮块 + 1px 细毛刺：开运算应抹掉毛刺。
  for (let y = 2; y <= 9; y++) for (let x = 2; x <= 8; x++) set(x, y);
  for (let x = 9; x <= 13; x++) set(x, 5);
  // 右侧亮块被 1px 暗缝分成两半：闭运算应连上窄缝。
  for (let y = 2; y <= 9; y++) for (let x = 16; x <= 22; x++) set(x, y);
  for (let y = 2; y <= 9; y++) set(19, y, false);
  // 孤立小亮点：开运算抹掉，白顶帽保留。
  set(24, 10);
  return grid;
}

function kernelOffsets(width: number, height: number, shape: MorphologyKernelShape): Array<[number, number]> {
  const cx = Math.floor(width / 2);
  const cy = Math.floor(height / 2);
  const offsets: Array<[number, number]> = [];
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      let included = true;
      if (shape === 'cross') included = x === cx || y === cy;
      else if (shape === 'ellipse') {
        const nx = (x - width / 2 + 0.5) / (width / 2);
        const ny = (y - height / 2 + 0.5) / (height / 2);
        included = nx * nx + ny * ny <= 1 + 1e-9;
      }
      if (included) offsets.push([x - cx, y - cy]);
    }
  }
  if (offsets.length === 0) offsets.push([0, 0]);
  return offsets;
}

function erode(source: boolean[], width: number, height: number, offsets: Array<[number, number]>): boolean[] {
  const result = Array.from({ length: width * height }, () => false);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      let keep = true;
      for (const [dx, dy] of offsets) {
        const nx = x + dx;
        const ny = y + dy;
        if (nx < 0 || ny < 0 || nx >= width || ny >= height || !source[ny * width + nx]) { keep = false; break; }
      }
      result[y * width + x] = keep;
    }
  }
  return result;
}

function dilate(source: boolean[], width: number, height: number, offsets: Array<[number, number]>): boolean[] {
  const result = Array.from({ length: width * height }, () => false);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      if (!source[y * width + x]) continue;
      for (const [dx, dy] of offsets) {
        const nx = x + dx;
        const ny = y + dy;
        if (nx >= 0 && ny >= 0 && nx < width && ny < height) result[ny * width + nx] = true;
      }
    }
  }
  return result;
}

function combine(left: boolean[], right: boolean[], width: number, height: number,
  resolve: (a: boolean, b: boolean) => boolean): boolean[] {
  const result = Array.from({ length: width * height }, () => false);
  for (let index = 0; index < result.length; index++) result[index] = resolve(left[index], right[index]);
  return result;
}

export function buildMorphologyPreview(
  operation: MorphologyOperation,
  kernelWidth: number,
  kernelHeight: number,
  shape: MorphologyKernelShape
): MorphologyPreview {
  const width = MORPHOLOGY_PREVIEW_WIDTH;
  const height = MORPHOLOGY_PREVIEW_HEIGHT;
  const before = samplePattern();
  const previewWidth = Math.max(1, Math.min(MAX_PREVIEW_KERNEL, Math.round(Math.abs(kernelWidth)) || 1));
  const previewHeight = Math.max(1, Math.min(MAX_PREVIEW_KERNEL, Math.round(Math.abs(kernelHeight)) || 1));
  const offsets = kernelOffsets(previewWidth, previewHeight, shape);
  const eroded = erode(before, width, height, offsets);
  const dilated = dilate(before, width, height, offsets);
  let after: boolean[];
  switch (operation) {
    case 'erode': after = eroded; break;
    case 'dilate': after = dilated; break;
    case 'open': after = dilate(eroded, width, height, offsets); break;
    case 'close': after = erode(dilated, width, height, offsets); break;
    case 'whiteTopHat': {
      const opened = dilate(eroded, width, height, offsets);
      after = combine(before, opened, width, height, (original, open) => original && !open);
      break;
    }
    case 'blackBottomHat': {
      const closed = erode(dilated, width, height, offsets);
      after = combine(before, closed, width, height, (original, close) => close && !original);
      break;
    }
    default:
      after = combine(dilated, eroded, width, height, (grown, shrunk) => grown && !shrunk);
      break;
  }
  let removedCount = 0;
  let addedCount = 0;
  for (let index = 0; index < before.length; index++) {
    if (before[index] && !after[index]) removedCount++;
    else if (!before[index] && after[index]) addedCount++;
  }
  return { width, height, before, after, removedCount, addedCount };
}
