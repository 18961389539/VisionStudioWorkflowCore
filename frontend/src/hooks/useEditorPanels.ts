/**
 * 编辑器的低频面板 / 弹窗开关（巨型组件拆分，2026-11-13）。
 * 每个开关独立持有，不做互斥；与拆分前一致。
 */
import { useMemo, useState } from 'react';
import type { PanelOpeners } from '../editor/appEditorMenus';

export function useEditorPanels() {
  const [pluginsOpen, setPluginsOpen] = useState(false);
  const [camerasOpen, setCamerasOpen] = useState(false);
  const [robotsOpen, setRobotsOpen] = useState(false);
  const [devicesOpen, setDevicesOpen] = useState(false);
  const [jobsOpen, setJobsOpen] = useState(false);
  const [tracesOpen, setTracesOpen] = useState(false);
  /** 从运行结果跳转到追溯时预置的运行 ID（打开即定位到那次运行） */
  const [traceRunId, setTraceRunId] = useState<string>();
  const [commandOpen, setCommandOpen] = useState(false);
  const [validationOpen, setValidationOpen] = useState(false);
  const [modelPackagesOpen, setModelPackagesOpen] = useState(false);
  const [modelAssetsOpen, setModelAssetsOpen] = useState(false);
  const [tuningOpen, setTuningOpen] = useState(false);
  const [opticalTuningOpen, setOpticalTuningOpen] = useState(false);
  const [failureAnalysisOpen, setFailureAnalysisOpen] = useState(false);
  const [acceptanceReportOpen, setAcceptanceReportOpen] = useState(false);
  const [algorithmGovernanceOpen, setAlgorithmGovernanceOpen] = useState(false);
  const [aiOpen, setAiOpen] = useState(false);
  const [modulesOpen, setModulesOpen] = useState(false);
  const [calibrationOpen, setCalibrationOpen] = useState(false);
  const [framesOpen, setFramesOpen] = useState(false);
  const [productionOpen, setProductionOpen] = useState(false);
  const [spcOpen, setSpcOpen] = useState(false);
  const [diagnosticsOpen, setDiagnosticsOpen] = useState(false);
  const [storageOpen, setStorageOpen] = useState(false);
  const [securityOpen, setSecurityOpen] = useState(false);
  const [hardwareProvenanceOpen, setHardwareProvenanceOpen] = useState(false);
  const [aboutOpen, setAboutOpen] = useState(false);
  const [shortcutsOpen, setShortcutsOpen] = useState(false);

  const anyOpen = pluginsOpen || camerasOpen || robotsOpen || devicesOpen || jobsOpen || tracesOpen
    || commandOpen || validationOpen || modelPackagesOpen || modelAssetsOpen || tuningOpen || opticalTuningOpen || failureAnalysisOpen || acceptanceReportOpen || algorithmGovernanceOpen || modulesOpen || aiOpen
    || calibrationOpen || framesOpen || productionOpen || spcOpen || diagnosticsOpen || storageOpen || securityOpen || hardwareProvenanceOpen
    || aboutOpen || shortcutsOpen;

  const openers = useMemo<PanelOpeners>(() => ({
    setCalibrationOpen, setTracesOpen, setJobsOpen, setValidationOpen, setTuningOpen, setOpticalTuningOpen, setFailureAnalysisOpen, setAcceptanceReportOpen, setAlgorithmGovernanceOpen, setModulesOpen, setAiOpen,
    setCamerasOpen, setRobotsOpen, setDevicesOpen, setProductionOpen, setSpcOpen, setDiagnosticsOpen, setStorageOpen, setSecurityOpen, setPluginsOpen,
    setModelPackagesOpen, setModelAssetsOpen, setFramesOpen, setHardwareProvenanceOpen, setShortcutsOpen, setAboutOpen
  }), []);

  return {
    pluginsOpen, setPluginsOpen, camerasOpen, setCamerasOpen, robotsOpen, setRobotsOpen, devicesOpen, setDevicesOpen,
    jobsOpen, setJobsOpen, tracesOpen, setTracesOpen, traceRunId, setTraceRunId, commandOpen, setCommandOpen,
    validationOpen, setValidationOpen, modelPackagesOpen, setModelPackagesOpen, modelAssetsOpen, setModelAssetsOpen,
    tuningOpen, setTuningOpen, opticalTuningOpen, setOpticalTuningOpen, failureAnalysisOpen, setFailureAnalysisOpen, acceptanceReportOpen, setAcceptanceReportOpen, algorithmGovernanceOpen, setAlgorithmGovernanceOpen, modulesOpen, setModulesOpen, calibrationOpen, setCalibrationOpen, framesOpen, setFramesOpen,
    aiOpen, setAiOpen,
    productionOpen, setProductionOpen, spcOpen, setSpcOpen, diagnosticsOpen, setDiagnosticsOpen, storageOpen, setStorageOpen, securityOpen, setSecurityOpen, hardwareProvenanceOpen, setHardwareProvenanceOpen,
    aboutOpen, setAboutOpen, shortcutsOpen, setShortcutsOpen,
    anyOpen,
    openers
  };
}
