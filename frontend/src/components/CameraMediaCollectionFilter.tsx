import { Button, Input, InputNumber, Popconfirm, Select, Space, Tag, Typography } from 'antd';
import type { MediaCollectionDescriptor, MediaLibraryStatus } from '../domain/types';
import { formatBytes, labelText } from './cameraPanelShared';

type Props = {
  text: (zh: string, en: string) => string;
  busy?: string;
  mediaStatus?: MediaLibraryStatus;
  collections: MediaCollectionDescriptor[];
  mediaTotal: number;
  mediaSearch: string;
  setMediaSearch: (value: string) => void;
  mediaCollection?: string;
  setMediaCollection: (value?: string) => void;
  setUploadCollection: (value: string) => void;
  mediaLabel?: string;
  setMediaLabel: (value?: string) => void;
  mediaMinWidth?: number;
  setMediaMinWidth: (value?: number) => void;
  mediaMaxWidth?: number;
  setMediaMaxWidth: (value?: number) => void;
  mediaModifiedAfter: string;
  setMediaModifiedAfter: (value: string) => void;
  mediaModifiedBefore: string;
  setMediaModifiedBefore: (value: string) => void;
  hasFilters: boolean;
  onTriggerQuery: () => void;
  resetMediaFilters?: () => void;
  selectedMediaPaths: string[];
  bulkLabel: string;
  setBulkLabel: (value: string) => void;
  bulkCollection?: string;
  setBulkCollection: (value?: string) => void;
  onRunBulk: (action: 'delete' | 'move' | 'relabel', options: { targetCollection?: string; targetLabel?: string }) => Promise<void>;
};

export function CameraMediaCollectionFilter({
  text, busy, mediaStatus, collections, mediaTotal,
  mediaSearch, setMediaSearch, mediaCollection, setMediaCollection, setUploadCollection,
  mediaLabel, setMediaLabel, mediaMinWidth, setMediaMinWidth, mediaMaxWidth, setMediaMaxWidth,
  mediaModifiedAfter, setMediaModifiedAfter, mediaModifiedBefore, setMediaModifiedBefore,
  hasFilters, onTriggerQuery, resetMediaFilters,
  selectedMediaPaths, bulkLabel, setBulkLabel, bulkCollection, setBulkCollection, onRunBulk
}: Props) {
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
          onPressEnter={onTriggerQuery}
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
          <Button type="primary" ghost onClick={onTriggerQuery}>{text('扫描', 'Scan')}</Button>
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
          onClick={() => void onRunBulk('relabel', { targetLabel: bulkLabel })}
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
          onClick={() => void onRunBulk('move', { targetCollection: bulkCollection?.trim() })}
        >
          {text('移动到集合', 'Move to collection')}
        </Button>
        <Popconfirm
          title={text(`删除选中的 ${selectedMediaPaths.length} 个媒体项？`, `Delete ${selectedMediaPaths.length} selected media items?`)}
          okText={text('删除', 'Delete')}
          cancelText={text('取消', 'Cancel')}
          onConfirm={() => void onRunBulk('delete', {})}
        >
          <Button size="small" danger disabled={selectedMediaPaths.length === 0} loading={busy === 'media-bulk'}>{text('批量删除', 'Bulk delete')}</Button>
        </Popconfirm>
      </Space>
    </>
  );
}
