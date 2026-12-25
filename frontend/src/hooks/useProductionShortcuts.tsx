import { useEffect } from 'react';
import { Modal, Table } from 'antd';
import { useI18n } from '../i18n/provider';

const INPUT_LIKE_SELECTOR = 'input, textarea, select, [contenteditable="true"], .ant-select-dropdown';
const MODAL_SELECTOR = '.ant-modal, .ant-modal-wrap, .ant-drawer, [role="dialog"], .ant-popover';

type ProductionShortcutHandlers = {
  enabled: boolean;
  modalOpen?: boolean;
  onToggleFreeze?: () => void;
  onRefresh?: () => void;
  onZoomIn?: () => void;
  onZoomOut?: () => void;
  onResetZoom?: () => void;
  onOpenHistory?: () => void;
  onFocusAlarms?: () => void;
  onOpenHelp?: () => void;
};

export function useProductionShortcuts(handlers: ProductionShortcutHandlers): void {
  const {
    enabled,
    modalOpen = false,
    onToggleFreeze,
    onRefresh,
    onZoomIn,
    onZoomOut,
    onResetZoom,
    onOpenHistory,
    onFocusAlarms,
    onOpenHelp,
  } = handlers;

  useEffect(() => {
    if (!enabled || typeof window === 'undefined') return;
    const onKeyDown = (e: KeyboardEvent) => {
      const target = e.target as Element | null;
      if (target?.closest?.(INPUT_LIKE_SELECTOR)) return;

      if (e.key === 'F1' || (e.key === '?' && !e.ctrlKey && !e.metaKey && !e.altKey)) {
        e.preventDefault();
        onOpenHelp?.();
        return;
      }

      if (modalOpen || target?.closest?.(MODAL_SELECTOR)) return;
      if (e.ctrlKey || e.metaKey || e.altKey) return;

      const key = e.key.toLowerCase();
      if (e.code === 'Space' || key === 'f') {
        if (onToggleFreeze) {
          e.preventDefault();
          onToggleFreeze();
        }
      } else if (key === 'r') {
        if (onRefresh) {
          e.preventDefault();
          onRefresh();
        }
      } else if (e.key === '+' || e.key === '=') {
        if (onZoomIn) {
          e.preventDefault();
          onZoomIn();
        }
      } else if (e.key === '-') {
        if (onZoomOut) {
          e.preventDefault();
          onZoomOut();
        }
      } else if (e.key === '0') {
        if (onResetZoom) {
          e.preventDefault();
          onResetZoom();
        }
      } else if (key === 'h') {
        if (onOpenHistory) {
          e.preventDefault();
          onOpenHistory();
        }
      } else if (key === 'a') {
        if (onFocusAlarms) {
          e.preventDefault();
          onFocusAlarms();
        }
      }
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [enabled, modalOpen, onToggleFreeze, onRefresh, onZoomIn, onZoomOut, onResetZoom, onOpenHistory, onFocusAlarms, onOpenHelp]);
}

export function ProductionShortcutHelpModal({
  open,
  onClose,
}: {
  open: boolean;
  onClose: () => void;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const rows = [
    { key: 'freeze', shortcut: 'Space / F', action: text('冻结或恢复实时画面', 'Freeze or resume live image') },
    { key: 'refresh', shortcut: 'R', action: text('手动刷新生产快照', 'Refresh production snapshot') },
    { key: 'zoom-in', shortcut: '+', action: text('放大实时图像', 'Zoom in image') },
    { key: 'zoom-out', shortcut: '-', action: text('缩小实时图像', 'Zoom out image') },
    { key: 'zoom-reset', shortcut: '0', action: text('图像适应窗口', 'Reset image zoom') },
    { key: 'history', shortcut: 'H', action: text('打开历史查询', 'Open history query') },
    { key: 'alarms', shortcut: 'A', action: text('定位到活动告警区', 'Jump to active alarms') },
    { key: 'help', shortcut: 'F1 / ?', action: text('打开快捷键说明', 'Open keyboard shortcuts') },
  ];

  return (
    <Modal
      open={open}
      onCancel={onClose}
      footer={null}
      title={text('生产界面键盘快捷键', 'Production keyboard shortcuts')}
    >
      <Table
        size="small"
        pagination={false}
        dataSource={rows}
        columns={[
          {
            title: text('按键', 'Key'),
            dataIndex: 'shortcut',
            width: 140,
            render: (value: string) => <kbd style={{ fontFamily: 'ui-monospace, monospace', fontWeight: 600 }}>{value}</kbd>,
          },
          { title: text('功能', 'Action'), dataIndex: 'action' },
        ]}
      />
    </Modal>
  );
}
