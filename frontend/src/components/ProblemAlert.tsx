/**
 * 结构化错误提示（2026-12-01）。
 *
 * 正文只回答问题：发生了什么、下一步做什么；业务码/HTTP 状态/后端原文折叠在
 * “技术详情”里，关联号单独展示并可一键复制。现场反馈只需要把关联号交给工程支持，
 * 不必再从一长串技术消息里手工挑选。
 */
import { useEffect, useRef, useState } from 'react';
import { Alert, Button } from 'antd';
import type { ApiProblem } from '../services/apiErrors';
import { useI18n } from '../i18n/provider';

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

  return <Alert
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
}
