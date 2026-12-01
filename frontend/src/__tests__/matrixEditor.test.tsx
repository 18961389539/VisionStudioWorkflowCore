import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import MatrixEditor from '../components/MatrixEditor';

/**
 * 矩阵编辑器（2026-12-01）。
 * 该组件把 JSON 契约与有界表格相互转换：此前 0% 覆盖，但解析失败、非等宽、
 * 超界矩阵、行列表格尺寸调整和单元格编辑都会改变持久化 JSON，必须有护栏。
 */

const label = '相机矩阵';

function renderEditor(props: Partial<Parameters<typeof MatrixEditor>[0]> = {}) {
  const onChange = vi.fn();
  const view = render(<MatrixEditor value="[[1,0],[0,1]]" label={label} onChange={onChange} {...props} />);
  return { ...view, onChange };
}

beforeEach(() => {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* jsdom 无布局 */ }
    disconnect() { /* jsdom 无布局 */ }
  });
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

describe('MatrixEditor 表格编辑', () => {
  it('合法矩阵默认渲染有界表格，并显示行列数', () => {
    renderEditor();
    expect(screen.getByText('2 行 × 2 列')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'JSON 编辑' })).toBeInTheDocument();
    expect(screen.getByLabelText(`${label}数值表`)).toBeInTheDocument();
    expect(screen.getByLabelText(`${label}第1行第1列`)).toHaveValue('1');
    expect(screen.getByLabelText(`${label}第2行第2列`)).toHaveValue('1');
  });

  it('调整列数按新尺寸补零并保持其余数值', () => {
    const { onChange } = renderEditor();
    fireEvent.change(screen.getByLabelText(`${label}列数`), { target: { value: '3' } });
    expect(onChange).toHaveBeenCalledWith('[[1,0,0],[0,1,0]]');
  });

  it('编辑单元格只替换对应位置的值', () => {
    const { onChange } = renderEditor();
    fireEvent.change(screen.getByLabelText(`${label}第2行第1列`), { target: { value: '5' } });
    expect(onChange).toHaveBeenCalledWith('[[1,0],[5,1]]');
  });

  it('可在表格与 JSON 之间切换，JSON 编辑直接回传文本', () => {
    const { onChange } = renderEditor();
    fireEvent.click(screen.getByRole('button', { name: 'JSON 编辑' }));
    const textarea = screen.getByLabelText(`${label} JSON`);
    expect(textarea).toHaveValue('[[1,0],[0,1]]');
    expect(screen.getByRole('button', { name: '表格编辑' })).toBeInTheDocument();

    fireEvent.change(textarea, { target: { value: '[[2]]' } });
    expect(onChange).toHaveBeenCalledWith('[[2]]');
  });
});

describe('MatrixEditor 非法输入与禁用状态', () => {
  it.each([
    ['非 JSON 文本', 'not-json'],
    ['空数组', '[]'],
    ['非等宽行', '[[1,2],[3]]'],
    ['包含非有限数字', '[[1,"x"]]']
  ])('%s 回落为 JSON 编辑并提示格式要求', (_name, value) => {
    renderEditor({ value });
    expect(screen.getByRole('button', { name: '表格编辑' })).toBeInTheDocument();
    expect(screen.getByLabelText(`${label} JSON`)).toHaveValue(value);
    expect(screen.getByText(/需要非空、等宽且仅含有限数字的二维数组/)).toBeInTheDocument();
  });

  it('超过 20 行或 20 列时使用 JSON 编辑并给出说明', () => {
    const matrix = JSON.stringify(Array.from({ length: 21 }, () => Array.from({ length: 3 }, () => 0)));
    renderEditor({ value: matrix });
    expect(screen.getByRole('button', { name: '表格编辑' })).toBeInTheDocument();
    expect(screen.getByText('超过 20 行或 20 列时使用 JSON 编辑。')).toBeInTheDocument();
  });

  it('禁用时表格控件与 JSON 文本框均不可编辑', () => {
    const { rerender, onChange } = renderEditor({ disabled: true });
    expect(screen.getByRole('button', { name: 'JSON 编辑' })).toBeDisabled();
    expect(screen.getByLabelText(`${label}行数`)).toBeDisabled();
    expect(screen.getByLabelText(`${label}第1行第1列`)).toBeDisabled();

    rerender(<MatrixEditor value="bad" label={label} disabled onChange={onChange} />);
    expect(screen.getByLabelText(`${label} JSON`)).toBeDisabled();
  });
});
