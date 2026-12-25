import { useCallback, useEffect, useState } from 'react';
import {
  Alert, Button, Card, Col, Descriptions, Input, Modal, Row, Select, Space, Table, Tag, Typography, message
} from 'antd';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type TemplateSummary = {
  id: string;
  name: string;
  description: string;
  category: string;
  latestVersion: number;
  updatedAt: string;
  createdBy: string;
};

type TemplateVersionDetail = {
  templateId: string;
  version: number;
  templateHash: string;
  note: string;
  createdAt: string;
  parametersSchema: { name: string; type: string; required: boolean; bindingTarget?: string | null }[];
  deviceSlots: { slotId: string; deviceKind: string; defaultDeviceId?: string | null; required: boolean }[];
};

type TemplateDetail = {
  summary: TemplateSummary;
  versions: TemplateVersionDetail[];
};

type PreflightResult = {
  templateId: string;
  version: number;
  passed: boolean;
  checks: { name: string; passed: boolean; blocking: boolean; detail: string }[];
};

type SnapshotInfo = {
  snapshotId: string;
  jobId: string;
  templateId?: string | null;
  templateVersion?: number | null;
  stationId: string;
  note: string;
  createdAt: string;
};

type DiffResult = {
  sourceLabel: string;
  targetLabel: string;
  nodeChanges: { nodeId: string; changeKind: string; nodeType?: string | null; detail: string }[];
  parameterChanges: string[];
  deviceSlotChanges: string[];
};

type TemplateRecommendationItem = {
  templateId: string;
  name: string;
  category: string;
  latestVersion: number;
  matchScore: number;
  matchedKeywords: string[];
  parameterAdaptations: string[];
  deviceSlotOverrides: string[];
  reason: string;
};

type ModuleRecommendationItem = {
  moduleId: string;
  name: string;
  latestVersion: number;
  matchScore: number;
  matchedKeywords: string[];
  parameterAdaptations: string[];
  inputPorts: string[];
  outputPorts: string[];
  reason: string;
};

type TemplateRecommendResponse = {
  requirement: string;
  preferredIndustry?: string | null;
  extractedKeywords: string[];
  templates: TemplateRecommendationItem[];
  modules: ModuleRecommendationItem[];
  adaptationChecklist: string[];
  summary: string;
  auditTraceId: string;
};

export default function EngineeringTemplatePanel() {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);

  const [templates, setTemplates] = useState<TemplateSummary[]>([]);
  const [selected, setSelected] = useState<TemplateDetail | null>(null);
  const [selectedVer, setSelectedVer] = useState<number>(1);
  const [preflight, setPreflight] = useState<PreflightResult | null>(null);
  const [diff, setDiff] = useState<DiffResult | null>(null);

  const [targetJobId, setTargetJobId] = useState('');
  const [stationId, setStationId] = useState('Station-1');
  const [paramJson, setParamJson] = useState('{}');
  const [overridesJson, setOverridesJson] = useState('[]');
  const [snapshots, setSnapshots] = useState<SnapshotInfo[]>([]);

  const [createOpen, setCreateOpen] = useState(false);
  const [newId, setNewId] = useState('');
  const [newName, setNewName] = useState('');
  const [newWorkflowJson, setNewWorkflowJson] = useState('{"id":"wf-1","name":"Template","nodes":[],"edges":[]}');

  const [aiRequirement, setAiRequirement] = useState('');
  const [aiLoading, setAiLoading] = useState(false);
  const [aiResult, setAiResult] = useState<TemplateRecommendResponse | null>(null);

  const loadList = useCallback(async () => {
    try {
      const list = await apiJson<TemplateSummary[]>('/api/templates');
      setTemplates(list);
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('加载模板失败', 'Failed to load templates'));
    }
  }, []);

  useEffect(() => {
    void loadList();
  }, [loadList]);

  const selectTemplate = async (id: string) => {
    try {
      const detail = await apiJson<TemplateDetail>(`/api/templates/${encodeURIComponent(id)}`);
      setSelected(detail);
      setSelectedVer(detail.summary.latestVersion);
      setPreflight(null);
      setDiff(null);
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('读取模板详情失败', 'Failed to load template detail'));
    }
  };

  const runPreflight = async () => {
    if (!selected) return;
    try {
      const ov = JSON.parse(overridesJson);
      const res = await apiJson<PreflightResult>(
        `/api/templates/${encodeURIComponent(selected.summary.id)}/versions/${selectedVer}/preflight`,
        { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(ov) }
      );
      setPreflight(res);
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('预检查失败', 'Preflight failed'));
    }
  };

  const runInstantiate = async () => {
    if (!selected || !targetJobId.trim()) {
      message.warning(text('请填写目标工单 ID', 'Target Job ID is required'));
      return;
    }
    try {
      const parameters = JSON.parse(paramJson);
      const deviceOverrides = JSON.parse(overridesJson);
      const res = await apiJson<{ jobId: string; jobVersion: number; snapshotId: string }>(
        `/api/templates/${encodeURIComponent(selected.summary.id)}/versions/${selectedVer}/instantiate`,
        {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            targetJobId: targetJobId.trim(),
            stationId: stationId.trim() || 'Station-1',
            parameters,
            deviceOverrides
          })
        }
      );
      message.success(text(`一键复制成功：${res.jobId} v${res.jobVersion}`, `Instantiated ${res.jobId} v${res.jobVersion}`));
      await loadSnapshots(res.jobId);
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('一键复制失败', 'Instantiate failed'));
    }
  };

  const loadSnapshots = async (jobId: string) => {
    if (!jobId.trim()) return;
    try {
      const list = await apiJson<SnapshotInfo[]>(`/api/templates/projects/${encodeURIComponent(jobId.trim())}/snapshots`);
      setSnapshots(list);
    } catch {
      setSnapshots([]);
    }
  };

  const handleRollback = async (jobId: string, snapshotId: string) => {
    try {
      await apiJson(`/api/templates/projects/${encodeURIComponent(jobId)}/rollback/${encodeURIComponent(snapshotId)}`, {
        method: 'POST'
      });
      message.success(text('工程已回滚到指定快照', 'Project rolled back'));
      await loadSnapshots(jobId);
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('回滚失败', 'Rollback failed'));
    }
  };

  const runVersionDiff = async () => {
    if (!selected || selected.versions.length < 2) return;
    const v1 = selected.versions[1].version;
    const v2 = selected.versions[0].version;
    try {
      const res = await apiJson<DiffResult>(
        `/api/templates/${encodeURIComponent(selected.summary.id)}/diff?fromVersion=${v1}&toVersion=${v2}`
      );
      setDiff(res);
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('对比失败', 'Diff failed'));
    }
  };

  const handleCreateTemplate = async () => {
    try {
      const workflow = JSON.parse(newWorkflowJson);
      await apiJson('/api/templates', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ id: newId.trim(), name: newName.trim(), workflow })
      });
      message.success(text('工程模板已创建', 'Engineering template created'));
      setCreateOpen(false);
      await loadList();
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('创建失败', 'Create failed'));
    }
  };

  const runAiRecommend = async () => {
    const requirement = aiRequirement.trim();
    if (!requirement) {
      message.warning(text('请输入需求描述', 'Please enter a requirement'));
      return;
    }
    setAiLoading(true);
    try {
      const res = await apiJson<TemplateRecommendResponse>(ai.templatesRecommend, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          requirement,
          maxResults: 5,
          useAiNarrative: false
        }),
        errorLabel: text('AI 推荐失败', 'AI recommendation failed')
      });
      setAiResult(res);
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('AI 推荐失败', 'AI recommendation failed'));
    } finally {
      setAiLoading(false);
    }
  };

  const activeVerDetail = selected?.versions.find((v) => v.version === selectedVer);

  return (
    <div style={{ padding: 16 }}>
      <Space style={{ marginBottom: 12, justifyContent: 'space-between', width: '100%' }}>
        <Typography.Title level={4} style={{ margin: 0 }}>
          {text('工程模板与工站复制', 'Engineering Templates & Rollout')}
        </Typography.Title>
        <Space>
          <Button onClick={() => void loadList()}>{text('刷新', 'Refresh')}</Button>
          <Button type="primary" onClick={() => setCreateOpen(true)}>{text('新建模板', 'New Template')}</Button>
        </Space>
      </Space>

      <Card size="small" style={{ marginBottom: 12 }} title={text('AI 推荐模板 / 子流程（只读）', 'AI Recommend Templates / Sub-flows (Read-only)')}>
        <Space direction="vertical" style={{ width: '100%' }} size="small">
          <Space.Compact style={{ width: '100%' }}>
            <Input
              data-testid="ai-template-recommend-input"
              value={aiRequirement}
              onChange={(e) => setAiRequirement(e.target.value)}
              onPressEnter={() => void runAiRecommend()}
              placeholder={text('描述检测需求，例如：锂电电芯尺寸测量与二维码识别', 'Describe inspection requirements, e.g. battery metrology & QR OCR')}
            />
            <Button
              type="primary"
              ghost
              data-testid="ai-template-recommend-btn"
              loading={aiLoading}
              onClick={() => void runAiRecommend()}
            >
              {text('AI 推荐模板 / 子流程', 'AI Recommend Templates / Sub-flows')}
            </Button>
          </Space.Compact>

          {aiResult && (
            <div data-testid="ai-template-recommend-result">
              <Alert
                type="info"
                showIcon
                style={{ marginBottom: 8 }}
                title={aiResult.summary}
                description={
                  <Space wrap size={[4, 4]}>
                    {aiResult.extractedKeywords.map((kw) => <Tag key={kw} color="blue">{kw}</Tag>)}
                    <Typography.Text type="secondary">Trace: {aiResult.auditTraceId}</Typography.Text>
                  </Space>
                }
              />
              <Row gutter={12}>
                <Col span={12}>
                  <Typography.Text strong>{text('推荐工程模板', 'Recommended Templates')}</Typography.Text>
                  {aiResult.templates.length > 0 ? (
                    <Space direction="vertical" style={{ width: '100%', marginTop: 6 }} size="small">
                      {aiResult.templates.map((tpl) => (
                        <Card key={tpl.templateId} size="small" data-testid={`ai-template-item-${tpl.templateId}`}>
                          <Space wrap style={{ marginBottom: 4 }}>
                            <Typography.Text strong>{tpl.name}</Typography.Text>
                            <Tag>{tpl.templateId} · v{tpl.latestVersion}</Tag>
                            <Tag color="geekblue">{tpl.category}</Tag>
                            <Tag color="green">{text('匹配分', 'Score')}: {tpl.matchScore}</Tag>
                          </Space>
                          <div><Typography.Text type="secondary">{tpl.reason}</Typography.Text></div>
                          {tpl.parameterAdaptations.length > 0 && (
                            <div style={{ marginTop: 4 }}>
                              <Typography.Text type="secondary">{text('参数适配建议', 'Parameter adaptations')}: </Typography.Text>
                              {tpl.parameterAdaptations.map((p) => <Tag key={p} color="orange">{p}</Tag>)}
                            </div>
                          )}
                          {tpl.deviceSlotOverrides.length > 0 && (
                            <div style={{ marginTop: 4 }}>
                              <Typography.Text type="secondary">{text('设备槽位', 'Device slots')}: </Typography.Text>
                              {tpl.deviceSlotOverrides.map((d) => <Tag key={d}>{d}</Tag>)}
                            </div>
                          )}
                        </Card>
                      ))}
                    </Space>
                  ) : (
                    <div><Typography.Text type="secondary">{text('暂无匹配工程模板', 'No matching engineering templates')}</Typography.Text></div>
                  )}
                </Col>
                <Col span={12}>
                  <Typography.Text strong>{text('推荐可复用子流程模块', 'Recommended Reusable Modules')}</Typography.Text>
                  {aiResult.modules.length > 0 ? (
                    <Space direction="vertical" style={{ width: '100%', marginTop: 6 }} size="small">
                      {aiResult.modules.map((mod) => (
                        <Card key={mod.moduleId} size="small" data-testid={`ai-module-item-${mod.moduleId}`}>
                          <Space wrap style={{ marginBottom: 4 }}>
                            <Typography.Text strong>{mod.name}</Typography.Text>
                            <Tag>{mod.moduleId} · V{mod.latestVersion}</Tag>
                            <Tag color="green">{text('匹配分', 'Score')}: {mod.matchScore}</Tag>
                          </Space>
                          <div><Typography.Text type="secondary">{mod.reason}</Typography.Text></div>
                          <div style={{ marginTop: 4 }}>
                            <Typography.Text type="secondary">{text('输入端口', 'Inputs')}: </Typography.Text>
                            {mod.inputPorts.length > 0 ? mod.inputPorts.map((p) => <Tag key={p} color="cyan">{p}</Tag>) : '—'}
                            <Typography.Text type="secondary" style={{ marginLeft: 8 }}>{text('输出端口', 'Outputs')}: </Typography.Text>
                            {mod.outputPorts.length > 0 ? mod.outputPorts.map((p) => <Tag key={p} color="purple">{p}</Tag>) : '—'}
                          </div>
                        </Card>
                      ))}
                    </Space>
                  ) : (
                    <div><Typography.Text type="secondary">{text('暂无匹配子流程模块', 'No matching sub-flow modules')}</Typography.Text></div>
                  )}
                </Col>
              </Row>
            </div>
          )}
        </Space>
      </Card>

      <Row gutter={12}>
        <Col span={8}>
          <Card size="small" title={text('模板列表', 'Templates')}>
            <Table
              size="small"
              rowKey="id"
              dataSource={templates}
              pagination={{ pageSize: 8 }}
              onRow={(record) => ({ onClick: () => void selectTemplate(record.id) })}
              columns={[
                { title: text('名称', 'Name'), dataIndex: 'name' },
                { title: text('版本', 'Ver'), dataIndex: 'latestVersion', width: 70, render: (v: number) => `v${v}` },
                { title: text('分类', 'Category'), dataIndex: 'category', width: 90 }
              ]}
            />
          </Card>
        </Col>

        <Col span={16}>
          {selected ? (
            <Space direction="vertical" style={{ width: '100%' }} size="middle">
              <Card
                size="small"
                title={`${selected.summary.name} (${selected.summary.id})`}
                extra={
                  <Space>
                    <Select
                      size="small"
                      value={selectedVer}
                      onChange={setSelectedVer}
                      options={selected.versions.map((v) => ({ value: v.version, label: `v${v.version}` }))}
                    />
                    <Button size="small" onClick={() => void runPreflight()}>{text('环境预检查', 'Preflight')}</Button>
                    {selected.versions.length >= 2 && (
                      <Button size="small" onClick={() => void runVersionDiff()}>{text('版本对比', 'Diff Latest')}</Button>
                    )}
                  </Space>
                }
              >
                <Descriptions size="small" column={2} bordered>
                  <Descriptions.Item label={text('模板哈希', 'Template Hash')}>
                    <Typography.Text code>{activeVerDetail?.templateHash.slice(0, 16) ?? '-'}</Typography.Text>
                  </Descriptions.Item>
                  <Descriptions.Item label={text('参数 / 设备槽位', 'Params / Slots')}>
                    {`${activeVerDetail?.parametersSchema.length ?? 0} / ${activeVerDetail?.deviceSlots.length ?? 0}`}
                  </Descriptions.Item>
                </Descriptions>
              </Card>

              {preflight && (
                <Alert
                  type={preflight.passed ? 'success' : 'error'}
                  showIcon
                  title={preflight.passed ? text('环境预检查通过', 'Environment Preflight Passed') : text('环境预检查未通过', 'Environment Preflight Failed')}
                  description={preflight.checks.map((c) => (
                    <div key={c.name}>
                      <Tag color={c.passed ? 'green' : 'red'}>{c.name}</Tag> {c.detail}
                    </div>
                  ))}
                />
              )}

              {diff && (
                <Card size="small" title={`${text('变更对比', 'Diff')}: ${diff.sourceLabel} -> ${diff.targetLabel}`}>
                  {diff.nodeChanges.map((n) => (
                    <div key={n.nodeId}><Tag>{n.changeKind}</Tag> {n.detail}</div>
                  ))}
                  {diff.parameterChanges.map((p, i) => <div key={`p-${i}`}>· {p}</div>)}
                  {diff.deviceSlotChanges.map((s, i) => <div key={`s-${i}`}>· {s}</div>)}
                </Card>
              )}

              <Card size="small" title={text('一键复制与设备差异配置', 'One-Click Instantiate & Device Overrides')}>
                <Space direction="vertical" style={{ width: '100%' }}>
                  <Space>
                    <Input placeholder={text('目标工单 ID', 'Target Job ID')} value={targetJobId} onChange={(e) => setTargetJobId(e.target.value)} />
                    <Input placeholder={text('工位 ID', 'Station ID')} value={stationId} onChange={(e) => setStationId(e.target.value)} />
                    <Button type="primary" onClick={() => void runInstantiate()}>{text('一键复制', 'Instantiate')}</Button>
                    <Button onClick={() => void loadSnapshots(targetJobId)}>{text('查看快照', 'Snapshots')}</Button>
                  </Space>
                  <Row gutter={8}>
                    <Col span={12}>
                      <Typography.Text type="secondary">{text('参数覆盖 (JSON)', 'Parameter Values (JSON)')}</Typography.Text>
                      <Input.TextArea rows={4} value={paramJson} onChange={(e) => setParamJson(e.target.value)} />
                    </Col>
                    <Col span={12}>
                      <Typography.Text type="secondary">{text('设备差异配置 (JSON)', 'Device Overrides (JSON)')}</Typography.Text>
                      <Input.TextArea rows={4} value={overridesJson} onChange={(e) => setOverridesJson(e.target.value)} />
                    </Col>
                  </Row>
                </Space>
              </Card>

              {snapshots.length > 0 && (
                <Card size="small" title={text('工程回滚快照', 'Project Rollback Snapshots')}>
                  <Table
                    size="small"
                    rowKey="snapshotId"
                    pagination={{ pageSize: 5 }}
                    dataSource={snapshots}
                    columns={[
                      { title: text('快照 ID', 'Snapshot'), dataIndex: 'snapshotId' },
                      { title: text('工位', 'Station'), dataIndex: 'stationId' },
                      { title: text('说明', 'Note'), dataIndex: 'note', ellipsis: true },
                      {
                        title: text('操作', 'Action'),
                        render: (_, rec) => (
                          <Button size="small" danger onClick={() => void handleRollback(rec.jobId, rec.snapshotId)}>
                            {text('回滚到此快照', 'Rollback')}
                          </Button>
                        )
                      }
                    ]}
                  />
                </Card>
              )}
            </Space>
          ) : (
            <Card size="small"><Typography.Text type="secondary">{text('请选择左侧模板', 'Select a template from the left')}</Typography.Text></Card>
          )}
        </Col>
      </Row>

      <Modal
        open={createOpen}
        title={text('新建工程模板', 'Create Engineering Template')}
        onCancel={() => setCreateOpen(false)}
        onOk={() => void handleCreateTemplate()}
      >
        <Space direction="vertical" style={{ width: '100%' }}>
          <Input placeholder={text('模板 ID', 'Template ID')} value={newId} onChange={(e) => setNewId(e.target.value)} />
          <Input placeholder={text('模板名称', 'Template Name')} value={newName} onChange={(e) => setNewName(e.target.value)} />
          <Input.TextArea rows={6} value={newWorkflowJson} onChange={(e) => setNewWorkflowJson(e.target.value)} />
        </Space>
      </Modal>
    </div>
  );
}
