/**
 * 编辑器低频面板装配（巨型组件拆分，2026-11-13）：按需加载的面板常量与 LazyPanel 挂载点。
 * 面板开关与业务回调由 App 注入；挂载条件与错误边界范围与拆分前一致。
 */
import { lazy, memo } from 'react';
import { message } from 'antd';
import { useI18n } from '../i18n/provider';
import { LazyPanel } from '../editor/appEditorShared';
import type { NodeCatalogItem, RunResult, WorkflowModuleVersion, WorkflowPayload } from '../domain/types';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';

type MessageApi = ReturnType<typeof message.useMessage>[0];

const CameraPanel = lazy(() => import('./CameraPanel'));
const RobotPanel = lazy(() => import('./RobotPanel'));
const DevicePanel = lazy(() => import('./DevicePanel'));
const ProductionPanel = lazy(() => import('./ProductionPanel'));
const DiagnosticsPanel = lazy(() => import('./DiagnosticsPanel'));
const StoragePanel = lazy(() => import('./StoragePanel'));
const SecurityAdminPanel = lazy(() => import('./SecurityAdminPanel'));
const JobPanel = lazy(() => import('./JobPanel'));
const TracePanel = lazy(() => import('./TracePanel'));
const DatasetValidationPanel = lazy(() => import('./DatasetValidationPanel'));
const ModelPackagePanel = lazy(() => import('./ModelPackagePanel'));
const ModelAssetPanel = lazy(() => import('./ModelAssetPanel'));
const ParameterTuningPanel = lazy(() => import('./ParameterTuningPanel'));
const OpticalTuningWorkspace = lazy(() => import('./OpticalTuningWorkspace'));
const FailureAnalysisCenter = lazy(() => import('./FailureAnalysisCenter'));
const AcceptanceReportPanel = lazy(() => import('./AcceptanceReportPanel'));
const AlgorithmGovernancePanel = lazy(() => import('./AlgorithmGovernancePanel'));
const AiAssistantPanel = lazy(() => import('./AiAssistantPanel'));
const WorkflowModulePanel = lazy(() => import('./WorkflowModulePanel'));
const CalibrationPanel = lazy(() => import('./CalibrationPanel'));
const FrameTreePanel = lazy(() => import('./FrameTreePanel'));
const HardwareProvenancePanel = lazy(() => import('./HardwareProvenancePanel'));
const PluginPackagePanel = lazy(() => import('./PluginPackagePanel'));
const AboutPanel = lazy(() => import('./AboutPanel'));
const SpcDashboard = lazy(() => import('./SpcDashboard'));

export type EditorPanelsProps = {
  camerasOpen: boolean;
  setCamerasOpen: (value: boolean) => void;
  cameraInitialTab?: 'acquisition' | 'media';
  robotsOpen: boolean;
  setRobotsOpen: (value: boolean) => void;
  devicesOpen: boolean;
  setDevicesOpen: (value: boolean) => void;
  framesOpen: boolean;
  setFramesOpen: (value: boolean) => void;
  calibrationOpen: boolean;
  setCalibrationOpen: (value: boolean) => void;
  /** 选中节点的类型标识（原为整个 Node：拖拽时 position 变化会让这个 prop 每帧换引用，memo 恒失效）。 */
  selectedTypeKey: string;
  applyCalibrationParameters: (parameters: Record<string, unknown>) => void;
  jobsOpen: boolean;
  setJobsOpen: (value: boolean) => void;
  workflowPayload: WorkflowPayload;
  /** 只要 prepare 一个方法，而不是整个 hook 返回值（后者每次渲染都是新对象）。 */
  prepareWorkflowChange: PrepareWorkflowChange;
  applyResult: (result: RunResult) => void;
  tracesOpen: boolean;
  setTracesOpen: (value: boolean) => void;
  traceRunId: string | undefined;
  setTraceRunId: (value: string | undefined) => void;
  onSelectNode?: (nodeId: string) => void;
  modelPackagesOpen: boolean;
  setModelPackagesOpen: (value: boolean) => void;
  modelAssetsOpen: boolean;
  setModelAssetsOpen: (value: boolean) => void;
  validationOpen: boolean;
  setValidationOpen: (value: boolean) => void;
  validationWorkflow?: WorkflowPayload;
  validationRecipeTarget?: { jobId: string; version: number };
  onOpenValidation?: (workflow?: WorkflowPayload, target?: { jobId: string; version: number }) => void;
  onCloseValidation?: () => void;
  /** 数据集验证结果行 → 追溯：打开对应运行的图像与节点结果。 */
  onOpenTrace?: (runId: string) => void;
  tuningOpen: boolean;
  setTuningOpen: (value: boolean) => void;
  opticalTuningOpen?: boolean;
  setOpticalTuningOpen?: (value: boolean) => void;
  failureAnalysisOpen?: boolean;
  setFailureAnalysisOpen?: (value: boolean) => void;
  acceptanceReportOpen?: boolean;
  setAcceptanceReportOpen?: (value: boolean) => void;
  algorithmGovernanceOpen?: boolean;
  setAlgorithmGovernanceOpen?: (value: boolean) => void;
  aiOpen: boolean;
  setAiOpen: (value: boolean) => void;
  lastRun?: RunResult;
  catalog: NodeCatalogItem[];
  selectedId: string;
  messageApi: MessageApi;
  modulesOpen: boolean;
  setModulesOpen: (value: boolean) => void;
  insertModule: (version: WorkflowModuleVersion) => void;
  upgradeSelectedModule: (version: WorkflowModuleVersion) => void;
  productionOpen: boolean;
  setProductionOpen: (value: boolean) => void;
  productionInitialJobId?: string;
  productionInitialView?: 'operator' | 'stations' | 'deliveries';
  onOpenProduction?: (jobId: string, view: 'operator' | 'stations' | 'deliveries') => void;
  onCloseProduction?: () => void;
  spcOpen: boolean;
  setSpcOpen: (value: boolean) => void;
  diagnosticsOpen: boolean;
  setDiagnosticsOpen: (value: boolean) => void;
  storageOpen: boolean;
  setStorageOpen: (value: boolean) => void;
  securityOpen: boolean;
  setSecurityOpen: (value: boolean) => void;
  aboutOpen: boolean;
  setAboutOpen: (value: boolean) => void;
  hardwareProvenanceOpen: boolean;
  setHardwareProvenanceOpen: (value: boolean) => void;
  pluginsOpen: boolean;
  setPluginsOpen: (value: boolean) => void;
  refreshCatalog: () => Promise<void>;
};

export default memo(function EditorPanels({
  camerasOpen, setCamerasOpen, cameraInitialTab, robotsOpen, setRobotsOpen, devicesOpen, setDevicesOpen,
  framesOpen, setFramesOpen, calibrationOpen, setCalibrationOpen, selectedTypeKey, applyCalibrationParameters,
  jobsOpen, setJobsOpen, workflowPayload, prepareWorkflowChange, applyResult,
  tracesOpen, setTracesOpen, traceRunId, setTraceRunId, onSelectNode,
  modelPackagesOpen, setModelPackagesOpen, modelAssetsOpen, setModelAssetsOpen,
  validationOpen, setValidationOpen, validationWorkflow, validationRecipeTarget, onOpenValidation, onCloseValidation, onOpenTrace,
  tuningOpen, setTuningOpen, opticalTuningOpen, setOpticalTuningOpen, failureAnalysisOpen, setFailureAnalysisOpen, acceptanceReportOpen, setAcceptanceReportOpen, algorithmGovernanceOpen, setAlgorithmGovernanceOpen, aiOpen, setAiOpen, lastRun, catalog, selectedId, messageApi,
  modulesOpen, setModulesOpen, insertModule, upgradeSelectedModule,
  productionOpen, setProductionOpen, productionInitialJobId, productionInitialView, onOpenProduction, onCloseProduction,
  spcOpen, setSpcOpen, diagnosticsOpen, setDiagnosticsOpen, storageOpen, setStorageOpen,
  securityOpen, setSecurityOpen, aboutOpen, setAboutOpen, hardwareProvenanceOpen, setHardwareProvenanceOpen,
  pluginsOpen, setPluginsOpen, refreshCatalog
}: EditorPanelsProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return (
    <>
      <LazyPanel open={camerasOpen} label={text('相机', 'Cameras')} onClose={() => setCamerasOpen(false)}><CameraPanel open initialTab={cameraInitialTab} onClose={() => setCamerasOpen(false)} /></LazyPanel>
      <LazyPanel open={robotsOpen} label={text('机器人', 'Robots')} onClose={() => setRobotsOpen(false)}><RobotPanel open onClose={() => setRobotsOpen(false)} /></LazyPanel>
      <LazyPanel open={devicesOpen} label={text('设备', 'Devices')} onClose={() => setDevicesOpen(false)}><DevicePanel open onClose={() => setDevicesOpen(false)} /></LazyPanel>
      <LazyPanel open={framesOpen} label={text('图像帧', 'Frames')} onClose={() => setFramesOpen(false)}><FrameTreePanel open onClose={() => setFramesOpen(false)} /></LazyPanel>
      <LazyPanel open={calibrationOpen} label={text('标定', 'Calibration')} onClose={() => setCalibrationOpen(false)}><CalibrationPanel
        open
        onClose={() => setCalibrationOpen(false)}
        canApplyToSelectedNode={['calibration.planar', 'calibration.cameraIntrinsics', 'image.undistort', 'calibration.handEye2D', 'calibration.handEye3D', 'calibration.dualCameraExtrinsics'].includes(selectedTypeKey)}
        selectedNodeType={selectedTypeKey || undefined}
        onApplyToSelectedNode={applyCalibrationParameters}
      /></LazyPanel>
      <LazyPanel open={jobsOpen} label={text('作业', 'Jobs')} onClose={() => setJobsOpen(false)}><JobPanel open onClose={() => setJobsOpen(false)} workflow={workflowPayload} catalog={catalog} prepareWorkflowChange={prepareWorkflowChange} onRunResult={applyResult}
        onOpenValidation={(candidate, target) => onOpenValidation?.(candidate, target)}
        onOpenProduction={onOpenProduction} /></LazyPanel>
      <LazyPanel open={tracesOpen} label={text('追溯', 'Traces')} onClose={() => { setTracesOpen(false); setTraceRunId(undefined); }}>
        <TracePanel open initialRunId={traceRunId} onSelectNode={onSelectNode}
          onOpenFailureAnalysis={setFailureAnalysisOpen ? () => setFailureAnalysisOpen(true) : undefined}
          onOpenValidation={() => setValidationOpen(true)}
          onClose={() => { setTracesOpen(false); setTraceRunId(undefined); }} />
      </LazyPanel>
      <LazyPanel open={modelPackagesOpen} label={text('模型包', 'Model packages')} onClose={() => setModelPackagesOpen(false)}><ModelPackagePanel open onClose={() => setModelPackagesOpen(false)} /></LazyPanel>
      <LazyPanel open={modelAssetsOpen} label={text('模型资产', 'Model assets')} onClose={() => setModelAssetsOpen(false)}><ModelAssetPanel open onClose={() => setModelAssetsOpen(false)} /></LazyPanel>
      <LazyPanel open={validationOpen} label={text('数据集验证', 'Dataset validation')} onClose={onCloseValidation ?? (() => setValidationOpen(false))}><DatasetValidationPanel open onClose={onCloseValidation ?? (() => setValidationOpen(false))} currentWorkflow={workflowPayload}
        initialWorkflow={validationWorkflow} autoLinkRecipe={validationRecipeTarget} onOpenTrace={onOpenTrace} /></LazyPanel>
      <LazyPanel open={tuningOpen} label={text('参数调优', 'Parameter tuning')} onClose={() => setTuningOpen(false)}><ParameterTuningPanel open onClose={() => setTuningOpen(false)} currentWorkflow={workflowPayload} catalog={catalog} initialNodeId={selectedId} prepareWorkflowChange={prepareWorkflowChange} onApplied={() => { setTuningOpen(false); messageApi.success(text('已将调优后的候选方案应用到设计器', 'Applied the tuned candidate to the designer')); }} /></LazyPanel>
      <LazyPanel open={Boolean(opticalTuningOpen)} label={text('多光源自动调试', 'Optical tuning workspace')} onClose={() => setOpticalTuningOpen?.(false)}><OpticalTuningWorkspace open onClose={() => setOpticalTuningOpen?.(false)} /></LazyPanel>
      <LazyPanel open={Boolean(failureAnalysisOpen)} label={text('检测失败分析中心', 'Failure analysis center')} onClose={() => setFailureAnalysisOpen?.(false)}><FailureAnalysisCenter open onClose={() => setFailureAnalysisOpen?.(false)} /></LazyPanel>
      <LazyPanel open={Boolean(acceptanceReportOpen)} label={text('客户验收报告', 'Customer acceptance report')} onClose={() => setAcceptanceReportOpen?.(false)}><AcceptanceReportPanel open onClose={() => setAcceptanceReportOpen?.(false)} /></LazyPanel>
      <LazyPanel open={Boolean(algorithmGovernanceOpen)} label={text('算法治理与版本中心', 'Algorithm governance')} onClose={() => setAlgorithmGovernanceOpen?.(false)}><AlgorithmGovernancePanel open onClose={() => setAlgorithmGovernanceOpen?.(false)} /></LazyPanel>
      <LazyPanel open={aiOpen} label={text('AI 调试助手', 'AI debug assistant')} onClose={() => setAiOpen(false)}><AiAssistantPanel open onClose={() => setAiOpen(false)} currentWorkflow={workflowPayload} catalog={catalog} initialNodeId={selectedId} lastRun={lastRun} prepareWorkflowChange={prepareWorkflowChange} onApplied={(keepOpen) => { if (!keepOpen) setAiOpen(false); messageApi.success(text('AI 候选已应用到设计器，未保存也未发布', 'AI candidate applied to the designer; not saved or published')); }} /></LazyPanel>
      <LazyPanel open={modulesOpen} label={text('流程模块', 'Workflow modules')} onClose={() => setModulesOpen(false)}><WorkflowModulePanel open onClose={() => setModulesOpen(false)} currentWorkflow={workflowPayload} selectedNodeId={selectedId} selectedNodeType={selectedTypeKey} prepareWorkflowChange={prepareWorkflowChange} onInsertModule={insertModule} onUpgradeSelected={upgradeSelectedModule} /></LazyPanel>
      <LazyPanel open={productionOpen} label={text('生产运行', 'Production')} onClose={onCloseProduction ?? (() => setProductionOpen(false))}><ProductionPanel open
        onClose={onCloseProduction ?? (() => setProductionOpen(false))} initialView={productionInitialView} initialJobId={productionInitialJobId} /></LazyPanel>
      <LazyPanel open={spcOpen} label={text('SPC 看板', 'SPC dashboard')} onClose={() => setSpcOpen(false)}><SpcDashboard open onClose={() => setSpcOpen(false)} /></LazyPanel>
      <LazyPanel open={diagnosticsOpen} label={text('诊断', 'Diagnostics')} onClose={() => setDiagnosticsOpen(false)}><DiagnosticsPanel open onClose={() => setDiagnosticsOpen(false)} /></LazyPanel>
      <LazyPanel open={storageOpen} label={text('存储维护', 'Storage')} onClose={() => setStorageOpen(false)}><StoragePanel open onClose={() => setStorageOpen(false)} /></LazyPanel>
      <LazyPanel open={securityOpen} label={text('安全与运维管理', 'Security and operations')} onClose={() => setSecurityOpen(false)}><SecurityAdminPanel open onClose={() => setSecurityOpen(false)} /></LazyPanel>
      <LazyPanel open={aboutOpen} label={text('关于', 'About')} onClose={() => setAboutOpen(false)}><AboutPanel open onClose={() => setAboutOpen(false)} /></LazyPanel>
      <LazyPanel open={hardwareProvenanceOpen} label={text('硬件溯源', 'Hardware provenance')} onClose={() => setHardwareProvenanceOpen(false)}><HardwareProvenancePanel open onClose={() => setHardwareProvenanceOpen(false)} /></LazyPanel>
      <LazyPanel open={pluginsOpen} label={text('插件包', 'Plugin packages')} onClose={() => setPluginsOpen(false)}><PluginPackagePanel open onClose={() => setPluginsOpen(false)} onCatalogRefresh={refreshCatalog} /></LazyPanel>
    </>
  );
});
