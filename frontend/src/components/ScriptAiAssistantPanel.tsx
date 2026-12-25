import { useState } from 'react';
import { Alert, Button, Checkbox, Input, Space, Tabs, Tag } from 'antd';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import type { ScriptDiagnostic } from './scriptPreviewHelpers';

export type ScriptValidationResult = {
  valid: boolean;
  diagnostics: ScriptDiagnostic[];
};

export type ScriptAiGenerateResponse = {
  source: string;
  validation: ScriptValidationResult;
  explanation: string;
  portsUsed: string[];
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
};

export type ScriptAiFixResponse = {
  fixedSource: string;
  beforeValidation: ScriptValidationResult;
  afterValidation: ScriptValidationResult;
  changes: string[];
  diffSummary: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
};

export type ScriptAiReviewFinding = {
  ruleId: string;
  severity: string;
  category: string;
  line: number;
  message: string;
  recommendation: string;
};

export type ScriptAiReviewResponse = {
  sourceSha256: string;
  riskLevel: string;
  recommendApproval: boolean;
  summary: string;
  findings: ScriptAiReviewFinding[];
  validation: ScriptValidationResult;
  auditTraceId: string;
};

type Props = {
  source: string;
  ports: readonly string[];
  diagnostics: readonly ScriptDiagnostic[];
  disabled?: boolean;
  onAdoptSource: (nextSource: string) => void;
  onJumpToLine?: (lineNumber: number) => void;
  text: (zh: string, en: string) => string;
};

function riskColor(level: string): string {
  const normalized = level.toLowerCase();
  if (normalized === 'high') return 'red';
  if (normalized === 'medium') return 'orange';
  return 'green';
}

function riskLabel(level: string, text: (zh: string, en: string) => string): string {
  const normalized = level.toLowerCase();
  if (normalized === 'high') return text('高风险 (High)', 'High risk');
  if (normalized === 'medium') return text('中风险 (Medium)', 'Medium risk');
  return text('低风险 (Low)', 'Low risk');
}

export function ScriptAiAssistantPanel({
  source,
  ports,
  diagnostics,
  disabled,
  onAdoptSource,
  onJumpToLine,
  text
}: Props) {
  const [activeTab, setActiveTab] = useState('generate');

  const [requirement, setRequirement] = useState('');
  const [includeImageInput, setIncludeImageInput] = useState(false);
  const [genBusy, setGenBusy] = useState(false);
  const [genError, setGenError] = useState<string>();
  const [genResult, setGenResult] = useState<ScriptAiGenerateResponse>();

  const [fixInstruction, setFixInstruction] = useState('');
  const [fixBusy, setFixBusy] = useState(false);
  const [fixError, setFixError] = useState<string>();
  const [fixResult, setFixResult] = useState<ScriptAiFixResponse>();

  const [reviewBusy, setReviewBusy] = useState(false);
  const [reviewError, setReviewError] = useState<string>();
  const [reviewResult, setReviewResult] = useState<ScriptAiReviewResponse>();

  const errorCount = diagnostics.filter(item => item.severity.toLowerCase() === 'error').length;

  const runGenerate = async () => {
    const trimmed = requirement.trim();
    if (!trimmed || genBusy || disabled) return;
    setGenBusy(true);
    setGenError(undefined);
    try {
      const response = await apiJson<ScriptAiGenerateResponse>(ai.scriptGenerate, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          requirement: trimmed,
          ports,
          includeImageInput,
          useAiModel: true
        }),
        errorLabel: text('AI 生成脚本失败', 'AI script generation failed')
      });
      setGenResult(response);
    } catch (error) {
      setGenError(error instanceof Error ? error.message : text('AI 生成脚本失败', 'AI script generation failed'));
    } finally {
      setGenBusy(false);
    }
  };

  const runFix = async () => {
    if (fixBusy || disabled) return;
    setFixBusy(true);
    setFixError(undefined);
    try {
      const response = await apiJson<ScriptAiFixResponse>(ai.scriptFix, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          source,
          ports,
          instruction: fixInstruction.trim() || undefined,
          useAiModel: true
        }),
        errorLabel: text('AI 修复脚本失败', 'AI script fix failed')
      });
      setFixResult(response);
    } catch (error) {
      setFixError(error instanceof Error ? error.message : text('AI 修复脚本失败', 'AI script fix failed'));
    } finally {
      setFixBusy(false);
    }
  };

  const runReview = async () => {
    if (reviewBusy) return;
    setReviewBusy(true);
    setReviewError(undefined);
    try {
      const response = await apiJson<ScriptAiReviewResponse>(ai.scriptReview, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ source }),
        errorLabel: text('AI 安全审查失败', 'AI security review failed')
      });
      setReviewResult(response);
    } catch (error) {
      setReviewError(error instanceof Error ? error.message : text('AI 安全审查失败', 'AI security review failed'));
    } finally {
      setReviewBusy(false);
    }
  };

  return (
    <section className="script-ai-panel" aria-label={text('脚本 AI 助手', 'Script AI Assistant')}>
      <Tabs
        size="small"
        activeKey={activeTab}
        onChange={setActiveTab}
        items={[
          {
            key: 'generate',
            label: text('AI 生成', 'AI Generate'),
            children: (
              <div className="script-ai-tab-body">
                <Input.TextArea
                  rows={2}
                  value={requirement}
                  disabled={disabled || genBusy}
                  onChange={e => setRequirement(e.target.value)}
                  placeholder={text(
                    '描述脚本需求，例如：读取输入端口 a 的数值并判断是否在公差范围内…',
                    'Describe script requirements, e.g. read port a and check tolerance...'
                  )}
                />
                <div className="script-ai-actions">
                  <Space size={8} wrap>
                    <Checkbox
                      checked={includeImageInput}
                      disabled={disabled || genBusy}
                      onChange={e => setIncludeImageInput(e.target.checked)}
                    >
                      {text('包含图像输入 (Image)', 'Include Image input')}
                    </Checkbox>
                    {ports.length > 0 && (
                      <span className="script-ai-ports-hint">
                        {text('自动携带端口：', 'Connected ports: ')}
                        <code>{ports.join(', ')}</code>
                      </span>
                    )}
                  </Space>
                  <Button
                    size="small"
                    type="primary"
                    loading={genBusy}
                    disabled={disabled || genBusy || !requirement.trim()}
                    onClick={() => void runGenerate()}
                  >
                    {text('生成预览', 'Generate preview')}
                  </Button>
                </div>
                {genError && <Alert type="error" showIcon title={genError} />}
                {genResult && (
                  <div className="script-ai-result">
                    <div className="script-ai-result-meta">
                      <Space size={6} wrap>
                        <Tag color={genResult.validation?.valid ? 'green' : 'orange'}>
                          {genResult.validation?.valid
                            ? text('静态校验通过', 'Validation passed')
                            : text('存在诊断', 'Has diagnostics')}
                        </Tag>
                        <Tag>{genResult.modelVersion}</Tag>
                        <span>{genResult.explanation}</span>
                      </Space>
                      <Button
                        size="small"
                        type="primary"
                        disabled={disabled}
                        onClick={() => onAdoptSource(genResult.source)}
                      >
                        {text('采纳到编辑器', 'Adopt into editor')}
                      </Button>
                    </div>
                    <pre className="script-ai-code-preview"><code>{genResult.source}</code></pre>
                  </div>
                )}
              </div>
            )
          },
          {
            key: 'fix',
            label: errorCount > 0
              ? `${text('AI 修复', 'AI Fix')} (${errorCount})`
              : text('AI 修复', 'AI Fix'),
            children: (
              <div className="script-ai-tab-body">
                <div className="script-ai-status-line">
                  {diagnostics.length > 0
                    ? text(
                        `当前检测到 ${errorCount} 个编译错误（共 ${diagnostics.length} 条诊断）。`,
                        `Detected ${errorCount} compile errors (${diagnostics.length} diagnostics total).`
                      )
                    : text(
                        '当前未检测到编译错误，可输入指令请求修复或优化脚本。',
                        'No compile errors detected; optionally provide an instruction to fix or refine.'
                      )}
                </div>
                <div className="script-ai-actions">
                  <Input
                    size="small"
                    value={fixInstruction}
                    disabled={disabled || fixBusy}
                    onChange={e => setFixInstruction(e.target.value)}
                    placeholder={text('可选：补充修复说明', 'Optional: fix instruction')}
                    style={{ flex: 1, minWidth: 180 }}
                  />
                  <Button
                    size="small"
                    type="primary"
                    loading={fixBusy}
                    disabled={disabled || fixBusy}
                    onClick={() => void runFix()}
                  >
                    {text('生成修复候选', 'Generate fix')}
                  </Button>
                </div>
                {fixError && <Alert type="error" showIcon title={fixError} />}
                {fixResult && (
                  <div className="script-ai-result">
                    <div className="script-ai-result-meta">
                      <Space size={6} wrap>
                        <Tag color={fixResult.afterValidation?.valid ? 'green' : 'orange'}>
                          {text(
                            `诊断 ${fixResult.beforeValidation?.diagnostics?.length ?? 0} → ${fixResult.afterValidation?.diagnostics?.length ?? 0}`,
                            `Diagnostics ${fixResult.beforeValidation?.diagnostics?.length ?? 0} → ${fixResult.afterValidation?.diagnostics?.length ?? 0}`
                          )}
                        </Tag>
                        <span>{fixResult.diffSummary}</span>
                      </Space>
                      <Button
                        size="small"
                        type="primary"
                        disabled={disabled}
                        onClick={() => onAdoptSource(fixResult.fixedSource)}
                      >
                        {text('采纳修复', 'Adopt fix')}
                      </Button>
                    </div>
                    {fixResult.changes?.length > 0 && (
                      <ul className="script-ai-changes">
                        {fixResult.changes.map((item, idx) => <li key={idx}>{item}</li>)}
                      </ul>
                    )}
                    <pre className="script-ai-code-preview"><code>{fixResult.fixedSource}</code></pre>
                  </div>
                )}
              </div>
            )
          },
          {
            key: 'review',
            label: text('安全审查', 'Security Review'),
            children: (
              <div className="script-ai-tab-body">
                <div className="script-ai-actions">
                  <span className="script-ai-status-line">
                    {text(
                      '只读静态安全审查（死循环、阻塞节拍、危险系统调用、空值检查），供审批前参考。',
                      'Read-only static security review (infinite loops, blocking calls, dangerous APIs, null checks) before approval.'
                    )}
                  </span>
                  <Button
                    size="small"
                    type="primary"
                    loading={reviewBusy}
                    disabled={reviewBusy}
                    onClick={() => void runReview()}
                  >
                    {text('执行安全审查', 'Run security review')}
                  </Button>
                </div>
                {reviewError && <Alert type="error" showIcon title={reviewError} />}
                {reviewResult && (
                  <div className="script-ai-result">
                    <div className="script-ai-result-meta">
                      <Space size={6} wrap>
                        <Tag color={riskColor(reviewResult.riskLevel)}>
                          {riskLabel(reviewResult.riskLevel, text)}
                        </Tag>
                        <Tag color={reviewResult.recommendApproval ? 'green' : 'red'}>
                          {reviewResult.recommendApproval
                            ? text('建议允许审批', 'Recommended for approval')
                            : text('建议拦截复核', 'Review / block recommended')}
                        </Tag>
                        <span>{reviewResult.summary}</span>
                      </Space>
                    </div>
                    {reviewResult.findings.length === 0 ? (
                      <div className="script-ai-empty">
                        {text('未发现安全或节拍风险项。', 'No security or cycle-time risks found.')}
                      </div>
                    ) : (
                      <div className="script-ai-findings">
                        {reviewResult.findings.map((finding, idx) => (
                          <div key={`${finding.ruleId}-${finding.line}-${idx}`} className="script-ai-finding">
                            <div className="script-ai-finding-head">
                              <Space size={6} wrap>
                                <Tag color={riskColor(finding.severity)}>{finding.severity}</Tag>
                                <code>{finding.ruleId}</code>
                                {onJumpToLine ? (
                                  <Button
                                    type="link"
                                    size="small"
                                    onClick={() => onJumpToLine(finding.line)}
                                    style={{ padding: 0, height: 'auto' }}
                                  >
                                    {text(`第 ${finding.line} 行`, `Line ${finding.line}`)}
                                  </Button>
                                ) : (
                                  <span>{text(`第 ${finding.line} 行`, `Line ${finding.line}`)}</span>
                                )}
                              </Space>
                            </div>
                            <div className="script-ai-finding-msg">{finding.message}</div>
                            {finding.recommendation && (
                              <div className="script-ai-finding-rec">
                                {text('建议：', 'Recommendation: ')}{finding.recommendation}
                              </div>
                            )}
                          </div>
                        ))}
                      </div>
                    )}
                  </div>
                )}
              </div>
            )
          }
        ]}
      />
    </section>
  );
}
