/**
 * 操作员呼叫与交接班备注（2026-12-01，2026-12-11 改为工位级持久化）。
 *
 * kiosk 前没有键盘/聊天工具：操作员需要一个 48px 以上的“呼叫工程师”入口，
 * 以及能把当班情况留给下一班的备注。呼叫走告警链路；备注写入后端工位记录，
 * 换班、换设备仍可看到。后端不可用时退回本机存储并明确标注“未同步”。
 */
import { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Input, message, Modal } from 'antd';
import { apiFetch, apiJson } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { alarms, production } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type HandoffNote = {
  id: string;
  stationId: string;
  note: string;
  shift?: string | null;
  createdBy: string;
  createdAt: string;
};
type LocalNote = { note: string; savedAt: string; shift?: string | null };
type Props = { stationId?: string; kiosk?: boolean; onCalled?: () => void };

const storageKey = (stationId?: string) => `visionstudio.operator.handoff.${stationId ?? 'default'}`;
const historyLimit = 20;

function isHandoffNote(value: unknown): value is HandoffNote {
  return Boolean(value) && typeof value === 'object'
    && typeof (value as HandoffNote).id === 'string'
    && typeof (value as HandoffNote).note === 'string'
    && typeof (value as HandoffNote).createdBy === 'string'
    && typeof (value as HandoffNote).createdAt === 'string';
}

function readLocalNote(stationId?: string): LocalNote | undefined {
  try {
    const raw = window.localStorage.getItem(storageKey(stationId));
    if (!raw) return undefined;
    const parsed = JSON.parse(raw) as Partial<LocalNote>;
    return typeof parsed.note === 'string' && typeof parsed.savedAt === 'string'
      ? { note: parsed.note, savedAt: parsed.savedAt, shift: typeof parsed.shift === 'string' ? parsed.shift : undefined }
      : undefined;
  } catch {
    return undefined;
  }
}

function writeLocalNote(stationId: string | undefined, note: LocalNote): void {
  try { window.localStorage.setItem(storageKey(stationId), JSON.stringify(note)); } catch { /* 存储失败不影响现场记录流程 */ }
}

export default function OperatorHandoffBar({ stationId, kiosk = false, onCalled }: Props) {
  const { lang, dateLocale } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [messages, holder] = message.useMessage();
  const [notes, setNotes] = useState<HandoffNote[]>([]);
  const [localNote, setLocalNote] = useState<LocalNote | undefined>(() => readLocalNote(stationId));
  const [noteLoading, setNoteLoading] = useState(true);
  const [noteOpen, setNoteOpen] = useState(false);
  const [historyOpen, setHistoryOpen] = useState(false);
  const [noteDraft, setNoteDraft] = useState('');
  const [shiftDraft, setShiftDraft] = useState('');
  const [savingNote, setSavingNote] = useState(false);
  const [noteError, setNoteError] = useState<string>();
  const [callOpen, setCallOpen] = useState(false);
  const [callDraft, setCallDraft] = useState('');
  const [calling, setCalling] = useState(false);
  const [resolving, setResolving] = useState(false);
  const [called, setCalled] = useState(false);
  const [callError, setCallError] = useState<string>();

  const loadNotes = useCallback(async (signal?: AbortSignal) => {
    setNoteLoading(true);
    try {
      const data = await apiJson<unknown>(production.handoffNotes(stationId, historyLimit), {
        signal, errorLabel: text('读取交接班备注失败', 'Failed to read handoff notes')
      });
      if (!Array.isArray(data) || !data.every(isHandoffNote)) {
        throw new Error(text('交接班备注响应无效', 'Invalid handoff note response'));
      }
      setNotes(data.slice(0, historyLimit));
      setNoteError(undefined);
    } catch (reason) {
      if (signal?.aborted) return;
      setNoteError(reason instanceof Error ? reason.message : text('读取交接班备注失败', 'Failed to read handoff notes'));
    } finally {
      if (!signal?.aborted) setNoteLoading(false);
    }
  }, [stationId, text]);

  useEffect(() => {
    const controller = new AbortController();
    setNotes([]);
    setLocalNote(readLocalNote(stationId));
    void loadNotes(controller.signal);
    return () => controller.abort();
  }, [loadNotes, stationId]);

  const callEngineer = async () => {
    setCalling(true);
    setCallError(undefined);
    try {
      const response = await apiFetch(alarms.operatorCall, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ message: callDraft.trim() || undefined, stationId })
      });
      if (!response.ok) {
        setCallError(await responseErrorMessage(response, text('呼叫工程师失败', 'Failed to call the engineer')));
        return;
      }
      setCalled(true);
      setCallOpen(false);
      setCallDraft('');
      void messages.success(text('已呼叫工程师，请等待处理', 'Engineer requested'));
      onCalled?.();
    } catch (reason) {
      setCallError(reason instanceof Error ? reason.message : text('呼叫工程师失败', 'Failed to call the engineer'));
    } finally {
      setCalling(false);
    }
  };

  const resolveCall = async () => {
    setResolving(true);
    setCallError(undefined);
    try {
      const response = await apiFetch(alarms.operatorCallResolve, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ stationId })
      });
      if (!response.ok) {
        setCallError(await responseErrorMessage(response, text('标记已处理失败', 'Failed to mark the call resolved')));
        return;
      }
      setCalled(false);
      void messages.success(text('呼叫已标记为处理完成', 'Call marked resolved'));
      onCalled?.();
    } catch (reason) {
      setCallError(reason instanceof Error ? reason.message : text('标记已处理失败', 'Failed to mark the call resolved'));
    } finally {
      setResolving(false);
    }
  };

  const postNote = async (value: string, shift?: string | null): Promise<HandoffNote> => {
    const data = await apiJson<unknown>(production.createHandoffNote, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ stationId: stationId ?? 'default', note: value, shift: shift || undefined }),
      errorLabel: text('保存交接班备注失败', 'Failed to save the handoff note')
    });
    if (!isHandoffNote(data)) throw new Error(text('交接班备注响应无效', 'Invalid handoff note response'));
    return data;
  };

  const acceptNote = (record: HandoffNote) => {
    setNotes((previous) => [record, ...previous.filter((item) => item.id !== record.id)].slice(0, historyLimit));
    const local = { note: record.note, savedAt: record.createdAt, shift: record.shift };
    writeLocalNote(stationId, local);
    setLocalNote(local);
    setNoteError(undefined);
  };

  const saveNote = async () => {
    const value = noteDraft.trim();
    if (!value) return;
    setSavingNote(true);
    setNoteError(undefined);
    try {
      const record = await postNote(value, shiftDraft.trim() || undefined);
      acceptNote(record);
      setNoteOpen(false);
      setNoteDraft('');
      setShiftDraft('');
      void messages.success(text('交接班备注已保存', 'Handoff note saved'));
    } catch (reason) {
      const error = reason instanceof Error ? reason.message : text('保存交接班备注失败', 'Failed to save the handoff note');
      const local = { note: value, savedAt: new Date().toISOString(), shift: shiftDraft.trim() || undefined };
      writeLocalNote(stationId, local);
      setLocalNote(local);
      setNoteOpen(false);
      setNoteError(text(`后端不可用，备注已保存在本机；恢复连接后请重试同步。${error}`, `Backend unavailable; the note is saved locally. Retry sync when the connection recovers. ${error}`));
    } finally {
      setSavingNote(false);
    }
  };

  const retrySyncLocalNote = async () => {
    if (!localNote) return;
    setSavingNote(true);
    setNoteError(undefined);
    try {
      const record = await postNote(localNote.note, localNote.shift);
      acceptNote(record);
      void messages.success(text('交接班备注已同步', 'Handoff note synced'));
    } catch (reason) {
      setNoteError(reason instanceof Error ? reason.message : text('同步交接班备注失败', 'Failed to sync the handoff note'));
    } finally {
      setSavingNote(false);
    }
  };

  const openNoteEditor = () => {
    setNoteDraft(localNote?.note ?? '');
    setShiftDraft(localNote?.shift ?? '');
    setNoteOpen(true);
  };

  const latest = notes[0];
  // 本机未同步的备注如果比服务端最新一条更晚，优先展示它，避免界面看起来"刚写的备注没保存"。
  const localNewer = Boolean(localNote && (!latest || Date.parse(localNote.savedAt) > Date.parse(latest.createdAt)));
  const noteText = localNewer && localNote
    ? `${new Date(localNote.savedAt).toLocaleString(dateLocale)}${localNote.shift ? ` · ${localNote.shift}` : ''} · ${localNote.note}${text('（未同步）', ' (not synced)')}`
    : latest
      ? `${new Date(latest.createdAt).toLocaleString(dateLocale)} · ${latest.createdBy}${latest.shift ? ` · ${latest.shift}` : ''} · ${latest.note}`
      : undefined;

  return <section className="operator-handoff-bar" data-kiosk={kiosk || undefined} aria-label={text('呼叫与交接班', 'Calls and handover')}>
    {holder}
    <div className="operator-handoff-note">
      <strong>{text('交接班备注', 'Shift handover note')}</strong>
      {noteText
        ? <span>{noteText}</span>
        : <span>{noteLoading ? text('正在读取交接班备注…', 'Loading handoff notes…')
          : text('暂无备注；交班前可记录设备异常或待办事项。', 'No note yet. Record equipment issues or follow-ups before handover.')}</span>}
      {(notes.length > 1 || localNewer) && <div style={{ display: 'flex', gap: 12, flexWrap: 'wrap' }}>
        {localNewer && <Button size="small" type="link" style={{ padding: 0, height: 'auto' }}
          loading={savingNote} onClick={() => void retrySyncLocalNote()}>{text('同步到工位', 'Sync to station')}</Button>}
        {notes.length > 1 && <Button size="small" type="link" style={{ padding: 0, height: 'auto' }}
          onClick={() => setHistoryOpen(true)}>{text(`查看历史（${notes.length}）`, `View history (${notes.length})`)}</Button>}
      </div>}
    </div>
    <div className="operator-handoff-actions">
      {called && <span className="station-secondary">{text('已呼叫工程师，等待处理', 'Engineer requested')}</span>}
      {called && <Button onClick={() => void resolveCall()} loading={resolving}>{text('标记已处理', 'Mark resolved')}</Button>}
      <Button type="primary" danger onClick={() => { setCallError(undefined); setCallOpen(true); }}>{text('呼叫工程师', 'Call engineer')}</Button>
      <Button onClick={openNoteEditor}>{text('交接班备注', 'Handoff note')}</Button>
    </div>
    {noteError && <Alert type="warning" showIcon title={text('交接班备注未同步', 'Handoff note not synced')}
      description={noteError}
      action={localNote && !noteLoading
        ? <Button size="small" loading={savingNote} onClick={() => void retrySyncLocalNote()}>{text('重试同步', 'Retry sync')}</Button>
        : undefined} />}
    {callError && <Alert type="error" showIcon title={callError} style={{ width: '100%' }} />}
    <Modal open={callOpen} title={text('呼叫工程师', 'Call engineer')} okText={text('发送呼叫', 'Send call')}
      cancelText={text('取消', 'Cancel')} confirmLoading={calling} onCancel={() => setCallOpen(false)} onOk={() => void callEngineer()}>
      <p>{text('工程师会在告警列表/车间大屏看到这次呼叫。可补充现象，帮助快速定位。', 'The engineer sees this call in the alarm list and kiosk. Add symptoms to speed up triage.')}</p>
      <Input.TextArea rows={3} value={callDraft} maxLength={500} showCount
        placeholder={text('例如：3 号相机反复掉线，重启后仍无图像', 'Example: camera 3 keeps dropping; still no image after restart')}
        onChange={(event) => setCallDraft(event.target.value)} />
    </Modal>
    <Modal open={noteOpen} title={text('交接班备注', 'Shift handover note')} okText={text('保存', 'Save')}
      cancelText={text('取消', 'Cancel')} confirmLoading={savingNote} onCancel={() => setNoteOpen(false)} onOk={() => void saveNote()}>
      <Input style={{ marginBottom: 8 }} value={shiftDraft} maxLength={40}
        placeholder={text('班次（可选，例如：白班 / 夜班）', 'Shift (optional, e.g. day / night)')}
        onChange={(event) => setShiftDraft(event.target.value)} />
      <Input.TextArea rows={4} value={noteDraft} maxLength={1000} showCount
        placeholder={text('记录设备异常、待处理事项或交接提醒', 'Record equipment issues, follow-ups or reminders')}
        onChange={(event) => setNoteDraft(event.target.value)} />
    </Modal>
    <Modal open={historyOpen} title={text('交接班备注历史', 'Handoff note history')} onCancel={() => setHistoryOpen(false)}
      footer={<Button onClick={() => setHistoryOpen(false)}>{text('关闭', 'Close')}</Button>}>
      <ul className="operator-handoff-history">
        {notes.map((note) => <li key={note.id}>
          <div className="station-secondary">
            {new Date(note.createdAt).toLocaleString(dateLocale)} · {note.createdBy}{note.shift ? ` · ${note.shift}` : ''}
          </div>
          <div>{note.note}</div>
        </li>)}
      </ul>
    </Modal>
  </section>;
}
