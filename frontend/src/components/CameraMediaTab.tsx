import { useEffect, useState } from 'react';
import {
  Alert, Button, Collapse, Input, Modal, Popconfirm, Segmented, Select, Space, Table, Tag
} from 'antd';
import type { UploadFile } from 'antd/es/upload/interface';
import type {
  MediaCollectionDescriptor, MediaItemDescriptor, MediaLibraryStatus,
  MediaLinkedSourceDescriptor, MediaIntegrityReport
} from '../domain/types';
import { useI18n } from '../i18n/provider';
import { media } from '../services/endpoints';
import { formatBytes, labelColor, labelText } from './cameraPanelShared';
import { CameraMediaCollectionFilter } from './CameraMediaCollectionFilter';
import { CameraMediaUploadBar } from './CameraMediaUploadBar';
import { CameraMediaLinkedSources } from './CameraMediaLinkedSources';
import { CameraMediaIntegrityBanner } from './CameraMediaIntegrityBanner';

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
  const [directoryFileCount, setDirectoryFileCount] = useState(0);
  const [selectedMediaPaths, setSelectedMediaPaths] = useState<string[]>([]);
  const [bulkLabel, setBulkLabel] = useState('Unlabeled');
  const [bulkCollection, setBulkCollection] = useState<string>();
  const [previewFallback, setPreviewFallback] = useState(false);
  const [lightboxOpen, setLightboxOpen] = useState(false);
  const [lightboxMode, setLightboxMode] = useState<'fit' | 'actual'>('fit');
  const [renaming, setRenaming] = useState(false);
  const [renameText, setRenameText] = useState('');
  const maxImportBytes = mediaStatus?.maxImportBytes ?? 100 * 1024 * 1024;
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

  const triggerQuery = () => {
    setMediaPage(1);
    void refreshMedia(false, 1, mediaPageSize);
  };

  return (
    <>
      <CameraMediaCollectionFilter
        text={text} busy={busy} mediaStatus={mediaStatus} collections={collections} mediaTotal={mediaTotal}
        mediaSearch={mediaSearch} setMediaSearch={setMediaSearch}
        mediaCollection={mediaCollection} setMediaCollection={setMediaCollection}
        setUploadCollection={setUploadCollection}
        mediaLabel={mediaLabel} setMediaLabel={setMediaLabel}
        mediaMinWidth={mediaMinWidth} setMediaMinWidth={setMediaMinWidth}
        mediaMaxWidth={mediaMaxWidth} setMediaMaxWidth={setMediaMaxWidth}
        mediaModifiedAfter={mediaModifiedAfter} setMediaModifiedAfter={setMediaModifiedAfter}
        mediaModifiedBefore={mediaModifiedBefore} setMediaModifiedBefore={setMediaModifiedBefore}
        hasFilters={hasFilters} onTriggerQuery={triggerQuery} resetMediaFilters={resetMediaFilters}
        selectedMediaPaths={selectedMediaPaths} bulkLabel={bulkLabel} setBulkLabel={setBulkLabel}
        bulkCollection={bulkCollection} setBulkCollection={setBulkCollection} onRunBulk={runBulk}
      />

      {/* 媒体列表 */}
      <Table<MediaItemDescriptor>
        size="small" loading={mediaLoading} virtual scroll={{ y: 340, x: 'max-content' }}
        rowKey="relativePath" dataSource={mediaItems}
        rowSelection={{ selectedRowKeys: selectedMediaPaths, onChange: (keys) => setSelectedMediaPaths(keys.map(String)) }}
        pagination={{
          current: mediaPage, pageSize: mediaPageSize, total: mediaTotal, size: 'small',
          showSizeChanger: true, pageSizeOptions: [20, 50, 100],
          showTotal: (total) => text(`共 ${total} 项`, `${total} items`),
          onChange: (page, pageSize) => { setMediaPage(page); setMediaPageSize(pageSize); void refreshMedia(false, page, pageSize); }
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
              <Popconfirm title={text('确定删除此媒体项吗？', 'Delete this media item?')} okText={text('删除', 'Delete')} cancelText={text('取消', 'Cancel')}
                onConfirm={(event) => { event?.stopPropagation(); void deleteMedia(row); }}>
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
              <CameraMediaUploadBar
                text={text} busy={busy} maxImportBytes={maxImportBytes}
                newCollection={newCollection} setNewCollection={setNewCollection} createCollection={createCollection}
                uploadCollection={uploadCollection} setUploadCollection={setUploadCollection} collections={collections}
                uploadLabel={uploadLabel} setUploadLabel={setUploadLabel} uploadFiles={uploadFiles}
                setUploadFiles={setUploadFiles} importMedia={importMedia} importProgress={importProgress}
                onDirectoryFileCountChange={setDirectoryFileCount}
              />
            )
          },
          {
            key: 'linked',
            label: text(`引用服务端目录（免复制在线浏览 · ${linkedSources.length} 个）`, `Referenced server directories (browse in place · ${linkedSources.length})`),
            children: (
              <CameraMediaLinkedSources
                text={text} busy={busy} linkedSources={linkedSources}
                linkedDirectoryName={linkedDirectoryName} setLinkedDirectoryName={setLinkedDirectoryName}
                linkedDirectoryPath={linkedDirectoryPath} setLinkedDirectoryPath={setLinkedDirectoryPath}
                linkDirectory={linkDirectory} unlinkDirectory={unlinkDirectory}
                browsingLinkedName={browsingLinkedName} setBrowsingLinkedName={setBrowsingLinkedName}
                linkedItems={linkedItems} linkedItemsTotal={linkedItemsTotal}
                linkedItemsPage={linkedItemsPage} linkedItemsPageSize={linkedItemsPageSize}
                linkedItemsSearch={linkedItemsSearch} setLinkedItemsSearch={setLinkedItemsSearch}
                linkedItemsLoading={linkedItemsLoading} selectedLinkedItem={selectedLinkedItem}
                setSelectedLinkedItem={setSelectedLinkedItem} browseLinkedSource={browseLinkedSource}
                onCopyText={copyText}
              />
            )
          },
          {
            key: 'integrity',
            label: text('清单留证与完整性维护', 'Manifest evidence & integrity maintenance'),
            children: (
              <CameraMediaIntegrityBanner
                text={text} busy={busy} mediaIntegrity={mediaIntegrity}
                downloadManifest={downloadManifest} verifyManifest={verifyManifest}
                scanIntegrity={scanIntegrity} repairIndex={repairIndex}
              />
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
