import { useEffect, useState } from 'react';
import { Button, InputNumber, Tag } from 'antd';
import type { VisionRoi } from '../domain/types';
import { MAX_ROI_POLYGON_POINTS } from '../editor/nodeConfigurationState';
import { useI18n } from '../i18n/provider';

const polygonVertexPageSize = 50;

/** ROI 结构化编辑：形状 + 位置/尺寸数值；数值与图像查看器中的拖动互为镜像 */
export function PropertyRoiEditor({ roi, disabled, onChange }: { roi: VisionRoi; disabled?: boolean; onChange: (roi: VisionRoi) => void }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [polygonPage, setPolygonPage] = useState(0);
  const polygonPointCount = roi.type === 'Polygon' ? roi.points.length : 0;
  const polygonPageCount = Math.max(1, Math.ceil(polygonPointCount / polygonVertexPageSize));
  const currentPolygonPage = Math.min(polygonPage, polygonPageCount - 1);
  const polygonPageStart = currentPolygonPage * polygonVertexPageSize;
  const visiblePolygonPoints = roi.type === 'Polygon'
    ? roi.points.slice(polygonPageStart, polygonPageStart + polygonVertexPageSize) : [];

  useEffect(() => { setPolygonPage(0); }, [roi.type]);
  useEffect(() => {
    if (polygonPage >= polygonPageCount) setPolygonPage(polygonPageCount - 1);
  }, [polygonPage, polygonPageCount]);

  const changePolygonPoint = (index: number, axis: 'x' | 'y', value: number | null) => {
    if (roi.type !== 'Polygon') return;
    const points = roi.points.slice();
    const point = { ...points[index] };
    if (axis === 'x') point.x = Number(value ?? 0); else point.y = Number(value ?? 0);
    points[index] = point;
    onChange({ ...roi, points });
  };

  const insertPolygonMidpoint = (index: number) => {
    if (roi.type !== 'Polygon' || roi.points.length >= MAX_ROI_POLYGON_POINTS) return;
    const current = roi.points[index];
    const next = roi.points[(index + 1) % roi.points.length];
    const midpoint = { x: (current.x + next.x) / 2, y: (current.y + next.y) / 2 };
    onChange({ ...roi, points: [...roi.points.slice(0, index + 1), midpoint, ...roi.points.slice(index + 1)] });
  };

  const field = (label: string, value: number, apply: (next: number) => void) => (
    <label className="roi-field" key={label}>
      <span>{label}</span>
      <InputNumber size="small" aria-label={label} disabled={disabled} value={Number(value.toFixed(2))} onChange={(next) => apply(Number(next ?? 0))} />
    </label>
  );

  if (roi.type === 'Rectangle') {
    return (
      <div className="roi-grid">
        <Tag color="red">{text('矩形', 'Rectangle')}</Tag>
        {field('X', roi.x, (v) => onChange({ ...roi, x: v }))}
        {field('Y', roi.y, (v) => onChange({ ...roi, y: v }))}
        {field(text('宽', 'Width'), roi.width, (v) => onChange({ ...roi, width: Math.max(0, v) }))}
        {field(text('高', 'Height'), roi.height, (v) => onChange({ ...roi, height: Math.max(0, v) }))}
      </div>
    );
  }
  if (roi.type === 'Circle') {
    return (
      <div className="roi-grid">
        <Tag color="red">{text('圆形', 'Circle')}</Tag>
        {field('X', roi.x, (v) => onChange({ ...roi, x: v }))}
        {field('Y', roi.y, (v) => onChange({ ...roi, y: v }))}
        {field(text('半径', 'Radius'), roi.radius, (v) => onChange({ ...roi, radius: Math.max(0, v) }))}
      </div>
    );
  }
  if (roi.type === 'Brush') {
    let addCount = 0;
    let eraseCount = 0;
    let lastBrushWidth: number | undefined;
    for (const stroke of roi.strokes) {
      if (stroke.mode === 'Add') { addCount++; lastBrushWidth = stroke.width; }
      else eraseCount++;
    }
    return <div className="roi-grid">
      <Tag color="red">{text('笔刷', 'Brush')}</Tag>
      <span className="roi-polygon-note">{text(`${addCount} 笔 · ${eraseCount} 次擦除`, `${addCount} stroke(s) · ${eraseCount} erase(s)`)}{lastBrushWidth !== undefined ? text(` · 笔宽 ${lastBrushWidth}px`, ` · width ${lastBrushWidth}px`) : ''}</span>
    </div>;
  }

  return (
    <div>
      <div className="roi-grid">
        <Tag color="red">{text('多边形', 'Polygon')}</Tag>
        <span className="roi-polygon-note">{text(`${roi.points.length} 个顶点`, `${roi.points.length} vertices`)} · {roi.points.length > polygonVertexPageSize
          ? text(`当前编辑 ${polygonPageStart + 1}–${Math.min(polygonPageStart + polygonVertexPageSize, roi.points.length)} · 可拖动控制点、插入顶点或输入坐标`, `Editing ${polygonPageStart + 1}–${Math.min(polygonPageStart + polygonVertexPageSize, roi.points.length)} · drag handles, insert vertices or type coordinates`)
          : text('拖动图像控制点、插入顶点或输入坐标', 'Drag handles on the image, insert vertices or type coordinates')}</span>
      </div>
      {roi.points.length > polygonVertexPageSize && <div className="roi-polygon-pagination">
        <Button size="small" disabled={disabled || currentPolygonPage <= 0} onClick={() => setPolygonPage(currentPolygonPage - 1)}>{text('上一组', 'Previous')}</Button>
        <InputNumber size="small" aria-label={text('顶点组', 'Vertex page')} min={1} max={polygonPageCount} step={1} precision={0}
          disabled={disabled} value={currentPolygonPage + 1}
          onChange={(value) => {
            if (value !== null && Number.isFinite(Number(value)))
              setPolygonPage(Math.max(0, Math.min(polygonPageCount - 1, Math.round(Number(value)) - 1)));
          }} />
        <span className="roi-polygon-note">{text(`/ ${polygonPageCount} 组`, `/ ${polygonPageCount} pages`)}</span>
        <Button size="small" disabled={disabled || currentPolygonPage >= polygonPageCount - 1}
          onClick={() => setPolygonPage(currentPolygonPage + 1)}>{text('下一组', 'Next')}</Button>
      </div>}
      <div className="roi-polygon-vertices">
        {visiblePolygonPoints.map((point, localIndex) => {
          const index = polygonPageStart + localIndex;
          return (
            <div className="roi-vertex-row" key={index}>
              <span>{text(`点 ${index + 1}`, `Point ${index + 1}`)}</span>
              <InputNumber size="small" aria-label={text(`点 ${index + 1} X`, `Point ${index + 1} X`)} value={Number(point.x.toFixed(2))}
                disabled={disabled} onChange={(value) => changePolygonPoint(index, 'x', value)} />
              <InputNumber size="small" aria-label={text(`点 ${index + 1} Y`, `Point ${index + 1} Y`)} value={Number(point.y.toFixed(2))}
                disabled={disabled} onChange={(value) => changePolygonPoint(index, 'y', value)} />
              <Button type="text" size="small" aria-label={text(`在点 ${index + 1} 后插入顶点`, `Insert a vertex after point ${index + 1}`)}
                title={text(`在点 ${index + 1} 与点 ${(index + 1) % roi.points.length + 1} 之间插入中点`, `Insert a midpoint between point ${index + 1} and point ${(index + 1) % roi.points.length + 1}`)}
                disabled={disabled || roi.points.length >= MAX_ROI_POLYGON_POINTS}
                onClick={() => insertPolygonMidpoint(index)}>+</Button>
              <Button type="text" size="small" danger aria-label={text(`删除点 ${index + 1}`, `Delete point ${index + 1}`)} title={text('删除此顶点', 'Delete this vertex')} disabled={disabled || roi.points.length <= 3}
                onClick={() => onChange({ ...roi, points: roi.points.filter((_, i) => i !== index) })}>×</Button>
            </div>
          );
        })}
      </div>
    </div>
  );
}
