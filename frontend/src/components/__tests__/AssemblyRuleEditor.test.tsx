import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, cleanup } from '@testing-library/react';
import { AssemblyRuleEditor } from '../AssemblyRuleEditor';
import { I18nProvider } from '../../i18n/provider';

afterEach(() => cleanup());

const refJson = JSON.stringify({
  schemaVersion: 1,
  frame: 'Workpiece',
  unit: 'mm',
  items: [
    { id: 'P01', x: 0, y: 0 },
    { id: 'P02', x: 2.54, y: 0 },
    { id: 'P03', x: 5.08, y: 0 },
  ],
});

describe('AssemblyRuleEditor', () => {
  it('supports point selection and batch adjacent rule creation', () => {
    const onChange = vi.fn();
    render(
      <I18nProvider>
        <AssemblyRuleEditor
          rulesJson={JSON.stringify({ schemaVersion: 1, frame: 'Workpiece', unit: 'mm', rules: [] })}
          referenceJson={refJson}
          onChange={onChange}
        />
      </I18nProvider>,
    );

    fireEvent.click(screen.getByText(/相邻批量建规则|Add Batch Rule/i));
    expect(onChange).toHaveBeenCalledTimes(1);
    const updated = JSON.parse(onChange.mock.calls[0][0] as string);
    expect(updated.rules).toHaveLength(1);
    expect(updated.rules[0].kind).toBe('position');
    expect(updated.rules[0].ids).toEqual(['P01', 'P02', 'P03']);
  });

  it('rejects unit mismatch without mutating recipe and locates violations on click', () => {
    const onChange = vi.fn();
    const onSelectViolationId = vi.fn();
    render(
      <I18nProvider>
        <AssemblyRuleEditor
          rulesJson={JSON.stringify({ schemaVersion: 1, frame: 'Workpiece', unit: 'px', rules: [] })}
          referenceJson={refJson}
          violationsJson={JSON.stringify({ items: [{ ruleId: 'R3', objectId: 'P02' }] })}
          onChange={onChange}
          onSelectViolationId={onSelectViolationId}
        />
      </I18nProvider>,
    );

    expect(screen.getByText(/单位冲突|Unit mismatch/i)).toBeTruthy();
    fireEvent.click(screen.getByText(/相邻批量建规则|Add Batch Rule/i));
    expect(onChange).not.toHaveBeenCalled();
    expect(screen.getByTestId('assembly-rule-compile-errors')).toBeTruthy();

    fireEvent.click(screen.getByText('R3: P02'));
    expect(onSelectViolationId).toHaveBeenCalledWith('P02');
  });
});
