import { useRef, useState, type InputHTMLAttributes } from 'react';
import { Button, Input, Progress, Select, Space, Upload } from 'antd';
import type { UploadFile } from 'antd/es/upload/interface';
import type { MediaCollectionDescriptor } from '../domain/types';
import { labelText } from './cameraPanelShared';

export const MEDIA_IMPORT_MAX_BATCH_FILES = 200;

type Props = {
  text: (zh: string, en: string) => string;
  busy?: string;
  maxImportBytes: number;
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
  onDirectoryFileCountChange?: (count: number) => void;
};

export function CameraMediaUploadBar({
  text, busy, maxImportBytes, newCollection, setNewCollection, createCollection,
  uploadCollection, setUploadCollection, collections, uploadLabel, setUploadLabel,
  uploadFiles, setUploadFiles, importMedia, importProgress, onDirectoryFileCountChange
}: Props) {
  const directoryInputRef = useRef<HTMLInputElement>(null);
  const directoryFilesRef = useRef<File[]>([]);
  const [selectionNotice, setSelectionNotice] = useState<string>();
  const [directoryFileCount, setDirectoryFileCount] = useState(0);
  const maxBatchFiles = MEDIA_IMPORT_MAX_BATCH_FILES;
  const directoryAttributes = {
    directory: '',
    webkitdirectory: ''
  } as InputHTMLAttributes<HTMLInputElement>;

  const updateDirectoryCount = (count: number) => {
    setDirectoryFileCount(count);
    onDirectoryFileCountChange?.(count);
  };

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
    updateDirectoryCount(accepted.length);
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
    updateDirectoryCount(0);
    setSelectionNotice(undefined);
    setUploadFiles(fileList.slice(-maxBatchFiles));
  };

  const runImport = async () => {
    const directoryFiles = directoryFilesRef.current;
    const ok = await importMedia(directoryFiles.length ? directoryFiles : undefined);
    if (ok && directoryFiles.length) {
      directoryFilesRef.current = [];
      updateDirectoryCount(0);
      setSelectionNotice(undefined);
    }
  };

  const pendingImportCount = directoryFileCount || uploadFiles.length;

  return (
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
  );
}
