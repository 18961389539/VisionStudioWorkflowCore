import { useState } from 'react';
import { Button, Popover, Segmented, Space, Switch } from 'antd';
import { useAccessibilitySettings, type FontScale, type ThemeMode } from '../editor/theme';
import { useI18n } from '../i18n/provider';

export function AccessibilityToolbar({ compact = false }: { compact?: boolean }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const { mode, setMode, fontScale, setFontScale, touchMode, setTouchMode } = useAccessibilitySettings();
  const [open, setOpen] = useState(false);

  const content = (
    <div style={{ display: 'grid', gap: 12, minWidth: 260 }} role="group" aria-label={text('现场显示与操作设置', 'Site display and operation settings')}>
      <div style={{ display: 'grid', gap: 6 }}>
        <span style={{ fontSize: 12, color: 'var(--vs-text-3)' }}>{text('显示主题', 'Display theme')}</span>
        <Segmented<ThemeMode>
          size="small"
          value={mode}
          onChange={setMode}
          options={[
            { label: text('深色', 'Dark'), value: 'dark' },
            { label: text('浅色', 'Light'), value: 'light' },
            { label: text('高对比度', 'High contrast'), value: 'high-contrast' },
          ]}
        />
      </div>
      <div style={{ display: 'grid', gap: 6 }}>
        <span style={{ fontSize: 12, color: 'var(--vs-text-3)' }}>{text('字号大小', 'Font size')}</span>
        <Segmented<FontScale>
          size="small"
          value={fontScale}
          onChange={setFontScale}
          options={[
            { label: text('标准', 'Normal'), value: 'normal' },
            { label: text('大字号', 'Large'), value: 'large' },
            { label: text('特大字号', 'XL'), value: 'xlarge' },
          ]}
        />
      </div>
      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 12 }}>
        <span style={{ fontSize: 13 }}>{text('触摸屏大按钮模式 (≥44px)', 'Touchscreen large buttons (≥44px)')}</span>
        <Switch
          checked={touchMode}
          onChange={setTouchMode}
          aria-label={text('切换触摸屏大按钮模式', 'Toggle touchscreen large button mode')}
        />
      </div>
    </div>
  );

  return (
    <Popover
      open={open}
      onOpenChange={setOpen}
      trigger="click"
      placement="bottomRight"
      title={text('可访问性与现场显示', 'Accessibility & Site Display')}
      content={content}
    >
      <Button
        size={compact ? 'small' : undefined}
        data-testid="accessibility-toolbar-btn"
        aria-expanded={open}
        aria-label={text('可访问性与现场显示设置', 'Accessibility and display settings')}
      >
        <Space size={4}>
          <span aria-hidden="true">Aa</span>
          <span>{text('显示/触控', 'Display/Touch')}</span>
        </Space>
      </Button>
    </Popover>
  );
}
