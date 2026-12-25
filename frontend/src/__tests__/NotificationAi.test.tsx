import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AlarmPanel } from '../pages/production/AlarmPanel';
import type { OperatorConsoleSnapshot } from '../pages/production/productionConsole';

const json = (data: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers({ 'Content-Type': 'application/json' }),
  json: async () => data
}) as Response;

const baseSnapshot = {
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

beforeEach(() => {
  localStorage.clear();
  vi.stubGlobal('matchMedia', () => ({
    matches: false, media: '', onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  }));
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('Notification AI UI', () => {
  it('opens read-only notification draft modal, switches channels/formats, and copies draft without auto-sending', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });

    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input) === '/api/ai/notifications/summarize') {
        const body = JSON.parse(String(init?.body ?? '{}')) as { channelKind?: string };
        const channel = body.channelKind ?? 'webhook';
        return json({
          summaryId: `ntf-sum-${channel}`,
          rawAlarmCount: 6,
          uniqueCodeCount: 2,
          highestSeverity: 'Error',
          title: `[VisionStudio 告警聚合摘要] 错误(Error) | 近 30 分钟 6 条聚合为 2 类 (${channel})`,
          markdownMessage: `### [${channel}] Markdown 告警摘要\n- **CAM_DISCONNECT**：4 次`,
          plainTextMessage: `[${channel}] 纯文本告警摘要\n1. CAM_DISCONNECT x4`,
          keyActions: ['优先排查最高等级告警 [CAM_DISCONNECT]'],
          providerId: 'local-rules',
          modelVersion: 'notification-summary-v1',
          aiUsed: false,
          auditTraceId: 'ai-ntf-trace-1',
          createdAt: '2026-12-25T07:00:00Z'
        });
      }
      return json({});
    });
    vi.stubGlobal('fetch', fetchMock);

    const onAck = vi.fn();
    const onBatchAck = vi.fn();

    render(<AlarmPanel snapshot={baseSnapshot} onAck={onAck} onBatchAck={onBatchAck} />);

    fireEvent.click(screen.getByRole('button', { name: 'AI 推送摘要' }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(
      '/api/ai/notifications/summarize',
      expect.objectContaining({
        method: 'POST',
        body: JSON.stringify({
          windowMinutes: 30,
          maxAlarms: 200,
          activeOnly: true,
          channelKind: 'webhook'
        })
      })
    ));

    expect(await screen.findByText('原始 6 条')).toBeTruthy();
    expect(screen.getByText('聚合 2 类')).toBeTruthy();
    expect(screen.getByText('Webhook')).toBeTruthy();
    expect(screen.getByText('钉钉 (DingTalk)')).toBeTruthy();
    expect(screen.getByText('企业微信 (WeCom)')).toBeTruthy();
    expect(screen.getByText('邮件 (Email)')).toBeTruthy();

    const draftArea = screen.getByLabelText('AI 推送消息草稿') as HTMLTextAreaElement;
    expect(draftArea.value).toContain('[webhook] Markdown 告警摘要');

    fireEvent.click(screen.getByText('企业微信 (WeCom)'));
    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(
      '/api/ai/notifications/summarize',
      expect.objectContaining({
        method: 'POST',
        body: JSON.stringify({
          windowMinutes: 30,
          maxAlarms: 200,
          activeOnly: true,
          channelKind: 'wecom'
        })
      })
    ));

    await waitFor(() => {
      expect((screen.getByLabelText('AI 推送消息草稿') as HTMLTextAreaElement).value).toContain('[wecom] Markdown 告警摘要');
    });

    fireEvent.click(screen.getByText('纯文本'));
    expect((screen.getByLabelText('AI 推送消息草稿') as HTMLTextAreaElement).value).toContain('[wecom] 纯文本告警摘要');

    fireEvent.click(screen.getByRole('button', { name: '一键复制' }));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith('[wecom] 纯文本告警摘要\n1. CAM_DISCONNECT x4'));
    expect(await screen.findByRole('button', { name: '已复制' })).toBeTruthy();

    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(onAck).not.toHaveBeenCalled();
    expect(onBatchAck).not.toHaveBeenCalled();
  });

  it('shows error alert when notification summary request fails', async () => {
    const fetchMock = vi.fn(async () => json({ detail: 'AI service unavailable' }, 503));
    vi.stubGlobal('fetch', fetchMock);

    render(<AlarmPanel snapshot={baseSnapshot} />);
    fireEvent.click(screen.getByRole('button', { name: 'AI 推送摘要' }));

    expect(await screen.findByText(/AI service unavailable|AI 告警通知摘要生成失败/)).toBeTruthy();
  });
});
