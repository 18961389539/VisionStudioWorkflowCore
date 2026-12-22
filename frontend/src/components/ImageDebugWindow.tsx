import { useMemo, useState, type ChangeEvent, type MouseEvent } from 'react';
import type { PixelBuffer } from '../domain/imagePixels';
import { computeRoiHistogram, extractChannel, sampleLineProfile, type RoiRect } from '../domain/imageProbe';
import {
  editRoiField,
  exposureStats,
  magnifier,
  readPixel16,
  readPixel8,
  toPhysical,
  type Calibration2D,
  type PixelReadout,
} from '../domain/imageDebug';

export interface ImageDebugWindowProps {
  buffer: PixelBuffer;
  raw16?: { values: Uint16Array; width: number; height: number; max?: number };
  calibration?: Calibration2D;
}

/**
 * 专业图像调试窗口（2026-12）：把 imageProbe/imageDebug 的数值核心集成成可交互界面——
 * 鼠标取样（灰度 / 16 位原始值 / 图像与物理坐标）、放大镜、灰度剖面、ROI 直方图、
 * ROI 精确数值编辑、过/欠曝统计、原图与结果图同步缩放开关。纯展示 + 交互，数值全部来自纯函数。
 */
export function ImageDebugWindow({ buffer, raw16, calibration }: ImageDebugWindowProps) {
  const [readout, setReadout] = useState<PixelReadout | null>(null);
  const [roi, setRoi] = useState<RoiRect>(() => ({ x: 0, y: 0, width: buffer.width, height: buffer.height }));
  const [synced, setSynced] = useState(true);
  const [showExposure, setShowExposure] = useState(true);

  const gray = useMemo(() => extractChannel(buffer, 'gray'), [buffer]);
  const maxValue = raw16?.max ?? 255;
  const exposure = useMemo(() => exposureStats(gray.values, maxValue), [gray, maxValue]);
  const histogram = useMemo(
    () => computeRoiHistogram(gray.values, buffer.width, buffer.height, roi, { bins: 16, min: 0, max: maxValue }),
    [gray, roi, maxValue],
  );
  const midY = roi.y + Math.floor(roi.height / 2);
  const profile = useMemo(
    () =>
      sampleLineProfile(
        gray.values,
        buffer.width,
        buffer.height,
        roi.x,
        midY,
        roi.x + roi.width - 1,
        midY,
        Math.min(64, Math.max(2, roi.width)),
      ),
    [gray, buffer.width, buffer.height, roi, midY],
  );
  const patch = useMemo(() => (readout ? magnifier(buffer, readout.x, readout.y, 9) : null), [buffer, readout]);

  const onMove = (event: MouseEvent<HTMLDivElement>) => {
    const rect = event.currentTarget.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) return;
    const x = Math.floor(((event.clientX - rect.left) / rect.width) * buffer.width);
    const y = Math.floor(((event.clientY - rect.top) / rect.height) * buffer.height);
    let next = readPixel8(buffer, x, y);
    if (next && raw16 && x < raw16.width && y < raw16.height) {
      const raw = readPixel16(raw16.values, raw16.width, raw16.height, x, y);
      if (raw) next = { ...next, rawValue: raw.rawValue };
    }
    if (next && calibration) {
      const physical = toPhysical(x, y, calibration);
      if (physical) next = { ...next, physical };
    }
    setReadout(next);
  };

  const onRoi = (field: 'x' | 'y' | 'width' | 'height') => (event: ChangeEvent<HTMLInputElement>) => {
    setRoi(editRoiField(roi, field, Number(event.target.value), buffer.width, buffer.height));
  };

  const histMax = Math.max(1, ...histogram);
  const profileMax = Math.max(1, ...profile);
  const profileMin = Math.min(...profile);
  const profileSpan = Math.max(1, profileMax - profileMin);

  const readoutText = readout
    ? `(${readout.x}, ${readout.y}) 灰度 ${readout.gray}` +
      (readout.rawValue !== undefined ? ` 原始 ${readout.rawValue}` : '') +
      (readout.physical ? ` 物理 ${readout.physical.xMm.toFixed(3)}, ${readout.physical.yMm.toFixed(3)} mm` : '')
    : '移动鼠标取样';

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
      <div
        data-testid="image-surface"
        onMouseMove={onMove}
        style={{
          position: 'relative',
          width: buffer.width,
          height: buffer.height,
          background: '#222',
          color: '#888',
          fontSize: 10,
          cursor: 'crosshair',
        }}
      />
      <div data-testid="readout" style={{ fontFamily: 'monospace' }}>
        {readoutText}
      </div>

      <div data-testid="magnifier" style={{ display: 'grid', gridTemplateColumns: 'repeat(9, 8px)', gap: 1 }}>
        {patch?.values.flatMap((row, dy) =>
          row.map((value, dx) => (
            <span
              key={`${dy}-${dx}`}
              style={{ width: 8, height: 8, background: `rgb(${value},${value},${value})`, display: 'inline-block' }}
            />
          )),
        )}
      </div>

      <div data-testid="roi-readout">
        ROI x{roi.x} y{roi.y} w{roi.width} h{roi.height}
      </div>
      <div style={{ display: 'flex', gap: 6 }}>
        <label>
          x <input data-testid="roi-x" type="number" value={roi.x} onChange={onRoi('x')} style={{ width: 64 }} />
        </label>
        <label>
          y <input data-testid="roi-y" type="number" value={roi.y} onChange={onRoi('y')} style={{ width: 64 }} />
        </label>
        <label>
          w <input data-testid="roi-width" type="number" value={roi.width} onChange={onRoi('width')} style={{ width: 64 }} />
        </label>
        <label>
          h <input data-testid="roi-height" type="number" value={roi.height} onChange={onRoi('height')} style={{ width: 64 }} />
        </label>
      </div>

      <div data-testid="histogram" style={{ display: 'flex', alignItems: 'flex-end', gap: 1, height: 40 }}>
        {histogram.map((count, index) => (
          <span
            key={index}
            style={{ width: 6, height: `${Math.round((count / histMax) * 40)}px`, background: '#4096ff', display: 'inline-block' }}
          />
        ))}
      </div>

      <svg data-testid="profile" width={Math.min(240, profile.length * 4)} height={40} style={{ background: '#111' }}>
        <polyline
          fill="none"
          stroke="#73d13d"
          strokeWidth={1}
          points={profile
            .map((value, index) => `${index * 4},${40 - Math.round(((value - profileMin) / profileSpan) * 36)}`)
            .join(' ')}
        />
      </svg>

      <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
        <button type="button" data-testid="exposure-toggle" onClick={() => setShowExposure((value) => !value)}>
          过/欠曝：{showExposure ? '开' : '关'}
        </button>
        {showExposure && (
          <span data-testid="exposure">
            过曝 {exposure.over}（{(exposure.overRatio * 100).toFixed(1)}%） 欠曝 {exposure.under}（
            {(exposure.underRatio * 100).toFixed(1)}%）
          </span>
        )}
        <button type="button" data-testid="sync-toggle" onClick={() => setSynced((value) => !value)}>
          同步缩放：{synced ? '开' : '关'}
        </button>
      </div>
    </div>
  );
}