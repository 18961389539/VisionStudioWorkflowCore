import type { BreakpointCondition } from '../hooks/useRunController';

const SUPPORTED_OPERATORS = ['!=', '>=', '<=', '==', '>', '<', '=', 'contains'] as const;

export const CONDITIONAL_BREAKPOINT_PRESETS: Array<{ labelZh: string; labelEn: string; expression: string }> = [
  { labelZh: '置信度 < 0.8', labelEn: 'confidence < 0.8', expression: 'result.confidence < 0.8' },
  { labelZh: '边缘数 < 2', labelEn: 'edgeCount < 2', expression: 'edgeCount < 2' },
  { labelZh: '输出为 NG', labelEn: 'output == NG', expression: 'output == NG' },
];

export function parseConditionalBreakpointExpression(
  expression: string,
  defaultNodeId = '*',
): BreakpointCondition | null {
  const text = expression.trim();
  if (!text) return null;
  for (const op of SUPPORTED_OPERATORS) {
    const idx = op === 'contains'
      ? text.toLowerCase().indexOf(' contains ')
      : text.indexOf(op);
    if (idx <= 0) continue;

    const field = text.slice(0, idx).trim();
    const offset = op === 'contains' ? idx + ' contains '.length : idx + op.length;
    const rawValue = text.slice(offset).trim().replace(/^["']|["']$/g, '');
    if (!field || !rawValue) return null;

    let nodeId = defaultNodeId || '*';
    if (field.toLowerCase() === 'nodeid' && (op === '==' || op === '=')) {
      nodeId = rawValue;
    }
    return {
      nodeId,
      field,
      operator: op === '=' ? '==' : op,
      value: rawValue,
    };
  }
  return null;
}

export function formatConditionalBreakpoint(cond: BreakpointCondition): string {
  const scope = cond.nodeId && cond.nodeId !== '*' ? `[${cond.nodeId}] ` : '';
  return `${scope}${cond.field} ${cond.operator} ${cond.value}`;
}
