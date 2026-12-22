import { Alert, Table } from 'antd';
import { useI18n } from '../i18n/provider';

type Props = {
  parameters: Record<string, unknown>;
  summary?: Record<string, unknown>;
  stale?: boolean;
  onShowSource?: () => void;
  onShowOutput?: () => void;
};

function finiteNumber(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

function finiteList(value: unknown): number[] {
  return Array.isArray(value) ? value.filter((item): item is number => typeof item === 'number' && Number.isFinite(item)) : [];
}

function formatPx(value: number): string {
  return Number.isInteger(value) ? String(value) : value.toFixed(3);
}

export default function GridRectificationPanel({ parameters, summary, stale, onShowSource, onShowOutput }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const orderHints: Record<string, string> = {
    ok: text('点序是行优先：每行从左到右，逐行向下。编号从 0 开始。', 'Order is row-major: left to right on each row, then downward. Indices start at 0.'),
    'row-column-swapped': text('行列颠倒：把行数和列数对调后，点序才是从左到右、从上到下。不会自动对调。', 'Rows and columns look swapped. The list is left-to-right only after exchanging the counts. It is not reordered automatically.'),
    'column-major': text('行列颠倒：点列更像列优先。请改成每行从左到右、逐行向下。', 'The list looks column-major. Enter it left to right on each row, then downward.'),
    'row-reversed': text('行方向反了：每行应从左到右。', 'Each row runs backwards. Points in a row should go left to right.'),
    'column-reversed': text('列方向反了：应从上到下逐行排列。', 'The row order runs bottom to top. Rows should go downward.'),
    'both-axes-reversed': text('行和列的方向都反了。', 'Both the row direction and the column direction are reversed.'),
    'not-monotonic': text('点序不是递增的行优先。请按原图上的编号核对。', 'The points are not in increasing row-major order. Check the indices on the source image.')
  };
  const columns = finiteNumber(summary?.gridColumns) ?? finiteNumber(parameters.columns) ?? 4;
  const orderHint = typeof summary?.orderHint === 'string' ? summary.orderHint : undefined;
  const hint = orderHint ? orderHints[orderHint] : undefined;
  const spacing = finiteNumber(summary?.targetSpacing) ?? finiteNumber(parameters.spacing);
  const maxError = finiteNumber(summary?.maxPointError);
  const rmsError = finiteNumber(summary?.rmsPointError);
  const errors = finiteList(summary?.pointErrors);
  const duplicateCount = finiteNumber(summary?.duplicateCount) ?? 0;
  const flippedCount = finiteNumber(summary?.flippedCellCount) ?? 0;
  const unevenCount = finiteNumber(summary?.nonUniformEdgeCount) ?? 0;
  const solved = summary?.found === true && errors.length > 0;
  const rows = errors.map((errorPx, index) => ({
    key: index,
    index,
    row: Math.floor(index / columns),
    col: index % columns,
    errorPx,
    spacing
  }));

  return <div className="shape-training-panel" data-testid="grid-rectification-panel">
    <strong>{text('网格顺序与校正误差', 'Grid order and rectification error')}</strong>
    <p>{text('行优先编号画在输入图像上。校正图只覆盖网格边界以内，网格外不受校正保证；有效掩膜与校正图同尺寸，请切到输出查看。',
      'Row-major indices are drawn on the input image. The rectified image covers only the grid interior, so anything outside the grid is not corrected. The valid mask matches that image; switch to the output to see it.')}</p>
    <p>
      {onShowSource && <button type="button" className="text-button" onClick={onShowSource}>{text('查看原图编号', 'Show source indices')}</button>}
      {onShowSource && onShowOutput && ' · '}
      {onShowOutput && <button type="button" className="text-button" onClick={onShowOutput}>{text('查看校正图与有效掩膜', 'Show rectified image and valid mask')}</button>}
    </p>
    {!summary && <p>{text('运行节点后，这里会并排显示保留点的校正后位置误差和目标间距。',
      'Run the node to see retained-point position error beside the target spacing.')}</p>}
    {stale && summary && <Alert type="info" showIcon style={{ marginBlock: 8 }}
      title={text('以下数字来自上次运行', 'These numbers are from the last run')} />}
    {hint && <Alert type={orderHint === 'ok' ? 'success' : 'warning'} showIcon style={{ marginBlock: 8 }}
      data-testid="grid-order-hint"
      title={text(orderHint === 'ok' ? '行优先顺序' : '行列顺序需要核对', orderHint === 'ok' ? 'Row-major order' : 'Check the row and column order')}
      description={hint} />}
    {(duplicateCount > 0 || flippedCount > 0 || unevenCount > 0) && <Alert
      type={duplicateCount > 0 || flippedCount > 0 ? 'error' : 'warning'} showIcon style={{ marginBlock: 8 }}
      data-testid="grid-presolve-marks"
      title={text('求解前标记', 'Marks before solving')}
      description={text(`重复点 ${duplicateCount} · 翻转或压扁单元 ${flippedCount} · 严重非均匀边 ${unevenCount}。翻转、重复或顺序不对时不输出校正图。`,
        `Duplicates ${duplicateCount} · flipped or collapsed cells ${flippedCount} · severely uneven edges ${unevenCount}. A flip, a duplicate, or a bad order produces no rectified image.`)} />}
    {spacing !== undefined && <div data-testid="grid-error-beside-spacing">
      <span>{text('最大位置误差', 'Max position error')} {maxError === undefined ? '—' : `${formatPx(maxError)} px`}</span>
      {' · '}
      <span>{text('均方根', 'RMS')} {rmsError === undefined ? '—' : `${formatPx(rmsError)} px`}</span>
      {' · '}
      <span>{text('目标间距', 'Target spacing')} {formatPx(spacing)} px</span>
    </div>}
    {solved && <Table size="small" pagination={{ pageSize: 8, hideOnSinglePage: true }} dataSource={rows}
      columns={[
        { title: text('编号', 'Index'), dataIndex: 'index', width: 72 },
        { title: text('行', 'Row'), dataIndex: 'row', width: 64 },
        { title: text('列', 'Column'), dataIndex: 'col', width: 64 },
        { title: text('校正后误差 (px)', 'Corrected error (px)'), dataIndex: 'errorPx', render: (value: number) => formatPx(value) },
        { title: text('目标间距 (px)', 'Target spacing (px)'), dataIndex: 'spacing', render: (value: number | undefined) => value === undefined ? '—' : formatPx(value) }
      ]} />}
  </div>;
}
