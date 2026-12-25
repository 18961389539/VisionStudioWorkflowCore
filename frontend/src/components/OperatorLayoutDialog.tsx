import { useState } from 'react';
import { Alert, Button, Checkbox, Input, message, Modal, Select, Space } from 'antd';
import type { ProductionJobItem } from '../hooks/useProductionMonitor';
import { useProductionActions } from '../hooks/useProductionActions';
import { production } from '../services/endpoints';
import { useI18n } from '../i18n/provider';
import { isLayout, useOperatorLayout, widgetLabel, widgetLabels, type Layout, type Widget } from './OperatorDashboard';

export default function OperatorLayoutDialog({ jobs, initialJobId, onClose, onSaved }: {
  jobs: ProductionJobItem[];
  initialJobId?: string;
  onClose: () => void;
  onSaved: () => void;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [jobId, setJobId] = useState(initialJobId ?? jobs[0]?.id);
  const [saving, setSaving] = useState(false);
  return <Modal open title={text('配置操作员界面', 'Configure operator screen')} footer={null} onCancel={onClose} closable={!saving}
    keyboard={!saving} mask={{ closable: !saving }} width={570}>
    <Space orientation="vertical" size="middle" className="operator-layout-form">
      <label htmlFor="operator-layout-job">{text('配方', 'Recipe')}</label>
      <Select id="operator-layout-job" aria-label={text('布局配方', 'Layout recipe')} value={jobId} disabled={saving} onChange={setJobId}
        options={jobs.map((job) => ({ value: job.id, label: job.name }))} />
      {jobId && <OperatorLayoutEditor key={jobId} jobId={jobId} onBusy={setSaving} onSaved={() => { onSaved(); onClose(); }} />}
    </Space>
  </Modal>;
}

function OperatorLayoutEditor({ jobId, onBusy, onSaved }: { jobId: string; onBusy: (busy: boolean) => void; onSaved: () => void }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const { snapshot, error, reload } = useOperatorLayout(jobId, lang);
  if (error) return <Alert type="error" showIcon title={error} action={<Button onClick={reload}>{text('重新加载', 'Reload')}</Button>} />;
  if (!snapshot) return <span role="status">{text('正在读取布局…', 'Loading layout…')}</span>;
  return <OperatorLayoutFields key={snapshot.revision} jobId={jobId} snapshot={snapshot} reload={reload} onBusy={onBusy} onSaved={onSaved} />;
}

function OperatorLayoutFields({ jobId, snapshot, reload, onBusy, onSaved }: {
  jobId: string;
  snapshot: { layout: Layout; revision: string };
  reload: () => void;
  onBusy: (busy: boolean) => void;
  onSaved: () => void;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [draft, setDraft] = useState(snapshot.layout);
  const [messages, holder] = message.useMessage();
  const { busy, error, call } = useProductionActions(true, messages, () => undefined);
  const saving = busy.has('save-layout');
  const changed = JSON.stringify(draft) !== JSON.stringify(snapshot.layout);

  const move = (index: number, offset: number) => {
    const widgets = [...draft.widgets];
    [widgets[index], widgets[index + offset]] = [widgets[index + offset]!, widgets[index]!];
    setDraft({ ...draft, widgets });
  };
  const save = async () => {
    if (!changed || saving || draft.widgets.length === 0) return;
    onBusy(true);
    try {
      const result = await call({
        url: production.operatorLayout(jobId), action: 'save-layout', method: 'PUT', body: draft,
        headers: { 'If-Match': snapshot.revision }, successMessage: text('操作员布局已保存', 'Operator layout saved'),
        onSuccess: (data, response) => {
          if (!isLayout(data) || !response.headers.get('ETag')) throw new Error(text('布局保存响应无效', 'Invalid layout save response'));
        },
      });
      if (result.ok) onSaved();
    } finally { onBusy(false); }
  };
  return <>
    {holder}
    <label htmlFor="operator-layout-title">{text('面板标题', 'Panel title')}</label>
    <Input data-testid="operator-layout-title-input" id="operator-layout-title" maxLength={60} disabled={saving} value={draft.title ?? ''}
      placeholder={text('操作员工作台', 'Operator workstation')} onChange={(event) => setDraft({ ...draft, title: event.target.value || null })} />
    <fieldset className="operator-layout-widgets" disabled={saving}>
      <legend>{text('显示组件', 'Visible widgets')}</legend>
      <Checkbox.Group<Widget> value={draft.widgets}
        options={(Object.keys(widgetLabels) as Widget[]).map((value) => ({ value, label: widgetLabel(value, lang) }))}
        onChange={(next) => setDraft({ ...draft, widgets: [...draft.widgets.filter((widget) => next.includes(widget)), ...next.filter((widget) => !draft.widgets.includes(widget))] })} />
    </fieldset>
    <ol className="operator-layout-order" aria-label={text('显示顺序', 'Display order')}>
      {draft.widgets.map((widget, index) => <li key={widget}>
        <span>{widgetLabel(widget, lang)}</span>
        <Space>
          <Button data-testid={`operator-layout-move-up-${widget}`} size="small" aria-label={lang === 'en' ? `${text('上移', 'Move up')} ${widgetLabel(widget, lang)}` : `${text('上移', 'Move up')}${widgetLabel(widget, lang)}`} disabled={saving || index === 0} onClick={() => move(index, -1)}>{text('上移', 'Up')}</Button>
          <Button data-testid={`operator-layout-move-down-${widget}`} size="small" aria-label={lang === 'en' ? `${text('下移', 'Move down')} ${widgetLabel(widget, lang)}` : `${text('下移', 'Move down')}${widgetLabel(widget, lang)}`} disabled={saving || index === draft.widgets.length - 1} onClick={() => move(index, 1)}>{text('下移', 'Down')}</Button>
        </Space>
      </li>)}
    </ol>
    {error && <Alert type="error" showIcon title={error}
      action={<Button size="small" onClick={reload} disabled={saving}>{text('放弃草稿并重载', 'Discard draft and reload')}</Button>} />}
    <Button data-testid="operator-layout-save-btn" type="primary" disabled={!changed || draft.widgets.length === 0} loading={saving} onClick={() => void save()}>{text('保存布局', 'Save layout')}</Button>
  </>;
}
