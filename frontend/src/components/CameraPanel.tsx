import { useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Drawer, Form, Space, Table, Tabs, Tag, message } from 'antd';
import type { CameraAdapterDescriptor, CameraDescriptor, CameraDiscoveredDevice, CameraSettings, CameraSynchronizationGroup, CameraSynchronizationGroupStatus, CameraSynchronizationCaptureResult, CameraSynchronizationRunRecord, CameraSynchronizationStatistics, CameraSynchronizationPtpDiagnostics, CameraSynchronizationCommissioningTest, GigENetworkDiagnostics } from '../domain/types';
import { localizeStatus, type MessageKey } from '../i18n';
import { useI18n } from '../i18n/provider';
import { responseProblem } from '../services/apiErrors';
import { apiFetch, apiJson, apiJsonResult, cachedGet, invalidateCache, readJsonResponse, RequestToken } from '../services/apiClient';
import { apiUrl, cameras as cameraEndpoints, cameraSync } from '../services/endpoints';
import { useMonitorSnapshot } from '../hooks/useMonitorStream';
import CameraAcquisitionTab from './CameraAcquisitionTab';
import CameraDiagnosticsTab from './CameraDiagnosticsTab';
import CameraMediaTab from './CameraMediaTab';
import CameraParametersTab from './CameraParametersTab';
import CameraRegistrationTab from './CameraRegistrationTab';
import CameraSyncTab from './CameraSyncTab';
import { useCameraCommissioning } from './useCameraCommissioning';
import { useCameraMediaLibrary } from './useCameraMediaLibrary';
import { acquisitionColor, stateColor, type SyncGroupFormValues } from './cameraPanelShared';
import './CameraPanel.css';

// R04：轮询超时——请求挂起时必须暴露失败，而不是让旧数据静默伪装成最新。
const CAMERA_POLL_TIMEOUT_MS = 5000;
const CAMERA_GUIDE_DISMISSED_KEY = 'visionstudio.camera.guide.dismissed';

type Props = { open: boolean; onClose: () => void; initialTab?: 'acquisition' | 'media' };

// 各标签页已拆成独立组件，共享类型与状态色放在 cameraPanelShared.ts。

async function responseError(response: Response, fallback: string) {
  const problem = await responseProblem(response, fallback);
  return problem.whatHappened.zh;
}

/**
 * 实时预览缩略图：自己持有 500 ms tick。
 * 此前 tick 是 CameraPanel 的 state，一次 setState 就让整个面板（含媒体库表格与 6 个标签页的
 * items 数组）每 500 ms 重建一次；抽出来后只有 <img> 自己重渲染。
 */
function CameraPreviewThumb({ cameraId }: { cameraId: string }) {
  const { t } = useI18n();
  // 初值取时间戳：重新开始采集时组件会重新挂载，递增序号会从 0 重来而命中浏览器缓存，
  // 结果就是"刚启动却显示上一轮的旧帧"。
  const [tick, setTick] = useState(() => Date.now());
  useEffect(() => {
    const timer = window.setInterval(() => setTick((value) => value + 1), 500);
    return () => window.clearInterval(timer);
  }, []);
  return <img
    key={`${cameraId}-${tick}`}
    src={cameraEndpoints.preview(cameraId, `maxWidth=960&quality=78&t=${tick}`)}
    alt={t('camera.previewAlt', { id: cameraId })}
    onError={(event) => { event.currentTarget.style.opacity = '0.25'; }}
    onLoad={(event) => { event.currentTarget.style.opacity = '1'; }}
  />;
}

export default function CameraPanel({ open, onClose, initialTab = 'acquisition' }: Props) {
  const { t } = useI18n();
  const monitorSnapshot = useMonitorSnapshot(open);
  const [cameras, setCameras] = useState<CameraDescriptor[]>([]);
  const [adapters, setAdapters] = useState<CameraAdapterDescriptor[]>([]);
  const [discovered, setDiscovered] = useState<CameraDiscoveredDevice[]>([]);
  const [discoverDriver, setDiscoverDriver] = useState('basler-pylon');
  const [selectedDiscovered, setSelectedDiscovered] = useState<CameraDiscoveredDevice>();
  const [selectedId, setSelectedId] = useState('virtual-1');
  const [activeTab, setActiveTab] = useState<string>(initialTab);
  const [guideDismissed, setGuideDismissed] = useState(() => {
    try { return window.localStorage.getItem(CAMERA_GUIDE_DISMISSED_KEY) === '1'; } catch { return false; }
  });
  const [busy, setBusy] = useState<string>();
  const [form] = Form.useForm();
  const [vendorForm] = Form.useForm();
  const [settingsForm] = Form.useForm<CameraSettings>();
  const editedTriggerMode = Form.useWatch("triggerMode", settingsForm);
  const [syncGroups, setSyncGroups] = useState<CameraSynchronizationGroup[]>([]);
  const [selectedSyncId, setSelectedSyncId] = useState<string>();
  const [syncStatus, setSyncStatus] = useState<CameraSynchronizationGroupStatus>();
  const [syncCapture, setSyncCapture] = useState<CameraSynchronizationCaptureResult>();
  const [syncRuns, setSyncRuns] = useState<CameraSynchronizationRunRecord[]>([]);
  const [syncStatistics, setSyncStatistics] = useState<CameraSynchronizationStatistics>();
  const [syncPtpDiagnostics, setSyncPtpDiagnostics] = useState<CameraSynchronizationPtpDiagnostics>();
  const [gigeDiagnostics, setGigEDiagnostics] = useState<GigENetworkDiagnostics>();
  const [syncTests, setSyncTests] = useState<CameraSynchronizationCommissioningTest[]>([]);
  const [syncTestIterations, setSyncTestIterations] = useState(100);
  const [syncTestScheduled, setSyncTestScheduled] = useState(false);
  const [syncForm] = Form.useForm();
  const [messageApi, contextHolder] = message.useMessage();
  const media = useCameraMediaLibrary({ messageApi, setBusy });
  const { refreshMedia, mediaPageSize, mediaCollection, mediaLabel, setMediaPage } = media;
  useEffect(() => { setActiveTab(initialTab); }, [initialTab]);

  const selected = useMemo(() => cameras.find((camera) => camera.id === selectedId), [cameras, selectedId]);

  // R04：轮询代次 + 取消 + 超时——旧响应绝不覆盖新结果，挂起请求可被显式中断。
  // 轮询 token 仅在 refresh 作用域内使用（超时触发取消），无需组件级引用。
  const refreshGeneration = useRef(0);
  const refreshInFlight = useRef(false);

  const refresh = async (quiet = false) => {
    // F04：单次刷新完成前跳过本轮 tick——不取消仍在进行的请求（否则慢但健康的接口永远拿不到结果）。
    if (refreshInFlight.current) return;
    refreshInFlight.current = true;
    const generation = ++refreshGeneration.current;
    const token = new RequestToken();
    const timeout = window.setTimeout(() => token.cancel(), CAMERA_POLL_TIMEOUT_MS);
    try {
      const response = await apiFetch(cameraEndpoints.list, { signal: token.signal });
      if (generation !== refreshGeneration.current) return; // 旧响应：丢弃
      const data = await readJsonResponse<CameraDescriptor[]>(response, { errorLabel: '相机接口不可用' });
      // C06：body 解析后再核对一次代次，迟到 body 不得覆盖新状态。
      if (generation !== refreshGeneration.current) return;
      setCameras(data);
      if (!data.some((x) => x.id === selectedId) && data.length > 0) setSelectedId(data[0].id);
    } catch (error) {
      if (generation !== refreshGeneration.current) return;
      if (!quiet) messageApi.error(error instanceof Error ? error.message : '相机接口不可用');
    } finally {
      window.clearTimeout(timeout);
      refreshInFlight.current = false;
    }
  };

  const {
    commissioningForm, commissioning, features, featureEdits, setFeatureEdits,
    featureProfiles, selectedFeatureProfile, setSelectedFeatureProfile,
    profileId, setProfileId, profileName, setProfileName,
    clearCommissioning, refreshCommissioning, refreshFeatureProfiles,
    applyCommissioning, setFeature, captureFeatureProfile,
    applySavedFeatureProfile, deleteFeatureProfile, exportFeatureProfile, importFeatureProfileFile
  } = useCameraCommissioning({ selected, setBusy, refreshCameras: refresh, messageApi });

  const refreshAdapters = async (quiet = false) => {
    try {
      const data = await cachedGet<CameraAdapterDescriptor[]>(cameraEndpoints.adapters, { ttlMs: 60_000, errorLabel: '相机适配器接口不可用' });
      setAdapters(data);
      if (!data.some((x) => x.driver === discoverDriver) && data.length > 0) setDiscoverDriver(data[0].driver);
    } catch (error) {
      if (!quiet) messageApi.error(error instanceof Error ? error.message : '相机适配器接口不可用');
    }
  };

  const discoverVendor = async () => {
    if (!discoverDriver) return;
    setBusy('discover-vendor');
    try {
      const data = await apiJson<CameraDiscoveredDevice[]>(cameraEndpoints.discover(discoverDriver), { errorLabel: '发现相机失败' });
      setDiscovered(data); setSelectedDiscovered(undefined); vendorForm.resetFields();
      if (data.length === 0) messageApi.info('此适配器未发现相机');
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '发现相机失败'); }
    finally { setBusy(undefined); }
  };

  const selectDiscovered = (device: CameraDiscoveredDevice) => {
    setSelectedDiscovered(device);
    const suffix = (device.serialNumber || device.deviceKey).replace(/[^a-zA-Z0-9_-]/g, '').slice(-12).toLowerCase() || '1';
    const prefix = device.driver.startsWith('basler') ? 'basler' : 'hik';
    vendorForm.setFieldsValue({
      driver: device.driver, id: `${prefix}-${suffix}`, name: device.userDefinedName || `${device.vendor} ${device.model}`,
      serialNumber: device.serialNumber, userDefinedName: device.userDefinedName, deviceKey: device.deviceKey, ringCapacity: 4
    });
  };

  const registerVendor = async (values: { driver: string; id: string; name?: string; serialNumber?: string; userDefinedName?: string; deviceKey?: string; ringCapacity?: number }) => {
    setBusy('register-vendor');
    try {
      const data = await apiJson<CameraDescriptor>(apiUrl('cameras/vendor'), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(values), errorLabel: '注册厂商相机失败' });
      setSelectedId(data.id); await refresh(true); messageApi.success(`相机 ${data.id} 已注册`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '注册厂商相机失败'); }
    finally { setBusy(undefined); }
  };

  const refreshSyncGroups = async (quiet = false) => {
    try {
      const data = await apiJson<CameraSynchronizationGroup[]>(apiUrl('camera-sync/groups'), { errorLabel: '相机同步接口不可用' });
      setSyncGroups(data);
      const nextId = selectedSyncId && data.some((x) => x.id === selectedSyncId) ? selectedSyncId : data[0]?.id;
      if (nextId !== selectedSyncId) setSelectedSyncId(nextId);
    } catch (error) { if (!quiet) messageApi.error(error instanceof Error ? error.message : '相机同步接口不可用'); }
  };

  const refreshSyncStatus = async (quiet = false) => {
    if (!selectedSyncId) { setSyncStatus(undefined); return; }
    try {
      setSyncStatus(await apiJson<CameraSynchronizationGroupStatus>(cameraSync.groupStatus(selectedSyncId), { errorLabel: '同步状态不可用' }));
    } catch (error) { if (!quiet) messageApi.error(error instanceof Error ? error.message : '同步状态不可用'); }
  };

  const refreshSyncRuns = async (quiet = false) => {
    if (!selectedSyncId) { setSyncRuns([]); return; }
    try {
      setSyncRuns(await apiJson<CameraSynchronizationRunRecord[]>(cameraSync.runs(selectedSyncId), { errorLabel: '同步历史记录不可用' }));
    } catch (error) { if (!quiet) messageApi.error(error instanceof Error ? error.message : '同步历史记录不可用'); }
  };

  const refreshSyncStatistics = async (quiet = false) => {
    if (!selectedSyncId) { setSyncStatistics(undefined); return; }
    try {
      setSyncStatistics(await apiJson<CameraSynchronizationStatistics>(cameraSync.groupStatistics(selectedSyncId), { errorLabel: '同步统计不可用' }));
    } catch (error) { if (!quiet) messageApi.error(error instanceof Error ? error.message : '同步统计不可用'); }
  };

  const refreshSyncPtpDiagnostics = async (quiet = false) => {
    if (!selectedSyncId) { setSyncPtpDiagnostics(undefined); return; }
    try {
      setSyncPtpDiagnostics(await apiJson<CameraSynchronizationPtpDiagnostics>(cameraSync.groupPtpDiagnostics(selectedSyncId), { errorLabel: 'PTP 诊断不可用' }));
    } catch (error) { if (!quiet) messageApi.error(error instanceof Error ? error.message : 'PTP 诊断不可用'); }
  };

  const refreshGigEDiagnostics = async (quiet = false) => {
    if (!selectedSyncId) { setGigEDiagnostics(undefined); return; }
    try {
      setGigEDiagnostics(await apiJson<GigENetworkDiagnostics>(cameraSync.groupGigeDiagnostics(selectedSyncId), { errorLabel: 'GigE 网络诊断不可用' }));
    } catch (error) { if (!quiet) messageApi.error(error instanceof Error ? error.message : 'GigE 网络诊断不可用'); }
  };

  const startGigENetworkTest = async () => {
    if (!selectedSyncId) return;
    setBusy('gige-test-start');
    try {
      const response = await apiFetch(cameraSync.groupGigeTests(selectedSyncId), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ iterations: syncTestIterations, scheduled: syncTestScheduled, frameTimeoutMs: 3000, delayMs: 50, minimumSamples: Math.min(20, syncTestIterations) }) });
      if (!response.ok) throw new Error(await responseError(response, '启动 GigE 网络测试失败'));
      await refreshSyncTests(true); messageApi.success(`GigE 网络测试已启动（${syncTestIterations} 个周期）`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '启动 GigE 网络测试失败'); }
    finally { setBusy(undefined); }
  };

  const exportGigENetworkReport = async (testId: string) => {
    const result = await apiJsonResult<Record<string, unknown>>(cameraSync.gigeTestReport(testId), { errorLabel: 'GigE 网络报告不可用' });
    if (!result.ok) { messageApi.error(result.message); return; }
    const report = result.data;
    const blob = new Blob([JSON.stringify(report, null, 2)], { type: 'application/json' });
    const url = URL.createObjectURL(blob); const a = document.createElement('a'); a.href = url; a.download = `gige-network-commissioning-${testId}.json`; a.click(); URL.revokeObjectURL(url);
  };


  const refreshSyncTests = async (quiet = false) => {
    if (!selectedSyncId) { setSyncTests([]); return; }
    try {
      setSyncTests(await apiJson<CameraSynchronizationCommissioningTest[]>(cameraSync.groupCommissioningTests(selectedSyncId, 'limit=10'), { errorLabel: '调试测试记录不可用' }));
    } catch (error) { if (!quiet) messageApi.error(error instanceof Error ? error.message : '调试测试记录不可用'); }
  };

  const startSyncTest = async () => {
    if (!selectedSyncId) return;
    setBusy('sync-test-start');
    try {
      const response = await apiFetch(cameraSync.groupCommissioningTests(selectedSyncId), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ iterations: syncTestIterations, scheduled: syncTestScheduled, frameTimeoutMs: 3000, delayMs: 50, minimumSamples: Math.min(20, syncTestIterations) }) });
      if (!response.ok) throw new Error(await responseError(response, '启动调试测试失败'));
      await refreshSyncTests(true); messageApi.success(`调试测试已启动（${syncTestIterations} 轮）`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '启动调试测试失败'); }
    finally { setBusy(undefined); }
  };

  const cancelSyncTest = async (testId: string) => {
    const response = await apiFetch(cameraSync.commissioningTestCancel(testId), { method: 'POST' });
    if (!response.ok) messageApi.error(await responseError(response, '取消调试测试失败'));
    await refreshSyncTests(true);
  };

  const exportSyncTestReport = async (testId: string) => {
    const result = await apiJsonResult<Record<string, unknown>>(cameraSync.commissioningTestReport(testId), { errorLabel: '调试报告不可用' });
    if (!result.ok) { messageApi.error(result.message); return; }
    const report = result.data;
    const blob = new Blob([JSON.stringify(report, null, 2)], { type: 'application/json' });
    const url = URL.createObjectURL(blob); const a = document.createElement('a'); a.href = url; a.download = `camera-sync-commissioning-${testId}.json`; a.click(); URL.revokeObjectURL(url);
  };

  const exportSyncTestHtml = async (testId: string) => {
    const response = await apiFetch(cameraSync.commissioningTestReportHtml(testId));
    if (!response.ok) { messageApi.error(await responseError(response, '调试 HTML 报告不可用')); return; }
    const blob = await response.blob(); const url = URL.createObjectURL(blob); const a = document.createElement('a');
    a.href = url; a.download = `camera-sync-commissioning-${testId}.html`; a.click(); URL.revokeObjectURL(url);
  };

  const openSyncTestHtml = async (testId: string) => {
    const response = await apiFetch(cameraSync.commissioningTestReportHtml(testId));
    if (!response.ok) { messageApi.error(await responseError(response, '调试 HTML 报告不可用')); return; }
    const blob = await response.blob(); const url = URL.createObjectURL(blob);
    const opened = window.open(url, '_blank', 'noopener,noreferrer');
    if (!opened) messageApi.warning('浏览器阻止了报告页面，请使用“导出 HTML 报告”下载。');
    window.setTimeout(() => URL.revokeObjectURL(url), 60000);
  };

  const saveSyncGroup = async (values: SyncGroupFormValues) => {
    const id = String(values.id ?? '').trim();
    setBusy('sync-save');
    try {
      const payload = { ...values, id, cameraIds: values.cameraIds ?? [], groupMask: values.groupMask ?? -1 };
      const saved = await apiJson<CameraSynchronizationGroup>(cameraSync.group(id), { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload), errorLabel: 'Save synchronization group failed' });
      setSelectedSyncId(saved.id); await refreshSyncGroups(true); messageApi.success(`Synchronization group ${saved.name} saved`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : 'Save synchronization group failed'); }
    finally { setBusy(undefined); }
  };

  const runSyncTrigger = async (scheduled: boolean) => {
    if (!selectedSyncId) return;
    setBusy(scheduled ? 'sync-schedule' : 'sync-trigger');
    try {
      const endpoint = scheduled ? 'schedule' : 'trigger';
      const result = await apiJson<CameraSynchronizationCaptureResult>(cameraSync.groupAction(selectedSyncId, endpoint), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ scheduled, frameTimeoutMs: 3000 }), errorLabel: scheduled ? 'Scheduled Action Command failed' : 'Action Command failed' });
      setSyncCapture(result); await refreshSyncStatus(true); await refreshSyncRuns(true); await refreshSyncStatistics(true); await refreshSyncPtpDiagnostics(true);
      if (result.withinTolerance) messageApi.success(`Sync skew ${result.triggerSkewUs.toFixed(1)} µs`);
      else messageApi.warning(`Sync skew ${result.triggerSkewUs.toFixed(1)} µs exceeds ${result.maxAllowedSkewUs.toFixed(1)} µs`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : 'Synchronization trigger failed'); }
    finally { setBusy(undefined); }
  };

  const monitorCapturedAt = monitorSnapshot?.capturedAt;
  const selectedCameraId = selected?.id;
  const selectedDriver = selected?.driver;
  const selectedState = selected?.state;
  const selectedExposureUs = selected?.settings.exposureUs;
  const selectedGainDb = selected?.settings.gainDb;
  const selectedTargetFps = selected?.settings.targetFps;
  const selectedTriggerMode = selected?.settings.triggerMode;
  const selectedOutputPixelFormat = selected?.settings.outputPixelFormat;
  const selectedExternalTriggerSource = selected?.settings.externalTriggerSource;

  const effectActionsRef = useRef({
    refresh: () => undefined as unknown as Promise<void>,
    refreshAdapters: () => undefined as unknown as Promise<void>,
    refreshMedia: (_quiet: boolean, _page: number, _pageSize: number) => undefined as unknown as void | Promise<void>,
    refreshSyncGroups: () => undefined as unknown as Promise<void>,
    refreshSyncStatus: (_quiet?: boolean) => undefined as unknown as Promise<void>,
    refreshSyncRuns: (_quiet?: boolean) => undefined as unknown as Promise<void>,
    refreshSyncStatistics: (_quiet?: boolean) => undefined as unknown as Promise<void>,
    refreshSyncPtpDiagnostics: (_quiet?: boolean) => undefined as unknown as Promise<void>,
    refreshGigEDiagnostics: (_quiet?: boolean) => undefined as unknown as Promise<void>,
    refreshSyncTests: (_quiet?: boolean) => undefined as unknown as Promise<void>,
    refreshFeatureProfiles: (_quiet?: boolean) => undefined as unknown as Promise<void>,
    refreshCommissioning: (_quiet?: boolean) => undefined as unknown as Promise<void>,
    clearCommissioning: () => undefined as void,
    refreshQuiet: () => undefined as unknown as Promise<void>,
    mediaPageSize,
    syncGroups,
    syncForm,
    settingsForm,
    selected
  });

  useEffect(() => {
    if (!open) return;
    void effectActionsRef.current.refresh();
    void effectActionsRef.current.refreshAdapters();
    void effectActionsRef.current.refreshSyncGroups();
    // 2026-11-12：1 s 轮询改为推送触发（服务端内容变化才广播），定时器只做断线兜底。
    const timer = window.setInterval(() => { void effectActionsRef.current.refreshQuiet(); }, 10_000);
    return () => window.clearInterval(timer);
  }, [open]);

  // 相机列表/状态变化时立即刷新；预览仍由本地 500 ms tick 驱动，不经过网络。
  useEffect(() => {
    if (monitorCapturedAt !== undefined) void effectActionsRef.current.refreshQuiet();
  }, [monitorCapturedAt]);

  useEffect(() => {
    if (!open) return;
    setMediaPage(1);
    void effectActionsRef.current.refreshMedia(true, 1, effectActionsRef.current.mediaPageSize);
  }, [open, mediaCollection, mediaLabel, setMediaPage]);
  useEffect(() => {
    if (!open) return;
    void effectActionsRef.current.refreshSyncStatus(true);
    void effectActionsRef.current.refreshSyncRuns(true);
    void effectActionsRef.current.refreshSyncStatistics(true);
    void effectActionsRef.current.refreshSyncPtpDiagnostics(true);
    void effectActionsRef.current.refreshGigEDiagnostics(true);
    void effectActionsRef.current.refreshSyncTests(true);
  }, [open, selectedSyncId]);
  useEffect(() => {
    if (!open || !selectedSyncId || activeTab !== 'sync') return;
    // 同步测试的 1 s 轮询只在"同步"标签可见时需要：此前只要选中了同步分组就一直在拉，
    // 用户停在媒体库或诊断页时也在每秒发请求、每秒重渲染整个面板。
    const timer = window.setInterval(() => { void effectActionsRef.current.refreshSyncTests(true); }, 1000);
    return () => window.clearInterval(timer);
  }, [open, selectedSyncId, activeTab]);
  useEffect(() => {
    const group = syncGroups.find((x) => x.id === selectedSyncId);
    if (group) effectActionsRef.current.syncForm.setFieldsValue(group);
  }, [selectedSyncId, syncGroups]);
  useEffect(() => {
    const current = effectActionsRef.current.selected;
    if (current) effectActionsRef.current.settingsForm.setFieldsValue(current.settings);
  }, [selectedCameraId, selectedExposureUs, selectedGainDb, selectedTargetFps, selectedTriggerMode, selectedOutputPixelFormat, selectedExternalTriggerSource]);
  useEffect(() => {
    if (!open || !selectedCameraId) return;
    void effectActionsRef.current.refreshFeatureProfiles(true);
    if (selectedState !== 'Closed') void effectActionsRef.current.refreshCommissioning(true);
    else effectActionsRef.current.clearCommissioning();
  }, [open, selectedCameraId, selectedDriver, selectedState]);
  useEffect(() => {
    if (!open || !selectedId) return;
  }, [open, selectedId]);

  const command = async (id: string, action: 'open' | 'close' | 'start' | 'stop' | 'trigger') => {
    setBusy(`${id}:${action}`);
    try {
      const response = await apiFetch(cameraEndpoints.action(id, action), { method: 'POST' });
      if (!response.ok) throw new Error(await responseError(response, `${action} failed`));
      await refresh(true);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : `${action} failed`); }
    finally { setBusy(undefined); }
  };

  const saveSettings = async (values: CameraSettings) => {
    if (!selected) return;
    setBusy(`${selected.id}:settings`);
    try {
      const response = await apiFetch(cameraEndpoints.settings(selected.id), { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(values) });
      if (!response.ok) throw new Error(await responseError(response, 'Update settings failed'));
      await refresh(true); messageApi.success('Camera settings updated');
    } catch (error) { messageApi.error(error instanceof Error ? error.message : 'Update settings failed'); }
    finally { setBusy(undefined); }
  };

  effectActionsRef.current = {
    refresh: () => refresh(false),
    refreshQuiet: () => refresh(true),
    refreshAdapters: () => refreshAdapters(false),
    refreshMedia,
    refreshSyncGroups: () => refreshSyncGroups(false),
    refreshSyncStatus,
    refreshSyncRuns,
    refreshSyncStatistics,
    refreshSyncPtpDiagnostics,
    refreshGigEDiagnostics,
    refreshSyncTests,
    refreshFeatureProfiles,
    refreshCommissioning,
    clearCommissioning,
    mediaPageSize,
    syncGroups,
    syncForm,
    settingsForm,
    selected
  };

  const registerFile = async (values: { id: string; name?: string; source: string }) => {
    setBusy('register');
    try {
      const data = await apiJson<CameraDescriptor>(apiUrl('cameras/file'), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(values), errorLabel: 'Register file camera failed' });
      form.resetFields(); setSelectedId(data.id); await refresh(true); messageApi.success(`Camera ${data.id} registered`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : 'Register file camera failed'); }
    finally { setBusy(undefined); }
  };

  const canTrigger = selected?.settings.triggerMode === 'Software' || (selected?.settings.triggerMode === 'External' && selected?.capabilities.hostSimulatedExternalTrigger);
  const sourceOptions = [
    ...media.collections.map((x) => ({ value: x.source, label: `${x.name} (${x.itemCount} images)` })),
    ...media.mediaItems.slice(0, 40).map((x) => ({ value: x.source, label: `${x.collection}/${x.label}/${x.name}` }))
  ];

  // 接相机首日引导：每一步都用真实状态判定，不做手动勾选。
  const guideSteps: { titleKey: MessageKey; hintKey: MessageKey; done: boolean }[] = [
    { titleKey: 'camera.guide.step.register', hintKey: 'camera.guide.hint.register', done: cameras.length > 0 },
    { titleKey: 'camera.guide.step.open', hintKey: 'camera.guide.hint.open', done: Boolean(selected && selected.state !== 'Closed' && selected.state !== 'Faulted') },
    { titleKey: 'camera.guide.step.start', hintKey: 'camera.guide.hint.start', done: Boolean(selected && ['Running', 'WaitingTrigger', 'Starting'].includes(selected.acquisition.acquisitionState)) },
    { titleKey: 'camera.guide.step.frame', hintKey: 'camera.guide.hint.frame', done: Boolean(selected && selected.acquisition.lastSequence > 0) }
  ];
  const guideNext = guideSteps.findIndex((step) => !step.done);
  const guideActionLabel = guideNext === 0 ? t('camera.guide.action.register')
    : guideNext === 1 ? t('camera.guide.action.open')
      : guideNext === 2 ? t('camera.guide.action.start')
        : t('camera.guide.action.preview');
  const guideBusy = guideNext === 1 ? busy === `${selectedId}:open` : guideNext === 2 ? busy === `${selectedId}:start` : false;
  const runGuideAction = () => {
    if (guideNext === 0) { setActiveTab('registration'); return; }
    if (guideNext === 1 && selected) { void command(selected.id, 'open'); return; }
    if (guideNext === 2 && selected) { void command(selected.id, 'start'); return; }
    setActiveTab('acquisition');
  };
  const dismissGuide = () => {
    setGuideDismissed(true);
    try { window.localStorage.setItem(CAMERA_GUIDE_DISMISSED_KEY, '1'); } catch { /* 本地存储不可用不影响操作 */ }
  };
  const reopenGuide = () => {
    setGuideDismissed(false);
    try { window.localStorage.removeItem(CAMERA_GUIDE_DISMISSED_KEY); } catch { /* 忽略 */ }
  };

  return (
    <Drawer open={open} onClose={onClose} mask={false} size="min(1120px, 80vw)" title="相机采集运行时与媒体库" destroyOnHidden>
      {contextHolder}
      {guideDismissed
        ? <Button size="small" type="link" style={{ padding: 0, marginBottom: 8 }}
          onClick={reopenGuide}>{t('camera.guide.reopen')}</Button>
        : <section className="camera-onboarding" aria-label={t('camera.guide.title')}>
          <div className="camera-onboarding-head">
            <strong>{t('camera.guide.title')}</strong>
            <Button type="text" size="small" aria-label={t('camera.guide.dismiss')}
              style={{ flex: 'none', width: 22, height: 22, padding: 0, color: 'var(--vs-text-5)' }} onClick={dismissGuide}>×</Button>
          </div>
          <ol>
            {guideSteps.map((step, index) => <li key={step.titleKey}
              data-done={step.done ? 'true' : 'false'} data-current={index === guideNext ? 'true' : 'false'}>
              <span className="camera-onboarding-index" aria-hidden="true">{step.done ? '✓' : index + 1}</span>
              <div>
                <strong>{t(step.titleKey)}</strong>
                <span>{t(step.hintKey)}</span>
              </div>
            </li>)}
          </ol>
          <div className="camera-onboarding-actions">
            {guideNext >= 0
              ? <Button size="small" type="primary" loading={guideBusy}
                disabled={(guideNext === 1 || guideNext === 2) && !selected}
                onClick={runGuideAction}>{guideActionLabel}</Button>
              : <Tag color="green">{t('camera.guide.done')}</Tag>}
          </div>
        </section>}
      <div className="camera-runtime-grid">
        <section className="camera-device-list">
          <Space style={{ marginBottom: 10 }} wrap>
            <Button onClick={() => { refresh(); invalidateCache(cameraEndpoints.adapters); refreshAdapters(); }}>刷新</Button><Tag color="cyan">连续采集工作进程</Tag><Tag color="geekblue">环形缓冲区 × 4</Tag><Tag color="purple">共享帧租约</Tag>
          </Space>
          <Table<CameraDescriptor> size="small" pagination={false} rowKey="id" dataSource={cameras} rowClassName={(row) => row.id === selectedId ? 'camera-selected-row' : ''} onRow={(row) => ({ onClick: () => setSelectedId(row.id) })} columns={[
            { title: '编号', dataIndex: 'id', width: 120 }, { title: '驱动', dataIndex: 'driver', width: 78 },
            { title: '设备状态', dataIndex: 'state', width: 90, render: (value: string) => <Tag color={stateColor[value] ?? 'default'}>{localizeStatus(value)}</Tag> },
            { title: '采集状态', width: 118, render: (_: unknown, row) => <Tag color={acquisitionColor[row.acquisition.acquisitionState] ?? 'default'}>{localizeStatus(row.acquisition.acquisitionState)}</Tag> },
            { title: '帧率', width: 64, render: (_: unknown, row) => row.acquisition.actualFps.toFixed(1) }, { title: '序号', width: 70, render: (_: unknown, row) => row.acquisition.lastSequence },
            { title: '丢帧', width: 60, render: (_: unknown, row) => row.acquisition.ringOverwrites + row.acquisition.driverDroppedFrames }, { title: '来源', dataIndex: 'source', ellipsis: true }
          ]} />

          <div className="camera-command-row">
            <Button disabled={!selected} title={!selected ? '请先在列表中选择一台相机' : undefined} loading={busy === `${selectedId}:open`} onClick={() => selected && command(selected.id, 'open')}>打开设备</Button>
            <Button type="primary" disabled={!selected} title={!selected ? '请先在列表中选择一台相机' : undefined} loading={busy === `${selectedId}:start`} onClick={() => selected && command(selected.id, 'start')}>开始采集</Button>
            <Button disabled={!selected} title={!selected ? '请先在列表中选择一台相机' : undefined} loading={busy === `${selectedId}:stop`} onClick={() => selected && command(selected.id, 'stop')}>停止采集</Button>
            <Button disabled={!selected} title={!selected ? '请先在列表中选择一台相机' : undefined} loading={busy === `${selectedId}:close`} onClick={() => selected && command(selected.id, 'close')}>关闭设备</Button>
            <Button
              disabled={!selected || !canTrigger}
              title={!selected ? '请先在列表中选择一台相机' : !canTrigger ? '连续采集模式下无需手动触发；如需手动触发请在“参数”中切换为软件触发或外部触发' : '立即触发一帧'}
              loading={busy === `${selectedId}:trigger`}
              onClick={() => selected && command(selected.id, 'trigger')}
            >触发采集</Button>
          </div>
          <div className="camera-command-hint">
            {!selected
              ? '请先在列表中选择一台相机'
              : !canTrigger
                ? `当前为${selected.settings.triggerMode === 'Continuous' ? '连续采集' : '外部触发'}模式，无法手动触发`
                : '操作按钮已按设备状态启用'}
          </div>

        </section>

        {/* 右列：实时预览常驻 + 按任务分标签（采集 / 参数 / 同步 / 诊断 / 设备注册 / 媒体库） */}
        <section className="camera-main-section">
          <div className="camera-preview-panel">
            <div className="camera-preview-title"><strong>{selected?.name ?? '未选择相机'}</strong><span>{selected?.id}</span></div>
            {selected && selected.acquisition.acquisitionState !== 'Stopped' && selected.acquisition.acquisitionState !== 'Faulted' ? <CameraPreviewThumb cameraId={selectedId} /> : <div className="camera-preview-empty">开始采集后即可预览</div>}
            <Alert type="info" showIcon title="预览和工作流共用同一采集流" description="CameraAcquisitionWorker 只采集一次；网页预览和“采集图像”节点分别从有界 CameraFrameHub 获取独立帧租约。" />
          </div>
          <Tabs
            activeKey={activeTab}
            onChange={setActiveTab}
            items={[
              { key: 'acquisition', label: '采集', children: <CameraAcquisitionTab
                busy={busy}
                selected={selected}
                settingsForm={settingsForm}
                saveSettings={saveSettings}
                editedTriggerMode={editedTriggerMode}
              /> },
              { key: 'parameters', label: '参数', children: <CameraParametersTab
                busy={busy}
                selected={selected}
                commissioning={commissioning}
                commissioningForm={commissioningForm}
                refreshCommissioning={refreshCommissioning}
                applyCommissioning={applyCommissioning}
                profileId={profileId}
                setProfileId={setProfileId}
                profileName={profileName}
                setProfileName={setProfileName}
                captureFeatureProfile={captureFeatureProfile}
                selectedFeatureProfile={selectedFeatureProfile}
                setSelectedFeatureProfile={setSelectedFeatureProfile}
                featureProfiles={featureProfiles}
                applySavedFeatureProfile={applySavedFeatureProfile}
                exportFeatureProfile={exportFeatureProfile}
                importFeatureProfileFile={importFeatureProfileFile}
                deleteFeatureProfile={deleteFeatureProfile}
                features={features}
                featureEdits={featureEdits}
                setFeatureEdits={setFeatureEdits}
                setFeature={setFeature}
              /> },
              { key: 'sync', label: '同步', children: <CameraSyncTab
                busy={busy}
                selectedSyncId={selectedSyncId}
                setSelectedSyncId={setSelectedSyncId}
                syncGroups={syncGroups}
                refreshSyncGroups={refreshSyncGroups}
                refreshSyncStatus={refreshSyncStatus}
                runSyncTrigger={runSyncTrigger}
                syncStatus={syncStatus}
                syncCapture={syncCapture}
                syncStatistics={syncStatistics}
                refreshSyncStatistics={refreshSyncStatistics}
              /> },
              { key: 'diagnostics', label: '诊断', children: <CameraDiagnosticsTab
                busy={busy}
                selected={selected}
                adapters={adapters}
                cameras={cameras}
                selectedSyncId={selectedSyncId}
                syncForm={syncForm}
                saveSyncGroup={saveSyncGroup}
                syncPtpDiagnostics={syncPtpDiagnostics}
                refreshSyncPtpDiagnostics={refreshSyncPtpDiagnostics}
                gigeDiagnostics={gigeDiagnostics}
                refreshGigEDiagnostics={refreshGigEDiagnostics}
                startGigENetworkTest={startGigENetworkTest}
                syncTestIterations={syncTestIterations}
                setSyncTestIterations={setSyncTestIterations}
                syncTests={syncTests}
                syncTestScheduled={syncTestScheduled}
                setSyncTestScheduled={setSyncTestScheduled}
                startSyncTest={startSyncTest}
                refreshSyncTests={refreshSyncTests}
                cancelSyncTest={cancelSyncTest}
                openSyncTestHtml={openSyncTestHtml}
                exportSyncTestHtml={exportSyncTestHtml}
                exportSyncTestReport={exportSyncTestReport}
                exportGigENetworkReport={exportGigENetworkReport}
                syncRuns={syncRuns}
                refreshSyncRuns={refreshSyncRuns}
                refreshSyncStatistics={refreshSyncStatistics}
              /> },
              { key: 'registration', label: '设备注册', children: <CameraRegistrationTab
                busy={busy}
                adapters={adapters}
                discoverDriver={discoverDriver}
                setDiscoverDriver={setDiscoverDriver}
                setDiscovered={setDiscovered}
                setSelectedDiscovered={setSelectedDiscovered}
                discoverVendor={discoverVendor}
                discovered={discovered}
                selectDiscovered={selectDiscovered}
                selectedDiscovered={selectedDiscovered}
                vendorForm={vendorForm}
                registerVendor={registerVendor}
                form={form}
                registerFile={registerFile}
                sourceOptions={sourceOptions}
              /> },
              { key: 'media', label: '媒体库', children: <CameraMediaTab
                busy={busy}
                {...media}
                onCopyMessage={(text) => { messageApi.success(text); }}
                applyMediaAsFileCameraSource={(source) => {
                  form.setFieldsValue({ source });
                  setActiveTab('registration');
                  messageApi.success('已填入文件相机来源，请确认编号并点击注册');
                }}
              /> }
            ]}
          />
        </section>
      </div>
    </Drawer>
  );
}
