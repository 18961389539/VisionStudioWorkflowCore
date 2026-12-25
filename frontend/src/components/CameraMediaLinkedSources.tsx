import { useEffect, useState } from 'react';
import { Alert, Button, Input, Popconfirm, Space, Table } from 'antd';
import type { MediaItemDescriptor, MediaLinkedSourceDescriptor } from '../domain/types';
import { media } from '../services/endpoints';
import { formatBytes } from './cameraPanelShared';

type Props = {
  text: (zh: string, en: string) => string;
  busy?: string;
  linkedSources: MediaLinkedSourceDescriptor[];
  linkedDirectoryName: string;
  setLinkedDirectoryName: (value: string) => void;
  linkedDirectoryPath: string;
  setLinkedDirectoryPath: (value: string) => void;
  linkDirectory: () => void | Promise<void>;
  unlinkDirectory: (name: string) => void | Promise<void>;
  browsingLinkedName?: string;
  setBrowsingLinkedName?: (name?: string) => void;
  linkedItems: MediaItemDescriptor[];
  linkedItemsTotal: number;
  linkedItemsPage: number;
  linkedItemsPageSize: number;
  linkedItemsSearch: string;
  setLinkedItemsSearch?: (value: string) => void;
  linkedItemsLoading: boolean;
  selectedLinkedItem?: MediaItemDescriptor;
  setSelectedLinkedItem?: (item?: MediaItemDescriptor) => void;
  browseLinkedSource?: (name: string, page?: number, pageSize?: number, search?: string) => void | Promise<void>;
  onCopyText: (value: string, successMessage: string) => Promise<void>;
};

export function CameraMediaLinkedSources({
  text, busy, linkedSources, linkedDirectoryName, setLinkedDirectoryName,
  linkedDirectoryPath, setLinkedDirectoryPath, linkDirectory, unlinkDirectory,
  browsingLinkedName, setBrowsingLinkedName, linkedItems, linkedItemsTotal,
  linkedItemsPage, linkedItemsPageSize, linkedItemsSearch, setLinkedItemsSearch,
  linkedItemsLoading, selectedLinkedItem, setSelectedLinkedItem, browseLinkedSource, onCopyText
}: Props) {
  const [linkedPreviewFallback, setLinkedPreviewFallback] = useState(false);

  useEffect(() => {
    setLinkedPreviewFallback(false);
  }, [browsingLinkedName, selectedLinkedItem?.relativePath]);

  const linkedPreviewSrc = browsingLinkedName && selectedLinkedItem
    ? (linkedPreviewFallback
      ? media.linkedSourceThumbnail(browsingLinkedName, selectedLinkedItem.relativePath)
      : media.linkedSourcePreview(browsingLinkedName, selectedLinkedItem.relativePath))
    : undefined;

  return (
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
                      void onCopyText(row.source, text('已复制服务端文件路径（可用于 image.load）', 'Server file path copied (usable in image.load)'));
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
                <Button size="small" onClick={() => void onCopyText(selectedLinkedItem.source, text('已复制服务端文件路径（可用于 image.load）', 'Server file path copied (usable in image.load)'))}>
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
  );
}
