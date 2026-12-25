# API Idempotency Requirements (Generated)

- Total idempotent routes: **358**
- Explicit `Idempotency-Key` (`POST`/`PATCH`): **34**
- Implicitly idempotent (`GET`/`PUT`/`DELETE`): **324**

## Explicit Idempotency-Key Routes

| Method | Path | Module | Auth Policy | Audit |
|---|---|---|---|---|
| `POST` | `/api/ai/optimization/sessions` | Ai | `Engineer` | Yes |
| `POST` | `/api/ai/optimization/sessions/{id}/adopt` | Ai | `Engineer` | Yes |
| `POST` | `/api/ai/optimization/sessions/{id}/reject` | Ai | `Engineer` | Yes |
| `POST` | `/api/ai/plans/{id}/execute` | Ai | `Engineer` | Yes |
| `POST` | `/api/ai/plans/{id}/rollback` | Ai | `Engineer` | Yes |
| `POST` | `/api/jobs/{id}/rollback/{version:int}` | Job | `ProcessEdit` | Yes |
| `POST` | `/api/jobs/{id}/versions/{version:int}/publish` | Job | `ProcessEdit` | Yes |
| `POST` | `/api/model-packages/import` | ModelPackage | `Engineer` | Yes |
| `POST` | `/api/plugin-packages/install` | PluginPackage | `Administrator` | Yes |
| `POST` | `/api/plugin-packages/{id}/rollback` | PluginPackage | `Administrator` | Yes |
| `POST` | `/api/plugin-packages/{id}/versions/{version}/select` | PluginPackage | `Administrator` | Yes |
| `POST` | `/api/production/maturity-policy` | Production | `Administrator` | Yes |
| `POST` | `/api/production/recipe-deliveries` | RecipeDelivery | `StationDelivery` | Yes |
| `POST` | `/api/production/recipe-deliveries/{id}/publish` | RecipeDelivery | `ProcessEdit` | Yes |
| `POST` | `/api/production/recipe-rollouts` | RecipeDelivery | `ProcessEdit` | Yes |
| `POST` | `/api/production/recipe-switch` | ProductionWorkstation | `Operator` | Yes |
| `POST` | `/api/production/recover` | Production | `Operator` | Yes |
| `POST` | `/api/production/runtimes/start-all` | Production | `StationControl` | Yes |
| `POST` | `/api/production/runtimes/stop-all` | Production | `StationControl` | Yes |
| `POST` | `/api/production/runtimes/{stationId}/recover` | Production | `Operator` | Yes |
| `POST` | `/api/production/runtimes/{stationId}/start` | Production | `StationControl` | Yes |
| `POST` | `/api/production/runtimes/{stationId}/stop` | Production | `StationControl` | Yes |
| `POST` | `/api/production/start` | Production | `StationControl` | Yes |
| `POST` | `/api/production/stations/control` | ProductionWorkstation | `Operator` | Yes |
| `POST` | `/api/production/stop` | Production | `StationControl` | Yes |
| `POST` | `/api/storage/backups/{backupId}/drill` | Storage | `Administrator` | Yes |
| `POST` | `/api/storage/cleanup` | Storage | `Administrator` | Yes |
| `POST` | `/api/storage/restore` | Storage | `Administrator` | Yes |
| `POST` | `/api/storage/tiering/run` | Storage | `Administrator` | Yes |
| `POST` | `/api/traces/archive` | Trace | `Administrator` | Yes |
| `POST` | `/api/traces/index/rebuild` | Trace | `Administrator` | Yes |
| `POST` | `/api/workflows/legacy-nodes/migrate` | WorkflowStore | `Administrator` | Yes |
| `POST` | `/api/workflows/{id}/overwrite` | WorkflowStore | `Administrator` | Yes |
| `POST` | `/api/workflows/{id}/versions/{versionId}/restore` | WorkflowStore | `Engineer` | Yes |

## Implicitly Idempotent Routes (`GET` / `PUT` / `DELETE`)

| Method | Path | Module | Auth Policy |
|---|---|---|---|
| `GET` | `/api/acceptance-reports/` | AcceptanceReport | `Engineer` |
| `GET` | `/api/acceptance-reports/{reportId}` | AcceptanceReport | `Engineer` |
| `GET` | `/api/acceptance-reports/{reportId}/export/excel` | AcceptanceReport | `Engineer` |
| `GET` | `/api/acceptance-reports/{reportId}/export/pdf` | AcceptanceReport | `Engineer` |
| `GET` | `/api/acceptance-reports/{reportId}/preview.html` | AcceptanceReport | `Engineer` |
| `GET` | `/api/ai/audit/traces` | Ai | `Engineer` |
| `GET` | `/api/ai/audit/traces/{traceId}` | Ai | `Engineer` |
| `GET` | `/api/ai/cases` | Ai | `Engineer` |
| `GET` | `/api/ai/diagnostics/advisors` | Ai | `Engineer` |
| `GET` | `/api/ai/optimization/sessions` | Ai | `Engineer` |
| `GET` | `/api/ai/optimization/sessions/{id}` | Ai | `Engineer` |
| `GET` | `/api/ai/plans` | Ai | `Engineer` |
| `GET` | `/api/ai/plans/{id}` | Ai | `Engineer` |
| `GET` | `/api/ai/root-cause/{reportId}` | Ai | `Engineer` |
| `GET` | `/api/ai/solutions/sessions` | Ai | `Engineer` |
| `GET` | `/api/ai/solutions/sessions/{id}` | Ai | `Engineer` |
| `GET` | `/api/ai/status` | Ai | `Engineer` |
| `GET` | `/api/ai/suggestions` | Ai | `Engineer` |
| `GET` | `/api/ai/suggestions/{id}` | Ai | `Engineer` |
| `GET` | `/api/alarms` | Production | `StationRead` |
| `GET` | `/api/alarms/summary` | Production | `StationRead` |
| `GET` | `/api/audit` | Security | `AuditRead` |
| `GET` | `/api/auth/me` | Security | `Authenticated` |
| `GET` | `/api/auth/status` | Security | `Anonymous` |
| `GET` | `/api/calibration/providers` | Calibration | `VisionEdit` |
| `GET` | `/api/calibration/wizard/handeye/sessions` | Calibration | `VisionEdit` |
| `DELETE` | `/api/calibration/wizard/handeye/sessions/{sessionId}` | Calibration | `Engineer` |
| `GET` | `/api/calibration/wizard/handeye/sessions/{sessionId}` | Calibration | `VisionEdit` |
| `GET` | `/api/calibration/wizard/handeye3d/sessions` | Calibration | `VisionEdit` |
| `DELETE` | `/api/calibration/wizard/handeye3d/sessions/{sessionId}` | Calibration | `Engineer` |
| `GET` | `/api/calibration/wizard/handeye3d/sessions/{sessionId}` | Calibration | `VisionEdit` |
| `DELETE` | `/api/calibration/wizard/sessions/{sessionId}` | Calibration | `Engineer` |
| `GET` | `/api/calibration/wizard/sessions/{sessionId}` | Calibration | `VisionEdit` |
| `GET` | `/api/calibration/wizard/sessions/{sessionId}/export` | Calibration | `VisionEdit` |
| `GET` | `/api/calibration/wizard/sessions/{sessionId}/hints` | Calibration | `VisionEdit` |
| `DELETE` | `/api/calibration/wizard/sessions/{sessionId}/views/{index:int}` | Calibration | `Engineer` |
| `GET` | `/api/calibrations` | Calibration | `VisionEdit` |
| `GET` | `/api/calibrations/{id}` | Calibration | `VisionEdit` |
| `GET` | `/api/calibrations/{id}/published` | Calibration | `VisionEdit` |
| `GET` | `/api/calibrations/{id}/versions/{version:int}` | Calibration | `VisionEdit` |
| `GET` | `/api/camera-feature-profiles` | CameraFeatureProfile | `Engineer` |
| `DELETE` | `/api/camera-feature-profiles/{id}` | CameraFeatureProfile | `DeviceEdit` |
| `GET` | `/api/camera-feature-profiles/{id}` | CameraFeatureProfile | `Engineer` |
| `GET` | `/api/camera-intrinsics` | Calibration | `VisionEdit` |
| `GET` | `/api/camera-intrinsics/{id}` | Calibration | `VisionEdit` |
| `GET` | `/api/camera-intrinsics/{id}/published` | Calibration | `VisionEdit` |
| `GET` | `/api/camera-intrinsics/{id}/versions/{version:int}` | Calibration | `VisionEdit` |
| `GET` | `/api/camera-sync/commissioning-tests/{testId}` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/commissioning-tests/{testId}/report` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/commissioning-tests/{testId}/report.html` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/gige-network-tests/{testId}/report` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/groups` | CameraSynchronization | `Engineer` |
| `DELETE` | `/api/camera-sync/groups/{id}` | CameraSynchronization | `Engineer` |
| `GET` | `/api/camera-sync/groups/{id}` | CameraSynchronization | `Engineer` |
| `PUT` | `/api/camera-sync/groups/{id}` | CameraSynchronization | `Engineer` |
| `GET` | `/api/camera-sync/groups/{id}/commissioning-tests` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/groups/{id}/gige-network-diagnostics` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/groups/{id}/ptp-diagnostics` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/groups/{id}/statistics` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/groups/{id}/status` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/runs` | CameraSynchronization | `Operator` |
| `GET` | `/api/camera-sync/runs/{runId}` | CameraSynchronization | `Operator` |
| `GET` | `/api/cameras` | Camera | `Engineer` |
| `GET` | `/api/cameras/adapters` | Camera | `Engineer` |
| `GET` | `/api/cameras/discover` | Camera | `Engineer` |
| `GET` | `/api/cameras/{id}/commissioning` | CameraFeatureProfile | `Engineer` |
| `PUT` | `/api/cameras/{id}/commissioning` | CameraFeatureProfile | `DeviceEdit` |
| `GET` | `/api/cameras/{id}/features` | CameraFeatureProfile | `Engineer` |
| `PUT` | `/api/cameras/{id}/features/{key}` | CameraFeatureProfile | `DeviceEdit` |
| `GET` | `/api/cameras/{id}/preview` | Camera | `Engineer` |
| `PUT` | `/api/cameras/{id}/settings` | Camera | `DeviceEdit` |
| `GET` | `/api/cameras/{id}/transport-telemetry` | Camera | `Engineer` |
| `GET` | `/api/catalog` | System | `Authenticated` |
| `GET` | `/api/catalog/contracts` | UpgradeCompatibility | `Authenticated` |
| `GET` | `/api/catalog/contracts/{nodeType}` | UpgradeCompatibility | `Authenticated` |
| `GET` | `/api/catalog/meta` | System | `Authenticated` |
| `GET` | `/api/critical-actions/approvals` | CriticalAction | `Authenticated` |
| `GET` | `/api/critical-actions/approvals/{id}` | CriticalAction | `Authenticated` |
| `DELETE` | `/api/debug/result-lock/{workflowId}` | DebugSession | `Engineer` |
| `GET` | `/api/debug/result-lock/{workflowId}` | DebugSession | `Engineer` |
| `PUT` | `/api/debug/result-lock/{workflowId}` | DebugSession | `Engineer` |
| `DELETE` | `/api/debug/sessions/{sessionId}` | DebugSession | `Engineer` |
| `GET` | `/api/debug/sessions/{sessionId}` | DebugSession | `Engineer` |
| `GET` | `/api/defect/drift` | DefectGovernance | `Engineer` |
| `GET` | `/api/defect/metrics/error-rates` | DefectGovernance | `Engineer` |
| `GET` | `/api/defect/reviews` | DefectGovernance | `Engineer` |
| `GET` | `/api/defect/thresholds` | DefectGovernance | `Engineer` |
| `GET` | `/api/defect/thresholds/audits` | DefectGovernance | `Engineer` |
| `GET` | `/api/device-address-templates` | Device | `Authenticated` |
| `GET` | `/api/device-profiles` | Device | `Authenticated` |
| `GET` | `/api/devices` | Device | `Authenticated` |
| `DELETE` | `/api/devices/{id}` | Device | `Engineer` |
| `GET` | `/api/devices/{id}` | Device | `Authenticated` |
| `PUT` | `/api/devices/{id}/settings` | Device | `Engineer` |
| `PUT` | `/api/devices/{id}/tags` | Device | `Engineer` |
| `GET` | `/api/devices/{id}/tags/{tagId}` | Device | `Authenticated` |
| `PUT` | `/api/devices/{id}/tags/{tagId}` | Device | `Engineer` |
| `GET` | `/api/diagnostics/assets` | Diagnostics | `Operator` |
| `GET` | `/api/diagnostics/bundle` | Diagnostics | `Administrator` |
| `GET` | `/api/diagnostics/deployment-preflight` | Diagnostics | `Operator` |
| `GET` | `/api/diagnostics/events` | Diagnostics | `Operator` |
| `GET` | `/api/diagnostics/log-level` | Diagnostics | `Operator` |
| `PUT` | `/api/diagnostics/log-level` | Diagnostics | `Administrator` |
| `GET` | `/api/diagnostics/metrics` | Metrics | `Operator` |
| `GET` | `/api/diagnostics/node-durations` | Diagnostics | `Operator` |
| `GET` | `/api/diagnostics/node-spans` | Diagnostics | `Operator` |
| `GET` | `/api/diagnostics/run-counters` | Diagnostics | `Operator` |
| `GET` | `/api/diagnostics/summary` | Diagnostics | `Operator` |
| `GET` | `/api/diagnostics/vision-health` | Diagnostics | `Operator` |
| `GET` | `/api/failure-analysis/` | FailureAnalysis | `Engineer` |
| `GET` | `/api/failure-analysis/{analysisId}` | FailureAnalysis | `Engineer` |
| `GET` | `/api/hand-eye-calibrations` | Calibration | `VisionEdit` |
| `GET` | `/api/hand-eye-calibrations/{id}` | Calibration | `VisionEdit` |
| `GET` | `/api/hand-eye-calibrations/{id}/published` | Calibration | `VisionEdit` |
| `GET` | `/api/hand-eye-calibrations/{id}/versions/{version:int}` | Calibration | `VisionEdit` |
| `GET` | `/api/hand-eye3d-calibrations` | Calibration | `VisionEdit` |
| `GET` | `/api/hand-eye3d-calibrations/{id}` | Calibration | `VisionEdit` |
| `GET` | `/api/hand-eye3d-calibrations/{id}/published` | Calibration | `VisionEdit` |
| `GET` | `/api/hand-eye3d-calibrations/{id}/versions/{version:int}` | Calibration | `VisionEdit` |
| `GET` | `/api/hardware-provenance` | HardwareProvenance | `Authenticated` |
| `DELETE` | `/api/hardware-provenance/{kind}/{id}` | HardwareProvenance | `Engineer` |
| `GET` | `/api/hardware-provenance/{kind}/{id}` | HardwareProvenance | `Authenticated` |
| `PUT` | `/api/hardware-provenance/{kind}/{id}` | HardwareProvenance | `Engineer` |
| `GET` | `/api/health` | System | `Operator` |
| `GET` | `/api/host-mode` | System | `Authenticated` |
| `GET` | `/api/investigations` | Investigation | `Authenticated` |
| `GET` | `/api/investigations/for-trace/{runId}` | Investigation | `Authenticated` |
| `GET` | `/api/investigations/trends` | Investigation | `Authenticated` |
| `GET` | `/api/investigations/{id}` | Investigation | `Authenticated` |
| `PUT` | `/api/investigations/{id}` | Investigation | `Engineer` |
| `GET` | `/api/investigations/{id}/verification-evidence` | Investigation | `Engineer` |
| `GET` | `/api/jobs` | Job | `Authenticated` |
| `GET` | `/api/jobs/{id}` | Job | `Authenticated` |
| `GET` | `/api/jobs/{id}/dependencies` | Job | `Engineer` |
| `GET` | `/api/jobs/{id}/dependencies/validate` | Job | `Engineer` |
| `GET` | `/api/jobs/{id}/parameters` | RecipeParameter | `Engineer` |
| `PUT` | `/api/jobs/{id}/parameters` | RecipeParameter | `ProcessEdit` |
| `GET` | `/api/jobs/{id}/versions/{fromVersion:int}/diff/{toVersion:int}` | ProductRecipe | `Engineer` |
| `GET` | `/api/jobs/{id}/versions/{version:int}` | Job | `Authenticated` |
| `GET` | `/api/jobs/{id}/versions/{version:int}/parameterization` | RecipeParameter | `Engineer` |
| `GET` | `/api/jobs/{id}/versions/{version:int}/validation-candidates` | ProductRecipe | `Engineer` |
| `GET` | `/api/license/audit` | License | `Engineer` |
| `GET` | `/api/license/fingerprint` | License | `Operator` |
| `GET` | `/api/license/revocations` | License | `Engineer` |
| `GET` | `/api/license/status` | License | `Operator` |
| `GET` | `/api/lights` | LightController | `Engineer` |
| `GET` | `/api/lights/{id}` | LightController | `Engineer` |
| `PUT` | `/api/lights/{id}/channels` | LightController | `DeviceEdit` |
| `GET` | `/api/media/collections` | Media | `Authenticated` |
| `GET` | `/api/media/integrity` | Media | `Engineer` |
| `DELETE` | `/api/media/items` | Media | `Engineer` |
| `GET` | `/api/media/items` | Media | `Authenticated` |
| `DELETE` | `/api/media/linked-sources` | Media | `Engineer` |
| `GET` | `/api/media/linked-sources` | Media | `Engineer` |
| `GET` | `/api/media/linked-sources/items` | Media | `Engineer` |
| `GET` | `/api/media/linked-sources/preview` | Media | `Engineer` |
| `GET` | `/api/media/linked-sources/thumbnail` | Media | `Engineer` |
| `GET` | `/api/media/manifest` | Media | `Engineer` |
| `GET` | `/api/media/preview` | Media | `Authenticated` |
| `GET` | `/api/media/sources` | Media | `Engineer` |
| `GET` | `/api/media/status` | Media | `Authenticated` |
| `GET` | `/api/media/thumbnail` | Media | `Authenticated` |
| `GET` | `/api/metrology/datasets/{dataset}/samples` | Metrology | `ResultsRead` |
| `GET` | `/api/metrology/studies` | Metrology | `ResultsRead` |
| `DELETE` | `/api/metrology/studies/{id}` | Metrology | `Engineer` |
| `GET` | `/api/metrology/studies/{id}` | Metrology | `ResultsRead` |
| `GET` | `/api/metrology/studies/{id}/3d-heatmap` | ThreeDReport | `ResultsRead` |
| `GET` | `/api/metrology/studies/{id}/3d-report` | ThreeDReport | `ResultsRead` |
| `GET` | `/api/metrology/studies/{id}/export.xlsx` | Metrology | `ResultsRead` |
| `GET` | `/api/metrology/studies/{id}/report.html` | Metrology | `ResultsRead` |
| `GET` | `/api/metrology/studies/{id}/report.md` | Metrology | `ResultsRead` |
| `GET` | `/api/metrology/studies/{id}/report.pdf` | Metrology | `ResultsRead` |
| `GET` | `/api/model-assets` | ModelAsset | `Authenticated` |
| `GET` | `/api/model-assets/gc/preview` | ModelAsset | `Authenticated` |
| `DELETE` | `/api/model-assets/{id}` | ModelAsset | `Engineer` |
| `GET` | `/api/model-assets/{id}` | ModelAsset | `Authenticated` |
| `GET` | `/api/model-assets/{id}/references` | ModelAsset | `Authenticated` |
| `GET` | `/api/model-assets/{id}/versions/{version:int}` | ModelAsset | `Authenticated` |
| `GET` | `/api/model-assets/{id}/versions/{version:int}/blob` | ModelAsset | `Authenticated` |
| `GET` | `/api/model-assets/{id}/versions/{version:int}/export` | ModelAsset | `Authenticated` |
| `GET` | `/api/model-packages` | ModelPackage | `Engineer` |
| `GET` | `/api/model-packages/versions` | ModelPackage | `Engineer` |
| `DELETE` | `/api/model-packages/{id}` | ModelPackage | `Engineer` |
| `GET` | `/api/model-packages/{id}` | ModelPackage | `Engineer` |
| `GET` | `/api/model-packages/{id}/comparisons` | ModelPackage | `Engineer` |
| `GET` | `/api/model-packages/{id}/verify-sha256` | ModelPackage | `Engineer` |
| `GET` | `/api/modules` | WorkflowModule | `Engineer` |
| `GET` | `/api/modules/{id}` | WorkflowModule | `Engineer` |
| `GET` | `/api/modules/{id}/versions/{version:int}` | WorkflowModule | `Engineer` |
| `GET` | `/api/notifications/credentials` | Notification | `Engineer` |
| `DELETE` | `/api/notifications/credentials/{name}` | Notification | `Administrator` |
| `GET` | `/api/observability/field` | Observability | `Operator` |
| `GET` | `/api/observability/traces/{runId}` | Observability | `Operator` |
| `GET` | `/api/ocr/templates` | OcrTemplate | `Engineer` |
| `PUT` | `/api/ocr/templates/{id}/rules` | OcrTemplate | `Engineer` |
| `GET` | `/api/onnx/shadow-comparisons` | ModelPackage | `Engineer` |
| `GET` | `/api/optical-tuning/sessions` | OpticalTuning | `Engineer` |
| `DELETE` | `/api/optical-tuning/sessions/{sessionId}` | OpticalTuning | `DeviceEdit` |
| `GET` | `/api/optical-tuning/sessions/{sessionId}` | OpticalTuning | `Engineer` |
| `GET` | `/api/optical/actuators` | LightController | `Engineer` |
| `GET` | `/api/plugin-assembly-allowlist` | PluginPackage | `Administrator` |
| `DELETE` | `/api/plugin-assembly-allowlist/{pluginId}/{assemblySha256}` | PluginPackage | `Administrator` |
| `GET` | `/api/plugin-benchmarks` | PluginBenchmark | `Engineer` |
| `GET` | `/api/plugin-benchmarks/{runId}` | PluginBenchmark | `Engineer` |
| `GET` | `/api/plugin-benchmarks/{runId}/ci-spec` | PluginBenchmark | `Engineer` |
| `GET` | `/api/plugin-packages` | PluginPackage | `Authenticated` |
| `DELETE` | `/api/plugin-packages/{id}/versions/{version}` | PluginPackage | `Administrator` |
| `GET` | `/api/plugin-publishers` | PluginPackage | `Authenticated` |
| `DELETE` | `/api/plugin-publishers/{thumbprint}` | PluginPackage | `Administrator` |
| `GET` | `/api/plugin-workers` | PluginWorker | `Authenticated` |
| `GET` | `/api/plugin-workers/performance` | PluginWorker | `Authenticated` |
| `GET` | `/api/plugins` | Plugin | `Authenticated` |
| `GET` | `/api/plugins/sdk` | Plugin | `Authenticated` |
| `GET` | `/api/production/batches/{batchId}/frame-stats` | Production | `StationRead` |
| `GET` | `/api/production/config` | Production | `Authenticated` |
| `PUT` | `/api/production/config` | Production | `Engineer` |
| `GET` | `/api/production/device-actions/pending` | Production | `Administrator` |
| `GET` | `/api/production/frame-drops` | Production | `StationRead` |
| `GET` | `/api/production/handoff-notes` | Production | `StationRead` |
| `GET` | `/api/production/operator-console` | ProductionWorkstation | `Operator` |
| `GET` | `/api/production/operator-layout/{jobId}` | ProductionWorkstation | `Operator` |
| `PUT` | `/api/production/operator-layout/{jobId}` | ProductionWorkstation | `Engineer` |
| `GET` | `/api/production/operator-preview` | ProductionWorkstation | `Operator` |
| `GET` | `/api/production/ptp-guard` | Production | `StationRead` |
| `GET` | `/api/production/recipe-deliveries` | RecipeDelivery | `Engineer` |
| `GET` | `/api/production/recipe-rollouts` | RecipeDelivery | `Engineer` |
| `GET` | `/api/production/recipe-rollouts/latest-by-station` | RecipeDelivery | `Engineer` |
| `GET` | `/api/production/runtimes` | Production | `StationRead` |
| `DELETE` | `/api/production/runtimes/{stationId}` | Production | `Engineer` |
| `GET` | `/api/production/runtimes/{stationId}/config` | Production | `Authenticated` |
| `PUT` | `/api/production/runtimes/{stationId}/config` | Production | `Engineer` |
| `GET` | `/api/production/runtimes/{stationId}/device-actions/pending` | Production | `Administrator` |
| `GET` | `/api/production/runtimes/{stationId}/latest-result` | Production | `ResultsRead` |
| `GET` | `/api/production/runtimes/{stationId}/status` | Production | `StationRead` |
| `GET` | `/api/production/runtimes/{stationId}/triggers` | Production | `StationRead` |
| `GET` | `/api/production/stations` | ProductionWorkstation | `Operator` |
| `GET` | `/api/production/stations/local` | ProductionWorkstation | `StationRead` |
| `GET` | `/api/production/status` | Production | `StationRead` |
| `GET` | `/api/production/synchronization-guard` | Production | `StationRead` |
| `GET` | `/api/robot-simulators/tcp` | Robot | `Authenticated` |
| `GET` | `/api/robot-traces` | Robot | `Authenticated` |
| `GET` | `/api/robot-traces/{traceId}` | Robot | `Authenticated` |
| `GET` | `/api/robots` | Robot | `Authenticated` |
| `PUT` | `/api/robots/{id}/settings` | Robot | `Engineer` |
| `GET` | `/api/runs/{runId}/images` | WorkflowExecution | `Authenticated` |
| `GET` | `/api/runs/{runId}/nodes/{nodeId}/caliper-diagnostics` | WorkflowExecution | `Engineer` |
| `GET` | `/api/runs/{runId}/nodes/{nodeId}/caliper-edge-diagnostics` | WorkflowExecution | `Engineer` |
| `GET` | `/api/runs/{runId}/nodes/{nodeId}/image` | WorkflowExecution | `Authenticated` |
| `GET` | `/api/runs/{runId}/overlays` | WorkflowExecution | `Authenticated` |
| `GET` | `/api/runs/{runId}/preview` | WorkflowExecution | `Authenticated` |
| `GET` | `/api/script-workers` | ScriptWorker | `Engineer` |
| `GET` | `/api/scripts/approvals` | Script | `Engineer` |
| `DELETE` | `/api/scripts/approvals/{sourceSha256}` | Script | `Administrator` |
| `GET` | `/api/security/audit/verify` | Security | `Administrator` |
| `GET` | `/api/security/service-tokens` | Security | `Administrator` |
| `GET` | `/api/security/users` | Security | `Administrator` |
| `PUT` | `/api/security/users/{id}` | Security | `Administrator` |
| `GET` | `/api/shadow/disagreements` | Shadow | `Operator` |
| `GET` | `/api/shadow/report` | Shadow | `Operator` |
| `GET` | `/api/shadow/report/export` | Shadow | `Operator` |
| `GET` | `/api/spc/datasets` | Metrology | `ResultsRead` |
| `GET` | `/api/spc/series` | Metrology | `ResultsRead` |
| `GET` | `/api/station-handshake/` | StationHandshake | `StationRead` |
| `GET` | `/api/station-handshake/{stationId}` | StationHandshake | `StationRead` |
| `GET` | `/api/storage/backups` | Storage | `Administrator` |
| `DELETE` | `/api/storage/backups/{backupId}` | Storage | `Administrator` |
| `GET` | `/api/storage/capacity` | Storage | `Authenticated` |
| `GET` | `/api/storage/deletion-audits` | Storage | `Engineer` |
| `GET` | `/api/storage/retention/policies` | Storage | `Engineer` |
| `GET` | `/api/storage/schema` | Storage | `Engineer` |
| `GET` | `/api/storage/status` | Storage | `Authenticated` |
| `GET` | `/api/system/components` | System | `Operator` |
| `GET` | `/api/tasks` | Task | `Operator` |
| `GET` | `/api/tasks/{taskId}` | Task | `Operator` |
| `GET` | `/api/template-assets` | TemplateAsset | `Authenticated` |
| `DELETE` | `/api/template-assets/{id}` | TemplateAsset | `Engineer` |
| `GET` | `/api/template-assets/{id}` | TemplateAsset | `Authenticated` |
| `GET` | `/api/template-assets/{id}/versions/{version:int}/blob` | TemplateAsset | `Authenticated` |
| `GET` | `/api/templates/` | EngineeringTemplate | `Engineer` |
| `GET` | `/api/templates/projects/{jobId}/snapshots` | EngineeringTemplate | `Engineer` |
| `GET` | `/api/templates/{templateId}` | EngineeringTemplate | `Engineer` |
| `GET` | `/api/templates/{templateId}/diff` | EngineeringTemplate | `Engineer` |
| `GET` | `/api/templates/{templateId}/versions/{version:int}` | EngineeringTemplate | `Engineer` |
| `GET` | `/api/templates/{templateId}/versions/{version:int}/diff-project/{jobId}` | EngineeringTemplate | `Engineer` |
| `GET` | `/api/traces` | Trace | `ResultsRead` |
| `GET` | `/api/traces/archives` | Trace | `Engineer` |
| `GET` | `/api/traces/archives/{archiveId}/download` | Trace | `Engineer` |
| `GET` | `/api/traces/page` | Trace | `ResultsRead` |
| `GET` | `/api/traces/stats` | Trace | `ResultsRead` |
| `GET` | `/api/traces/{runId}` | Trace | `ResultsRead` |
| `GET` | `/api/traces/{runId}/compare` | Trace | `Authenticated` |
| `GET` | `/api/traces/{runId}/dependencies` | Trace | `Engineer` |
| `PUT` | `/api/traces/{runId}/disposition` | Trace | `Operator` |
| `GET` | `/api/traces/{runId}/failure-signature` | Trace | `Authenticated` |
| `GET` | `/api/traces/{runId}/integrity` | Trace | `ResultsRead` |
| `GET` | `/api/traces/{runId}/observability` | Trace | `Authenticated` |
| `GET` | `/api/traces/{runId}/overlays` | Trace | `Authenticated` |
| `GET` | `/api/traces/{runId}/preview` | Trace | `Authenticated` |
| `GET` | `/api/traces/{runId}/replay/context` | Replay | `Engineer` |
| `GET` | `/api/traces/{runId}/replay/input` | Replay | `Engineer` |
| `GET` | `/api/traces/{runId}/repro-package` | Replay | `Engineer` |
| `GET` | `/api/traces/{runId}/workflow` | Trace | `Authenticated` |
| `DELETE` | `/api/tuning/history/{workflowId}` | ParameterTuning | `Engineer` |
| `GET` | `/api/tuning/history/{workflowId}` | ParameterTuning | `Engineer` |
| `GET` | `/api/upgrade/reports` | UpgradeCompatibility | `Administrator` |
| `GET` | `/api/upgrade/reports/{bundleId}` | UpgradeCompatibility | `Administrator` |
| `GET` | `/api/validation/datasets` | DatasetValidation | `Engineer` |
| `DELETE` | `/api/validation/datasets/{datasetId}` | DatasetValidation | `Engineer` |
| `GET` | `/api/validation/datasets/{datasetId}` | DatasetValidation | `Engineer` |
| `DELETE` | `/api/validation/datasets/{datasetId}/items/{itemId}` | DatasetValidation | `Engineer` |
| `PUT` | `/api/validation/datasets/{datasetId}/items/{itemId}` | DatasetValidation | `Engineer` |
| `GET` | `/api/validation/datasets/{datasetId}/runs` | DatasetValidation | `Engineer` |
| `GET` | `/api/validation/runs/{runId}` | DatasetValidation | `Engineer` |
| `GET` | `/api/validation/runs/{runId}/workflow` | DatasetValidation | `Engineer` |
| `GET` | `/api/workflows` | WorkflowStore | `Authenticated` |
| `GET` | `/api/workflows/legacy-nodes` | WorkflowStore | `Administrator` |
| `DELETE` | `/api/workflows/{id}` | WorkflowStore | `Engineer` |
| `GET` | `/api/workflows/{id}` | WorkflowStore | `Authenticated` |
| `PUT` | `/api/workflows/{id}` | WorkflowStore | `Engineer` |
| `GET` | `/api/workflows/{id}/versions` | WorkflowStore | `Engineer` |
| `GET` | `/health/live` | System | `Anonymous` |
| `GET` | `/health/production-ready` | System | `Anonymous` |
| `GET` | `/health/ready` | System | `Anonymous` |
| `GET` | `/healthz` | System | `Anonymous` |
