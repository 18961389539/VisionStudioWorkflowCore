import { useEffect, useState } from 'react';
import { Alert, Button, Descriptions, Select, Space, Table, Tag, message } from 'antd';
import type { TableColumnsType } from 'antd';
import { apiFetch, readJsonResponse } from '../../services/apiClient';
import { responseErrorMessage } from '../../services/apiErrors';
import { apiUrl, production } from '../../services/endpoints';
import { useI18n } from '../../i18n/provider';
import {
  isRecipeSwitchCheck,
  isRecipeSwitchResult,
  type OperatorConsoleSnapshot,
  type RecipeDependencyCheck,
  type RecipeSwitchCheck,
} from './productionConsole';

interface RecipeOption {
  id: string;
  name: string;
  publishedVersion?: number | null;
}

const text = (zh: string, en: string) => ({ zh, en });

const categoryLabels: Record<string, { zh: string; en: string }> = {
  Camera: text('相机', 'Camera'),
  Calibration: text('标定', 'Calibration'),
  ModelAsset: text('模型依赖', 'Model assets'),
  Device: text('PLC / 设备', 'PLC / devices'),
  Robot: text('机器人', 'Robots'),
  Plugin: text('插件', 'Plugins'),
  WorkflowModule: text('流程模块', 'Workflow modules'),
  Engine: text('引擎', 'Engine'),
};

function categoryLabel(category: string, lang: 'zh' | 'en'): string {
  return categoryLabels[category]?.[lang] ?? category;
}

interface JobListResponse {
  id?: unknown;
  name?: unknown;
  publishedVersion?: unknown;
}

function parseJobs(value: unknown): RecipeOption[] {
  if (!Array.isArray(value)) return [];
  return value.flatMap((item): RecipeOption[] => {
    if (typeof item !== 'object' || item === null) return [];
    const raw = item as JobListResponse;
    if (typeof raw.id !== 'string' || typeof raw.name !== 'string') return [];
    const version = typeof raw.publishedVersion === 'number' && Number.isInteger(raw.publishedVersion)
      ? raw.publishedVersion : null;
    return version == null ? [] : [{ id: raw.id, name: raw.name, publishedVersion: version }];
  });
}

/**
 * 换型面板：先预检、后执行。
 *
 * 预检会逐类核对已发布配方的运行时依赖
 * （相机、标定、模型资产、PLC/设备、机器人、插件、模块、引擎）。
 * 任何一类不匹配或生产仍在运行，执行按钮都保持禁用；
 * 后端还会在真正写入前再校验一次。
 */
export function RecipeSwitchPanel({ snapshot, stationId, onSwitched }: {
  snapshot?: OperatorConsoleSnapshot;
  stationId?: string;
  onSwitched?: () => void;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();
  const currentJobId = snapshot?.status.jobId ?? snapshot?.config.jobId ?? undefined;
  const [jobs, setJobs] = useState<RecipeOption[]>([]);
  const [jobsError, setJobsError] = useState<string>();
  const [selected, setSelected] = useState<string | undefined>(currentJobId);
  const [check, setCheck] = useState<RecipeSwitchCheck>();
  const [busy, setBusy] = useState<'check' | 'switch'>();
  const [error, setError] = useState<string>();

  useEffect(() => setSelected(currentJobId), [currentJobId]);

  useEffect(() => {
    const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
    const controller = new AbortController();
    void (async () => {
      try {
        const response = await apiFetch(apiUrl('jobs'), { signal: controller.signal });
        const data: unknown = await readJsonResponse(response, {
          errorLabel: text('配方列表读取失败', 'Failed to read recipes'),
        });
        if (!controller.signal.aborted) setJobs(parseJobs(data));
      } catch (reason) {
        if (!controller.signal.aborted) setJobsError(reason instanceof Error
          ? reason.message
          : text('配方列表读取失败', 'Failed to read recipes'));
      }
    })();
    return () => controller.abort();
  }, [lang]);

  const runCheck = async () => {
    if (!selected) return;
    setBusy('check');
    setCheck(undefined);
    setError(undefined);
    try {
      const response = await apiFetch(production.recipePreflight, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ jobId: selected, stationId }),
      });
      const data: unknown = await readJsonResponse(response, {
        errorLabel: text('换型预检失败', 'Recipe preflight failed'),
      });
      if (!isRecipeSwitchCheck(data)) throw new Error(text('换型预检响应无效', 'Invalid preflight response'));
      setCheck(data);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : text('换型预检失败', 'Recipe preflight failed'));
    } finally {
      setBusy(undefined);
    }
  };

  const switchRecipe = async () => {
    if (!selected || !check?.compatible) return;
    setBusy('switch');
    setError(undefined);
    try {
      const response = await apiFetch(production.recipeSwitch, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'X-VS-Critical-Confirm': selected,
        },
        body: JSON.stringify({ jobId: selected, stationId }),
      });
      if (!response.ok) {
        if (response.status === 409) {
          const body: unknown = await response.json().catch(() => undefined);
          const candidate = typeof body === 'object' && body !== null && 'check' in body
            ? (body as { check?: unknown }).check : body;
          if (isRecipeSwitchCheck(candidate)) setCheck(candidate);
          throw new Error(text('依赖校验未通过，换型已拒绝。',
            'Dependency check failed; recipe switch rejected.'));
        }
        throw new Error(await responseErrorMessage(response, text('换型失败', 'Recipe switch failed')));
      }
      const data: unknown = await readJsonResponse(response, {
        errorLabel: text('换型失败', 'Recipe switch failed'),
      });
      if (!isRecipeSwitchResult(data)) throw new Error(text('换型响应无效', 'Invalid switch response'));
      messageApi.success(text('换型完成，请确认设备后可启动生产。',
        'Recipe switched. Confirm equipment before starting.'));
      onSwitched?.();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : text('换型失败', 'Recipe switch failed'));
    } finally {
      setBusy(undefined);
    }
  };

  const columns: TableColumnsType<RecipeDependencyCheck> = [
    {
      title: text('依赖类别', 'Category'), width: 120,
      render: (_: unknown, row) => categoryLabel(row.category, lang),
    },
    { title: text('依赖项', 'Items'), dataIndex: 'expectedItems', width: 80, align: 'right' },
    {
      title: text('校验结果', 'Result'), width: 96,
      render: (_: unknown, row: RecipeDependencyCheck) => row.passed
        ? <Tag color="green">{text('通过', 'Pass')}</Tag>
        : <Tag color="red">{text('不匹配', 'Mismatch')}</Tag>,
    },
    {
      title: text('明细', 'Details'),
      render: (_: unknown, row: RecipeDependencyCheck) => row.drifts.length === 0
        ? <span className="production-muted">{text('与发布基线一致', 'Matches published baseline')}</span>
        : <span>{row.drifts.map((drift) => `${drift.kind}:${drift.id} — ${drift.message}`).join('；')}</span>,
    },
  ];

  return <div className="production-recipe-panel">
    {contextHolder}
    <Descriptions size="small" column={2} bordered>
      <Descriptions.Item label={text('当前配方', 'Current recipe')}>
        {snapshot?.job?.name ?? currentJobId ?? text('未配置', 'Not configured')}
        {snapshot?.status.lockedJobVersion != null ? ` · V${snapshot.status.lockedJobVersion}` : ''}
      </Descriptions.Item>
      <Descriptions.Item label={text('生产状态', 'Production state')}>
        {snapshot?.status.productionLocked ? text('运行中', 'Running') : text('已停止', 'Stopped')}
      </Descriptions.Item>
    </Descriptions>

    {snapshot?.status.productionLocked && <Alert type="warning" showIcon
      title={text('生产运行中禁止换型', 'Recipe switch is blocked while production is running')}
      description={text('请先停止生产并确认设备处于安全状态，再执行换型。',
        'Stop production and confirm the equipment is safe before switching recipes.')} />}

    <Space wrap>
      <Select
        style={{ minWidth: 320 }}
        value={selected}
        placeholder={text('选择已发布配方', 'Select a published recipe')}
        options={jobs.map((job) => ({ value: job.id, label: `${job.name} · V${job.publishedVersion}` }))}
        onChange={(value) => { setSelected(value); setCheck(undefined); setError(undefined); }}
        showSearch
        optionFilterProp="label"
      />
      <Button loading={busy === 'check'} disabled={!selected || busy === 'switch'} onClick={() => void runCheck()}>
        {text('校验依赖', 'Check dependencies')}
      </Button>
      <Button type="primary" danger loading={busy === 'switch'}
        disabled={!check?.compatible || snapshot?.status.productionLocked || busy === 'check'}
        onClick={() => void switchRecipe()}>
        {text('执行换型', 'Switch recipe')}
      </Button>
    </Space>

    {jobsError && <Alert type="warning" showIcon
      title={text('配方列表读取失败', 'Recipe list unavailable')} description={jobsError} />}
    {error && <Alert type="error" showIcon
      title={text('换型操作失败', 'Recipe switch failed')} description={error} />}
    {check && <>
      <Alert type={check.compatible ? 'success' : 'error'} showIcon
        title={check.compatible
          ? text('依赖校验通过，可以换型', 'Dependencies check passed; recipe switch is allowed')
          : text('依赖校验未通过，禁止换型', 'Dependencies check failed; recipe switch is blocked')}
        description={text(`配方 ${check.jobId} V${check.version} · 清单 ${check.manifestHash?.slice(0, 16) ?? '—'}`,
          `Recipe ${check.jobId} V${check.version} · manifest ${check.manifestHash?.slice(0, 16) ?? '—'}`)} />
      {check.blockers.length > 0 && <Alert type="warning" showIcon
        title={text('换型前置条件', 'Blocking conditions')}
        description={<ul>{check.blockers.map((blocker) => <li key={blocker}>{blocker}</li>)}</ul>} />}
      <Table<RecipeDependencyCheck> size="small" rowKey="category" pagination={false}
        columns={columns} dataSource={check.checks} />
    </>}
  </div>;
}