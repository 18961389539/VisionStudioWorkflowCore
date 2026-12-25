import { useRef } from 'react';
import { Alert, Button, Space } from 'antd';
import type { MediaIntegrityReport } from '../domain/types';

type Props = {
  text: (zh: string, en: string) => string;
  busy?: string;
  mediaIntegrity?: MediaIntegrityReport;
  downloadManifest: () => void | Promise<void>;
  verifyManifest: (file: File) => void | Promise<void>;
  scanIntegrity: () => void | Promise<void>;
  repairIndex: () => void | Promise<void>;
};

export function CameraMediaIntegrityBanner({
  text, busy, mediaIntegrity, downloadManifest, verifyManifest, scanIntegrity, repairIndex
}: Props) {
  const manifestInputRef = useRef<HTMLInputElement>(null);

  return (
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
  );
}
