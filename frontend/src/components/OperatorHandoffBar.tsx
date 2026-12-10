/**
 * 操作员呼叫与交接班备注（2026-12-01）。
 *
 * kiosk 前没有键盘/聊天工具：操作员需要一个 48px 以上的“呼叫工程师”入口，
 * 以及能把当班情况留给下一班的备注。呼叫走告警链路（工程师在大屏/告警页可见），
 * 备注保存在本机 kiosk 的本地存储里，不写入配方/流程。
 */
import { useEffect, useState } from 'react';
import { Alert, Button, Input, message, Modal } from 'antd';
import { apiFetch } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { alarms } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type HandoffNote = { note: string; savedAt: string };
type Props = { stationId?: string; kiosk?: boolean; onCalled?: () => void };

const storageKey = (stationId?: string) => `visionstudio.operator.handoff.${stationId ?? 'default'}`;

function readNote(stationId?: string): HandoffNote | undefined {
  try {
    const raw = window.localStorage.getItem(storageKey(stationId));
    if (!raw) return undefined;
    const parsed = JSON.parse(raw) as Partial<HandoffNote>;
    return typeof parsed.note === 'string' && typeof parsed.savedAt === 'string'
      ? { note: parsed.note, savedAt: parsed.savedAt }
      : undefined;
  } catch {
    return undefined;
  }
}

export default function OperatorHandoffBar({ stationId, kiosk = false, onCalled }: Props) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messages, holder] = message.useMessage();
  const [note, setNote] = useState<HandoffNote | undefined>(() => readNote(stationId));
  const [noteOpen, setNoteOpen] = useState(false);
  const [noteDraft, setNoteDraft] = useState('');
  const [callOpen, setCallOpen] = useState(false);
  const [callDraft, setCallDraft] = useState('');
  const [calling, setCalling] = useState(false);
  const [resolving, setResolving] = useState(false);
  const [called, setCalled] = useState(false);
  const [error, setError] = useState<string>();

  useEffect(() => { setNote(readNote(stationId)); }, [stationId]);

  const callEngineer = async () => {
    setCalling(true);
    setError(undefined);
    try {
      const response = await apiFetch(alarms.operatorCall, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ message: callDraft.trim() || undefined, stationId })
      });
      if (!response.ok) {
        setError(await responseErrorMessage(response, text('呼叫工程师失败', 'Failed to call the engineer')));
        return;
      }
      setCalled(true);
      setCallOpen(false);
      setCallDraft('');
      void messages.success(text('已呼叫工程师，请等待处理', 'Engineer requested'));
      onCalled?.();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : text('呼叫工程师失败', 'Failed to call the engineer'));
    } finally {
      setCalling(false);
    }
  };

  const resolveCall = async () => {
    setResolving(true);
    setError(undefined);
    try {
      const response = await apiFetch(alarms.operatorCallResolve, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ stationId })
      });
      if (!response.ok) {
        setError(await responseErrorMessage(response, text('标记已处理失败', 'Failed to mark the call resolved')));
        return;
      }
      setCalled(false);
      void messages.success(text('呼叫已标记为处理完成', 'Call marked resolved'));
      onCalled?.();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : text('标记已处理失败', 'Failed to mark the call resolved'));
    } finally {
      setResolving(false);
    }
  };

  const saveNote = () => {
    const value = noteDraft.trim();
    if (!value) {
      setNote(undefined);
      try { window.localStorage.removeItem(storageKey(stationId)); } catch { /* ignore */ }
      setNoteOpen(false);
      return;
    }
    const next = { note: value, savedAt: new Date().toISOString() };
    setNote(next);
    try { window.localStorage.setItem(storageKey(stationId), JSON.stringify(next)); } catch { /* ignore */ }
    setNoteOpen(false);
    void messages.success(text('交接班备注已保存', 'Handoff note saved'));
  };

  return <section className="operator-handoff-bar" data-kiosk={kiosk || undefined} aria-label={text('呼叫与交接班', 'Calls and handover')}>
    {holder}
    <div className="operator-handoff-note">
      <strong>{text('交接班备注', 'Shift handover note')}</strong>
      {note
        ? <span>{new Date(note.savedAt).toLocaleString(dateLocale)} · {note.note}</span>
        : <span>{text('暂无备注；交班前可记录设备异常或待办事项。', 'No note yet. Record equipment issues or follow-ups before handover.')}</span>}
    </div>
    <div className="operator-handoff-actions">
      {called && <span className="station-secondary">{text('已呼叫工程师，等待处理', 'Engineer requested')}</span>}
      {called && <Button onClick={() => void resolveCall()} loading={resolving}>{text('标记已处理', 'Mark resolved')}</Button>}
      <Button type="primary" danger onClick={() => { setError(undefined); setCallOpen(true); }}>{text('呼叫工程师', 'Call engineer')}</Button>
      <Button onClick={() => { setNoteDraft(note?.note ?? ''); setNoteOpen(true); }}>{text('交接班备注', 'Handoff note')}</Button>
    </div>
    {error && <Alert type="error" showIcon title={error} style={{ width: '100%' }} />}
    <Modal open={callOpen} title={text('呼叫工程师', 'Call engineer')} okText={text('发送呼叫', 'Send call')}
      cancelText={text('取消', 'Cancel')} confirmLoading={calling} onCancel={() => setCallOpen(false)} onOk={() => void callEngineer()}>
      <p>{text('工程师会在告警列表/车间大屏看到这次呼叫。可补充现象，帮助快速定位。', 'The engineer sees this call in the alarm list and kiosk. Add symptoms to speed up triage.')}</p>
      <Input.TextArea rows={3} value={callDraft} maxLength={500} showCount
        placeholder={text('例如：3 号相机反复掉线，重启后仍无图像', 'Example: camera 3 keeps dropping; still no image after restart')}
        onChange={(event) => setCallDraft(event.target.value)} />
    </Modal>
    <Modal open={noteOpen} title={text('交接班备注', 'Shift handover note')} okText={text('保存', 'Save')}
      cancelText={text('取消', 'Cancel')} onCancel={() => setNoteOpen(false)} onOk={saveNote}
      footer={[
        <Button key="clear" danger onClick={() => { setNoteDraft(''); setNote(undefined); try { window.localStorage.removeItem(storageKey(stationId)); } catch { /* ignore */ } setNoteOpen(false); }}>{text('清除备注', 'Clear note')}</Button>,
        <Button key="cancel" onClick={() => setNoteOpen(false)}>{text('取消', 'Cancel')}</Button>,
        <Button key="save" type="primary" onClick={saveNote}>{text('保存', 'Save')}</Button>
      ]}>
      <Input.TextArea rows={4} value={noteDraft} maxLength={1000} showCount
        placeholder={text('记录设备异常、待处理事项或交接提醒', 'Record equipment issues, follow-ups or reminders')}
        onChange={(event) => setNoteDraft(event.target.value)} />
    </Modal>
  </section>;
}
