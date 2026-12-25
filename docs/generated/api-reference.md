# API Reference (Generated)

Total routes: **617**

## AcceptanceReport (6)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/acceptance-reports/` | `Engineer` | No | Yes | No | - | `IReadOnlyList<AcceptanceReport>` |
| `POST` | `/api/acceptance-reports/generate` | `Engineer` | Yes | No | No | `GenerateAcceptanceReportRequest` | `AcceptanceReport` |
| `GET` | `/api/acceptance-reports/{reportId}` | `Engineer` | No | Yes | No | - | `AcceptanceReport` |
| `GET` | `/api/acceptance-reports/{reportId}/export/excel` | `Engineer` | No | Yes | No | - | - |
| `GET` | `/api/acceptance-reports/{reportId}/export/pdf` | `Engineer` | No | Yes | No | - | - |
| `GET` | `/api/acceptance-reports/{reportId}/preview.html` | `Engineer` | No | Yes | No | - | - |

## Ai (73)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/ai/acceptance/summarize` | `Engineer` | Yes | No | No | `AcceptanceSummaryAiRequest` | `AcceptanceSummaryAiResponse` |
| `GET` | `/api/ai/audit/traces` | `Engineer` | No | Yes | No | - | `IReadOnlyList<AiInvocationTrace>` |
| `GET` | `/api/ai/audit/traces/{traceId}` | `Engineer` | No | Yes | No | - | `AiInvocationTrace` |
| `POST` | `/api/ai/calibration/diagnose` | `Engineer` | Yes | No | No | `CalibrationAiDiagnoseRequest` | `CalibrationAiDiagnoseResponse` |
| `POST` | `/api/ai/camera-sync/groups/{groupId}/diagnose` | `Engineer` | Yes | No | No | `CameraSyncAiDiagnoseRequest` | `CameraSyncAiDiagnoseResponse` |
| `GET` | `/api/ai/cases` | `Engineer` | No | Yes | No | - | `IReadOnlyList<AiCaseMatchResult>` |
| `POST` | `/api/ai/cases/promote` | `Engineer` | Yes | No | No | `PromoteAiCaseRequest` | `PromoteAiCaseResponse` |
| `POST` | `/api/ai/datasets/health-check` | `Engineer` | Yes | No | No | `DatasetHealthCheckRequest` | `DatasetHealthCheckResponse` |
| `POST` | `/api/ai/defect/review-prioritize` | `Engineer` | Yes | No | No | `DefectReviewPrioritizeRequest` | `DefectReviewPrioritizeResponse` |
| `POST` | `/api/ai/delivery/preflight-risk` | `Engineer` | Yes | No | No | `DeliveryRiskEvaluateRequest` | `DeliveryRiskEvaluateResponse` |
| `POST` | `/api/ai/devices/handshake-diagnose` | `Engineer` | Yes | No | No | `HandshakeAiDiagnoseRequest` | `HandshakeAiDiagnoseResponse` |
| `GET` | `/api/ai/diagnostics/advisors` | `Engineer` | No | Yes | No | - | `IReadOnlyList<NodeDiagnosisAdvisorDescriptor>` |
| `POST` | `/api/ai/diagnostics/center-explain` | `Engineer` | Yes | No | No | `CenterDiagnosticsAiExplainRequest` | `DiagnosticsAiExplainResponse` |
| `POST` | `/api/ai/diagnostics/circle` | `Engineer` | Yes | No | No | `CircleDiagnosticRequest` | `CircleDiagnosticResponse` |
| `POST` | `/api/ai/diagnostics/node` | `Engineer` | Yes | No | No | `NodeDiagnosisRequest` | `NodeDiagnosisResponse` |
| `POST` | `/api/ai/diagnostics/preflight-explain` | `Engineer` | Yes | No | No | `PreflightAiExplainRequest` | `DiagnosticsAiExplainResponse` |
| `POST` | `/api/ai/investigate` | `Engineer` | Yes | No | No | `AiInvestigationRequest` | `AiInvestigationReport` |
| `POST` | `/api/ai/metrology/studies/{studyId}/explain` | `Engineer` | Yes | No | No | `MetrologyAiExplainRequest` | `MetrologyAiExplainResponse` |
| `POST` | `/api/ai/models/shadow-evaluate` | `Engineer` | Yes | No | No | `ModelShadowEvaluateRequest` | `ModelShadowEvaluateResponse` |
| `POST` | `/api/ai/notifications/summarize` | `ResultsRead` | Yes | No | No | `NotificationSummarizeRequest` | `NotificationSummarizeResponse` |
| `POST` | `/api/ai/ocr/suggest-rules` | `Engineer` | Yes | No | No | `OcrRuleSuggestRequest` | `OcrRuleSuggestResponse` |
| `POST` | `/api/ai/operations/alarms/correlate` | `ResultsRead` | Yes | No | No | `AlarmCorrelateRequest` | `AlarmCorrelateResponse` |
| `POST` | `/api/ai/operations/handoff-summary` | `ResultsRead` | Yes | No | No | `HandoffSummaryRequest` | `HandoffSummaryResponse` |
| `POST` | `/api/ai/optical/recommend` | `Engineer` | Yes | No | No | `OpticalAiRecommendRequest` | `OpticalAiRecommendResponse` |
| `POST` | `/api/ai/optical/sessions/{sessionId}/diagnose` | `Engineer` | Yes | No | No | - | `OpticalAiDiagnoseResponse` |
| `POST` | `/api/ai/optimization/plan` | `Engineer` | Yes | No | No | `OptimizationPlanRequest` | `OptimizationPlan` |
| `POST` | `/api/ai/optimization/rank` | `Engineer` | Yes | No | No | `OptimizationRankRequest` | `OptimizationRankResponse` |
| `POST` | `/api/ai/optimization/roi` | `Engineer` | Yes | No | No | `RoiOptimizationRequest` | `RoiOptimizationResult` |
| `GET` | `/api/ai/optimization/sessions` | `Engineer` | No | Yes | No | - | `IReadOnlyList<OptimizationSession>` |
| `POST` | `/api/ai/optimization/sessions` | `Engineer` | Yes | Yes | No | `StartOptimizationSessionRequest` | `OptimizationSession` |
| `GET` | `/api/ai/optimization/sessions/{id}` | `Engineer` | No | Yes | No | - | `OptimizationSession` |
| `POST` | `/api/ai/optimization/sessions/{id}/adopt` | `Engineer` | Yes | Yes | No | `OptimizationDecisionRequest` | `OptimizationAdoptionResult` |
| `POST` | `/api/ai/optimization/sessions/{id}/reject` | `Engineer` | Yes | Yes | No | `OptimizationDecisionRequest` | `OptimizationSession` |
| `GET` | `/api/ai/plans` | `Engineer` | No | Yes | No | - | `IReadOnlyList<AiModificationPlan>` |
| `POST` | `/api/ai/plans` | `Engineer` | Yes | No | No | `CreateAiModificationPlanRequest` | `AiModificationPlan` |
| `POST` | `/api/ai/plans/from-optimization/{sessionId}` | `Engineer` | Yes | No | No | `CreatePlanFromOptimizationRequest` | `AiModificationPlan` |
| `POST` | `/api/ai/plans/from-solution/{sessionId}` | `Engineer` | Yes | No | No | `CreatePlanFromSolutionRequest` | `AiModificationPlan` |
| `POST` | `/api/ai/plans/from-suggestion/{suggestionId}` | `Engineer` | Yes | No | No | `CreatePlanFromSuggestionRequest` | `AiModificationPlan` |
| `GET` | `/api/ai/plans/{id}` | `Engineer` | No | Yes | No | - | `AiModificationPlan` |
| `POST` | `/api/ai/plans/{id}/execute` | `Engineer` | Yes | Yes | No | `ExecuteAiModificationPlanRequest` | `AiModificationPlan` |
| `POST` | `/api/ai/plans/{id}/rollback` | `Engineer` | Yes | Yes | No | `RollbackAiModificationPlanRequest` | `AiModificationPlan` |
| `POST` | `/api/ai/plugins/benchmark-explain` | `Engineer` | Yes | No | No | `BenchmarkExplainAiRequest` | `BenchmarkExplainAiResponse` |
| `POST` | `/api/ai/root-cause/analyze` | `Engineer` | Yes | No | No | `RootCauseAnalysisRequest` | `RootCauseReport` |
| `GET` | `/api/ai/root-cause/{reportId}` | `Engineer` | Yes | Yes | No | - | `RootCauseReport` |
| `POST` | `/api/ai/root-cause/{reportId}/confirm` | `Engineer` | Yes | No | No | `RootCauseConfirmation` | `RootCauseReport` |
| `POST` | `/api/ai/root-cause/{reportId}/replay-verify` | `Engineer` | Yes | No | No | `ReplayVerificationResult` | `RootCauseReport` |
| `POST` | `/api/ai/scripts/fix` | `Engineer` | Yes | No | No | `ScriptAiFixRequest` | `ScriptAiFixResponse` |
| `POST` | `/api/ai/scripts/generate` | `Engineer` | Yes | No | No | `ScriptAiGenerateRequest` | `ScriptAiGenerateResponse` |
| `POST` | `/api/ai/scripts/review` | `Engineer` | Yes | No | No | `ScriptAiReviewRequest` | `ScriptAiReviewResponse` |
| `POST` | `/api/ai/security/approval-context` | `Engineer` | Yes | No | No | `ApprovalContextExplainRequest` | `ApprovalContextExplainResponse` |
| `POST` | `/api/ai/security/audit-explain` | `Administrator` | Yes | No | No | `SecurityAuditExplainRequest` | `SecurityAuditExplainResponse` |
| `POST` | `/api/ai/shadow/explain-disagreements` | `Engineer` | Yes | No | No | `ShadowDisagreementExplainRequest` | `ShadowDisagreementExplainResponse` |
| `POST` | `/api/ai/solutions/propose` | `Engineer` | Yes | No | No | `SolutionProposalRequest` | `SolutionProposalReport` |
| `GET` | `/api/ai/solutions/sessions` | `Engineer` | No | Yes | No | - | `IReadOnlyList<SolutionProposalSession>` |
| `POST` | `/api/ai/solutions/sessions` | `Engineer` | Yes | No | No | `StartSolutionSessionRequest` | `SolutionProposalSession` |
| `GET` | `/api/ai/solutions/sessions/{id}` | `Engineer` | No | Yes | No | - | `SolutionProposalSession` |
| `POST` | `/api/ai/solutions/sessions/{id}/approve` | `Engineer` | Yes | No | No | `ApproveSolutionRequest` | `SolutionApprovalResult` |
| `POST` | `/api/ai/solutions/sessions/{id}/reject` | `Engineer` | Yes | No | No | `OptimizationDecisionRequest` | `SolutionProposalSession` |
| `POST` | `/api/ai/solutions/sessions/{id}/rollback` | `Engineer` | Yes | No | No | `RollbackSolutionRequest` | `SolutionProposalSession` |
| `POST` | `/api/ai/solutions/sessions/{id}/shadow` | `Engineer` | Yes | No | No | `StartSolutionShadowRequest` | `ShadowValidationReport` |
| `POST` | `/api/ai/spc/explain` | `Engineer` | Yes | No | No | `SpcAiExplainRequest` | `SpcAiExplainResponse` |
| `GET` | `/api/ai/status` | `Engineer` | Yes | Yes | No | - | `AiStatusResult` |
| `GET` | `/api/ai/suggestions` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<AiSuggestionSummary>` |
| `GET` | `/api/ai/suggestions/{id}` | `Engineer` | Yes | Yes | No | - | `AiSuggestionRecord` |
| `POST` | `/api/ai/suggestions/{id}/apply` | `Engineer` | Yes | No | No | `AiSuggestionApplyRequest` | `AiSuggestionRecord` |
| `POST` | `/api/ai/suggestions/{id}/reject` | `Engineer` | Yes | No | No | `AiSuggestionStatusRequest` | `AiSuggestionRecord` |
| `POST` | `/api/ai/suggestions/{id}/undo` | `Engineer` | Yes | No | No | `AiSuggestionUndoRequest` | `AiSuggestionUndoResult` |
| `POST` | `/api/ai/templates/gc-explain` | `Engineer` | Yes | No | No | `TemplateGcExplainRequest` | `TemplateGcExplainResponse` |
| `POST` | `/api/ai/templates/recommend` | `Engineer` | Yes | No | No | `TemplateRecommendRequest` | `TemplateRecommendResponse` |
| `POST` | `/api/ai/upgrade/explain` | `Administrator` | Yes | No | No | `UpgradeAiExplainRequest` | `UpgradeAiExplainResponse` |
| `POST` | `/api/ai/workflows/draft` | `Engineer` | Yes | No | No | `WorkflowDraftRequest` | `WorkflowDraftResult` |
| `POST` | `/api/ai/workflows/refactor` | `Engineer` | Yes | No | No | `AiWorkflowRefactorRequest` | `AiWorkflowRefactorResult` |
| `POST` | `/api/ai/workflows/validate` | `Engineer` | Yes | No | No | `WorkflowValidateRequest` | `WorkflowValidateResult` |

## Calibration (59)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/calibration/capture-grid` | `Engineer` | Yes | No | No | `CalibrationGridCaptureRequest` | `IReadOnlyList<CalibrationWorkspacePoint>` |
| `GET` | `/api/calibration/providers` | `VisionEdit` | No | Yes | No | - | `IReadOnlyList<CalibrationProviderDescriptor>` |
| `POST` | `/api/calibration/solve` | `Engineer` | Yes | No | No | `CalibrationWorkspaceRequest` | `CalibrationWorkspaceResult` |
| `POST` | `/api/calibration/wizard/dual-camera/solve` | `Engineer` | Yes | No | No | `CalibrationDualCameraSolveRequest` | - |
| `GET` | `/api/calibration/wizard/handeye/sessions` | `VisionEdit` | No | Yes | No | - | - |
| `POST` | `/api/calibration/wizard/handeye/sessions` | `Engineer` | Yes | No | No | `HandEyeWizardSaveRequest` | `HandEyeWizardSessionDocument` |
| `DELETE` | `/api/calibration/wizard/handeye/sessions/{sessionId}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/calibration/wizard/handeye/sessions/{sessionId}` | `VisionEdit` | No | Yes | No | - | `HandEyeWizardSessionDocument` |
| `POST` | `/api/calibration/wizard/handeye/solve` | `Engineer` | Yes | No | No | `CalibrationHandEyeSolveRequest` | - |
| `GET` | `/api/calibration/wizard/handeye3d/sessions` | `VisionEdit` | No | Yes | No | - | - |
| `POST` | `/api/calibration/wizard/handeye3d/sessions` | `Engineer` | Yes | No | No | `HandEye3DWizardSaveRequest` | `HandEye3DWizardSessionDocument` |
| `DELETE` | `/api/calibration/wizard/handeye3d/sessions/{sessionId}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/calibration/wizard/handeye3d/sessions/{sessionId}` | `VisionEdit` | No | Yes | No | - | `HandEye3DWizardSessionDocument` |
| `POST` | `/api/calibration/wizard/handeye3d/solve` | `Engineer` | Yes | No | No | `CalibrationHandEye3DSolveRequest` | - |
| `POST` | `/api/calibration/wizard/sessions` | `Engineer` | Yes | No | No | `CalibrationWizardCreateRequest` | - |
| `POST` | `/api/calibration/wizard/sessions/import` | `Engineer` | Yes | No | No | `CalibrationWizardImportRequest` | - |
| `DELETE` | `/api/calibration/wizard/sessions/{sessionId}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/calibration/wizard/sessions/{sessionId}` | `VisionEdit` | No | Yes | No | - | - |
| `POST` | `/api/calibration/wizard/sessions/{sessionId}/calibrate` | `Engineer` | Yes | No | No | `CalibrationWizardSolveRequest` | - |
| `POST` | `/api/calibration/wizard/sessions/{sessionId}/disable-outliers` | `Engineer` | Yes | No | No | `CalibrationWizardDisableOutliersRequest` | - |
| `GET` | `/api/calibration/wizard/sessions/{sessionId}/export` | `VisionEdit` | No | Yes | No | - | - |
| `GET` | `/api/calibration/wizard/sessions/{sessionId}/hints` | `VisionEdit` | No | Yes | No | - | - |
| `POST` | `/api/calibration/wizard/sessions/{sessionId}/preview` | `Engineer` | Yes | No | No | `CalibrationWizardPreviewRequest` | - |
| `POST` | `/api/calibration/wizard/sessions/{sessionId}/views` | `Engineer` | Yes | No | No | `CalibrationWizardAddViewRequest` | - |
| `POST` | `/api/calibration/wizard/sessions/{sessionId}/views/from-image` | `Engineer` | Yes | No | No | - | - |
| `DELETE` | `/api/calibration/wizard/sessions/{sessionId}/views/{index:int}` | `Engineer` | Yes | Yes | No | - | - |
| `POST` | `/api/calibration/wizard/sessions/{sessionId}/views/{index:int}/enabled` | `Engineer` | Yes | No | No | `CalibrationWizardSetEnabledRequest` | - |
| `GET` | `/api/calibrations` | `VisionEdit` | No | Yes | No | - | `IReadOnlyList<CalibrationAssetDescriptor>` |
| `POST` | `/api/calibrations` | `VisionEdit` | Yes | No | No | `CreateCalibrationAssetRequest` | `CalibrationAssetDescriptor` |
| `GET` | `/api/calibrations/{id}` | `VisionEdit` | No | Yes | No | - | `CalibrationAssetDescriptor` |
| `GET` | `/api/calibrations/{id}/published` | `VisionEdit` | No | Yes | No | - | `CalibrationVersionSnapshot` |
| `POST` | `/api/calibrations/{id}/rollback/{version:int}` | `VisionEdit` | Yes | No | No | - | `CalibrationAssetDescriptor` |
| `POST` | `/api/calibrations/{id}/versions` | `VisionEdit` | Yes | No | No | `SaveCalibrationVersionRequest` | `CalibrationVersionSnapshot` |
| `GET` | `/api/calibrations/{id}/versions/{version:int}` | `VisionEdit` | No | Yes | No | - | `CalibrationVersionSnapshot` |
| `POST` | `/api/calibrations/{id}/versions/{version:int}/publish` | `VisionEdit` | Yes | No | No | - | `CalibrationAssetDescriptor` |
| `GET` | `/api/camera-intrinsics` | `VisionEdit` | No | Yes | No | - | `IReadOnlyList<CameraIntrinsicAssetDescriptor>` |
| `POST` | `/api/camera-intrinsics` | `VisionEdit` | Yes | No | No | `CreateCameraIntrinsicAssetFromSessionRequest` | `CameraIntrinsicAssetDescriptor` |
| `GET` | `/api/camera-intrinsics/{id}` | `VisionEdit` | No | Yes | No | - | `CameraIntrinsicAssetDescriptor` |
| `GET` | `/api/camera-intrinsics/{id}/published` | `VisionEdit` | No | Yes | No | - | `CameraIntrinsicVersionSnapshot` |
| `POST` | `/api/camera-intrinsics/{id}/rollback/{version:int}` | `VisionEdit` | Yes | No | No | - | `CameraIntrinsicAssetDescriptor` |
| `POST` | `/api/camera-intrinsics/{id}/versions` | `VisionEdit` | Yes | No | No | `SaveCameraIntrinsicVersionFromSessionRequest` | `CameraIntrinsicVersionSnapshot` |
| `GET` | `/api/camera-intrinsics/{id}/versions/{version:int}` | `VisionEdit` | No | Yes | No | - | `CameraIntrinsicVersionSnapshot` |
| `POST` | `/api/camera-intrinsics/{id}/versions/{version:int}/publish` | `VisionEdit` | Yes | No | No | - | `CameraIntrinsicAssetDescriptor` |
| `GET` | `/api/hand-eye-calibrations` | `VisionEdit` | No | Yes | No | - | `IReadOnlyList<HandEyeCalibrationAssetDescriptor>` |
| `POST` | `/api/hand-eye-calibrations` | `Engineer` | Yes | No | No | `CreateHandEyeAssetFromSessionRequest` | `HandEyeCalibrationAssetDescriptor` |
| `GET` | `/api/hand-eye-calibrations/{id}` | `VisionEdit` | No | Yes | No | - | `HandEyeCalibrationAssetDescriptor` |
| `GET` | `/api/hand-eye-calibrations/{id}/published` | `VisionEdit` | No | Yes | No | - | `HandEyeCalibrationVersionSnapshot` |
| `POST` | `/api/hand-eye-calibrations/{id}/rollback/{version:int}` | `Engineer` | Yes | No | No | - | `HandEyeCalibrationAssetDescriptor` |
| `POST` | `/api/hand-eye-calibrations/{id}/versions` | `Engineer` | Yes | No | No | `SaveHandEyeVersionFromSessionRequest` | `HandEyeCalibrationVersionSnapshot` |
| `GET` | `/api/hand-eye-calibrations/{id}/versions/{version:int}` | `VisionEdit` | No | Yes | No | - | `HandEyeCalibrationVersionSnapshot` |
| `POST` | `/api/hand-eye-calibrations/{id}/versions/{version:int}/publish` | `Engineer` | Yes | No | No | - | `HandEyeCalibrationAssetDescriptor` |
| `GET` | `/api/hand-eye3d-calibrations` | `VisionEdit` | No | Yes | No | - | `IReadOnlyList<HandEye3DCalibrationAssetDescriptor>` |
| `POST` | `/api/hand-eye3d-calibrations` | `Engineer` | Yes | No | No | `CreateHandEye3DAssetFromSessionRequest` | `HandEye3DCalibrationAssetDescriptor` |
| `GET` | `/api/hand-eye3d-calibrations/{id}` | `VisionEdit` | No | Yes | No | - | `HandEye3DCalibrationAssetDescriptor` |
| `GET` | `/api/hand-eye3d-calibrations/{id}/published` | `VisionEdit` | No | Yes | No | - | `HandEye3DCalibrationVersionSnapshot` |
| `POST` | `/api/hand-eye3d-calibrations/{id}/rollback/{version:int}` | `Engineer` | Yes | No | No | - | `HandEye3DCalibrationAssetDescriptor` |
| `POST` | `/api/hand-eye3d-calibrations/{id}/versions` | `Engineer` | Yes | No | No | `SaveHandEye3DVersionFromSessionRequest` | `HandEye3DCalibrationVersionSnapshot` |
| `GET` | `/api/hand-eye3d-calibrations/{id}/versions/{version:int}` | `VisionEdit` | No | Yes | No | - | `HandEye3DCalibrationVersionSnapshot` |
| `POST` | `/api/hand-eye3d-calibrations/{id}/versions/{version:int}/publish` | `Engineer` | Yes | No | No | - | `HandEye3DCalibrationAssetDescriptor` |

## Camera (13)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/cameras` | `Engineer` | No | Yes | No | - | `IReadOnlyList<CameraDescriptor>` |
| `GET` | `/api/cameras/adapters` | `Engineer` | No | Yes | No | - | - |
| `GET` | `/api/cameras/discover` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<CameraDiscoveredDevice>` |
| `POST` | `/api/cameras/file` | `DeviceEdit` | Yes | No | No | `FileCameraRegistrationRequest` | `CameraDescriptor` |
| `POST` | `/api/cameras/vendor` | `DeviceEdit` | Yes | No | No | `VendorCameraRegistrationRequest` | `CameraDescriptor` |
| `POST` | `/api/cameras/{id}/close` | `Operator` | Yes | No | No | - | `CameraDescriptor` |
| `POST` | `/api/cameras/{id}/open` | `Operator` | Yes | No | No | - | `CameraDescriptor` |
| `GET` | `/api/cameras/{id}/preview` | `Engineer` | No | Yes | No | - | - |
| `PUT` | `/api/cameras/{id}/settings` | `DeviceEdit` | Yes | Yes | No | `CameraSettings` | `CameraDescriptor` |
| `POST` | `/api/cameras/{id}/start` | `Operator` | Yes | No | No | - | `CameraDescriptor` |
| `POST` | `/api/cameras/{id}/stop` | `Operator` | Yes | No | No | - | `CameraDescriptor` |
| `GET` | `/api/cameras/{id}/transport-telemetry` | `Engineer` | No | Yes | No | - | `CameraTransportTelemetry` |
| `POST` | `/api/cameras/{id}/trigger` | `Operator` | Yes | No | No | - | `CameraDescriptor` |

## CameraFeatureProfile (10)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/camera-feature-profiles` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<CameraFeatureProfileRecord>` |
| `POST` | `/api/camera-feature-profiles/capture` | `DeviceEdit` | Yes | No | No | `CameraFeatureProfileCaptureRequest` | `CameraFeatureProfileRecord` |
| `POST` | `/api/camera-feature-profiles/import` | `DeviceEdit` | Yes | No | No | `CameraFeatureProfileImportRequest` | `CameraFeatureProfileRecord` |
| `DELETE` | `/api/camera-feature-profiles/{id}` | `DeviceEdit` | Yes | Yes | No | - | - |
| `GET` | `/api/camera-feature-profiles/{id}` | `Engineer` | Yes | Yes | No | - | `CameraFeatureProfileRecord` |
| `POST` | `/api/camera-feature-profiles/{profileId}/apply/{cameraId}` | `DeviceEdit` | Yes | No | No | - | `CameraFeatureProfileApplyResponse` |
| `GET` | `/api/cameras/{id}/commissioning` | `Engineer` | Yes | Yes | No | - | `CameraCommissioningSnapshot` |
| `PUT` | `/api/cameras/{id}/commissioning` | `DeviceEdit` | Yes | Yes | No | `CameraCommissioningProfile` | `CameraCommissioningApplyResult` |
| `GET` | `/api/cameras/{id}/features` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<CameraFeatureDescriptor>` |
| `PUT` | `/api/cameras/{id}/features/{key}` | `DeviceEdit` | Yes | Yes | No | `CameraFeatureValueRequest` | `CameraFeatureUpdateResponse` |

## CameraSynchronization (21)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/camera-sync/commissioning-tests/{testId}` | `Operator` | Yes | Yes | No | - | `CameraSynchronizationCommissioningTest` |
| `POST` | `/api/camera-sync/commissioning-tests/{testId}/cancel` | `Engineer` | Yes | No | No | - | `CameraSynchronizationCommissioningTest` |
| `GET` | `/api/camera-sync/commissioning-tests/{testId}/report` | `Operator` | Yes | Yes | No | - | `CameraSynchronizationCommissioningReport` |
| `GET` | `/api/camera-sync/commissioning-tests/{testId}/report.html` | `Operator` | Yes | Yes | No | - | - |
| `GET` | `/api/camera-sync/gige-network-tests/{testId}/report` | `Operator` | Yes | Yes | No | - | `GigENetworkCommissioningReport` |
| `GET` | `/api/camera-sync/groups` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<CameraSynchronizationGroup>` |
| `DELETE` | `/api/camera-sync/groups/{id}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/camera-sync/groups/{id}` | `Engineer` | Yes | Yes | No | - | `CameraSynchronizationGroup` |
| `PUT` | `/api/camera-sync/groups/{id}` | `Engineer` | Yes | Yes | No | `CameraSynchronizationGroupRequest` | `CameraSynchronizationGroup` |
| `GET` | `/api/camera-sync/groups/{id}/commissioning-tests` | `Operator` | Yes | Yes | No | - | `IReadOnlyList<CameraSynchronizationCommissioningTest>` |
| `POST` | `/api/camera-sync/groups/{id}/commissioning-tests` | `Engineer` | Yes | No | No | `CameraSynchronizationCommissioningTestRequest` | `CameraSynchronizationCommissioningTest` |
| `GET` | `/api/camera-sync/groups/{id}/gige-network-diagnostics` | `Operator` | Yes | Yes | No | - | `GigENetworkDiagnostics` |
| `POST` | `/api/camera-sync/groups/{id}/gige-network-tests` | `Engineer` | Yes | No | No | `GigENetworkCommissioningTestRequest` | `CameraSynchronizationCommissioningTest` |
| `GET` | `/api/camera-sync/groups/{id}/ptp-diagnostics` | `Operator` | Yes | Yes | No | - | `CameraSynchronizationPtpDiagnostics` |
| `POST` | `/api/camera-sync/groups/{id}/schedule` | `Operator` | Yes | No | No | `CameraSynchronizationTriggerRequest` | `CameraSynchronizationCaptureResult` |
| `GET` | `/api/camera-sync/groups/{id}/statistics` | `Operator` | Yes | Yes | No | - | `CameraSynchronizationStatistics` |
| `GET` | `/api/camera-sync/groups/{id}/status` | `Operator` | Yes | Yes | No | - | `CameraSynchronizationGroupStatus` |
| `POST` | `/api/camera-sync/groups/{id}/trigger` | `Operator` | Yes | No | No | `CameraSynchronizationTriggerRequest` | `CameraSynchronizationCaptureResult` |
| `POST` | `/api/camera-sync/groups/{id}/validate` | `Engineer` | Yes | No | No | - | - |
| `GET` | `/api/camera-sync/runs` | `Operator` | Yes | Yes | No | - | `IReadOnlyList<CameraSynchronizationRunRecord>` |
| `GET` | `/api/camera-sync/runs/{runId}` | `Operator` | Yes | Yes | No | - | `CameraSynchronizationRunRecord` |

## CriticalAction (4)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/critical-actions/approvals` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<CriticalActionApprovalDto>` |
| `GET` | `/api/critical-actions/approvals/{id}` | `Authenticated` | No | Yes | No | - | `CriticalActionApprovalDto` |
| `POST` | `/api/critical-actions/approvals/{id}/approve` | `Engineer` | Yes | No | No | `ApproveCriticalActionRequest` | `CriticalActionApprovalDto` |
| `POST` | `/api/critical-actions/approvals/{id}/reject` | `Engineer` | Yes | No | No | `ApproveCriticalActionRequest` | `CriticalActionApprovalDto` |

## DatasetValidation (12)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/validation/datasets` | `Engineer` | No | Yes | No | - | `IReadOnlyList<ValidationDatasetSummary>` |
| `POST` | `/api/validation/datasets` | `Engineer` | Yes | No | No | `CreateValidationDatasetRequest` | `ValidationDatasetDetail` |
| `DELETE` | `/api/validation/datasets/{datasetId}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/validation/datasets/{datasetId}` | `Engineer` | No | Yes | No | - | `ValidationDatasetDetail` |
| `POST` | `/api/validation/datasets/{datasetId}/items` | `Engineer` | Yes | No | No | `AddValidationDatasetItemsRequest` | `ValidationDatasetDetail` |
| `DELETE` | `/api/validation/datasets/{datasetId}/items/{itemId}` | `Engineer` | Yes | Yes | No | - | - |
| `PUT` | `/api/validation/datasets/{datasetId}/items/{itemId}` | `Engineer` | Yes | Yes | No | `UpdateValidationDatasetItemRequest` | `ValidationDatasetDetail` |
| `GET` | `/api/validation/datasets/{datasetId}/runs` | `Engineer` | No | Yes | No | - | `IReadOnlyList<ValidationRunRecord>` |
| `POST` | `/api/validation/datasets/{datasetId}/runs` | `Engineer` | Yes | No | No | `ValidationRunRequest` | `ValidationRunRecord` |
| `GET` | `/api/validation/runs/{runId}` | `Engineer` | No | Yes | No | - | `ValidationRunRecord` |
| `POST` | `/api/validation/runs/{runId}/cancel` | `Engineer` | Yes | No | No | - | - |
| `GET` | `/api/validation/runs/{runId}/workflow` | `Engineer` | No | Yes | No | - | `WorkflowDefinition` |

## DebugSession (8)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `DELETE` | `/api/debug/result-lock/{workflowId}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/debug/result-lock/{workflowId}` | `Engineer` | Yes | Yes | No | - | `ResultLockRecord` |
| `PUT` | `/api/debug/result-lock/{workflowId}` | `Engineer` | Yes | Yes | No | `SetResultLockRequest` | `ResultLockRecord` |
| `POST` | `/api/debug/sessions` | `Engineer` | Yes | No | No | `DebugSessionCreateRequest` | `DebugSessionRunResponse` |
| `DELETE` | `/api/debug/sessions/{sessionId}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/debug/sessions/{sessionId}` | `Engineer` | Yes | Yes | No | - | `DebugSessionSnapshotResponse` |
| `POST` | `/api/debug/sessions/{sessionId}/continue` | `Engineer` | Yes | No | No | - | `DebugSessionRunResponse` |
| `POST` | `/api/debug/sessions/{sessionId}/run-node` | `Engineer` | Yes | No | No | `DebugSessionRunNodeRequest` | `DebugSessionRunResponse` |

## DefectGovernance (9)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/defect/drift` | `Engineer` | No | Yes | No | - | `ModelDriftReport` |
| `GET` | `/api/defect/metrics/error-rates` | `Engineer` | No | Yes | No | - | `DefectErrorRateSummary` |
| `GET` | `/api/defect/reviews` | `Engineer` | No | Yes | No | - | `IReadOnlyList<DefectReviewItemEntity>` |
| `POST` | `/api/defect/reviews` | `Engineer` | Yes | No | No | `CreateDefectReviewItemRequest` | `DefectReviewItemEntity` |
| `POST` | `/api/defect/reviews/{id}/decide` | `Engineer` | Yes | No | No | `DecideDefectReviewRequest` | `DefectReviewItemEntity` |
| `GET` | `/api/defect/thresholds` | `Engineer` | No | Yes | No | - | `IReadOnlyList<DefectThresholdVersionEntity>` |
| `POST` | `/api/defect/thresholds` | `Engineer` | Yes | No | No | `CreateDefectThresholdRequest` | `DefectThresholdVersionEntity` |
| `GET` | `/api/defect/thresholds/audits` | `Engineer` | No | Yes | No | - | `IReadOnlyList<DefectThresholdAuditEntity>` |
| `POST` | `/api/defect/thresholds/{id}/activate` | `Engineer` | Yes | No | Yes | `ActivateDefectThresholdRequest` | `DefectThresholdVersionEntity` |

## Device (14)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/device-address-templates` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<DeviceAddressTemplate>` |
| `GET` | `/api/device-profiles` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<DeviceProfile>` |
| `GET` | `/api/devices` | `Authenticated` | No | Yes | No | - | `List<DeviceDescriptor>` |
| `POST` | `/api/devices/register/modbus-tcp` | `Engineer` | Yes | No | No | `ModbusTcpRegistrationRequest` | `DeviceDescriptor` |
| `POST` | `/api/devices/register/s7` | `Engineer` | Yes | No | No | `S7NetPlusRegistrationRequest` | `DeviceDescriptor` |
| `DELETE` | `/api/devices/{id}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/devices/{id}` | `Authenticated` | No | Yes | No | - | `DeviceDescriptor` |
| `POST` | `/api/devices/{id}/connect` | `Operator` | Yes | No | No | - | `DeviceDescriptor` |
| `POST` | `/api/devices/{id}/disconnect` | `Operator` | Yes | No | No | - | `DeviceDescriptor` |
| `POST` | `/api/devices/{id}/read-all` | `Operator` | No | No | No | - | `IReadOnlyList<DeviceTagSample>` |
| `PUT` | `/api/devices/{id}/settings` | `Engineer` | Yes | Yes | No | `DeviceRuntimeSettings` | `DeviceDescriptor` |
| `PUT` | `/api/devices/{id}/tags` | `Engineer` | Yes | Yes | No | `DeviceBatchWriteRequest` | `DeviceDescriptor` |
| `GET` | `/api/devices/{id}/tags/{tagId}` | `Authenticated` | No | Yes | No | - | `DeviceTagSample` |
| `PUT` | `/api/devices/{id}/tags/{tagId}` | `Engineer` | Yes | Yes | No | `DeviceTagWriteRequest` | `DeviceTagSample` |

## Diagnostics (14)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/diagnostics/assets` | `Operator` | Yes | Yes | No | - | `IReadOnlyList<AssetHealthSnapshot>` |
| `GET` | `/api/diagnostics/bundle` | `Administrator` | Yes | Yes | No | - | - |
| `GET` | `/api/diagnostics/deployment-preflight` | `Operator` | Yes | Yes | No | - | `DeploymentPreflightReport` |
| `GET` | `/api/diagnostics/events` | `Operator` | Yes | Yes | No | - | `IReadOnlyList<AssetEventEnvelope>` |
| `POST` | `/api/diagnostics/field-package` | `Administrator` | Yes | No | No | `FieldDiagnosticPackageRequest` | `Byte[]` |
| `GET` | `/api/diagnostics/log-level` | `Operator` | Yes | Yes | No | - | `LogLevelConfiguration` |
| `PUT` | `/api/diagnostics/log-level` | `Administrator` | Yes | Yes | No | `UpdateLogLevelRequest` | `LogLevelConfiguration` |
| `GET` | `/api/diagnostics/node-durations` | `Operator` | Yes | Yes | No | - | `IReadOnlyList<NodeDurationStatistic>` |
| `GET` | `/api/diagnostics/node-spans` | `Operator` | Yes | Yes | No | - | `NodeSpanSnapshot` |
| `POST` | `/api/diagnostics/repro-package` | `Administrator` | Yes | No | No | `FieldReproPackageRequest` | `Byte[]` |
| `GET` | `/api/diagnostics/run-counters` | `Operator` | Yes | Yes | No | - | `RunCounterPersistenceStatus` |
| `GET` | `/api/diagnostics/summary` | `Operator` | Yes | Yes | No | - | `DiagnosticsSummary` |
| `GET` | `/api/diagnostics/vision-health` | `Operator` | Yes | Yes | No | - | `VisionSystemHealthDashboard` |
| `POST` | `/api/diagnostics/vision-health/evaluate` | `Operator` | Yes | No | No | `VisionHealthEvaluationRequest` | `VisionSystemHealthDashboard` |

## EngineeringTemplate (11)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/templates/` | `Engineer` | No | Yes | No | - | `IReadOnlyList<EngineeringTemplateSummary>` |
| `POST` | `/api/templates/` | `Engineer` | Yes | No | No | `CreateEngineeringTemplateRequest` | `EngineeringTemplateDetail` |
| `POST` | `/api/templates/projects/{jobId}/rollback/{snapshotId}` | `Engineer` | Yes | No | No | - | `JobVersionSnapshot` |
| `GET` | `/api/templates/projects/{jobId}/snapshots` | `Engineer` | No | Yes | No | - | `IReadOnlyList<EngineeringProjectSnapshotInfo>` |
| `GET` | `/api/templates/{templateId}` | `Engineer` | No | Yes | No | - | `EngineeringTemplateDetail` |
| `GET` | `/api/templates/{templateId}/diff` | `Engineer` | No | Yes | No | - | `TemplateDiffResult` |
| `POST` | `/api/templates/{templateId}/versions` | `Engineer` | Yes | No | No | `AppendEngineeringTemplateVersionRequest` | `EngineeringTemplateVersionDetail` |
| `GET` | `/api/templates/{templateId}/versions/{version:int}` | `Engineer` | No | Yes | No | - | `EngineeringTemplateVersionDetail` |
| `GET` | `/api/templates/{templateId}/versions/{version:int}/diff-project/{jobId}` | `Engineer` | No | Yes | No | - | `TemplateDiffResult` |
| `POST` | `/api/templates/{templateId}/versions/{version:int}/instantiate` | `Engineer` | Yes | No | No | `InstantiateEngineeringTemplateRequest` | `InstantiateEngineeringTemplateResult` |
| `POST` | `/api/templates/{templateId}/versions/{version:int}/preflight` | `Engineer` | No | No | No | `IReadOnlyList<DeviceOverrideEntry>` | `TemplatePreflightResult` |

## FailureAnalysis (5)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/failure-analysis/` | `Engineer` | No | Yes | No | - | `IReadOnlyList<FailureAnalysisRecord>` |
| `POST` | `/api/failure-analysis/analyze-trace/{runId}` | `Engineer` | Yes | No | No | `AnalyzeTraceFailureRequest` | `FailureAnalysisRecord` |
| `GET` | `/api/failure-analysis/{analysisId}` | `Engineer` | No | Yes | No | - | `FailureAnalysisRecord` |
| `POST` | `/api/failure-analysis/{analysisId}/promote-candidate` | `Engineer` | Yes | No | No | `PromoteFailureAnalysisCandidateRequest` | `FailureAnalysisRecord` |
| `POST` | `/api/failure-analysis/{analysisId}/verify-dataset` | `Engineer` | Yes | No | No | `VerifyFailureAnalysisRequest` | `FailureAnalysisRecord` |

## HardwareProvenance (4)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/hardware-provenance` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<HardwareProvenanceSnapshot>` |
| `DELETE` | `/api/hardware-provenance/{kind}/{id}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/hardware-provenance/{kind}/{id}` | `Authenticated` | No | Yes | No | - | `HardwareProvenanceSnapshot` |
| `PUT` | `/api/hardware-provenance/{kind}/{id}` | `Engineer` | Yes | Yes | No | `HardwareProvenanceDeclaration` | `HardwareProvenanceSnapshot` |

## Investigation (8)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/investigations` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<InvestigationCaseSummary>` |
| `GET` | `/api/investigations/for-trace/{runId}` | `Authenticated` | No | Yes | No | - | `InvestigationCaseDetail` |
| `POST` | `/api/investigations/from-trace/{runId}` | `Engineer` | Yes | No | No | `TrackInvestigationRequest` | `InvestigationCaseDetail` |
| `GET` | `/api/investigations/trends` | `Authenticated` | No | Yes | No | - | `InvestigationTrendDashboard` |
| `GET` | `/api/investigations/{id}` | `Authenticated` | No | Yes | No | - | `InvestigationCaseDetail` |
| `PUT` | `/api/investigations/{id}` | `Engineer` | Yes | Yes | No | `UpdateInvestigationCaseRequest` | `InvestigationCaseDetail` |
| `GET` | `/api/investigations/{id}/verification-evidence` | `Engineer` | No | Yes | No | - | `IReadOnlyList<InvestigationVerificationEvidence>` |
| `POST` | `/api/investigations/{id}/verification-evidence` | `Engineer` | Yes | No | No | `CreateInvestigationVerificationRequest` | `InvestigationVerificationEvidence` |

## Job (10)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/jobs` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<JobDescriptor>` |
| `POST` | `/api/jobs` | `Engineer` | Yes | No | No | `CreateJobRequest` | `JobDescriptor` |
| `GET` | `/api/jobs/{id}` | `Authenticated` | No | Yes | No | - | `JobDescriptor` |
| `GET` | `/api/jobs/{id}/dependencies` | `Engineer` | No | Yes | No | - | `RuntimeDependencyManifest` |
| `GET` | `/api/jobs/{id}/dependencies/validate` | `Engineer` | No | Yes | No | - | `RuntimeDependencyValidation` |
| `POST` | `/api/jobs/{id}/rollback/{version:int}` | `ProcessEdit` | Yes | Yes | Yes | - | `JobDescriptor` |
| `POST` | `/api/jobs/{id}/run` | `Operator` | Yes | No | No | - | `WorkflowRunResult` |
| `POST` | `/api/jobs/{id}/versions` | `Engineer` | Yes | No | No | `SaveJobVersionRequest` | `JobVersionSnapshot` |
| `GET` | `/api/jobs/{id}/versions/{version:int}` | `Authenticated` | No | Yes | No | - | `JobVersionSnapshot` |
| `POST` | `/api/jobs/{id}/versions/{version:int}/publish` | `ProcessEdit` | Yes | Yes | Yes | - | `JobDescriptor` |

## License (7)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/license/audit` | `Engineer` | No | Yes | No | - | `IReadOnlyList<LicenseAuditLogEntry>` |
| `GET` | `/api/license/fingerprint` | `Operator` | No | Yes | No | - | `DeviceFingerprintInfo` |
| `POST` | `/api/license/import` | `Administrator` | Yes | No | No | `CommercialLicenseManifest` | `LicenseStatusDto` |
| `GET` | `/api/license/revocations` | `Engineer` | No | Yes | No | - | `IReadOnlyList<RevokedLicenseEntry>` |
| `POST` | `/api/license/revocations` | `Administrator` | Yes | No | No | `LicenseRevocationManifest` | `CrlVerificationResult` |
| `GET` | `/api/license/status` | `Operator` | No | Yes | No | - | `LicenseStatusDto` |
| `POST` | `/api/license/verify` | `Engineer` | No | No | No | - | `LicenseStatusDto` |

## LightController (6)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/lights` | `Engineer` | No | Yes | No | - | `IReadOnlyList<LightControllerDescriptor>` |
| `GET` | `/api/lights/{id}` | `Engineer` | No | Yes | No | - | `LightControllerDescriptor` |
| `PUT` | `/api/lights/{id}/channels` | `DeviceEdit` | Yes | Yes | No | `LightChannelsUpdateRequest` | `LightControllerDescriptor` |
| `POST` | `/api/lights/{id}/connect` | `Operator` | Yes | No | No | - | `LightControllerDescriptor` |
| `POST` | `/api/lights/{id}/disconnect` | `Operator` | Yes | No | No | - | `LightControllerDescriptor` |
| `GET` | `/api/optical/actuators` | `Engineer` | No | Yes | No | - | - |

## Matching (1)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/matching/auto-tune` | `Engineer` | Yes | No | No | `MatchingAutoTuneHttpRequest` | `MatchingAutoTuneHttpResponse` |

## Media (20)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/media/bulk` | `Engineer` | Yes | No | No | `MediaBulkRequest` | `MediaBulkResult` |
| `GET` | `/api/media/collections` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<MediaCollectionDescriptor>` |
| `POST` | `/api/media/collections` | `Engineer` | Yes | No | No | `MediaCollectionCreateRequest` | `MediaCollectionDescriptor` |
| `POST` | `/api/media/import` | `Engineer` | Yes | No | No | - | `IReadOnlyList<MediaItemDescriptor>` |
| `GET` | `/api/media/integrity` | `Engineer` | Yes | Yes | No | - | `MediaIntegrityReport` |
| `DELETE` | `/api/media/items` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/media/items` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<MediaItemDescriptor>` |
| `DELETE` | `/api/media/linked-sources` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/media/linked-sources` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<MediaLinkedSourceDescriptor>` |
| `POST` | `/api/media/linked-sources` | `Engineer` | Yes | No | No | `MediaLinkedSourceCreateRequest` | `MediaLinkedSourceDescriptor` |
| `GET` | `/api/media/linked-sources/items` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<MediaItemDescriptor>` |
| `GET` | `/api/media/linked-sources/preview` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/media/linked-sources/thumbnail` | `Engineer` | Yes | Yes | No | - | - |
| `POST` | `/api/media/maintenance` | `Administrator` | Yes | No | No | - | `MediaMaintenanceResult` |
| `GET` | `/api/media/manifest` | `Engineer` | Yes | Yes | No | - | `MediaManifest` |
| `POST` | `/api/media/manifest/verify` | `Engineer` | Yes | No | No | `MediaManifest` | `MediaManifestVerification` |
| `GET` | `/api/media/preview` | `Authenticated` | No | Yes | No | - | - |
| `GET` | `/api/media/sources` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<MediaSourceDescriptor>` |
| `GET` | `/api/media/status` | `Authenticated` | No | Yes | No | - | `MediaLibraryStatus` |
| `GET` | `/api/media/thumbnail` | `Authenticated` | No | Yes | No | - | - |

## Metrics (1)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/diagnostics/metrics` | `Operator` | Yes | Yes | No | - | - |

## Metrology (11)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/metrology/datasets/{dataset}/samples` | `ResultsRead` | Yes | Yes | No | - | - |
| `GET` | `/api/metrology/studies` | `ResultsRead` | Yes | Yes | No | - | `IReadOnlyList<MetrologyStudySummary>` |
| `POST` | `/api/metrology/studies` | `Engineer` | Yes | No | No | `MetrologyStudyRequest` | `MetrologyStudy` |
| `DELETE` | `/api/metrology/studies/{id}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/metrology/studies/{id}` | `ResultsRead` | Yes | Yes | No | - | `MetrologyStudy` |
| `GET` | `/api/metrology/studies/{id}/export.xlsx` | `ResultsRead` | Yes | Yes | No | - | - |
| `GET` | `/api/metrology/studies/{id}/report.html` | `ResultsRead` | Yes | Yes | No | - | - |
| `GET` | `/api/metrology/studies/{id}/report.md` | `ResultsRead` | Yes | Yes | No | - | - |
| `GET` | `/api/metrology/studies/{id}/report.pdf` | `ResultsRead` | Yes | Yes | No | - | - |
| `GET` | `/api/spc/datasets` | `ResultsRead` | Yes | Yes | No | - | `IReadOnlyList<SpcDatasetSummary>` |
| `GET` | `/api/spc/series` | `ResultsRead` | Yes | Yes | No | - | `SpcAnalysis` |

## ModelAsset (14)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/model-assets` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<ShapeModelAssetDescriptor>` |
| `POST` | `/api/model-assets` | `Engineer` | Yes | No | No | `CreateShapeModelAssetRequest` | `ShapeModelAssetDescriptor` |
| `POST` | `/api/model-assets/extract` | `Engineer` | Yes | No | No | `ExtractShapeModelAssetRequest` | `ExtractShapeModelAssetResponse` |
| `POST` | `/api/model-assets/gc` | `Engineer` | Yes | No | No | `GcApplyRequest` | `ShapeModelAssetGcPlan` |
| `GET` | `/api/model-assets/gc/preview` | `Authenticated` | No | Yes | No | - | `ShapeModelAssetGcPlan` |
| `POST` | `/api/model-assets/import` | `Engineer` | Yes | No | No | `ShapeModelAssetPackage` | `ShapeModelAssetDescriptor` |
| `DELETE` | `/api/model-assets/{id}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/model-assets/{id}` | `Authenticated` | No | Yes | No | - | `ShapeModelAssetDescriptor` |
| `PATCH` | `/api/model-assets/{id}` | `Engineer` | Yes | No | No | `UpdateShapeModelAssetRequest` | `ShapeModelAssetDescriptor` |
| `GET` | `/api/model-assets/{id}/references` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<ShapeModelAssetReference>` |
| `POST` | `/api/model-assets/{id}/versions` | `Engineer` | Yes | No | No | `AppendShapeModelVersionRequest` | `ShapeModelVersionInfo` |
| `GET` | `/api/model-assets/{id}/versions/{version:int}` | `Authenticated` | No | Yes | No | - | `ShapeModelVersionInfo` |
| `GET` | `/api/model-assets/{id}/versions/{version:int}/blob` | `Authenticated` | No | Yes | No | - | - |
| `GET` | `/api/model-assets/{id}/versions/{version:int}/export` | `Authenticated` | No | Yes | No | - | - |

## ModelPackage (15)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/model-packages` | `Engineer` | No | Yes | No | - | `IReadOnlyList<ModelPackageSummary>` |
| `POST` | `/api/model-packages/import` | `Engineer` | Yes | Yes | No | `ModelPackageImportRequest` | `ModelPackageDetail` |
| `POST` | `/api/model-packages/preflight` | `Engineer` | Yes | No | No | `ModelPackageImportRequest` | `ExternalTrainManifest` |
| `GET` | `/api/model-packages/versions` | `Engineer` | No | Yes | No | - | `IReadOnlyList<OnnxModelVersionEntity>` |
| `POST` | `/api/model-packages/versions` | `Engineer` | Yes | No | No | `RegisterOnnxModelVersionRequest` | `OnnxModelVersionEntity` |
| `DELETE` | `/api/model-packages/{id}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/model-packages/{id}` | `Engineer` | No | Yes | No | - | `ModelPackageDetail` |
| `POST` | `/api/model-packages/{id}/compare` | `Engineer` | Yes | No | No | `CompareOnnxModelRequest` | `DefectModelComparisonReportEntity` |
| `GET` | `/api/model-packages/{id}/comparisons` | `Engineer` | No | Yes | No | - | `IReadOnlyList<DefectModelComparisonReportEntity>` |
| `POST` | `/api/model-packages/{id}/promote` | `Engineer` | Yes | No | Yes | - | `OnnxModelVersionEntity` |
| `POST` | `/api/model-packages/{id}/rollback` | `Engineer` | Yes | No | No | - | `OnnxModelVersionEntity` |
| `POST` | `/api/model-packages/{id}/smoke` | `Engineer` | Yes | No | No | `ModelPackageSmokeRequest` | `ExternalTrainSmokeResult` |
| `GET` | `/api/model-packages/{id}/verify-sha256` | `Engineer` | No | Yes | No | - | `ModelSha256VerificationResult` |
| `GET` | `/api/onnx/shadow-comparisons` | `Engineer` | No | Yes | No | - | `IReadOnlyList<OnnxShadowComparisonEntity>` |
| `POST` | `/api/onnx/shadow-comparisons` | `Engineer` | Yes | No | No | `CreateOnnxShadowComparisonRequest` | `OnnxShadowComparisonEntity` |

## Notification (3)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/notifications/credentials` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<NotificationCredentialSummary>` |
| `POST` | `/api/notifications/credentials` | `Administrator` | Yes | No | No | `NotificationCredentialRequest` | `NotificationCredentialSummary` |
| `DELETE` | `/api/notifications/credentials/{name}` | `Administrator` | Yes | Yes | No | - | - |

## Observability (2)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/observability/field` | `Operator` | Yes | Yes | No | - | `FieldObservabilityReport` |
| `GET` | `/api/observability/traces/{runId}` | `Operator` | Yes | Yes | No | - | `ResultTraceChain` |

## OcrTemplate (4)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/ocr/templates` | `Engineer` | No | Yes | No | - | `IReadOnlyList<OcrTemplateVersionEntity>` |
| `POST` | `/api/ocr/templates` | `Engineer` | Yes | No | No | `CreateOcrTemplateRequest` | `OcrTemplateVersionEntity` |
| `POST` | `/api/ocr/templates/{id}/activate` | `Engineer` | Yes | No | No | - | `OcrTemplateVersionEntity` |
| `PUT` | `/api/ocr/templates/{id}/rules` | `Engineer` | Yes | Yes | No | `UpdateOcrTemplateRulesRequest` | `OcrTemplateVersionEntity` |

## OpticalTuning (8)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/optical-tuning/sessions` | `Engineer` | No | Yes | No | - | `IReadOnlyList<OpticalDebugSessionInfo>` |
| `POST` | `/api/optical-tuning/sessions` | `DeviceEdit` | Yes | No | No | `StartOpticalDebugSessionRequest` | `OpticalDebugSessionInfo` |
| `DELETE` | `/api/optical-tuning/sessions/{sessionId}` | `DeviceEdit` | Yes | Yes | No | - | `OpticalDebugSessionInfo` |
| `GET` | `/api/optical-tuning/sessions/{sessionId}` | `Engineer` | No | Yes | No | - | `OpticalDebugSessionInfo` |
| `POST` | `/api/optical-tuning/sessions/{sessionId}/auto-optimize` | `DeviceEdit` | Yes | No | No | `OpticalAutoTuneRequest` | `OpticalAutoTuneResult` |
| `POST` | `/api/optical-tuning/sessions/{sessionId}/confirm-manual` | `DeviceEdit` | Yes | No | No | `OpticalManualConfirmRequest` | `OpticalDebugSessionInfo` |
| `POST` | `/api/optical-tuning/sessions/{sessionId}/evaluate` | `DeviceEdit` | Yes | No | No | `OpticalEvaluateCandidateRequest` | `OpticalTrialOutcome` |
| `POST` | `/api/optical-tuning/sessions/{sessionId}/restore-baseline` | `DeviceEdit` | Yes | No | No | - | `OpticalDebugSessionInfo` |

## ParameterTuning (4)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `DELETE` | `/api/tuning/history/{workflowId}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/tuning/history/{workflowId}` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<ParameterHistoryEntry>` |
| `POST` | `/api/tuning/history/{workflowId}` | `Engineer` | Yes | No | No | `AppendParameterHistoryRequest` | `ParameterHistoryEntry` |
| `POST` | `/api/tuning/preview` | `Engineer` | Yes | No | No | `ParameterTuningPreviewRequest` | `ParameterTuningPreviewResult` |

## Plugin (3)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/plugins` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<PluginLoadInfo>` |
| `POST` | `/api/plugins/rescan` | `Engineer` | Yes | No | No | - | `PluginRescanResult` |
| `GET` | `/api/plugins/sdk` | `Authenticated` | No | Yes | No | - | `PluginSdkInfo` |

## PluginBenchmark (5)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/plugin-benchmarks` | `Engineer` | No | Yes | No | - | `IReadOnlyList<PluginBenchmarkRun>` |
| `POST` | `/api/plugin-benchmarks` | `Engineer` | Yes | No | No | `StartPluginBenchmarkRequest` | `PluginBenchmarkRun` |
| `GET` | `/api/plugin-benchmarks/{runId}` | `Engineer` | No | Yes | No | - | `PluginBenchmarkRun` |
| `POST` | `/api/plugin-benchmarks/{runId}/cancel` | `Engineer` | Yes | No | No | - | - |
| `GET` | `/api/plugin-benchmarks/{runId}/ci-spec` | `Engineer` | No | Yes | No | - | `PluginBenchmarkCiSpec` |

## PluginPackage (12)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/plugin-assembly-allowlist` | `Administrator` | Yes | Yes | No | - | `IReadOnlyList<PluginAssemblyAllowEntry>` |
| `POST` | `/api/plugin-assembly-allowlist` | `Administrator` | Yes | No | Yes | `PluginAssemblyAllowRequest` | `PluginAssemblyAllowEntry` |
| `DELETE` | `/api/plugin-assembly-allowlist/{pluginId}/{assemblySha256}` | `Administrator` | Yes | Yes | Yes | - | - |
| `GET` | `/api/plugin-packages` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<PluginPackageVersionInfo>` |
| `POST` | `/api/plugin-packages/install` | `Administrator` | Yes | Yes | Yes | - | `PluginPackageInstallResult` |
| `POST` | `/api/plugin-packages/preflight` | `Engineer` | Yes | No | No | - | `PluginPackagePreflightResult` |
| `POST` | `/api/plugin-packages/{id}/rollback` | `Administrator` | Yes | Yes | Yes | `PluginRollbackRequest` | `PluginPackageSelectionResult` |
| `DELETE` | `/api/plugin-packages/{id}/versions/{version}` | `Administrator` | Yes | Yes | Yes | - | - |
| `POST` | `/api/plugin-packages/{id}/versions/{version}/select` | `Administrator` | Yes | Yes | Yes | - | `PluginPackageSelectionResult` |
| `GET` | `/api/plugin-publishers` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<TrustedPluginPublisher>` |
| `POST` | `/api/plugin-publishers/trust` | `Administrator` | Yes | No | Yes | - | `TrustedPluginPublisher` |
| `DELETE` | `/api/plugin-publishers/{thumbprint}` | `Administrator` | Yes | Yes | Yes | - | - |

## PluginWorker (4)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/plugin-workers` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<PluginWorkerStatus>` |
| `GET` | `/api/plugin-workers/performance` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<PluginWorkerPerformanceProfile>` |
| `POST` | `/api/plugin-workers/{pluginId}/performance/reset` | `Engineer` | Yes | No | No | - | `PluginWorkerPerformanceProfile` |
| `POST` | `/api/plugin-workers/{pluginId}/restart` | `Engineer` | Yes | No | No | - | `PluginWorkerStatus` |

## ProductRecipe (5)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/jobs/{id}/clone` | `ProcessEdit` | Yes | No | No | `CopyRecipeRequest` | `JobDescriptor` |
| `GET` | `/api/jobs/{id}/versions/{fromVersion:int}/diff/{toVersion:int}` | `Engineer` | No | Yes | No | - | `JobVersionDiff` |
| `POST` | `/api/jobs/{id}/versions/{version:int}/validation` | `ProcessEdit` | Yes | No | No | `LinkRecipeValidationRequest` | `JobVersionValidationInfo` |
| `GET` | `/api/jobs/{id}/versions/{version:int}/validation-candidates` | `Engineer` | No | Yes | No | - | `IReadOnlyList<ValidationCandidateInfo>` |
| `POST` | `/api/recipes` | `ProcessEdit` | Yes | No | No | `CreateRecipeRequest` | `JobDescriptor` |

## Production (38)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/alarms` | `StationRead` | Yes | Yes | No | - | `IReadOnlyList<AlarmRecord>` |
| `POST` | `/api/alarms/operator-call` | `Operator` | Yes | No | No | `OperatorCallRequest` | `AlarmRecord` |
| `POST` | `/api/alarms/operator-call/resolve` | `Operator` | Yes | No | No | `OperatorCallRequest` | - |
| `GET` | `/api/alarms/summary` | `StationRead` | Yes | Yes | No | - | `AlarmSummary` |
| `POST` | `/api/alarms/{id}/ack` | `Operator` | Yes | No | No | - | `AlarmRecord` |
| `POST` | `/api/alarms/{id}/unack` | `Operator` | Yes | No | No | - | `AlarmRecord` |
| `GET` | `/api/production/batches/{batchId}/frame-stats` | `StationRead` | Yes | Yes | No | - | `BatchFrameLifecycleStats` |
| `GET` | `/api/production/config` | `Authenticated` | No | Yes | No | - | `ProductionRuntimeConfig` |
| `PUT` | `/api/production/config` | `Engineer` | Yes | Yes | No | `ProductionRuntimeConfig` | `ProductionRuntimeConfig` |
| `GET` | `/api/production/device-actions/pending` | `Administrator` | Yes | Yes | No | - | - |
| `POST` | `/api/production/device-actions/resolve` | `Administrator` | Yes | No | No | `DeviceActionResolutionRequest` | `ProductionRuntimeStatus` |
| `GET` | `/api/production/frame-drops` | `StationRead` | Yes | Yes | No | - | `FrameDropQueryResult` |
| `GET` | `/api/production/handoff-notes` | `StationRead` | Yes | Yes | No | - | `IReadOnlyList<OperatorHandoffNoteRecord>` |
| `POST` | `/api/production/handoff-notes` | `Operator` | Yes | No | No | `HandoffNoteRequest` | `OperatorHandoffNoteRecord` |
| `POST` | `/api/production/maturity-policy` | `Administrator` | Yes | Yes | No | `ProductionMaturityPolicyRequest` | `ProductionRuntimeConfig` |
| `POST` | `/api/production/ng-streak/reset` | `Engineer` | Yes | No | No | `ResetNgStreakRequest` | `ProductionRuntimeStatus` |
| `GET` | `/api/production/ptp-guard` | `StationRead` | Yes | Yes | No | - | `ProductionPtpGuardSnapshot` |
| `POST` | `/api/production/recover` | `Operator` | Yes | Yes | No | - | `ProductionRuntimeStatus` |
| `GET` | `/api/production/runtimes` | `StationRead` | Yes | Yes | No | - | `IReadOnlyList<ProductionStationRuntimeStatus>` |
| `POST` | `/api/production/runtimes/start-all` | `StationControl` | Yes | Yes | No | - | `IReadOnlyList<ProductionStationRuntimeStatus>` |
| `POST` | `/api/production/runtimes/stop-all` | `StationControl` | Yes | Yes | No | - | `IReadOnlyList<ProductionStationRuntimeStatus>` |
| `DELETE` | `/api/production/runtimes/{stationId}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/production/runtimes/{stationId}/config` | `Authenticated` | No | Yes | No | - | `ProductionRuntimeConfig` |
| `PUT` | `/api/production/runtimes/{stationId}/config` | `Engineer` | Yes | Yes | No | `ProductionRuntimeConfig` | `ProductionRuntimeConfig` |
| `GET` | `/api/production/runtimes/{stationId}/device-actions/pending` | `Administrator` | Yes | Yes | No | - | `ProductionDeviceActionPendingState` |
| `POST` | `/api/production/runtimes/{stationId}/device-actions/resolve` | `Administrator` | Yes | No | No | `DeviceActionResolutionRequest` | `ProductionStationRuntimeStatus` |
| `GET` | `/api/production/runtimes/{stationId}/latest-result` | `ResultsRead` | Yes | Yes | No | - | `ProductionStationResultSnapshot` |
| `POST` | `/api/production/runtimes/{stationId}/ng-streak/reset` | `Engineer` | Yes | No | No | `ResetNgStreakRequest` | `ProductionStationRuntimeStatus` |
| `POST` | `/api/production/runtimes/{stationId}/recover` | `Operator` | Yes | Yes | No | - | `ProductionStationRuntimeStatus` |
| `POST` | `/api/production/runtimes/{stationId}/start` | `StationControl` | Yes | Yes | No | `ProductionStartRequest` | `ProductionStationRuntimeStatus` |
| `GET` | `/api/production/runtimes/{stationId}/status` | `StationRead` | Yes | Yes | No | - | `ProductionStationRuntimeStatus` |
| `POST` | `/api/production/runtimes/{stationId}/stop` | `StationControl` | Yes | Yes | No | - | `ProductionStationRuntimeStatus` |
| `POST` | `/api/production/runtimes/{stationId}/trigger` | `StationControl` | Yes | No | No | - | `ProductionStationRuntimeStatus` |
| `GET` | `/api/production/runtimes/{stationId}/triggers` | `StationRead` | Yes | Yes | No | - | `IReadOnlyList<ProductionTriggerEvent>` |
| `POST` | `/api/production/start` | `StationControl` | Yes | Yes | No | `ProductionStartRequest` | `ProductionRuntimeStatus` |
| `GET` | `/api/production/status` | `StationRead` | Yes | Yes | No | - | `ProductionRuntimeStatus` |
| `POST` | `/api/production/stop` | `StationControl` | Yes | Yes | No | - | `ProductionRuntimeStatus` |
| `GET` | `/api/production/synchronization-guard` | `StationRead` | Yes | Yes | No | - | `ProductionSynchronizationGuardSnapshot` |

## ProductionWorkstation (9)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/production/operator-console` | `Operator` | Yes | Yes | No | - | `ProductionOperatorConsoleSnapshot` |
| `GET` | `/api/production/operator-layout/{jobId}` | `Operator` | No | Yes | No | - | `OperatorLayout` |
| `PUT` | `/api/production/operator-layout/{jobId}` | `Engineer` | Yes | Yes | No | `OperatorLayout` | `OperatorLayout` |
| `GET` | `/api/production/operator-preview` | `Operator` | No | Yes | No | - | `ProductionOperatorPreview` |
| `POST` | `/api/production/recipe-preflight` | `Operator` | Yes | No | No | `ProductionRecipeSwitchRequest` | `ProductionRecipeSwitchCheck` |
| `POST` | `/api/production/recipe-switch` | `Operator` | Yes | Yes | No | `ProductionRecipeSwitchRequest` | `ProductionRecipeSwitchResult` |
| `GET` | `/api/production/stations` | `Operator` | No | Yes | No | - | `IReadOnlyList<ProductionStationOverview>` |
| `POST` | `/api/production/stations/control` | `Operator` | Yes | Yes | No | `StationProductionControlRequest` | `StationProductionControlBatch` |
| `GET` | `/api/production/stations/local` | `StationRead` | No | Yes | No | - | `ProductionStationStatus` |

## RecipeDelivery (6)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/production/recipe-deliveries` | `Engineer` | No | Yes | No | - | `IReadOnlyList<RecipeDeliveryReceipt>` |
| `POST` | `/api/production/recipe-deliveries` | `StationDelivery` | Yes | Yes | No | `StationRecipeDelivery` | `RecipeDeliveryReceipt` |
| `POST` | `/api/production/recipe-deliveries/{id}/publish` | `ProcessEdit` | Yes | Yes | Yes | `PublishRecipeDeliveryRequest` | `JobDescriptor` |
| `GET` | `/api/production/recipe-rollouts` | `Engineer` | No | Yes | No | - | `IReadOnlyList<RecipeRolloutBatch>` |
| `POST` | `/api/production/recipe-rollouts` | `ProcessEdit` | Yes | Yes | No | `RecipeRolloutRequest` | `RecipeRolloutBatch` |
| `GET` | `/api/production/recipe-rollouts/latest-by-station` | `Engineer` | No | Yes | No | - | `IReadOnlyList<StationRecipeRollout>` |

## RecipeParameter (4)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/jobs/{id}/parameterization/resolve` | `Engineer` | Yes | No | No | `ResolveRecipeParametersRequest` | `ResolvedRecipeParameterization` |
| `GET` | `/api/jobs/{id}/parameters` | `Engineer` | No | Yes | No | - | `ParameterValueSet` |
| `PUT` | `/api/jobs/{id}/parameters` | `ProcessEdit` | Yes | Yes | Yes | `ReplaceParameterValuesRequest` | `ParameterValueSet` |
| `GET` | `/api/jobs/{id}/versions/{version:int}/parameterization` | `Engineer` | No | Yes | No | - | - |

## Replay (4)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/traces/{runId}/replay` | `Engineer` | Yes | No | No | `OfflineReplayRequest` | `OfflineReplayResult` |
| `GET` | `/api/traces/{runId}/replay/context` | `Engineer` | No | Yes | No | - | `OfflineReplayContext` |
| `GET` | `/api/traces/{runId}/replay/input` | `Engineer` | No | Yes | No | - | - |
| `GET` | `/api/traces/{runId}/repro-package` | `Engineer` | Yes | Yes | No | - | `Byte[]` |

## Robot (11)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/robot-simulators/tcp` | `Authenticated` | No | Yes | No | - | - |
| `GET` | `/api/robot-traces` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<RobotCommandTraceRecord>` |
| `GET` | `/api/robot-traces/{traceId}` | `Authenticated` | No | Yes | No | - | `RobotCommandTraceRecord` |
| `GET` | `/api/robots` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<RobotDescriptor>` |
| `POST` | `/api/robots/{id}/ack/{commandId:long}` | `Operator` | Yes | No | No | - | `RobotDescriptor` |
| `POST` | `/api/robots/{id}/connect` | `Operator` | Yes | No | No | - | `RobotDescriptor` |
| `POST` | `/api/robots/{id}/disconnect` | `Operator` | Yes | No | No | - | `RobotDescriptor` |
| `POST` | `/api/robots/{id}/reset` | `Operator` | Yes | No | No | - | `RobotDescriptor` |
| `PUT` | `/api/robots/{id}/settings` | `Engineer` | Yes | Yes | No | `RobotRuntimeSettings` | `RobotDescriptor` |
| `POST` | `/api/robots/{id}/stop` | `Operator` | Yes | No | No | - | `RobotDescriptor` |
| `POST` | `/api/robots/{id}/target` | `Engineer` | Yes | No | No | `RobotPanelTargetRequest` | - |

## Script (6)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/scripts/approvals` | `Engineer` | Yes | Yes | No | - | `IReadOnlyList<ScriptApprovalRecord>` |
| `POST` | `/api/scripts/approvals` | `Administrator` | Yes | No | No | `ScriptApprovalRequest` | `ScriptApprovalRecord` |
| `DELETE` | `/api/scripts/approvals/{sourceSha256}` | `Administrator` | Yes | Yes | No | - | `ScriptApprovalRecord` |
| `POST` | `/api/scripts/complete` | `Engineer` | Yes | No | No | `ScriptCompletionRequest` | `IReadOnlyList<ScriptCompletionItem>` |
| `POST` | `/api/scripts/format` | `Engineer` | Yes | No | No | `ScriptFormatRequest` | `ScriptFormatResult` |
| `POST` | `/api/scripts/validate` | `Engineer` | Yes | No | No | `ScriptValidateRequest` | `ScriptValidationResult` |

## ScriptWorker (2)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/script-workers` | `Engineer` | Yes | Yes | No | - | `PluginWorkerStatus` |
| `POST` | `/api/script-workers/restart` | `Engineer` | Yes | No | No | - | `PluginWorkerStatus` |

## Security (18)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/audit` | `AuditRead` | No | Yes | No | - | `IReadOnlyList<AuditEventDto>` |
| `POST` | `/api/auth/auto-login` | `Anonymous` | Yes | No | No | - | `SessionUserResponse` |
| `POST` | `/api/auth/bootstrap` | `Anonymous` | Yes | No | No | `BootstrapAdminRequest` | `SecurityUserDto` |
| `POST` | `/api/auth/change-password` | `Authenticated` | Yes | No | No | `ChangePasswordRequest` | `ChangePasswordResult` |
| `POST` | `/api/auth/login` | `Anonymous` | Yes | No | No | `LoginRequest` | `SessionUserResponse` |
| `POST` | `/api/auth/logout` | `Authenticated` | Yes | No | No | - | `LogoutResponse` |
| `GET` | `/api/auth/me` | `Authenticated` | No | Yes | No | - | `CurrentUserResponse` |
| `GET` | `/api/auth/status` | `Anonymous` | No | Yes | No | - | `SecurityStatus` |
| `GET` | `/api/security/audit/verify` | `Administrator` | Yes | Yes | No | - | `AuditChainVerification` |
| `GET` | `/api/security/service-tokens` | `Administrator` | No | Yes | No | - | `IReadOnlyList<ServiceTokenDto>` |
| `POST` | `/api/security/service-tokens` | `Administrator` | Yes | No | Yes | `CreateServiceTokenRequest` | `ServiceTokenCreated` |
| `POST` | `/api/security/service-tokens/{id}/revoke` | `Administrator` | Yes | No | Yes | - | `ServiceTokenDto` |
| `POST` | `/api/security/service-tokens/{id}/rotate` | `Administrator` | Yes | No | Yes | - | `ServiceTokenCreated` |
| `GET` | `/api/security/users` | `Administrator` | No | Yes | No | - | `IReadOnlyList<SecurityUserDto>` |
| `POST` | `/api/security/users` | `Administrator` | Yes | No | Yes | `CreateSecurityUserRequest` | `SecurityUserDto` |
| `PUT` | `/api/security/users/{id}` | `Administrator` | Yes | Yes | Yes | `UpdateSecurityUserRequest` | `SecurityUserDto` |
| `POST` | `/api/security/users/{id}/reset-password` | `Administrator` | Yes | No | Yes | `ResetPasswordRequest` | `ResetPasswordResult` |
| `POST` | `/api/security/users/{id}/unlock` | `Administrator` | Yes | No | Yes | - | `SecurityUserDto` |

## Shadow (7)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/shadow/disagreements` | `Operator` | Yes | Yes | No | - | `IReadOnlyList<ShadowDisagreementRecord>` |
| `POST` | `/api/shadow/disagreements/dataset` | `Engineer` | Yes | No | No | `CreateShadowReviewDatasetRequest` | `ValidationDatasetDetail` |
| `POST` | `/api/shadow/disagreements/{disagreementId}/review` | `Engineer` | Yes | No | No | `ReviewShadowDisagreementRequest` | `ShadowDisagreementRecord` |
| `GET` | `/api/shadow/report` | `Operator` | Yes | Yes | No | - | `ShadowValidationReport` |
| `GET` | `/api/shadow/report/export` | `Operator` | Yes | Yes | No | - | - |
| `POST` | `/api/shadow/start` | `Engineer` | Yes | No | No | `StartShadowRunRequest` | `ShadowValidationReport` |
| `POST` | `/api/shadow/stop` | `Engineer` | Yes | No | No | - | `ShadowValidationReport` |

## StationHandshake (17)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/station-handshake/` | `StationRead` | No | Yes | No | - | `IReadOnlyList<VisionStationHandshakeView>` |
| `GET` | `/api/station-handshake/{stationId}` | `StationRead` | No | Yes | No | - | `VisionStationHandshakeView` |
| `POST` | `/api/station-handshake/{stationId}/ack` | `StationControl` | Yes | No | No | `StationHandshakeCycleRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/cancel` | `StationControl` | Yes | No | No | `StationHandshakeCancelRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/complete` | `StationControl` | Yes | No | No | `StationHandshakeCompleteRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/disconnect` | `StationControl` | Yes | No | No | `StationHandshakeDisconnectRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/exception` | `StationControl` | Yes | No | No | `StationHandshakeCancelRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/fail` | `StationControl` | Yes | No | No | `StationHandshakeFailRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/fault` | `Engineer` | Yes | No | No | `StationHandshakeFaultRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/frame-acquired` | `StationControl` | Yes | No | No | `StationHandshakeFrameRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/publish` | `StationControl` | Yes | No | No | `StationHandshakeCycleRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/read-result` | `StationRead` | Yes | No | No | `StationHandshakeCycleRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/recipe` | `StationControl` | Yes | No | No | `StationHandshakeRecipeRequest` | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/reconnect` | `StationControl` | Yes | No | No | - | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/reset` | `Engineer` | Yes | No | No | - | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/resync` | `StationRead` | Yes | No | No | - | `VisionStationHandshakeDecision` |
| `POST` | `/api/station-handshake/{stationId}/trigger` | `StationControl` | Yes | No | No | `StationHandshakeTriggerRequest` | `VisionStationHandshakeDecision` |

## Storage (13)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/storage/backups` | `Administrator` | No | Yes | No | - | `IReadOnlyList<StorageBackupDescriptor>` |
| `POST` | `/api/storage/backups` | `Administrator` | Yes | No | No | `StorageBackupCreateRequest` | `StorageBackupDescriptor` |
| `DELETE` | `/api/storage/backups/{backupId}` | `Administrator` | Yes | Yes | Yes | - | - |
| `POST` | `/api/storage/backups/{backupId}/drill` | `Administrator` | Yes | Yes | No | - | `BackupRestoreDrillReport` |
| `GET` | `/api/storage/capacity` | `Authenticated` | No | Yes | No | - | `StorageCapacityStatus` |
| `POST` | `/api/storage/cleanup` | `Administrator` | Yes | Yes | Yes | - | `StorageCleanupResponse` |
| `GET` | `/api/storage/deletion-audits` | `Engineer` | No | Yes | No | - | `IReadOnlyList<TraceDeletionAuditRecord>` |
| `POST` | `/api/storage/maintenance/recover` | `Administrator` | Yes | No | No | - | - |
| `POST` | `/api/storage/restore` | `Administrator` | Yes | Yes | Yes | `StorageRestoreRequest` | `StorageRestoreResult` |
| `GET` | `/api/storage/retention/policies` | `Engineer` | No | Yes | No | - | - |
| `GET` | `/api/storage/schema` | `Engineer` | No | Yes | No | - | `SchemaMigrationStatus` |
| `GET` | `/api/storage/status` | `Authenticated` | No | Yes | No | - | `TraceStorageStatus` |
| `POST` | `/api/storage/tiering/run` | `Administrator` | Yes | Yes | No | - | `TieringMigrationSummary` |

## System (11)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/catalog` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<NodeCatalogItem>` |
| `GET` | `/api/catalog/meta` | `Authenticated` | No | Yes | No | - | `CatalogMetaResponse` |
| `POST` | `/api/frames/resolve` | `Engineer` | No | No | No | `FrameResolveRequest` | - |
| `GET` | `/api/health` | `Operator` | Yes | Yes | No | - | - |
| `GET` | `/api/host-mode` | `Authenticated` | No | Yes | No | - | `HostModeStatus` |
| `POST` | `/api/leases/{kind}/{id}/release` | `Administrator` | Yes | No | No | - | - |
| `GET` | `/api/system/components` | `Operator` | No | Yes | No | - | `SystemComponentsManifestDto` |
| `GET` | `/health/live` | `Anonymous` | No | Yes | No | - | - |
| `GET` | `/health/production-ready` | `Anonymous` | No | Yes | No | - | - |
| `GET` | `/health/ready` | `Anonymous` | No | Yes | No | - | - |
| `GET` | `/healthz` | `Anonymous` | No | Yes | No | - | - |

## Task (2)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/tasks` | `Operator` | No | Yes | No | - | `TaskPageDto` |
| `GET` | `/api/tasks/{taskId}` | `Operator` | No | Yes | No | - | `TaskStatusDto` |

## TemplateAsset (6)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/template-assets` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<TemplateAssetDescriptor>` |
| `POST` | `/api/template-assets` | `Engineer` | Yes | No | No | `CreateTemplateAssetRequest` | `TemplateAssetDescriptor` |
| `DELETE` | `/api/template-assets/{id}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/template-assets/{id}` | `Authenticated` | No | Yes | No | - | `TemplateAssetDescriptor` |
| `POST` | `/api/template-assets/{id}/versions` | `Engineer` | Yes | No | No | `AppendTemplateAssetVersionRequest` | `TemplateAssetVersionInfo` |
| `GET` | `/api/template-assets/{id}/versions/{version:int}/blob` | `Authenticated` | No | Yes | No | - | - |

## ThreeDReport (3)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/metrology/3d/deviation-report` | `ResultsRead` | Yes | No | No | `ThreeDDeviationReportRequest` | - |
| `GET` | `/api/metrology/studies/{id}/3d-heatmap` | `ResultsRead` | Yes | Yes | No | - | `SurfaceHeatmapPayload` |
| `GET` | `/api/metrology/studies/{id}/3d-report` | `ResultsRead` | Yes | Yes | No | - | - |

## Trace (22)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/traces` | `ResultsRead` | Yes | Yes | No | - | `IReadOnlyList<RunTraceRecord>` |
| `POST` | `/api/traces/archive` | `Administrator` | Yes | Yes | No | `TraceExportRequest` | `TraceArchiveDescriptor` |
| `GET` | `/api/traces/archives` | `Engineer` | No | Yes | No | - | `IReadOnlyList<TraceArchiveDescriptor>` |
| `GET` | `/api/traces/archives/{archiveId}/download` | `Engineer` | No | Yes | No | - | - |
| `POST` | `/api/traces/archives/{archiveId}/verify` | `Engineer` | No | No | No | - | `TraceArchiveVerificationReport` |
| `POST` | `/api/traces/export` | `Engineer` | No | No | No | `TraceExportRequest` | `TraceArchiveDescriptor` |
| `POST` | `/api/traces/index/rebuild` | `Administrator` | Yes | Yes | No | - | `TraceFileIndexRebuildResult` |
| `POST` | `/api/traces/integrity/verify` | `Engineer` | No | No | No | `TraceIntegrityVerifyRequest` | `TraceIntegrityBatchReport` |
| `GET` | `/api/traces/page` | `ResultsRead` | Yes | Yes | No | - | `TracePage` |
| `GET` | `/api/traces/stats` | `ResultsRead` | Yes | Yes | No | - | `TraceStats` |
| `GET` | `/api/traces/{runId}` | `ResultsRead` | Yes | Yes | No | - | `RunTraceRecord` |
| `GET` | `/api/traces/{runId}/compare` | `Authenticated` | No | Yes | No | - | `RunTraceComparison` |
| `POST` | `/api/traces/{runId}/debug-package` | `Engineer` | No | No | No | `TraceDebugPackageRequest` | - |
| `GET` | `/api/traces/{runId}/dependencies` | `Engineer` | No | Yes | No | - | `RuntimeDependencyManifest` |
| `PUT` | `/api/traces/{runId}/disposition` | `Operator` | Yes | Yes | No | `UpdateDispositionRequest` | `RunTraceRecord` |
| `POST` | `/api/traces/{runId}/export` | `Engineer` | No | No | No | `TraceSingleRunExportRequest` | `TraceArchiveDescriptor` |
| `GET` | `/api/traces/{runId}/failure-signature` | `Authenticated` | No | Yes | No | - | `FailureSignatureAnalysis` |
| `GET` | `/api/traces/{runId}/integrity` | `ResultsRead` | Yes | Yes | No | - | `RunIntegrityReport` |
| `GET` | `/api/traces/{runId}/observability` | `Authenticated` | No | Yes | No | - | `RunObservabilitySnapshot` |
| `GET` | `/api/traces/{runId}/overlays` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<VisionOverlay>` |
| `GET` | `/api/traces/{runId}/preview` | `Authenticated` | No | Yes | No | - | - |
| `GET` | `/api/traces/{runId}/workflow` | `Authenticated` | No | Yes | No | - | `WorkflowDefinition` |

## UpgradeCompatibility (6)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/catalog/contracts` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<NodeContractMetadata>` |
| `GET` | `/api/catalog/contracts/{nodeType}` | `Authenticated` | No | Yes | No | - | `NodeContractMetadata` |
| `POST` | `/api/upgrade/preflight` | `Administrator` | Yes | No | No | `UpgradePreflightRequest` | `UpgradePreflightBundle` |
| `GET` | `/api/upgrade/reports` | `Administrator` | Yes | Yes | No | - | `IReadOnlyList<UpgradePreflightSummary>` |
| `GET` | `/api/upgrade/reports/{bundleId}` | `Administrator` | Yes | Yes | No | - | `UpgradePreflightBundle` |
| `POST` | `/api/workflows/migrate-contracts` | `Administrator` | Yes | No | No | `ContractMigrationExecutionRequest` | `ContractMigrationExecutionResult` |

## WorkflowExecution (10)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `POST` | `/api/compile` | `Engineer` | No | No | No | `WorkflowDefinition` | `WorkflowCompileResponse` |
| `POST` | `/api/debug/run` | `Engineer` | Yes | No | No | `DebugRunRequest` | `WorkflowRunResult` |
| `POST` | `/api/run` | `RunTrigger` | Yes | No | No | `WorkflowDefinition` | `WorkflowRunResult` |
| `GET` | `/api/runs/{runId}/images` | `Authenticated` | No | Yes | No | - | - |
| `GET` | `/api/runs/{runId}/nodes/{nodeId}/caliper-diagnostics` | `Engineer` | No | Yes | No | - | - |
| `GET` | `/api/runs/{runId}/nodes/{nodeId}/caliper-edge-diagnostics` | `Engineer` | No | Yes | No | - | - |
| `GET` | `/api/runs/{runId}/nodes/{nodeId}/image` | `Authenticated` | No | Yes | No | - | - |
| `GET` | `/api/runs/{runId}/overlays` | `Authenticated` | No | Yes | No | - | - |
| `GET` | `/api/runs/{runId}/preview` | `Authenticated` | No | Yes | No | - | - |
| `POST` | `/api/validate` | `Engineer` | No | No | No | `WorkflowDefinition` | `WorkflowValidationSuccess` |

## WorkflowModule (7)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/modules` | `Engineer` | No | Yes | No | - | `IReadOnlyList<WorkflowModuleDescriptor>` |
| `POST` | `/api/modules/expand` | `Engineer` | No | No | No | `ExpandWorkflowModulesRequest` | - |
| `POST` | `/api/modules/extract` | `Engineer` | Yes | No | No | `ExtractWorkflowModuleRequest` | `ExtractWorkflowModuleResult` |
| `POST` | `/api/modules/validate` | `Engineer` | No | No | No | `ExpandWorkflowModulesRequest` | - |
| `GET` | `/api/modules/{id}` | `Engineer` | No | Yes | No | - | `WorkflowModuleDescriptor` |
| `POST` | `/api/modules/{id}/versions` | `Engineer` | Yes | No | No | `SaveWorkflowModuleVersionRequest` | `WorkflowModuleVersion` |
| `GET` | `/api/modules/{id}/versions/{version:int}` | `Engineer` | No | Yes | No | - | `WorkflowModuleVersion` |

## WorkflowStore (9)

| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |
|---|---|---|---|---|---|---|---|
| `GET` | `/api/workflows` | `Authenticated` | No | Yes | No | - | `IReadOnlyList<WorkflowDocumentSummary>` |
| `GET` | `/api/workflows/legacy-nodes` | `Administrator` | Yes | Yes | No | - | `LegacyNodeMigrationReport` |
| `POST` | `/api/workflows/legacy-nodes/migrate` | `Administrator` | Yes | Yes | No | `LegacyNodeMigrateRequest` | `LegacyNodeMigrationReport` |
| `DELETE` | `/api/workflows/{id}` | `Engineer` | Yes | Yes | No | - | - |
| `GET` | `/api/workflows/{id}` | `Authenticated` | No | Yes | No | - | `WorkflowDefinition` |
| `PUT` | `/api/workflows/{id}` | `Engineer` | Yes | Yes | No | `WorkflowDefinition` | - |
| `POST` | `/api/workflows/{id}/overwrite` | `Administrator` | Yes | Yes | No | `WorkflowForceOverwriteRequest` | - |
| `GET` | `/api/workflows/{id}/versions` | `Engineer` | No | Yes | No | - | `IReadOnlyList<WorkflowVersionSummary>` |
| `POST` | `/api/workflows/{id}/versions/{versionId}/restore` | `Engineer` | Yes | Yes | No | - | - |

