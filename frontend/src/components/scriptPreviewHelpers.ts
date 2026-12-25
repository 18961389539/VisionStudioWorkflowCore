export type ScriptDiagnostic = {
  line: number;
  column: number;
  severity: string;
  code: string;
  message: string;
};

export type ScriptPreviewValue = {
  type: string;
  display: string;
  value?: unknown;
};

/** 节点测试结果中与 script.csharp 相关的精简视图，由配置弹窗从 RunResult 提取。 */
export type ScriptPreviewReport = {
  success: boolean;
  error?: string | null;
  durationMs: number;
  summary: Record<string, unknown>;
  inputs?: Record<string, ScriptPreviewValue> | null;
  outputs?: Record<string, ScriptPreviewValue> | null;
  imageUrl?: string;
  receivedAt?: string;
  stale?: boolean;
  draft?: boolean;
};

/** 预览面板只展示脚本实际写出的标量结果；diagnostics 是字符串化端口，放进表格只会干扰阅读。 */
export const PREVIEW_OUTPUT_PORTS = new Set(['result', 'number', 'text', 'boolean', 'json']);

export function previewNumber(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

export function previewText(value: unknown): string | undefined {
  return typeof value === 'string' && value.length > 0 ? value : undefined;
}

export function previewLogs(value: unknown): string[] {
  return Array.isArray(value) ? value.filter((line): line is string => typeof line === 'string') : [];
}

export function previewValueText(item: ScriptPreviewValue): string {
  if (item.display) return item.display;
  if (item.value === null || item.value === undefined) return '—';
  return typeof item.value === 'object' ? JSON.stringify(item.value) : String(item.value);
}

/** 运行时错误里的原始行号：generic 异常用 "at line N"，ScriptUserException 用 "(line N)"。 */
export function runtimeErrorLine(error?: string | null): number | undefined {
  const match = error?.match(/\bline (\d+)\b/i);
  return match ? Number(match[1]) : undefined;
}
