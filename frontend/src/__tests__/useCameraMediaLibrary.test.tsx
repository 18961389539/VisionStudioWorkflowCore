import '@testing-library/jest-dom/vitest';
import { act, renderHook } from '@testing-library/react';
import type { UploadFile } from 'antd/es/upload/interface';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useCameraMediaLibrary } from '../components/useCameraMediaLibrary';
import type { MediaItemDescriptor } from '../domain/types';

/**
 * 「媒体库」标签页的数据层（2026-12-01）。
 * CameraPanel 已把这块状态机拆到 useCameraMediaLibrary：分页越界回退、静默刷新、
 * 批量导入分批、只读目录浏览与清单/完整性维护都在这里。此前只有组件级冒烟，
 * 失败路径和"刷新后选中项/浏览目录如何收敛"没有护栏。
 */

const json = (body: unknown, headers: Record<string, string> = {}) => new Response(JSON.stringify(body), {
  status: 200,
  headers: { 'Content-Type': 'application/json', ...headers }
});
const errorJson = (body: unknown, status = 500) => new Response(JSON.stringify(body), {
  status,
  headers: { 'Content-Type': 'application/json' }
});

const item = (relativePath: string, extra: Partial<MediaItemDescriptor> = {}): MediaItemDescriptor => ({
  relativePath,
  source: `media://${relativePath}`,
  collection: 'offline',
  label: 'OK',
  name: relativePath.split('/').at(-1) ?? relativePath,
  extension: '.png',
  bytes: 128,
  modifiedAt: '2026-11-30T00:00:00Z',
  width: 640,
  height: 480,
  ...extra
});

const status = {
  root: 'D:/media', collectionCount: 1, itemCount: 42, ngItemCount: 0,
  totalBytes: 1024, maxImportBytes: 512 * 1024 * 1024, maxLibraryBytes: 10 * 1024 * 1024 * 1024,
  allowedExtensions: ['.png']
};
const collection = {
  name: 'offline', source: 'media://offline', itemCount: 42, ngItemCount: 0,
  totalBytes: 1024, lastModifiedAt: '2026-11-30T00:00:00Z'
};

type FetchHandler = (url: string, init?: RequestInit) => Promise<Response> | Response | undefined;

function setup(handler: FetchHandler = () => undefined) {
  const messageApi = { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() };
  const setBusy = vi.fn();
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const custom = handler(url, init);
    if (custom) return custom;
    if (url === '/api/media/status') return json(status);
    if (url === '/api/media/collections') return json([collection]);
    if (url.startsWith('/api/media/items')) return json([item('offline/OK/frame.png')], { 'X-Total-Count': '1' });
    if (url === '/api/media/linked-sources') return json([]);
    return json([]);
  });
  vi.stubGlobal('fetch', fetchMock);
  const messageApiStub = messageApi as unknown as Parameters<typeof useCameraMediaLibrary>[0]['messageApi'];
  const view = renderHook(() => useCameraMediaLibrary({ messageApi: messageApiStub, setBusy }));
  return { ...view, messageApi, setBusy, fetchMock };
}

const calls = (fetchMock: ReturnType<typeof vi.fn>, prefix: string) =>
  fetchMock.mock.calls.map(([input]) => String(input)).filter((url) => url.startsWith(prefix));

beforeEach(() => {
  Object.defineProperty(URL, 'createObjectURL', { value: vi.fn(() => 'blob:mock'), configurable: true });
  Object.defineProperty(URL, 'revokeObjectURL', { value: vi.fn(), configurable: true });
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
});
afterEach(() => { vi.unstubAllGlobals(); vi.restoreAllMocks(); });

describe('媒体库刷新与分页', () => {
  it('首次刷新返回状态、集合与分页总数，并带上服务端分页参数', async () => {
    const { result, fetchMock } = setup();
    await act(async () => { await result.current.refreshMedia(false, 1, 20); });

    expect(result.current.mediaStatus?.itemCount).toBe(42);
    expect(result.current.collections).toHaveLength(1);
    expect(result.current.mediaItems).toHaveLength(1);
    expect(result.current.mediaTotal).toBe(1);
    expect(result.current.mediaLoading).toBe(false);
    const itemsUrl = calls(fetchMock, '/api/media/items')[0];
    expect(itemsUrl).toContain('skip=0');
    expect(itemsUrl).toContain('take=20');
  });

  it('筛选条件写入查询串（搜索、宽度与修改时间区间）', async () => {
    const { result, fetchMock } = setup();
    await act(async () => {
      result.current.setMediaSearch(' frame ');
      result.current.setMediaMinWidth(640);
      result.current.setMediaMaxWidth(1920);
      result.current.setMediaModifiedAfter('2026-11-01');
      result.current.setMediaModifiedBefore('2026-11-30');
    });
    await act(async () => { await result.current.refreshMedia(false, 1, 20); });

    const url = calls(fetchMock, '/api/media/items')[0];
    expect(url).toContain('search=frame');
    expect(url).toContain('minWidth=640');
    expect(url).toContain('maxWidth=1920');
    expect(url).toContain('modifiedAfter=' + encodeURIComponent(new Date('2026-11-01T00:00:00').toISOString()));
    expect(url).toContain('modifiedBefore=' + encodeURIComponent(new Date('2026-11-30T23:59:59.999').toISOString()));
  });

  it('删除当前页最后一项导致页码越界时回退到最后一页重新读取', async () => {
    const { result, fetchMock } = setup((url) => url.startsWith('/api/media/items')
      ? json([item('offline/OK/last.png')], { 'X-Total-Count': '5' })
      : undefined);
    await act(async () => { await result.current.refreshMedia(false, 3, 20); });

    const urls = calls(fetchMock, '/api/media/items');
    expect(urls.some((url) => url.includes('skip=40'))).toBe(true);
    expect(urls.some((url) => url.includes('skip=0'))).toBe(true);
    expect(result.current.mediaPage).toBe(1);
    expect(result.current.mediaTotal).toBe(5);
  });

  it('接口失败在非静默刷新时报错，静默刷新只结束加载态', async () => {
    const { result, messageApi } = setup((url) => url === '/api/media/status' ? errorJson({}, 503) : undefined);
    await act(async () => { await result.current.refreshMedia(false, 1, 20); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('媒体库接口不可用'));
    expect(result.current.mediaLoading).toBe(false);

    messageApi.error.mockClear();
    await act(async () => { await result.current.refreshMedia(true, 1, 20); });
    expect(messageApi.error).not.toHaveBeenCalled();
    expect(result.current.mediaLoading).toBe(false);
  });

  it('刷新后选中媒体同步为最新记录，记录消失时清空选择', async () => {
    let rows = [item('offline/OK/frame.png', { label: 'OK' })];
    const { result } = setup((url) => url.startsWith('/api/media/items')
      ? json(rows, { 'X-Total-Count': String(rows.length) })
      : undefined);
    await act(async () => { await result.current.refreshMedia(false, 1, 20); });
    await act(async () => { result.current.setSelectedMedia(rows[0]); });

    rows = [item('offline/OK/frame.png', { label: 'NG' })];
    await act(async () => { await result.current.refreshMedia(false, 1, 20); });
    expect(result.current.selectedMedia?.label).toBe('NG');

    rows = [];
    await act(async () => { await result.current.refreshMedia(false, 1, 20); });
    expect(result.current.selectedMedia).toBeUndefined();
  });

  it('重置筛选清空全部条件并回到第一页重新读取', async () => {
    const { result, fetchMock } = setup();
    await act(async () => {
      result.current.setMediaSearch('frame');
      result.current.setMediaCollection('offline');
      result.current.setMediaLabel('OK');
      result.current.setMediaMinWidth(640);
      result.current.setMediaPage(3);
    });
    fetchMock.mockClear();
    await act(async () => { result.current.resetMediaFilters?.(); });

    expect(result.current.mediaSearch).toBe('');
    expect(result.current.mediaCollection).toBeUndefined();
    expect(result.current.mediaLabel).toBeUndefined();
    expect(result.current.mediaMinWidth).toBeUndefined();
    expect(result.current.mediaPage).toBe(1);
    const url = calls(fetchMock, '/api/media/items')[0];
    expect(url).not.toContain('search=');
    expect(url).toContain('skip=0');
  });
});

describe('服务端只读目录浏览', () => {
  it('读取目录图片、保留搜索条件并默认选中第一项', async () => {
    const first = item('shots/a.png', { source: 'linked://shots/a.png' });
    const second = item('shots/b.png', { source: 'linked://shots/b.png' });
    const { result, fetchMock } = setup((url) => url.startsWith('/api/media/linked-sources/items')
      ? json([first, second], { 'X-Total-Count': '2' })
      : undefined);

    await act(async () => { result.current.setLinkedItemsSearch?.('a'); });
    await act(async () => { await result.current.browseLinkedSource?.('shots', 1, 20, 'a'); });

    expect(result.current.browsingLinkedName).toBe('shots');
    expect(result.current.linkedItems).toHaveLength(2);
    expect(result.current.linkedItemsTotal).toBe(2);
    expect(result.current.selectedLinkedItem?.relativePath).toBe('shots/a.png');
    expect(result.current.linkedItemsLoading).toBe(false);
    expect(calls(fetchMock, '/api/media/linked-sources/items')[0]).toContain('search=a');
  });

  it('目录读取失败时显示后端给出的原因', async () => {
    const { result, messageApi } = setup((url) => url.startsWith('/api/media/linked-sources/items')
      ? errorJson({ detail: '目录不存在' }, 404)
      : undefined);
    await act(async () => { await result.current.browseLinkedSource?.('missing'); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('目录不存在'));
    expect(result.current.linkedItemsLoading).toBe(false);
  });

  it('刷新时已关联目录消失则清空浏览状态', async () => {
    let linked = [{ name: 'shots', path: 'D:/shots', itemCount: 1, totalBytes: 10, lastModifiedAt: '2026-11-30T00:00:00Z' }];
    const { result } = setup((url) => url === '/api/media/linked-sources' ? json(linked) : undefined);
    await act(async () => { await result.current.browseLinkedSource?.('shots'); });
    expect(result.current.browsingLinkedName).toBe('shots');

    linked = [];
    await act(async () => { await result.current.refreshMedia(false, 1, 20); });
    expect(result.current.browsingLinkedName).toBeUndefined();
    expect(result.current.linkedItems).toEqual([]);
    expect(result.current.selectedLinkedItem).toBeUndefined();
  });
});

describe('集合、导入与目录关联', () => {
  it('创建集合：空名称不发请求，成功后切为上传集合并清空输入', async () => {
    const { result, fetchMock, messageApi, setBusy } = setup((url, init) => url === '/api/media/collections' && init?.method === 'POST'
      ? json({})
      : undefined);
    await act(async () => { await result.current.createCollection(); });
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false);

    await act(async () => { result.current.setNewCollection(' NG '); });
    await act(async () => { await result.current.createCollection(); });
    const post = fetchMock.mock.calls.find(([url]) => String(url) === '/api/media/collections');
    expect(JSON.parse(String(post![1]?.body))).toEqual({ name: 'NG' });
    expect(result.current.uploadCollection).toBe('NG');
    expect(result.current.newCollection).toBe('');
    expect(messageApi.success).toHaveBeenCalledWith('媒体集合已创建');
    expect(setBusy).toHaveBeenCalledWith('create-collection');
    expect(setBusy).toHaveBeenLastCalledWith(undefined);
  });

  it('创建集合失败时显示后端原因', async () => {
    const { result, messageApi } = setup((url) => url === '/api/media/collections'
      ? errorJson({ detail: '集合已存在' }, 409)
      : undefined);
    await act(async () => { result.current.setNewCollection('NG'); });
    await act(async () => { await result.current.createCollection(); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('集合已存在'));
  });

  it('批量导入按 200 个文件分批并汇总成功数量', async () => {
    const { result, fetchMock, messageApi } = setup((url, init) => url === '/api/media/import' && init?.method === 'POST'
      ? json([item('offline/OK/new.png')])
      : undefined);
    const files = Array.from({ length: 401 }, (_, index) =>
      new File([String(index)], `image-${index}.png`, { type: 'image/png' }));
    await act(async () => {
      result.current.setUploadCollection('offline');
      result.current.setUploadFiles(files.map((file) => ({ uid: file.name, name: file.name, originFileObj: file })) as unknown as UploadFile[]);
    });

    let outcome: boolean | undefined;
    await act(async () => { outcome = await result.current.importMedia(); });

    const posts = fetchMock.mock.calls.filter(([url]) => String(url) === '/api/media/import');
    expect(posts).toHaveLength(3);
    const body = posts[0]?.[1]?.body;
    expect(body).toBeInstanceOf(FormData);
    expect((body as FormData).getAll('files')).toHaveLength(200);
    expect(outcome).toBe(true);
    expect(result.current.uploadFiles).toEqual([]);
    expect(messageApi.success).toHaveBeenCalledWith('已导入 3 张图像（3 个批次）');
  });

  it('批量导入中途失败时报告已完成数量并刷新列表', async () => {
    let batch = 0;
    const { result, fetchMock, messageApi } = setup((url, init) => {
      if (url !== '/api/media/import' || init?.method !== 'POST') return undefined;
      batch += 1;
      return batch === 2 ? errorJson({ detail: '磁盘已满' }, 500) : json([item('offline/OK/new.png')]);
    });
    const files = Array.from({ length: 250 }, (_, index) =>
      new File([String(index)], `image-${index}.png`, { type: 'image/png' }));
    await act(async () => {
      result.current.setUploadCollection('offline');
      result.current.setUploadFiles(files.map((file) => ({ uid: file.name, name: file.name, originFileObj: file })) as unknown as UploadFile[]);
    });

    let outcome: boolean | undefined;
    await act(async () => { outcome = await result.current.importMedia(); });

    expect(outcome).toBe(false);
    expect(fetchMock.mock.calls.filter(([url]) => String(url) === '/api/media/import')).toHaveLength(2);
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('1/250 已导入：磁盘已满'));
  });

  it('关联服务端目录：空值不提交，成功后清空输入并提示', async () => {
    const { result, fetchMock, messageApi } = setup((url, init) => url === '/api/media/linked-sources' && init?.method === 'POST'
      ? json({ name: 'shots', path: 'D:/shots', itemCount: 0, totalBytes: 0, lastModifiedAt: '2026-11-30T00:00:00Z' })
      : undefined);
    await act(async () => { await result.current.linkDirectory(); });
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false);

    await act(async () => {
      result.current.setLinkedDirectoryName(' shots ');
      result.current.setLinkedDirectoryPath(' D:/shots ');
    });
    await act(async () => { await result.current.linkDirectory(); });
    const post = fetchMock.mock.calls.find(([url]) => String(url) === '/api/media/linked-sources');
    expect(JSON.parse(String(post![1]?.body))).toEqual({ name: 'shots', path: 'D:/shots' });
    expect(result.current.linkedDirectoryName).toBe('');
    expect(result.current.linkedDirectoryPath).toBe('');
    expect(messageApi.success).toHaveBeenCalledWith('服务端目录「shots」已保存为只读引用');
  });

  it('关联目录失败时显示后端原因', async () => {
    const { result, messageApi } = setup((url, init) => url === '/api/media/linked-sources' && init?.method === 'POST'
      ? errorJson({ error: '路径不可访问' }, 400)
      : undefined);
    await act(async () => {
      result.current.setLinkedDirectoryName('shots');
      result.current.setLinkedDirectoryPath('Z:/missing');
    });
    await act(async () => { await result.current.linkDirectory(); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('路径不可访问'));
  });

  it('移除当前正在浏览的目录引用时清空浏览状态；失败显示原因', async () => {
    let failing = false;
    const { result, fetchMock, messageApi } = setup((url, init) => {
      if (!url.startsWith('/api/media/linked-sources?name=') || init?.method !== 'DELETE') return undefined;
      return failing ? errorJson({ detail: '引用仍被占用' }, 409) : json({});
    });
    await act(async () => { await result.current.browseLinkedSource?.('shots'); });
    expect(result.current.browsingLinkedName).toBe('shots');

    await act(async () => { await result.current.unlinkDirectory('shots'); });
    expect(result.current.browsingLinkedName).toBeUndefined();
    expect(result.current.linkedItems).toEqual([]);
    expect(messageApi.success).toHaveBeenCalledWith('只读目录引用已移除，原文件未删除');

    failing = true;
    await act(async () => { await result.current.unlinkDirectory('shots'); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('引用仍被占用'));
    expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'DELETE')).toHaveLength(2);
  });
});

describe('批量更新与媒体维护', () => {
  it('批量更新：空路径不提交，重命名单项会同步选中记录', async () => {
    const renamed = item('offline/OK/renamed.png');
    const { result, fetchMock, messageApi } = setup((url) => url === '/api/media/bulk'
      ? json({ succeeded: 1, items: [renamed], failures: [] })
      : undefined);
    await act(async () => { expect(await result.current.bulkUpdateMedia([], 'delete', {})).toBeUndefined(); });
    expect(fetchMock.mock.calls.some(([url]) => String(url) === '/api/media/bulk')).toBe(false);

    await act(async () => {
      await result.current.bulkUpdateMedia(['offline/OK/old.png'], 'rename', { targetName: 'renamed.png' });
    });
    expect(result.current.selectedMedia?.relativePath).toBe('offline/OK/renamed.png');
    expect(messageApi.success).toHaveBeenCalledWith('文件已重命名');
  });

  it('批量更新存在失败项时给出警告计数', async () => {
    const { result, messageApi } = setup((url) => url === '/api/media/bulk'
      ? json({ succeeded: 2, items: [], failures: [{ path: 'x.png', error: '权限不足' }] })
      : undefined);
    await act(async () => { await result.current.bulkUpdateMedia(['a', 'b', 'x'], 'relabel', { targetLabel: 'NG' }); });
    expect(messageApi.warning).toHaveBeenCalledWith('2 项成功，1 项失败：权限不足');
  });

  it('批量更新接口失败时显示后端原因', async () => {
    const { result, messageApi } = setup((url) => url === '/api/media/bulk'
      ? errorJson({ detail: '批量操作被拒绝' }, 400)
      : undefined);
    await act(async () => { await result.current.bulkUpdateMedia(['a'], 'delete', {}); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('批量操作被拒绝'));
  });

  it('生成媒体清单：没有集合时不发请求，成功时触发下载并提示项数', async () => {
    const { result, fetchMock, messageApi } = setup((url) => url.startsWith('/api/media/manifest?')
      ? json({ files: [{ path: 'a' }, { path: 'b' }] })
      : undefined);
    await act(async () => { result.current.setUploadCollection(''); });
    await act(async () => { await result.current.downloadManifest(); });
    expect(fetchMock.mock.calls.some(([url]) => String(url).startsWith('/api/media/manifest'))).toBe(false);

    await act(async () => { result.current.setUploadCollection('offline'); });
    await act(async () => { await result.current.downloadManifest(); });
    expect(URL.createObjectURL).toHaveBeenCalled();
    expect(HTMLAnchorElement.prototype.click).toHaveBeenCalled();
    expect(messageApi.success).toHaveBeenCalledWith('已生成 2 项媒体清单');
  });

  it('生成媒体清单失败时显示原因', async () => {
    const { result, messageApi } = setup((url) => url.startsWith('/api/media/manifest?')
      ? errorJson({ detail: '清单生成失败' }, 500)
      : undefined);
    await act(async () => { await result.current.downloadManifest(); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('清单生成失败'));
  });

  it('校验媒体清单：通过提示项数，发现问题给出警告，非法文件报错', async () => {
    let verifyBody: unknown;
    const { result, messageApi } = setup((url, init) => {
      if (!url.startsWith('/api/media/manifest/verify?')) return undefined;
      verifyBody = JSON.parse(String(init?.body));
      return json({ valid: true, checked: 3, issues: [] });
    });
    const manifest = new File([JSON.stringify({ files: ['a', 'b', 'c'] })], 'manifest.json', { type: 'application/json' });
    await act(async () => { await result.current.verifyManifest(manifest); });
    expect(verifyBody).toEqual({ files: ['a', 'b', 'c'] });
    expect(messageApi.success).toHaveBeenCalledWith('媒体清单校验通过（3 项）');

    messageApi.success.mockClear();
    vi.stubGlobal('fetch', vi.fn(async () => json({ valid: false, checked: 3, issues: [{ path: 'a' }, { path: 'b' }] })));
    await act(async () => { await result.current.verifyManifest(new File(['{}'], 'm.json')); });
    expect(messageApi.warning).toHaveBeenCalledWith('媒体清单发现 2 个问题');

    await act(async () => { await result.current.verifyManifest(new File(['not-json'], 'broken.json')); });
    expect(messageApi.error).toHaveBeenCalled();
  });

  it('完整性扫描写入报告并提示计数，失败显示原因', async () => {
    const report = { scannedAt: '2026-11-30T00:00:00Z', fileCount: 9, indexedCount: 8, duplicateGroups: 1, issues: [{ path: 'x', kind: 'missing', detail: null }] };
    let failing = false;
    const { result, messageApi } = setup((url) => {
      if (url !== '/api/media/integrity') return undefined;
      return failing ? errorJson({ detail: '扫描失败' }, 500) : json(report);
    });
    await act(async () => { await result.current.scanIntegrity(); });
    expect(result.current.mediaIntegrity?.fileCount).toBe(9);
    expect(messageApi.info).toHaveBeenCalledWith('媒体完整性扫描完成：9 项，1 个问题');

    failing = true;
    await act(async () => { await result.current.scanIntegrity(); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('扫描失败'));
  });

  it('索引修复写入报告、刷新列表并提示清理的缩略图数量', async () => {
    const report = { scannedAt: '2026-11-30T00:00:00Z', fileCount: 9, indexedCount: 9, duplicateGroups: 0, issues: [] };
    let failing = false;
    const { result, messageApi, fetchMock } = setup((url, init) => {
      if (url !== '/api/media/maintenance' || init?.method !== 'POST') return undefined;
      return failing ? errorJson({ detail: '索引修复失败' }, 500) : json({ report, removedThumbnails: 4 });
    });
    const itemsBefore = fetchMock.mock.calls.length;
    await act(async () => { await result.current.repairIndex(); });
    expect(result.current.mediaIntegrity?.indexedCount).toBe(9);
    expect(messageApi.success).toHaveBeenCalledWith('索引已修复，清理缩略图 4 个');
    expect(fetchMock.mock.calls.length).toBeGreaterThan(itemsBefore);

    failing = true;
    await act(async () => { await result.current.repairIndex(); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('索引修复失败'));
  });

  it('删除媒体：删除选中项时清空选择并刷新；失败显示原因', async () => {
    let failing = false;
    const selected = item('offline/OK/frame.png');
    const { result, messageApi, fetchMock } = setup((url, init) => {
      if (url.startsWith('/api/media/items?path=') && init?.method === 'DELETE')
        return failing ? errorJson({ detail: '文件被占用' }, 409) : json({});
      // 删除后列表不再包含该记录，刷新时应把选中项清空。
      if (url.startsWith('/api/media/items')) return json([], { 'X-Total-Count': '0' });
      return undefined;
    });
    await act(async () => { result.current.setSelectedMedia(selected); });
    await act(async () => { await result.current.deleteMedia(selected); });
    expect(result.current.selectedMedia).toBeUndefined();
    expect(messageApi.success).toHaveBeenCalledWith('媒体项已删除');
    expect(fetchMock.mock.calls.some(([url, init]) => String(url).startsWith('/api/media/items?path=') && init?.method === 'DELETE')).toBe(true);

    failing = true;
    await act(async () => { await result.current.deleteMedia(selected); });
    expect(messageApi.error).toHaveBeenCalledWith(expect.stringContaining('文件被占用'));
  });
});
