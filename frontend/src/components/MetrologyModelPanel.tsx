import { useMemo, useState } from 'react';
import { Button } from 'antd';
import { useI18n } from '../i18n/provider';
import { inspectMetrologyModel, readMetrologyItems, type MetrologyTreeNode } from '../domain/metrologyModel';
import './MetrologyModelPanel.css';

type Props = {
  modelJson: string;
  reportJson?: string | null;
  disabled?: boolean;
  running?: boolean;
  onRun?: () => void;
};

function Tree({ title, nodes, selected }: { title: string; nodes: MetrologyTreeNode[]; selected?: string }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return <section className="metrology-model-tree">
    <h4>{title}</h4>
    {nodes.length === 0 ? <p className="metrology-model-empty">{text('无', 'None')}</p> : <ul>
      {nodes.map(node => <li key={`${title}-${node.id}`} data-selected={selected === node.id || undefined}>
        <strong>{node.id || text('（未命名）', '(unnamed)')}</strong>
        <span>{node.kind}</span>
        {node.detail && <em>{node.detail}</em>}
      </li>)}
    </ul>}
  </section>;
}

export default function MetrologyModelPanel({ modelJson, reportJson, disabled, running, onRun }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const inspection = useMemo(() => inspectMetrologyModel(modelJson, lang), [modelJson, lang]);
  const results = useMemo(() => readMetrologyItems(reportJson), [reportJson]);
  const [checked, setChecked] = useState(false);
  const [selected, setSelected] = useState<string>();
  const points = inspection.features.flatMap(feature => {
    const match = /(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)/.exec(feature.detail);
    return match ? [{ id: feature.id, x: Number(match[1]), y: Number(match[2]) }] : [];
  });
  const xs = points.map(point => point.x);
  const ys = points.map(point => point.y);
  const minX = Math.min(...xs, 0);
  const maxX = Math.max(...xs, 1);
  const minY = Math.min(...ys, 0);
  const maxY = Math.max(...ys, 1);

  return <div className="metrology-model-panel">
    <div className="metrology-model-toolbar">
      <strong>{text('计量模型', 'Metrology model')}</strong>
      <Button size="small" disabled={disabled} onClick={() => setChecked(true)}>{text('校验模型', 'Validate model')}</Button>
      {onRun && <Button size="small" type="primary" disabled={disabled} loading={running} onClick={onRun}>{text('运行计量', 'Run metrology')}</Button>}
    </div>
    <div className="metrology-model-trees">
      <Tree title={text('特征树', 'Features')} nodes={inspection.features} selected={selected} />
      <Tree title={text('基准树', 'Datums')} nodes={inspection.datums} selected={selected} />
      <Tree title={text('公差树', 'Tolerances')} nodes={inspection.items} selected={selected} />
    </div>
    <section className="metrology-model-graph" aria-label={text('依赖关系', 'Dependencies')}>
      <h4>{text('依赖关系', 'Dependencies')}</h4>
      {inspection.edges.length === 0 ? <p className="metrology-model-empty">{text('没有声明依赖。', 'No dependencies declared.')}</p>
        : <ul>{inspection.edges.map(edge => <li key={`${edge.from}->${edge.to}`}>{edge.from} → {edge.to}</li>)}</ul>}
    </section>
    {points.length > 0 && <svg className="metrology-model-schematic" viewBox={`${minX - 1} ${minY - 1} ${Math.max(1, maxX - minX) + 2} ${Math.max(1, maxY - minY) + 2}`} role="img" aria-label={text('特征示意', 'Feature sketch')}>
      {points.map(point => <circle key={point.id} cx={point.x} cy={point.y} r={selected === point.id ? 0.45 : 0.28} className={selected === point.id ? 'is-selected' : undefined}>
        <title>{point.id}</title>
      </circle>)}
    </svg>}
    {checked && <section className="metrology-model-diagnostics">
      <h4>{text('诊断', 'Diagnostics')}</h4>
      {inspection.issues.length === 0 ? <p>{text('未发现结构问题。数值、基准自由度和保护带需要运行节点后确认。', 'No structural issues. Degrees of freedom, numbers and guard bands are confirmed when the node runs.')}</p>
        : <ul>{inspection.issues.map((issue, index) => <li key={`${issue.code}-${issue.subject ?? ''}-${index}`}><code>{issue.code}</code> {issue.message}</li>)}</ul>}
    </section>}
    {results.length > 0 && <section className="metrology-model-results">
      <h4>{text('结果', 'Results')}</h4>
      <ul>{results.map(item => <li key={item.name}>
        <button type="button" className={`metrology-status metrology-status-${item.status ?? 'not-evaluated'}`}
          onClick={() => setSelected(item.sourceFeatures?.[0])}>
          <strong>{item.name}</strong>
          <span>{item.measured ?? '—'}</span>
          <em>{item.status}</em>
        </button>
        {item.reason && <small>{item.reason}</small>}
      </li>)}</ul>
    </section>}
  </div>;
}
