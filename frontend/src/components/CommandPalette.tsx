import { useEffect, useMemo, useRef, useState } from 'react';
import { Empty, Input, Modal, Tag } from 'antd';
import type { InputRef } from 'antd';
import type { Node } from '@xyflow/react';
import type { NodeCatalogItem } from '../domain/types';
import { ALARM_GUIDANCE_CODES, alarmGuidance, localizeAlarmGuidance } from '../domain/alarmGuidance';
import { searchTools } from '../editor/toolboxModel';
import { useI18n } from '../i18n/provider';

/**
 * 统一命令面板（Ctrl/Cmd+K，2026-10-25）。
 *
 * 背景：能力都散着——171 个节点在左侧工具箱、18 个面板在顶栏菜单、运行/校验/布局在按钮上，
 * 熟练用户记不住"某个功能在哪个菜单"。这里把四类目标（命令 / 面板 / 节点 / 最近工作流）
 * 收进一个键盘优先的入口，添加节点复用工具箱的 `searchTools`，已有画布节点则只定位、不重复添加。
 */

export type PaletteCommand = {
  /** 稳定标识，执行时回传 */
  key: string;
  title: string;
  hint?: string;
  /** 分组标题：命令 / 面板 / 节点 / 工作流 */
  group: string;
  /** 额外检索词（例如英文名、同义词） */
  keywords?: string;
};

type Props = {
  open: boolean;
  onClose: () => void;
  catalog: NodeCatalogItem[];
  nodes?: Node[];
  /** 非节点类目标：命令与面板入口由调用方提供 */
  targets: PaletteCommand[];
  onRunCommand: (key: string) => void;
  onAddNode: (type: string) => void;
  onLocateNode?: (nodeId: string) => void;
  /** 画布节点参数：选中后定位节点并聚焦到该参数。 */
  onLocateParameter?: (nodeId: string, parameter: string) => void;
  /** 可选：从命令面板直接向只读排查 Agent 提问时的回调。 */
  onAskAiAgent?: (question: string) => void;
};

type Row = {
  key: string;
  title: string;
  hint?: string;
  group: string;
  type?: string;
  nodeId?: string;
  parameter?: string;
  errorCode?: string;
  commandKey?: string;
  aiQuestion?: string;
};

const MAX_PER_GROUP = 8;
const GROUP_COMMAND = 'command';
const GROUP_PANEL = 'panel';
const GROUP_PARAMETER = 'parameter';
const GROUP_ERROR_CODE = 'errorCode';
const GROUP_CANVAS_NODE = 'canvasNode';
const GROUP_ADD_NODE = 'addNode';
const GROUP_AI_ROUTE = 'aiRoute';
const GROUP_ORDER = [GROUP_COMMAND, GROUP_PANEL, GROUP_PARAMETER, GROUP_ERROR_CODE, GROUP_CANVAS_NODE, GROUP_ADD_NODE, GROUP_AI_ROUTE];

type AiRouteRule = {
  id: string;
  keywords: string[];
  preferredKeys: string[];
  titleZh: string;
  titleEn: string;
  hintZh: string;
  hintEn: string;
};

const AI_SMART_ROUTES: AiRouteRule[] = [
  {
    id: 'optical',
    keywords: ['光学', '过曝', '欠曝', '反光', '光源', '曝光', '对焦', '偏振', 'optical', 'exposure', 'glare', 'overexposure', 'underexposure'],
    preferredKeys: ['panel:optical-tuning'],
    titleZh: 'AI 路由：打开多光源自动调试',
    titleEn: 'AI Route: Open Optical Tuning',
    hintZh: '光学调优',
    hintEn: 'Optical'
  },
  {
    id: 'script',
    keywords: ['脚本', '编译', 'c#', 'csharp', 'script', 'compile'],
    preferredKeys: ['panel:script-editor', 'panel:algorithm-governance'],
    titleZh: 'AI 路由：打开脚本与算法治理',
    titleEn: 'AI Route: Open Script & Algorithm',
    hintZh: '脚本/编译',
    hintEn: 'Script'
  },
  {
    id: 'spc',
    keywords: ['spc', '趋势', 'cpk', '控制图', '过程能力', 'trend', 'control chart'],
    preferredKeys: ['panel:spc'],
    titleZh: 'AI 路由：打开 SPC 看板',
    titleEn: 'AI Route: Open SPC Dashboard',
    hintZh: 'SPC/趋势',
    hintEn: 'SPC'
  },
  {
    id: 'calibration',
    keywords: ['标定', '内参', '手眼', '外参', 'calibration', 'intrinsics', 'handeye'],
    preferredKeys: ['panel:calibration'],
    titleZh: 'AI 路由：打开标定工作区',
    titleEn: 'AI Route: Open Calibration',
    hintZh: '标定/手眼',
    hintEn: 'Calibration'
  },
  {
    id: 'metrology',
    keywords: ['计量', 'grr', 'gage', 'metrology', '重复性', '再现性'],
    preferredKeys: ['panel:metrology', 'panel:spc', 'panel:validation'],
    titleZh: 'AI 路由：打开计量分析 (GRR)',
    titleEn: 'AI Route: Open Metrology (GRR)',
    hintZh: '计量/GRR',
    hintEn: 'Metrology'
  },
  {
    id: 'production',
    keywords: ['告警', '交接', '推送', '通知', '产线', '停机', 'alarm', 'handoff', 'notification', 'production'],
    preferredKeys: ['panel:production'],
    titleZh: 'AI 路由：打开生产监控与告警',
    titleEn: 'AI Route: Open Production Monitor',
    hintZh: '告警/交接',
    hintEn: 'Production'
  },
  {
    id: 'security',
    keywords: ['安全', '审计', '审批', '权限', '令牌', 'security', 'audit', 'approval', 'rbac'],
    preferredKeys: ['panel:security'],
    titleZh: 'AI 路由：打开安全与运维管理',
    titleEn: 'AI Route: Open Security & Admin',
    hintZh: '安全/审计',
    hintEn: 'Security'
  },
  {
    id: 'modules',
    keywords: ['模板', '模块', 'template', 'module', 'reusable'],
    preferredKeys: ['panel:modules', 'panel:templates'],
    titleZh: 'AI 路由：打开工程模板与可复用模块',
    titleEn: 'AI Route: Open Templates & Modules',
    hintZh: '模板/模块',
    hintEn: 'Modules'
  },
  {
    id: 'replay',
    keywords: ['回放', '影子', '离线', 'replay', 'shadow'],
    preferredKeys: ['panel:traces', 'panel:algorithm-governance'],
    titleZh: 'AI 路由：打开离线回放与运行追溯',
    titleEn: 'AI Route: Open Replay & Traces',
    hintZh: '回放/影子',
    hintEn: 'Replay'
  },
  {
    id: 'diagnosis',
    keywords: ['失败', '误检', '漏检', '排查', '诊断', '为什么', '怎么', '如何', 'why', 'how', 'diagnose', 'fail', 'miss', 'false'],
    preferredKeys: ['panel:failure-analysis', 'panel:ai'],
    titleZh: 'AI 路由：打开失败分析与排查',
    titleEn: 'AI Route: Open Failure Analysis',
    hintZh: '失败排查',
    hintEn: 'Diagnosis'
  }
];

function resolveSmartRouteTarget(preferredKeys: string[], targets: PaletteCommand[]): string {
  const available = new Set(targets.map((item) => item.key));
  for (const candidate of preferredKeys) {
    if (available.has(candidate)) return candidate;
  }
  if (available.has('panel:ai')) return 'panel:ai';
  return 'open-ai';
}

const text = (lang: string, zh: string, en: string) => (lang === 'en' ? en : zh);

// 中英双语的默认分组名：命令面板本身要能在两种语言下用
const groupLabel = (group: string, lang: string) => {
  if (group === GROUP_COMMAND) return text(lang, '命令', 'Commands');
  if (group === GROUP_PANEL) return text(lang, '面板', 'Panels');
  if (group === GROUP_PARAMETER) return text(lang, '参数', 'Parameters');
  if (group === GROUP_ERROR_CODE) return text(lang, '错误码', 'Error codes');
  if (group === GROUP_CANVAS_NODE) return text(lang, '画布节点', 'Canvas nodes');
  if (group === GROUP_ADD_NODE) return text(lang, '添加节点', 'Add nodes');
  if (group === GROUP_AI_ROUTE) return text(lang, 'AI 智能路由', 'AI Smart Routing');
  return group;
};

export default function CommandPalette({ open, onClose, catalog, nodes = [], targets, onRunCommand, onAddNode, onLocateNode, onLocateParameter, onAskAiAgent }: Props) {
  const { lang } = useI18n();
  const [query, setQuery] = useState('');
  const [active, setActive] = useState(0);
  const inputRef = useRef<InputRef>(null);
  const listRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) return;
    setQuery('');
    setActive(0);
    // Modal 动画结束再聚焦，避免焦点被弹层抢走
    const timer = window.setTimeout(() => inputRef.current?.focus(), 30);
    return () => window.clearTimeout(timer);
  }, [open]);

  const rows = useMemo<Row[]>(() => {
    const keyword = query.trim().toLowerCase();
    const match = (text: string) => !keyword || text.toLowerCase().includes(keyword);
    const commandRows = targets
      .filter((item) => match(item.title) || (item.keywords ? item.keywords.toLowerCase().includes(keyword) : false))
      .map((item) => ({ key: item.key, title: item.title, hint: item.hint, group: item.group }));
    const canvasNodeRows = keyword ? nodes
      .filter((node) => [node.data.label, node.data.typeKey, node.id]
        .some((value) => String(value ?? '').toLowerCase().includes(keyword)))
      .map((node) => ({
        key: `canvas-node:${node.id}`,
        title: String(node.data.label ?? node.data.typeKey ?? node.id),
        hint: node.id,
        group: GROUP_CANVAS_NODE,
        nodeId: node.id
      })) : [];
    // 参数搜索：只索引当前画布上已有节点，选中后直接打开配置并聚焦参数。
    const catalogByType = new Map(catalog.map((item) => [item.type.toLowerCase(), item]));
    const parameterRows = keyword ? nodes.flatMap((node) => {
      const item = catalogByType.get(String(node.data.typeKey ?? '').toLowerCase());
      if (!item) return [];
      const nodeLabel = String(node.data.label ?? item.displayName ?? node.id);
      return item.parameters
        .filter((parameter) => [parameter.label, parameter.name, parameter.description]
          .some((value) => String(value ?? '').toLowerCase().includes(keyword)))
        .map((parameter) => ({
          key: `parameter:${node.id}:${parameter.name}`,
          title: `${nodeLabel} · ${parameter.label || parameter.name}`,
          hint: parameter.name,
          group: GROUP_PARAMETER,
          nodeId: node.id,
          parameter: parameter.name
        }));
    }) : [];
    // 错误码：直接复用告警处置建议表，选中后给出“做什么、找谁”。
    const errorCodeRows = keyword ? ALARM_GUIDANCE_CODES
      .filter((code) => code.toLowerCase().includes(keyword))
      .map((code) => {
        const guidance = localizeAlarmGuidance(alarmGuidance(code), lang);
        return { key: `error:${code}`, title: code, hint: guidance.role, group: GROUP_ERROR_CODE, errorCode: code };
      }) : [];
    const nodeRows = (keyword ? searchTools(catalog, query) : catalog.slice(0, 30)).map((item) => ({
      key: `node:${item.type}`,
      title: item.displayName,
      hint: item.type,
      group: GROUP_ADD_NODE,
      type: item.type
    }));
    const aiRouteRows: Row[] = [];
    if (keyword) {
      const matchedRoutes = AI_SMART_ROUTES.filter((rule) =>
        rule.keywords.some((kw) => keyword.includes(kw))
      );
      for (const rule of matchedRoutes) {
        aiRouteRows.push({
          key: `ai-route:${rule.id}`,
          title: text(lang, rule.titleZh, rule.titleEn),
          hint: text(lang, rule.hintZh, rule.hintEn),
          group: GROUP_AI_ROUTE,
          commandKey: resolveSmartRouteTarget(rule.preferredKeys, targets)
        });
      }
      if (matchedRoutes.length > 0 || keyword.length >= 2) {
        aiRouteRows.push({
          key: 'ai-route:ask-agent',
          title: text(lang, `向只读排查 Agent 提问：“${query.trim()}”`, `Ask Read-Only Agent: "${query.trim()}"`),
          hint: text(lang, '只读排查', 'Read-only AI'),
          group: GROUP_AI_ROUTE,
          commandKey: resolveSmartRouteTarget(['panel:ai'], targets),
          aiQuestion: query.trim()
        });
      }
    }
    const byGroup = new Map<string, Row[]>();
    for (const row of [...commandRows, ...parameterRows, ...errorCodeRows, ...canvasNodeRows, ...nodeRows, ...aiRouteRows]) {
      const bucket = byGroup.get(row.group) ?? [];
      if (bucket.length < MAX_PER_GROUP) bucket.push(row);
      byGroup.set(row.group, bucket);
    }
    return [...GROUP_ORDER, ...byGroup.keys()].filter((group, index, all) => all.indexOf(group) === index)
      .flatMap((group) => byGroup.get(group) ?? []);
  }, [catalog, lang, nodes, query, targets]);

  useEffect(() => { setActive(0); }, [query]);

  useEffect(() => {
    const node = listRef.current?.querySelector<HTMLElement>(`[data-index="${active}"]`);
    // jsdom 没有 scrollIntoView，可选用法保证单测环境不抛
    node?.scrollIntoView?.({ block: 'nearest' });
  }, [active]);

  const run = (row: Row | undefined) => {
    if (!row) return;
    if (row.errorCode) {
      const guidance = localizeAlarmGuidance(alarmGuidance(row.errorCode), lang);
      Modal.info({
        title: row.errorCode,
        content: <div style={{ display: 'grid', gap: 6 }}>
          <span>{text(lang, '处置建议', 'Suggested action')}：{guidance.action}</span>
          <span>{text(lang, '责任角色', 'Responsible')}：{guidance.role}</span>
        </div>,
        okText: text(lang, '知道了', 'OK')
      });
    } else if (row.nodeId && row.parameter) onLocateParameter?.(row.nodeId, row.parameter);
    else if (row.nodeId) onLocateNode?.(row.nodeId);
    else if (row.type) onAddNode(row.type);
    else {
      if (row.aiQuestion) onAskAiAgent?.(row.aiQuestion);
      onRunCommand(row.commandKey ?? row.key);
    }
    onClose();
  };

  const onKeyDown = (event: React.KeyboardEvent) => {
    if (event.key === 'ArrowDown') { event.preventDefault(); setActive((current) => Math.min(current + 1, rows.length - 1)); return; }
    if (event.key === 'ArrowUp') { event.preventDefault(); setActive((current) => Math.max(current - 1, 0)); return; }
    if (event.key === 'Enter') { event.preventDefault(); run(rows[active]); return; }
    if (event.key === 'Escape') { event.preventDefault(); onClose(); }
  };

  return (
    <Modal open={open} onCancel={onClose} footer={null} width={640} centered destroyOnHidden
      className="command-palette" title={null} closable={false} styles={{ body: { padding: 0 } }}>
      <div className="command-palette-search">
        <Input ref={inputRef} size="large" allowClear value={query} onChange={(event) => setQuery(event.target.value)}
          onKeyDown={onKeyDown} prefix={<span className="command-palette-glyph">⌘</span>}
          placeholder={text(lang, '搜索节点、参数、面板或命令…', 'Search nodes, parameters, panels and commands…')}
          aria-label={text(lang, '命令面板搜索', 'Command palette search')} />
      </div>
      <div className="command-palette-list" ref={listRef} role="listbox" aria-label={text(lang, '命令面板结果', 'Command palette results')}>
        {rows.length === 0 && <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={text(lang, '没有匹配的节点、参数、面板或命令', 'No matching node, parameter, panel or command')} />}
        {rows.map((row, index) => {
          const first = index === 0 || rows[index - 1].group !== row.group;
          return (
            <div key={row.key} data-index={index} role="option" aria-selected={index === active}
              className={`command-palette-row${index === active ? ' is-active' : ''}`}
              onMouseEnter={() => setActive(index)} onClick={() => run(row)}>
              {first && <span className="command-palette-group">{groupLabel(row.group, lang)}</span>}
              <span className="command-palette-title">{row.title}</span>
              {row.hint && <Tag className="command-palette-hint">{row.hint}</Tag>}
            </div>
          );
        })}
      </div>
      <div className="command-palette-footer">
        <span>{text(lang, '↑↓ 选择', '↑↓ Select')}</span><span>{text(lang, 'Enter 执行', 'Enter Run')}</span><span>{text(lang, 'Esc 关闭', 'Esc Close')}</span>
        <span className="command-palette-count">{text(lang, `${rows.length} 项`, `${rows.length} item(s)`)}</span>
      </div>
    </Modal>
  );
}
