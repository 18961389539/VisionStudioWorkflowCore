/**
 * 统一的 API 错误消息适配器（2026-12-01 重构）。
 *
 * 之前各面板各自解析 ProblemDetails，多数只取 detail/title，把业务码和关联号
 * 拼在正文里；操作员看到的是"PLC disconnected"，既不知道下一步做什么，也拿不到
 * 可复制的关联号。现在统一为三件事：
 *   1. 正文保留后端的具体原因（"发生了什么"），并按业务码/HTTP 状态补上"下一步做什么"；
 *   2. 标题、业务码、HTTP 状态保留在 ApiProblem 里，由 ProblemAlert 折叠展示；
 *   3. 关联号单独渲染与复制，正文不再混入支持信息。
 *
 * 约束：本函数只负责呈现，不自动重试危险写入；未知业务码保留后端原文，
 * 只补通用下一步，避免把"没见过的错误"吞成一句通用提示。
 */
import { getInitialLang, type Lang } from '../i18n';

export interface ProblemDetailsLike {
  detail?: unknown;
  error?: unknown;
  title?: unknown;
  code?: unknown;
  correlationId?: unknown;
  retryable?: unknown;
}

export type Bilingual = { zh: string; en: string };
export type ApiProblem = {
  /** 后端的具体原因（未知业务码时同样保留原文） */
  whatHappened: Bilingual;
  /** 按业务码/状态给出的下一步建议 */
  nextStep: Bilingual;
  /** 后端 title（与 detail 不同时），供"技术详情"折叠展示 */
  technical?: string;
  code?: string;
  correlationId?: string;
  status?: number;
  retryable?: boolean;
};

const text = (zh: string, en: string): Bilingual => ({ zh, en });
const empty = text('', '');

const validation = text('请检查填写项与文件格式后重试。', 'Check the fields and file format, then retry.');
const unauthorized = text('请重新登录；若提示锁定，请等待解锁窗口或联系管理员。', 'Sign in again; if locked, wait for the unlock window or contact an administrator.');
const forbidden = text('请联系管理员授权后重试。', 'Ask an administrator for access, then retry.');
const notFound = text('请刷新列表确认当前版本后重试。', 'Refresh the list to confirm the current version, then retry.');
const conflict = text('请先刷新状态、完成前置步骤；发布配方时按提示确认节点成熟度。', 'Refresh the state and complete the prerequisite steps first; when publishing a recipe, confirm node maturity as prompted.');
const unavailable = text('请检查连接，稍后重试；持续出现请联系设备工程师。', 'Check the connection and retry later; if it persists, contact the equipment engineer.');
const maintenance = text('请稍后重试；需要修改配置时请在生产管理端操作。', 'Retry later; use the production management host to change configuration.');
const csrf = text('请刷新页面后重试；通过反向代理访问时请检查代理配置。', 'Refresh the page and retry; behind a reverse proxy, check the proxy configuration.');
const internal = text('请重试；若持续失败，请把关联号交给工程支持。', 'Retry; if it keeps failing, give the correlation ID to engineering support.');
const genericNextStep = text('请重试；若持续失败，请把关联号交给工程支持。', 'Retry; if it keeps failing, give the correlation ID to engineering support.');
const correlationLabel = text('关联号', 'Correlation ID');

/** 业务码统一小写比较；新增后端 code 时同步补到这里。 */
const guidanceByCode: Record<string, Bilingual> = {
  validation_error: validation,
  invalid_argument: validation,
  invalid_format: validation,
  invalid_json: validation,
  unauthorized,
  account_locked: unauthorized,
  forbidden,
  not_found: notFound,
  conflict,
  invalid_state: conflict,
  storage_conflict: conflict,
  node_maturity_ack_required: conflict,
  device_unavailable: unavailable,
  network_unavailable: unavailable,
  dependency_unavailable: unavailable,
  timeout: unavailable,
  storage_busy: unavailable,
  storage_maintenance: maintenance,
  restart_required: maintenance,
  runtime_only: maintenance,
  csrf_origin_rejected: csrf,
  internal_error: internal,
  idempotency_key_required: validation,
  idempotency_key_invalid: validation,
  idempotency_key_conflict: conflict,
  idempotency_in_progress: unavailable,
  critical_action_confirm_required: conflict,
  critical_action_approval_required: conflict,
  critical_action_denied: forbidden,
  unsupported_api_version: validation,
  task_not_found: notFound,
  rate_limited: unavailable
};

const guidanceByStatus: Record<number, Bilingual> = {
  400: validation,
  401: unauthorized,
  403: forbidden,
  404: notFound,
  409: conflict,
  429: unauthorized,
  503: unavailable
};

function guidanceFor(code?: string, status?: number): Bilingual | undefined {
  if (code) {
    const found = guidanceByCode[code.trim().toLowerCase()];
    if (found) return found;
  }
  if (status !== undefined) {
    if (guidanceByStatus[status]) return guidanceByStatus[status];
    if (status >= 500) return internal;
  }
  return undefined;
}

const pick = (value: unknown): string | undefined =>
  typeof value === 'string' && value.trim() ? value.trim() : undefined;

/** 把 ProblemDetails 响应体归一为可展示结构；未知业务码保留后端原文。 */
export function problemFromPayload(payload: unknown, fallback: string, status?: number): ApiProblem {
  if (payload == null || typeof payload !== 'object') {
    return { whatHappened: text(fallback, fallback), nextStep: genericNextStep, status };
  }
  const p = payload as ProblemDetailsLike;
  const detail = pick(p.detail) ?? pick(p.error) ?? pick(p.title) ?? fallback;
  const title = pick(p.title);
  const code = pick(p.code);
  const correlationId = pick(p.correlationId);
  const retryable = typeof p.retryable === 'boolean' ? p.retryable : undefined;
  return {
    whatHappened: text(detail, detail),
    nextStep: guidanceFor(code, status) ?? genericNextStep,
    technical: title && title !== detail ? title : undefined,
    code,
    correlationId,
    status,
    retryable
  };
}

/** 特殊字符按语言选择括号；英文界面不出现全角标点。 */
function metadataSuffix(problem: ApiProblem, lang: Lang): string {
  const annotations: string[] = [];
  if (problem.code) annotations.push(problem.code);
  if (problem.correlationId) annotations.push(`${correlationLabel[lang]} ${problem.correlationId}`);
  if (annotations.length === 0) return '';
  return lang === 'zh' ? `（${annotations.join(' · ')}）` : ` (${annotations.join(' · ')})`;
}

/** 面向 toast/日志的单行文案：具体原因 + 下一步，末尾附业务码/关联号。 */
export function formatProblemForToast(problem: ApiProblem, lang: Lang): string {
  const what = problem.whatHappened[lang];
  const next = problem.nextStep[lang];
  return `${what}${next ? ` ${next}` : ''}${metadataSuffix(problem, lang)}`;
}

/**
 * 从既有错误字符串中拆出业务码/关联号/HTTP 状态。
 *
 * 兼容两种写法：
 *   - 新：`PLC disconnected 请检查连接…（device_unavailable · 关联号 req-42）`
 *   - 旧/自定义：`读取失败（HTTP 503）`
 * 只有末尾括号里出现关联号、HTTP 状态或形似业务码的 token 时才拆分，
 * 避免把正文里的普通括号误判成元数据。正文原样保留，不重复补下一步。
 */
export function parseProblemMessage(message: string): ApiProblem {
  const match = message.match(/^(.*)（([^（）]*)）$/s) ?? message.match(/^(.*) \(([^()]*)\)$/s);
  if (!match) return { whatHappened: text(message, message), nextStep: empty };

  const tokens = match[2].split(' · ').map((token) => token.trim()).filter(Boolean);
  const correlationPrefixes = [`${correlationLabel.zh} `, `${correlationLabel.en} `];
  let code: string | undefined;
  let correlationId: string | undefined;
  let status: number | undefined;
  for (const token of tokens) {
    const prefix = correlationPrefixes.find((value) => token.toLowerCase().startsWith(value.toLowerCase()));
    if (prefix) { correlationId = token.slice(prefix.length).trim(); continue; }
    const httpStatus = token.match(/^HTTP\s+(\d{3})$/i);
    if (httpStatus) { status = Number(httpStatus[1]); continue; }
    if (/^[A-Za-z][A-Za-z0-9_.-]*$/.test(token)) code = token;
  }
  if (!code && !correlationId && status === undefined) {
    return { whatHappened: text(message, message), nextStep: empty };
  }

  const human = match[1].trim();
  const guidance = guidanceFor(code, status);
  const alreadyHasNext = guidance !== undefined && (human.includes(guidance.zh) || human.includes(guidance.en));
  return {
    whatHappened: text(human, human),
    nextStep: guidance && !alreadyHasNext ? guidance : empty,
    code,
    correlationId,
    status
  };
}

/** 尽力读取错误响应体；非 JSON（网关错误页等）时退化为 null。 */
export async function readErrorPayload(response: Response): Promise<unknown> {
  try {
    return await response.json();
  } catch {
    return null;
  }
}

export function apiErrorMessage(payload: unknown, fallback: string, lang: Lang = getInitialLang()): string {
  return formatProblemForToast(problemFromPayload(payload, fallback), lang);
}

export async function responseErrorMessage(response: Response, fallback: string, lang: Lang = getInitialLang()): Promise<string> {
  return apiErrorMessage(await readErrorPayload(response), fallback, lang);
}

/** 需要结构化展示（技术详情折叠、关联号复制）时用这个入口。 */
export async function responseProblem(response: Response, fallback: string): Promise<ApiProblem> {
  return problemFromPayload(await readErrorPayload(response), fallback, response.status);
}
