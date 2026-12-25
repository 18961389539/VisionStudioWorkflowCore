import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Divider, Dropdown, Empty, Form, Input, InputNumber, Menu, Modal, Segmented, Select, Space, Spin, Steps, Switch, Table, Tabs, Tag, Typography, message } from 'antd';
import type { MenuProps } from 'antd';
import type { JobDescriptor, JobVersionDiff, JobVersionSnapshot, NodeCatalogItem, ResolvedRecipeParameterization, RunResult, RuntimeDependencyValidation, ValidationCandidateInfo, WorkflowPayload } from '../domain/types';
import RecipePublicationDialog, { type PublicationTarget } from './RecipePublicationDialog';
import { useWorkflowImport } from '../hooks/useWorkflowImport';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';
import { apiJson, isTimeoutError } from '../services/apiClient';
import { jobs as jobEndpoints, apiUrl } from '../services/endpoints';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { localizeNodeType } from '../i18n/catalog';
import type { Lang } from '../i18n/lang';

type Props = { open: boolean; onClose: () => void; workflow: WorkflowPayload; prepareWorkflowChange: PrepareWorkflowChange; onRunResult: (result: RunResult) => void;
  catalog?: NodeCatalogItem[];
  /** 直接使用指定配方版本的不可变工作流启动验证，并在通过后自动关联。 */
  onOpenValidation?: (workflow?: WorkflowPayload, target?: { jobId: string; version: number }) => void;
  onOpenProduction?: (jobId: string, view: 'operator' | 'stations' | 'deliveries') => void; };

type DraftEntry = { key: string; value: unknown };

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

function parseDraft(rawText: string, lang: Lang): { entries?: DraftEntry[]; error?: string } {
  try {
    const parsed = JSON.parse(rawText);
    if (!parsed || Array.isArray(parsed) || typeof parsed !== 'object') return { error: text(lang, '参数必须是 JSON 对象。', 'Parameters must be a JSON object.') };
    return { entries: Object.entries(parsed).map(([key, value]) => ({ key, value })) };
  } catch {
    return { error: text(lang, 'JSON 解析失败：修正后再切回表单模式。', 'JSON parsing failed: fix it, then switch back to form mode.') };
  }
}

function stringifyEntries(entries: DraftEntry[]) {
  const obj: Record<string, unknown> = {};
  entries.forEach((entry) => { if (entry.key.trim()) obj[entry.key.trim()] = entry.value; });
  return JSON.stringify(obj, null, 2);
}

async function loadVersionSnapshot(jobId: string, version: number, lang: Lang): Promise<JobVersionSnapshot> {
  // 助手内部先判状态再解析：网关返回 HTML 错误页时给出明确文案，而不是 "Unexpected token '<'"。
  const data = await apiJson<JobVersionSnapshot>(jobEndpoints.version(jobId, version), { errorLabel: text(lang, `读取配方 V${version} 工作流失败`, `Failed to load the workflow of recipe V${version}`) });
  if (data?.jobId !== jobId || data.version !== version || !data.workflow || !Array.isArray(data.workflow.nodes) || !Array.isArray(data.workflow.edges))
    throw new Error(text(lang, `配方 V${version} 工作流响应无效`, `Invalid workflow response for recipe V${version}`));
  return data as JobVersionSnapshot;
}

function displayDiffValue(value: string | null | undefined): string {
  if (value == null) return '—';
  try { return JSON.stringify(JSON.parse(value), null, 2); } catch { return value; }
}

type LocalizedDiffRow = { key: string; kind: string; node: string; parameter: string; before: string; after: string };

/** 参数草稿编辑：默认按值类型表单化，JSON 作为高级模式（嵌套值仍需在 JSON 中编辑） */
function ParameterDraft({ title, rawText, onChange, disabled }: { title: string; rawText: string; onChange: (next: string) => void; disabled?: boolean }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [mode, setMode] = useState<'form' | 'json'>('form');
  const [newKey, setNewKey] = useState('');
  const parsed = useMemo(() => parseDraft(rawText, lang), [rawText, lang]);
  const entries = parsed.entries ?? [];

  const commit = (rows: DraftEntry[]) => onChange(stringifyEntries(rows));
  const setValue = (key: string, value: unknown) => commit(entries.map((entry) => (entry.key === key ? { ...entry, value } : entry)));
  const removeKey = (key: string) => commit(entries.filter((entry) => entry.key !== key));
  const addKey = () => {
    const key = newKey.trim();
    if (!key || entries.some((entry) => entry.key === key)) return;
    commit([...entries, { key, value: '' }]);
    setNewKey('');
  };

  return (
    <div className="job-draft">
      <div className="job-draft-head">
        <Typography.Text strong>{title}</Typography.Text>
        <Segmented
          size="small"
          value={mode}
          onChange={(value) => setMode(value as 'form' | 'json')}
          options={[{ value: 'form', label: text('表单', 'Form') }, { value: 'json', label: 'JSON' }]}
        />
      </div>
      {mode === 'json' || parsed.error ? (
        <>
          <Input.TextArea rows={7} value={rawText} disabled={disabled} onChange={(event) => onChange(event.target.value)} style={{ fontFamily: 'monospace', marginTop: 6 }} />
          {parsed.error && <div className="job-draft-error">{parsed.error}</div>}
        </>
      ) : (
        <div className="job-draft-rows">
          {entries.length === 0 && <div className="job-draft-empty">{text('暂无参数，可在下方新增。', 'No parameters yet. Add one below.')}</div>}
          {entries.map((entry) => (
            <div className="job-draft-row" key={entry.key}>
              <span className="job-draft-key" title={entry.key}>{entry.key}</span>
              {typeof entry.value === 'number'
                ? <InputNumber size="small" disabled={disabled} value={entry.value} onChange={(value) => setValue(entry.key, Number(value ?? 0))} />
                : typeof entry.value === 'boolean'
                  ? <Switch size="small" disabled={disabled} checked={entry.value} onChange={(value) => setValue(entry.key, value)} />
                  : typeof entry.value === 'string'
                    ? <Input size="small" disabled={disabled} value={entry.value} onChange={(event) => setValue(entry.key, event.target.value)} />
                    : <Typography.Text code className="job-draft-nested" title={JSON.stringify(entry.value)}>{JSON.stringify(entry.value)}</Typography.Text>}
              <Button size="small" type="text" danger disabled={disabled} onClick={() => removeKey(entry.key)}>{text('移除', 'Remove')}</Button>
            </div>
          ))}
          <div className="job-draft-add">
            <Input size="small" disabled={disabled} value={newKey} placeholder={text('新增参数键', 'New parameter key')} onChange={(event) => setNewKey(event.target.value)} onPressEnter={addKey} />
            <Button size="small" disabled={disabled} onClick={addKey}>{text('添加', 'Add')}</Button>
          </div>
        </div>
      )}
    </div>
  );
}

export default function JobPanel({ open, onClose, workflow, prepareWorkflowChange, onRunResult, onOpenValidation, onOpenProduction, catalog = [] }: Props) {
  const [jobs, setJobs] = useState<JobDescriptor[]>([]);
  const [selectedId, setSelectedId] = useState<string>();
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [note, setNote] = useState('');
  const [operationBusy, setBusy] = useState(false);
  const [recipeParams, setRecipeParams] = useState('{}');
  const [bindings, setBindings] = useState<Record<string,string>>({});
  const [baseWorkflowId, setBaseWorkflowId] = useState<string>();
  const [baseWorkflowRecipeId, setBaseWorkflowRecipeId] = useState<string>();
  const [baseWorkflowVersion, setBaseWorkflowVersion] = useState<number>();
  const [bindingTarget, setBindingTarget] = useState<string>();
  const [bindingKey, setBindingKey] = useState('');
  const [resolved, setResolved] = useState<ResolvedRecipeParameterization>();
  const [candidates, setCandidates] = useState<ValidationCandidateInfo[]>([]);
  const [candidatesVersion, setCandidatesVersion] = useState<number>();
  const [dependency, setDependency] = useState<RuntimeDependencyValidation>();
  const [tab, setTab] = useState('versions');
  const [query, setQuery] = useState('');
  const [statusFilter, setStatusFilter] = useState<'all' | 'draft' | 'published'>('all');
  const [recipeCreateOpen, setRecipeCreateOpen] = useState(false);
  // 复制配方：此前用 window.prompt —— 原生弹窗不可样式化、不可访问、且与 antd 的确认/校验体系割裂（2026-10-26）
  const [cloneDraft, setCloneDraft] = useState<{ open: boolean; name: string }>({ open: false, name: '' });
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<string>();
  const [parameterLoading, setParameterLoading] = useState(false);
  const [parameterError, setParameterError] = useState<string>();
  const [parameterAttempt, setParameterAttempt] = useState(0);
  const [publicationTarget, setPublicationTarget] = useState<PublicationTarget>();
  const [publishedPrompt, setPublishedPrompt] = useState<{ id: string; name: string; version: number }>();
  const listGenerationRef = useRef(0);
  const listAbortRef = useRef<AbortController | undefined>(undefined);
  const activeRef = useRef(open);
  const [messageApi, contextHolder] = message.useMessage();
  const { t, lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);

  const selected = useMemo(() => jobs.find((x) => x.id === selectedId), [jobs, selectedId]);
  const selectedJobId = selected?.id;
  const selectedLatestVersion = selected?.latestVersion;
  const workflowImport = useWorkflowImport({ active: open, contextKey: selectedId, prepare: prepareWorkflowChange,
    error: (text) => { void messageApi.error(text); } });
  const busy = operationBusy || workflowImport.loading;
  const bindingTargets = useMemo(() => workflow.nodes.flatMap((node) => Object.keys(node.parameters ?? {})
    .filter((key) => !key.startsWith('__') && !['moduleId', 'moduleVersion', 'moduleHash'].includes(key))
    .map((key) => {
      const meta = catalog.find((item) => item.type === node.type);
      const parameter = meta?.parameters.find((item) => item.name === key);
      const nodeName = node.name || meta?.displayName || localizeNodeType(node.type);
      return { value: `${node.id}.${key}`, label: `${nodeName} · ${parameter?.label ?? key}` };
    })), [catalog, workflow]);

  const refresh = useCallback(async () => {
    if (!activeRef.current) return;
    const generation = ++listGenerationRef.current;
    listAbortRef.current?.abort();
    const controller = new AbortController();
    listAbortRef.current = controller;
    const timeout = setTimeout(() => controller.abort(), 15_000);
    setLoading(true);
    setLoadError(undefined);
    try {
      const nextJobs = await apiJson<JobDescriptor[]>(jobEndpoints.list, { signal: controller.signal, errorLabel: text('配方列表加载失败，请重试。', 'Failed to load the recipe list. Please retry.') });
      if (!activeRef.current || generation !== listGenerationRef.current || controller.signal.aborted) return;
      if (!Array.isArray(nextJobs)) throw new Error(text('配方列表响应无效，请重试。', 'Invalid recipe list response. Please retry.'));
      setJobs(nextJobs);
      setSelectedId((current) => nextJobs.some((job) => job.id === current) ? current : nextJobs[0]?.id);
    } catch (error) {
      if (activeRef.current && generation === listGenerationRef.current) setLoadError(isTimeoutError(error) || controller.signal.aborted ? text('配方列表读取超时，请重试。', 'Timed out reading the recipe list. Please retry.') : error instanceof Error ? error.message : text('列表加载失败', 'Failed to load the list'));
    } finally {
      clearTimeout(timeout);
      if (activeRef.current && generation === listGenerationRef.current) setLoading(false);
    }
  }, [text]);
  useEffect(() => {
    activeRef.current = open;
    if (open) void refresh();
    else setPublicationTarget(undefined);
    return () => { activeRef.current = false; listGenerationRef.current += 1; listAbortRef.current?.abort(); };
  }, [open, refresh]);
  // 超时必须说清"结果未确认"，否则操作员会把超时当失败直接重试，可能重复发布同一个版本。
  const invoke = async (action: () => Promise<void>) => {
    setBusy(true);
    try { await action(); await refresh(); }
    catch (error) {
      messageApi.error(isTimeoutError(error)
        ? t('job.error.actionTimeoutUnconfirmed')
        : error instanceof Error ? error.message : text('操作失败', 'Operation failed'));
    }
    finally { setBusy(false); }
  };


  const parseValues = (rawText:string) => { const value=JSON.parse(rawText); if(!value || Array.isArray(value) || typeof value!=='object') throw new Error(text('参数必须是 JSON 对象。', 'Parameters must be a JSON object.')); return value as Record<string,unknown>; };
  useEffect(() => {
    if (!open || selectedJobId === undefined || selectedLatestVersion === undefined) return;
    let cancelled = false;
    const controller = new AbortController();
    setParameterLoading(true); setParameterError(undefined);
    setRecipeParams('{}'); setBindings({}); setResolved(undefined); setBaseWorkflowId(undefined); setBaseWorkflowRecipeId(undefined); setBaseWorkflowVersion(undefined);
    void (async () => {
      try {
        const [recipe, parameterization] = await Promise.all([
          apiJson<{ values?: Record<string, unknown> }>(jobEndpoints.parameters(selectedJobId), { signal: controller.signal, errorLabel: text('参数草稿加载失败，请重试。', 'Failed to load the parameter draft. Please retry.') }),
          apiJson<{ parameterBindings?: Record<string, string>; baseWorkflow?: { id?: string }; effectiveWorkflow?: { id?: string } }>(apiUrl(`jobs/${encodeURIComponent(selectedJobId)}/versions/${selectedLatestVersion}/parameterization`), { signal: controller.signal, errorLabel: text('参数草稿加载失败，请重试。', 'Failed to load the parameter draft. Please retry.') })
        ]);
        if (cancelled) return;
        setRecipeParams(JSON.stringify(recipe.values ?? {}, null, 2));
        setBindings(parameterization.parameterBindings ?? {});
        setBaseWorkflowId(parameterization.baseWorkflow?.id ?? parameterization.effectiveWorkflow?.id);
        setBaseWorkflowRecipeId(selectedJobId);
        setBaseWorkflowVersion(selectedLatestVersion);
      } catch (error) {
        if (!cancelled) setParameterError(error instanceof Error ? error.message : text('参数加载失败', 'Failed to load parameters'));
      } finally { if (!cancelled) setParameterLoading(false); }
    })();
    return () => { cancelled = true; controller.abort(); };
  }, [open, selectedJobId, selectedLatestVersion, parameterAttempt, text]);
  useEffect(() => {
    if (selectedJobId === undefined) return;
    setCandidates([]); setCandidatesVersion(undefined); setDependency(undefined);
  }, [selectedJobId]);
  const saveRecipeParameters = () => selected && invoke(async()=>{ const data=await apiJson<{ values?: Record<string, unknown> }>(jobEndpoints.parameters(selected.id),{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({values:parseValues(recipeParams)}),errorLabel:text('保存配方参数失败', 'Failed to save recipe parameters')}); setRecipeParams(JSON.stringify(data.values,null,2)); messageApi.success(text('配方参数草稿已保存', 'Recipe parameter draft saved')); });
  const workflowMatchesSelectedRecipe = Boolean(selected
    && baseWorkflowRecipeId === selected.id
    && baseWorkflowVersion === selected.latestVersion
    && baseWorkflowId
    && workflow.id === baseWorkflowId);
  const canSaveSelectedVersion = workflowMatchesSelectedRecipe && !parameterLoading && !parameterError;
  const resolveBindings = () => selected && workflowMatchesSelectedRecipe && invoke(async()=>{ const data=await apiJson<ResolvedRecipeParameterization>(jobEndpoints.resolve(selected.id),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({workflow,bindings}),errorLabel:text('解析参数绑定失败', 'Failed to resolve parameter bindings')}); setResolved(data); messageApi.success(text(`已解析 ${data.bindingCount} 个绑定`, `Resolved ${data.bindingCount} bindings`)); });
  const openVersionValidation = (version: number) => selected && invoke(async () => {
    const snapshot = await loadVersionSnapshot(selected.id, version, lang);
    onOpenValidation?.(snapshot.workflow, { jobId: selected.id, version });
  });
  const promoteBinding = () => {
    if (!bindingTarget || !bindingKey.trim()) return;
    setBindings((current) => ({ ...current, [bindingTarget]: `recipe.${bindingKey.trim()}` }));
    messageApi.success(text(`已将 ${bindingTargets.find((item) => item.value === bindingTarget)?.label ?? bindingTarget} 设为配方可调参数`, `Set ${bindingTargets.find((item) => item.value === bindingTarget)?.label ?? bindingTarget} as a recipe tunable parameter`));
  };

  const createRecipe = () => invoke(async () => {
    const data = await apiJson<{ id: string }>(apiUrl('recipes'), { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({ name:name.trim(), description, workflow, changeNote:'Initial recipe version' }), errorLabel: t('job.error.createRecipe') });
    setSelectedId(data.id); setRecipeCreateOpen(false); setQuery(''); setStatusFilter('all'); setTab('versions'); messageApi.success(text('配方 V1 草稿已创建，验证通过后即可发布', 'Recipe V1 draft created; publish it once validation passes'));
  });
  const saveVersion = () => selected && workflowMatchesSelectedRecipe && invoke(async () => {
    const data = await apiJson<{ version: number }>(jobEndpoints.versions(selected.id), { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({ workflow, note, parameterBindings:bindings }), errorLabel: t('job.error.saveVersion') });
    messageApi.success(t('job.draftCreated', { version: data.version }));
  });
  const loadCandidates = (version:number) => selected && invoke(async () => {
    const data = await apiJson<ValidationCandidateInfo[]>(jobEndpoints.validationCandidates(selected.id, version), { errorLabel: text('查询验证记录失败', 'Failed to query validation records') });
    setCandidates(data); setCandidatesVersion(version);
    if (!data.length) messageApi.info(text('没有与该版本工作流哈希匹配的已完成数据集验证记录', 'No completed dataset validation matches the workflow hash of this version'));
  });
  const linkCandidate = (version:number, validationRunId:string) => selected && invoke(async () => {
    const data = await apiJson<{ accepted: boolean; reason?: string }>(jobEndpoints.validate(selected.id, version), { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({ validationRunId }), errorLabel: text('关联验证记录失败', 'Failed to link the validation record') });
    if (!data.accepted) throw new Error(text(`验证策略未通过：${data.reason}`, `Validation policy not satisfied: ${data.reason}`)); messageApi.success(text(`V${version} 已通过验证 · ${validationRunId.slice(0,12)}`, `V${version} accepted · ${validationRunId.slice(0,12)}`));
  });
  const requestPublish = (version: number, rollback = false) => {
    if (!selected || busy || publicationTarget) return;
    setPublicationTarget({ jobId: selected.id, name: selected.name, version, rollback });
  };
  const importVersion = (version: number, base: boolean) => {
    if (!selected || operationBusy) return;
    const jobId = selected.id;
    void workflowImport.load({ label: text(`载入 ${jobId} V${version} ${base ? '基础' : '有效'}工作流`, `Load the ${base ? 'base' : 'effective'} workflow of ${jobId} V${version}`),
      url: jobEndpoints.version(jobId, version),
      select: (payload) => {
        const data = payload as JobVersionSnapshot;
        if (data?.jobId !== jobId || data.version !== version) throw new Error(text('配方版本响应与所选版本不匹配', 'Recipe version response does not match the selected version'));
        return base ? data.baseWorkflow ?? data.workflow : data.workflow;
      },
      onApplied: (payload) => {
        const data = payload as JobVersionSnapshot;
        setBindings(data.parameterBindings ?? {}); setResolved(undefined);
        void messageApi.success(text(`已加载 ${jobId} V${version} 的${base ? '基础' : '有效'}工作流`, `Loaded the ${base ? 'base' : 'effective'} workflow of ${jobId} V${version}`));
      },
    });
  };
  const loadVersion = (version: number) => importVersion(version, false);
  const loadBaseVersion = (version: number) => importVersion(version, true);
  const validateDependencies = () => selected && invoke(async () => { const data=await apiJson<RuntimeDependencyValidation>(jobEndpoints.dependencies(selected.id),{errorLabel:text('依赖校验失败', 'Dependency validation failed')}); setDependency(data); if(!data.compatible) throw new Error(data.drifts[0]?.message??text('运行时依赖发生变化', 'Runtime dependencies have changed')); messageApi.success(text('运行时依赖一致', 'Runtime dependencies match')); });
  const runPublished = () => selected && invoke(async () => {
    onRunResult(await apiJson<RunResult>(jobEndpoints.run(selected.id), { method: 'POST', errorLabel: t('job.error.runPublished') }));
    messageApi.success(t('job.publishedRunDone'));
  });
  const cloneRecipe = () => {
    if (!selected) return;
    setCloneDraft({ open: true, name: text(`${selected.name} 副本`, `${selected.name} copy`) });
  };
  const submitClone = () => selected && invoke(async () => {
    const copyName = cloneDraft.name.trim();
    if (!copyName) return;
    const data = await apiJson<{ id: string }>(jobEndpoints.clone(selected.id), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name: copyName }), errorLabel: text('复制配方失败', 'Failed to clone the recipe') });
    setSelectedId(data.id);
    setCloneDraft({ open: false, name: '' });
    messageApi.success(text('配方已复制', 'Recipe cloned'));
  });
  const showDiff = (from: number, to: number) => selected && invoke(async () => {
    const [data, before, after] = await Promise.all([
      apiJson<JobVersionDiff>(jobEndpoints.diff(selected.id, from, to), { errorLabel: text('版本差异比较失败', 'Version diff failed') }),
      loadVersionSnapshot(selected.id, from, lang),
      loadVersionSnapshot(selected.id, to, lang)
    ]);
    if (data.jobId !== selected.id || data.fromVersion !== from || data.toVersion !== to || !Array.isArray(data.changes))
      throw new Error(text('版本差异响应与所选配方版本不匹配', 'Version diff response does not match the selected recipe version'));
    const beforeNodes = new Map(before.workflow.nodes.map((node) => [node.id, node]));
    const afterNodes = new Map(after.workflow.nodes.map((node) => [node.id, node]));
    const rows: LocalizedDiffRow[] = data.changes.map((change, index) => {
      const parts = change.path.split('/');
      const nodeId = parts[0] === 'nodes' ? parts[1] : undefined;
      const node = nodeId ? afterNodes.get(nodeId) ?? beforeNodes.get(nodeId) : undefined;
      const parameterKey = parts[2] === 'parameters' ? parts.slice(3).join('/') : undefined;
      const meta = node ? catalog.find((item) => item.type === node.type) : undefined;
      const parameter = parameterKey ? meta?.parameters.find((item) => item.name === parameterKey) : undefined;
      const typeChange = ['NodeAdded', 'NodeRemoved', 'NodeType'].includes(change.kind);
      const kindLabels: Record<string, string> = {
        NodeAdded: text('新增节点', 'Node added'), NodeRemoved: text('移除节点', 'Node removed'), NodeType: text('节点类型', 'Node type'), Parameter: text('参数变更', 'Parameter changed'),
        EdgeAdded: text('新增连线', 'Edge added'), EdgeRemoved: text('移除连线', 'Edge removed')
      };
      return {
        key: `${change.kind}-${change.path}-${index}`,
        kind: kindLabels[change.kind] ?? localizeStatus(change.kind) ?? change.kind,
        node: node ? `${node.name || meta?.displayName || localizeNodeType(node.type)} · ${node.id}`
          : nodeId ? text(`节点 ${nodeId}`, `Node ${nodeId}`) : '—',
        parameter: parameter?.label ?? parameterKey ?? (parts[2] === 'type' ? text('节点类型', 'Node type') : '—'),
        before: typeChange && change.before ? localizeNodeType(change.before) : displayDiffValue(change.before),
        after: typeChange && change.after ? localizeNodeType(change.after) : displayDiffValue(change.after)
      };
    });
    Modal.info({
      title: `${selected.name} V${from} → V${to}`,
      width: 980,
      content: <Table<LocalizedDiffRow> size="small" pagination={{ pageSize: 8 }} rowKey="key" dataSource={rows}
        locale={{ emptyText: text('没有影响执行语义的变更。', 'No changes affecting execution semantics.') }} scroll={{ x: 760 }} columns={[
          { title: text('变更', 'Change'), dataIndex: 'kind', width: 110 },
          { title: text('节点', 'Node'), dataIndex: 'node', width: 240, render: (value: string) => <Typography.Text title={value}>{value}</Typography.Text> },
          { title: text('参数', 'Parameter'), dataIndex: 'parameter', width: 150 },
          { title: text('旧值', 'Before'), dataIndex: 'before', render: (value: string) => <pre className="job-diff-value">{value}</pre> },
          { title: text('新值', 'After'), dataIndex: 'after', render: (value: string) => <pre className="job-diff-value">{value}</pre> }
        ]} />
    });
  });

  const lifecycleTag = (job: JobDescriptor) => {
    const latest = job.versions.find((v) => v.version === job.latestVersion);
    if (job.publishedVersion === job.latestVersion) return <Tag color="green">{text('生效', 'Active')} V{job.latestVersion}</Tag>;
    if (latest?.validation?.accepted) return <Tag color="blue">{text('已验证', 'Validated')}</Tag>;
    return <Tag>{text('草稿', 'Draft')}</Tag>;
  };

  const keyword = query.trim().toLowerCase();
  const visibleJobs = jobs.filter((job) => {
    const matches = `${job.name} ${job.id}`.toLowerCase().includes(keyword);
    return matches && (statusFilter === 'all' || (statusFilter === 'published' ? job.publishedVersion != null : job.publishedVersion !== job.latestVersion));
  });
  const filtered = Boolean(keyword || statusFilter !== 'all');
  const navItems: MenuProps['items'] = visibleJobs.map((job) => ({
    key: job.id,
    label: <span className="job-nav-recipe"><span className="job-nav-recipe-copy" title={job.name}><span>{job.name}</span></span>{lifecycleTag(job)}</span>
  }));
  const latestVersion = selected?.versions.find((version) => version.version === selected.latestVersion);
  const latestPublished = Boolean(selected && selected.publishedVersion === selected.latestVersion);
  const validated = Boolean(latestVersion?.validation?.accepted);
  const needsValidation = Boolean(selected && !validated);
  const canCreateRecipe = Boolean(name.trim() && workflow.nodes.length);
  const openRecipeCreate = () => {
    setName(workflow.name ?? ''); setDescription(''); setRecipeCreateOpen(true);
  };

  const bindingsRows = Object.entries(bindings).map(([target, source]) => ({
    target,
    source,
    resolved: resolved?.snapshot?.[source]
  }));

  const versions = selected ? [...selected.versions].reverse() : [];

  const versionRowMenu = (version: number, published: boolean, validationAccepted: boolean): MenuProps['items'] => [
    { key: 'base', label: text('载入基础版本到设计器', 'Load base version into designer'), onClick: () => loadBaseVersion(version) },
    { key: 'effective', label: text('载入有效版本到设计器', 'Load effective version into designer'), onClick: () => loadVersion(version) },
    { type: 'divider' },
    { key: 'rollback', label: text('回滚到此版本', 'Roll back to this version'), danger: true, disabled: published || !validationAccepted || !selected?.publishedVersion || version >= selected.publishedVersion, onClick: () => requestPublish(version, true) },
    { key: 'diff', label: text('与上一版本对比', 'Compare with previous version'), disabled: version <= 1, onClick: () => showDiff(version - 1, version) }
  ];

  const headingMenu: MenuProps['items'] = [
    { key: 'clone', label: text('复制配方', 'Clone recipe'), onClick: cloneRecipe },
    { key: 'load-effective', label: text(`载入当前生效版本${selected?.publishedVersion ? ` V${selected.publishedVersion}` : ''}`, `Load the currently active version${selected?.publishedVersion ? ` V${selected.publishedVersion}` : ''}`), disabled: !selected?.publishedVersion, onClick: () => selected?.publishedVersion && loadVersion(selected.publishedVersion) },
    { key: 'diff-latest', label: text('对比最近两个版本', 'Compare the two most recent versions'), disabled: !selected || selected.versions.length < 2, onClick: () => selected && showDiff(Math.max(1, selected.latestVersion - 1), selected.latestVersion) }
  ];

  // 点遮罩不关闭（防误触），但 X 与 Esc 始终可用：操作进行中若也关不掉，后端停滞时面板就成了死锁界面。
  const requestClose = () => {
    if (operationBusy) messageApi.warning(t('job.warn.closeWhileBusy'));
    onClose();
  };

  return <Modal open={open} width="min(1380px, calc(100vw - 32px))" title={text('配方管理', 'Recipe management')} className="job-manager-modal" style={{ top: 24 }}
    styles={{ body: { maxHeight: 'calc(100dvh - 140px)', overflowY: 'auto' } }} footer={null} onCancel={requestClose}
    mask={{ closable: false }} destroyOnHidden>
    {contextHolder}
    <div className="job-manager-toolbar">
      <div><strong>{text('配方工作台', 'Recipe workbench')}</strong><p>{text(`${jobs.length} 个配方 · ${jobs.filter((job) => job.publishedVersion != null).length} 个已发布配方`, `${jobs.length} recipes · ${jobs.filter((job) => job.publishedVersion != null).length} published recipes`)}</p></div>
      <Space wrap><Button onClick={() => void refresh()} loading={loading} disabled={busy}>{text('刷新列表', 'Refresh list')}</Button>
        <Button type="primary" onClick={openRecipeCreate} disabled={busy}>{text('新建配方', 'New recipe')}</Button></Space>
    </div>
    <div className="job-workflow-source"><span>{text('当前设计器工作流', 'Current designer workflow')}</span><strong>{workflow.name || workflow.id}</strong><span>{text(`${workflow.nodes.length} 个节点 · ${workflow.edges.length} 条连线`, `${workflow.nodes.length} nodes · ${workflow.edges.length} edges`)}</span>
      <small>{text('新建配方、保存新版本均使用当前工作流快照。', 'Creating a recipe and saving a new version both use the current workflow snapshot.')}</small></div>
    {loadError && <Alert type="error" showIcon title={loadError} action={<Button size="small" onClick={() => void refresh()}>{text('重试', 'Retry')}</Button>} />}
    <div className="job-grid">
      <section className="job-nav-column" aria-label={text('配方导航', 'Recipe navigation')}>
        <Input.Search allowClear value={query} onChange={(event) => setQuery(event.target.value)} placeholder={text('搜索配方名称', 'Search recipe name')} aria-label={text('搜索配方', 'Search recipes')} />
        <Segmented block size="small" value={statusFilter} onChange={(value) => setStatusFilter(value as typeof statusFilter)} options={[
          { value: 'all', label: text('全部', 'All') }, { value: 'draft', label: text('待发布', 'Pending publish') }, { value: 'published', label: text('已发布', 'Published') }
        ]} />
        <div className="job-nav-summary">{filtered ? text(`找到 ${visibleJobs.length} 条记录`, `Found ${visibleJobs.length} records`) : text(`${jobs.length} 条配方记录`, `${jobs.length} recipe records`)}{loading && <Spin size="small" />}</div>
        {filtered && selected && !visibleJobs.some((job) => job.id === selected.id) && <small className="job-nav-empty">{text('当前查看的配方不在筛选结果中。', 'The recipe being viewed is not in the filtered results.')}</small>}
        <Menu mode="inline" className="job-nav" aria-label={text('配方列表', 'Recipe list')} disabled={busy}
          selectedKeys={selectedId ? [selectedId] : []} items={navItems}
          onClick={({ key }) => {
            const job = jobs.find((item) => item.id === key);
            if (!job) return;
            setSelectedId(job.id); setTab('versions');
          }} />
        {!loading && navItems.length === 0 && <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={filtered ? text('没有匹配的配方', 'No matching recipes') : text('还没有配方', 'No recipes yet')}>
          {/* 未筛选时不重复给创建按钮：右侧空态与顶部各有一个入口，三处同名不同字更容易让人犹豫 */}
          {filtered && <Button onClick={() => { setQuery(''); setStatusFilter('all'); }}>{text('清空筛选', 'Clear filters')}</Button>}
        </Empty>}
        <div className="job-nav-guide"><strong>{text('创建到生产', 'Create to production')}</strong><span>{text('从当前工作流创建配方 → 数据集验证 → 发布 → 生产配置中选用', 'Create recipe from current workflow → dataset validation → publish → select in production configuration')}</span></div>
      </section>

      {/* 右列：草稿/生效状态 + 参数 / 版本 / 验证 / 发布记录 */}
      <section className="job-detail">
        {!selected?<div className="job-empty"><Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('选择左侧配方查看版本，或从当前工作流创建新配方', 'Select a recipe on the left to view its versions, or create a new recipe from the current workflow')}><Button type="primary" onClick={openRecipeCreate}>{text('从当前工作流创建配方', 'Create recipe from current workflow')}</Button></Empty></div>:<>
          {publishedPrompt?.id === selected.id && <Alert type="success" showIcon style={{ marginBottom: 10 }}
            title={text(`配方 ${publishedPrompt.name} V${publishedPrompt.version} 已发布，可进入生产环节`, `Recipe ${publishedPrompt.name} V${publishedPrompt.version} is published and ready for production`)}
            description={text('请选择下一步。设置本机作业只会生成未保存的生产配置草稿，不会自动启动；多工位下发仍需在下发工作区确认。', 'Choose the next step. Setting up a local job only creates an unsaved production configuration draft and does not start automatically; multi-station rollout still requires confirmation in the rollout workspace.')}
            action={<Space wrap>
              {onOpenProduction && <Button size="small" type="primary" onClick={() => onOpenProduction(selected.id, 'operator')}>{text('设为本机生产作业', 'Set as local production job')}</Button>}
              {onOpenProduction && <Button size="small" onClick={() => onOpenProduction(selected.id, 'deliveries')}>{text('打开多工位下发', 'Open multi-station rollout')}</Button>}
            </Space>} />}
          <div className="job-heading">
            <div>
              <strong>{selected.name}</strong>
              <Space wrap size={6} style={{ marginTop: 6 }}>
                <Tag color={selected.publishedVersion ? 'green' : 'default'}>{text('当前生效', 'Active')} {selected.publishedVersion ? `V${selected.publishedVersion}` : text('无', 'None')}</Tag>
                <Tag color={latestPublished ? 'green' : 'gold'}>{latestPublished ? text('最新版本', 'Latest version') : text('待发布草稿', 'Draft pending publish')} V{selected.latestVersion}</Tag>
                {selected.publishedVersion !== selected.latestVersion && <Tag color="orange">{text('草稿尚未生效', 'Draft not yet active')}</Tag>}
              </Space>
            </div>
            <Space wrap>
              <Button onClick={saveVersion} loading={busy} disabled={!canSaveSelectedVersion || !workflow.nodes.length} title={workflowMatchesSelectedRecipe ? text('使用当前配方工作流创建新的不可变版本', 'Create a new immutable version from the current recipe workflow') : text('先载入所选配方的基础版本，再编辑并保存', 'Load the base version of the selected recipe first, then edit and save')}>{text('保存草稿版本', 'Save draft version')}</Button>
              <Button onClick={runPublished} disabled={!selected.publishedVersion||!selected.publishedDependencyManifestHash}
                title={!selected.publishedVersion ? text('还没有已发布版本：先完成数据集验证并发布', 'No published version yet: complete dataset validation and publish first')
                  : !selected.publishedDependencyManifestHash ? text('已发布版本缺少依赖清单（旧版本），重新发布后才能运行', 'The published version has no dependency manifest (legacy version); republish before running')
                    : text('用当前已发布版本启动生产运行', 'Start a production run with the currently published version')}>{text('运行当前版本', 'Run active version')}</Button>
              <Dropdown menu={{ items: headingMenu }} trigger={['click']}><Button>{text('更多 ▾', 'More ▾')}</Button></Dropdown>
            </Space>
          </div>
          {baseWorkflowRecipeId === selected.id && baseWorkflowVersion === selected.latestVersion && baseWorkflowId && workflow.id !== baseWorkflowId && <Alert
            type="warning"
            showIcon
            title={text('当前画布不属于所选配方，已阻止保存新版本', 'The current canvas does not belong to the selected recipe; saving a new version is blocked')}
            description={<Space wrap>{text('配方基础工作流：', 'Recipe base workflow: ')}<Typography.Text code>{baseWorkflowId}</Typography.Text>{text('；当前画布：', '; current canvas: ')}<Typography.Text code>{workflow.id}</Typography.Text><Button size="small" onClick={() => void loadBaseVersion(selected.latestVersion)} disabled={busy}>{text(`载入 V${selected.latestVersion} 基础工作流`, `Load the V${selected.latestVersion} base workflow`)}</Button></Space>}
            style={{ marginBottom: 10 }}
          />}
          <div className="job-lifecycle">
            <Steps size="small" items={[
              { title: text(`V${selected.latestVersion} 已保存`, `V${selected.latestVersion} saved`), status: 'finish' },
              { title: validated ? text('验证通过', 'Validation passed') : text('数据集验证', 'Dataset validation'), status: validated ? 'finish' : latestPublished ? 'wait' : 'process' },
              { title: latestPublished ? text('已发布，可用于生产', 'Published and available for production') : text('发布生产', 'Publish to production'), status: latestPublished ? 'finish' : validated ? 'process' : 'wait' }
            ]} />
            <div className="job-next-action"><span>{latestPublished ? text(`生产使用已发布的 V${selected.publishedVersion}。修改后请保存为新草稿版本。`, `Production uses the published V${selected.publishedVersion}. After modifications, save a new draft version.`) : needsValidation ? text(`下一步：为 V${selected.latestVersion} 关联通过的数据集验证记录。`, `Next: link a passed dataset validation record to V${selected.latestVersion}.`) : text(`下一步：检查 V${selected.latestVersion} 的变更并确认发布。`, `Next: review the changes of V${selected.latestVersion} and confirm publishing.`)}</span>
              {!latestPublished && <Button type="primary" disabled={busy} onClick={() => { if (needsValidation) { setTab('validation'); void loadCandidates(selected.latestVersion); } else void requestPublish(selected.latestVersion); }}>{needsValidation ? text('去验证', 'Go to validation') : text(`发布 V${selected.latestVersion}`, `Publish V${selected.latestVersion}`)}</Button>}
            </div>
          </div>
          <Space.Compact style={{ width: '100%', marginBottom: 10 }}>
            <Space.Addon>{text('变更说明', 'Change note')}</Space.Addon>
            <Input value={note} onChange={e=>setNote(e.target.value)} placeholder={text('记录本次参数或流程修改（可选）', 'Describe this parameter or workflow change (optional)')} />
          </Space.Compact>

          <Tabs
            activeKey={tab}
            onChange={setTab}
            items={[
              {
                key: 'parameters',
                label: text('参数', 'Parameters'),
                children: (
                  <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
                    <Alert type="warning" showIcon title={text('草稿参数不会直接修改已发布版本', 'Draft parameters never modify published versions directly')} description={text('先保存参数草稿，再将节点参数映射到 recipe.*，解析预览后保存草稿版本。不可变版本会固化具体参数值和有效工作流哈希。', 'Save parameter drafts first, then map node parameters to recipe.*, resolve a preview, and save a draft version. Immutable versions freeze the concrete parameter values and the effective workflow hash.')} />
                    {parameterError && <Alert type="error" showIcon title={parameterError}
                      action={<Button size="small" disabled={busy} onClick={() => setParameterAttempt((attempt) => attempt + 1)}>{text('重试加载参数', 'Retry loading parameters')}</Button>} />}
                    {parameterLoading && <span><Spin size="small" /> {text('正在加载参数…', 'Loading parameters…')}</span>}
                    <div className="job-draft-grid job-draft-grid-single">
                      <div>
                        <ParameterDraft title={text('配方参数草稿', 'Recipe parameter draft')} rawText={recipeParams} onChange={setRecipeParams} disabled={busy || parameterLoading || Boolean(parameterError)} />
                        <Button style={{marginTop:6}} disabled={busy || parameterLoading || Boolean(parameterError)} onClick={saveRecipeParameters}>{text('保存配方参数', 'Save recipe parameters')}</Button>
                      </div>
                    </div>
                    <Divider titlePlacement="left" style={{ margin: 0 }}>{text('配方参数绑定', 'Recipe parameter bindings')}</Divider>
                    <Space wrap>
                    <Select disabled={busy || parameterLoading || Boolean(parameterError) || !workflowMatchesSelectedRecipe} showSearch placeholder={text('节点参数', 'Node parameter')} style={{width:280}} value={bindingTarget}
                      onChange={(value) => { setBindingTarget(value); setBindingKey(value.slice(value.lastIndexOf('.') + 1)); }} options={bindingTargets}/>
                    <Input disabled={busy || parameterLoading || Boolean(parameterError) || !workflowMatchesSelectedRecipe} style={{width:190}} value={bindingKey} onChange={e=>setBindingKey(e.target.value)} placeholder={text('配方参数名', 'Recipe parameter name')}/>
                    <Button disabled={busy || parameterLoading || Boolean(parameterError) || !workflowMatchesSelectedRecipe || !bindingTarget || !bindingKey.trim()} onClick={promoteBinding}>{text('设为配方可调参数', 'Set as recipe tunable parameter')}</Button>
                    <Button type="primary" disabled={busy || parameterLoading || Boolean(parameterError) || !workflowMatchesSelectedRecipe} onClick={resolveBindings}>{text('解析预览', 'Resolve preview')}</Button>{resolved&&<Button disabled={busy} onClick={()=>void workflowImport.load({ label: text('载入参数绑定后的有效工作流', 'Load the effective workflow with parameter bindings'), workflow: resolved.effectiveWorkflow })}>{text('加载有效版本到设计器', 'Load effective version into designer')}</Button>}
                    </Space>
                    <Table size="small" pagination={false} rowKey="target" dataSource={bindingsRows} locale={{ emptyText: text('尚未配置绑定', 'No bindings configured yet') }} columns={[
                    {title:text('工作流参数', 'Workflow parameter'),dataIndex:'target',render:(value:string)=><Space direction="vertical" size={0}><span>{bindingTargets.find((item)=>item.value===value)?.label??value}</span><Typography.Text type="secondary" code>{value}</Typography.Text></Space>},
                      {title:text('参数来源', 'Source'),dataIndex:'source',render:(v:string)=><Tag color="purple">{v}</Tag>},
                      {title:text('解析后的有效值', 'Resolved effective value'),render:(_,r)=><code className="job-draft-nested">{r.resolved === undefined ? '—' : JSON.stringify(r.resolved)}</code>},
                      {title:'',width:80,render:(_,r)=><Button size="small" danger disabled={busy || parameterLoading || Boolean(parameterError)} onClick={()=>setBindings(x=>{const n={...x};delete n[r.target];return n})}>{text('移除', 'Remove')}</Button>}
                    ]} />
                    {resolved&&<Alert type="success" showIcon title={`Resolved effective hash ${resolved.effectiveWorkflowHash.slice(0,16)}…`} description={<span>Base {resolved.baseWorkflowHash.slice(0,12)}… · {resolved.bindingCount} bindings · Frozen snapshot: <code>{JSON.stringify(resolved.snapshot)}</code></span>}/>}
                  </Space>
                )
              },
              {
                key: 'versions',
                label: text('版本', 'Versions'),
                children: (
                  <Table size="small" scroll={{ x: 980 }} pagination={false} rowKey="version" dataSource={versions} locale={{ emptyText: text('暂无版本', 'No versions yet') }} columns={[
                    {title:text('版本', 'Version'),width:110,render:(_,r)=>r.published?<Tag color="green">{text(`V${r.version} 生效`, `V${r.version} active`)}</Tag>:r.version===selected.latestVersion?<Tag color="gold">{text(`V${r.version} 草稿`, `V${r.version} draft`)}</Tag>:<Tag>V{r.version}</Tag>},
                    {title:text('生命周期', 'Lifecycle'),width:110,render:(_,r)=>r.published?<Tag color="green">{text('已发布', 'Published')}</Tag>:r.validation?.accepted?<Tag color="blue">{text('已验证', 'Validated')}</Tag>:r.validation?<Tag color="red">{text('未通过', 'Rejected')}</Tag>:<Tag>{text('草稿', 'Draft')}</Tag>},
                    {title:text('验证', 'Validation'),width:190,render:(_,r)=>r.validation?<span>{r.validation.accepted?text('通过', 'Passed'):text('失败', 'Failed')}{typeof r.validation.summary?.accuracy === 'number' ? ` · ${(r.validation.summary.accuracy*100).toFixed(2)}%` : ''}</span>:text('未关联验证', 'Validation not linked')},
                    {title:text('创建时间', 'Created'),dataIndex:'createdAt',width:165,render:(v:string)=>new Date(v).toLocaleString('zh-CN')},
                    {title:text('绑定数', 'Bindings'),width:80,render:(_,r)=>r.bindingCount?<Tag color="purple">{r.bindingCount}</Tag>:'—'},
                    {title:text('变更说明', 'Change note'),dataIndex:'note'},
                    {title:text('操作', 'Actions'),width:210,fixed:'right',render:(_,r)=><Space size={4}>
                      <Button size="small" onClick={()=>openVersionValidation(r.version)} disabled={!onOpenValidation || busy}>{text('验证', 'Validate')}</Button>
                      <Button size="small" type="primary" onClick={()=>void requestPublish(r.version)} disabled={r.published||!r.validation?.accepted}>{text('发布', 'Publish')}</Button>
                      <Dropdown menu={{ items: versionRowMenu(r.version, r.published, !!r.validation?.accepted) }} trigger={['click']}><Button size="small">{text('更多 ▾', 'More ▾')}</Button></Dropdown>
                    </Space>}
                  ]}/>
                )
              },
              {
                key: 'validation',
                label: text('验证', 'Validation'),
                children: (
                  <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
                    <Alert type="info" showIcon title={text('验证记录必须先于发布', 'Validation records must precede publishing')} description={text('发布前需要将该版本的不可变工作流哈希关联到一次已完成且通过策略的数据集验证。验证只认可哈希完全一致的记录。', 'Before publishing, link the immutable workflow hash of this version to a completed dataset validation that passed the policy. Only records with an exactly matching hash are accepted.')} />
                    <Space wrap>
                      <span>{text('目标版本', 'Target version')}</span>
                      <Select
                        style={{ width: 150 }}
                        value={candidatesVersion ?? selected.latestVersion}
                        onChange={(value) => loadCandidates(value)}
                        options={versions.map((v) => ({ value: v.version, label: v.published ? text(`V${v.version}（生效）`, `V${v.version} (active)`) : v.version === selected.latestVersion ? text(`V${v.version}（草稿）`, `V${v.version} (draft)`) : `V${v.version}` }))}
                      />
                      <Button onClick={() => loadCandidates(candidatesVersion ?? selected.latestVersion)} loading={busy}>{text('查询可用验证记录', 'Query available validation records')}</Button>
                      <Button type="primary" disabled={!onOpenValidation || busy}
                        onClick={() => openVersionValidation(candidatesVersion ?? selected.latestVersion)}>
                        {text('对此版本运行数据集验证', 'Run dataset validation for this version')}
                      </Button>
                      {!!candidates.length && <Button type="primary" onClick={() => linkCandidate(candidatesVersion ?? selected.latestVersion, candidates[0].validationRunId)} loading={busy}>{text('关联最佳记录', 'Link best record')}</Button>}
                    </Space>
                    <Table
                      size="small"
                      rowKey="validationRunId"
                      pagination={false}
                      dataSource={candidates}
                      locale={{ emptyText: candidatesVersion
                        ? <div style={{ display: 'grid', gap: 6, justifyItems: 'center' }}>
                          <span>{text('没有与该版本哈希匹配的已完成验证记录。', 'No completed validation records match this version hash.')}</span>
                          {onOpenValidation && <Button size="small" type="primary" ghost onClick={() => onOpenValidation()}>{text('打开数据集验证', 'Open dataset validation')}</Button>}
                        </div>
                        : text('点击“查询可用验证记录”列出候选', 'Click "Query available validation records" to list candidates') }}
                      columns={[
                        { title: text('验证运行', 'Validation run'), dataIndex: 'validationRunId', render: (v: string) => <Typography.Text code>{v.slice(0, 16)}…</Typography.Text> },
                        { title: text('数据集', 'Dataset'), dataIndex: 'datasetId', width: 180 },
                        { title: text('完成时间', 'Completed'), dataIndex: 'completedAt', width: 170, render: (v: string | null) => v ? new Date(v).toLocaleString('zh-CN') : '—' },
                        { title: text('准确率', 'Accuracy'), width: 100, render: (_, r) => typeof r.summary.accuracy === 'number' ? `${(r.summary.accuracy * 100).toFixed(2)}%` : '-' },
                        { title: text('误检 / 漏检', 'False OK / false NG'), width: 120, render: (_, r) => `${r.summary.falseOk} / ${r.summary.falseNg}` },
                        { title: '', width: 80, render: (_, r) => <Button size="small" type="primary" onClick={() => linkCandidate(candidatesVersion ?? selected.latestVersion, r.validationRunId)} loading={busy}>{text('关联', 'Link')}</Button> }
                      ]}
                    />
                    <Divider titlePlacement="left" style={{ margin: 0 }}>{text('运行时依赖', 'Runtime dependencies')}</Divider>
                    <Space wrap>
                      <Button onClick={validateDependencies} disabled={!selected.publishedVersion||!selected.publishedDependencyManifestHash} loading={busy}>{text('校验依赖', 'Validate dependencies')}</Button>
                      {selected.publishedDependencyManifestHash && <Typography.Text type="secondary">{text(`生效清单 ${selected.publishedDependencyManifestHash.slice(0, 16)}…`, `Active manifest ${selected.publishedDependencyManifestHash.slice(0, 16)}…`)}</Typography.Text>}
                    </Space>
                    {dependency && <Alert
                      type={dependency.compatible ? 'success' : 'error'}
                      showIcon
                      title={dependency.compatible ? text('运行时依赖一致', 'Runtime dependencies match') : text('运行时依赖发生变化', 'Runtime dependencies have changed')}
                      description={dependency.compatible ? undefined : (
                        <ul style={{ margin: 0, paddingLeft: 18 }}>
                          {dependency.drifts.slice(0, 8).map((drift, index) => <li key={`${drift.id}-${index}`}>{drift.kind} · {drift.id}：{drift.message}</li>)}
                        </ul>
                      )}
                    />}
                  </Space>
                )
              },
              {
                key: 'publications',
                label: text('发布记录', 'Publication history'),
                children: (
                  <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
                    <Space wrap>
                      <Button onClick={runPublished} disabled={!selected.publishedVersion||!selected.publishedDependencyManifestHash}>{text('运行当前版本', 'Run active version')}</Button>
                      <Typography.Text type="secondary">{text(`生产运行只使用当前生效版本（V${selected.publishedVersion ?? '—'}）。`, `Production runs only use the currently active version (V${selected.publishedVersion ?? '—'}).`)}</Typography.Text>
                    </Space>
                    {selected.publicationHistory.length
                      ? <div className="publication-history">{[...selected.publicationHistory].reverse().map((e,i)=><Tag key={`${e.at}-${i}`} color={e.action==='Rollback'?'orange':'blue'}>{e.action==='Rollback'?text('回滚', 'Roll back'):text('发布', 'Publish')} V{e.version} · {new Date(e.at).toLocaleString('zh-CN')}</Tag>)}</div>
                      : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('尚无发布记录', 'No publication records yet')} />}
                  </Space>
                )
              }
            ]}
          />
        </>}
      </section>
    </div>
    <Modal open={cloneDraft.open} title={text('复制配方', 'Clone recipe')} okText={text('复制', 'Clone')} cancelText={text('取消', 'Cancel')} width={460} confirmLoading={busy}
      onCancel={() => { if (!busy) setCloneDraft({ open: false, name: '' }); }}
      onOk={() => { if (!busy && cloneDraft.name.trim()) void submitClone(); }}
      okButtonProps={{ disabled: !cloneDraft.name.trim() || busy }} destroyOnHidden>
      <Form layout="vertical">
        <Form.Item label={text('新配方名称', 'New recipe name')} required extra={selected ? text(`源配方：${selected.name}（${selected.id}）`, `Source recipe: ${selected.name} (${selected.id})`) : undefined}>
          <Input aria-label={text('新配方名称', 'New recipe name')} autoFocus value={cloneDraft.name} disabled={busy}
            onChange={(event) => setCloneDraft((current) => ({ ...current, name: event.target.value }))} />
        </Form.Item>
      </Form>
    </Modal>
    <Modal open={recipeCreateOpen} title={text('从当前工作流创建配方', 'Create recipe from the current workflow')} okText={text('创建配方', 'Create recipe')} cancelText={text('取消', 'Cancel')} width={620} confirmLoading={busy}
      okButtonProps={{ disabled: !canCreateRecipe }} closable={!busy} mask={{ closable: !busy }} keyboard={!busy}
      onCancel={() => { if (!busy) setRecipeCreateOpen(false); }} onOk={() => { if (canCreateRecipe && !busy) void createRecipe(); }} destroyOnHidden>
      <Alert type={workflow.nodes.length ? 'info' : 'warning'} showIcon
        title={workflow.nodes.length ? text(`工作流来源：${workflow.name || workflow.id}`, `Workflow source: ${workflow.name || workflow.id}`) : text('当前工作流为空', 'The current workflow is empty')}
        description={workflow.nodes.length ? text(`${workflow.nodes.length} 个节点 · ${workflow.edges.length} 条连线。创建后保存为 V1 草稿，验证并发布后才能用于生产。`, `${workflow.nodes.length} nodes · ${workflow.edges.length} edges. After creation it is saved as a V1 draft and can only be used in production after validation and publishing.`) : text('请先在设计器添加节点或选择模板。', 'Add nodes in the designer or select a template first.')} />
      <Form layout="vertical" className="job-recipe-form">
        <Form.Item label={text('配方名称', 'Recipe name')} required><Input aria-label={text('配方名称', 'Recipe name')} value={name} disabled={busy} placeholder={text('例如：外观标准检测', 'e.g. Appearance standard inspection')} onChange={(event) => setName(event.target.value)} /></Form.Item>
        <Form.Item label={text('说明', 'Description')}><Input.TextArea aria-label={text('配方说明', 'Recipe description')} value={description} disabled={busy} rows={2} placeholder={text('说明适用工况或检测要求（可选）', 'Describe the applicable conditions or inspection requirements (optional)')} onChange={(event) => setDescription(event.target.value)} /></Form.Item>
      </Form>
    </Modal>
    {open && publicationTarget && <RecipePublicationDialog key={`${publicationTarget.jobId}:${publicationTarget.version}:${publicationTarget.rollback}`}
      target={publicationTarget} onCancel={() => { setPublicationTarget(undefined); void refresh(); }} onPublished={(job) => {
        setPublicationTarget(undefined);
        setPublishedPrompt({ id: job.id, name: job.name, version: job.publishedVersion ?? job.latestVersion });
        void messageApi.success(text(`配方 ${job.name} 已生效 → V${job.publishedVersion}`, `Recipe ${job.name} is now active → V${job.publishedVersion}`));
        void refresh();
      }} />}
  </Modal>;
}
