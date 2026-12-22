import { isPortRequired } from '../domain/portRequirements';
import type { ParameterDescriptor, PortDescriptor } from '../domain/types';
import { useEffect, useMemo, useState } from 'react';
import { Handle, Position, useConnection, useNodeConnections, useNodesData, useReactFlow, useUpdateNodeInternals } from '@xyflow/react';
import type { NodeProps } from '@xyflow/react';
import { connectedInputNames, graphConnectionVerdict } from '../domain/validation';
import { nodePresentation } from '../editor/toolboxModel';
import NodeCategoryIcon from './NodeCategoryIcon';
import ExecutionStatus, { executionStatusLabel } from './ExecutionStatus';
import { summarizeScalars } from '../domain/summaryText';
import { localizePortName, portDisplayName } from '../i18n/catalog';
import { SWITCH_CASE_PORTS } from '../domain/switchPorts';
import { useI18n } from '../i18n/provider';
import { configureNode, showNodeDetails } from '../services/uiBridge';
import type { CSSProperties } from 'react';

type PortLike = PortDescriptor;

/** 有“上一次结果”遗留的状态（改了参数/ROI 后旧结果尚未刷新） */
const hasResultState = (status: string) => status === 'ok' || status === 'error' || status === 'warmup' || status === 'breakpoint';

/** 控制端口（执行/分支）聚为一组放在上方，数据端口排在下方——执行顺序与数据传递各自成区。
 *  保留 Handle 的 id；显示列表变化后刷新连线落点，Handle 由 CSS 相对端口行居中。 */
function partitionPorts(ports: PortLike[]) {
  const control = ports.filter((port) => port.dataType === 'Control');
  const data = ports.filter((port) => port.dataType !== 'Control');
  return [...control, ...data].map((port, index) => ({
    port,
    index,
    firstData: control.length > 0 && index === control.length,
  }));
}

export default function VisionNode({ id, data, selected }: NodeProps) {
  const d = data;
  const parameters = d.parameters as Record<string, unknown> | undefined;
  const descriptors = (d.parameterDescriptors ?? d.moduleParameters) as ParameterDescriptor[] | undefined;
  const inputs = ((d.inputs ?? []) as PortLike[]).map(port => ({ ...port, required: isPortRequired(port, parameters, descriptors) }));
  const outputs = (d.outputs ?? []) as PortLike[];
  const typeKey = String(d.typeKey ?? '');
  const status = String(d.status ?? 'idle');
  const duration = d.durationMs as number | undefined;
  const heatLevel = typeof d.heatLevel === 'number' && d.heatLevel >= 0 && d.heatLevel <= 4 ? Math.round(d.heatLevel) : 0;
  const heatPercent = typeof d.heatPercent === 'number' && Number.isFinite(d.heatPercent) ? Math.round(d.heatPercent) : undefined;
  const breakpoint = Boolean(d.breakpoint);
  const disposition = d.disposition === 'OK' || d.disposition === 'NG' ? (d.disposition as 'OK' | 'NG') : undefined;
  const errorText = typeof d.error === 'string' && d.error ? d.error : undefined;
  // 改过参数/ROI 但还没重跑：节点上仍挂着上次结果 → 标“过期”，避免把旧 OK/NG 当成当前结论
  const stale = Boolean(d.stale) && hasResultState(status);
  const connection = useConnection();
  const inputConnections = useNodeConnections({ handleType: 'target' });
  const outputConnections = useNodeConnections({ handleType: 'source' });
  const [portsExpanded, setPortsExpanded] = useState(false);
  const updateNodeInternals = useUpdateNodeInternals();
  const { updateNodeData, getNode, getEdge, getEdges } = useReactFlow();
  const sourceIds = useMemo(() => [...new Set(inputConnections.map(connection => connection.source))], [inputConnections]);
  const sourceData = useNodesData(sourceIds);
  const inputEdges = inputConnections.flatMap(connection => {
    const edge = getEdge(connection.edgeId);
    return edge ? [edge] : [];
  });
  // 语言在启动时由 localStorage 确定性决定（项目无运行时切换入口），直接读模块级值即可
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);

  const connectedHandles = useMemo(() => ({
    input: new Set(inputConnections.map((c) => c.targetHandle).filter(Boolean) as string[]),
    output: new Set(outputConnections.map((c) => c.sourceHandle).filter(Boolean) as string[]),
  }), [inputConnections, outputConnections]);

  const selectPorts = (ports: PortLike[], connected: Set<string>, side: 'input' | 'output') => {
    // 每侧 ≤3 个端口全显示；>3 时折叠，仅保留 控制/已连接/前 3 个非控制端口。
    // 必填只在输入侧强制显示（提示接线）；输出端口默认 required=true，若也保留会让阈值失效。
    if (portsExpanded || connection.inProgress || ports.length <= 3) return ports;
    const primary = new Set(ports.filter((port) => port.dataType !== 'Control').slice(0, 3).map((port) => port.name));
    return ports.filter((port) => port.dataType === 'Control' || (side === 'input' && port.required) || connected.has(port.name) || primary.has(port.name));
  };
  const visibleInputs = selectPorts(inputs, connectedHandles.input, 'input');
  const visibleOutputs = selectPorts(outputs, connectedHandles.output, 'output');
  const hiddenCount = inputs.length + outputs.length - visibleInputs.length - visibleOutputs.length;
  const portSignature = JSON.stringify([visibleInputs.map((p) => p.name), visibleOutputs.map((p) => p.name)]);
  // 展开/折叠后刷新 Handle 坐标，既有连线仍绑定原端口 ID。
  useEffect(() => { updateNodeInternals(id); }, [id, portSignature, updateNodeInternals]);

  const connectedInputs = connectedInputNames(id, inputs, inputEdges, sourceId => sourceData.find(node => node.id === sourceId));
  // 未接控制线的节点可以作为工作流入口；后端会从这类入口启动执行。
  // 只有数据输入缺少连接时才算缺口，避免 image.load / image.acquire 等源节点误报。
  const missingInputs = new Set(inputs.filter(port => port.dataType !== 'Control'
    && port.required && !connectedInputs.has(port.name)).map(port => port.name));
  const missingRequired = missingInputs.size;

  // 一条关键结果：按节点类型选主字段（见 summaryText），叠加耗时；失败节点优先显示错误摘要
  const summaryLine = summarizeScalars(d.summary as Record<string, unknown> | undefined, 2,
    lang === 'zh' ? (key: string) => localizePortName(key, lang) : undefined, typeKey);

  // 连线进行中：从起点端口解析类型，为对侧端口标注兼容性
  // （允许=绿圈高亮，不允许=降透明度 + 给出禁止原因；与 onConnect / isValidConnection / 预检共用 connectionVerdict）
  const connectingPort = (() => {
    if (!connection.inProgress) return undefined;
    const source = connection.fromHandle.type === 'source';
    const ports = (source ? connection.fromNode?.data?.outputs : connection.fromNode?.data?.inputs) as PortLike[] | undefined;
    const port = ports?.find((item) => item.name === connection.fromHandle.id);
    return { source, fromNodeId: connection.fromNode?.id, handleId: connection.fromHandle.id, dataType: port?.dataType };
  })();
  const candidateEdges = connectingPort && !connectingPort.source
    ? getEdges().filter(edge => edge.target === connectingPort.fromNodeId) : inputEdges;

  const verdictFor = (port: PortLike, side: 'input' | 'output') => {
    if (!connectingPort?.dataType || !connectingPort.fromNodeId) return undefined;
    const isCandidate = connectingPort.source ? side === 'input' : side === 'output';
    if (!isCandidate) return undefined;
    if (connectingPort.fromNodeId === id) return { allowed: false as const, reason: '不能连接节点自身' };
    const candidate = connectingPort.source
      ? { source: connectingPort.fromNodeId, sourceHandle: connectingPort.handleId, target: id, targetHandle: port.name }
      : { source: id, sourceHandle: port.name, target: connectingPort.fromNodeId, targetHandle: connectingPort.handleId };
    return graphConnectionVerdict(candidate, getNode, candidateEdges);
  };

  const labelOf = (port: PortLike) => typeKey === 'flow.switch' && SWITCH_CASE_PORTS.includes(port.name) && port.label
    ? port.label
    : portDisplayName(port.name, port.label, lang);
  const requiredInputReason = (name: string) => connectedHandles.input.has(name) ? '连线无效' : '未连接';
  const portTitle = (port: PortLike, side: 'input' | 'output', verdict?: { allowed: boolean; reason?: string }) => {
    const bits = [labelOf(port), port.dataType];
    if (side === 'input' && missingInputs.has(port.name)) bits.push(`必需 · ${requiredInputReason(port.name)}`);
    if (verdict && !verdict.allowed) bits.push(verdict.reason ?? '不可连接');
    return bits.join(' · ');
  };

  // Handle 的纵向位置由 CSS 负责（相对端口行垂直居中、水平锚定节点边缘），这里只给连线中的兼容态视觉
  const handleStyle = (verdict?: { allowed: boolean }) => ({
    ...(verdict?.allowed === true ? { boxShadow: '0 0 0 3px var(--vs-success-soft)', borderColor: 'var(--vs-node-ok)' } : {}),
    ...(verdict?.allowed === false ? { opacity: 0.3 } : {})
  });

  const renderPortRow = (port: PortLike, side: 'input' | 'output', firstData: boolean) => {
    const verdict = verdictFor(port, side);
    const handle = (
      <Handle
        id={port.name}
        className={port.dataType === 'Control' ? 'control-handle' : 'data-handle'}
        type={side === 'input' ? 'target' : 'source'}
        position={side === 'input' ? Position.Left : Position.Right}
        style={handleStyle(verdict)}
      />
    );
    return (
      <div
        className={`port-row ${port.dataType === 'Control' ? 'control-port' : ''}${firstData ? ' first-data' : ''}`}
        key={port.name}
      >
        {side === 'input' && handle}
        <span title={portTitle(port, side, verdict)}>
          {side === 'input' && missingInputs.has(port.name) && (
            <em className="port-required" title={`必需输入${requiredInputReason(port.name)}`}>!</em>
          )}
          <span className="port-label">{labelOf(port)}</span>
        </span>
        {side === 'output' && handle}
      </div>
    );
  };

  // 关键警告（错误 / 必需缺口）单独成段：远缩放时仍显示，只有摘要和耗时会被折叠
  const alertText = errorText
    ? `⚠ ${errorText}`
    : missingRequired > 0
      ? `缺 ${missingRequired} 个必需输入`
      : '';
  const resultText = summaryLine
    ? `${summaryLine}${duration !== undefined ? ` · ${duration.toFixed(1)} ms` : ''}`
    : duration !== undefined
      ? `${duration.toFixed(2)} ms`
      : '';
  // 类型 / 模块版本常驻（不再被摘要顶掉），远缩放下让位给关键警告
  const footerMeta = typeKey === 'module.call' ? `V${String(d.moduleVersion ?? '?')}` : typeKey.split('.').pop() || typeKey;
  const hasDetail = Boolean(errorText || summaryLine);

  return (
    <div className={`vision-node ${selected ? 'selected' : ''} status-${stale ? 'stale' : status} ${typeKey.startsWith('flow.') ? 'flow-node' : ''} ${typeKey === 'module.call' ? 'module-node' : ''}${stale ? ' result-stale' : ''}${missingRequired > 0 ? ' node-missing-inputs' : ''} heat-level-${heatLevel}`}
      data-heat-level={heatLevel || undefined} data-heat-percent={heatPercent !== undefined ? heatPercent : undefined}
      title={heatPercent !== undefined ? `${summaryLine ? `${summaryLine} · ` : ''}${duration !== undefined ? `${duration.toFixed(2)} ms` : ''} · ${text('耗时占比', 'duration share')} ${heatPercent}%` : undefined}
      style={{ '--node-accent': nodePresentation(typeKey).color } as CSSProperties}>
      {selected && <span className="node-selection-marker" role="img" aria-label="已选中节点" title="已选中节点">
        <svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true"><path d="M8 3H3v5m13-5h5v5M3 16v5h5m13-5v5h-5" /><circle cx="12" cy="12" r="2" /></svg>
      </span>}
      {breakpoint && <span className="breakpoint-dot" title="断点" />}
      <div className="vision-node-title">
        <span className="vision-node-name" title={String(d.label ?? typeKey)}>
          <NodeCategoryIcon type={typeKey} label={String(d.label ?? typeKey)} /><span>{String(d.label ?? typeKey)}</span>
        </span>
        <span className="node-title-right">
          <button type="button" className="node-configure nodrag nopan" title="配置节点（也可双击节点）" aria-label={`配置节点：${String(d.label ?? typeKey)}`}
            onDoubleClick={(event) => event.stopPropagation()}
            onClick={(event) => { event.stopPropagation(); configureNode(id); }}>
            <svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" aria-hidden="true">
              <path d="M4 7h16M4 17h16" /><circle cx="9" cy="7" r="3" fill="var(--vs-bg-node-title)" /><circle cx="15" cy="17" r="3" fill="var(--vs-bg-node-title)" />
            </svg>
          </button>
          {disposition && !stale && (
            <span className={`node-disposition ${disposition === 'NG' ? 'ng' : 'ok'}`} title="检测判定（与执行状态分开：算法执行成功也可能判定不合格）">
              {disposition}
            </span>
          )}
          <button
            type="button"
            className={`node-breakpoint-toggle nodrag${breakpoint ? ' active' : ''}`}
            title={breakpoint ? '移除断点' : '在此节点设置断点'}
            aria-label={breakpoint ? '移除断点' : '在此节点设置断点'}
            aria-pressed={breakpoint}
            onClick={(event) => {
              event.stopPropagation();
              updateNodeData(id, { breakpoint: !breakpoint });
            }}
          />
          <span className="node-status"><ExecutionStatus status={stale ? 'stale' : status}
            title={stale ? `上次执行状态：${executionStatusLabel(status)}${disposition ? ` · ${disposition}` : ''}` : undefined} /></span>
        </span>
      </div>
      {stale && <div className="node-stale-message">参数已修改，待运行</div>}
      <div className="vision-node-body">
        <div className="port-column input-column">
          {partitionPorts(visibleInputs).map(({ port, firstData }) => renderPortRow(port, 'input', firstData))}
        </div>
        <div className="port-column output-column">
          {partitionPorts(visibleOutputs).map(({ port, firstData }) => renderPortRow(port, 'output', firstData))}
        </div>
      </div>
      {(hiddenCount > 0 || portsExpanded) && <button type="button" className="node-ports-toggle nodrag nopan" aria-expanded={portsExpanded || connection.inProgress}
        onDoubleClick={(event) => event.stopPropagation()}
        onClick={(event) => { event.stopPropagation(); setPortsExpanded((value) => !value); }}>
        {portsExpanded ? '收起未连接端口' : `展开其余端口（${hiddenCount}）`}
      </button>}
      <div
        className={`vision-node-footer${!errorText && missingRequired > 0 ? ' footer-warning' : ''}${stale ? ' footer-stale' : ''}`}
        title={[errorText, missingRequired > 0 ? `缺 ${missingRequired} 个必需输入（未连接或连线无效）` : undefined, summaryLine].filter(Boolean).join(' · ') || undefined}
      >
        {/* 关键警告（缺必需输入 / 错误 / 判定）在最前，远缩放时仍保留；类型与版本常驻右侧 */}
        <span className="footer-main">
          {stale && (alertText || resultText) && <span className="footer-stale-mark" title="上一次运行的结果，不代表当前参数">旧结果 · </span>}
          {alertText && <span className="footer-alert">{alertText}</span>}
          {resultText && <span className="footer-summary">{resultText}</span>}
          {hasDetail && (
            <button type="button" className="footer-detail nodrag" title="在弹窗中查看该节点的完整运行结果"
              onClick={(event) => { event.stopPropagation(); showNodeDetails(id); }}>详情</button>
          )}
        </span>
        <span className="footer-meta" title={typeKey}>{footerMeta}</span>
      </div>
    </div>
  );
}
