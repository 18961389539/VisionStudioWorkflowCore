/**
 * 端点常量：统一所有 /api/ 路径的根与资源域。
 *
 * 2026-10-22 起运行时代码已全部收敛到本模块（`apiUsage.test.ts` 双棘轮锁死：
 * 直接 fetch 调用与硬编码 /api/ 路径基线均为 0）。新代码必须从这里取路径；
 * 当 `API_BASE` 需要变化（如部署到子路径）时，只需改一处。
 */
export const API_BASE = '/api';
export const API_V1_BASE = '/api/v1';

/** 拼接 API 基路径与相对路径；`apiUrl('jobs')` → '/api/jobs'。 */
export function apiUrl(path: string): string {
  return `${API_BASE}/${path.replace(/^\//, '')}`;
}

/** 拼接 v1 API 基路径与相对路径；`apiV1Url('tasks')` → '/api/v1/tasks'。 */
export function apiV1Url(path: string): string {
  return `${API_V1_BASE}/${path.replace(/^\//, '')}`;
}

// ── jobs ──────────────────────────────────────────────────────────────────────
export const jobs = {
  list: apiUrl('jobs'),
  byId: (id: string) => apiUrl(`jobs/${encodeURIComponent(id)}`),
  parameters: (id: string) => apiUrl(`jobs/${encodeURIComponent(id)}/parameters`),
  versions: (id: string) => apiUrl(`jobs/${encodeURIComponent(id)}/versions`),
  version: (id: string, version: number) => apiUrl(`jobs/${encodeURIComponent(id)}/versions/${version}`),
  run: (id: string) => apiUrl(`jobs/${encodeURIComponent(id)}/run`),
  clone: (id: string) => apiUrl(`jobs/${encodeURIComponent(id)}/clone`),
  resolve: (id: string) => apiUrl(`jobs/${encodeURIComponent(id)}/parameterization/resolve`),
  validationCandidates: (id: string, version: number) => apiUrl(`jobs/${encodeURIComponent(id)}/versions/${version}/validation-candidates`),
  validate: (id: string, version: number) => apiUrl(`jobs/${encodeURIComponent(id)}/versions/${version}/validation`),
  dependencies: (id: string) => apiUrl(`jobs/${encodeURIComponent(id)}/dependencies/validate`),
  diff: (id: string, from: number, to: number) => apiUrl(`jobs/${encodeURIComponent(id)}/versions/${from}/diff/${to}`),
  // acknowledgeMaturity：版本内含 Preview/Experimental 节点时，后端要求显式确认后才发布
  // （2026-11-12 发布门禁）。确认记录进审计 target，可在发布历史里回查。
  publishVersion: (id: string, version: string, expectedUpdatedAt: string, acknowledgeMaturity = false) =>
    apiUrl(`jobs/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}/publish?expectedUpdatedAt=${encodeURIComponent(expectedUpdatedAt)}${acknowledgeMaturity ? '&acknowledgeMaturityNodes=true' : ''}`),
  rollbackVersion: (id: string, version: string, expectedUpdatedAt: string) =>
    apiUrl(`jobs/${encodeURIComponent(id)}/rollback/${encodeURIComponent(version)}?expectedUpdatedAt=${encodeURIComponent(expectedUpdatedAt)}`)
} as const;

// ── traces ────────────────────────────────────────────────────────────────────
export const traces = {
  page: apiUrl('traces/page'),
  pageQuery: (query: string) => apiUrl(`traces/page?${query}`),
  stats: apiUrl('traces/stats'),
  statsQuery: (query: string) => apiUrl(`traces/stats?${query}`),
  /** 单条运行的完整记录（含逐节点报告）：列表默认不携带，选中后按需取。 */
  detail: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}`),
  observability: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/observability?days=7&history=100`),
  disposition: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/disposition`),
  compare: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/compare`),
  failureSignature: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/failure-signature?days=30&take=12`),
  replay: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/replay`),
  replayContext: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/replay/context`),
  replayInput: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/replay/input`),
  preview: (runId: string, query?: string) => {
    const base = apiUrl(`traces/${encodeURIComponent(runId)}/preview`);
    return query ? `${base}?${query}` : base;
  },
  exportBatch: apiUrl('traces/export'),
  exportSingleRun: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/export`),
  debugPackage: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/debug-package`),
  runIntegrity: (runId: string) => apiUrl(`traces/${encodeURIComponent(runId)}/integrity`),
  integrityVerify: apiUrl('traces/integrity/verify'),
  archives: apiUrl('traces/archives'),
  archiveVerify: (archiveId: string) => apiUrl(`traces/archives/${encodeURIComponent(archiveId)}/verify`),
  archiveDownload: (archiveId: string) => apiUrl(`traces/archives/${encodeURIComponent(archiveId)}/download`)
} as const;

// ── scripts ───────────────────────────────────────────────────────────────────
export const scripts = {
  validate: apiUrl('scripts/validate'),
  complete: apiUrl('scripts/complete'),
  format: apiUrl('scripts/format')
} as const;

// ── validation ────────────────────────────────────────────────────────────────
export const validation = {
  datasets: apiUrl('validation/datasets'),
  dataset: (id: string) => apiUrl(`validation/datasets/${encodeURIComponent(id)}`),
  datasetRuns: (id: string) => apiUrl(`validation/datasets/${encodeURIComponent(id)}/runs`),
  datasetItems: (id: string) => apiUrl(`validation/datasets/${encodeURIComponent(id)}/items`),
  datasetItem: (id: string, itemId: string) => apiUrl(`validation/datasets/${encodeURIComponent(id)}/items/${encodeURIComponent(itemId)}`),
  run: (runId: string) => apiUrl(`validation/runs/${encodeURIComponent(runId)}`),
  runCancel: (runId: string) => apiUrl(`validation/runs/${encodeURIComponent(runId)}/cancel`),
  runWorkflow: (runId: string) => apiUrl(`validation/runs/${encodeURIComponent(runId)}/workflow`)
} as const;

// ── runs ──────────────────────────────────────────────────────────────────────
export const runs = {
  images: (runId: string) => apiUrl(`runs/${encodeURIComponent(runId)}/images`),
  nodeImage: (runId: string, nodeId: string, portName?: string) => {
    const base = apiUrl(`runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(nodeId)}/image`);
    return portName ? `${base}?portName=${encodeURIComponent(portName)}` : base;
  },
  preview: (runId: string, query?: string) => {
    const base = apiUrl(`runs/${encodeURIComponent(runId)}/preview`);
    return query ? `${base}?${query}` : base;
  },
  caliperDiagnostics: (runId: string, nodeId: string) =>
    apiUrl(`runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(nodeId)}/caliper-diagnostics`),
  caliperEdgeDiagnostics: (runId: string, nodeId: string) =>
    apiUrl(`runs/${encodeURIComponent(runId)}/nodes/${encodeURIComponent(nodeId)}/caliper-edge-diagnostics`)
} as const;

// ── robot-traces ──────────────────────────────────────────────────────────────
export const robotTraces = {
  page: (query: string) => apiUrl(`robot-traces?${query}`)
} as const;

// ── cameras ───────────────────────────────────────────────────────────────────
export const cameras = {
  list: apiUrl('cameras'),
  adapters: apiUrl('cameras/adapters'),
  discover: (driver: string) => apiUrl(`cameras/discover?driver=${encodeURIComponent(driver)}`),
  byId: (id: string) => apiUrl(`cameras/${encodeURIComponent(id)}`),
  action: (id: string, action: string) => apiUrl(`cameras/${encodeURIComponent(id)}/${action}`),
  settings: (id: string) => apiUrl(`cameras/${encodeURIComponent(id)}/settings`),
  commissioning: (id: string) => apiUrl(`cameras/${encodeURIComponent(id)}/commissioning`),
  features: (id: string) => apiUrl(`cameras/${encodeURIComponent(id)}/features`),
  feature: (id: string, key: string) => apiUrl(`cameras/${encodeURIComponent(id)}/features/${encodeURIComponent(key)}`),
  preview: (id: string, query: string) => apiUrl(`cameras/${encodeURIComponent(id)}/preview?${query}`)
} as const;

// ── auth ──────────────────────────────────────────────────────────────────────
export const auth = {
  status: apiUrl('auth/status'),
  me: apiUrl('auth/me'),
  login: apiUrl('auth/login'),
  logout: apiUrl('auth/logout'),
  autoLogin: apiUrl('auth/auto-login'),
  bootstrap: apiUrl('auth/bootstrap'),
  changePassword: apiUrl('auth/change-password')
} as const;

// ── plugins ───────────────────────────────────────────────────────────────────
export const plugins = {
  list: apiUrl('plugins'),
  sdk: apiUrl('plugins/sdk'),
  rescan: apiUrl('plugins/rescan'),
  packages: apiUrl('plugin-packages'),
  install: (mode: string) => apiUrl(`plugin-packages/${mode}`),
  selectVersion: (id: string, version: string) =>
    apiUrl(`plugin-packages/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}/select`),
  packageVersion: (id: string, version: string) =>
    apiUrl(`plugin-packages/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}`),
  packageRollback: (id: string) => apiUrl(`plugin-packages/${encodeURIComponent(id)}/rollback`),
  publishers: apiUrl('plugin-publishers'),
  publisherTrust: apiUrl('plugin-publishers/trust'),
  publisherByThumbprint: (thumbprint: string) => apiUrl(`plugin-publishers/${encodeURIComponent(thumbprint)}`),
  workers: apiUrl('plugin-workers'),
  workerPerformance: apiUrl('plugin-workers/performance'),
  workerRestart: (pluginId: string) => apiUrl(`plugin-workers/${encodeURIComponent(pluginId)}/restart`),
  workerPerformanceReset: (pluginId: string) => apiUrl(`plugin-workers/${encodeURIComponent(pluginId)}/performance/reset`),
  benchmarks: apiUrl('plugin-benchmarks'),
  benchmarkCancel: (runId: string) => apiUrl(`plugin-benchmarks/${encodeURIComponent(runId)}/cancel`),
  benchmarkCiSpec: (runId: string) => apiUrl(`plugin-benchmarks/${encodeURIComponent(runId)}/ci-spec`)
} as const;

// ── workflows ─────────────────────────────────────────────────────────────────
export const workflows = {
  list: apiUrl('workflows'),
  byId: (id: string) => apiUrl(`workflows/${encodeURIComponent(id)}`),
  withExpectedRevision: (id: string, revision: string) => apiUrl(`workflows/${encodeURIComponent(id)}?expectedRevision=${encodeURIComponent(revision)}`),
  legacyNodes: apiUrl('workflows/legacy-nodes'),
  migrateLegacyNodes: apiUrl('workflows/legacy-nodes/migrate'),
  /** 工作流创作操作：POST /api/validate 与 /api/compile。 */
  operation: (action: 'validate' | 'compile') => apiUrl(action)
} as const;

// ── debug sessions ────────────────────────────────────────────────────────────
export const debug = {
  run: apiUrl('debug/run'),
  sessions: apiUrl('debug/sessions'),
  session: (id: string) => apiUrl(`debug/sessions/${encodeURIComponent(id)}`),
  continue: (id: string) => apiUrl(`debug/sessions/${encodeURIComponent(id)}/continue`),
  runNode: (id: string) => apiUrl(`debug/sessions/${encodeURIComponent(id)}/run-node`)
} as const;

// ── production ────────────────────────────────────────────────────────────────
export const production = {
  status: apiUrl('production/status'),
  config: apiUrl('production/config'),
  operatorLayout: (jobId: string) => apiUrl(`production/operator-layout/${encodeURIComponent(jobId)}`),
  stations: apiUrl('production/stations'),
  stationControl: apiUrl('production/stations/control'),
  recipeRollouts: apiUrl('production/recipe-rollouts'),
  latestStationRollouts: apiUrl('production/recipe-rollouts/latest-by-station'),
  recipeDeliveries: apiUrl('production/recipe-deliveries'),
  publishRecipeDelivery: (id: string) => apiUrl(`production/recipe-deliveries/${encodeURIComponent(id)}/publish`),
  operatorPreview: (ngOnly = false, stationId?: string) => {
    const params = new URLSearchParams();
    if (ngOnly) params.set('ngOnly', 'true');
    if (stationId) params.set('stationId', stationId);
    const qs = params.toString();
    return apiUrl('production/operator-preview' + (qs ? `?${qs}` : ''));
  },
  handoffNotes: (stationId?: string, take = 20) => {
    const params = new URLSearchParams({ take: String(take) });
    if (stationId) params.set('stationId', stationId);
    return apiUrl(`production/handoff-notes?${params.toString()}`);
  },
  createHandoffNote: apiUrl('production/handoff-notes'),
  start: apiUrl('production/start'),
  stop: apiUrl('production/stop'),
  recover: apiUrl('production/recover'),
  pendingActions: apiUrl('production/device-actions/pending'),
  resolveAction: apiUrl('production/device-actions/resolve'),
  runtimes: apiUrl('production/runtimes'),
  runtimeStatus: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/status`),
  runtimeConfig: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/config`),
  runtimeStart: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/start`),
  runtimeStop: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/stop`),
  runtimeRecover: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/recover`),
  runtimeRemove: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}`),
  runtimePendingActions: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/device-actions/pending`),
  runtimeResolveAction: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/device-actions/resolve`),
  runtimeTrigger: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/trigger`),
  runtimeLatestResult: (stationId: string) => apiUrl(`production/runtimes/${encodeURIComponent(stationId)}/latest-result`),
  operatorConsole: (stationId?: string) => apiUrl('production/operator-console'
    + (stationId ? `?stationId=${encodeURIComponent(stationId)}` : '')),
  recipePreflight: apiUrl('production/recipe-preflight'),
  recipeSwitch: apiUrl('production/recipe-switch'),
  runtimesStartAll: apiUrl('production/runtimes/start-all'),
  runtimesStopAll: apiUrl('production/runtimes/stop-all')
} as const;

// ── camera-sync ───────────────────────────────────────────────────────────────
export const cameraSync = {
  groups: apiUrl('camera-sync/groups'),
  group: (id: string) => apiUrl(`camera-sync/groups/${encodeURIComponent(id)}`),
  groupAction: (id: string, action: string) => apiUrl(`camera-sync/groups/${encodeURIComponent(id)}/${action}`),
  groupStatus: (id: string) => apiUrl(`camera-sync/groups/${encodeURIComponent(id)}/status`),
  groupStatistics: (id: string) => apiUrl(`camera-sync/groups/${encodeURIComponent(id)}/statistics?limit=100&minimumSamples=20`),
  groupCommissioningTests: (id: string, query?: string) => {
    const base = apiUrl(`camera-sync/groups/${encodeURIComponent(id)}/commissioning-tests`);
    return query ? `${base}?${query}` : base;
  },
  groupPtpDiagnostics: (id: string) => apiUrl(`camera-sync/groups/${encodeURIComponent(id)}/ptp-diagnostics?limit=100`),
  groupGigeDiagnostics: (id: string) => apiUrl(`camera-sync/groups/${encodeURIComponent(id)}/gige-network-diagnostics?limit=100`),
  groupGigeTests: (id: string) => apiUrl(`camera-sync/groups/${encodeURIComponent(id)}/gige-network-tests`),
  runs: (groupId: string) => apiUrl(`camera-sync/runs?groupId=${encodeURIComponent(groupId)}&limit=20`),
  commissioningTest: (testId: string) => apiUrl(`camera-sync/commissioning-tests/${encodeURIComponent(testId)}`),
  commissioningTestCancel: (testId: string) => apiUrl(`camera-sync/commissioning-tests/${encodeURIComponent(testId)}/cancel`),
  commissioningTestReport: (testId: string) => apiUrl(`camera-sync/commissioning-tests/${encodeURIComponent(testId)}/report`),
  commissioningTestReportHtml: (testId: string) => apiUrl(`camera-sync/commissioning-tests/${encodeURIComponent(testId)}/report.html`),
  gigeTestReport: (testId: string) => apiUrl(`camera-sync/gige-network-tests/${encodeURIComponent(testId)}/report`)
} as const;

// ── calibration ───────────────────────────────────────────────────────────────
export const calibration = {
  solve: apiUrl('calibration/solve'),
  captureGrid: apiUrl('calibration/capture-grid'),
  wizardSessions: apiUrl('calibration/wizard/sessions'),
  wizardSessionImport: apiUrl('calibration/wizard/sessions/import'),
  wizardSession: (sessionId: string) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}`),
  wizardSessionViews: (sessionId: string) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/views`),
  wizardSessionView: (sessionId: string, index: number) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/views/${index}`),
  wizardSessionViewEnabled: (sessionId: string, index: number) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/views/${index}/enabled`),
  wizardSessionViewFromImage: (sessionId: string) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/views/from-image`),
  wizardSessionHints: (sessionId: string) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/hints`),
  wizardSessionPreview: (sessionId: string) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/preview`),
  wizardSessionCalibrate: (sessionId: string) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/calibrate`),
  wizardSessionExport: (sessionId: string) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/export`),
  wizardSessionDisableOutliers: (sessionId: string) => apiUrl(`calibration/wizard/sessions/${encodeURIComponent(sessionId)}/disable-outliers`),
  wizardHandEyeSolve: apiUrl('calibration/wizard/handeye/solve'),
  wizardHandEyeSessions: apiUrl('calibration/wizard/handeye/sessions'),
  wizardHandEyeSession: (sessionId: string) => apiUrl(`calibration/wizard/handeye/sessions/${encodeURIComponent(sessionId)}`),
  wizardHandEye3DSolve: apiUrl('calibration/wizard/handeye3d/solve'),
  wizardHandEye3DSessions: apiUrl('calibration/wizard/handeye3d/sessions'),
  wizardHandEye3DSession: (sessionId: string) => apiUrl(`calibration/wizard/handeye3d/sessions/${encodeURIComponent(sessionId)}`),
  wizardDualCameraSolve: apiUrl('calibration/wizard/dual-camera/solve')
} as const;

// ── calibrations (assets) ────────────────────────────────────────────────────
export const calibrations = {
  list: apiUrl('calibrations'),
  byId: (id: string) => apiUrl(`calibrations/${encodeURIComponent(id)}`),
  versions: (id: string) => apiUrl(`calibrations/${encodeURIComponent(id)}/versions`),
  version: (id: string, version: string) => apiUrl(`calibrations/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}`),
  publish: (id: string, version: string) => apiUrl(`calibrations/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}/publish`),
  rollback: (id: string, version: string) => apiUrl(`calibrations/${encodeURIComponent(id)}/rollback/${version}`)
} as const;

// ── camera-intrinsics ────────────────────────────────────────────────────────
export const cameraIntrinsics = {
  list: apiUrl('camera-intrinsics'),
  byId: (id: string) => apiUrl(`camera-intrinsics/${encodeURIComponent(id)}`),
  versions: (id: string) => apiUrl(`camera-intrinsics/${encodeURIComponent(id)}/versions`),
  version: (id: string, version: string) => apiUrl(`camera-intrinsics/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}`),
  publish: (id: string, version: string) => apiUrl(`camera-intrinsics/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}/publish`),
  rollback: (id: string, version: string) => apiUrl(`camera-intrinsics/${encodeURIComponent(id)}/rollback/${encodeURIComponent(version)}`)
} as const;

// ── hand-eye-calibrations ────────────────────────────────────────────────────
export const handEyeCalibrations = {
  list: apiUrl('hand-eye-calibrations'),
  byId: (id: string) => apiUrl(`hand-eye-calibrations/${encodeURIComponent(id)}`),
  versions: (id: string) => apiUrl(`hand-eye-calibrations/${encodeURIComponent(id)}/versions`),
  version: (id: string, version: string) => apiUrl(`hand-eye-calibrations/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}`),
  publish: (id: string, version: string) => apiUrl(`hand-eye-calibrations/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}/publish`),
  rollback: (id: string, version: string) => apiUrl(`hand-eye-calibrations/${encodeURIComponent(id)}/rollback/${encodeURIComponent(version)}`)
} as const;

// ── hand-eye3d-calibrations ──────────────────────────────────────────────────
export const handEye3DCalibrations = {
  list: apiUrl('hand-eye3d-calibrations'),
  byId: (id: string) => apiUrl(`hand-eye3d-calibrations/${encodeURIComponent(id)}`),
  versions: (id: string) => apiUrl(`hand-eye3d-calibrations/${encodeURIComponent(id)}/versions`),
  version: (id: string, version: string) => apiUrl(`hand-eye3d-calibrations/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}`),
  publish: (id: string, version: string) => apiUrl(`hand-eye3d-calibrations/${encodeURIComponent(id)}/versions/${encodeURIComponent(version)}/publish`),
  rollback: (id: string, version: string) => apiUrl(`hand-eye3d-calibrations/${encodeURIComponent(id)}/rollback/${encodeURIComponent(version)}`)
} as const;

// ── camera-feature-profiles ──────────────────────────────────────────────────
export const cameraFeatureProfiles = {
  capture: apiUrl('camera-feature-profiles/capture'),
  import: apiUrl('camera-feature-profiles/import'),
  byDriver: (driver: string) => apiUrl(`camera-feature-profiles?driver=${encodeURIComponent(driver)}`),
  byId: (id: string) => apiUrl(`camera-feature-profiles/${encodeURIComponent(id)}`),
  apply: (profileId: string, cameraId: string) =>
    apiUrl(`camera-feature-profiles/${encodeURIComponent(profileId)}/apply/${encodeURIComponent(cameraId)}`)
} as const;

// ── devices ───────────────────────────────────────────────────────────────────
export const devices = {
  list: apiUrl('devices'),
  registerModbusTcp: apiUrl('devices/register/modbus-tcp'),
  registerS7: apiUrl('devices/register/s7'),
  byId: (id: string) => apiUrl(`devices/${encodeURIComponent(id)}`),
  action: (id: string, action: string) => apiUrl(`devices/${encodeURIComponent(id)}/${action}`),
  readAll: (id: string) => apiUrl(`devices/${encodeURIComponent(id)}/read-all`),
  settings: (id: string) => apiUrl(`devices/${encodeURIComponent(id)}/settings`),
  tag: (id: string, tagId: string) => apiUrl(`devices/${encodeURIComponent(id)}/tags/${encodeURIComponent(tagId)}`)
} as const;

// ── robots ────────────────────────────────────────────────────────────────────
export const robots = {
  list: apiUrl('robots'),
  byId: (id: string) => apiUrl(`robots/${encodeURIComponent(id)}`),
  action: (id: string, action: string) => apiUrl(`robots/${encodeURIComponent(id)}/${action}`),
  ack: (id: string, commandId: string) => apiUrl(`robots/${encodeURIComponent(id)}/ack/${commandId}`),
  settings: (id: string) => apiUrl(`robots/${encodeURIComponent(id)}/settings`),
  target: (id: string) => apiUrl(`robots/${encodeURIComponent(id)}/target`)
} as const;

// ── investigations ────────────────────────────────────────────────────────────
export const investigations = {
  trends: apiUrl('investigations/trends?days=30&top=8'),
  forTrace: (runId: string) => apiUrl(`investigations/for-trace/${encodeURIComponent(runId)}`),
  fromTrace: (runId: string) => apiUrl(`investigations/from-trace/${encodeURIComponent(runId)}`),
  byId: (id: string) => apiUrl(`investigations/${encodeURIComponent(id)}`),
  verificationEvidence: (id: string) => apiUrl(`investigations/${encodeURIComponent(id)}/verification-evidence`)
} as const;

// ── spc ───────────────────────────────────────────────────────────────────────
export const spc = {
  datasets: apiUrl('spc/datasets'),
  datasetsQuery: (query: string) => apiUrl(`spc/datasets?${query}`),
  series: (query: string) => apiUrl(`spc/series?${query}`)
} as const;

// ── metrology ─────────────────────────────────────────────────────────────────
export const metrology = {
  studies: apiUrl('metrology/studies'),
  study: (id: string) => apiUrl(`metrology/studies/${encodeURIComponent(id)}`),
  reportMarkdown: (id: string) => apiUrl(`metrology/studies/${encodeURIComponent(id)}/report.md`),
  reportHtml: (id: string) => apiUrl(`metrology/studies/${encodeURIComponent(id)}/report.html`),
  exportXlsx: (id: string) => apiUrl(`metrology/studies/${encodeURIComponent(id)}/export.xlsx`),
  datasetSamples: (dataset: string, limit = 1000) =>
    apiUrl(`metrology/datasets/${encodeURIComponent(dataset)}/samples?limit=${limit}`)
} as const;

// ── media ─────────────────────────────────────────────────────────────────────
export const media = {
  status: apiUrl('media/status'),
  collections: apiUrl('media/collections'),
  sources: apiUrl('media/sources'),
  linkedSources: apiUrl('media/linked-sources'),
  linkedSourceByName: (name: string) => apiUrl(`media/linked-sources?name=${encodeURIComponent(name)}`),
  linkedSourceItems: (query: string) => apiUrl(`media/linked-sources/items?${query}`),
  linkedSourcePreview: (name: string, path: string) =>
    apiUrl(`media/linked-sources/preview?name=${encodeURIComponent(name)}&path=${encodeURIComponent(path)}`),
  linkedSourceThumbnail: (name: string, path: string) =>
    apiUrl(`media/linked-sources/thumbnail?name=${encodeURIComponent(name)}&path=${encodeURIComponent(path)}`),
  bulk: apiUrl('media/bulk'),
  manifest: (collection: string) => apiUrl(`media/manifest?collection=${encodeURIComponent(collection)}`),
  verifyManifest: (collection: string) => apiUrl(`media/manifest/verify?collection=${encodeURIComponent(collection)}`),
  integrity: apiUrl('media/integrity'),
  maintenance: apiUrl('media/maintenance'),
  items: apiUrl('media/items'),
  itemsQuery: (query: string) => apiUrl(`media/items?${query}`),
  import: apiUrl('media/import'),
  preview: (path: string) => apiUrl(`media/preview?path=${encodeURIComponent(path)}`),
  thumbnail: (path: string) => apiUrl(`media/thumbnail?path=${encodeURIComponent(path)}`),
  itemByPath: (path: string) => apiUrl(`media/items?path=${encodeURIComponent(path)}`)
} as const;

// ── storage ───────────────────────────────────────────────────────────────────
export const storage = {
  status: apiUrl('storage/status'),
  schema: apiUrl('storage/schema'),
  capacity: apiUrl('storage/capacity'),
  cleanup: apiUrl('storage/cleanup'),
  tieringRun: apiUrl('storage/tiering/run'),
  deletionAudits: (take = 50) => apiUrl(`storage/deletion-audits?take=${take}`),
  restore: apiUrl('storage/restore'),
  backups: apiUrl('storage/backups'),
  backup: (id: string) => apiUrl(`storage/backups/${encodeURIComponent(id)}`)
} as const;

// ── alarms ────────────────────────────────────────────────────────────────────
export type AlarmFilter = 'all' | 'active' | 'pending';

const alarmFilterQuery: Record<AlarmFilter, string> = {
  all: '',
  active: '&activeOnly=true',
  pending: '&pendingOnly=true',
};

export const alarms = {
  list: apiUrl('alarms'),
  page: (skip: number, take: number, filter: AlarmFilter = 'all', stationId?: string) => {
    const station = stationId ? `&stationId=${encodeURIComponent(stationId)}` : '';
    return apiUrl(`alarms?skip=${skip}&take=${take}${alarmFilterQuery[filter]}${station}`);
  },
  summary: (stationId?: string) => apiUrl(`alarms/summary${stationId ? `?stationId=${encodeURIComponent(stationId)}` : ''}`),
  ack: (id: string) => apiUrl(`alarms/${encodeURIComponent(id)}/ack`),
  unack: (id: string) => apiUrl(`alarms/${encodeURIComponent(id)}/unack`),
  operatorCall: apiUrl('alarms/operator-call'),
  operatorCallResolve: apiUrl('alarms/operator-call/resolve')
} as const;

// ── model-packages ────────────────────────────────────────────────────────────
export const modelPackages = {
  list: apiUrl('model-packages'),
  byId: (id: string) => apiUrl(`model-packages/${encodeURIComponent(id)}`),
  smoke: (id: string) => apiUrl(`model-packages/${encodeURIComponent(id)}/smoke`),
  preflight: apiUrl('model-packages/preflight'),
  import: apiUrl('model-packages/import')
} as const;

// ── modules ───────────────────────────────────────────────────────────────────
export const modules = {
  list: apiUrl('modules'),
  byId: (id: string) => apiUrl(`modules/${encodeURIComponent(id)}`),
  versions: (id: string) => apiUrl(`modules/${encodeURIComponent(id)}/versions`),
  extract: apiUrl('modules/extract')
} as const;

// ── template assets (P2) ─────────────────────────────────────────────────────
export const templateAssets = {
  list: apiUrl('template-assets'),
  create: apiUrl('template-assets'),
  byId: (id: string) => apiUrl(`template-assets/${encodeURIComponent(id)}`),
  versions: (id: string) => apiUrl(`template-assets/${encodeURIComponent(id)}/versions`),
  blob: (id: string, version: number) => apiUrl(`template-assets/${encodeURIComponent(id)}/versions/${version}/blob`)
} as const;

// ── model assets (P0) ────────────────────────────────────────────────────────
export const modelAssets = {
  list: apiUrl('model-assets'),
  create: apiUrl('model-assets'),
  byId: (id: string) => apiUrl(`model-assets/${encodeURIComponent(id)}`),
  versions: (id: string) => apiUrl(`model-assets/${encodeURIComponent(id)}/versions`),
  version: (id: string, version: number) => apiUrl(`model-assets/${encodeURIComponent(id)}/versions/${version}`),
  blob: (id: string, version: number) => apiUrl(`model-assets/${encodeURIComponent(id)}/versions/${version}/blob`),
  references: (id: string) => apiUrl(`model-assets/${encodeURIComponent(id)}/references`),
  exportVersion: (id: string, version: number) => apiUrl(`model-assets/${encodeURIComponent(id)}/versions/${version}/export`),
  importPackage: apiUrl('model-assets/import'),
  gcPreview: apiUrl('model-assets/gc/preview'),
  gc: apiUrl('model-assets/gc'),
  extract: apiUrl('model-assets/extract')
} as const;

// ── ai assistant ─────────────────────────────────────────────────────────────
export const ai = {
  status: apiUrl('ai/status'),
  circleDiagnosis: apiUrl('ai/diagnostics/circle'),
  diagnosisAdvisors: apiUrl('ai/diagnostics/advisors'),
  nodeDiagnosis: apiUrl('ai/diagnostics/node'),
  workflowDraft: apiUrl('ai/workflows/draft'),
  workflowValidate: apiUrl('ai/workflows/validate'),
  optimizationPlan: apiUrl('ai/optimization/plan'),
  optimizationRank: apiUrl('ai/optimization/rank'),
  optimizationSessions: apiUrl('ai/optimization/sessions'),
  optimizationSession: (id: string) => apiUrl(`ai/optimization/sessions/${encodeURIComponent(id)}`),
  optimizationSessionAdopt: (id: string) => apiUrl(`ai/optimization/sessions/${encodeURIComponent(id)}/adopt`),
  optimizationSessionReject: (id: string) => apiUrl(`ai/optimization/sessions/${encodeURIComponent(id)}/reject`),
  solutionSessions: apiUrl('ai/solutions/sessions'),
  solutionSession: (id: string) => apiUrl(`ai/solutions/sessions/${encodeURIComponent(id)}`),
  solutionSessionShadow: (id: string) => apiUrl(`ai/solutions/sessions/${encodeURIComponent(id)}/shadow`),
  solutionSessionApprove: (id: string) => apiUrl(`ai/solutions/sessions/${encodeURIComponent(id)}/approve`),
  solutionSessionRollback: (id: string) => apiUrl(`ai/solutions/sessions/${encodeURIComponent(id)}/rollback`),
  solutionSessionReject: (id: string) => apiUrl(`ai/solutions/sessions/${encodeURIComponent(id)}/reject`),
  suggestions: (take = 100) => apiUrl(`ai/suggestions?take=${take}`),
  suggestion: (id: string) => apiUrl(`ai/suggestions/${encodeURIComponent(id)}`),
  applySuggestion: (id: string) => apiUrl(`ai/suggestions/${encodeURIComponent(id)}/apply`),
  undoSuggestion: (id: string) => apiUrl(`ai/suggestions/${encodeURIComponent(id)}/undo`),
  rejectSuggestion: (id: string) => apiUrl(`ai/suggestions/${encodeURIComponent(id)}/reject`),
  plans: apiUrl('ai/plans'),
  plan: (id: string) => apiUrl(`ai/plans/${encodeURIComponent(id)}`),
  planFromSuggestion: (suggestionId: string) => apiUrl(`ai/plans/from-suggestion/${encodeURIComponent(suggestionId)}`),
  planFromOptimization: (sessionId: string) => apiUrl(`ai/plans/from-optimization/${encodeURIComponent(sessionId)}`),
  planFromSolution: (sessionId: string) => apiUrl(`ai/plans/from-solution/${encodeURIComponent(sessionId)}`),
  executePlan: (id: string) => apiUrl(`ai/plans/${encodeURIComponent(id)}/execute`),
  rollbackPlan: (id: string) => apiUrl(`ai/plans/${encodeURIComponent(id)}/rollback`),
  auditTraces: (take = 100) => apiUrl(`ai/audit/traces?take=${take}`),
  investigate: apiUrl('ai/investigate'),
  cases: (query?: string, nodeType?: string, take = 20) => {
    const params = new URLSearchParams();
    if (query) params.set('q', query);
    if (nodeType) params.set('nodeType', nodeType);
    params.set('take', String(take));
    return apiUrl(`ai/cases?${params.toString()}`);
  },
  workflowRefactor: apiUrl('ai/workflows/refactor'),
  opticalRecommend: apiUrl('ai/optical/recommend'),
  opticalDiagnose: (sessionId: string) => apiUrl(`ai/optical/sessions/${encodeURIComponent(sessionId)}/diagnose`),
  scriptGenerate: apiUrl('ai/scripts/generate'),
  scriptFix: apiUrl('ai/scripts/fix'),
  scriptReview: apiUrl('ai/scripts/review'),
  defectReviewPrioritize: apiUrl('ai/defect/review-prioritize'),
  modelShadowEvaluate: apiUrl('ai/models/shadow-evaluate'),
  spcExplain: apiUrl('ai/spc/explain'),
  calibrationDiagnose: apiUrl('ai/calibration/diagnose'),
  metrologyExplain: (studyId: string) => apiUrl(`ai/metrology/studies/${encodeURIComponent(studyId)}/explain`),
  operationsHandoffSummary: apiUrl('ai/operations/handoff-summary'),
  operationsAlarmsCorrelate: apiUrl('ai/operations/alarms/correlate'),
  cameraSyncDiagnose: (groupId: string) => apiUrl(`ai/camera-sync/groups/${encodeURIComponent(groupId)}/diagnose`),
  upgradeExplain: apiUrl('ai/upgrade/explain'),
  diagnosticsPreflightExplain: apiUrl('ai/diagnostics/preflight-explain'),
  diagnosticsCenterExplain: apiUrl('ai/diagnostics/center-explain'),
  deliveryPreflightRisk: apiUrl('ai/delivery/preflight-risk'),
  acceptanceSummarize: apiUrl('ai/acceptance/summarize'),
  pluginBenchmarkExplain: apiUrl('ai/plugins/benchmark-explain'),
  devicesHandshakeDiagnose: apiUrl('ai/devices/handshake-diagnose'),
  datasetsHealthCheck: apiUrl('ai/datasets/health-check'),
  ocrSuggestRules: apiUrl('ai/ocr/suggest-rules'),
  templatesGcExplain: apiUrl('ai/templates/gc-explain'),
  shadowExplainDisagreements: apiUrl('ai/shadow/explain-disagreements'),
  securityAuditExplain: apiUrl('ai/security/audit-explain'),
  securityApprovalContext: apiUrl('ai/security/approval-context'),
  templatesRecommend: apiUrl('ai/templates/recommend'),
  notificationsSummarize: apiUrl('ai/notifications/summarize'),
  promoteCase: apiUrl('ai/cases/promote')
} as const;

// ── diagnostics ───────────────────────────────────────────────────────────────
export const diagnostics = {
  summary: apiUrl('diagnostics/summary'),
  events: apiUrl('diagnostics/events?take=250'),
  assets: apiUrl('diagnostics/assets'),
  nodeDurations: apiUrl('diagnostics/node-durations'),
  deploymentPreflight: (probeBrowserVersion = false) =>
    apiUrl(`diagnostics/deployment-preflight${probeBrowserVersion ? '?probeBrowserVersion=true' : ''}`),
  bundle: apiUrl('diagnostics/bundle'),
  fieldPackage: apiUrl('diagnostics/field-package'),
  reproPackage: apiUrl('diagnostics/repro-package'),
  logLevel: apiUrl('diagnostics/log-level'),
  fieldObservability: (take = 20) => apiUrl(`observability/field?take=${take}`)
} as const;

// ── security ──────────────────────────────────────────────────────────────────
export const security = {
  users: apiUrl('security/users'),
  user: (id: string) => apiUrl(`security/users/${encodeURIComponent(id)}`),
  resetPassword: (id: string) => apiUrl(`security/users/${encodeURIComponent(id)}/reset-password`),
  unlock: (id: string) => apiUrl(`security/users/${encodeURIComponent(id)}/unlock`),
  serviceTokens: apiUrl('security/service-tokens'),
  rotateServiceToken: (id: string) => apiUrl(`security/service-tokens/${encodeURIComponent(id)}/rotate`),
  revokeServiceToken: (id: string) => apiUrl(`security/service-tokens/${encodeURIComponent(id)}/revoke`),
  audit: (query?: string) => apiUrl(query ? `audit?${query}` : 'audit'),
  verifyAudit: apiUrl('security/audit/verify')
} as const;

// ── hardware-provenance ──────────────────────────────────────────────────────
export const hardwareProvenance = {
  byKindAndId: (kind: string, id: string) => apiUrl(`hardware-provenance/${encodeURIComponent(kind)}/${encodeURIComponent(id)}`)
} as const;

// ── upgrade & node contracts ─────────────────────────────────────────────────
export const upgrade = {
  catalogContracts: apiUrl('catalog/contracts'),
  catalogContract: (nodeType: string) => apiUrl(`catalog/contracts/${encodeURIComponent(nodeType)}`),
  preflight: apiUrl('upgrade/preflight'),
  reports: apiUrl('upgrade/reports'),
  report: (bundleId: string) => apiUrl(`upgrade/reports/${encodeURIComponent(bundleId)}`),
  migrateContracts: apiUrl('workflows/migrate-contracts')
} as const;

// ── lights & optical tuning ──────────────────────────────────────────────────
export const lights = {
  list: apiUrl('lights'),
  byId: (id: string) => apiUrl(`lights/${encodeURIComponent(id)}`),
  connect: (id: string) => apiUrl(`lights/${encodeURIComponent(id)}/connect`),
  disconnect: (id: string) => apiUrl(`lights/${encodeURIComponent(id)}/disconnect`),
  channels: (id: string) => apiUrl(`lights/${encodeURIComponent(id)}/channels`),
  actuators: apiUrl('optical/actuators')
} as const;

export const opticalTuning = {
  sessions: apiUrl('optical-tuning/sessions'),
  session: (sessionId: string) => apiUrl(`optical-tuning/sessions/${encodeURIComponent(sessionId)}`),
  evaluate: (sessionId: string) => apiUrl(`optical-tuning/sessions/${encodeURIComponent(sessionId)}/evaluate`),
  autoOptimize: (sessionId: string) => apiUrl(`optical-tuning/sessions/${encodeURIComponent(sessionId)}/auto-optimize`),
  confirmManual: (sessionId: string) => apiUrl(`optical-tuning/sessions/${encodeURIComponent(sessionId)}/confirm-manual`),
  restoreBaseline: (sessionId: string) => apiUrl(`optical-tuning/sessions/${encodeURIComponent(sessionId)}/restore-baseline`)
} as const;

// ── failure-analysis-center ──────────────────────────────────────────────────
export const failureAnalysis = {
  list: (query?: string) => apiUrl(query ? `failure-analysis?${query}` : 'failure-analysis'),
  byId: (analysisId: string) => apiUrl(`failure-analysis/${encodeURIComponent(analysisId)}`),
  analyzeNg: (runId: string) => apiUrl(`failure-analysis/analyze-ng/${encodeURIComponent(runId)}`),
  analyzeTrace: (runId: string) => apiUrl(`failure-analysis/analyze-trace/${encodeURIComponent(runId)}`),
  verifyDataset: (analysisId: string) => apiUrl(`failure-analysis/${encodeURIComponent(analysisId)}/verify-dataset`),
  promoteCandidate: (analysisId: string) => apiUrl(`failure-analysis/${encodeURIComponent(analysisId)}/promote-candidate`)
} as const;

// ── customer-acceptance-reports ──────────────────────────────────────────────
export const acceptanceReports = {
  list: apiUrl('acceptance-reports'),
  generate: apiUrl('acceptance-reports/generate'),
  byId: (reportId: string) => apiUrl(`acceptance-reports/${encodeURIComponent(reportId)}`),
  exportExcel: (reportId: string) => apiUrl(`acceptance-reports/${encodeURIComponent(reportId)}/export/excel`),
  exportPdf: (reportId: string) => apiUrl(`acceptance-reports/${encodeURIComponent(reportId)}/export/pdf`),
  previewHtml: (reportId: string) => apiUrl(`acceptance-reports/${encodeURIComponent(reportId)}/preview.html`)
} as const;

// ── tasks (v1 unified status) ────────────────────────────────────────────────
export const tasks = {
  list: (query?: string) => apiV1Url(query ? `tasks?${query}` : 'tasks'),
  byId: (taskId: string) => apiV1Url(`tasks/${encodeURIComponent(taskId)}`)
} as const;

// ── algorithm-governance (defect, ocr, onnx, 3d) ─────────────────────────────
export const defectGovernance = {
  thresholds: (query?: string) => apiUrl(query ? `defect/thresholds?${query}` : 'defect/thresholds'),
  activateThreshold: (id: string) => apiUrl(`defect/thresholds/${encodeURIComponent(id)}/activate`),
  audits: (query?: string) => apiUrl(query ? `defect/thresholds/audits?${query}` : 'defect/thresholds/audits'),
  reviews: (query?: string) => apiUrl(query ? `defect/reviews?${query}` : 'defect/reviews'),
  decideReview: (id: string) => apiUrl(`defect/reviews/${encodeURIComponent(id)}/decide`)
} as const;

export const ocrTemplates = {
  list: (query?: string) => apiUrl(query ? `ocr/templates?${query}` : 'ocr/templates'),
  create: apiUrl('ocr/templates'),
  activate: (id: string) => apiUrl(`ocr/templates/${encodeURIComponent(id)}/activate`)
} as const;

export const modelGovernance = {
  versions: (query?: string) => apiUrl(query ? `model-packages/versions?${query}` : 'model-packages/versions'),
  registerVersion: apiUrl('model-packages/versions'),
  rollback: (id: string) => apiUrl(`model-packages/${encodeURIComponent(id)}/rollback`),
  verifySha256: (id: string) => apiUrl(`model-packages/${encodeURIComponent(id)}/verify-sha256`),
  shadowComparisons: (query?: string) => apiUrl(query ? `onnx/shadow-comparisons?${query}` : 'onnx/shadow-comparisons')
} as const;

export const metrologyThreeD = {
  studyReport: (id: string, format: 'json' | 'markdown' = 'json') =>
    apiUrl(`metrology/studies/${encodeURIComponent(id)}/3d-report?format=${format}`),
  studyHeatmap: (id: string) => apiUrl(`metrology/studies/${encodeURIComponent(id)}/3d-heatmap`),
  deviationReport: (format: 'json' | 'markdown' = 'json') =>
    apiUrl(`metrology/3d/deviation-report?format=${format}`)
} as const;

export const systemInfo = {
  components: apiUrl('system/components')
} as const;

export const license = {
  fingerprint: apiUrl('license/fingerprint'),
  status: apiUrl('license/status'),
  revocations: apiUrl('license/revocations'),
  audit: (limit = 100) => apiUrl(`license/audit?limit=${limit}`),
  import: apiUrl('license/import'),
  verify: apiUrl('license/verify')
} as const;

export const engineeringTemplates = {
  list: apiUrl('templates'),
  detail: (id: string) => apiUrl(`templates/${encodeURIComponent(id)}`),
  preflight: (id: string, version: number) => apiUrl(`templates/${encodeURIComponent(id)}/versions/${version}/preflight`),
  instantiate: (id: string, version: number) => apiUrl(`templates/${encodeURIComponent(id)}/versions/${version}/instantiate`),
  snapshots: (jobId: string) => apiUrl(`templates/projects/${encodeURIComponent(jobId)}/snapshots`),
  rollback: (jobId: string, snapshotId: string) =>
    apiUrl(`templates/projects/${encodeURIComponent(jobId)}/rollback/${encodeURIComponent(snapshotId)}`),
  diff: (id: string, fromVersion: number, toVersion: number) =>
    apiUrl(`templates/${encodeURIComponent(id)}/diff?fromVersion=${fromVersion}&toVersion=${toVersion}`)
} as const;

export const tuningHistory = {
  list: (workflowId: string) => apiUrl(`tuning/history/${encodeURIComponent(workflowId)}`),
  append: (workflowId: string) => apiUrl(`tuning/history/${encodeURIComponent(workflowId)}`),
  clear: (workflowId: string) => apiUrl(`tuning/history/${encodeURIComponent(workflowId)}`)
} as const;

export const debugResultLock = {
  byWorkflow: (workflowId: string) => apiUrl(`debug/result-lock/${encodeURIComponent(workflowId)}`)
} as const;


