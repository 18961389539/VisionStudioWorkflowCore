/** 左右分屏对比的屏幕空间几何：右侧显示对比图，左侧按视口裁切显示当前图，缩放/平移天然联动。 */
export interface SplitCompareGeometry {
  splitX: number;
  crop?: { x: number; y: number; width: number; height: number };
  left?: { x: number; y: number; width: number; height: number };
}

const clamp = (value: number, min: number, max: number) => Math.min(max, Math.max(min, value));

export function splitCompareGeometry(
  view: { scale: number; x: number; y: number },
  size: { width: number; height: number },
  imageWidth: number,
  imageHeight: number,
  splitPercent: number,
): SplitCompareGeometry {
  const splitX = clamp(splitPercent, 5, 95) / 100 * size.width;
  if (!(view.scale > 0) || !(imageWidth > 0) || !(imageHeight > 0) || size.width <= 0 || size.height <= 0) {
    return { splitX };
  }
  // 只保留可见窗口内、分屏线左侧的源像素矩形，Konva.Image 用 crop 直接画该部分，避免依赖 canvas clip。
  const left = clamp((0 - view.x) / view.scale, 0, imageWidth);
  const right = clamp((splitX - view.x) / view.scale, 0, imageWidth);
  const top = clamp((0 - view.y) / view.scale, 0, imageHeight);
  const bottom = clamp((size.height - view.y) / view.scale, 0, imageHeight);
  if (right - left <= 1e-6 || bottom - top <= 1e-6) return { splitX };
  const width = right - left;
  const height = bottom - top;
  return {
    splitX,
    crop: { x: left, y: top, width, height },
    left: {
      x: view.x + left * view.scale,
      y: view.y + top * view.scale,
      width: width * view.scale,
      height: height * view.scale,
    },
  };
}
