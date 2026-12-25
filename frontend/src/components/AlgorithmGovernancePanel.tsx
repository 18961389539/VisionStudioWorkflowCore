import { useCallback, useEffect, useState } from 'react';
import {
  Alert, Button, Card, Checkbox, Descriptions, Input, InputNumber, Modal, Select, Space, Table, Tabs, Tag, message
} from 'antd';
import { apiJson, apiText } from '../services/apiClient';
import { ai, defectGovernance, metrology, metrologyThreeD, modelGovernance, ocrTemplates } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type DefectThresholdVersion = {
  id: string;
  recipeId: string;
  nodeId?: string | null;
  version: number;
  thresholdJson: string;
  author: string;
  note?: string | null;
  createdAt: string;
  isActive: boolean;
};

type DefectThresholdAudit = {
  id: string;
  versionId: string;
  action: string;
  beforeJson?: string | null;
  afterJson?: string | null;
  actor: string;
  timestamp: string;
};

type DefectReviewItem = {
  id: string;
  sampleRef: string;
  imagePath?: string | null;
  datasetName?: string | null;
  confidence: number;
  predictedLabel: string;
  reviewStatus: 'Pending' | 'ConfirmedDefect' | 'FalsePositive';
  reviewer?: string | null;
  reviewedAt?: string | null;
  fedBackToDataset: boolean;
  note?: string | null;
  createdAt: string;
};

type OcrTemplateVersion = {
  id: string;
  templateName: string;
  version: number;
  expectedText?: string | null;
  charset?: string | null;
  regexPattern?: string | null;
  positionalPattern?: string | null;
  expectedPositionsJson: string;
  minCharConfidence: number;
  isActive: boolean;
  author: string;
  createdAt: string;
};

type OnnxModelVersion = {
  id: string;
  packageId: string;
  modelName: string;
  version: string;
  expectedSha256: string;
  actualSha256?: string | null;
  isActive: boolean;
  isTampered: boolean;
  author: string;
  note?: string | null;
  createdAt: string;
};

type OnnxShadowComparison = {
  id: string;
  primaryModelId: string;
  shadowModelId: string;
  sampleRef: string;
  primaryLabel: string;
  shadowLabel: string;
  primaryConfidence: number;
  shadowConfidence: number;
  agreed: boolean;
  primaryLatencyMs: number;
  shadowLatencyMs: number;
  createdAt: string;
};

type MetrologyStudyItem = {
  id: string;
  name: string;
  studyType: string;
  qualityGrade: string;
  sampleCount: number;
};

type ThreeDReportSummary = {
  studyId: string;
  name: string;
  qualityGrade: string;
  sampleCount: number;
  mean: number;
  standardDeviation: number;
  maxDeviation: number;
  rmsDeviation: number;
  passRate: number;
};

type ThreeDHeatmapSummary = {
  colorScale: string;
  minRange: number;
  maxRange: number;
  tolerance: number;
  totalPointCount: number;
  sampledPointCount: number;
};

type DefectReviewPriorityItem = {
  reviewId: string;
  sampleRef: string;
  imagePath?: string | null;
  datasetName?: string | null;
  confidence: number;
  predictedLabel: string;
  priorityScore: number;
  priorityReason: string;
  createdAt: string;
};

type DefectReviewClusterSummary = {
  datasetName: string;
  predictedLabel: string;
  pendingCount: number;
  borderlineCount: number;
  averageConfidence: number;
  maxPriorityScore: number;
};

type DefectReviewPrioritizeResponse = {
  evaluationId: string;
  totalPendingCount: number;
  items: DefectReviewPriorityItem[];
  clusters: DefectReviewClusterSummary[];
  clusterSummary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

type ModelShadowEvaluateResponse = {
  evaluationId: string;
  primaryModelId: string;
  shadowModelId: string;
  primaryModelName?: string | null;
  primaryModelVersion?: string | null;
  shadowModelName?: string | null;
  shadowModelVersion?: string | null;
  shadowIsTampered: boolean;
  sampleCount: number;
  agreedCount: number;
  disagreedCount: number;
  agreementRate: number;
  meanConfidenceDelta: number;
  meanAbsoluteConfidenceDelta: number;
  primaryMeanLatencyMs: number;
  shadowMeanLatencyMs: number;
  meanLatencyDeltaMs: number;
  primaryP95LatencyMs: number;
  shadowP95LatencyMs: number;
  p95LatencyDeltaMs: number;
  riskLevel: string;
  recommendedAction: string;
  riskReasons: string[];
  report: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

type OcrRuleSuggestResponse = {
  suggestedRegex: string;
  suggestedPositionalPattern?: string | null;
  suggestedCharset: string;
  suggestedMinCharConfidence: number;
  sampleMatchRate: number;
  explanation: string;
  auditTraceId: string;
};

type Props = {
  open: boolean;
  onClose: () => void;
};

export default function AlgorithmGovernancePanel({ open, onClose }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();

  const [thresholds, setThresholds] = useState<DefectThresholdVersion[]>([]);
  const [audits, setAudits] = useState<DefectThresholdAudit[]>([]);
  const [reviews, setReviews] = useState<DefectReviewItem[]>([]);
  const [ocrList, setOcrList] = useState<OcrTemplateVersion[]>([]);
  const [modelVersions, setModelVersions] = useState<OnnxModelVersion[]>([]);
  const [shadowComparisons, setShadowComparisons] = useState<OnnxShadowComparison[]>([]);
  const [studies, setStudies] = useState<MetrologyStudyItem[]>([]);
  const [loading, setLoading] = useState(false);

  // Defect threshold form
  const [recipeId, setRecipeId] = useState('default-recipe');
  const [nodeId, setNodeId] = useState('');
  const [thresholdJson, setThresholdJson] = useState('{"minArea":12,"scoreThreshold":0.55}');
  const [thresholdNote, setThresholdNote] = useState('');
  const [activateNewThreshold, setActivateNewThreshold] = useState(true);

  // Defect review filter/options
  const [reviewFilter, setReviewFilter] = useState<string>('ALL');
  const [feedBackToDataset, setFeedBackToDataset] = useState(true);

  // OCR template form
  const [templateName, setTemplateName] = useState('lot-code');
  const [expectedText, setExpectedText] = useState('');
  const [charset, setCharset] = useState('ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-');
  const [regexPattern, setRegexPattern] = useState('');
  const [positionalPattern, setPositionalPattern] = useState('');
  const [minCharConfidence, setMinCharConfidence] = useState<number>(0.65);

  // 3D report state
  const [selectedStudyId, setSelectedStudyId] = useState<string>();
  const [threeDReport, setThreeDReport] = useState<ThreeDReportSummary | null>(null);
  const [threeDHeatmap, setThreeDHeatmap] = useState<ThreeDHeatmapSummary | null>(null);
  const [threeDMarkdown, setThreeDMarkdown] = useState<string>('');

  // AI governance assistive views (strictly read-only)
  const [defectAiLoading, setDefectAiLoading] = useState(false);
  const [defectPrioritizeResult, setDefectPrioritizeResult] = useState<DefectReviewPrioritizeResponse | null>(null);
  const [primaryModelId, setPrimaryModelId] = useState<string>();
  const [shadowModelId, setShadowModelId] = useState<string>();
  const [shadowAiLoading, setShadowAiLoading] = useState(false);
  const [shadowEvalResult, setShadowEvalResult] = useState<ModelShadowEvaluateResponse | null>(null);
  const [ocrSamplesInput, setOcrSamplesInput] = useState('');
  const [ocrAiLoading, setOcrAiLoading] = useState(false);
  const [ocrSuggestResult, setOcrSuggestResult] = useState<OcrRuleSuggestResponse | null>(null);

  const loadAll = useCallback(async () => {
    setLoading(true);
    try {
      const [t, a, r, o, m, s, st] = await Promise.all([
        apiJson<DefectThresholdVersion[]>(defectGovernance.thresholds()).catch(() => []),
        apiJson<DefectThresholdAudit[]>(defectGovernance.audits('limit=50')).catch(() => []),
        apiJson<DefectReviewItem[]>(defectGovernance.reviews(reviewFilter !== 'ALL' ? `status=${reviewFilter}` : undefined)).catch(() => []),
        apiJson<OcrTemplateVersion[]>(ocrTemplates.list()).catch(() => []),
        apiJson<OnnxModelVersion[]>(modelGovernance.versions()).catch(() => []),
        apiJson<OnnxShadowComparison[]>(modelGovernance.shadowComparisons('limit=50')).catch(() => []),
        apiJson<MetrologyStudyItem[]>(metrology.studies).catch(() => [])
      ]);
      setThresholds(t);
      setAudits(a);
      setReviews(r);
      setOcrList(o);
      setModelVersions(m);
      setShadowComparisons(s);
      setStudies(st);
      if (!selectedStudyId && st.length > 0) setSelectedStudyId(st[0].id);
      if (m.length > 0) {
        const defaultPrimary = m.find((x) => x.isActive)?.id ?? m[0].id;
        const defaultShadow = m.find((x) => x.id !== defaultPrimary)?.id ?? m[0].id;
        setPrimaryModelId((prev) => prev ?? defaultPrimary);
        setShadowModelId((prev) => prev ?? defaultShadow);
      }
    } finally {
      setLoading(false);
    }
  }, [reviewFilter, selectedStudyId]);

  useEffect(() => {
    if (open) void loadAll();
  }, [open, loadAll]);

  const handleCreateThreshold = async () => {
    try {
      await apiJson(defectGovernance.thresholds(), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          recipeId,
          nodeId: nodeId || null,
          thresholdJson,
          note: thresholdNote || null,
          activate: activateNewThreshold
        })
      });
      void messageApi.success(text('已创建缺陷阈值版本', 'Defect threshold version created'));
      void loadAll();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    }
  };

  const handleActivateThreshold = async (id: string) => {
    try {
      await apiJson(defectGovernance.activateThreshold(id), { method: 'POST' });
      void messageApi.success(text('已激活缺陷阈值版本', 'Defect threshold version activated'));
      void loadAll();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    }
  };

  const handleDecideReview = async (id: string, decision: 'ConfirmedDefect' | 'FalsePositive') => {
    try {
      await apiJson(defectGovernance.decideReview(id), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ decision, feedBackToDataset })
      });
      void messageApi.success(text('已完成复核判定', 'Review decision saved'));
      void loadAll();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    }
  };

  const handleCreateOcrTemplate = async () => {
    try {
      await apiJson(ocrTemplates.create, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          templateName,
          expectedText: expectedText || null,
          charset: charset || null,
          regexPattern: regexPattern || null,
          positionalPattern: positionalPattern || null,
          minCharConfidence,
          activate: true
        })
      });
      void messageApi.success(text('已创建并激活 OCR 模板版本', 'OCR template version created and activated'));
      void loadAll();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    }
  };

  const handleActivateOcr = async (id: string) => {
    try {
      await apiJson(ocrTemplates.activate(id), { method: 'POST' });
      void messageApi.success(text('已激活 OCR 模板', 'OCR template activated'));
      void loadAll();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    }
  };

  const handleVerifySha = async (id: string) => {
    try {
      const res = await apiJson<{ verified: boolean; isTampered: boolean; details: string }>(modelGovernance.verifySha256(id));
      if (res.verified) void messageApi.success(text('SHA256 校验通过', 'SHA256 verified'));
      else if (res.isTampered) void messageApi.error(text('检测到模型篡改！', 'Model tampering detected!'));
      else void messageApi.info(res.details);
      void loadAll();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    }
  };

  const handleRollbackModel = async (id: string) => {
    try {
      await apiJson(modelGovernance.rollback(id), { method: 'POST' });
      void messageApi.success(text('已回滚并激活该模型版本', 'Model rolled back and activated'));
      void loadAll();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    }
  };

  const handleLoadThreeD = async () => {
    if (!selectedStudyId) return;
    try {
      const [rep, hm, md] = await Promise.all([
        apiJson<ThreeDReportSummary>(metrologyThreeD.studyReport(selectedStudyId, 'json')),
        apiJson<ThreeDHeatmapSummary>(metrologyThreeD.studyHeatmap(selectedStudyId)),
        apiText(metrologyThreeD.studyReport(selectedStudyId, 'markdown'))
      ]);
      setThreeDReport(rep);
      setThreeDHeatmap(hm);
      setThreeDMarkdown(md);
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    }
  };

  const handlePrioritizeDefectReviews = async () => {
    setDefectAiLoading(true);
    try {
      const res = await apiJson<DefectReviewPrioritizeResponse>(ai.defectReviewPrioritize, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ limit: 50, useAiNarrative: false })
      });
      setDefectPrioritizeResult(res);
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    } finally {
      setDefectAiLoading(false);
    }
  };

  const handleEvaluateModelShadow = async () => {
    if (!primaryModelId || !shadowModelId) {
      void messageApi.warning(text('请先选择主模型与影子模型', 'Please select both primary and shadow models'));
      return;
    }
    setShadowAiLoading(true);
    try {
      const res = await apiJson<ModelShadowEvaluateResponse>(ai.modelShadowEvaluate, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          primaryModelId,
          shadowModelId,
          maxSamples: 500,
          useAiNarrative: false
        })
      });
      setShadowEvalResult(res);
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    } finally {
      setShadowAiLoading(false);
    }
  };

  const handleSuggestOcrRules = async () => {
    const samples = ocrSamplesInput
      .split(/[\r\n,]+/)
      .map((s) => s.trim())
      .filter((s) => s.length > 0);
    if (samples.length === 0) {
      void messageApi.warning(text('请至少输入一条 OCR 样例文本', 'Please enter at least one OCR sample'));
      return;
    }
    setOcrAiLoading(true);
    try {
      const res = await apiJson<OcrRuleSuggestResponse>(ai.ocrSuggestRules, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          samples,
          templateName: templateName.trim() || null,
          useAiNarrative: false
        })
      });
      setOcrSuggestResult(res);
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : String(err));
    } finally {
      setOcrAiLoading(false);
    }
  };

  const handleApplyOcrSuggestion = () => {
    if (!ocrSuggestResult) return;
    setCharset(ocrSuggestResult.suggestedCharset);
    setRegexPattern(ocrSuggestResult.suggestedRegex);
    setPositionalPattern(ocrSuggestResult.suggestedPositionalPattern ?? '');
    if (typeof ocrSuggestResult.suggestedMinCharConfidence === 'number') {
      setMinCharConfidence(ocrSuggestResult.suggestedMinCharConfidence);
    }
    void messageApi.info(text(
      '已填入 OCR 模板表单（未自动保存，请核对后点击「新增模板版本」）',
      'Filled into OCR template form (not auto-saved; review and click "Create template")'
    ));
  };

  const formatRecommendedAction = (action: string) => {
    switch (action) {
      case 'PromoteCanary':
        return { label: text('灰度 (PromoteCanary)', 'Canary (PromoteCanary)'), color: 'success' as const };
      case 'HoldAndCollectSamples':
        return { label: text('补采 (HoldAndCollectSamples)', 'Collect Samples (HoldAndCollectSamples)'), color: 'warning' as const };
      case 'Reject':
        return { label: text('拦截 (Reject)', 'Block (Reject)'), color: 'error' as const };
      default:
        return { label: action, color: 'default' as const };
    }
  };

  const formatRiskLevel = (level: string) => {
    switch (level) {
      case 'Low':
        return { label: text('Low (低风险)', 'Low'), color: 'success' as const };
      case 'Medium':
        return { label: text('Medium (中风险)', 'Medium'), color: 'warning' as const };
      case 'High':
        return { label: text('High (高风险)', 'High'), color: 'error' as const };
      default:
        return { label: level, color: 'default' as const };
    }
  };

  return (
    <Modal
      open={open}
      onCancel={onClose}
      footer={null}
      width={1040}
      title={text('算法治理与版本中心', 'Algorithm Governance & Versioning')}
      destroyOnHidden
    >
      {contextHolder}
      <Tabs
        items={[
          {
            key: 'defect-thresholds',
            label: text('缺陷阈值版本与审计', 'Defect Thresholds & Audits'),
            children: (
              <Space direction="vertical" style={{ width: '100%' }} size="middle">
                <Space wrap>
                  <Input value={recipeId} onChange={(e) => setRecipeId(e.target.value)} placeholder="recipeId" style={{ width: 160 }} />
                  <Input value={nodeId} onChange={(e) => setNodeId(e.target.value)} placeholder="nodeId (optional)" style={{ width: 140 }} />
                  <Input value={thresholdJson} onChange={(e) => setThresholdJson(e.target.value)} placeholder="thresholdJson" style={{ width: 260 }} />
                  <Input value={thresholdNote} onChange={(e) => setThresholdNote(e.target.value)} placeholder={text('备注', 'Note')} style={{ width: 140 }} />
                  <Checkbox checked={activateNewThreshold} onChange={(e) => setActivateNewThreshold(e.target.checked)}>{text('立即激活', 'Activate')}</Checkbox>
                  <Button type="primary" onClick={handleCreateThreshold}>{text('新增版本', 'Create version')}</Button>
                </Space>
                <Table
                  size="small"
                  rowKey="id"
                  loading={loading}
                  dataSource={thresholds}
                  pagination={{ pageSize: 5 }}
                  columns={[
                    { title: 'Recipe', dataIndex: 'recipeId' },
                    { title: 'Node', dataIndex: 'nodeId', render: (v) => v || '—' },
                    { title: 'Ver', dataIndex: 'version', render: (v) => `v${v}` },
                    { title: text('状态', 'Status'), dataIndex: 'isActive', render: (v) => v ? <Tag color="success">{text('已激活', 'Active')}</Tag> : <Tag>{text('历史', 'Inactive')}</Tag> },
                    { title: 'Threshold JSON', dataIndex: 'thresholdJson', ellipsis: true },
                    { title: text('作者', 'Author'), dataIndex: 'author' },
                    {
                      title: text('操作', 'Action'),
                      render: (_, row) => !row.isActive && <Button size="small" onClick={() => handleActivateThreshold(row.id)}>{text('激活', 'Activate')}</Button>
                    }
                  ]}
                />
                <Table
                  size="small"
                  rowKey="id"
                  dataSource={audits}
                  pagination={{ pageSize: 5 }}
                  columns={[
                    { title: text('动作', 'Action'), dataIndex: 'action' },
                    { title: 'Version ID', dataIndex: 'versionId', ellipsis: true },
                    { title: text('操作人', 'Actor'), dataIndex: 'actor' },
                    { title: text('时间', 'Time'), dataIndex: 'timestamp', render: (v) => new Date(v).toLocaleString() }
                  ]}
                />
              </Space>
            )
          },
          {
            key: 'defect-reviews',
            label: text('误报复核回流', 'False-Positive Review'),
            children: (
              <Space direction="vertical" style={{ width: '100%' }} size="middle">
                <Space>
                  <Select
                    value={reviewFilter}
                    onChange={setReviewFilter}
                    style={{ width: 180 }}
                    options={[
                      { value: 'ALL', label: text('全部状态', 'All statuses') },
                      { value: 'Pending', label: text('待复核', 'Pending') },
                      { value: 'ConfirmedDefect', label: text('确认缺陷', 'ConfirmedDefect') },
                      { value: 'FalsePositive', label: text('误报', 'FalsePositive') }
                    ]}
                  />
                  <Checkbox checked={feedBackToDataset} onChange={(e) => setFeedBackToDataset(e.target.checked)}>
                    {text('回流至验证/训练数据集', 'Feed back to validation dataset')}
                  </Checkbox>
                  <Button onClick={loadAll}>{text('刷新', 'Refresh')}</Button>
                  <Button
                    type="primary"
                    ghost
                    loading={defectAiLoading}
                    onClick={handlePrioritizeDefectReviews}
                    data-testid="ai-defect-prioritize-btn"
                  >
                    {text('AI 优先复核筛选', 'AI Priority Screening')}
                  </Button>
                </Space>
                {defectPrioritizeResult && (
                  <Card
                    size="small"
                    title={text('AI 优先复核建议（只读，不自动写入复核决定）', 'AI Priority Screening (Read-only, never auto-writes decisions)')}
                    data-testid="ai-defect-prioritize-result"
                  >
                    <Space direction="vertical" style={{ width: '100%' }} size="small">
                      <Alert
                        type="info"
                        showIcon
                        message={defectPrioritizeResult.clusterSummary || text('暂无聚类摘要', 'No cluster summary')}
                        description={defectPrioritizeResult.narrative}
                      />
                      {defectPrioritizeResult.clusters.length > 0 && (
                        <Space wrap>
                          {defectPrioritizeResult.clusters.map((cluster) => (
                            <Tag key={`${cluster.datasetName}-${cluster.predictedLabel}`} color="processing">
                              {`${cluster.datasetName} / ${cluster.predictedLabel}: ${text('待复核', 'Pending')} ${cluster.pendingCount} (${text('边界', 'Borderline')} ${cluster.borderlineCount}, ${text('最高分', 'Max')} ${cluster.maxPriorityScore.toFixed(2)})`}
                            </Tag>
                          ))}
                        </Space>
                      )}
                      <Table
                        size="small"
                        rowKey="reviewId"
                        dataSource={defectPrioritizeResult.items}
                        pagination={{ pageSize: 5 }}
                        columns={[
                          { title: text('优先样本', 'Sample'), dataIndex: 'sampleRef' },
                          { title: text('数据集', 'Dataset'), dataIndex: 'datasetName', render: (v) => v || '—' },
                          { title: text('预测标签', 'Predicted'), dataIndex: 'predictedLabel' },
                          { title: text('置信度', 'Confidence'), dataIndex: 'confidence', render: (v: number) => `${(v * 100).toFixed(1)}%` },
                          { title: text('优先分', 'Priority'), dataIndex: 'priorityScore', render: (v: number) => <Tag color="orange">{v.toFixed(2)}</Tag> },
                          { title: text('排序依据', 'Reason'), dataIndex: 'priorityReason', ellipsis: true }
                        ]}
                      />
                    </Space>
                  </Card>
                )}
                <Table
                  size="small"
                  rowKey="id"
                  loading={loading}
                  dataSource={reviews}
                  pagination={{ pageSize: 6 }}
                  columns={[
                    { title: text('样本', 'Sample'), dataIndex: 'sampleRef' },
                    { title: text('预测标签', 'Predicted'), dataIndex: 'predictedLabel' },
                    { title: text('置信度', 'Confidence'), dataIndex: 'confidence', render: (v: number) => `${(v * 100).toFixed(1)}%` },
                    { title: text('状态', 'Status'), dataIndex: 'reviewStatus', render: (v) => <Tag color={v === 'FalsePositive' ? 'green' : v === 'ConfirmedDefect' ? 'red' : 'gold'}>{v}</Tag> },
                    { title: text('已回流', 'Fed back'), dataIndex: 'fedBackToDataset', render: (v) => v ? <Tag color="blue">{text('是', 'Yes')}</Tag> : '—' },
                    {
                      title: text('复核判定', 'Decide'),
                      render: (_, row) => (
                        <Space>
                          <Button size="small" danger onClick={() => handleDecideReview(row.id, 'ConfirmedDefect')}>{text('确认缺陷', 'Confirm')}</Button>
                          <Button size="small" type="primary" onClick={() => handleDecideReview(row.id, 'FalsePositive')}>{text('标记误报', 'False positive')}</Button>
                        </Space>
                      )
                    }
                  ]}
                />
              </Space>
            )
          },
          {
            key: 'ocr-templates',
            label: text('OCR 字符模板', 'OCR Templates'),
            children: (
              <Space direction="vertical" style={{ width: '100%' }} size="middle">
                <Space wrap>
                  <Input value={templateName} onChange={(e) => setTemplateName(e.target.value)} placeholder="templateName" style={{ width: 150 }} />
                  <Input value={expectedText} onChange={(e) => setExpectedText(e.target.value)} placeholder="expectedText" style={{ width: 150 }} />
                  <Input value={charset} onChange={(e) => setCharset(e.target.value)} placeholder="charset" style={{ width: 180 }} data-testid="ocr-charset-input" />
                  <Input value={regexPattern} onChange={(e) => setRegexPattern(e.target.value)} placeholder="regexPattern" style={{ width: 150 }} data-testid="ocr-regex-input" />
                  <Input value={positionalPattern} onChange={(e) => setPositionalPattern(e.target.value)} placeholder="positionalPattern" style={{ width: 150 }} data-testid="ocr-positional-input" />
                  <InputNumber min={0} max={1} step={0.05} value={minCharConfidence} onChange={(v) => setMinCharConfidence(v ?? 0.65)} />
                  <Button type="primary" onClick={handleCreateOcrTemplate}>{text('新增模板版本', 'Create template')}</Button>
                </Space>
                <Card
                  size="small"
                  title={text('AI 规则推导（只读推导，不自动保存）', 'AI Rule Inference (Read-only, does not auto-save)')}
                >
                  <Space direction="vertical" style={{ width: '100%' }} size="small">
                    <Input.TextArea
                      rows={3}
                      value={ocrSamplesInput}
                      onChange={(e) => setOcrSamplesInput(e.target.value)}
                      placeholder={text(
                        '输入样例文本（每行或逗号分隔，例如：LOT-2026-001, LOT-2026-002）',
                        'Enter sample texts (newline or comma separated, e.g. LOT-2026-001, LOT-2026-002)'
                      )}
                      data-testid="ai-ocr-samples-input"
                    />
                    <Space wrap>
                      <Button
                        type="primary"
                        ghost
                        loading={ocrAiLoading}
                        onClick={handleSuggestOcrRules}
                        data-testid="ai-ocr-suggest-btn"
                      >
                        {text('AI 规则推导', 'AI Rule Inference')}
                      </Button>
                      {ocrSuggestResult && (
                        <Button
                          onClick={handleApplyOcrSuggestion}
                          data-testid="ai-ocr-apply-btn"
                        >
                          {text('一键填入 OCR 模板表单', 'Fill into OCR Form')}
                        </Button>
                      )}
                    </Space>
                    {ocrSuggestResult && (
                      <Space direction="vertical" style={{ width: '100%' }} size="small" data-testid="ai-ocr-suggest-result">
                        <Descriptions bordered size="small" column={2}>
                          <Descriptions.Item label={text('推导正则 (suggestedRegex)', 'Suggested Regex')}>
                            <Tag color="blue" data-testid="ai-ocr-suggested-regex">{ocrSuggestResult.suggestedRegex}</Tag>
                          </Descriptions.Item>
                          <Descriptions.Item label={text('位置掩码 (suggestedPositionalPattern)', 'Positional Pattern')}>
                            <span data-testid="ai-ocr-suggested-positional">
                              {ocrSuggestResult.suggestedPositionalPattern || text('变长 / 无固定掩码', 'Variable length / None')}
                            </span>
                          </Descriptions.Item>
                          <Descriptions.Item label={text('推导字符集 (suggestedCharset)', 'Suggested Charset')}>
                            <Tag data-testid="ai-ocr-suggested-charset">{ocrSuggestResult.suggestedCharset}</Tag>
                          </Descriptions.Item>
                          <Descriptions.Item label={text('回测匹配率', 'Backtest Match Rate')}>
                            <Tag
                              color={ocrSuggestResult.sampleMatchRate >= 0.999 ? 'success' : 'warning'}
                              data-testid="ai-ocr-match-rate"
                            >
                              {`${(ocrSuggestResult.sampleMatchRate * 100).toFixed(1)}%`}
                            </Tag>
                          </Descriptions.Item>
                        </Descriptions>
                        {ocrSuggestResult.explanation && (
                          <Alert
                            type="info"
                            showIcon
                            message={ocrSuggestResult.explanation}
                          />
                        )}
                      </Space>
                    )}
                  </Space>
                </Card>
                <Table
                  size="small"
                  rowKey="id"
                  loading={loading}
                  dataSource={ocrList}
                  pagination={{ pageSize: 6 }}
                  columns={[
                    { title: text('模板名', 'Template'), dataIndex: 'templateName' },
                    { title: 'Ver', dataIndex: 'version', render: (v) => `v${v}` },
                    { title: 'Expected', dataIndex: 'expectedText', render: (v) => v || '—' },
                    { title: 'Regex', dataIndex: 'regexPattern', render: (v) => v || '—' },
                    { title: 'MinConf', dataIndex: 'minCharConfidence' },
                    { title: text('状态', 'Status'), dataIndex: 'isActive', render: (v) => v ? <Tag color="success">{text('已激活', 'Active')}</Tag> : <Tag>{text('历史', 'Inactive')}</Tag> },
                    {
                      title: text('操作', 'Action'),
                      render: (_, row) => !row.isActive && <Button size="small" onClick={() => handleActivateOcr(row.id)}>{text('激活', 'Activate')}</Button>
                    }
                  ]}
                />
              </Space>
            )
          },
          {
            key: 'onnx-governance',
            label: text('ONNX 模型回滚与影子对比', 'ONNX Rollback & Shadow'),
            children: (
              <Space direction="vertical" style={{ width: '100%' }} size="middle">
                <Table
                  size="small"
                  rowKey="id"
                  loading={loading}
                  dataSource={modelVersions}
                  pagination={{ pageSize: 5 }}
                  columns={[
                    { title: text('模型名', 'Model'), dataIndex: 'modelName' },
                    { title: 'Package', dataIndex: 'packageId' },
                    { title: 'Ver', dataIndex: 'version' },
                    { title: 'SHA256', dataIndex: 'expectedSha256', ellipsis: true },
                    {
                      title: text('完整性', 'Integrity'),
                      dataIndex: 'isTampered',
                      render: (v, row) => v ? <Tag color="error">{text('已篡改', 'Tampered')}</Tag> : row.actualSha256 ? <Tag color="success">{text('已校验', 'Verified')}</Tag> : <Tag>{text('未校验', 'Unchecked')}</Tag>
                    },
                    { title: text('状态', 'Status'), dataIndex: 'isActive', render: (v) => v ? <Tag color="success">{text('当前激活', 'Active')}</Tag> : <Tag>{text('待命', 'Standby')}</Tag> },
                    {
                      title: text('操作', 'Actions'),
                      render: (_, row) => (
                        <Space>
                          <Button size="small" onClick={() => handleVerifySha(row.id)}>{text('校验 SHA256', 'Verify SHA256')}</Button>
                          {!row.isActive && <Button size="small" type="primary" disabled={row.isTampered} onClick={() => handleRollbackModel(row.id)}>{text('回滚激活', 'Rollback')}</Button>}
                        </Space>
                      )
                    }
                  ]}
                />
                <Space wrap>
                  <Select
                    style={{ width: 240 }}
                    value={primaryModelId}
                    onChange={setPrimaryModelId}
                    placeholder={text('选择主模型', 'Select primary model')}
                    data-testid="ai-shadow-primary-select"
                    options={modelVersions.map((m) => ({
                      value: m.id,
                      label: `${m.modelName} v${m.version}${m.isActive ? text(' (当前激活)', ' (Active)') : ''}`
                    }))}
                  />
                  <Select
                    style={{ width: 240 }}
                    value={shadowModelId}
                    onChange={setShadowModelId}
                    placeholder={text('选择影子模型', 'Select shadow model')}
                    data-testid="ai-shadow-shadow-select"
                    options={modelVersions.map((m) => ({
                      value: m.id,
                      label: `${m.modelName} v${m.version}${m.isTampered ? text(' (已篡改)', ' (Tampered)') : ''}`
                    }))}
                  />
                  <Button
                    type="primary"
                    ghost
                    loading={shadowAiLoading}
                    disabled={!primaryModelId || !shadowModelId}
                    onClick={handleEvaluateModelShadow}
                    data-testid="ai-shadow-evaluate-btn"
                  >
                    {text('AI 上线风险评估', 'AI Rollout Risk Evaluation')}
                  </Button>
                </Space>
                {shadowEvalResult && (() => {
                  const risk = formatRiskLevel(shadowEvalResult.riskLevel);
                  const action = formatRecommendedAction(shadowEvalResult.recommendedAction);
                  return (
                    <Card
                      size="small"
                      title={text('AI 上线风险评估报告（只读，绝不自动激活模型）', 'AI Rollout Risk Evaluation (Read-only, never auto-activates models)')}
                      data-testid="ai-shadow-evaluate-result"
                    >
                      <Space direction="vertical" style={{ width: '100%' }} size="small">
                        <Descriptions bordered size="small" column={2}>
                          <Descriptions.Item label={text('一致率', 'Agreement Rate')}>
                            {`${(shadowEvalResult.agreementRate * 100).toFixed(1)}% (${shadowEvalResult.agreedCount}/${shadowEvalResult.sampleCount})`}
                          </Descriptions.Item>
                          <Descriptions.Item label={text('置信度偏移', 'Confidence Delta')}>
                            {`${shadowEvalResult.meanConfidenceDelta >= 0 ? '+' : ''}${shadowEvalResult.meanConfidenceDelta.toFixed(4)} (${text('绝对均值', 'MAE')} ${shadowEvalResult.meanAbsoluteConfidenceDelta.toFixed(4)})`}
                          </Descriptions.Item>
                          <Descriptions.Item label={text('延迟对比 (均值 / P95)', 'Latency (Mean / P95)')}>
                            {`${shadowEvalResult.primaryMeanLatencyMs.toFixed(1)}ms → ${shadowEvalResult.shadowMeanLatencyMs.toFixed(1)}ms (${shadowEvalResult.meanLatencyDeltaMs >= 0 ? '+' : ''}${shadowEvalResult.meanLatencyDeltaMs.toFixed(1)}ms) | P95: ${shadowEvalResult.primaryP95LatencyMs.toFixed(1)}ms → ${shadowEvalResult.shadowP95LatencyMs.toFixed(1)}ms (${shadowEvalResult.p95LatencyDeltaMs >= 0 ? '+' : ''}${shadowEvalResult.p95LatencyDeltaMs.toFixed(1)}ms)`}
                          </Descriptions.Item>
                          <Descriptions.Item label={text('风险等级与建议动作', 'Risk & Action')}>
                            <Space>
                              <Tag color={risk.color} data-testid="ai-shadow-risk-level">{risk.label}</Tag>
                              <Tag color={action.color} data-testid="ai-shadow-recommended-action">{action.label}</Tag>
                            </Space>
                          </Descriptions.Item>
                        </Descriptions>
                        {shadowEvalResult.riskReasons.length > 0 && (
                          <Alert
                            type={risk.color === 'error' ? 'error' : risk.color === 'warning' ? 'warning' : 'success'}
                            showIcon
                            message={shadowEvalResult.riskReasons.join('；')}
                          />
                        )}
                        {shadowEvalResult.report && (
                          <pre className="debug-json" data-testid="ai-shadow-report-text">{shadowEvalResult.report}</pre>
                        )}
                      </Space>
                    </Card>
                  );
                })()}
                <Table
                  size="small"
                  rowKey="id"
                  dataSource={shadowComparisons}
                  pagination={{ pageSize: 5 }}
                  columns={[
                    { title: text('样本', 'Sample'), dataIndex: 'sampleRef' },
                    { title: text('主模型', 'Primary'), render: (_, r) => `${r.primaryModelId} (${r.primaryLabel} ${(r.primaryConfidence * 100).toFixed(1)}%)` },
                    { title: text('影子模型', 'Shadow'), render: (_, r) => `${r.shadowModelId} (${r.shadowLabel} ${(r.shadowConfidence * 100).toFixed(1)}%)` },
                    { title: text('一致性', 'Agreed'), dataIndex: 'agreed', render: (v) => v ? <Tag color="success">{text('一致', 'Agreed')}</Tag> : <Tag color="error">{text('分歧', 'Disagreed')}</Tag> },
                    { title: text('耗时(ms)', 'Latency(ms)'), render: (_, r) => `${r.primaryLatencyMs.toFixed(1)} / ${r.shadowLatencyMs.toFixed(1)}` }
                  ]}
                />
              </Space>
            )
          },
          {
            key: 'threed-summary',
            label: text('3D 测量偏差摘要', '3D Deviation Summary'),
            children: (
              <Space direction="vertical" style={{ width: '100%' }} size="middle">
                <Space>
                  <Select
                    style={{ width: 280 }}
                    value={selectedStudyId}
                    onChange={setSelectedStudyId}
                    placeholder={text('选择计量试验', 'Select metrology study')}
                    options={studies.map((s) => ({ value: s.id, label: `${s.name} (${s.studyType})` }))}
                  />
                  <Button type="primary" disabled={!selectedStudyId} onClick={handleLoadThreeD}>{text('加载 3D 报告与热力图', 'Load 3D Report & Heatmap')}</Button>
                </Space>
                {!threeDReport && <Alert type="info" showIcon message={text('请选择计量试验并加载 3D 偏差摘要与热力图导出数据。', 'Select a metrology study and load its 3D deviation summary and heatmap payload.')} />}
                {threeDReport && (
                  <Descriptions bordered size="small" column={2}>
                    <Descriptions.Item label={text('试验名称', 'Study')}>{threeDReport.name}</Descriptions.Item>
                    <Descriptions.Item label={text('质量等级', 'Grade')}>{threeDReport.qualityGrade}</Descriptions.Item>
                    <Descriptions.Item label={text('最大偏差', 'Max Deviation')}>{threeDReport.maxDeviation.toFixed(4)}</Descriptions.Item>
                    <Descriptions.Item label={text('RMS 偏差', 'RMS Deviation')}>{threeDReport.rmsDeviation.toFixed(4)}</Descriptions.Item>
                    <Descriptions.Item label={text('合格率', 'Pass Rate')}>{(threeDReport.passRate * 100).toFixed(2)}%</Descriptions.Item>
                    <Descriptions.Item label={text('热力图采样点数', 'Heatmap Points')}>{threeDHeatmap ? `${threeDHeatmap.sampledPointCount}/${threeDHeatmap.totalPointCount} (${threeDHeatmap.colorScale})` : '—'}</Descriptions.Item>
                  </Descriptions>
                )}
                {threeDMarkdown && <pre className="debug-json">{threeDMarkdown}</pre>}
              </Space>
            )
          }
        ]}
      />
    </Modal>
  );
}
