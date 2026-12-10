import '@testing-library/jest-dom/vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RecipeDeliveryInbox, RecipeRolloutDialog } from '../components/ProductionRecipeRollouts';
import type { ContractDto, JobDescriptor } from '../domain/types';

/**
 * 配方分批下发与工位收件箱（2026-12-01）。
 * 该模块此前接近 0% 覆盖，但它负责"下发哪一版配方、哪些工位待重试、
 * 工位回执如何展示、本地版本发布门禁"等高风险动作，必须锁住失败与边界路径。
 */

const json = (body: unknown, status = 200, headers: Record<string, string> = {}) => new Response(JSON.stringify(body), {
  status,
  headers: { 'Content-Type': 'application/json', ...headers }
});

const job = (id: string, name: string, publishedVersion: number | null, hash = 'hash-2'): JobDescriptor => ({
  id, name, description: '', createdAt: '2026-11-01T00:00:00Z', updatedAt: '2026-11-30T00:00:00Z',
  latestVersion: 3, publishedVersion, publishedDependencyManifestHash: null,
  versions: [
    { version: 1, workflowHash: 'hash-1', createdAt: '2026-11-01T00:00:00Z', note: '', published: false, bindingCount: 0 },
    { version: 2, workflowHash: hash, createdAt: '2026-11-02T00:00:00Z', note: '', published: publishedVersion === 2, bindingCount: 0 }
  ],
  publicationHistory: []
} as unknown as JobDescriptor);

type Station = ContractDto<'ProductionStationOverview'>;
const station = (id: string, name: string, enabled = true, connection = 'Online'): Station => ({
  id, name, operatorUrl: `/?station=${id}`, connection, lastCheckedAt: null, lastSeenAt: null,
  status: null, target: null, versionCheck: 'NotConfigured', recipeDeliveryEnabled: enabled, productionControlEnabled: false
} as unknown as Station);

type Batch = ContractDto<'RecipeRolloutBatch'>;
const batch: Batch = {
  id: 'batch-1', jobId: 'job-1', jobName: '配方 A', sourceVersion: 2, workflowHash: 'hash-2',
  createdAt: '2026-11-30T01:00:00Z',
  stations: [
    { stationId: 's1', stationName: '工位 1', outcome: 'Received', localVersion: 2, detail: null },
    { stationId: 's2', stationName: '工位 2', outcome: 'Rejected', localVersion: null, detail: 'receipt_mismatch' },
    { stationId: 's3', stationName: '工位 3', outcome: 'Unconfirmed', localVersion: null, detail: 'timeout' }
  ]
} as unknown as Batch;

type Receipt = ContractDto<'RecipeDeliveryReceipt'>;
const receipt = (overrides: Partial<Receipt> = {}): Receipt => ({
  id: 'rd-1', stationId: 's1', jobId: 'job-1', jobName: '配方 A', sourceVersion: 2,
  workflowHash: 'hash-2', localVersion: 2, requiresValidation: false, publishedVersion: 1,
  jobUpdatedAt: '2026-11-30T00:00:00Z', receivedAt: '2026-11-30T00:10:00Z', ...overrides
} as Receipt);

type Handler = (url: string, init?: RequestInit) => Promise<Response> | undefined;

function stubFetch(handler: Handler) {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const custom = handler(url, init);
    if (custom) return custom;
    if (url === '/api/jobs') return json([job('job-1', '配方 A', 2), job('job-2', '配方 B', null)]);
    if (url === '/api/production/recipe-rollouts') return json([]);
    if (url === '/api/production/recipe-deliveries') return json([]);
    return json([]);
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

const posts = (fetchMock: ReturnType<typeof vi.fn>, url: string) =>
  fetchMock.mock.calls.filter(([input, init]) => String(input) === url && init?.method === 'POST');

async function chooseRecipe(label: string) {
  fireEvent.mouseDown(screen.getByRole('combobox', { name: '来源配方' }));
  const option = await screen.findByText(label);
  fireEvent.click(option);
}

beforeEach(() => {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* jsdom 无布局 */ }
    disconnect() { /* jsdom 无布局 */ }
  });
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

describe('配方分批下发对话框', () => {
  it('选择已发布配方与工位后提交批次，并回调完成与刷新记录', async () => {
    const onCompleted = vi.fn();
    const onClose = vi.fn();
    const fetchMock = stubFetch((url, init) => {
      if (url === '/api/production/recipe-rollouts' && init?.method === 'POST')
        return Promise.resolve(json(batch));
      return undefined;
    });
    render(<RecipeRolloutDialog stations={[station('s1', '工位 1'), station('s2', '工位 2')]} onCompleted={onCompleted} onClose={onClose} />);

    expect(await screen.findByText('批次记录')).toBeInTheDocument();
    await chooseRecipe('配方 A · V2');
    expect(await screen.findByText(/流程指纹 hash-2/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole('checkbox', { name: '工位 1' }));
    fireEvent.click(screen.getByRole('checkbox', { name: '工位 2' }));
    expect(screen.getByText('本批工位（2 / 8）')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: '下发本批' }));

    await waitFor(() => expect(posts(fetchMock, '/api/production/recipe-rollouts')).toHaveLength(1));
    const body = JSON.parse(String(posts(fetchMock, '/api/production/recipe-rollouts')[0][1]?.body));
    expect(body).toEqual({ jobId: 'job-1', sourceVersion: 2, workflowHash: 'hash-2', stationIds: ['s1', 's2'] });
    await waitFor(() => expect(onCompleted).toHaveBeenCalledTimes(1));
    expect(await screen.findByText('批次结果已记录')).toBeInTheDocument();
  });

  it('没有开通配方接收的工位时给出说明且下发按钮不可用', async () => {
    stubFetch(() => undefined);
    render(<RecipeRolloutDialog stations={[station('s1', '工位 1', false)]} onCompleted={vi.fn()} onClose={vi.fn()} />);
    expect(await screen.findByText('当前没有开通配方接收的工位。')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: '下发本批' })).toBeDisabled();
  });

  it('历史记录按回执状态展示标签、失败原因，并可重选待处理工位', async () => {
    stubFetch((url) => url === '/api/production/recipe-rollouts' ? Promise.resolve(json([batch])) : undefined);
    render(<RecipeRolloutDialog stations={[station('s1', '工位 1'), station('s2', '工位 2'), station('s3', '工位 3')]} onCompleted={vi.fn()} onClose={vi.fn()} />);

    expect(await screen.findByText('已接收 · 本地 V2')).toBeInTheDocument();
    expect(screen.getByText('工位拒绝')).toBeInTheDocument();
    expect(screen.getByText('未确认')).toBeInTheDocument();
    expect(screen.getByText('回执与下发版本不符')).toBeInTheDocument();
    expect(screen.getByText('等待工位响应超时')).toBeInTheDocument();

    const retry = screen.getByRole('button', { name: '重选待处理工位' });
    expect(retry).toBeEnabled();
    fireEvent.click(retry);
    expect(await screen.findByText('已重选上批待处理工位，请核对后下发')).toBeInTheDocument();
    expect(screen.getByRole('checkbox', { name: '工位 2' })).toBeChecked();
    expect(screen.getByRole('checkbox', { name: '工位 3' })).toBeChecked();

    fireEvent.click(screen.getByRole('button', { name: '退出重试' }));
    expect(screen.queryByText('已重选上批待处理工位，请核对后下发')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: '下发本批' })).toBeDisabled();
  });

  it('重试后来源发布版本发生变化时给出告警并禁止再次下发', async () => {
    let jobsResponse = [job('job-1', '配方 A', 2)];
    stubFetch((url) => {
      if (url === '/api/jobs') return Promise.resolve(json(jobsResponse));
      if (url === '/api/production/recipe-rollouts') return Promise.resolve(json([batch]));
      return undefined;
    });
    render(<RecipeRolloutDialog stations={[station('s1', '工位 1'), station('s2', '工位 2'), station('s3', '工位 3')]} onCompleted={vi.fn()} onClose={vi.fn()} />);

    fireEvent.click(await screen.findByRole('button', { name: '重选待处理工位' }));
    expect(await screen.findByText('已重选上批待处理工位，请核对后下发')).toBeInTheDocument();

    jobsResponse = [job('job-1', '配方 A', 3)];
    fireEvent.click(screen.getByRole('button', { name: '刷新来源' }));
    expect(await screen.findByText('来源已发布版本变化，请重新选择配方')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: '下发本批' })).toBeDisabled();
  });

  it('下发记录响应无效时把读取失败原因显示在对话框内', async () => {
    stubFetch((url) => url === '/api/production/recipe-rollouts'
      ? Promise.resolve(json({ stations: 'invalid' }))
      : undefined);
    render(<RecipeRolloutDialog stations={[station('s1', '工位 1')]} onCompleted={vi.fn()} onClose={vi.fn()} />);
    expect(await screen.findByText('下发记录响应无效')).toBeInTheDocument();
  });

  it('来源配方读取失败时显示错误且禁止下发', async () => {
    stubFetch((url) => url === '/api/jobs'
      ? Promise.resolve(json({ detail: '配方服务不可用' }, 503))
      : undefined);
    render(<RecipeRolloutDialog stations={[station('s1', '工位 1')]} onCompleted={vi.fn()} onClose={vi.fn()} />);
    expect(await screen.findByText(/配方服务不可用/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: '下发本批' })).toBeDisabled();
  });

  it('没有已发布版本时不提供可下发配方', async () => {
    stubFetch((url) => url === '/api/jobs'
      ? Promise.resolve(json([job('job-2', '配方 B', null)]))
      : undefined);
    render(<RecipeRolloutDialog stations={[station('s1', '工位 1')]} onCompleted={vi.fn()} onClose={vi.fn()} />);
    await screen.findByText('批次记录');
    expect(screen.getByRole('button', { name: '下发本批' })).toBeDisabled();
    expect(screen.queryByText('配方 B · V—')).not.toBeInTheDocument();
  });
});

describe('工位配方收件箱', () => {
  it('非空收件箱展示版本对照与待发布入口', async () => {
    stubFetch((url) => url === '/api/production/recipe-deliveries'
      ? Promise.resolve(json([
        receipt(),
        receipt({ id: 'rd-2', jobName: '配方 B', publishedVersion: null, localVersion: 1 })
      ]))
      : undefined);
    render(<RecipeDeliveryInbox onPublished={vi.fn()} />);

    expect(await screen.findByText('工位配方收件箱')).toBeInTheDocument();
    expect(screen.getByText('配方 A · job-1')).toBeInTheDocument();
    expect(screen.getByText('V2 / V2')).toBeInTheDocument();
    fireEvent.click(screen.getAllByRole('button', { name: '核对并发布' })[0]);
    expect(await screen.findByText('核对工位配方')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: '发布本地版本' })).toBeEnabled();
  });

  it('空收件箱在开发仿真下展示仿真回执', async () => {
    stubFetch(() => undefined);
    render(<RecipeDeliveryInbox onPublished={vi.fn()} />);
    expect(await screen.findByText('开发仿真收件箱')).toBeInTheDocument();
    expect(screen.getAllByText('仿真待发布').length).toBeGreaterThan(0);
  });

  it('发布本地版本成功后回调并刷新收件箱', async () => {
    const onPublished = vi.fn();
    const fetchMock = stubFetch((url, init) => {
      if (url === '/api/production/recipe-deliveries') return Promise.resolve(json([receipt()]));
      if (url.endsWith('/publish') && init?.method === 'POST')
        return Promise.resolve(json({ id: 'job-1', publishedVersion: 2 }));
      return undefined;
    });
    render(<RecipeDeliveryInbox onPublished={onPublished} />);

    fireEvent.click(await screen.findByRole('button', { name: '核对并发布' }));
    fireEvent.click(await screen.findByRole('button', { name: '发布本地版本' }));

    await waitFor(() => expect(onPublished).toHaveBeenCalledTimes(1));
    const publish = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/publish'));
    expect(publish![0]).toBe('/api/production/recipe-deliveries/rd-1/publish');
    expect(JSON.parse(String(publish![1]?.body))).toEqual({ expectedUpdatedAt: '2026-11-30T00:00:00Z', acknowledgeMaturityNodes: false });
  });

  it('发布回执与本地版本不一致时提示结果未确认且不回调', async () => {
    const onPublished = vi.fn();
    stubFetch((url, init) => {
      if (url === '/api/production/recipe-deliveries') return Promise.resolve(json([receipt({ requiresValidation: true })]));
      if (url.endsWith('/publish') && init?.method === 'POST')
        return Promise.resolve(json({ id: 'job-1', publishedVersion: 99 }));
      return undefined;
    });
    render(<RecipeDeliveryInbox onPublished={onPublished} />);

    fireEvent.click(await screen.findByRole('button', { name: '核对并发布' }));
    expect(await screen.findByText(/此版本须在站点通过数据集验证/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: '发布本地版本' }));

    expect(await screen.findByText(/发布回执与本地版本不符/)).toBeInTheDocument();
    expect(onPublished).not.toHaveBeenCalled();
  });

  it('未成熟节点门禁列出节点并在勾选确认后才允许再次发布', async () => {
    const onPublished = vi.fn();
    const calls: unknown[] = [];
    stubFetch((url, init) => {
      if (url === '/api/production/recipe-deliveries') return Promise.resolve(json([receipt()]));
      if (url.endsWith('/publish') && init?.method === 'POST') {
        calls.push(JSON.parse(String(init.body)));
        if (calls.length === 1)
          return Promise.resolve(json({
            code: 'NODE_MATURITY_ACK_REQUIRED',
            message: '该版本包含未成熟节点',
            findings: [{ nodeId: 'n1', nodeType: 'inference.obb', nodeName: 'OBB 检测', maturity: 'Experimental', reason: '无模型包可跑端到端' }]
          }, 409));
        return Promise.resolve(json({ id: 'job-1', publishedVersion: 2 }));
      }
      return undefined;
    });
    render(<RecipeDeliveryInbox onPublished={onPublished} />);

    fireEvent.click(await screen.findByRole('button', { name: '核对并发布' }));
    const confirm = await screen.findByRole('button', { name: '发布本地版本' });
    fireEvent.click(confirm);
    expect(await screen.findByText('请核对预览或实验节点')).toBeInTheDocument();
    expect(screen.getByText('inference.obb · 无模型包可跑端到端')).toBeInTheDocument();
    expect(confirm).toBeDisabled();

    fireEvent.click(screen.getByRole('checkbox', { name: '我已核对这些节点' }));
    expect(confirm).toBeEnabled();
    fireEvent.click(confirm);
    await waitFor(() => expect(onPublished).toHaveBeenCalledTimes(1));
    expect(calls).toHaveLength(2);
    expect(calls[1]).toMatchObject({ acknowledgeMaturityNodes: true });
  });

  it('普通冲突展示后端原因且保持对话框、不触发发布回调', async () => {
    const onPublished = vi.fn();
    stubFetch((url, init) => {
      if (url === '/api/production/recipe-deliveries') return Promise.resolve(json([receipt()]));
      if (url.endsWith('/publish') && init?.method === 'POST')
        return Promise.resolve(json({ detail: '发布条件已变化', code: 'revision_mismatch', correlationId: 'trace-1' }, 409));
      return undefined;
    });
    render(<RecipeDeliveryInbox onPublished={onPublished} />);

    fireEvent.click(await screen.findByRole('button', { name: '核对并发布' }));
    fireEvent.click(screen.getByRole('button', { name: '发布本地版本' }));
    expect(await screen.findByText(/发布条件已变化.*revision_mismatch.*trace-1/)).toBeInTheDocument();
    expect(screen.getByText('核对工位配方')).toBeInTheDocument();
    expect(onPublished).not.toHaveBeenCalled();
  });
});
