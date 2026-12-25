import { useCallback, useEffect, useEffectEvent, useMemo, useRef, useState } from 'react';
import { Alert, Button, Card, Drawer, Form, Input, message, Popconfirm, Select, Space, Table, Tag, Typography } from 'antd';
import type { PrepareWorkflowChange, PreparedWorkflowChange } from '../hooks/useWorkflowChanges';
import type {
  ExtractWorkflowModuleResult, WorkflowModuleDescriptor, WorkflowModuleVersion, WorkflowPayload
} from '../domain/types';
import { apiJson, apiJsonResult } from '../services/apiClient';
import { ai, apiUrl, modules as moduleEndpoints } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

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

type Props = {
  open: boolean;
  onClose: () => void;
  currentWorkflow: WorkflowPayload;
  selectedNodeId?: string;
  selectedNodeType?: string;
  prepareWorkflowChange: PrepareWorkflowChange;
  onInsertModule: (version: WorkflowModuleVersion) => void;
  onUpgradeSelected: (version: WorkflowModuleVersion) => void;
};

export default function WorkflowModulePanel(props: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [modules, setModules] = useState<WorkflowModuleDescriptor[]>([]);
  // R12（2026-10-12 复审）：列表接口只返回摘要（每模块仅最新版本）——完整版本集合按需拉取。
  const [detailCache, setDetailCache] = useState<Record<string, WorkflowModuleDescriptor>>({});
  const [selectedNodes, setSelectedNodes] = useState<string[]>([]);
  const [moduleId, setModuleId] = useState('locate-part');
  const [name, setName] = useState(text('定位工件', 'Locate part'));
  const [description, setDescription] = useState(text('可复用定位子流程', 'Reusable locating sub-flow'));
  const [note, setNote] = useState(text('初始可复用模块', 'Initial reusable module'));
  const [activeModuleId, setActiveModuleId] = useState<string>();
  const [activeVersion, setActiveVersion] = useState<number>();
  const [editingModuleId, setEditingModuleId] = useState<string>();
  const [saving, setSaving] = useState(false);
  const [aiRequirement, setAiRequirement] = useState('');
  const [aiLoading, setAiLoading] = useState(false);
  const [aiResult, setAiResult] = useState<TemplateRecommendResponse | null>(null);
  const [messageApi, contextHolder] = message.useMessage();
  const active = useRef(false);
  const operation = useRef<{ controller: AbortController; change?: PreparedWorkflowChange } | undefined>(undefined);
  const editingOwner = useRef<PreparedWorkflowChange | undefined>(undefined);
  const catalogGeneration = useRef(0);
  const catalogAbort = useRef<AbortController | undefined>(undefined);
  useEffect(() => {
    active.current = props.open;
    setSaving(false);
    return () => {
      active.current = false;
      catalogGeneration.current += 1; catalogAbort.current?.abort();
      operation.current?.controller.abort(); operation.current?.change?.cancel(); operation.current = undefined;
      editingOwner.current?.cancel(); editingOwner.current = undefined;
    };
  }, [props.open]);

  const refresh = async () => {
    const generation = ++catalogGeneration.current;
    catalogAbort.current?.abort();
    const controller = new AbortController(); catalogAbort.current = controller;
    const timeout = setTimeout(() => controller.abort(), 15_000);
    try {
      const data = await apiJson<WorkflowModuleDescriptor[]>(apiUrl('modules'), { signal: controller.signal, errorLabel: text('模块列表加载失败', 'Module list loading failed') });
      if (!active.current || generation !== catalogGeneration.current || controller.signal.aborted) return;
      if (!Array.isArray(data)) throw new Error(text('模块列表响应无效', 'Invalid module list response'));
      setModules(data); setDetailCache({});
      setActiveModuleId((current) => data.some((item) => item.id === current) ? current : data[0]?.id);
      if (!activeModuleId && data.length) setActiveVersion(data[0].latestVersion);
    } catch (error) {
      if (active.current && generation === catalogGeneration.current) void messageApi.error(`${text('模块列表刷新失败：', 'Module list refresh failed: ')}${controller.signal.aborted ? text('读取超时', 'Read timed out') : error instanceof Error ? error.message : text('网络不可达', 'Unreachable')}`);
    } finally { clearTimeout(timeout); }
  };

  const initializeOnOpen = useEffectEvent(() => {
    void refresh();
    if (props.selectedNodeId) setSelectedNodes([props.selectedNodeId]);
  });
  useEffect(() => { if (props.open) initializeOnOpen(); }, [props.open]);

  // R12：选中模块后按需拉取详情（完整版本集合、端口与哈希）；摘要先渲染（仅最新版本），
  // 详情到达后无缝替换——列表接口因此不必为每个模块反序列化全部历史版本。
  useEffect(() => {
    if (!props.open || !activeModuleId || detailCache[activeModuleId]) return;
    let cancelled = false;
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 15_000);
    void (async () => {
      try {
        const detail = await apiJson<WorkflowModuleDescriptor>(moduleEndpoints.byId(activeModuleId), { signal: controller.signal, errorLabel: text('模块详情加载失败', 'Module detail loading failed') });
        if (!cancelled && !controller.signal.aborted && detail?.id === activeModuleId && Array.isArray(detail.versions)) setDetailCache((current) => ({ ...current, [activeModuleId]: detail }));
      } catch { /* 详情加载失败：退回摘要（仅最新版本），下次打开/切换重试 */ }
      finally { clearTimeout(timeout); }
    })();
    return () => { cancelled = true; controller.abort(); clearTimeout(timeout); };
  }, [props.open, activeModuleId, detailCache, text]);

  const activeModule = (activeModuleId ? detailCache[activeModuleId] : undefined) ?? modules.find((x) => x.id === activeModuleId);
  const version = activeModule?.versions.find((x) => x.version === activeVersion) ?? activeModule?.versions[0];
  const selectedCallParameters = useMemo(() => {
    const selected = props.currentWorkflow.nodes.find((x) => x.id === props.selectedNodeId);
    return selected?.type === 'module.call' ? selected.parameters : undefined;
  }, [props.currentWorkflow, props.selectedNodeId]);

  const begin = (change?: PreparedWorkflowChange) => {
    if (!active.current || operation.current) return undefined;
    const value = { controller: new AbortController(), change };
    operation.current = value; setSaving(true);
    return value;
  };
  const finish = (value: NonNullable<typeof operation.current>) => {
    value.change?.cancel();
    if (operation.current === value) { operation.current = undefined; if (active.current) setSaving(false); }
  };
  const openVersion = async (value: WorkflowModuleVersion) => {
    const action = begin(props.prepareWorkflowChange(text('打开模块内部工作流', 'Open module internal workflow')));
    if (!action) return;
    try {
      const applied = await action.change!.apply(value.workflow);
      if (!active.current || operation.current !== action || !applied) return;
      editingOwner.current?.cancel();
      editingOwner.current = props.prepareWorkflowChange(text('保存模块版本', 'Save module version'));
      setEditingModuleId(value.moduleId); setNote(text(`从 V${value.version} 更新 ${value.moduleId}`, `Update ${value.moduleId} from V${value.version}`));
      void messageApi.success(text('已将模块内部节点加载到设计器', 'Module internal nodes loaded into the designer'));
    } finally { finish(action); }
  };
  const extract = async () => {
    if (!selectedNodes.length) return messageApi.warning(text('请先选择要提取的节点', 'Select the nodes to extract first'));
    const action = begin(props.prepareWorkflowChange(text('提取模块并替换节点', 'Extract module and replace nodes'), 'edit'));
    if (!action) return;
    let rejected = false;
    const timeout = setTimeout(() => action.controller.abort(), 20_000);
    try {
      const outcome = await apiJsonResult<ExtractWorkflowModuleResult>(apiUrl('modules/extract'), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, signal: action.controller.signal,
        body: JSON.stringify({ workflow: props.currentWorkflow, selectedNodeIds: selectedNodes, id: moduleId, name, description, note }),
        errorLabel: text('提取模块失败', 'Module extraction failed')
      });
      if (!active.current || operation.current !== action) return;
      if (!outcome.ok) { rejected = outcome.status < 500; throw new Error(outcome.message); }
      const result = outcome.data;
      if (!active.current || operation.current !== action || action.controller.signal.aborted) return;
      if (result?.module?.id !== moduleId || result.version?.moduleId !== moduleId || !Number.isInteger(result.version.version)) throw new Error(text('模块提取响应与提交对象不匹配', 'Module extraction response does not match the submitted object'));
      const applied = await action.change!.apply(result.replacementWorkflow);
      if (!active.current || operation.current !== action) return;
      setActiveModuleId(result.module.id); setActiveVersion(result.version.version);
      await refresh();
      if (!active.current || operation.current !== action) return;
      if (applied) void messageApi.success(text(`已创建 ${result.module.name} V${result.version.version} 并替换所选节点`, `Created ${result.module.name} V${result.version.version} and replaced the selected nodes`));
      else void messageApi.warning(text('模块已创建，但设计器未应用替换；当前编辑已保留，可从模块库查看新模块。', 'The module was created, but the designer did not apply the replacement; the current edit is preserved and the new module is available in the module library.'));
    } catch (error) {
      if (active.current && operation.current === action) void messageApi.error(`${rejected ? text('提取失败：', 'Extraction failed: ') : text('提取结果未确认，请核对模块库后再操作。', 'Extraction result unconfirmed; check the module library before retrying.')}${error instanceof Error ? error.message : ''}`);
    } finally { clearTimeout(timeout); finish(action); }
  };
  const saveVersion = async () => {
    if (!editingModuleId || !editingOwner.current?.isSameDocument()) return messageApi.warning(text('设计器文档已切换，请先重新打开要编辑的模块版本', 'The designer document has changed; reopen the module version you want to edit first'));
    const action = begin();
    if (!action) return;
    let rejected = false;
    const timeout = setTimeout(() => action.controller.abort(), 20_000);
    try {
      const outcome = await apiJsonResult<WorkflowModuleVersion>(moduleEndpoints.versions(editingModuleId), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, signal: action.controller.signal,
        body: JSON.stringify({ workflow: props.currentWorkflow, note }),
        errorLabel: text('保存模块版本失败', 'Module version save failed')
      });
      if (!active.current || operation.current !== action) return;
      if (!outcome.ok) { rejected = outcome.status < 500; throw new Error(outcome.message); }
      const data = outcome.data;
      if (!active.current || operation.current !== action || action.controller.signal.aborted) return;
      if (data?.moduleId !== editingModuleId || !Number.isInteger(data.version)) throw new Error(text('模块保存响应与提交对象不匹配', 'Module save response does not match the submitted object'));
      await refresh();
      if (!active.current || operation.current !== action) return;
      setActiveModuleId(editingModuleId); setActiveVersion(data.version);
      void messageApi.success(text(`已保存 ${editingModuleId} V${data.version}`, `Saved ${editingModuleId} V${data.version}`));
    } catch (error) {
      if (active.current && operation.current === action) void messageApi.error(`${rejected ? text('模块版本保存失败：', 'Module version save failed: ') : text('模块版本保存未确认，请核对版本列表后再操作。', 'Module version save unconfirmed; check the version list before retrying.')}${error instanceof Error ? error.message : ''}`);
    } finally { clearTimeout(timeout); finish(action); }
  };

  const runAiRecommend = async () => {
    const requirement = aiRequirement.trim();
    if (!requirement) {
      void messageApi.warning(text('请输入需求描述', 'Please enter a requirement'));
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
      if (active.current) setAiResult(res);
    } catch (error) {
      if (active.current) void messageApi.error(error instanceof Error ? error.message : text('AI 推荐失败', 'AI recommendation failed'));
    } finally {
      if (active.current) setAiLoading(false);
    }
  };

  // 版本号不再写死在标题里（此前与顶栏 V{APP_VERSION} 互相矛盾）：产品版本只有一个来源。
  return <Drawer open={props.open} onClose={props.onClose} width="min(1080px, 96vw)" title={text('可复用模块', 'Reusable modules')}>
    {contextHolder}
    <Typography.Paragraph type="secondary">
      {text('将稳定的节点组封装为带类型端口的模块。模块调用会固定到不可变的版本和哈希；修改模块不会自动升级现有配方。', 'Encapsulate stable node groups as modules with typed ports. Module calls are pinned to an immutable version and hash; modifying a module does not automatically upgrade existing recipes.')}
    </Typography.Paragraph>
    <Card size="small" style={{ marginBottom: 12 }} title={text('AI 推荐模板 / 子流程（只读）', 'AI Recommend Templates / Sub-flows (Read-only)')}>
      <Space direction="vertical" style={{ width: '100%' }} size="small">
        <Space.Compact style={{ width: '100%' }}>
          <Input
            data-testid="ai-module-recommend-input"
            value={aiRequirement}
            onChange={(e) => setAiRequirement(e.target.value)}
            onPressEnter={() => void runAiRecommend()}
            placeholder={text('描述检测或子流程需求，例如：工件定位与轮廓提取', 'Describe inspection or sub-flow requirement, e.g. part locating & contour extraction')}
          />
          <Button
            type="primary"
            ghost
            data-testid="ai-module-recommend-btn"
            loading={aiLoading}
            onClick={() => void runAiRecommend()}
          >
            {text('AI 推荐模板 / 子流程', 'AI Recommend Templates / Sub-flows')}
          </Button>
        </Space.Compact>

        {aiResult && (
          <div data-testid="ai-module-recommend-result">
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
            {aiResult.modules.length > 0 && (
              <div style={{ marginBottom: 8 }}>
                <Typography.Text strong>{text('推荐可复用子流程模块', 'Recommended Reusable Modules')}</Typography.Text>
                <Space direction="vertical" style={{ width: '100%', marginTop: 6 }} size="small">
                  {aiResult.modules.map((mod) => (
                    <Card key={mod.moduleId} size="small" data-testid={`ai-module-rec-${mod.moduleId}`}>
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
                      {mod.parameterAdaptations.length > 0 && (
                        <div style={{ marginTop: 4 }}>
                          <Typography.Text type="secondary">{text('参数适配建议', 'Parameter adaptations')}: </Typography.Text>
                          {mod.parameterAdaptations.map((p) => <Tag key={p} color="orange">{p}</Tag>)}
                        </div>
                      )}
                    </Card>
                  ))}
                </Space>
              </div>
            )}
            {aiResult.templates.length > 0 && (
              <div>
                <Typography.Text strong>{text('关联工程模板', 'Related Engineering Templates')}</Typography.Text>
                <Space direction="vertical" style={{ width: '100%', marginTop: 6 }} size="small">
                  {aiResult.templates.map((tpl) => (
                    <Card key={tpl.templateId} size="small" data-testid={`ai-module-tpl-rec-${tpl.templateId}`}>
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
                    </Card>
                  ))}
                </Space>
              </div>
            )}
          </div>
        )}
      </Space>
    </Card>
    <div className="module-grid">
      <section className="module-card">
        <h3>{text('从当前工作流提取', 'Extract from current workflow')}</h3>
        <Form layout="vertical" size="small">
          <Form.Item label={text('模块 ID', 'Module ID')}><Input value={moduleId} onChange={(e) => setModuleId(e.target.value)} /></Form.Item>
          <Form.Item label={text('名称', 'Name')}><Input value={name} onChange={(e) => setName(e.target.value)} /></Form.Item>
          <Form.Item label={text('说明', 'Description')}><Input value={description} onChange={(e) => setDescription(e.target.value)} /></Form.Item>
          <Form.Item label={text('变更说明', 'Change note')}><Input value={note} onChange={(e) => setNote(e.target.value)} /></Form.Item>
        </Form>
        <Table
          size="small" rowKey="id" pagination={false} dataSource={props.currentWorkflow.nodes}
          rowSelection={{ selectedRowKeys: selectedNodes, onChange: (keys) => setSelectedNodes(keys.map(String)) }}
          columns={[
            { title: text('节点', 'Node'), dataIndex: 'name', render: (v: unknown, row: WorkflowPayload['nodes'][number]) => String(v ?? row.id) },
            { title: text('类型', 'Type'), dataIndex: 'type', width: 190 },
          ]}
        />
        <Popconfirm
          title={text('用模块替换所选节点', 'Replace selected nodes with a module')}
          description={text('画布上选中的节点及其连线会被替换为新模块调用，原节点配置不再保留。', 'The selected nodes and their connections on the canvas will be replaced by a new module call; the original node configuration will not be kept.')}
          okText={text('替换', 'Replace')} cancelText={text('取消', 'Cancel')}
          onConfirm={extract}>
          <Button type="primary" style={{ marginTop: 12 }} loading={saving}>{text('提取模块并替换所选节点', 'Extract module and replace nodes')}</Button>
        </Popconfirm>
      </section>

      <section className="module-card">
        <h3>{text('模块库', 'Module library')}</h3>
        <Space wrap>
          <Select style={{ width: 240 }} value={activeModuleId} onChange={(id) => { setActiveModuleId(id); const m=modules.find(x=>x.id===id); setActiveVersion(m?.latestVersion); }} options={modules.map(x => ({ value:x.id,label:`${x.name} · ${x.id}` }))} />
          <Select style={{ width: 110 }} value={version?.version} onChange={setActiveVersion} options={(activeModule?.versions ?? []).map(x => ({ value:x.version,label:`V${x.version}` }))} />
          <Button onClick={refresh}>{text('刷新', 'Refresh')}</Button>
        </Space>
        {version ? <>
          <div className="module-summary">
            <Tag color="blue">V{version.version}</Tag><Tag>{version.inputs.length}{text(' 个输入', ' inputs')}</Tag><Tag>{version.outputs.length}{text(' 个输出', ' outputs')}</Tag><Tag color="purple">{version.parameters.length}{text(' 个参数', ' parameters')}</Tag>
            <code title={version.moduleHash}>{version.moduleHash.slice(0, 12)}…</code>
          </div>
          <Typography.Paragraph>{activeModule?.description || '—'}</Typography.Paragraph>
          <Table size="small" pagination={false} rowKey="name" dataSource={version.inputs} columns={[{title:text('输入','Input'),dataIndex:'name'},{title:text('类型','Type'),dataIndex:'dataType',width:110},{title:text('映射到','Mapped to'),render:(_,r)=>`${r.internalNodeId}.${r.internalPort}`}]} />
          <Table size="small" pagination={false} rowKey="name" dataSource={version.outputs} columns={[{title:text('输出','Output'),dataIndex:'name'},{title:text('类型','Type'),dataIndex:'dataType',width:110},{title:text('映射自','Mapped from'),render:(_,r)=>`${r.internalNodeId}.${r.internalPort}`}]} />
          <Space wrap style={{ marginTop: 12 }}>
            <Button type="primary" onClick={() => props.onInsertModule(version)}>{text('插入', 'Insert')} V{version.version}</Button>
            <Button disabled={saving} onClick={() => void openVersion(version)}>{text('在设计器中打开模块内部', 'Open module internals in the designer')}</Button>
            <Button disabled={editingModuleId !== version.moduleId || !editingOwner.current?.isSameDocument()} loading={saving} onClick={saveVersion}>{text('将设计器内容另存为新版本', 'Save designer content as a new version')}</Button>
            <Button
              disabled={props.selectedNodeType !== 'module.call' || selectedCallParameters?.moduleId !== version.moduleId || Number(selectedCallParameters?.moduleVersion) === version.version}
              onClick={() => props.onUpgradeSelected(version)}
            >{text('将所选模块调用升级到', 'Upgrade the selected module call to')} V{version.version}</Button>
          </Space>
          <div className="module-immutability-note">{text('现有模块调用保持版本固定；升级是一次显式编辑，会改变父工作流的语义哈希。', 'Existing module calls stay pinned to their version; upgrading is an explicit edit that changes the semantic hash of the parent workflow.')}</div>
        </> : <Typography.Text type="secondary">{text('暂无可复用模块。', 'No reusable modules yet.')}</Typography.Text>}
      </section>
    </div>
  </Drawer>;
}
