import { useRef, type Dispatch, type SetStateAction } from 'react';
import { Button, Input, InputNumber, Space, Table } from 'antd';
import type { HandEyeWizardSessionSummary } from '../domain/types';
import { download } from './handEyeWizardShared';
import type { SampleRow } from './handEyeGeometry';

type DraftPose = {
  robotX: number;
  robotY: number;
  robotThetaDeg: number;
  visionX: number;
  visionY: number;
  visionThetaDeg: number;
};

type Props = {
  text: (zh: string, en: string) => string;
  busy: boolean;
  samples: SampleRow[];
  samplesJson: string;
  draft: DraftPose;
  setDraft: Dispatch<SetStateAction<DraftPose>>;
  sessionName: string;
  setSessionName: (value: string) => void;
  sessions: HandEyeWizardSessionSummary[];
  onAddSample: () => void;
  onRemoveSample: (key: string) => void;
  onSaveSession: () => void;
  onImportFile: (file: File) => void;
  onExportCsv: () => void;
  onLoadSession: (id: string) => void;
  onDeleteSession: (id: string) => void;
};

export function HandEyeSampleTable({
  text, busy, samples, samplesJson, draft, setDraft, sessionName, setSessionName, sessions,
  onAddSample, onRemoveSample, onSaveSession, onImportFile, onExportCsv, onLoadSession, onDeleteSession
}: Props) {
  const fileInputRef = useRef<HTMLInputElement>(null);

  return (
    <>
      <Space wrap>
        <Space.Compact><Space.Addon>Rx</Space.Addon><InputNumber value={draft.robotX} onChange={(v) => setDraft((d) => ({ ...d, robotX: Number(v ?? 0) }))} /></Space.Compact>
        <Space.Compact><Space.Addon>Ry</Space.Addon><InputNumber value={draft.robotY} onChange={(v) => setDraft((d) => ({ ...d, robotY: Number(v ?? 0) }))} /></Space.Compact>
        <Space.Compact><Space.Addon>Rθ°</Space.Addon><InputNumber value={draft.robotThetaDeg} onChange={(v) => setDraft((d) => ({ ...d, robotThetaDeg: Number(v ?? 0) }))} /></Space.Compact>
        <Space.Compact><Space.Addon>Vx</Space.Addon><InputNumber value={draft.visionX} onChange={(v) => setDraft((d) => ({ ...d, visionX: Number(v ?? 0) }))} /></Space.Compact>
        <Space.Compact><Space.Addon>Vy</Space.Addon><InputNumber value={draft.visionY} onChange={(v) => setDraft((d) => ({ ...d, visionY: Number(v ?? 0) }))} /></Space.Compact>
        <Space.Compact><Space.Addon>Vθ°</Space.Addon><InputNumber value={draft.visionThetaDeg} onChange={(v) => setDraft((d) => ({ ...d, visionThetaDeg: Number(v ?? 0) }))} /></Space.Compact>
        <Button onClick={onAddSample}>{text('添加位姿对', 'Add pose pair')}</Button>
      </Space>
      <Table size="small" pagination={false} rowKey="key" dataSource={samples}
        columns={[
          { title: '#', width: 48, render: (_: unknown, __: SampleRow, i: number) => i },
          { title: 'Robot X/Y/θ', render: (_: unknown, r: SampleRow) => `${r.robotX}, ${r.robotY}, ${r.robotThetaDeg}` },
          { title: 'Vision X/Y/θ', render: (_: unknown, r: SampleRow) => `${r.visionX}, ${r.visionY}, ${r.visionThetaDeg}` },
          { title: '', width: 72, render: (_: unknown, r: SampleRow) => <Button size="small" danger onClick={() => onRemoveSample(r.key)}>{text('删除', 'Delete')}</Button> }
        ]} />
      <Space wrap>
        <Space.Compact style={{ width: 260 }}><Space.Addon>{text('会话名', 'Session name')}</Space.Addon><Input placeholder={text('保存会话用', 'Used when saving the session')} value={sessionName} onChange={(e) => setSessionName(e.target.value)} /></Space.Compact>
        <Button loading={busy} onClick={onSaveSession}>{text('保存会话', 'Save session')}</Button>
        <Button onClick={() => fileInputRef.current?.click()}>{text('导入 CSV/JSON', 'Import CSV/JSON')}</Button>
        <input ref={fileInputRef} type="file" accept=".json,.csv" style={{ display: 'none' }}
          onChange={(e) => { const file = e.target.files?.[0]; if (file) onImportFile(file); e.target.value = ''; }} />
        <Button onClick={() => download('handeye-samples.json', samplesJson, 'application/json')}>{text('导出 JSON', 'Export JSON')}</Button>
        <Button onClick={onExportCsv}>{text('导出 CSV', 'Export CSV')}</Button>
      </Space>
      {sessions.length > 0 && (
        <Table size="small" pagination={false} rowKey="sessionId" dataSource={sessions}
          columns={[
            { title: text('已保存会话', 'Saved sessions'), dataIndex: 'name' },
            { title: text('样本数', 'Samples'), dataIndex: 'sampleCount', width: 80 },
            { title: text('更新时间', 'Updated at'), dataIndex: 'updatedAt', width: 200, render: (v: string) => v?.replace('T', ' ').slice(0, 19) },
            {
              title: '', width: 150, render: (_: unknown, r: HandEyeWizardSessionSummary) => (
                <Space>
                  <Button size="small" onClick={() => onLoadSession(r.sessionId)}>{text('加载', 'Load')}</Button>
                  <Button size="small" danger onClick={() => onDeleteSession(r.sessionId)}>{text('删除', 'Delete')}</Button>
                </Space>
              )
            }
          ]} />
      )}
    </>
  );
}
