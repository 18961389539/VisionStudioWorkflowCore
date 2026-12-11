import { useEffect, useRef, useState } from 'react';
import {
  Alert, Button, Collapse, Input, InputNumber, Modal, Popconfirm, Progress,
  Segmented, Select, Space, Table, Tag, Typography, Upload
} from 'antd';
import type { UploadFile } from 'antd/es/upload/interface';
import type { InputHTMLAttributes } from 'react';
import type {
  MediaCollectionDescriptor, MediaItemDescriptor, MediaLibraryStatus,
  MediaLinkedSourceDescriptor, MediaIntegrityReport
} from '../domain/types';
import { useI18n } from '../i18n/provider';
import { media } from '../services/endpoints';
import { formatBytes, labelColor, labelText } from './cameraPanelShared';

const MEDIA_IMPORT_MAX_BATCH_FILES = 200;

export type CameraMediaTabProps = {
  busy?: string;
  mediaLoading?: boolean;
  mediaStatus?: MediaLibraryStatus;
  newCollection: string;
  setNewCollection: (value: string) => void;
  createCollection: () => void | Promise<void>;
  uploadCollection: string;
  setUploadCollection: (value: string) => void;
  collections: MediaCollectionDescriptor[];
  uploadLabel: string;
  setUploadLabel: (value: string) => void;
  uploadFiles: UploadFile[];
  setUploadFiles: (updater: UploadFile[] | ((list: UploadFile[]) => UploadFile[])) => void;
  importMedia: (files?: File[]) => boolean | undefined | Promise<boolean | undefined>;
  importProgress?: { completed: number; total: number; batch: number; totalBatches: number };
  linkedSources: MediaLinkedSourceDescriptor[];
  linkedDirectoryName: string;
  setLinkedDirectoryName: (value: string) => void;
  linkedDirectoryPath: string;
  setLinkedDirectoryPath: (value: string) => void;
  linkDirectory: () => void | Promise<void>;
  unlinkDirectory: (name: string) => void | Promise<void>;
  browsingLinkedName?: string;
  setBrowsingLinkedName?: (name?: string) => void;
  linkedItems?: MediaItemDescriptor[];
  linkedItemsTotal?: number;
  linkedItemsPage?: number;
  linkedItemsPageSize?: number;
  linkedItemsSearch?: string;
  setLinkedItemsSearch?: (value: string) => void;
  linkedItemsLoading?: boolean;
  selectedLinkedItem?: MediaItemDescriptor;
  setSelectedLinkedItem?: (item?: MediaItemDescriptor) => void;
  browseLinkedSource?: (name: string, page?: number, pageSize?: number, search?: string) => void | Promise<void>;
  bulkUpdateMedia: (
    paths: string[],
    action: 'delete' | 'move' | 'relabel' | 'rename',
    options: { targetCollection?: string; targetLabel?: string; targetName?: string }
  ) => Promise<{ succeeded: number; failures: unknown[] } | undefined>;
  mediaIntegrity?: MediaIntegrityReport;
  downloadManifest: () => void | Promise<void>;
  verifyManifest: (file: File) => void | Promise<void>;
  scanIntegrity: () => void | Promise<void>;
  repairIndex: () => void | Promise<void>;
  mediaSearch: string;
  setMediaSearch: (value: string) => void;
  mediaMinWidth?: number;
  setMediaMinWidth: (value?: number) => void;
  mediaMaxWidth?: number;
  setMediaMaxWidth: (value?: number) => void;
  mediaModifiedAfter: string;
  setMediaModifiedAfter: (value: string) => void;
  mediaModifiedBefore: string;
  setMediaModifiedBefore: (value: string) => void;
  deleteMedia: (item: MediaItemDescriptor) => void | Promise<void>;
  mediaCollection?: string;
  setMediaCollection: (value?: string) => void;
  mediaLabel?: string;
  setMediaLabel: (value?: string) => void;
  mediaItems: MediaItemDescriptor[];
  mediaPage: number;
  setMediaPage: (value: number) => void;
  mediaPageSize: number;
  setMediaPageSize: (value: number) => void;
  mediaTotal: number;
  refreshMedia: (quiet: boolean, page: number, pageSize: number) => void | Promise<void>;
  resetMediaFilters?: () => void;
  setSelectedMedia: (item?: MediaItemDescriptor) => void;
  selectedMedia?: MediaItemDescriptor;
  onCopyMessage?: (text: string) => void;
  /** 「用作文件相机来源」：把所选媒体的 media:// 引用写进文件相机注册表单。 */
  applyMediaAsFileCameraSource: (source: string) => void;
};

/** 「媒体库」标签页：集合快捷栏、筛选检索、批量管理、高清预览与服务端目录在线浏览。 */
export default function CameraMediaTab(props: CameraMediaTabProps) {
  const {
    busy, mediaLoading = false, mediaStatus, newCollection, setNewCollection, createCollection,
    uploadCollection, setUploadCollection, collections, uploadLabel, setUploadLabel, uploadFiles,
    setUploadFiles, importMedia, importProgress, linkedSources,
    linkedDirectoryName, setLinkedDirectoryName, linkedDirectoryPath, setLinkedDirectoryPath,
    linkDirectory, unlinkDirectory,
    browsingLinkedName, setBrowsingLinkedName, linkedItems = [], linkedItemsTotal = 0,
    linkedItemsPage = 1, linkedItemsPageSize = 20, linkedItemsSearch = '', setLinkedItemsSearch,
    linkedItemsLoading = false, selectedLinkedItem, setSelectedLinkedItem, browseLinkedSource,
    bulkUpdateMedia, mediaIntegrity,
    downloadManifest, verifyManifest, scanIntegrity, repairIndex,
    mediaSearch, setMediaSearch, mediaMinWidth, setMediaMinWidth, mediaMaxWidth, setMediaMaxWidth,
    mediaModifiedAfter, setMediaModifiedAfter, mediaModifiedBefore, setMediaModifiedBefore,
    deleteMedia, mediaCollection, setMediaCollection, mediaLabel, setMediaLabel,
    mediaItems, mediaPage, setMediaPage, mediaPageSize, setMediaPageSize, mediaTotal, refreshMedia,
    resetMediaFilters, setSelectedMedia, selectedMedia, onCopyMessage, applyMediaAsFileCameraSource,
  } = props;
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const directoryInputRef = useRef<HTMLInputElement>(null);
  const manifestInputRef = useRef<HTMLInputElement>(null);
  const directoryFilesRef = useRef<File[]>([]);
  const [selectionNotice, setSelectionNotice] = useState<string>();
  const [directoryFileCount, setDirectoryFileCount] = useState(0);
  const [selectedMediaPaths, setSelectedMediaPaths] = useState<string[]>([]);
  const [bulkLabel, setBulkLabel] = useState('Unlabeled');
  const [bulkCollection, setBulkCollection] = useState<string>();
  const [previewFallback, setPreviewFallback] = useState(false);
  const [lightboxOpen, setLightboxOpen] = useState(false);
  const [lightboxMode, setLightboxMode] = useState<'fit' | 'actual'>('fit');
  const [renaming, setRenaming] = useState(false);
  const [renameText, setRenameText] = useState('');
  const [linkedPreviewFallback, setLinkedPreviewFallback] = useState(false);
  const maxBatchFiles = MEDIA_IMPORT_MAX_BATCH_FILES;
  const maxImportBytes = mediaStatus?.maxImportBytes ?? 100 * 1024 * 1024;
  const directoryAttributes = {
    directory: '',
    webkitdirectory: ''
  } as InputHTMLAttributes<HTMLInputElement>;

  const chooseDirectory = (files: FileList | null) => {
    const candidates = Array.from(files ?? []);
    const images = candidates.filter((file) => /\.(bmp|png|jpe?g|tiff?)$/i.test(file.name));
    const unique = new Set<string>();
    const accepted: File[] = [];
    let duplicates = 0;
    let oversized = 0;
    for (const file of images) {
      const key = `${file.webkitRelativePath ?? ''}:${file.name}:${file.lastModified}:${file.size}`;
      if (unique.has(key)) { duplicates++; continue; }
      if (file.size <= 0 || file.size > maxImportBytes) { oversized++; continue; }
      unique.add(key);
      accepted.push(file);
    }
    directoryFilesRef.current = accepted;
    setDirectoryFileCount(accepted.length);
    setUploadFiles([]);
    const ignored = candidates.length - images.length;
    const notices = [
      accepted.length ? text(`已选择 ${accepted.length} 张图片，将分 ${Math.ceil(accepted.length / maxBatchFiles)} 批上传`, `Selected ${accepted.length} images, uploading in ${Math.ceil(accepted.length / maxBatchFiles)} batches`) : text('没有可加入的新图片', 'No new images to add'),
      ignored ? text(`忽略 ${ignored} 个非图片文件`, `Ignored ${ignored} non-image files`) : '',
      duplicates ? text(`忽略 ${duplicates} 张重复图片`, `Ignored ${duplicates} duplicate images`) : '',
      oversized ? text(`${oversized} 张超过单图大小限制`, `${oversized} exceed the per-image size limit`) : ''
    ].filter(Boolean);
    setSelectionNotice(notices.join(text('；', '; ')) + text('。', '.'));
    if (directoryInputRef.current) directoryInputRef.current.value = '';
  };

  const chooseFiles = (fileList: UploadFile[]) => {
    directoryFilesRef.current = [];
    setDirectoryFileCount(0);
    setSelectionNotice(undefined);
    setUploadFiles(fileList.slice(-maxBatchFiles));
  };

  const runImport = async () => {
    const directoryFiles = directoryFilesRef.current;
    const ok = await importMedia(directoryFiles.length ? directoryFiles : undefined);
    if (ok && directoryFiles.length) {
      directoryFilesRef.current = [];
      setDirectoryFileCount(0);
      setSelectionNotice(undefined);
    }
  };

  const pendingImportCount = directoryFileCount || uploadFiles.length;

  useEffect(() => {
    const visible = new Set(mediaItems.map((item) => item.relativePath));
    setSelectedMediaPaths((current) => current.filter((path) => visible.has(path)));
  }, [mediaItems]);

  useEffect(() => {
    setPreviewFallback(false);
    setRenaming(false);
    setRenameText(selectedMedia?.name ?? '');
  }, [selectedMedia?.relativePath, selectedMedia?.name]);

  useEffect(() => {
    setLinkedPreviewFallback(false);
  }, [browsingLinkedName, selectedLinkedItem?.relativePath]);

  const runBulk = async (
    action: 'delete' | 'move' | 'relabel',
    options: { targetCollection?: string; targetLabel?: string }) => {
    const result = await bulkUpdateMedia(selectedMediaPaths, action, options);
    if (result && result.failures.length === 0) setSelectedMediaPaths([]);
  };

  const copyText = async (value: string, successMessage: string) => {
    try {
      await navigator.clipboard?.writeText(value);
      onCopyMessage?.(successMessage);
    } catch {
      onCopyMessage?.(text(`已就绪：${value}`, `Ready: ${value}`));
    }
  };

  const hasFilters = Boolean(
    mediaSearch.trim() || mediaCollection || mediaLabel
    || mediaMinWidth !== undefined || mediaMaxWidth !== undefined
    || mediaModifiedAfter || mediaModifiedBefore
  );

  const selectedPreviewSrc = selectedMedia
    ? (previewFallback ? media.thumbnail(selectedMedia.relativePath) : media.preview(selectedMedia.relativePath))
    : undefined;

  const linkedPreviewSrc = browsingLinkedName && selectedLinkedItem
    ? (linkedPreviewFallback
      ? media.linkedSourceThumbnail(browsingLinkedName, selectedLinkedItem.relativePath)
      : media.linkedSourcePreview(browsingLinkedName, selectedLinkedItem.relativePath))
    : undefined;

  const triggerQuery = () => {
    setMediaPage(1);
    void refreshMedia(false, 1, mediaPageSize);
  };

  const selectCollectionChip = (name?: string) => {
    setMediaCollection(name);
    if (name) setUploadCollection(name);
  };

  return (
    <>
      <div className="media-header-bar">
        <Typography.Title level={5} style={{ margin: 0 }}>{text('媒体库', 'Media library')}</Typography.Title>
        <Space wrap>
          <Tag color="blue">{mediaStatus?.collectionCount ?? collections.length} {text('个集合', 'collections')}</Tag>
          <Tag>{mediaStatus?.itemCount ?? 0} {text('张图像', 'images')}</Tag>
          <Tag color="red">{mediaStatus?.ngItemCount ?? 0} {text('个 NG', 'NG items')}</Tag>
          <Tag>{formatBytes(mediaStatus?.totalBytes ?? 0)} / {formatBytes(mediaStatus?.maxLibraryBytes ?? 0)}</Tag>
        </Space>
      </div>

      {/* 集合快捷导航栏：一键筛选集合，并同步默认上传目标集合 */}
      <div className="media-collection-bar" role="navigation" aria-label={text('集合快捷筛选', 'Collection quick filter')}>
        <Button
          size="small"
          type={!mediaCollection ? 'primary' : 'default'}
          onClick={() => selectCollectionChip(undefined)}
        >
          {text('全部', 'All')} ({mediaStatus?.itemCount ?? mediaTotal})
        </Button>
        {collections.map((col) => (
          <Button
            key={col.name}
            size="small"
            type={mediaCollection === col.name ? 'primary' : 'default'}
            onClick={() => selectCollectionChip(col.name)}
          >
            <span>{col.name}</span>
            <span className="media-collection-count">{col.itemCount}</span>
            {col.ngItemCount > 0 && <Tag color="red" style={{ marginInlineStart: 4, marginInlineEnd: 0 }}>NG {col.ngItemCount}</Tag>}
          </Button>
        ))}
      </div>

      {/* 筛选栏 */}
      <div className="media-filter-row">
        <Input
          aria-label={text('搜索媒体文件名', 'Search media file names')}
          allowClear
          placeholder={text('搜索文件名或路径', 'Search file name or path')}
          value={mediaSearch}
          onChange={(event) => setMediaSearch(event.target.value)}
          onPressEnter={triggerQuery}
        />
        <Select
          aria-label={text('筛选集合', 'Filter by collection')}
          allowClear
          placeholder={text('全部集合', 'All collections')}
          value={mediaCollection}
          onChange={setMediaCollection}
          options={collections.map((x) => ({ value: x.name, label: `${x.name} (${x.itemCount})` }))}
        />
        <Select
          aria-label={text('筛选标签', 'Filter by label')}
          allowClear
          placeholder={text('全部标签', 'All labels')}
          value={mediaLabel}
          onChange={setMediaLabel}
          options={['Unlabeled', 'OK', 'NG', 'Review'].map((x) => ({ value: x, label: labelText[x] }))}
        />
        <InputNumber
          aria-label={text('最小宽度', 'Minimum width')}
          min={1}
          max={100000}
          placeholder={text('最小宽', 'Min width')}
          value={mediaMinWidth}
          onChange={(value) => setMediaMinWidth(value == null ? undefined : Number(value))}
        />
        <InputNumber
          aria-label={text('最大宽度', 'Maximum width')}
          min={1}
          max={100000}
          placeholder={text('最大宽', 'Max width')}
          value={mediaMaxWidth}
          onChange={(value) => setMediaMaxWidth(value == null ? undefined : Number(value))}
        />
        <Input aria-label={text('修改日期起点', 'Modified after')} type="date" value={mediaModifiedAfter} onChange={(event) => setMediaModifiedAfter(event.target.value)} />
        <Input aria-label={text('修改日期终点', 'Modified before')} type="date" value={mediaModifiedBefore} onChange={(event) => setMediaModifiedBefore(event.target.value)} />
        <Space size={4}>
          <Button type="primary" ghost onClick={triggerQuery}>{text('扫描', 'Scan')}</Button>
          {resetMediaFilters && (
            <Button disabled={!hasFilters} onClick={resetMediaFilters}>{text('重置', 'Reset')}</Button>
          )}
        </Space>
      </div>

      {/* 批量操作栏 */}
      <Space wrap style={{ marginBottom: 8 }}>
        <Tag>{selectedMediaPaths.length} {text('项已选', 'selected')}</Tag>
        <Select
          aria-label={text('批量标签', 'Bulk label')}
          style={{ width: 110 }}
          value={bulkLabel}
          onChange={setBulkLabel}
          options={['Unlabeled', 'OK', 'NG', 'Review'].map((x) => ({ value: x, label: labelText[x] }))}
        />
        <Button
          size="small"
          disabled={selectedMediaPaths.length === 0}
          loading={busy === 'media-bulk'}
          onClick={() => void runBulk('relabel', { targetLabel: bulkLabel })}
        >
          {text('改标签', 'Relabel')}
        </Button>
        <Select
          aria-label={text('目标集合', 'Target collection')}
          showSearch
          allowClear
          style={{ width: 165 }}
          placeholder={text('选择目标集合', 'Select target collection')}
          value={bulkCollection}
          onChange={setBulkCollection}
          options={collections.map((x) => ({ value: x.name, label: x.name }))}
        />
        <Button
          size="small"
          disabled={selectedMediaPaths.length === 0 || !bulkCollection?.trim()}
          loading={busy === 'media-bulk'}
          onClick={() => void runBulk('move', { targetCollection: bulkCollection?.trim() })}
        >
          {text('移动到集合', 'Move to collection')}
        </Button>
        <Popconfirm
          title={text(`删除选中的 ${selectedMediaPaths.length} 个媒体项？`, `Delete ${selectedMediaPaths.length} selected media items?`)}
          okText={text('删除', 'Delete')}
          cancelText={text('取消', 'Cancel')}
          onConfirm={() => void runBulk('delete', {})}
        >
          <Button size="small" danger disabled={selectedMediaPaths.length === 0} loading={busy === 'media-bulk'}>{text('批量删除', 'Bulk delete')}</Button>
        </Popconfirm>
      </Space>

      {/* 媒体列表 */}
      <Table<MediaItemDescriptor>
        size="small"
        loading={mediaLoading}
        virtual
        scroll={{ y: 340, x: 'max-content' }}
        rowKey="relativePath"
        dataSource={mediaItems}
        rowSelection={{ selectedRowKeys: selectedMediaPaths, onChange: (keys) => setSelectedMediaPaths(keys.map(String)) }}
        pagination={{
          current: mediaPage,
          pageSize: mediaPageSize,
          total: mediaTotal,
          size: 'small',
          showSizeChanger: true,
          pageSizeOptions: [20, 50, 100],
          showTotal: (total) => text(`共 ${total} 项`, `${total} items`),
          onChange: (page, pageSize) => {
            setMediaPage(page);
            setMediaPageSize(pageSize);
            void refreshMedia(false, page, pageSize);
          }
        }}
        onRow={(row) => ({ onClick: () => setSelectedMedia(row) })}
        rowClassName={(row) => row.relativePath === selectedMedia?.relativePath ? 'camera-selected-row' : ''}
        columns={[
          { title: text('预览', 'Preview'), width: 70, render: (_: unknown, row) => <img className="media-thumbnail" src={media.thumbnail(row.relativePath)} loading="lazy" alt={row.name} /> },
          { title: text('标签', 'Label'), dataIndex: 'label', width: 86, render: (value: string) => <Tag color={labelColor[value]}>{labelText[value] ?? value}</Tag> },
          { title: text('图像', 'Image'), dataIndex: 'name', ellipsis: true },
          { title: text('集合', 'Collection'), dataIndex: 'collection', width: 110 },
          { title: text('尺寸', 'Dimensions'), width: 100, render: (_: unknown, row) => row.width && row.height ? `${row.width}×${row.height}` : '—' },
          { title: text('大小', 'Size'), width: 85, render: (_: unknown, row) => formatBytes(row.bytes) },
          { title: text('来源', 'Source'), width: 110, render: (_: unknown, row) => <span title={row.originPath ?? ''}>{row.sourceKind ?? text('媒体库', 'Media library')}</span> },
          {
            title: text('留证', 'Evidence'), width: 118, render: (_: unknown, row) => row.sha256
              ? <Tag color={row.duplicateOf ? 'gold' : 'green'} title={row.sha256}>{row.duplicateOf ? text('重复内容', 'Duplicate content') : row.sha256.slice(0, 10)}</Tag>
              : <Tag>{text('待扫描', 'Pending scan')}</Tag>
          },
          {
            title: '', width: 72, render: (_: unknown, row) => (
              <Popconfirm
                title={text('确定删除此媒体项吗？', 'Delete this media item?')}
                okText={text('删除', 'Delete')}
                cancelText={text('取消', 'Cancel')}
                onConfirm={(event) => { event?.stopPropagation(); void deleteMedia(row); }}
              >
                <Button size="small" danger loading={busy === `delete:${row.relativePath}`} onClick={(event) => event.stopPropagation()}>{text('删除', 'Delete')}</Button>
              </Popconfirm>
            )
          }
        ]}
      />

      {/* 高清原图预览 + 元信息 + 单图快捷操作 */}
      <div className="media-preview-panel">
        <div className="media-preview-title">
          <strong>{selectedMedia ? selectedMedia.name : text('所选媒体', 'Selected media')}</strong>
          <span>{selectedMedia?.source ?? '—'}</span>
        </div>
        {selectedMedia && selectedPreviewSrc ? (
          <>
            <img
              className="media-preview-image"
              src={selectedPreviewSrc}
              alt={selectedMedia.name}
              onError={() => { if (!previewFallback) setPreviewFallback(true); }}
              onClick={() => setLightboxOpen(true)}
              title={text('点击查看大图', 'Click to view full size')}
            />
            {previewFallback && (
              <Alert
                type="info"
                showIcon
                style={{ marginTop: 8 }}
                title={text('当前格式浏览器无法直接解码原图，已自动切换为归一化缩略图预览（可点击“下载原图”获取原始文件）。', 'The browser cannot decode the original image in this format, so a normalized thumbnail preview is shown instead (use "Download original" to get the original file).')}
              />
            )}
            <div className="media-meta-strip">
              <span>{text('尺寸：', 'Dimensions: ')}{selectedMedia.width && selectedMedia.height ? `${selectedMedia.width} × ${selectedMedia.height}` : text('未索引', 'Not indexed')}</span>
              <span>{text('大小：', 'Size: ')}{formatBytes(selectedMedia.bytes)}</span>
              {selectedMedia.channels ? <span>{text('通道/位深：', 'Channels/bit depth: ')}{selectedMedia.channels}ch · {selectedMedia.bitDepth ?? '?'}bit</span> : null}
              <span>{text('修改时间：', 'Modified: ')}{new Date(selectedMedia.modifiedAt).toLocaleString()}</span>
              {selectedMedia.sha256 ? <span title={selectedMedia.sha256}>{text('SHA-256：', 'SHA-256: ')}{selectedMedia.sha256.slice(0, 12)}…</span> : null}
            </div>
            <Space wrap style={{ marginTop: 8 }}>
              <Tag color={labelColor[selectedMedia.label]}>{labelText[selectedMedia.label] ?? selectedMedia.label}</Tag>
              <Select
                aria-label={text('修改当前图像标签', 'Edit current image label')}
                size="small"
                style={{ width: 105 }}
                value={selectedMedia.label}
                disabled={busy === 'media-bulk'}
                onChange={(targetLabel) => void bulkUpdateMedia([selectedMedia.relativePath], 'relabel', { targetLabel })}
                options={['Unlabeled', 'OK', 'NG', 'Review'].map((x) => ({ value: x, label: labelText[x] }))}
              />
              <Button size="small" onClick={() => setLightboxOpen(true)}>{text('查看大图', 'View full size')}</Button>
              <Button size="small" href={media.preview(selectedMedia.relativePath)} download={selectedMedia.name}>{text('下载原图', 'Download original')}</Button>
              <Button size="small" onClick={() => void copyText(selectedMedia.source, text('已复制 media:// 引用', 'media:// reference copied'))}>{text('复制引用', 'Copy reference')}</Button>
              <Button size="small" onClick={() => { setRenameText(selectedMedia.name); setRenaming((v) => !v); }}>{text('重命名', 'Rename')}</Button>
              <Button size="small" type="primary" ghost onClick={() => applyMediaAsFileCameraSource(selectedMedia.source)}>
                {text('用作文件相机来源', 'Use as file camera source')}
              </Button>
            </Space>
            {renaming && (
              <Space style={{ marginTop: 8 }} wrap>
                <Input
                  aria-label={text('新文件名', 'New file name')}
                  size="small"
                  style={{ width: 220 }}
                  value={renameText}
                  onChange={(event) => setRenameText(event.target.value)}
                  placeholder={text('输入包含扩展名的新文件名', 'Enter a new file name including extension')}
                />
                <Button
                  size="small"
                  type="primary"
                  loading={busy === 'media-bulk'}
                  disabled={!renameText.trim() || renameText.trim() === selectedMedia.name}
                  onClick={async () => {
                    const result = await bulkUpdateMedia([selectedMedia.relativePath], 'rename', { targetName: renameText.trim() });
                    if (result && result.succeeded > 0) setRenaming(false);
                  }}
                >
                  {text('确认重命名', 'Confirm rename')}
                </Button>
                <Button size="small" onClick={() => setRenaming(false)}>{text('取消', 'Cancel')}</Button>
              </Space>
            )}
          </>
        ) : (
          <div className="media-preview-empty">{text('点击上方列表中的图像，即可查看高清原图与元信息', 'Click an image in the list above to view the full-size original and metadata')}</div>
        )}
      </div>

      {/* 折叠区块：导入上传 / 引用服务端目录（含在线浏览） / 清单与完整性维护 */}
      <Collapse
        className="media-sections-collapse"
        defaultActiveKey={['import', 'linked', 'integrity']}
        items={[
          {
            key: 'import',
            label: text(`导入图像与新建集合${pendingImportCount ? `（待导入 ${pendingImportCount} 项）` : ''}`, `Import images & new collections${pendingImportCount ? ` (${pendingImportCount} pending)` : ''}`),
            children: (
              <>
                <div className="media-create-row">
                  <Input value={newCollection} onChange={(e) => setNewCollection(e.target.value)} placeholder={text('新建集合名称', 'New collection name')} onPressEnter={createCollection} />
                  <Button loading={busy === 'create-collection'} onClick={createCollection}>{text('创建集合', 'Create collection')}</Button>
                </div>
                <div className="media-upload-grid">
                  <Select value={uploadCollection} onChange={setUploadCollection} options={collections.map((x) => ({ value: x.name, label: x.name }))} placeholder={text('选择目标集合', 'Select target collection')} />
                  <Select value={uploadLabel} onChange={setUploadLabel} options={['Unlabeled', 'OK', 'NG', 'Review'].map((x) => ({ value: x, label: labelText[x] }))} />
                </div>
                <Upload.Dragger
                  multiple
                  maxCount={maxBatchFiles}
                  accept=".bmp,.png,.jpg,.jpeg,.tif,.tiff"
                  fileList={uploadFiles}
                  beforeUpload={() => false}
                  onChange={({ fileList }) => chooseFiles(fileList)}
                  onRemove={(file) => { setUploadFiles((list) => list.filter((x) => x.uid !== file.uid)); return true; }}
                >
                  <p>{text('将图像拖到此处，或点击选择文件', 'Drag images here, or click to select files')}</p>
                  <p className="ant-upload-hint">{text('导入的图像将保存在服务端配置的媒体根目录中。', 'Imported images are stored in the media root configured on the server.')}</p>
                </Upload.Dragger>
                <input
                  {...directoryAttributes}
                  ref={directoryInputRef}
                  type="file"
                  multiple
                  accept=".bmp,.png,.jpg,.jpeg,.tif,.tiff"
                  style={{ display: 'none' }}
                  onChange={(event) => chooseDirectory(event.currentTarget.files)}
                />
                <Space style={{ marginTop: 8 }} wrap>
                  <Button onClick={() => directoryInputRef.current?.click()}>{text('选择文件夹', 'Choose folder')}</Button>
                  <Button
                    type="primary"
                    disabled={!uploadCollection || pendingImportCount === 0}
                    loading={busy === 'media-import'}
                    onClick={() => void runImport()}
                  >
                    {text('导入', 'Import')} {pendingImportCount || ''} {text('张图像', 'images')}
                  </Button>
                </Space>
                {selectionNotice && <div role="status" style={{ marginTop: 6, fontSize: 12, color: 'var(--vs-text-4)' }}>{selectionNotice}</div>}
                {importProgress && (
                  <Progress
                    percent={Math.round(importProgress.completed / Math.max(1, importProgress.total) * 100)}
                    status="active"
                    format={() => text(`${importProgress.completed}/${importProgress.total} · 批次 ${importProgress.batch}/${importProgress.totalBatches}`, `${importProgress.completed}/${importProgress.total} · batch ${importProgress.batch}/${importProgress.totalBatches}`)}
                    style={{ marginTop: 8 }}
                  />
                )}
              </>
            )
          },
          {
            key: 'linked',
            label: text(`引用服务端目录（免复制在线浏览 · ${linkedSources.length} 个）`, `Referenced server directories (browse in place · ${linkedSources.length})`),
            children: (
              <>
                <Alert
                  type="info"
                  showIcon
                  title={text('只保存目录引用，不复制图片', 'Only directory references are saved; images are not copied')}
                  description={text('目录必须位于服务器授权可读范围内。保存后可直接在此处分页浏览缩略图与原图，也可在 image.load 节点路径候选中直接选用。', 'The directory must be within the server-authorized readable scope. After saving you can browse thumbnails and originals page by page here, and pick them directly in image.load path candidates.')}
                />
                <div className="media-upload-grid media-linked-source-fields" style={{ marginTop: 8 }}>
                  <Input value={linkedDirectoryName} onChange={(event) => setLinkedDirectoryName(event.target.value)} placeholder={text('引用名称（如 train-ng）', 'Reference name (e.g. train-ng)')} />
                  <Input value={linkedDirectoryPath} onChange={(event) => setLinkedDirectoryPath(event.target.value)} placeholder={text('服务端绝对目录，例如 D:\\Pictures\\TRAIN', 'Absolute server directory, e.g. D:\\Pictures\\TRAIN')} />
                </div>
                <Button
                  style={{ marginTop: 8 }}
                  loading={busy === 'media-link'}
                  disabled={!linkedDirectoryName.trim() || !linkedDirectoryPath.trim()}
                  onClick={() => void linkDirectory()}
                >
                  {text('保存只读目录引用', 'Save read-only directory reference')}
                </Button>
                {linkedSources.map((source) => (
                  <div key={source.name} className={`media-linked-source-row${browsingLinkedName === source.name ? ' is-active' : ''}`}>
                    <div>
                      <strong>{source.name}</strong>
                      <span>{source.path}</span>
                      <small>
                        {source.itemCount} {text('张图像', 'images')} · {formatBytes(source.totalBytes)}
                        {source.authorizedBy ? text(` · 由 ${source.authorizedBy} 授权`, ` · authorized by ${source.authorizedBy}`) : ''}
                      </small>
                    </div>
                    <Space size={6}>
                      {browseLinkedSource && (
                        <Button
                          size="small"
                          type={browsingLinkedName === source.name ? 'primary' : 'default'}
                          onClick={() => void browseLinkedSource(source.name, 1, linkedItemsPageSize, '')}
                        >
                          {text('浏览图片', 'Browse images')}
                        </Button>
                      )}
                      <Popconfirm
                        title={text('移除目录引用？原始文件不会删除。', 'Remove directory reference? Original files are kept.')}
                        okText={text('移除', 'Remove')}
                        cancelText={text('取消', 'Cancel')}
                        onConfirm={() => unlinkDirectory(source.name)}
                      >
                        <Button size="small" danger loading={busy === `media-unlink:${source.name}`}>{text('移除引用', 'Remove reference')}</Button>
                      </Popconfirm>
                    </Space>
                  </div>
                ))}

                {browsingLinkedName && browseLinkedSource && (
                  <div className="media-linked-browser">
                    <div className="media-linked-browser-head">
                      <strong>{text('服务端目录浏览：', 'Server directory browse: ')}{browsingLinkedName}</strong>
                      <Space size={6}>
                        <Input
                          aria-label={text('搜索引用目录文件名', 'Search referenced directory file names')}
                          size="small"
                          allowClear
                          style={{ width: 200 }}
                          placeholder={text('按文件名过滤', 'Filter by file name')}
                          value={linkedItemsSearch}
                          onChange={(event) => setLinkedItemsSearch?.(event.target.value)}
                          onPressEnter={() => void browseLinkedSource(browsingLinkedName, 1, linkedItemsPageSize, linkedItemsSearch)}
                        />
                        <Button size="small" loading={linkedItemsLoading} onClick={() => void browseLinkedSource(browsingLinkedName, 1, linkedItemsPageSize, linkedItemsSearch)}>
                          {text('搜索', 'Search')}
                        </Button>
                        <Button size="small" onClick={() => setBrowsingLinkedName?.(undefined)}>{text('关闭', 'Close')}</Button>
                      </Space>
                    </div>
                    <Table<MediaItemDescriptor>
                      size="small"
                      loading={linkedItemsLoading}
                      rowKey="relativePath"
                      dataSource={linkedItems}
                      scroll={{ y: 220, x: 'max-content' }}
                      pagination={{
                        current: linkedItemsPage,
                        pageSize: linkedItemsPageSize,
                        total: linkedItemsTotal,
                        size: 'small',
                        showTotal: (total) => text(`共 ${total} 张`, `${total} images`),
                        onChange: (page, pageSize) => void browseLinkedSource(browsingLinkedName, page, pageSize, linkedItemsSearch)
                      }}
                      onRow={(row) => ({ onClick: () => setSelectedLinkedItem?.(row) })}
                      rowClassName={(row) => row.relativePath === selectedLinkedItem?.relativePath ? 'camera-selected-row' : ''}
                      columns={[
                        {
                          title: text('预览', 'Preview'), width: 68,
                          render: (_: unknown, row) => (
                            <img
                              className="media-thumbnail"
                              src={media.linkedSourceThumbnail(browsingLinkedName, row.relativePath)}
                              loading="lazy"
                              alt={row.name}
                            />
                          )
                        },
                        { title: text('相对路径', 'Relative path'), dataIndex: 'relativePath', ellipsis: true },
                        { title: text('大小', 'Size'), width: 85, render: (_: unknown, row) => formatBytes(row.bytes) },
                        {
                          title: '', width: 110,
                          render: (_: unknown, row) => (
                            <Button
                              size="small"
                              onClick={(event) => {
                                event.stopPropagation();
                                void copyText(row.source, text('已复制服务端文件路径（可用于 image.load）', 'Server file path copied (usable in image.load)'));
                              }}
                            >
                              {text('复制路径', 'Copy path')}
                            </Button>
                          )
                        }
                      ]}
                    />
                    {selectedLinkedItem && linkedPreviewSrc && (
                      <div className="media-preview-panel">
                        <div className="media-preview-title">
                          <strong>{selectedLinkedItem.name}</strong>
                          <span>{selectedLinkedItem.source}</span>
                        </div>
                        <img
                          className="media-preview-image"
                          src={linkedPreviewSrc}
                          alt={selectedLinkedItem.name}
                          onError={() => { if (!linkedPreviewFallback) setLinkedPreviewFallback(true); }}
                        />
                        <Space wrap style={{ marginTop: 8 }}>
                          <Button size="small" onClick={() => void copyText(selectedLinkedItem.source, text('已复制服务端文件路径（可用于 image.load）', 'Server file path copied (usable in image.load)'))}>
                            {text('复制路径（用于 image.load）', 'Copy path (for image.load)')}
                          </Button>
                          <Button size="small" href={media.linkedSourcePreview(browsingLinkedName, selectedLinkedItem.relativePath)} download={selectedLinkedItem.name}>
                            {text('下载原图', 'Download original')}
                          </Button>
                        </Space>
                      </div>
                    )}
                  </div>
                )}
              </>
            )
          },
          {
            key: 'integrity',
            label: text('清单留证与完整性维护', 'Manifest evidence & integrity maintenance'),
            children: (
              <>
                <Space wrap style={{ marginBottom: 8 }}>
                  <Button loading={busy === 'media-manifest'} onClick={() => void downloadManifest()}>{text('生成快照清单', 'Generate snapshot manifest')}</Button>
                  <input
                    ref={manifestInputRef}
                    type="file"
                    accept=".json"
                    style={{ display: 'none' }}
                    onChange={(event) => {
                      const file = event.currentTarget.files?.[0];
                      if (file) void verifyManifest(file);
                      event.currentTarget.value = '';
                    }}
                  />
                  <Button loading={busy === 'media-manifest-verify'} onClick={() => manifestInputRef.current?.click()}>{text('校验快照清单', 'Verify snapshot manifest')}</Button>
                  <Button loading={busy === 'media-integrity'} onClick={() => void scanIntegrity()}>{text('扫描完整性', 'Scan integrity')}</Button>
                  {mediaIntegrity && mediaIntegrity.issues.length > 0 && (
                    <Button danger loading={busy === 'media-maintenance'} onClick={() => void repairIndex()}>{text('修复索引并清理缩略图', 'Repair index and clean thumbnails')}</Button>
                  )}
                </Space>
                {mediaIntegrity && (
                  <Alert
                    type={mediaIntegrity.issues.length ? 'warning' : 'success'}
                    showIcon
                    title={text(`媒体完整性：${mediaIntegrity.fileCount} 个文件，${mediaIntegrity.duplicateGroups} 组重复`, `Media integrity: ${mediaIntegrity.fileCount} files, ${mediaIntegrity.duplicateGroups} duplicate groups`)}
                    description={mediaIntegrity.issues.length
                      ? mediaIntegrity.issues.slice(0, 4).map((issue) => `${issue.kind}: ${issue.path}`).join(text('；', '; '))
                      : text('索引、文件和缩略图均一致。', 'Index, files, and thumbnails are all consistent.')}
                  />
                )}
              </>
            )
          }
        ]}
      />

      {/* 原图放大查看 Modal */}
      <Modal
        open={lightboxOpen && Boolean(selectedMedia && selectedPreviewSrc)}
        onCancel={() => setLightboxOpen(false)}
        footer={null}
        width="min(1080px, 92vw)"
        title={selectedMedia ? `${selectedMedia.name} · ${selectedMedia.source}` : text('图像预览', 'Image preview')}
      >
        {selectedMedia && selectedPreviewSrc && (
          <>
            <Space style={{ marginBottom: 10 }} wrap>
              <Segmented
                size="small"
                value={lightboxMode}
                onChange={(value) => setLightboxMode(value as 'fit' | 'actual')}
                options={[
                  { label: text('适应窗口', 'Fit window'), value: 'fit' },
                  { label: text('1:1 原尺寸', '1:1 actual size'), value: 'actual' }
                ]}
              />
              <Button size="small" href={media.preview(selectedMedia.relativePath)} download={selectedMedia.name}>{text('下载原图', 'Download original')}</Button>
            </Space>
            <div className={`media-lightbox-stage ${lightboxMode === 'actual' ? 'is-actual' : ''}`}>
              <img
                src={selectedPreviewSrc}
                alt={selectedMedia.name}
                onError={() => { if (!previewFallback) setPreviewFallback(true); }}
              />
            </div>
          </>
        )}
      </Modal>
    </>
  );
}

