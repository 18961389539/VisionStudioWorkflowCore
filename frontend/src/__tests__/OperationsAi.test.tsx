import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import OperatorHandoffBar from '../components/OperatorHandoffBar';
import { AlarmPanel } from '../pages/production/AlarmPanel';
import type { OperatorConsoleSnapshot } from '../pages/production/productionConsole';

const json = (data: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers({ 'Content-Type': 'application/json' }),
  json: async () => data
}) as Response;

beforeEach(() => {
  localStorage.clear();
  vi.stubGlobal('matchMedia', () => ({
    matches: false, media: '', onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  }));
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
});

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('Operations AI UI', () => {
  it('generates AI handoff summary and fills draft into note without auto-saving', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.startsWith('/api/production/handoff-notes')) return json([]);
      if (url === '/api/ai/operations/handoff-summary') {
        return json({
          summaryId: 'ops-hnd-1',
          stationId: 'line-1',
          shift: '夜班',
          totalRuns: 200,
          failCount: 3,
          yieldPercent: 98.5,
          topAlarms: [
            {
              code: 'CAM_DISCONNECT',
              severity: 'Error',
              source: 'camera-3',
              alarmCount: 2,
              occurrenceCount: 5,
              active: true,
              latestMessage: '相机 3 掉线重连',
              lastRaisedAt: '2026-12-25T07:00:00Z'
            }
          ],
          recentNoteCount: 1,
          draftHandoffNote: '【AI 交接草稿】工位 line-1 夜班良率 98.5%，重点关注 camera-3 CAM_DISCONNECT 告警。',
          highlights: ['近 12 小时良率 98.5%（200 次运行，不良 3 次）', '高频告警：CAM_DISCONNECT（触发 5 次）'],
          narrative: '本班整体运行稳定，建议下一班重点排查 3 号相机网口接触情况。'
        });
      }
      return json({});
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<OperatorHandoffBar stationId="line-1" />);

    fireEvent.click(await screen.findByRole('button', { name: '交接班备注' }));
    fireEvent.change(screen.getByPlaceholderText(/班次/), { target: { value: '夜班' } });
    fireEvent.click(screen.getByRole('button', { name: 'AI 生成交接摘要' }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/ai/operations/handoff-summary', expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({ stationId: 'line-1', shift: '夜班' })
    })));

    expect(await screen.findByText('良率 98.5%')).toBeTruthy();
    expect(screen.getAllByText(/CAM_DISCONNECT/).length).toBeGreaterThan(0);
    expect(screen.getByText(/近 12 小时良率 98\.5%/)).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: '填入备注框' }));

    const noteInput = screen.getByPlaceholderText(/记录设备异常/) as HTMLTextAreaElement;
    expect(noteInput.value).toBe('【AI 交接草稿】工位 line-1 夜班良率 98.5%，重点关注 camera-3 CAM_DISCONNECT 告警。');

    const postNoteCalls = (fetchMock.mock.calls as [RequestInfo | URL, RequestInit?][]).filter(
      ([input, init]) => String(input) === '/api/production/handoff-notes' && init?.method === 'POST'
    );
    expect(postNoteCalls).toHaveLength(0);
  });

  it('displays correlated alarm groups and compression ratio in read-only modal', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      if (String(input) === '/api/ai/operations/alarms/correlate') {
        return json({
          correlationId: 'ops-alm-1',
          rawAlarmCount: 12,
          groupCount: 2,
          compressionRatio: 0.8333,
          compressionSummary: '已将 12 条原始告警聚合成 2 组',
          narrative: '当前主要告警集中在 3 号相机链路抖动，建议优先检查网线与 PoE 供电。',
          groups: [
            {
              groupId: 'grp-1',
              groupKey: 'camera-3:CAM_DISCONNECT',
              clusterReason: 'Same source within window',
              primaryCode: 'CAM_DISCONNECT',
              normalizedSource: 'camera-3',
              maxSeverity: 'Error',
              rawAlarmCount: 8,
              totalOccurrences: 15,
              activeCount: 8,
              unacknowledgedCount: 8,
              firstRaisedAt: '2026-12-25T06:50:00Z',
              lastRaisedAt: '2026-12-25T07:00:00Z',
              sampleMessage: '相机连接中断',
              rootCauseSuggestion: '检查相机 3 网线接头及交换机端口供电',
              alarmIds: ['a1'],
              codes: ['CAM_DISCONNECT'],
              sources: ['camera-3']
            },
            {
              groupId: 'grp-2',
              groupKey: 'plc-1:PLC_TIMEOUT',
              clusterReason: 'Same code within window',
              primaryCode: 'PLC_TIMEOUT',
              normalizedSource: 'plc-1',
              maxSeverity: 'Warning',
              rawAlarmCount: 4,
              totalOccurrences: 4,
              activeCount: 4,
              unacknowledgedCount: 4,
              firstRaisedAt: '2026-12-25T06:55:00Z',
              lastRaisedAt: '2026-12-25T07:00:00Z',
              sampleMessage: 'PLC 心跳超时',
              rootCauseSuggestion: '核查 PLC 通讯轮询周期与网络延迟',
              alarmIds: ['a2'],
              codes: ['PLC_TIMEOUT'],
              sources: ['plc-1']
            }
          ]
        });
      }
      return json({});
    });
    vi.stubGlobal('fetch', fetchMock);

    const snapshot = {
      activeAlarms: [
        {
          id: 'alarm-1',
          code: 'CAM_DISCONNECT',
          severity: 'Error',
          source: 'camera-3',
          message: '相机连接中断',
          raisedAt: '2026-12-25T07:00:00Z',
          acknowledged: false,
          active: true
        }
      ],
      alarmSummary: { activeCount: 1, pendingCount: 1 }
    } as unknown as OperatorConsoleSnapshot;

    const onAck = vi.fn();
    const onBatchAck = vi.fn();

    render(<AlarmPanel snapshot={snapshot} onAck={onAck} onBatchAck={onBatchAck} />);

    fireEvent.click(screen.getByRole('button', { name: 'AI 聚合降噪' }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/ai/operations/alarms/correlate', expect.objectContaining({
      method: 'POST'
    })));

    expect(await screen.findByText('12 → 2')).toBeTruthy();
    expect(screen.getByText(/当前主要告警集中在 3 号相机链路抖动/)).toBeTruthy();
    expect(screen.getByText('camera-3')).toBeTruthy();
    expect(screen.getByText('8 条')).toBeTruthy();
    expect(screen.getByText('检查相机 3 网线接头及交换机端口供电')).toBeTruthy();
    expect(screen.getByText('PLC_TIMEOUT')).toBeTruthy();
    expect(screen.getByText('plc-1')).toBeTruthy();
    expect(screen.getByText('4 条')).toBeTruthy();
    expect(screen.getByText('核查 PLC 通讯轮询周期与网络延迟')).toBeTruthy();

    expect(onAck).not.toHaveBeenCalled();
    expect(onBatchAck).not.toHaveBeenCalled();
  });
});
