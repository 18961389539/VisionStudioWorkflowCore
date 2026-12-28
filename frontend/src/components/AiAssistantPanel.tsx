import { useCallback, useMemo, useState } from 'react';
import { Alert, Modal, Switch, Tabs, Tag, message } from 'antd';
import { useI18n } from '../i18n/provider';
import type { NodeCatalogItem, RunResult, WorkflowPayload } from '../domain/types';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';
import AiCircleDiagnosisTab from './AiCircleDiagnosisTab';
import { AiOptimizationTab, AiSuggestionsTab } from './AiOptimizationAndSuggestionsTabs';
import AiSuggestionUndoModal from './AiSuggestionUndoModal';
import AiSolutionProposalTab from './AiSolutionProposalTab';
import AiWorkflowDraftTab from './AiWorkflowDraftTab';
import AiModificationPlanPanel from './AiModificationPlanPanel';
import AiInvestigationTab from './AiInvestigationTab';
import { useAiAssistantSession } from './useAiAssistantSession';
import './aiAssistant.css';

type Props = {
  open: boolean;
  onClose: () => void;
  currentWorkflow: WorkflowPayload;
  catalog: NodeCatalogItem[];
  initialNodeId?: string;
  lastRun?: RunResult;
  prepareWorkflowChange: PrepareWorkflowChange;
  onApplied: (keepOpen?: boolean) => void;
};

export default function AiAssistantPanel({
  open, onClose, currentWorkflow, initialNodeId, lastRun, prepareWorkflowChange, onApplied
}: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [messageApi, holder] = message.useMessage();
  const [keepOpenOnApply, setKeepOpenOnApply] = useState(true);
  const handleApplied = useCallback(() => onApplied(keepOpenOnApply), [onApplied, keepOpenOnApply]);
  const notify = useMemo(() => ({
    success: (msg: string) => messageApi.success(msg),
    error: (msg: string) => messageApi.error(msg),
    warning: (msg: string) => messageApi.warning(msg),
    info: (msg: string) => messageApi.info(msg)
  }), [messageApi]);

  const session = useAiAssistantSession({
    open, currentWorkflow, initialNodeId, lastRun, prepareWorkflowChange, onApplied: handleApplied, text, notify
  });

  return <><Modal open={open} width="min(1440px, calc(100vw - 32px))" mask={false}
    title={text('AI 视觉调试助手', 'AI vision debug assistant')} footer={null} onCancel={onClose}>
    {holder}
    <Alert type="info" showIcon style={{ marginBottom: 10 }}
      title={text('AI 只生成建议和候选文档：不发布配方、不写 PLC、不触设备运动。所有建议保存前后快照并可追溯、撤销。',
        'AI only produces advice and candidate documents: no recipe publication, PLC writes or device motion. Every suggestion keeps before/after snapshots and can be traced or undone.')} />
    {session.statusError && <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={text('AI 状态不可用', 'AI status unavailable')} description={session.statusError} />}
    {session.status && <div className="ai-status-bar">
      <Tag color={session.status.enabled ? 'green' : 'default'}>{session.status.enabled ? text('AI 已启用', 'AI enabled') : text('AI 已停用', 'AI disabled')}</Tag>
      {session.status.providers.map((provider) => <Tag key={provider.descriptor.id} color={provider.health.online ? 'green' : 'default'}>
        {provider.descriptor.displayName} · {provider.health.online ? text('在线', 'online') : text('离线', 'offline')}
      </Tag>)}
      <Tag color={session.status.privacy.allowCloudProviders ? 'orange' : 'blue'}>
        {text('隐私：', 'Privacy: ')}{session.status.privacy.dataResidency}
      </Tag>
      <Tag color={session.status.imageLeavesHost ? 'red' : 'green'}>{text('图像不上传', 'Images stay local')}</Tag>
      {session.status.allowedDataFields && session.status.allowedDataFields.length > 0 && (
        <Tag color="cyan">
          {text('允许发送字段：', 'Allowed fields: ')}{session.status.allowedDataFields.join('、')}
        </Tag>
      )}
      <label className="ai-keep-open-toggle">
        <Switch size="small" checked={keepOpenOnApply} onChange={setKeepOpenOnApply} />
        <span>{text('应用后保持打开', 'Keep open after apply')}</span>
      </label>
      <span className="ai-suggestion-count">{text('建议记录', 'Suggestions')} {session.status.suggestionCount}</span>
    </div>}

    <Tabs activeKey={session.activeTab} onChange={session.setActiveTab} items={[
      {
        key: 'diagnose', label: text('参数诊断', 'Parameter diagnosis'),
        children: <AiCircleDiagnosisTab
          text={text}
          currentWorkflow={currentWorkflow}
          diagnosableNodes={session.diagnosableNodes}
          diagnoseNodeId={session.diagnoseNodeId}
          setDiagnoseNodeId={session.setDiagnoseNodeId}
          diagnosisDescriptor={session.diagnosisDescriptor}
          diagnosisNode={session.diagnosisNode}
          diagnoseNode={session.diagnoseNode}
          isCircleDiagnosisNode={session.isCircleDiagnosisNode}
          diagnoseForm={session.diagnoseForm}
          updateDiagnosis={session.updateDiagnosis}
          diagnosing={session.diagnosing}
          diagnosis={session.diagnosis}
          lastNodeReport={session.lastNodeReport}
          fillFromLastRun={session.fillFromLastRun}
          runDiagnosis={() => void session.runDiagnosis()}
          applyDiagnosis={(selectedParameters) => void session.applyDiagnosis(selectedParameters)}
          createPlanForDiagnosis={(suggestionId) => void session.createPlanFromSuggestion(suggestionId)}
          prepareWorkflowChange={prepareWorkflowChange}
          onApplied={handleApplied}
        />
      },
      {
        key: 'solution', label: text('AI 自动生成方案', 'AI Solution Pipeline'),
        children: <AiSolutionProposalTab
          text={text}
          datasets={session.datasets}
          prepareWorkflowChange={prepareWorkflowChange}
          onApplied={handleApplied}
          currentWorkflow={currentWorkflow}
          onPlanCreated={session.openPlanReview} />
      },
      {
        key: 'workflow', label: text('自然语言生成流程', 'Natural-language workflow'),
        children: <AiWorkflowDraftTab
          text={text} requirement={session.requirement} setRequirement={session.setRequirement}
          holeCount={session.holeCount} setHoleCount={session.setHoleCount}
          cameraId={session.cameraId} setCameraId={session.setCameraId}
          drafting={session.drafting} draft={session.draft} draftError={session.draftError}
          runDraft={() => void session.runDraft()} applyDraft={() => void session.applyDraft()}
          createPlanForDraft={(draftId) => void session.createPlanFromSuggestion(draftId)}
          currentWorkflow={currentWorkflow} />
      },
      {
        key: 'optimize', label: text('参数优化', 'Parameter optimization'),
        children: <AiOptimizationTab
          text={text}
          optimizationNodes={session.optimizationNodes}
          optimizeNodeId={session.optimizeNodeId}
          setOptimizeNodeId={session.setOptimizeNodeId}
          optimizeNode={session.optimizeNode}
          datasets={session.datasets}
          datasetsError={session.datasetsError}
          datasetId={session.datasetId}
          setDatasetId={session.setDatasetId}
          autoRequirement={session.autoRequirement}
          setAutoRequirement={session.setAutoRequirement}
          autoMaxCandidates={session.autoMaxCandidates}
          setAutoMaxCandidates={session.setAutoMaxCandidates}
          autoRunning={session.autoRunning}
          autoSession={session.autoSession}
          autoError={session.autoError}
          autoSessions={session.autoSessions}
          adoptJobId={session.adoptJobId}
          setAdoptJobId={session.setAdoptJobId}
          startAutoOptimization={() => void session.startAutoOptimization()}
          loadOptimizationSession={(id) => void session.loadOptimizationSession(id)}
          adoptAutoSession={() => void session.adoptAutoSession()}
          rejectAutoSession={() => void session.rejectAutoSession()}
          createPlanForOptimization={(id) => void session.createPlanFromOptimization(id)}
          autoSessionLabel={session.autoSessionLabel}
          objective={session.objective}
          setObjective={session.setObjective}
          ranges={session.ranges}
          plan={session.plan}
          trialsText={session.trialsText}
          setTrialsText={session.setTrialsText}
          ranking={session.ranking}
          rankingError={session.rankingError}
          optimizing={session.optimizing}
          createPlan={() => void session.createPlan()}
          rankPlan={() => void session.rankPlan()}
        />
      },
      {
        key: 'history', label: text('建议记录', 'Suggestions'),
        children: <AiSuggestionsTab
          text={text}
          suggestions={session.suggestions}
          suggestionsError={session.suggestionsError}
          undoPreviewing={session.undo.undoPreviewing}
          undoTarget={session.undo.undoTarget}
          undoStatusLabel={session.undo.undoStatusLabel}
          undoStatusColor={session.undo.undoStatusColor}
          startUndo={(record) => void session.undo.startUndo(record)}
          changeSuggestionStatus={(id, action) => void session.undo.changeSuggestionStatus(id, action)}
        />
      },
      {
        key: 'plans', label: text('修改计划与安全边界', 'Plans & Safety'),
        children: <AiModificationPlanPanel text={text} onApplied={handleApplied} refreshKey={session.planRefreshKey} />
      },
      {
        key: 'investigate', label: text('智能排查（只读 Agent）', 'Investigate (Read-Only)'),
        children: <AiInvestigationTab text={text} workflowId={currentWorkflow.id} />
      }
    ]} />
  </Modal>
  <AiSuggestionUndoModal
    text={text} undoTarget={session.undo.undoTarget} undoPlan={session.undo.undoPlan}
    undoPreviewing={session.undo.undoPreviewing} undoBusy={session.undo.undoBusy} undoError={session.undo.undoError}
    undoConfirmManual={session.undo.undoConfirmManual} setUndoConfirmManual={session.undo.setUndoConfirmManual}
    onClose={session.undo.closeUndo} onConfirm={() => void session.undo.confirmUndo()} />
  </>;
}
