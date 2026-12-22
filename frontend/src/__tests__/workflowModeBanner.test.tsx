import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { WorkflowModeBanner } from '../components/WorkflowModeBanner';

describe('WorkflowModeBanner', () => {
  it('renders the current mode and the full capability matrix', () => {
    render(<WorkflowModeBanner mode="Debug" />);

    expect(screen.getByText('运行模式：调试模式')).toBeTruthy();
    expect(screen.getByText('修改连线')).toBeTruthy();
    expect(screen.getByText('PLC 真实写入')).toBeTruthy();
    expect(screen.getByText('机器人动作')).toBeTruthy();
    // 调试模式下 PLC 写入为"受控/授权"。
    expect(screen.getAllByText('受控/授权').length).toBeGreaterThan(0);
  });

  it('shows the offline replay device-safety notice', () => {
    render(<WorkflowModeBanner mode="OfflineReplay" />);
    expect(screen.getByText('运行模式：离线回放')).toBeTruthy();
    expect(screen.getAllByText('离线回放').length).toBeGreaterThan(0);
    expect(screen.getByText(/绝不触碰真实 PLC 与机器人/)).toBeTruthy();
  });
});