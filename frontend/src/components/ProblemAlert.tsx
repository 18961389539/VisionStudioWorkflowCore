/**
 * 结构化错误提示（2026-12-01）。
 *
 * 正文只回答问题：发生了什么、下一步做什么；业务码/HTTP 状态/后端原文折叠在
 * “技术详情”里，关联号单独展示并可一键复制。现场反馈只需要把关联号交给工程支持，
 * 不必再从一长串技术消息里手工挑选。
 */
import { useEffect, useRef, useState } from 'react';
import { Alert, Button, Modal } from 'antd';
import type { ApiProblem } from '../services/apiErrors';
import { useI18n } from '../i18n/provider';
import { APP_VERSION } from '../domain/version';

type Props = {
  title: string;
  problem: ApiProblem;
  type?: 'error' | 'warning' | 'info';
  onRetry?: () => void;
  retrying?: boolean;
  className?: string;
};

async function copyText(value: string): Promise<boolean> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(value);
      return true;
    }
  } catch {
    // 非安全上下文或权限被拒时走下面的兼容路径。
  }
  try {
    const textarea = document.createElement('textarea');
    textarea.value = value;
    textarea.style.position = 'fixed';
    textarea.style.opacity = '0';
    document.body.appendChild(textarea);
    textarea.select();
    const copied = document.execCommand('copy');
    textarea.remove();
    return copied;
  } catch {
    return false;
  }
}

export default function ProblemAlert({ title, problem, type = 'error', onRetry, retrying = false, className }: Props) {
  const { lang } = useI18n();
  const [copied, setCopied] = useState(false);
  const [summaryOpen, setSummaryOpen] = useState(false);
  const [summaryCopied, setSummaryCopied] = useState(false);
  const timer = useRef<number | undefined>(undefined);
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);

  useEffect(() => () => {
    if (timer.current !== undefined) window.clearTimeout(timer.current);
  }, []);

  const copyCorrelation = async () => {
    if (!problem.correlationId) return;
    const ok = await copyText(problem.correlationId);
    if (!ok) return;
    setCopied(true);
    if (timer.current !== undefined) window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => setCopied(false), 1_500);
  };
  // 支持摘要只包含定位问题所需的字段：版本、时间、关联号、错误码、结论与下一步。
  // 不包含图像、令牌、文件路径、参数明文或原始日志；复制前在弹窗里可先核对。
  const supportSummary = [
    `VisionStudio V${APP_VERSION}`,
    `time=${new Date().toISOString()}`,
    problem.correlationId ? `correlationId=${problem.correlationId}` : '',
    problem.code ? `code=${problem.code}` : '',
    problem.status !== undefined ? `httpStatus=${problem.status}` : '',
    `whatHappened=${problem.whatHappened[lang]}`,
    problem.nextStep[lang] ? `nextStep=${problem.nextStep[lang]}` : '',
  ].filter(Boolean).join('\n');
  const copySummary = async () => {
    const ok = await copyText(supportSummary);
    if (!ok) return;
    setSummaryCopied(true);
    if (timer.current !== undefined) window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => setSummaryCopied(false), 1_500);
  };

  const alert = <Alert
    className={className}
    type={type}
    showIcon
    title={title}
    description={<div>
      <div>{problem.whatHappened[lang]}</div>
      {problem.nextStep[lang] && <div style={{ marginTop: 4 }}>{problem.nextStep[lang]}</div>}
      {problem.correlationId && <div style={{ marginTop: 8, display: 'flex', alignItems: 'center', gap: 4, flexWrap: 'wrap' }}>
        <span>{text('关联号：', 'Correlation ID: ')}<code>{problem.correlationId}</code></span>
        <Button size="small" type="link" onClick={() => void copyCorrelation()}>
          {copied ? text('已复制', 'Copied') : text('复制', 'Copy')}
        </Button>
        <Button size="small" type="link" onClick={() => setSummaryOpen(true)}>{text('支持摘要', 'Support summary')}</Button>
      </div>}
      {(problem.technical || problem.code || problem.status !== undefined) && <details style={{ marginTop: 8 }}>
        <summary style={{ cursor: 'pointer', color: 'var(--vs-text-3)' }}>{text('技术详情', 'Technical details')}</summary>
        <div style={{ marginTop: 4, fontSize: 12, color: 'var(--vs-text-3)', display: 'grid', gap: 2 }}>
          {problem.code && <div>{text('错误码：', 'Code: ')}<code>{problem.code}</code></div>}
          {problem.status !== undefined && <div>{text('HTTP 状态：', 'HTTP status: ')}{problem.status}</div>}
          {problem.technical && <pre style={{ margin: 0, whiteSpace: 'pre-wrap', wordBreak: 'break-word' }}>{problem.technical}</pre>}
        </div>
      </details>}
    </div>}
    action={onRetry
      ? <Button size="small" ghost type="primary" loading={retrying} onClick={onRetry}>{text('重试', 'Retry')}</Button>
      : undefined}
  />;
  return <>
    {alert}
    <Modal open={summaryOpen} title={text('支持摘要（可先核对再复制）', 'Support summary (review before copying)')}
      width={520} onCancel={() => setSummaryOpen(false)}
      footer={[
        <Button key="close" onClick={() => setSummaryOpen(false)}>{text('关闭', 'Close')}</Button>,
        <Button key="copy" type="primary" onClick={() => void copySummary()}>
          {summaryCopied ? text('已复制', 'Copied') : text('复制摘要', 'Copy summary')}
        </Button>,
      ]}>
      <p style={{ marginTop: 0, fontSize: 12, color: 'var(--vs-text-4)' }}>
        {text('仅包含版本、时间、关联号、错误码和结论，不含图像、令牌、文件路径或原始日志。', 'Contains version, time, correlation ID, code and conclusion only; no images, tokens, paths or raw logs.')}
      </p>
      <pre className="support-summary-text">{supportSummary}</pre>
    </Modal>
  </>;
}
