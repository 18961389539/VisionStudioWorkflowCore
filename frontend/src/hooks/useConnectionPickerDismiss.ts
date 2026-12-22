import { useEffect, type RefObject } from 'react';
import type { ConnectionPicker } from '../editor/appEditorShared';

type Params = {
  connectionPicker?: ConnectionPicker;
  setConnectionPicker: (value: ConnectionPicker | undefined) => void;
  connectionPickerRef: RefObject<HTMLDivElement | null>;
};

/**
 * 连线后「添加兼容节点」浮层的关闭与焦点约束（拆分自 EditorShell）。
 * 行为与拆分前逐条一致：点击外部/Escape/窗口尺寸变化关闭，Tab 焦点困在浮层内。
 */
export function useConnectionPickerDismiss({ connectionPicker, setConnectionPicker, connectionPickerRef }: Params) {
  useEffect(() => {
    if (!connectionPicker) return;
    const dismiss = (event: PointerEvent) => {
      const target = event.target as Element;
      if (!connectionPickerRef.current?.contains(target) && !target.closest('.ant-select-dropdown')) setConnectionPicker(undefined);
    };
    const escape = (event: KeyboardEvent) => {
      if (event.key === 'Escape' && !event.defaultPrevented && !(event.target as Element).closest('.ant-select-dropdown')) setConnectionPicker(undefined);
    };
    // 浮层声明了 role="dialog"，就必须把焦点收进来并困在里面：否则键盘用户按 Tab
    // 会一路走到画布背后的节点上，按 Delete 还会删掉画布上选中的节点（快捷键此时并未让位）。
    const trapTab = (event: KeyboardEvent) => {
      if (event.key !== 'Tab' || !connectionPickerRef.current) return;
      const focusable = [...connectionPickerRef.current.querySelectorAll<HTMLElement>('button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])')]
        .filter((element) => !element.hasAttribute('disabled') && element.offsetParent !== null);
      if (focusable.length === 0) return;
      const first = focusable[0];
      const last = focusable[focusable.length - 1];
      const active = document.activeElement;
      if (!event.shiftKey && active === last) { event.preventDefault(); first.focus(); }
      else if (event.shiftKey && (active === first || !connectionPickerRef.current.contains(active))) { event.preventDefault(); last.focus(); }
    };
    const focusFrame = requestAnimationFrame(() => {
      connectionPickerRef.current?.querySelector<HTMLElement>('button, input, [tabindex]:not([tabindex="-1"])')?.focus();
    });
    const resize = () => setConnectionPicker(undefined);
    document.addEventListener('pointerdown', dismiss);
    document.addEventListener('keydown', escape);
    document.addEventListener('keydown', trapTab);
    window.addEventListener('resize', resize);
    return () => {
      cancelAnimationFrame(focusFrame);
      document.removeEventListener('pointerdown', dismiss);
      document.removeEventListener('keydown', escape);
      document.removeEventListener('keydown', trapTab);
      window.removeEventListener('resize', resize);
    };
  }, [connectionPicker, connectionPickerRef, setConnectionPicker]);
}
