import { useEffect, useRef, useState } from 'react';
import {
  Alert, Button, Card, Col, Descriptions, Divider, Empty, Input, InputNumber,
  Progress, Row, Select, Space, Table, Tag, Timeline, Typography, message
} from 'antd';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import { pollUntilDone } from './aiAssistantSupport';
import type {
  AiModificationPlan, SolutionApprovalResult, SolutionIterationRecord, SolutionProposalSession,
  SolutionRevisionEntry, SolutionSetMetrics
} from '../domain/aiAssistant';
import type { WorkflowPayload } from '../domain/types';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';

type UploadedSample = {
  sampleId: string;
  expectedDisposition: 'OK' | 'NG';
  fileName: string;
  imageBase64: string;
  defectTypes?: string[];
};

type Props = {
  text: (zh: string, en: string) => string;
  datasets: Array<{ id: string; name: string; itemCount?: number }>;
  prepareWorkflowChange: PrepareWorkflowChange;
  onApplied: () => void;
  currentWorkflow?: WorkflowPayload;
  onPlanCreated?: (plan: AiModificationPlan) => void;
};

function readFileAsBase64(file: File): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result ?? ''));
    reader.onerror = () => reject(new Error(`Failed to read file ${file.name}`));
    reader.readAsDataURL(file);
  });
}

function statusTagColor(status: string): string {
  switch (status) {
    case 'AwaitingApproval':
    case 'Approved':
      return 'green';
    case 'ShadowRunning':
      return 'cyan';
    case 'Running':
    case 'Pending':
      return 'blue';
    case 'NeedsManualReview':
      return 'orange';
    case 'RolledBack':
      return 'purple';
    case 'Failed':
    case 'Rejected':
      return 'red';
    default:
      return 'default';
  }
}

export default function AiSolutionProposalTab({ text, datasets, prepareWorkflowChange, onApplied, currentWorkflow, onPlanCreated }: Props) {
  const [messageApi, holder] = message.useMessage();
  const [requirement, setRequirement] = useState(
    text('检测连接器是否存在缺针、歪针、针脚高度不一致以及塑料壳体破损。', 'Inspect connectors for missing pins, bent pins, inconsistent pin height, and damaged plastic housing.')
  );
  const [datasetId, setDatasetId] = useState<string>();
  const [cameraId, setCameraId] = useState('virtual-1');
  const [maxCycleTimeMs, setMaxCycleTimeMs] = useState<number | null>(100);
  const [maxIterations, setMaxIterations] = useState(3);
  const [uploadedSamples, setUploadedSamples] = useState<UploadedSample[]>([]);
  const [running, setRunning] = useState(false);
  const [error, setError] = useState<string>();
  const [session, setSession] = useState<SolutionProposalSession>();
  const [sessions, setSessions] = useState<SolutionProposalSession[]>([]);
  const [stationId, setStationId] = useState('station-1');
  const [targetJobId, setTargetJobId] = useState('');
  const pollAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    let active = true;
    void apiJson<SolutionProposalSession[]>(ai.solutionSessions)
      .then((list) => {
        if (!active || !Array.isArray(list)) return;
        setSessions(list.slice(0, 20));
        setSession((prev) => prev ?? list[0]);
      })
      .catch(() => { /* 忽略历史会话列表加载失败 */ });
    return () => {
      active = false;
      pollAbortRef.current?.abort();
      pollAbortRef.current = null;
    };
  }, []);

  const MAX_SAMPLE_BYTES = 10 * 1024 * 1024;
  const MAX_SAMPLE_COUNT = 20;

  const handleUploadFiles = async (files: FileList | null, disposition: 'OK' | 'NG') => {
    if (!files || files.length === 0) return;
    const remaining = MAX_SAMPLE_COUNT - uploadedSamples.length;
    if (remaining <= 0) {
      messageApi.warning(text(`最多上传 ${MAX_SAMPLE_COUNT} 张样本图像。`, `Maximum ${MAX_SAMPLE_COUNT} sample images allowed.`));
      return;
    }
    const next: UploadedSample[] = [];
    const skipped: string[] = [];
    for (let i = 0; i < Math.min(files.length, remaining); i += 1) {
      const file = files[i];
      if (!file.type.startsWith('image/')) {
        skipped.push(`${file.name} (${text('非图像文件', 'not an image')})`);
        continue;
      }
      if (file.size > MAX_SAMPLE_BYTES) {
        skipped.push(`${file.name} (>10MB)`);
        continue;
      }
      const base64 = await readFileAsBase64(file);
      next.push({
        sampleId: `${disposition.toLowerCase()}-${Date.now()}-${i}`,
        expectedDisposition: disposition,
        fileName: file.name,
        imageBase64: base64,
        defectTypes: disposition === 'NG' ? [text('外观/结构缺陷', 'Appearance/Structure Defect')] : undefined
      });
    }
    if (files.length > remaining) {
      messageApi.warning(text(`超出上限，仅导入前 ${remaining} 张样本。`, `Limit reached; imported first ${remaining} sample(s).`));
    }
    if (skipped.length > 0) {
      messageApi.warning(text(`已跳过无效文件：${skipped.join(', ')}`, `Skipped invalid files: ${skipped.join(', ')}`));
    }
    if (next.length > 0) {
      setUploadedSamples((prev) => [...prev, ...next]);
    }
  };

  const removeSample = (sampleId: string) => {
    setUploadedSamples((prev) => prev.filter((item) => item.sampleId !== sampleId));
  };

  const startSession = async () => {
    pollAbortRef.current?.abort();
    const controller = new AbortController();
    pollAbortRef.current = controller;
    setError(undefined);
    setRunning(true);
    try {
      let current = await apiJson<SolutionProposalSession>(ai.solutionSessions, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          requirement,
          datasetId: datasetId || null,
          cameraId: cameraId.trim() || 'virtual-1',
          maxCycleTimeMs,
          maxIterations,
          samples: uploadedSamples.length > 0 ? uploadedSamples : null
        }),
        signal: controller.signal,
        errorLabel: text('启动 AI 方案生成失败', 'Failed to start AI solution generation')
      });
      setSession(current);

      current = await pollUntilDone({
        initial: current,
        fetchStep: (signal) => apiJson<SolutionProposalSession>(ai.solutionSession(current.sessionId), {
          signal,
          errorLabel: text('查询方案进度失败', 'Failed to poll solution session')
        }),
        isTerminal: (s) => s.status !== 'Pending' && s.status !== 'Running',
        onProgress: setSession,
        intervalMs: 800,
        maxAttempts: 300,
        signal: controller.signal,
        timeoutMessage: text('方案生成轮询超时，请从历史会话列表查看进度。', 'Solution generation timed out; check the session history list.')
      });
      setSessions((prev) => [current, ...prev.filter((item) => item.sessionId !== current.sessionId)].slice(0, 20));
      if (current.status === 'Failed') {
        setError(current.error ?? text('方案生成失败', 'Solution generation failed'));
      }
    } catch (err) {
      if (err instanceof DOMException && err.name === 'AbortError') return;
      setError(err instanceof Error ? err.message : text('方案生成失败', 'Solution generation failed'));
    } finally {
      if (pollAbortRef.current === controller) {
        pollAbortRef.current = null;
      }
      setRunning(false);
    }
  };

  const loadIntoDesigner = async () => {
    if (!session?.recommendedWorkflow) return;
    const change = prepareWorkflowChange(text('载入 AI 自动生成检测方案', 'Load AI generated solution'), 'replace');
    const ok = await change.apply(session.recommendedWorkflow as WorkflowPayload);
    if (ok) {
      messageApi.success(text('已载入设计器，可继续微调或保存配方。', 'Loaded into designer.'));
      onApplied();
    }
  };

  const startShadow = async () => {
    if (!session) return;
    setRunning(true);
    try {
      await apiJson(ai.solutionSessionShadow(session.sessionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ stationId: stationId.trim() || 'station-1' }),
        errorLabel: text('启动影子运行失败', 'Failed to start shadow run')
      });
      const updated = await apiJson<SolutionProposalSession>(ai.solutionSession(session.sessionId));
      setSession(updated);
      messageApi.success(text('已推送至工位启动只读影子运行。', 'Shadow run started on station.'));
    } catch (err) {
      setError(err instanceof Error ? err.message : text('启动影子运行失败', 'Failed to start shadow run'));
    } finally {
      setRunning(false);
    }
  };

  const approveSolution = async () => {
    if (!session) return;
    setRunning(true);
    try {
      const res = await apiJson<SolutionApprovalResult>(ai.solutionSessionApprove(session.sessionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          jobId: targetJobId.trim() || null,
          createJobName: targetJobId.trim() ? null : `${text('AI方案-', 'AI-plan-')}${session.recommendedPlanId ?? 'auto'}`,
          acknowledgeUnaccepted: session.status === 'NeedsManualReview'
        }),
        errorLabel: text('人工批准失败', 'Approval failed')
      });
      setSession(res.session);
      messageApi.success(
        res.createdJobVersion
          ? text(`已批准并生成配方 ${res.jobId} v${res.createdJobVersion}（未自动发布）。`,
            `Approved and created recipe ${res.jobId} v${res.createdJobVersion}.`)
          : text('方案已批准。', 'Solution approved.')
      );
    } catch (err) {
      setError(err instanceof Error ? err.message : text('批准失败', 'Approval failed'));
    } finally {
      setRunning(false);
    }
  };

  const rollbackToRevision = async (rev: SolutionRevisionEntry) => {
    if (!session) return;
    setRunning(true);
    try {
      const updated = await apiJson<SolutionProposalSession>(ai.solutionSessionRollback(session.sessionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          revisionId: rev.revisionId,
          jobId: targetJobId.trim() || session.jobId || null,
          targetJobVersion: rev.createdJobVersion ?? null,
          rollbackPublishedJob: Boolean(rev.createdJobVersion)
        }),
        errorLabel: text('回滚失败', 'Rollback failed')
      });
      setSession(updated);
      messageApi.success(text(`已回滚至修订 ${rev.revisionId}。`, `Rolled back to ${rev.revisionId}.`));
    } catch (err) {
      setError(err instanceof Error ? err.message : text('回滚失败', 'Rollback failed'));
    } finally {
      setRunning(false);
    }
  };

  return <>
    {holder}
    <Row gutter={10}>
      <Col span={9}>
        <Card size="small" title={text('1. 检测需求与样本输入', '1. Requirement & OK/NG Samples')}>
          <Typography.Text strong>{text('客户/工程师需求', 'Inspection requirement')}</Typography.Text>
          <Input.TextArea
            rows={3}
            style={{ marginTop: 4 }}
            value={requirement}
            onChange={(e) => setRequirement(e.target.value)}
          />
          <Space style={{ marginTop: 8 }} wrap>
            <Input
              style={{ width: 140 }}
              value={cameraId}
              onChange={(e) => setCameraId(e.target.value)}
              placeholder={text('相机 ID', 'Camera ID')}
            />
            <InputNumber
              min={10}
              max={5000}
              value={maxCycleTimeMs}
              onChange={setMaxCycleTimeMs}
              addonAfter="ms"
              placeholder={text('节拍上限', 'Max cycle')}
            />
            <InputNumber
              min={1}
              max={6}
              value={maxIterations}
              onChange={(v) => setMaxIterations(v ?? 3)}
              addonBefore={text('最大迭代', 'Max iter')}
            />
          </Space>

          <Divider style={{ margin: '10px 0' }} />
          <Typography.Text strong>{text('关联已有数据集或上传 OK/NG 图像', 'Select dataset or upload OK/NG images')}</Typography.Text>
          <Select
            allowClear
            style={{ width: '100%', marginTop: 6 }}
            value={datasetId}
            onChange={setDatasetId}
            placeholder={text('选择已标注数据集（可选）', 'Select labelled dataset (optional)')}
            options={datasets.map((d) => ({ value: d.id, label: `${d.name}${d.itemCount ? ` (${d.itemCount})` : ''}` }))}
          />
          <Space style={{ marginTop: 8 }} wrap>
            <label>
              <input
                type="file"
                accept="image/*"
                multiple
                style={{ display: 'none' }}
                onChange={(e) => void handleUploadFiles(e.target.files, 'OK')}
              />
              <Button size="small" onClick={(e) => (e.currentTarget.previousElementSibling as HTMLInputElement)?.click()}>
                {text('上传合格样本 (OK)', 'Upload OK samples')}
              </Button>
            </label>
            <label>
              <input
                type="file"
                accept="image/*"
                multiple
                style={{ display: 'none' }}
                onChange={(e) => void handleUploadFiles(e.target.files, 'NG')}
              />
              <Button size="small" danger onClick={(e) => (e.currentTarget.previousElementSibling as HTMLInputElement)?.click()}>
                {text('上传缺陷样本 (NG)', 'Upload NG samples')}
              </Button>
            </label>
            {uploadedSamples.length > 0 && (
              <Button size="small" type="link" onClick={() => setUploadedSamples([])}>
                {text(`清空(${uploadedSamples.length})`, `Clear (${uploadedSamples.length})`)}
              </Button>
            )}
          </Space>
          {uploadedSamples.length > 0 && (
            <div style={{ marginTop: 6 }}>
              <div>
                <Tag color="green">OK: {uploadedSamples.filter((s) => s.expectedDisposition === 'OK').length}</Tag>
                <Tag color="red">NG: {uploadedSamples.filter((s) => s.expectedDisposition === 'NG').length}</Tag>
              </div>
              <div className="ai-sample-grid">
                {uploadedSamples.map((sample) => (
                  <div key={sample.sampleId} className="ai-sample-item">
                    <img src={sample.imageBase64} alt={sample.fileName} className="ai-sample-thumb" />
                    <div className="ai-sample-meta">
                      <Tag color={sample.expectedDisposition === 'OK' ? 'green' : 'red'} style={{ marginInlineEnd: 0 }}>
                        {sample.expectedDisposition}
                      </Tag>
                      <Button size="small" type="text" danger onClick={() => removeSample(sample.sampleId)}>
                        ×
                      </Button>
                    </div>
                    <span className="ai-sample-name" title={sample.fileName}>{sample.fileName}</span>
                  </div>
                ))}
              </div>
            </div>
          )}

          {sessions.length > 0 && (
            <Select
              style={{ width: '100%', marginTop: 10 }}
              value={session?.sessionId}
              placeholder={text('恢复历史方案会话', 'Resume recent solution session')}
              onChange={(id) => {
                const found = sessions.find((s) => s.sessionId === id);
                if (found) setSession(found);
              }}
              options={sessions.map((s) => ({
                value: s.sessionId,
                label: `${s.sessionId.slice(0, 16)} · ${s.status} (${s.progressPercent}%)`
              }))}
            />
          )}

          <div style={{ marginTop: 12 }}>
            <Button type="primary" block loading={running} onClick={() => void startSession()}>
              {text('自动生成并验证检测方案', 'Generate & validate solution')}
            </Button>
          </div>
          {error && <Alert type="error" showIcon style={{ marginTop: 8 }} title={error} />}
        </Card>
      </Col>

      <Col span={15}>
        <Card
          size="small"
          title={text('2. 自动分析、真实图像迭代验证与审批回滚', '2. Analysis, Validation & Approval/Rollback')}
          extra={session && <Tag color={statusTagColor(session.status)}>{session.status} · {session.currentStage}</Tag>}
        >
          {!session && <Empty description={text('输入需求并上传样本后启动方案生成', 'Start a session to generate and validate a solution')} />}
          {session && <>
            {session.status === 'Running' && <Progress percent={session.progressPercent} status="active" />}
            {session.summary && <Alert type={session.status === 'NeedsManualReview' ? 'warning' : 'info'} showIcon style={{ marginBottom: 8 }} title={session.summary} />}
            {session.evidenceIssues && session.evidenceIssues.length > 0 && (
              <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={session.evidenceIssues.join('；')} />
            )}

            {session.parsedRequirement && (
              <Card size="small" type="inner" title={text('识别检测目标与算法推荐', 'Targets & Algorithm Recommendations')} style={{ marginBottom: 8 }}>
                <Space wrap style={{ marginBottom: 6 }}>
                  {session.parsedRequirement.targets.map((t) => (
                    <Tag key={t.targetId} color={t.requires3D ? 'purple' : 'blue'}>
                      {t.name} ({t.category})
                    </Tag>
                  ))}
                </Space>
                <Table
                  size="small"
                  pagination={false}
                  rowKey="targetId"
                  dataSource={session.algorithmRecommendations}
                  columns={[
                    { title: text('检测目标', 'Target'), dataIndex: 'targetName', width: 150 },
                    { title: text('定位', 'Loc'), dataIndex: 'localizationAlgorithm', width: 110 },
                    {
                      title: text('推荐算法', 'Algorithms'),
                      dataIndex: 'detectionAlgorithms',
                      render: (arr: string[]) => arr.map((a) => <Tag key={a}>{a}</Tag>)
                    },
                    { title: text('推荐依据', 'Rationale'), dataIndex: 'rationale' }
                  ]}
                />
              </Card>
            )}

            {session.imageQuality && (
              <Card size="small" type="inner" title={text('图像质量分析', 'Image Quality Analysis')} style={{ marginBottom: 8 }}>
                <Descriptions size="small" column={4} bordered>
                  <Descriptions.Item label={text('等级', 'Grade')}>{session.imageQuality.qualityGrade}</Descriptions.Item>
                  <Descriptions.Item label={text('平均亮度', 'Brightness')}>{session.imageQuality.averageBrightness}</Descriptions.Item>
                  <Descriptions.Item label={text('对比度', 'Contrast')}>{session.imageQuality.averageContrast}</Descriptions.Item>
                  <Descriptions.Item label={text('清晰度', 'Sharpness')}>{session.imageQuality.averageSharpness}</Descriptions.Item>
                </Descriptions>
                {session.imageQuality.preprocessingRecommendations.length > 0 && (
                  <ul className="ai-findings" style={{ marginTop: 6 }}>
                    {session.imageQuality.preprocessingRecommendations.map((r) => <li key={r}>{r}</li>)}
                  </ul>
                )}
              </Card>
            )}

            {session.iterations.length > 0 && (
              <Card size="small" type="inner" title={text('自动参数搜索、迭代验证与最终盲测', 'Parameter Search, Validation & Final Blind Test')} style={{ marginBottom: 8 }}>
                <Table<SolutionIterationRecord>
                  size="small"
                  pagination={false}
                  rowKey="iterationIndex"
                  dataSource={session.iterations}
                  columns={[
                    { title: text('轮次', 'Iter'), dataIndex: 'iterationIndex', width: 55 },
                    {
                      title: text('迭代验证准确率', 'Validation Acc'),
                      dataIndex: 'holdoutAccuracy',
                      width: 110,
                      render: (v?: number | null) => (v == null ? '-' : `${(v * 100).toFixed(1)}%`)
                    },
                    {
                      title: text('最终盲测准确率', 'Final Blind Acc'),
                      dataIndex: 'finalAcceptanceMetrics',
                      width: 125,
                      render: (m?: SolutionSetMetrics | null) =>
                        m?.judgedAccuracy == null
                          ? '-'
                          : `${(m.judgedAccuracy * 100).toFixed(1)}%`
                    },
                    { title: 'FN / FP', width: 80, render: (_, r) => `${r.falseNegatives} / ${r.falsePositives}` },
                    {
                      title: text('P99节拍', 'P99'),
                      dataIndex: 'p99CycleTimeMs',
                      width: 85,
                      render: (v?: number | null) => (v == null ? '-' : `${v.toFixed(1)}ms`)
                    },
                    {
                      title: text('验收', 'Pass'),
                      dataIndex: 'accepted',
                      width: 70,
                      render: (ok: boolean) => <Tag color={ok ? 'green' : 'red'}>{ok ? text('通过', 'Pass') : text('未达标', 'Below target')}</Tag>
                    },
                    { title: text('失败分析与调整', 'Failure Analysis'), dataIndex: 'failureSummary' }
                  ]}
                />
              </Card>
            )}

            {session.recommendedWorkflow && (
              <Card size="small" type="inner" title={text('影子运行与人工批准', 'Shadow Run & Human Approval')} style={{ marginBottom: 8 }}>
                <Space wrap>
                  <Button onClick={() => void loadIntoDesigner()}>{text('载入设计器', 'Load into designer')}</Button>
                  <Input
                    style={{ width: 120 }}
                    value={stationId}
                    onChange={(e) => setStationId(e.target.value)}
                    placeholder="station-1"
                  />
                  <Button loading={running} onClick={() => void startShadow()}>
                    {text('启动影子运行', 'Start shadow run')}
                  </Button>
                  <Input
                    style={{ width: 150 }}
                    value={targetJobId}
                    onChange={(e) => setTargetJobId(e.target.value)}
                    placeholder={text('目标配方ID(可选)', 'Target Job ID')}
                  />
                  <Button type="primary" loading={running} onClick={() => void approveSolution()}>
                    {text('人工批准并生成配方版本', 'Approve & save recipe')}
                  </Button>
                  {onPlanCreated && <Button loading={running} onClick={() => {
                    void (async () => {
                      setRunning(true);
                      setError(undefined);
                      try {
                        const created = await apiJson<AiModificationPlan>(ai.planFromSolution(session.sessionId), {
                          method: 'POST',
                          body: JSON.stringify({
                            currentWorkflow,
                            jobId: targetJobId.trim() || undefined
                          }),
                          errorLabel: text('生成修改计划失败', 'Failed to create modification plan')
                        });
                        onPlanCreated(created);
                      } catch (err) {
                        setError(err instanceof Error ? err.message : text('生成修改计划失败', 'Failed to create modification plan'));
                      } finally {
                        setRunning(false);
                      }
                    })();
                  }}>
                    {text('生成修改计划（安全审查）', 'Create safety plan')}
                  </Button>}
                </Space>
              </Card>
            )}

            {session.revisions.length > 0 && (
              <Card size="small" type="inner" title={text('完整修改记录与一键回滚', 'Revision History & One-Click Rollback')}>
                <Timeline
                  items={session.revisions.map((rev) => ({
                    color: rev.action === 'RolledBack' ? 'purple' : rev.action === 'Approved' ? 'green' : 'blue',
                    children: (
                      <div>
                        <Space>
                          <Tag>{rev.action}</Tag>
                          <Typography.Text strong>{rev.summary}</Typography.Text>
                          <Typography.Text type="secondary">{rev.actor} · {new Date(rev.timestamp).toLocaleTimeString()}</Typography.Text>
                          {rev.workflowSnapshot && (
                            <Button size="small" onClick={() => void rollbackToRevision(rev)}>
                              {text('回滚到此版本', 'Rollback here')}
                            </Button>
                          )}
                        </Space>
                        {rev.parameterDiffs.length > 0 && (
                          <div style={{ fontSize: 12, color: 'var(--vs-text-3)', marginTop: 2 }}>
                            {rev.parameterDiffs.map((d) => `${d.nodeId}.${d.parameterName}: ${d.oldValue ?? '-'} → ${d.newValue ?? '-'}`).join(' | ')}
                          </div>
                        )}
                      </div>
                    )
                  }))}
                />
              </Card>
            )}
          </>}
        </Card>
      </Col>
    </Row>
  </>;
}
