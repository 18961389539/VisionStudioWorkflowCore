/**
 * 英文模式覆盖提示（2026-12-01）。
 *
 * 英文模式目前只完成了操作员链路；标定、相机、插件、多工位等工程面板仍有中文。
 * 与其让用户在半中半英界面里猜哪些内容可信，不如全局显式说明覆盖范围，并提供
 * 一键切回中文。kiosk 大屏不显示，避免干扰现场操作员。
 */
import { useState } from 'react';
import { Alert, Button, Space } from 'antd';
import { useI18n } from '../i18n/provider';

export default function EnglishCoverageNotice() {
  const { lang, setLang } = useI18n();
  const [open, setOpen] = useState(false);
  if (lang !== 'en') return null;
  if (typeof window !== 'undefined' && new URLSearchParams(window.location.search).get('kiosk') === '1') return null;

  return <div style={{ position: 'fixed', right: 16, bottom: 16, zIndex: 2000, maxWidth: 420 }}>
    {open
      ? <Alert
        type="info"
        showIcon
        title="English mode is partial"
        description="Operator screens are translated. Some engineering panels (calibration, camera, plugins, multi-station) still show Chinese. Switch to Chinese for the complete UI."
        action={<Space orientation="vertical" size="small">
          <Button size="small" type="primary" onClick={() => setLang('zh')}>Switch to Chinese</Button>
          <Button size="small" type="text" onClick={() => setOpen(false)}>Collapse</Button>
        </Space>}
        closable
        onClose={() => setOpen(false)}
      />
      : <Button size="small" type="primary" ghost onClick={() => setOpen(true)}>EN · Some panels are Chinese-only</Button>}
  </div>;
}
