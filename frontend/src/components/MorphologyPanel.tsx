import { useMemo } from 'react';
import { Alert } from 'antd';
import { useI18n } from '../i18n/provider';
import { MORPHOLOGY_FILL_HOLES_HINT, MORPHOLOGY_LEGEND, MORPHOLOGY_TASK_PRESETS } from '../i18n/labels/morphologyTasks';
import {
  isGrayMorphologyOperation, morphologyOperationPatch, resolveMorphologyKernel, type MorphologyKernelShape, type MorphologyOperation
} from '../domain/morphology';
import { buildMorphologyPreview } from '../domain/morphologyPreview';
import './MorphologyPanel.css';

type Props = {
  parameters: Record<string, unknown>;
  disabled?: boolean;
  onChange: (key: string, value: unknown) => void;
};

function KernelSvg({ width, height, shape, label }: { width: number; height: number; shape: MorphologyKernelShape; label: string }) {
  const w = Math.max(1, width);
  const h = Math.max(1, height);
  return <svg viewBox={`0 0 ${w} ${h}`} className="morphology-kernel-svg" role="img" aria-label={label} preserveAspectRatio="xMidYMid meet">
    {shape === 'rect' && <rect x={0} y={0} width={w} height={h} className="morphology-kernel-fill" />}
    {shape === 'ellipse' && <ellipse cx={w / 2} cy={h / 2} rx={w / 2} ry={h / 2} className="morphology-kernel-fill" />}
    {shape === 'cross' && <>
      <rect x={0} y={Math.floor(h / 2)} width={w} height={1} className="morphology-kernel-fill" />
      <rect x={Math.floor(w / 2)} y={0} width={1} height={h} className="morphology-kernel-fill" />
    </>}
  </svg>;
}

function PatternSvg({ cells, before, width, height, label }: {
  cells: boolean[]; before?: boolean[]; width: number; height: number; label: string;
}) {
  return <svg viewBox={`0 0 ${width} ${height}`} className="morphology-sample-svg" role="img" aria-label={label} preserveAspectRatio="xMidYMid meet">
    {cells.map((filled, index) => {
      const x = index % width;
      const y = Math.floor(index / width);
      const removed = before ? before[index] && !filled : false;
      const added = before ? !before[index] && filled : false;
      if (!filled && !removed) return null;
      const className = removed ? 'morphology-cell-removed' : added ? 'morphology-cell-added' : 'morphology-cell-fg';
      return <rect key={index} x={x} y={y} width={1} height={1} className={className} />;
    })}
  </svg>;
}

export default function MorphologyPanel({ parameters, disabled, onChange }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const resolution = useMemo(() => resolveMorphologyKernel(parameters), [parameters]);
  const preview = useMemo(() => buildMorphologyPreview(resolution.operation, resolution.width, resolution.height, resolution.shape),
    [resolution.operation, resolution.width, resolution.height, resolution.shape]);
  const gray = isGrayMorphologyOperation(resolution.operation);
  const shapeName = resolution.shape === 'ellipse' ? text('椭圆', 'Ellipse') : resolution.shape === 'cross' ? text('十字', 'Cross') : text('矩形', 'Rectangle');
  const activePreset = MORPHOLOGY_TASK_PRESETS.find((preset) => preset.operation === resolution.operation);
  const applyOperation = (operation: MorphologyOperation) => {
    if (disabled) return;
    const patch = morphologyOperationPatch(parameters, operation);
    for (const [key, value] of Object.entries(patch)) onChange(key, value);
  };

  return <div className="shape-training-panel morphology-panel">
    <strong>{text('按任务选择形态学运算', 'Choose morphology by task')}</strong>
    <div className="morphology-task-grid" role="group" aria-label={text('按任务选择形态学运算', 'Choose morphology by task')}>
      {MORPHOLOGY_TASK_PRESETS.map((preset) => <button key={preset.operation} type="button" disabled={disabled}
        aria-pressed={resolution.operation === preset.operation}
        className={`morphology-task-button${resolution.operation === preset.operation ? ' is-active' : ''}`}
        title={lang === 'en' ? preset.hint.en : preset.hint.zh}
        onClick={() => applyOperation(preset.operation)}>
        {lang === 'en' ? preset.label.en : preset.label.zh}
      </button>)}
    </div>
    {activePreset && <p>{lang === 'en' ? activePreset.hint.en : activePreset.hint.zh}</p>}
    <p className="morphology-fill-hint">{text(MORPHOLOGY_FILL_HOLES_HINT.zh, MORPHOLOGY_FILL_HOLES_HINT.en)}</p>
    {gray && <p className="morphology-gray-hint">{text('白顶帽、黑底帽、梯度需要 8 位输入；彩色输入自动转灰度，16 位/浮点请先转换位深。', 'White top-hat, black bottom-hat and gradient require 8-bit input; color is converted to gray, convert 16-bit/float input first.')}</p>}
    {resolution.error === 'evenGrayKernel' && <Alert showIcon type="error"
      title={text(`宽高 ${resolution.width}×${resolution.height} 含偶数：白顶帽/黑底帽/梯度要求 1..255 的奇数核，当前设置会被运行时拒绝。`,
        `Kernel ${resolution.width}x${resolution.height} contains an even side: white top-hat/black bottom-hat/gradient require odd sizes 1..255 and will reject this at runtime.`)} />}
    {resolution.error === 'range' && <Alert showIcon type="error"
      title={text('结构元素宽高必须为 1..255 的整数。', 'Kernel width/height must be integers within 1..255.')} />}
    {resolution.adjusted && <Alert showIcon type="warning"
      title={text(`偶数核 ${resolution.requestedWidth}×${resolution.requestedHeight} 会自动调整为 ${resolution.width}×${resolution.height}（诊断记录请求值与实际值）。`,
        `Even kernel ${resolution.requestedWidth}x${resolution.requestedHeight} is adjusted to ${resolution.width}x${resolution.height} (diagnostics record requested and effective values).`)} />}
    <div className="morphology-preview">
      <div className="morphology-kernel-preview">
        <KernelSvg width={resolution.width} height={resolution.height} shape={resolution.shape}
          label={text(`结构元素 ${shapeName} ${resolution.width}×${resolution.height}`, `Structuring element ${shapeName} ${resolution.width}x${resolution.height}`)} />
        <div className="morphology-kernel-meta">
          <strong>{text('实际结构元素', 'Actual structuring element')}</strong>
          <span>{text(`${shapeName} ${resolution.width}×${resolution.height}`, `${shapeName} ${resolution.width}x${resolution.height}`)}</span>
          {!gray && <span>{text(`迭代 ${resolution.iterations} 次 · 输入 ${resolution.requestedWidth}×${resolution.requestedHeight}`, `Iterations ${resolution.iterations} · input ${resolution.requestedWidth}x${resolution.requestedHeight}`)}</span>}
          {gray && <span>{text('灰度矩形核，仅 8 位输入', 'Gray rectangular kernel, 8-bit input only')}</span>}
        </div>
      </div>
      <div className="morphology-before-after" role="group" aria-label={text('处理前后示意', 'Before / after sketch')}>
        <figure className="morphology-sample-figure">
          <PatternSvg cells={preview.before} width={preview.width} height={preview.height} label={text('输入示意', 'Input sketch')} />
          <figcaption>{text('输入示意', 'Input sketch')}</figcaption>
        </figure>
        <figure className="morphology-sample-figure">
          <PatternSvg cells={preview.after} before={preview.before} width={preview.width} height={preview.height} label={text('输出示意', 'Output sketch')} />
          <figcaption>{text('输出示意', 'Output sketch')}</figcaption>
        </figure>
        <div className="morphology-legend">
          <span><i className="morphology-swatch morphology-swatch-fg" />{text(MORPHOLOGY_LEGEND.kept.zh, MORPHOLOGY_LEGEND.kept.en)}</span>
          <span><i className="morphology-swatch morphology-swatch-removed" />{text(MORPHOLOGY_LEGEND.removed.zh, MORPHOLOGY_LEGEND.removed.en)}</span>
          <span><i className="morphology-swatch morphology-swatch-added" />{text(MORPHOLOGY_LEGEND.added.zh, MORPHOLOGY_LEGEND.added.en)}</span>
          <span>{text(`示意：去掉 ${preview.removedCount} 像素 · 新增 ${preview.addedCount} 像素`, `Sketch: ${preview.removedCount} removed · ${preview.addedCount} added`)}</span>
        </div>
      </div>
    </div>
    <p>{text('上图为结构元素与效果示意；运行本节点后可在图像预览按住「按住对比」查看实际输入/输出，确认哪些细线被抹掉、哪些缝隙被连上。',
      'The sketches show the structuring element and effect. After running this node, hold the compare button in the image preview to check which thin lines were erased or gaps connected in the actual input/output.')}</p>
  </div>;
}
