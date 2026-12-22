import { Alert, Button, Card, Col, Descriptions, Empty, Input, InputNumber, Row, Space, Tag, Typography } from 'antd';
import type { WorkflowDraftResult } from '../domain/aiAssistant';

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
};

export default function AiWorkflowDraftTab({
  text, requirement, setRequirement, holeCount, setHoleCount, cameraId, setCameraId,
  drafting, draft, draftError, runDraft, applyDraft
}: Props) {
  return <Row gutter={10}>
    <Col span={10}>
      <Card size="small" title={text('描述检测需求', 'Describe the inspection')}>
        <Input.TextArea rows={5} value={requirement} onChange={(event) => setRequirement(event.target.value)} />
        <Space style={{ marginTop: 8 }} wrap>
          <InputNumber min={1} max={8} placeholder={text('孔数（可选）', 'Hole count (optional)')} value={holeCount} onChange={setHoleCount} />
          <Input style={{ width: 180 }} placeholder={text('相机 ID（可选）', 'Camera ID (optional)')} value={cameraId} onChange={(event) => setCameraId(event.target.value)} />
          <Button type="primary" loading={drafting} onClick={runDraft}>{text('生成候选流程', 'Generate draft')}</Button>
        </Space>
        <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
          {text('生成结果必须通过现有编译器校验；示例公差与像素单位会作为假设列在结果中。',
            'The result must pass the existing compiler; example tolerances and pixel units are listed as assumptions.')}
        </Typography.Paragraph>
        {draftError && <Alert type="error" showIcon title={draftError} />}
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
          <Button type="primary" disabled={draft.validation.status !== 'Passed'} onClick={applyDraft}>
            {text('载入设计器（不保存/不发布）', 'Load into designer (no save/publish)')}
          </Button>
        </>}
      </Card>
    </Col>
  </Row>;
}
