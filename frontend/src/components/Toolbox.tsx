import { useEffect, useMemo, useRef, useState, type CSSProperties, type KeyboardEvent } from 'react';
import { Input, Select, type InputRef } from 'antd';
import type { NodeCatalogItem } from '../domain/types';
import { compatiblePorts, isMultiOperatorEntry, matchTaskScenes, nodePresentation, searchTools, type PortRecommendation } from '../editor/toolboxModel';
import { catalogDataTypes, emptyNodeScaleFilters, matchesNodeScaleFilters, nodeRecommendation, nodeScaleFiltersActive, type NodeScaleFilters } from '../editor/nodeScale';
import { useI18n } from '../i18n/provider';
import { STORAGE_KEYS, readStoredJson, writeStoredJson } from '../services/storage';
import { portDisplayName } from '../i18n/catalog';
import { pinyinMatchRange } from '../domain/pinyinSearch';
import { maturityLabel, maturityLevel, maturityTitle } from '../domain/nodeMaturity';
import NodeCategoryIcon from './NodeCategoryIcon';
import NodeDescription from './NodeDescription';
import NodeGuideView from './NodeGuideView';
import { morphologySearchPreset } from '../i18n/labels/morphologyTasks';

type Props = {
  catalog: NodeCatalogItem[];
  recentTypes: string[];
  onAddNode: (typeKey: string, portName?: string, preset?: Record<string, unknown>) => void;
  connection?: PortRecommendation;
  onClose?: () => void;
  /** 操作员只浏览 P0、收藏和最近使用。只读运行禁止添加到画布。 */
  persona?: 'engineer' | 'operator';
  readOnly?: boolean;
};

const COLLAPSED_KEY = STORAGE_KEYS.toolboxCollapsed;
const FAVORITES_KEY = STORAGE_KEYS.toolboxFavorites;
const FAVORITES_EVENT = 'visionstudio:toolbox-favorites';
const readList = (key: typeof COLLAPSED_KEY | typeof FAVORITES_KEY): string[] =>
  readStoredJson(key, (value) => Array.isArray(value)
    ? value.filter((item): item is string => typeof item === 'string')
    : undefined, []);
const persistList = (key: typeof COLLAPSED_KEY | typeof FAVORITES_KEY, value: string[]) => writeStoredJson(key, value);
function Highlight({ text, query }: { text: string; query: string }) {
  const keyword = query.trim().toLowerCase();
  const index = keyword ? text.toLowerCase().indexOf(keyword) : -1;
  if (index >= 0) {
    return <>{text.slice(0, index)}<mark>{text.slice(index, index + keyword.length)}</mark>{text.slice(index + keyword.length)}</>;
  }
  const pinyin = pinyinMatchRange(text, query);
  return pinyin
    ? <>{text.slice(0, pinyin.start)}<mark>{text.slice(pinyin.start, pinyin.end)}</mark>{text.slice(pinyin.end)}</>
    : <>{text}</>;
}

export default function Toolbox({ catalog, recentTypes, onAddNode, connection, onClose, persona = 'engineer', readOnly = false }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => lang === 'en' ? en : zh;
  const portLabel = (port: { name: string; label?: string }) => portDisplayName(port.name, port.label, lang);
  const [query, setQuery] = useState('');
  const [collapsed, setCollapsed] = useState<string[]>(() => readList(COLLAPSED_KEY));
  const [favorites, setFavorites] = useState<string[]>(() => readList(FAVORITES_KEY));
  const [tab, setTab] = useState<'all' | 'favorites'>('all');
  const [showAllRecent, setShowAllRecent] = useState(false);
  const [selectedType, setSelectedType] = useState<string>();
  const [selectedPort, setSelectedPort] = useState<string>();
  const [feedback, setFeedback] = useState('');
  const [filters, setFilters] = useState<NodeScaleFilters>(emptyNodeScaleFilters);
  const [showExperimental, setShowExperimental] = useState(false);
  const setFilter = (patch: Partial<NodeScaleFilters>) => setFilters((current) => ({ ...current, ...patch }));
  const inputRef = useRef<InputRef>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const keyword = query.trim();

  useEffect(() => { if (connection) inputRef.current?.focus(); }, [connection]);
  useEffect(() => { persistList(COLLAPSED_KEY, collapsed); }, [collapsed]);
  useEffect(() => {
    const refreshFavorites = () => setFavorites(readList(FAVORITES_KEY));
    const sync = (event: StorageEvent) => {
      if (event.key === FAVORITES_KEY || event.key === null) refreshFavorites();
    };
    window.addEventListener('storage', sync);
    window.addEventListener(FAVORITES_EVENT, refreshFavorites);
    return () => {
      window.removeEventListener('storage', sync);
      window.removeEventListener(FAVORITES_EVENT, refreshFavorites);
    };
  }, []);
  const scoped = useMemo(() => {
    const base = persona === 'operator'
      ? catalog.filter((item) => (nodeRecommendation(item.type) === 'P0' || favorites.includes(item.type) || recentTypes.includes(item.type)) && maturityLevel(item) !== 'experimental')
      : showExperimental
        ? catalog
        : catalog.filter((item) => maturityLevel(item) !== 'experimental');
    return base;
  }, [catalog, favorites, persona, recentTypes, showExperimental]);
  const results = useMemo(() => searchTools(scoped, query).filter((item) =>
    (tab === 'all' || favorites.includes(item.type))
    && matchesNodeScaleFilters(item, filters)
    && (!connection || compatiblePorts(item, connection).length > 0)),
  [scoped, query, tab, favorites, connection, filters]);
  const inputTypes = useMemo(() => catalogDataTypes(scoped, 'inputs'), [scoped]);
  const outputTypes = useMemo(() => catalogDataTypes(scoped, 'outputs'), [scoped]);
  const filtersActive = nodeScaleFiltersActive(filters);
  const taskScenes = useMemo(() => matchTaskScenes(query), [query]);
  /** 工具箱分组按节点自身的目录分类，而不是按配色用的粗分类：后者会把测量、缺陷和
   *  JLVision 节点混进同一组，并用第一个节点的分类命名整组。顺序沿用目录中的分类顺序。 */
  const categoryOrder = useMemo(() => {
    const order = new Map<string, number>();
    catalog.forEach((item) => { if (!order.has(item.category)) order.set(item.category, order.size); });
    return order;
  }, [catalog]);
  const groups = useMemo(() => {
    const map = new Map<string, { key: string; label: string; items: NodeCatalogItem[] }>();
    results.forEach((item) => {
      const key = item.pluginId && item.pluginId !== 'builtin' ? `plugin:${item.pluginId}:${item.category}` : item.category;
      const group = map.get(key);
      if (group) group.items.push(item);
      else map.set(key, { key, label: item.category, items: [item] });
    });
    return [...map.values()].sort((a, b) =>
      (categoryOrder.get(a.label) ?? Number.MAX_SAFE_INTEGER) - (categoryOrder.get(b.label) ?? Number.MAX_SAFE_INTEGER));
  }, [results, categoryOrder]);
  // 收藏数量此前在渲染里直接 searchTools(catalog, '')（对 171 条目录做一遍打分排序），
  // 每次输入框变化都要重跑；收藏集合与目录不变时没必要重算。
  const favoriteCount = useMemo(
    () => searchTools(scoped, '').filter((item) => favorites.includes(item.type)).length,
    [scoped, favorites]
  );
  const recentItems = recentTypes.map((type) => results.find((item) => item.type === type))
    .filter((item): item is NodeCatalogItem => Boolean(item));
  const favoriteItems = results.filter((item) => favorites.includes(item.type));
  const allGroupsCollapsed = groups.length > 0 && groups.every((group) => collapsed.includes(group.key) || collapsed.includes(group.label));
  const flatList = Boolean(keyword || tab === 'favorites' || connection || filtersActive);
  const visibleItems = flatList ? results : [
    ...favoriteItems.slice(0, 3),
    ...recentItems.slice(0, showAllRecent ? undefined : 3),
    ...groups.filter((group) => !collapsed.includes(group.key) && !collapsed.includes(group.label)).flatMap((group) => group.items)
  ];
  const navigationItems = [...new Map(visibleItems.map((item) => [item.type, item])).values()];
  const selected = catalog.find((item) => item.type === selectedType);
  const selectedVisible = navigationItems.some((item) => item.type === selectedType);
  const activeType = selectedVisible ? selectedType : keyword || connection || filtersActive ? navigationItems[0]?.type : undefined;
  const ports = selected && connection ? compatiblePorts(selected, connection) : [];

  useEffect(() => {
    listRef.current?.querySelector<HTMLElement>('[data-tool-active="true"]')?.scrollIntoView({ block: 'nearest' });
  }, [selectedType, query, tab]);
  useEffect(() => { if (listRef.current) listRef.current.scrollTop = 0; }, [query, tab]);
  const select = (type: string) => {
    if (selectedType !== type) setSelectedPort(undefined);
    setSelectedType(type);
    const item = catalog.find((item) => item.type === type);
    setFeedback(item ? text(`已选「${item.displayName}」· 回车添加`, `Selected ${item.displayName} · Enter to add`) : '');
  };
  const add = (item: NodeCatalogItem) => {
    if (readOnly) {
      setFeedback(text('只读运行不能添加节点', 'Read-only run cannot add nodes'));
      return;
    }
    const compatible = connection ? compatiblePorts(item, connection) : [];
    if (connection && compatible.length === 0) return;
    const port = compatible.length === 1 ? compatible[0].name : selectedType === item.type ? selectedPort : undefined;
    if (connection && (!port || !compatible.some((candidate) => candidate.name === port))) {
      select(item.type);
      setFeedback(text('请选择要连接的端口', 'Choose a port to connect'));
      return;
    }
    const preset = item.type === 'image.morphology' ? morphologySearchPreset(query) : undefined;
    if (preset) onAddNode(item.type, port, preset); else onAddNode(item.type, port);
    setFeedback(text(`已添加「${item.displayName}」`, `Added ${item.displayName}`));
  };
  const onSearchKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.nativeEvent.isComposing) return;
    if (event.key === 'Escape') {
      event.preventDefault(); event.stopPropagation();
      if (query) { setQuery(''); setFeedback(''); } else onClose?.();
    }
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      if (!navigationItems.length) return;
      const index = navigationItems.findIndex((item) => item.type === activeType);
      const next = index < 0 ? event.key === 'ArrowDown' ? 0 : navigationItems.length - 1
        : (index + (event.key === 'ArrowDown' ? 1 : -1) + navigationItems.length) % navigationItems.length;
      select(navigationItems[next].type);
    }
    if (event.key === 'Enter') {
      event.preventDefault();
      const item = navigationItems.find((item) => item.type === activeType);
      if (item) add(item);
    }
  };
  const toggleFavorite = (type: string) => {
    const next = favorites.includes(type) ? favorites.filter((item) => item !== type) : [...favorites, type];
    persistList(FAVORITES_KEY, next);
    window.dispatchEvent(new Event(FAVORITES_EVENT));
    setFavorites(next);
  };
  const renderItem = (item: NodeCatalogItem) => {
    const favorite = favorites.includes(item.type);
    const active = item.type === activeType;
    const maturity = maturityLevel(item);
    const tier = nodeRecommendation(item.type);
    const purpose = (item.description || text('添加后配置参数并连接到流程。', 'Add, configure and connect to the workflow.')).trim().split(/[。！？]|\.(?:\s|$)/)[0];
    return <div key={item.type} className={`toolbox-item${active ? ' active' : ''}`} data-tool-active={active}
      style={{ '--node-accent': nodePresentation(item.type).color } as CSSProperties}
      draggable={!connection && !readOnly} onDragStart={(event) => {
        event.dataTransfer.setData('application/vision-node', item.type);
        event.dataTransfer.effectAllowed = 'copy';
      }}>
      <button type="button" className="toolbox-item-main" aria-pressed={selectedType === item.type}
        aria-label={item.displayName} title={item.description ? `${item.displayName}\n${item.description}` : item.displayName}
        onClick={() => select(item.type)} onDoubleClick={() => add(item)}
        onKeyDown={(event) => { if (event.key === 'Enter') { event.preventDefault(); add(item); } }}>
        <NodeCategoryIcon type={item.type} label={item.displayName} /><span className="toolbox-item-copy"><span className="toolbox-item-name"><Highlight text={item.displayName} query={query} /></span>
          {(keyword || connection) && <small className="toolbox-item-purpose">{purpose}</small>}
        </span>
        {tier && <span className={`maturity-badge priority-${tier.toLowerCase()}`} title={text(tier === 'P0' ? '产线主路径优先使用' : '主路径的下一步', tier === 'P0' ? 'Preferred on the main production path' : 'Next step on the main path')}>{tier}</span>}
        {maturity !== 'stable' && <span className={`maturity-badge maturity-${maturity}`} data-maturity={maturity}
          title={maturityTitle(maturity, lang, item)}>{maturityLabel(maturity, lang)}</span>}
        {isMultiOperatorEntry(item.type) && <span className="maturity-badge entry-advanced"
          title={text('万能算子入口：下拉里标注"推荐 X"的算子与标准节点 X 重复。单步操作请优先用标准节点（自带 ROI、像素预算与质量诊断）；本节点用于需要原生算子全集的场景。',
            'Multi-operator entry: options marked "prefer X" duplicate standard node X. Prefer the standard node for single-step workflows (ROI, pixel budgets, quality diagnostics); use this node when you need the full native operator catalogue.')}>{text('高级', 'Advanced')}</span>}
      </button>
      <button type="button" className={`toolbox-action${favorite ? ' favorited' : ''}`} aria-label={text(`${favorite ? '取消收藏' : '收藏'} ${item.displayName}`, `${favorite ? 'Unfavorite' : 'Favorite'} ${item.displayName}`)}
        aria-pressed={favorite} title={text(favorite ? '取消收藏' : '收藏', favorite ? 'Unfavorite' : 'Favorite')}
        onClick={() => toggleFavorite(item.type)}>{favorite ? '★' : '☆'}</button>
      <button type="button" className="toolbox-action toolbox-add" disabled={readOnly} aria-label={text(`添加 ${item.displayName}`, `Add ${item.displayName}`)}
        title={text('添加到画布', 'Add to canvas')} onClick={() => add(item)}>＋</button>
    </div>;
  };

  return <div className={`toolbox${connection ? ' toolbox-connection' : ''}`}>
    <div className="toolbox-header">
      <div className="panel-title"><span>{text(connection ? '添加兼容节点' : '节点工具箱', connection ? 'Add compatible node' : 'Node toolbox')}</span>
        <span className="toolbox-total">{results.length}</span>
        {onClose && <button type="button" className="toolbox-close" aria-label={text('关闭节点推荐', 'Close node picker')} onClick={onClose}>×</button>}
      </div>
      <div className="toolbox-search"><Input ref={inputRef} size="small" allowClear value={query} aria-label={text('搜索节点', 'Search nodes')}
        prefix={<span aria-hidden="true">⌕</span>} placeholder={text('搜索名称、别名、类型或拼音首字母', 'Name, alias, type or pinyin initials')}
        onChange={(event) => { setQuery(event.target.value); setSelectedType(undefined); setSelectedPort(undefined); setFeedback(''); }} onKeyDown={onSearchKeyDown} /></div>
      {!connection && taskScenes.length > 0 && <div className="toolbox-task-scene">
        {taskScenes.slice(0, 2).map((scene) => <div key={scene.key}>
          <strong>{text(`按目标找：${scene.labelZh}`, `By goal: ${scene.labelEn}`)}</strong>
          <span>{lang === 'en' ? scene.hintEn : scene.hintZh}</span>
        </div>)}
      </div>}
      {connection && <div className="toolbox-task-scene">
        <div>
          <strong>{text('为什么只显示这些节点', 'Why these nodes')}</strong>
          <span>{text(`当前从 ${connection.dataType} 端口连线，只列出类型兼容的节点；选中后按提示接对应端口。`,
            `Connecting from a ${connection.dataType} port; only type-compatible nodes are listed. Connect the matching port as prompted.`)}</span>
        </div>
      </div>}
      {!connection && <div className="toolbox-tabs" role="group" aria-label={text('节点筛选', 'Filter nodes')}>
        <button type="button" aria-pressed={tab === 'all'} onClick={() => setTab('all')}>{text('全部', 'All')}</button>
        <button type="button" aria-pressed={tab === 'favorites'} onClick={() => setTab('favorites')}>{text('收藏', 'Favorites')} <small>{favoriteCount}</small></button>
        {persona !== 'operator' && <label className="toolbox-experimental-toggle" style={{ marginLeft: 'auto', display: 'inline-flex', alignItems: 'center', gap: 4, fontSize: 12 }}>
          <input type="checkbox" checked={showExperimental} onChange={(event) => setShowExperimental(event.target.checked)} />
          <span>{text('显示实验节点', 'Show experimental')}</span>
        </label>}
      </div>}
      {!connection && <div className="toolbox-filters">
        <select aria-label={text('按输入类型筛选', 'Filter by input type')} value={filters.inputType} onChange={(event) => setFilter({ inputType: event.target.value })}>
          <option value="">{text('输入类型', 'Input type')}</option>
          {inputTypes.map((type) => <option key={type} value={type}>{type}</option>)}
        </select>
        <select aria-label={text('按输出类型筛选', 'Filter by output type')} value={filters.outputType} onChange={(event) => setFilter({ outputType: event.target.value })}>
          <option value="">{text('输出类型', 'Output type')}</option>
          {outputTypes.map((type) => <option key={type} value={type}>{type}</option>)}
        </select>
        <select aria-label={text('按平台筛选', 'Filter by platform')} value={filters.platform} onChange={(event) => setFilter({ platform: event.target.value as NodeScaleFilters['platform'] })}>
          <option value="">{text('平台', 'Platform')}</option>
          <option value="cross">{text('未声明平台差异', 'No platform variance')}</option>
          <option value="variance">{text('有平台差异', 'Platform variance')}</option>
        </select>
        <select aria-label={text('按硬件筛选', 'Filter by hardware')} value={filters.hardware} onChange={(event) => setFilter({ hardware: event.target.value as NodeScaleFilters['hardware'] })}>
          <option value="">{text('硬件', 'Hardware')}</option>
          <option value="none">{text('不需要硬件', 'No hardware')}</option>
          <option value="camera">{text('相机', 'Camera')}</option>
          <option value="device">{text('PLC / 设备', 'PLC / device')}</option>
          <option value="robot">{text('机器人', 'Robot')}</option>
          <option value="calibration">{text('标定', 'Calibration')}</option>
        </select>
        <select aria-label={text('按推荐等级筛选', 'Filter by recommendation')} value={filters.priority} onChange={(event) => setFilter({ priority: event.target.value as NodeScaleFilters['priority'] })}>
          <option value="">{text('推荐', 'Recommendation')}</option>
          <option value="P0">P0</option>
          <option value="P1">P1</option>
        </select>
        {filtersActive && <button type="button" className="toolbox-link" onClick={() => setFilters(emptyNodeScaleFilters)}>{text('清空筛选', 'Clear filters')}</button>}
      </div>}
      {persona === 'operator' && <div className="toolbox-hint">{text('操作员模式只显示 P0 推荐、收藏和最近使用。', 'Operator mode shows P0 recommendations, favorites and recent nodes.')}</div>}
      {!connection && !keyword && !filtersActive && tab === 'all' && <div className="toolbox-category-actions">
        <button type="button" className="toolbox-link" onClick={() => setCollapsed(allGroupsCollapsed ? [] : groups.map((group) => group.key))}>
          {text(allGroupsCollapsed ? '展开全部分类' : '折叠全部分类', allGroupsCollapsed ? 'Expand all groups' : 'Collapse all groups')}
        </button>
      </div>}
      <div className="toolbox-hint">{connection ? `${connection.dataType} ${connection.direction === 'source' ? '→' : '←'} ${text('兼容端口', 'compatible ports')}` : text('拖拽 / 双击 / ＋ 添加', 'Drag / double-click / ＋ to add')}</div>
    </div>
    <div className="toolbox-list" ref={listRef}>
      {results.length === 0 ? <div className="toolbox-empty">
        {keyword ? text(`未找到「${keyword}」`, `No results for “${keyword}”`) : text(tab === 'favorites' ? '还没有收藏的节点' : connection ? '暂无兼容节点' : '暂无可用节点', tab === 'favorites' ? 'No favorite nodes yet' : connection ? 'No compatible nodes' : 'No nodes available')}
        <small>{text(tab === 'favorites' ? '在全部节点中点击 ☆ 收藏' : '尝试其他名称、别名、类型或拼音首字母', tab === 'favorites' ? 'Use ☆ in All to save favorites' : 'Try another name, alias, type or pinyin initials')}</small>
        {keyword && <button type="button" className="toolbox-link" onClick={() => setQuery('')}>{text('清空搜索', 'Clear search')}</button>}
      </div> : flatList ? <>
        <div className="toolbox-hint">{text(`${results.length} 个结果 · ↑↓ 选择 · 回车添加`, `${results.length} results · ↑↓ select · Enter to add`)}</div>
        {results.map(renderItem)}
      </> : <>
        {favoriteItems.length > 0 && <section aria-label={text('常用收藏', 'Favorite shortcuts')}>
          <div className="toolbox-category static"><span>{text('常用收藏', 'Favorites')}</span><span className="toolbox-category-count">{favoriteItems.length}</span>
            {favoriteItems.length > 3 && <button type="button" className="toolbox-link" onClick={() => setTab('favorites')}>{text('查看全部', 'View all')}</button>}
          </div>{favoriteItems.slice(0, 3).map(renderItem)}
        </section>}
        {recentItems.length > 0 && <section aria-label={text('最近使用', 'Recently used')}>
          <div className="toolbox-category static"><span>{text('最近使用', 'Recent')}</span><span className="toolbox-category-count">{recentItems.length}</span>
            {recentItems.length > 3 && <button type="button" className="toolbox-link" aria-expanded={showAllRecent} onClick={() => setShowAllRecent(!showAllRecent)}>{text(showAllRecent ? '收起' : '更多', showAllRecent ? 'Less' : 'More')}</button>}
          </div>{recentItems.slice(0, showAllRecent ? undefined : 3).map(renderItem)}
        </section>}
        {groups.map((group) => {
          const closed = collapsed.includes(group.key) || collapsed.includes(group.label);
          return <section key={group.key}>
            <button type="button" className="toolbox-category" aria-expanded={!closed} onClick={() => setCollapsed((current) => closed
              ? current.filter((key) => key !== group.key && key !== group.label) : [...current, group.key])}>
              <span className="toolbox-caret">{closed ? '▸' : '▾'}</span><span className="toolbox-category-name">{group.label}</span><span className="toolbox-category-count">{group.items.length}</span>
            </button>{!closed && group.items.map(renderItem)}
          </section>;
        })}
      </>}
    </div>
    {selected && selectedVisible && <section className="toolbox-detail" aria-label={text('节点详情', 'Node details')}>
      <div className="toolbox-detail-heading"><NodeCategoryIcon type={selected.type} label={selected.displayName} /><strong>{selected.displayName}</strong><button type="button" className="toolbox-close" aria-label={text('关闭节点详情', 'Close node details')} onClick={() => setSelectedType(undefined)}>×</button></div>
      <code>{selected.type}</code>
      <NodeDescription text={selected.description || text('添加到画布后，双击节点打开配置弹窗。', 'Add to canvas, then double-click the node to configure it.')} />
      <NodeGuideView item={selected} />
      <div className="toolbox-badges">
        {selected.pluginId && selected.pluginId !== 'builtin' && <span>{text('来源', 'Source')} · {selected.pluginId}</span>}
        {['image.acquire', 'camera.syncCapture'].includes(selected.type) && <span>{text('需要相机', 'Camera required')}</span>}
        {selected.type.startsWith('coordinate.') && selected.parameters.some((parameter) => parameter.name.toLowerCase().includes('calibration')) && <span>{text('需要标定', 'Calibration required')}</span>}
        {['device.writeTag', 'device.writeVisionResult', 'robot.executeTarget'].includes(selected.type) && <span className="toolbox-effect">{text('执行时操作设备', 'Operates hardware when run')}</span>}
        {selected.capabilities?.supportsRoi && <span>ROI</span>}
      </div>
      {(['inputs', 'outputs'] as const).map((side) => {
        const dataPorts = selected[side].filter((port) => port.dataType !== 'Control');
        return dataPorts.length > 0 && <div className="toolbox-ports" key={side}><span>{text(side === 'inputs' ? '输入' : '输出', side === 'inputs' ? 'Input' : 'Output')}</span><div>{dataPorts.map((port) => <span key={port.name}>{portLabel(port)} <small>{port.dataType}{port.required ? ' *' : ''}</small></span>)}</div></div>;
      })}
      {connection && ports.length > 1 && <Select className="toolbox-port-select" size="small" value={selectedPort} aria-label={text('选择连接端口', 'Choose connection port')}
        placeholder={text('选择要连接的端口', 'Choose a port to connect')} onChange={setSelectedPort} options={ports.map((port) => ({ value: port.name, label: `${portLabel(port)} · ${port.dataType}` }))} />}
      <button type="button" className="toolbox-detail-add" disabled={readOnly || Boolean(connection && ports.length > 1 && !selectedPort)} onClick={() => add(selected)}>{text(connection ? '添加并连接' : '＋ 添加到画布', connection ? 'Add and connect' : '＋ Add to canvas')}</button>
    </section>}
    <div className="toolbox-feedback" role="status" aria-live="polite">{feedback || text('单击节点查看详情', 'Click a node for details')}</div>
  </div>;
}
