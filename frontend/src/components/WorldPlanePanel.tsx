import { useI18n } from '../i18n/provider';
import { Alert, Button } from 'antd';
import './WorldPlanePanel.css';

type Props = {
  nodeType: string;
  parameters: Record<string, unknown>;
  disabled?: boolean;
  onChange: (key: string, value: unknown) => void;
  validRatio?: number;
  validLabel?: string;
};

const MAX_OUTPUT_PIXELS = 100_000_000;
const WARNING_PIXELS = 80_000_000;

function readNumber(value: unknown, fallback: number): number {
  const number = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(number) && number > 0 ? number : fallback;
}

function niceStep(raw: number): number {
  if (!Number.isFinite(raw) || raw <= 0) return 1;
  const magnitude = 10 ** Math.floor(Math.log10(raw));
  const normalized = raw / magnitude;
  return (normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10) * magnitude;
}

function format(value: number): string {
  if (!Number.isFinite(value)) return '0';
  if (Number.isInteger(value)) return String(value);
  return value.toFixed(6).replace(/0+$/, '').replace(/\.$/, '');
}

function GridSvg({ width, height, pitch, unit }: { width: number; height: number; pitch: number; unit: string }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const svgWidth = 260;
  const svgHeight = Math.max(72, Math.min(220, svgWidth * height / width));
  const step = niceStep(width / 8);
  const columns = Math.min(40, Math.ceil(width / step));
  const rows = Math.min(40, Math.ceil(height / step));
  const xScale = svgWidth / width;
  const yScale = svgHeight / height;
  return <div className="world-plane-grid">
    <svg viewBox={`0 0 ${svgWidth} ${svgHeight}`} role="img"
      aria-label={text(`毫米网格：每个采样像素 ${format(pitch)} ${unit}`, `Plane grid: ${format(pitch)} ${unit} per sampled pixel`)}>
      <rect x={0} y={0} width={svgWidth} height={svgHeight} className="world-plane-grid-frame" />
      {Array.from({ length: columns + 1 }, (_, index) => <line key={`c${index}`}
        x1={index * step * xScale} y1={0} x2={index * step * xScale} y2={svgHeight}
        className={index === 0 ? 'world-plane-grid-axis' : 'world-plane-grid-line'} />)}
      {Array.from({ length: rows + 1 }, (_, index) => <line key={`r${index}`}
        x1={0} y1={index * step * yScale} x2={svgWidth} y2={index * step * yScale}
        className={index === 0 ? 'world-plane-grid-axis' : 'world-plane-grid-line'} />)}
    </svg>
    <span>{text(`网格 ${format(step)} ${unit} / 格`, `Grid ${format(step)} ${unit} per cell`)}</span>
  </div>;
}

export default function WorldPlanePanel({ nodeType, parameters, disabled, onChange, validRatio, validLabel }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const hasGrid = nodeType === 'jlvision.worldPlaneDirect' || nodeType === 'jlvision.worldPlaneMap';
  const unit = String(parameters.unit ?? 'mm');
  const unitLabel = unit === 'um' ? 'µm' : unit;
  const width = readNumber(parameters.width, 512);
  const height = readNumber(parameters.height, 512);
  const pitch = readNumber(parameters.pixelSize, 0.1);
  const pixels = width * height;
  const fovWidth = width * pitch;
  const fovHeight = height * pitch;
  const megapixels = pixels / 1_000_000;
  const overBudget = hasGrid && pixels > MAX_OUTPUT_PIXELS;
  const nearBudget = hasGrid && !overBudget && pixels >= WARNING_PIXELS;
  const suggestedPitch = pitch * Math.sqrt(pixels / MAX_OUTPUT_PIXELS);
  const shrinkFactor = Math.sqrt(MAX_OUTPUT_PIXELS / pixels) * 0.98;

  const applyBudgetSuggestion = () => {
    if (disabled || !overBudget) return;
    const nextWidth = Math.max(1, Math.floor(width * shrinkFactor));
    const nextHeight = Math.max(1, Math.floor(height * shrinkFactor));
    onChange('width', nextWidth);
    onChange('height', nextHeight);
    onChange('pixelSize', pitch * width / nextWidth);
  };

  return <div className="world-plane-panel" data-testid="world-plane-panel">
    <strong>{text('平面网格与视场预估', 'Plane grid and field-of-view estimate')}</strong>
    {hasGrid ? <>
      <p data-testid="world-plane-estimate">
        {text(`输出 ${width} × ${height} = ${format(megapixels)} MP；视场 ${format(fovWidth)} × ${format(fovHeight)} ${unitLabel}`,
          `Output ${width} × ${height} = ${format(megapixels)} MP; field of view ${format(fovWidth)} × ${format(fovHeight)} ${unitLabel}`)}
      </p>
      <GridSvg width={fovWidth} height={fovHeight} pitch={pitch} unit={unitLabel} />
      {overBudget && <Alert type="error" showIcon style={{ marginBlock: 8 }}
        title={text('输出像素超过 100 MP 预算', 'Output exceeds the 100 MP pixel budget')}
        description={text(`保持当前视场时，把每像素平面长度提高到至少 ${format(suggestedPitch)} ${unitLabel}，并相应减少输出宽高；也可以直接应用建议。`,
          `To keep the same field of view, raise the plane length per pixel to at least ${format(suggestedPitch)} ${unitLabel} and reduce output width/height accordingly, or apply the suggestion.`)} action={
          <Button size="small" disabled={disabled} onClick={applyBudgetSuggestion}>
            {text('应用预算建议', 'Apply budget suggestion')}
          </Button>
        } />}
      {nearBudget && <Alert type="warning" showIcon style={{ marginBlock: 8 }}
        title={text('接近 100 MP 预算', 'Approaching the 100 MP budget')}
        description={text('继续增大输出宽高会被拒绝；若要保持视场，请同时提高 pixelSize 并减小宽高。',
          'Increasing width/height further will be rejected; to keep the field of view, raise pixelSize while reducing width/height.')} />}
    </> : nodeType === 'jlvision.worldPlaneApply'
      ? <p>{text('采样间距与网格由连接的 mapRef 携带；请在生成映射表节点查看。',
        'Sampling pitch and grid travel with the connected mapRef; inspect them on the Generate Plane Map node.')}</p>
      : <p>{text('轮廓投影输出物理平面坐标，不使用 pixelSize 采样网格。',
        'Contour projection outputs physical plane coordinates and does not use the pixelSize sampling grid.')}</p>}
    <p>{text('pixelSize 是图像采样间距（每个输出像素代表所选单位的平面长度）；轮廓输出是所选单位的物理平面坐标，二者不要混用。',
      'pixelSize is the image sampling pitch (plane length per output pixel in the selected unit); projected contours are physical plane coordinates in that unit. Do not mix them up.')}</p>
    <p>{validRatio === undefined
      ? text('运行节点后可在此查看有效掩膜比例，并在图像预览中查看无效像素叠加。',
        'Run the node to see the valid-mask ratio here and the invalid-pixel overlay in the image preview.')
      : text(`有效掩膜：${(validRatio * 100).toFixed(1)}% 有效 / ${(Math.max(0, 1 - validRatio) * 100).toFixed(1)}% 无效${validLabel ? `（${validLabel}）` : ''}`,
        `Valid mask: ${(validRatio * 100).toFixed(1)}% valid / ${(Math.max(0, 1 - validRatio) * 100).toFixed(1)}% invalid${validLabel ? ` (${validLabel})` : ''}`)}</p>
  </div>;
}
