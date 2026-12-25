import { useState } from 'react';
import { Alert, Button, Card, Col, Descriptions, Empty, Input, InputNumber, Row, Space, Tag, Typography } from 'antd';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import type { AiWorkflowRefactorResult, WorkflowDraftResult } from '../domain/aiAssistant';
import type { WorkflowPayload } from '../domain/types';
import { computeWorkflowDiffSummary } from './aiAssistantSupport';

type Props = {
  text: (zh: string, en: string) => string;
  requirement: string;
  setRequirement: (value: string) => void;
  holeCount: number | null;
  setHoleCount: (value: number | null) => void;
  cameraId: string;
  setCameraId: (value: string) => void;
  drafting: boolean;
  draft?: WorkflowDraftResult;
  draftError?: string;
  runDraft: () => void;
  applyDraft: () => void;
  createPlanForDraft?: (draftId: string) => void;
  currentWorkflow?: WorkflowPayload;
};

export default function AiWorkflowDraftTab({
  text, requirement, setRequirement, holeCount, setHoleCount, cameraId, setCameraId,
  drafting, draft, draftError, runDraft, applyDraft, createPlanForDraft, currentWorkflow
}: Props) {
  const [refactoring, setRefactoring] = useState(false);
  const [refactorResult, setRefactorResult] = useState<AiWorkflowRefactorResult>();
  const [refactorError, setRefactorError] = useState<string>();

  const runRefactor = async () => {
    if (!requirement.trim()) return;
    setRefactoring(true);
    setRefactorError(undefined);
    try {
      const res = await apiJson<AiWorkflowRefactorResult>(ai.workflowRefactor, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          instruction: requirement.trim(),
          currentWorkflow,
          cameraId: cameraId.trim() || undefined,
          useAiModel: true
        }),
        errorLabel: text('工作流智能重构失败', 'Workflow refactor failed')
      });
      setRefactorResult(res);
    } catch (err) {
      setRefactorError(err instanceof Error ? err.message : text('工作流智能重构失败', 'Workflow refactor failed'));
    } finally {
      setRefactoring(false);
    }
  };
  return <Row gutter={10}>
    <Col span={10}>
      <Card size="small" title={text('描述检测需求', 'Describe the inspection')}>
        <Input.TextArea rows={5} value={requirement} onChange={(event) => setRequirement(event.target.value)} />
        <Space style={{ marginTop: 8 }} wrap>
          <InputNumber min={1} max={8} placeholder={text('孔数（可选）', 'Hole count (optional)')} value={holeCount} onChange={setHoleCount} />
          <Input style={{ width: 180 }} placeholder={text('相机 ID（可选）', 'Camera ID (optional)')} value={cameraId} onChange={(event) => setCameraId(event.target.value)} />
          <Button type="primary" loading={drafting} onClick={runDraft}>{text('生成候选流程', 'Generate draft')}</Button>
          {currentWorkflow && <Button loading={refactoring} onClick={() => void runRefactor()}>
            {text('智能重构当前流程', 'Refactor current flow')}
          </Button>}
        </Space>
        <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
          {text('生成结果必须通过现有编译器校验；示例公差与像素单位会作为假设列在结果中。',
            'The result must pass the existing compiler; example tolerances and pixel units are listed as assumptions.')}
        </Typography.Paragraph>
        {draftError && <Alert type="error" showIcon title={draftError} />}
        {refactorError && <Alert type="error" showIcon style={{ marginTop: 6 }} title={refactorError} />}
        {refactorResult && (() => {
          const diff = computeWorkflowDiffSummary(currentWorkflow, refactorResult.candidateWorkflow);
          return <Card size="small" type="inner" style={{ marginTop: 8 }}
            title={text('智能重构结果（已过编译器校验）', 'Refactor result (compiler verified)')}>
            <Space direction="vertical" style={{ width: '100%' }} size={6}>
              <Space wrap>
                <Tag color={refactorResult.validation.passed ? 'green' : 'red'}>
                  {refactorResult.validation.passed ? 'Passed' : 'Failed'}
                </Tag>
                <Tag>{refactorResult.providerId} / {refactorResult.modelVersion}</Tag>
                {diff && <>
                  {diff.addedNodes.length > 0 && <Tag color="green">+{diff.addedNodes.length} {text('新增', 'added')}</Tag>}
                  {diff.modifiedNodes.length > 0 && <Tag color="blue">~{diff.modifiedNodes.length} {text('修改', 'modified')}</Tag>}
                  {diff.removedNodes.length > 0 && <Tag color="red">-{diff.removedNodes.length} {text('移除', 'removed')}</Tag>}
                </>}
              </Space>
              <ul className="ai-findings">{refactorResult.appliedOperations.map((op) => <li key={op}>{op}</li>)}</ul>
              {diff && (diff.addedNodes.length > 0 || diff.modifiedNodes.length > 0 || diff.removedNodes.length > 0) && (
                <div className="ai-diff-summary">
                  {diff.addedNodes.map((n) => <div key={`add-${n}`}><Tag color="green">+</Tag>{n}</div>)}
                  {diff.modifiedNodes.map((n) => <div key={`mod-${n}`}><Tag color="blue">~</Tag>{n}</div>)}
                  {diff.removedNodes.map((n) => <div key={`rem-${n}`}><Tag color="red">-</Tag>{n}</div>)}
                </div>
              )}
              {createPlanForDraft && <Button type="primary" size="small" disabled={!refactorResult.validation.passed}
                onClick={() => createPlanForDraft(refactorResult.suggestionId)}>
                {text('将重构结果生成修改计划', 'Create safety plan from refactor')}
              </Button>}
            </Space>
          </Card>;
        })()}
      </Card>
    </Col>
    <Col span={14}>
      <Card size="small" title={text('候选流程', 'Candidate workflow')}>
        {!draft && <Empty description={text('输入需求后生成候选流程', 'Generate a draft from the requirement')} />}
        {draft && <>
          <Descriptions size="small" column={2} bordered>
            <Descriptions.Item label={text('名称', 'Name')}>{draft.name}</Descriptions.Item>
            <Descriptions.Item label={text('节点数', 'Nodes')}>{draft.workflow.nodes.length}</Descriptions.Item>
            <Descriptions.Item label={text('编译校验', 'Compile')}>
              <Tag color={draft.validation.status === 'Passed' ? 'green' : 'red'}>{draft.validation.status}</Tag>
            </Descriptions.Item>
            <Descriptions.Item label={text('草案编号', 'Draft')}>{draft.draftId}</Descriptions.Item>
          </Descriptions>
          {draft.validation.errors.length > 0 && <Alert type="error" showIcon style={{ marginTop: 8 }}
            title={text('编译失败', 'Compile failed')} description={<ul>{draft.validation.errors.map((item) => <li key={item}>{item}</li>)}</ul>} />}
          {draft.validation.warnings.length > 0 && <Alert type="warning" showIcon style={{ marginTop: 8 }}
            title={text('编译警告', 'Compile warnings')} description={<ul>{draft.validation.warnings.map((item) => <li key={item}>{item}</li>)}</ul>} />}
          <Typography.Text strong>{text('生成步骤', 'Steps')}</Typography.Text>
          <ol className="ai-steps">{draft.steps.map((step) => <li key={step}>{step}</li>)}</ol>
          <Typography.Text strong>{text('假设（必须核实）', 'Assumptions (must verify)')}</Typography.Text>
          <ul className="ai-findings">{draft.assumptions.map((assumption) => <li key={assumption.code}>{assumption.message}</li>)}</ul>
          <Typography.Text strong>{text('应用前确认项', 'Required confirmations')}</Typography.Text>
          <ul className="ai-findings">{draft.requiredConfirmations.map((item) => <li key={item}>{item}</li>)}</ul>
          <Space wrap>
            <Button type="primary" disabled={draft.validation.status !== 'Passed'} onClick={applyDraft}>
              {text('载入设计器（不保存/不发布）', 'Load into designer (no save/publish)')}
            </Button>
            {createPlanForDraft && <Button disabled={draft.validation.status !== 'Passed'} onClick={() => createPlanForDraft(draft.draftId)}>
              {text('生成修改计划（安全审查）', 'Create safety plan')}
            </Button>}
          </Space>
        </>}
      </Card>
    </Col>
  </Row>;
}
