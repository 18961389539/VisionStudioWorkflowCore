import { useRef, useState } from 'react';
import type { message } from 'antd';
import type { UploadFile } from 'antd/es/upload/interface';
import type {
  MediaBulkResult, MediaCollectionDescriptor, MediaIntegrityReport, MediaItemDescriptor,
  MediaLibraryStatus, MediaLinkedSourceDescriptor
} from '../types';
import { apiFetch, NO_TIMEOUT, RequestToken } from '../apiClient';
import { formatProblemForToast, responseProblem } from '../apiErrors';
import { apiUrl, media } from '../endpoints';
import { useI18n } from '../i18n/provider';
import type { CameraMediaTabProps } from './CameraMediaTab';

type MessageApi = ReturnType<typeof message.useMessage>[0];

const MEDIA_IMPORT_BATCH_FILES = 200;
const MEDIA_IMPORT_BATCH_BYTES = 512 * 1024 * 1024;

// 走统一错误链路（2026-12-02）：此前只取 detail/error 原文，既没有业务码也没有关联号，
// 现场报障时无法定位；data.error 是对象时还会渲染成 [object Object]。
// 定义在 hook 内是为了拿到当前语言，调用点签名保持不变。

type MediaFilterOverrides = {
  collection?: string;
  label?: string;
  search?: string;
  minWidth?: number;
  maxWidth?: number;
  modifiedAfter?: string;
  modifiedBefore?: string;
};

export type CameraMediaLibrary = Omit<CameraMediaTabProps, 'busy' | 'onCopyMessage' | 'applyMediaAsFileCameraSource'>;

/** 「媒体库」标签页的数据/操作集合：状态、轮询刷新、批量管理与服务端目录浏览。 */
export function useCameraMediaLibrary(options: { messageApi: MessageApi; setBusy: (busy?: string) => void }): CameraMediaLibrary {
  const { messageApi, setBusy } = options;
  const { t, lang } = useI18n();
  const readMediaError = (response: Response, fallback: string) =>
    responseProblem(response, fallback).then((problem) => formatProblemForToast(problem, lang));
  const [mediaStatus, setMediaStatus] = useState<MediaLibraryStatus>();
  const [collections, setCollections] = useState<MediaCollectionDescriptor[]>([]);
  const [mediaItems, setMediaItems] = useState<MediaItemDescriptor[]>([]);
  const [mediaTotal, setMediaTotal] = useState(0);
  const [mediaPage, setMediaPage] = useState(1);
  const [mediaPageSize, setMediaPageSize] = useState(20);
  const [mediaCollection, setMediaCollection] = useState<string>();
  const [mediaLabel, setMediaLabel] = useState<string>();
  const [mediaSearch, setMediaSearch] = useState('');
  const [mediaMinWidth, setMediaMinWidth] = useState<number>();
  const [mediaMaxWidth, setMediaMaxWidth] = useState<number>();
  const [mediaModifiedAfter, setMediaModifiedAfter] = useState('');
  const [mediaModifiedBefore, setMediaModifiedBefore] = useState('');
  const [selectedMedia, setSelectedMedia] = useState<MediaItemDescriptor>();
  const [uploadFiles, setUploadFiles] = useState<UploadFile[]>([]);
  const [linkedSources, setLinkedSources] = useState<MediaLinkedSourceDescriptor[]>([]);
  const [linkedDirectoryName, setLinkedDirectoryName] = useState('');
  const [linkedDirectoryPath, setLinkedDirectoryPath] = useState('');
  const [mediaLoading, setMediaLoading] = useState(false);
  const [browsingLinkedName, setBrowsingLinkedName] = useState<string>();
  const [linkedItems, setLinkedItems] = useState<MediaItemDescriptor[]>([]);
  const [linkedItemsTotal, setLinkedItemsTotal] = useState(0);
  const [linkedItemsPage, setLinkedItemsPage] = useState(1);
  const [linkedItemsPageSize, setLinkedItemsPageSize] = useState(20);
  const [linkedItemsSearch, setLinkedItemsSearch] = useState('');
  const [linkedItemsLoading, setLinkedItemsLoading] = useState(false);
  const [selectedLinkedItem, setSelectedLinkedItem] = useState<MediaItemDescriptor>();
  const [mediaImportProgress, setMediaImportProgress] = useState<{ completed: number; total: number; batch: number; totalBatches: number }>();
  const [mediaIntegrity, setMediaIntegrity] = useState<MediaIntegrityReport>();
  const [uploadCollection, setUploadCollection] = useState('offline');
  const [uploadLabel, setUploadLabel] = useState('Unlabeled');
  const [newCollection, setNewCollection] = useState('');
  const mediaRefreshGeneration = useRef(0);
  const mediaRefreshToken = useRef<RequestToken | null>(null);
  const linkedRefreshGeneration = useRef(0);
  const linkedRefreshToken = useRef<RequestToken | null>(null);

  const refreshMedia = async (quiet = false, page = mediaPage, pageSize = mediaPageSize, overrides?: MediaFilterOverrides) => {
    const generation = ++mediaRefreshGeneration.current;
    mediaRefreshToken.current?.cancel();
    const token = new RequestToken();
    mediaRefreshToken.current = token;
    setMediaLoading(true);
    try {
      const collection = overrides && 'collection' in overrides ? overrides.collection : mediaCollection;
      const label = overrides && 'label' in overrides ? overrides.label : mediaLabel;
      const search = overrides && 'search' in overrides ? (overrides.search ?? '') : mediaSearch;
      const minWidth = overrides && 'minWidth' in overrides ? overrides.minWidth : mediaMinWidth;
      const maxWidth = overrides && 'maxWidth' in overrides ? overrides.maxWidth : mediaMaxWidth;
      const modifiedAfter = overrides && 'modifiedAfter' in overrides ? (overrides.modifiedAfter ?? '') : mediaModifiedAfter;
      const modifiedBefore = overrides && 'modifiedBefore' in overrides ? (overrides.modifiedBefore ?? '') : mediaModifiedBefore;

      const query = new URLSearchParams();
      if (collection) query.set('collection', collection);
      if (label) query.set('label', label);
      if (search.trim()) query.set('search', search.trim());
      if (minWidth) query.set('minWidth', String(minWidth));
      if (maxWidth) query.set('maxWidth', String(maxWidth));
      if (modifiedAfter) query.set('modifiedAfter', new Date(`${modifiedAfter}T00:00:00`).toISOString());
      if (modifiedBefore) query.set('modifiedBefore', new Date(`${modifiedBefore}T23:59:59.999`).toISOString());
      query.set('skip', String(Math.max(0, page - 1) * pageSize));
      query.set('take', String(pageSize));

      const [statusResponse, collectionsResponse, itemsResponse, linkedSourcesResponse] = await Promise.all([
        apiFetch(media.status, { signal: token.signal }),
        apiFetch(media.collections, { signal: token.signal }),
        apiFetch(media.itemsQuery(query.toString()), { signal: token.signal }),
        apiFetch(media.linkedSources, { signal: token.signal }).catch(() => undefined)
      ]);
      if (generation !== mediaRefreshGeneration.current || token.signal.aborted) return;
      if (!statusResponse.ok || !collectionsResponse.ok || !itemsResponse.ok) {
        // 分开报是哪个接口挂了：压成一句"媒体库不可用"时，现场无法判断该查存储还是查索引。
        const [failed, scope] = !statusResponse.ok ? [statusResponse, 'status']
          : !collectionsResponse.ok ? [collectionsResponse, 'collections'] : [itemsResponse, 'items'];
        throw new Error(`${await readMediaError(failed, t('cameraMedia.unavailable'))} [${scope}]`);
      }

      const [nextStatus, nextCollections, items]: [MediaLibraryStatus, MediaCollectionDescriptor[], MediaItemDescriptor[]] = await Promise.all([
        statusResponse.json(),
        collectionsResponse.json(),
        itemsResponse.json()
      ]);
      const nextLinkedSources: MediaLinkedSourceDescriptor[] = linkedSourcesResponse?.ok
        ? await linkedSourcesResponse.json()
        : [];
      if (generation !== mediaRefreshGeneration.current || token.signal.aborted) return;

      setMediaStatus(nextStatus);
      setCollections(nextCollections);
      setLinkedSources(nextLinkedSources);
      if (browsingLinkedName && !nextLinkedSources.some((item) => item.name === browsingLinkedName)) {
        setBrowsingLinkedName(undefined);
        setLinkedItems([]);
        setLinkedItemsTotal(0);
        setSelectedLinkedItem(undefined);
      }

      const rawTotal = itemsResponse.headers.get('X-Total-Count');
      const parsedTotal = rawTotal === null ? Number.NaN : Number(rawTotal);
      const total = Number.isFinite(parsedTotal) ? parsedTotal : items.length;
      const lastPage = Math.max(1, Math.ceil(total / pageSize));
      if (page > lastPage) {
        // 删除当前页最后一项后页码可能越界：收到总数后回退到最后一页重新取。
        setMediaPage(lastPage);
        await refreshMedia(quiet, lastPage, pageSize, overrides);
        return;
      }
      setMediaTotal(total);
      setMediaItems(items);
      if (selectedMedia) {
        const refreshedSelected = items.find((x) => x.relativePath === selectedMedia.relativePath);
        setSelectedMedia(refreshedSelected);
      }
    } catch (error) {
      if (generation !== mediaRefreshGeneration.current || token.signal.aborted) return;
      if (!quiet) messageApi.error(error instanceof Error ? error.message : t('cameraMedia.unavailable'));
    } finally {
      if (generation === mediaRefreshGeneration.current) setMediaLoading(false);
    }
  };

  const resetMediaFilters = () => {
    setMediaSearch('');
    setMediaCollection(undefined);
    setMediaLabel(undefined);
    setMediaMinWidth(undefined);
    setMediaMaxWidth(undefined);
    setMediaModifiedAfter('');
    setMediaModifiedBefore('');
    setMediaPage(1);
    void refreshMedia(false, 1, mediaPageSize, {
      collection: undefined,
      label: undefined,
      search: '',
      minWidth: undefined,
      maxWidth: undefined,
      modifiedAfter: '',
      modifiedBefore: ''
    });
  };

  const browseLinkedSource = async (
    name: string,
    page = 1,
    pageSize = linkedItemsPageSize,
    search = linkedItemsSearch
  ) => {
    const generation = ++linkedRefreshGeneration.current;
    linkedRefreshToken.current?.cancel();
    const token = new RequestToken();
    linkedRefreshToken.current = token;
    setBrowsingLinkedName(name);
    setLinkedItemsLoading(true);
    try {
      const query = new URLSearchParams({
        name,
        skip: String(Math.max(0, page - 1) * pageSize),
        take: String(pageSize)
      });
      if (search.trim()) query.set('search', search.trim());
      const response = await apiFetch(media.linkedSourceItems(query.toString()), { signal: token.signal });
      if (generation !== linkedRefreshGeneration.current || token.signal.aborted) return;
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.browseFailed')));
      const items: MediaItemDescriptor[] = await response.json();
      if (generation !== linkedRefreshGeneration.current || token.signal.aborted) return;
      const rawTotal = response.headers.get('X-Total-Count');
      const parsedTotal = rawTotal === null ? Number.NaN : Number(rawTotal);
      setLinkedItemsTotal(Number.isFinite(parsedTotal) ? parsedTotal : items.length);
      setLinkedItems(items);
      setLinkedItemsPage(page);
      setLinkedItemsPageSize(pageSize);
      setSelectedLinkedItem((prev) => (prev && items.some((x) => x.relativePath === prev.relativePath) ? prev : items[0]));
    } catch (error) {
      if (generation !== linkedRefreshGeneration.current || token.signal.aborted) return;
      messageApi.error(error instanceof Error ? error.message : t('cameraMedia.browseFailed'));
    } finally {
      if (generation === linkedRefreshGeneration.current) setLinkedItemsLoading(false);
    }
  };

  const createCollection = async () => {
    if (!newCollection.trim()) return;
    setBusy('create-collection');
    try {
      const response = await apiFetch(apiUrl('media/collections'), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name: newCollection.trim() }) });
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.createCollectionFailed')));
      setUploadCollection(newCollection.trim()); setNewCollection(''); await refreshMedia(true); messageApi.success(t('cameraMedia.collectionCreated'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : t('cameraMedia.createCollectionFailed')); }
    finally { setBusy(undefined); }
  };

  const importMedia = async (selectedDirectoryFiles?: File[]) => {
    const nativeFiles = selectedDirectoryFiles
      ?? uploadFiles
        .map((item) => item.originFileObj as File | undefined)
        .filter((file): file is File => file !== undefined);
    if (!uploadCollection.trim() || nativeFiles.length === 0) return;
    setBusy('media-import');
    const batches: File[][] = [];
    let currentBatch: File[] = [];
    let currentBytes = 0;
    for (const file of nativeFiles) {
      if (currentBatch.length > 0
        && (currentBatch.length >= MEDIA_IMPORT_BATCH_FILES || currentBytes + file.size > MEDIA_IMPORT_BATCH_BYTES)) {
        batches.push(currentBatch);
        currentBatch = [];
        currentBytes = 0;
      }
      currentBatch.push(file);
      currentBytes += file.size;
    }
    if (currentBatch.length) batches.push(currentBatch);
    let completed = 0;
    try {
      for (let index = 0; index < batches.length; index++) {
        setMediaImportProgress({ completed, total: nativeFiles.length, batch: index + 1, totalBatches: batches.length });
        const body = new FormData();
        body.append('collection', uploadCollection.trim());
        body.append('label', uploadLabel);
        for (const file of batches[index]) {
          body.append('files', file, file.name);
          body.append('relativePaths', file.webkitRelativePath || file.name);
        }
        // 批次时长由文件大小与磁盘速度决定（单批可达数百 MB），不能套默认 60s 写期限。
        const response = await apiFetch(media.import, { method: 'POST', body, timeoutMs: NO_TIMEOUT });
        if (!response.ok) throw new Error(await readMediaError(response, `Media batch ${index + 1} failed`));
        const imported: MediaItemDescriptor[] = await response.json();
        completed += imported.length;
      }
      setUploadFiles([]);
      setMediaCollection(uploadCollection.trim());
      setMediaPage(1);
      await refreshMedia(true, 1, mediaPageSize);
      messageApi.success(t('cameraMedia.importDone', { count: completed, batches: batches.length }));
      return true;
    } catch (error) {
      await refreshMedia(true, 1, mediaPageSize);
      messageApi.error(t('cameraMedia.importPartial', { completed, total: nativeFiles.length, error: error instanceof Error ? error.message : t('cameraMedia.importFailed') }));
      return false;
    }
    finally {
      setBusy(undefined);
      setMediaImportProgress(undefined);
    }
  };

  const linkDirectory = async () => {
    if (!linkedDirectoryName.trim() || !linkedDirectoryPath.trim()) return;
    setBusy('media-link');
    try {
      const response = await apiFetch(media.linkedSources, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ name: linkedDirectoryName.trim(), path: linkedDirectoryPath.trim() }),
        // 登记后服务端可能立即扫描目录，耗时随文件数增长。
        timeoutMs: NO_TIMEOUT
      });
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.linkFailed')));
      const saved: MediaLinkedSourceDescriptor = await response.json();
      setLinkedDirectoryName('');
      setLinkedDirectoryPath('');
      await refreshMedia(true);
      messageApi.success(t('cameraMedia.linkDone', { name: saved.name }));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : t('cameraMedia.linkFailed'));
    } finally { setBusy(undefined); }
  };

  const unlinkDirectory = async (name: string) => {
    setBusy(`media-unlink:${name}`);
    try {
      const response = await apiFetch(media.linkedSourceByName(name), { method: 'DELETE' });
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.unlinkFailed')));
      if (browsingLinkedName === name) {
        setBrowsingLinkedName(undefined);
        setLinkedItems([]);
        setLinkedItemsTotal(0);
        setSelectedLinkedItem(undefined);
      }
      await refreshMedia(true);
      messageApi.success(t('cameraMedia.unlinkDone'));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : t('cameraMedia.unlinkFailed'));
    } finally { setBusy(undefined); }
  };

  const bulkUpdateMedia = async (
    paths: string[],
    action: 'delete' | 'move' | 'relabel' | 'rename',
    options: { targetCollection?: string; targetLabel?: string; targetName?: string }) => {
    if (paths.length === 0) return undefined;
    setBusy('media-bulk');
    try {
      const response = await apiFetch(media.bulk, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ action, paths, ...options }),
        // 批量删除/移动是逐文件磁盘操作，几百张图就可能超过默认写期限。
        timeoutMs: NO_TIMEOUT
      });
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.bulkFailed')));
      const result: MediaBulkResult = await response.json();
      await refreshMedia(true);
      if (action === 'rename' && result.items.length === 1) setSelectedMedia(result.items[0] as MediaItemDescriptor);
      if (result.failures.length)
        messageApi.warning(t('cameraMedia.bulkPartial', { succeeded: result.succeeded, failed: result.failures.length, error: String(result.failures[0]?.error ?? '') }));
      else
        messageApi.success(action === 'rename' ? t('cameraMedia.renamed') : t('cameraMedia.bulkUpdated', { count: result.succeeded }));
      return result;
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : t('cameraMedia.bulkFailed'));
      return undefined;
    } finally { setBusy(undefined); }
  };

  const activeMediaCollection = () => mediaCollection ?? uploadCollection;

  const downloadMediaManifest = async () => {
    const collection = activeMediaCollection();
    if (!collection.trim()) return;
    setBusy('media-manifest');
    try {
      const response = await apiFetch(media.manifest(collection));
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.manifestFailed')));
      const manifest = await response.json();
      const blob = new Blob([JSON.stringify(manifest, null, 2)], { type: 'application/json' });
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement('a');
      anchor.href = url;
      anchor.download = `${collection}.media-manifest.json`;
      anchor.click();
      URL.revokeObjectURL(url);
      messageApi.success(t('cameraMedia.manifestGenerated', { count: manifest.files?.length ?? 0 }));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : t('cameraMedia.manifestFailed'));
    } finally { setBusy(undefined); }
  };

  const verifyMediaManifest = async (file: File) => {
    const collection = activeMediaCollection();
    if (!collection.trim()) return;
    setBusy('media-manifest-verify');
    try {
      const manifest = JSON.parse(await file.text());
      const response = await apiFetch(media.verifyManifest(collection), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(manifest),
        // 清单校验要逐个文件比哈希，耗时随清单长度增长。
        timeoutMs: NO_TIMEOUT
      });
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.verifyFailed')));
      const result = await response.json();
      if (result.valid) messageApi.success(t('cameraMedia.verifyPassed', { count: result.checked }));
      else messageApi.warning(t('cameraMedia.verifyIssues', { count: result.issues.length }));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : t('cameraMedia.verifyFailed'));
    } finally { setBusy(undefined); }
  };

  const scanMediaIntegrity = async () => {
    setBusy('media-integrity');
    try {
      const response = await apiFetch(media.integrity);
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.integrityFailed')));
      const report: MediaIntegrityReport = await response.json();
      setMediaIntegrity(report);
      messageApi.info(t('cameraMedia.integrityDone', { files: report.fileCount, issues: report.issues.length }));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : t('cameraMedia.integrityFailed'));
    } finally { setBusy(undefined); }
  };

  const repairMediaIndex = async () => {
    setBusy('media-maintenance');
    try {
      const response = await apiFetch(media.maintenance, { method: 'POST', timeoutMs: NO_TIMEOUT });
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.repairFailed')));
      const result = await response.json();
      setMediaIntegrity(result.report);
      await refreshMedia(true);
      messageApi.success(t('cameraMedia.repaired', { count: result.removedThumbnails }));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : t('cameraMedia.repairFailed'));
    } finally { setBusy(undefined); }
  };

  const deleteMedia = async (item: MediaItemDescriptor) => {
    setBusy(`delete:${item.relativePath}`);
    try {
      const response = await apiFetch(media.itemByPath(item.relativePath), { method: 'DELETE' });
      if (!response.ok) throw new Error(await readMediaError(response, t('cameraMedia.deleteFailed')));
      if (selectedMedia?.relativePath === item.relativePath) setSelectedMedia(undefined);
      await refreshMedia(true); messageApi.success(t('cameraMedia.deleted'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : t('cameraMedia.deleteFailed')); }
    finally { setBusy(undefined); }
  };

  return {
    mediaLoading,
    mediaStatus,
    newCollection,
    setNewCollection,
    createCollection,
    uploadCollection,
    setUploadCollection,
    collections,
    uploadLabel,
    setUploadLabel,
    uploadFiles,
    setUploadFiles,
    importMedia,
    importProgress: mediaImportProgress,
    linkedSources,
    linkedDirectoryName,
    setLinkedDirectoryName,
    linkedDirectoryPath,
    setLinkedDirectoryPath,
    linkDirectory,
    unlinkDirectory,
    browsingLinkedName,
    setBrowsingLinkedName,
    linkedItems,
    linkedItemsTotal,
    linkedItemsPage,
    linkedItemsPageSize,
    linkedItemsSearch,
    setLinkedItemsSearch,
    linkedItemsLoading,
    selectedLinkedItem,
    setSelectedLinkedItem,
    browseLinkedSource,
    bulkUpdateMedia,
    mediaIntegrity,
    downloadManifest: downloadMediaManifest,
    verifyManifest: verifyMediaManifest,
    scanIntegrity: scanMediaIntegrity,
    repairIndex: repairMediaIndex,
    mediaSearch,
    setMediaSearch,
    mediaMinWidth,
    setMediaMinWidth,
    mediaMaxWidth,
    setMediaMaxWidth,
    mediaModifiedAfter,
    setMediaModifiedAfter,
    mediaModifiedBefore,
    setMediaModifiedBefore,
    deleteMedia,
    mediaCollection,
    setMediaCollection,
    mediaLabel,
    setMediaLabel,
    mediaItems,
    mediaPage,
    setMediaPage,
    mediaPageSize,
    setMediaPageSize,
    mediaTotal,
    refreshMedia,
    resetMediaFilters,
    setSelectedMedia,
    selectedMedia
  };
}
