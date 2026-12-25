import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Button, Empty, Input, Tooltip } from 'antd';
import { parameterHelp } from '../i18n/labels/parameterHelp';
import type { Node } from '@xyflow/react';
import type { CameraDescriptor, DeviceDescriptor, MediaSourceDescriptor, NodeCatalogItem, ParameterDescriptor, ParameterPreset, RobotDescriptor } from '../domain/types';
import { parameterPresetText, readParameterPresets } from '../i18n/labels/parameterPresets';
import { isParameterVisible, parameterPresentation, validateParameterValues } from '../domain/validation';
import { roiConfigurationIssue } from '../editor/nodeConfigurationState';
import { apiFetch, readJsonResponse } from '../services/apiClient';
import { apiUrl } from '../services/endpoints';
import type { ScriptPreviewReport } from './ScriptEditor';
import { useI18n } from '../i18n/provider';
import { PropertyRoiEditor } from './PropertyRoiEditor';
import { PropertyControlRenderer } from './PropertyControlRenderer';
import {
  buildSections,
  cameraCapabilitySummary,
  isRequiredParameter,
  isVisionRoi,
  presetIsActive,
  sameValue
} from './propertyPanelHelpers';

type Props = {
  node?: Node;
  catalogItem?: NodeCatalogItem;
  onChange: (key: string, value: unknown) => void;
  /** 一次写入一组参数。配置弹窗和画布快速调参用它，避免多次历史记录。 */
  onChangeMany?: (patch: Record<string, unknown>) => void;
  /** 运行/调试在飞时冻结参数编辑：结果对应提交时的流程，边跑边改会让人误以为新参数已被验证 */
  disabled?: boolean;
  /** 在图像查看器中居中显示当前节点的 ROI */
  onLocateRoi?: (key?: string) => void;
  roiFields?: { key: string; label: string; emptyText?: string; showEmpty?: boolean }[];
  /** Hide controls rendered in a specialized editor while keeping validation and reset behavior. */
  hiddenParameterNames?: readonly string[];
  /** Data ports currently connected to this node; script completion uses them for Input("..."). */
  connectedInputPorts?: readonly string[];
  /** script.csharp：用暂存参数测试当前节点。 */
  onRunPreview?: () => void;
  onOpenResourcePanel?: (kind: 'camera' | 'device' | 'robot' | 'media') => void;
  previewBusy?: boolean;
  scriptPreview?: ScriptPreviewReport;
  scriptPreviewBlockedReason?: string;
  /** 从校验问题跳转过来时，滚动并短暂高亮指定参数；tick 用于重复定位同一参数。 */
  focusParameter?: { name: string; tick: number };
  /** 节点弹窗按打开时基线算出的本次修改参数；独立属性面板不传，改用出厂默认偏离项。 */
  changedParameterNames?: ReadonlySet<string>;
};

/** 参数表格超过这个数量才提供筛选框，短表单直接浏览更快。 */
const PARAMETER_FILTER_THRESHOLD = 8;

export default function PropertyPanel({ node, catalogItem, onChange, onChangeMany, disabled = false, onLocateRoi, roiFields, hiddenParameterNames, connectedInputPorts,
  onRunPreview, onOpenResourcePanel, previewBusy, scriptPreview, scriptPreviewBlockedReason, focusParameter,
  changedParameterNames: sessionChangedNames }: Props) {
  const panelRef = useRef<HTMLDivElement>(null);
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => lang === 'en' ? en : zh, [lang]);
  const [focusedParameter, setFocusedParameter] = useState<string>();
  const sections = useMemo(() => buildSections(catalogItem ? { ...catalogItem,
    parameters: catalogItem.parameters.map(parameter => parameterPresentation(parameter, catalogItem.parameters,
      (node?.data.parameters ?? {}) as Record<string, unknown>)) } : undefined, lang), [catalogItem, node?.data.parameters, lang]);
  const [parameterFilter, setParameterFilter] = useState('');
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [reviewMode, setReviewMode] = useState(false);
  const [resetUndoSnapshot, setResetUndoSnapshot] = useState<Record<string, unknown> | undefined>(undefined);
  const [resourceOptions, setResourceOptions] = useState<Record<'camera' | 'device' | 'robot' | 'media', { label: string; value: string }[]>>({
    camera: [], device: [], robot: [], media: []
  });
  const [resourceErrors, setResourceErrors] = useState<Partial<Record<'camera' | 'device' | 'robot' | 'media', string>>>({});
  const [resourceLoading, setResourceLoading] = useState<Partial<Record<'camera' | 'device' | 'robot' | 'media', boolean>>>({});
  const [deviceDescriptors, setDeviceDescriptors] = useState<DeviceDescriptor[]>([]);
  const [resourceRetry, setResourceRetry] = useState(0);
  useEffect(() => { setParameterFilter(''); setShowAdvanced(false); setReviewMode(false); setResetUndoSnapshot(undefined); setFocusedParameter(undefined); }, [node?.id, catalogItem?.type]);
  useEffect(() => {
    if (!focusParameter) return;
    setShowAdvanced(true);
    setReviewMode(false);
    setParameterFilter('');
    setFocusedParameter(focusParameter.name);
    const highlightTimer = window.setTimeout(() => setFocusedParameter(undefined), 2_600);
    const scrollTimer = window.setTimeout(() => {
      const target = Array.from(panelRef.current?.querySelectorAll<HTMLElement>('[data-parameter]') ?? [])
        .find((element) => element.dataset.parameter === focusParameter.name);
      target?.scrollIntoView?.({ block: 'center', behavior: 'smooth' });
    }, 0);
    return () => { window.clearTimeout(highlightTimer); window.clearTimeout(scrollTimer); };
  }, [focusParameter]);
  useEffect(() => {
    if (!catalogItem) return;
    const names = new Set(catalogItem.parameters.map((parameter) => parameter.name));
    const requested: { kind: 'camera' | 'device' | 'robot' | 'media'; url: string }[] = [];
    if (names.has('cameraId')) requested.push({ kind: 'camera', url: apiUrl('cameras') });
    if (names.has('deviceId') || names.has('tagId')) requested.push({ kind: 'device', url: apiUrl('devices') });
    if (names.has('robotId')) requested.push({ kind: 'robot', url: apiUrl('robots') });
    if (catalogItem.type === 'image.load' && names.has('path'))
      requested.push({ kind: 'media', url: apiUrl('media/sources') });
    if (requested.length === 0) return;

    const controller = new AbortController();
    for (const { kind } of requested) {
      setResourceLoading((current) => ({ ...current, [kind]: true }));
      setResourceErrors((current) => ({ ...current, [kind]: undefined }));
    }
    const load = async (kind: 'camera' | 'device' | 'robot' | 'media', url: string) => {
      try {
        const response = await apiFetch(url, { signal: controller.signal });
        const errorLabel = text('资源列表不可用', 'Resource list unavailable');
        let options: { label: string; value: string }[];
        if (kind === 'camera') {
          const items: CameraDescriptor[] = await readJsonResponse(response, { errorLabel });
          options = items.map((item) => ({
            label: `${item.name} · ${item.id} · ${cameraCapabilitySummary(item.capabilities, text)}`,
            value: item.id
          }));
        } else if (kind === 'device') {
          const items: DeviceDescriptor[] = await readJsonResponse(response, { errorLabel });
          if (!controller.signal.aborted) setDeviceDescriptors(items);
          options = items.map((item) => ({ label: `${item.name} · ${item.id}`, value: item.id }));
        } else if (kind === 'robot') {
          const items: RobotDescriptor[] = await readJsonResponse(response, { errorLabel });
          options = items.map((item) => ({ label: `${item.name} · ${item.id}`, value: item.id }));
        } else {
          const items: MediaSourceDescriptor[] = await readJsonResponse(response, { errorLabel });
          options = items.map((item) => ({
            label: `${item.name} · ${item.kind === 'linked' ? text('服务端目录', 'Server folder') : text('媒体库', 'Media library')} · ${text(`${item.itemCount} 张`, `${item.itemCount} item(s)`)}`,
            value: item.source
          }));
        }
        if (!controller.signal.aborted) setResourceOptions((current) => ({ ...current, [kind]: options }));
      } catch (error) {
        if (!controller.signal.aborted) setResourceErrors((current) => ({
          ...current, [kind]: error instanceof Error ? error.message : text('无法加载资源列表', 'Failed to load the resource list')
        }));
      } finally {
        if (!controller.signal.aborted) setResourceLoading((current) => ({ ...current, [kind]: false }));
      }
    };
    for (const { kind, url } of requested) void load(kind, url);
    return () => controller.abort();
  }, [catalogItem, resourceRetry, text]);

  if (!node || !catalogItem) {
    return (
      <div className="property-panel" title={disabled ? text('运行/调试进行中，参数编辑已冻结（结果对应提交时的流程）', 'Run or debug in progress: parameter editing is frozen (results match the workflow as submitted)') : undefined}>
      <div className="panel-title">{text('属性', 'Properties')}{disabled ? text(' · 运行中已冻结', ' · frozen while running') : ''}</div>
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('选择一个节点', 'Select a node')} />
      </div>
    );
  }

  const parameters = (node.data.parameters ?? {}) as Record<string, unknown>;
  const selectedDevice = deviceDescriptors.find((device) => device.id === String(parameters.deviceId ?? ''));
  const tagOptions = (selectedDevice?.tags ?? []).map((tag) => ({
    label: `${tag.name} · ${tag.id}`,
    value: tag.id
  }));
  const resourceForParameter = (parameter: ParameterDescriptor): 'camera' | 'device' | 'robot' | 'media' | undefined => {
    if (parameter.name === 'cameraId') return 'camera';
    if (parameter.name === 'deviceId' || parameter.name === 'tagId') return 'device';
    if (parameter.name === 'robotId') return 'robot';
    if (catalogItem.type === 'image.load' && parameter.name === 'path') return 'media';
    return undefined;
  };
  const resourcePanelLabel: Record<'camera' | 'device' | 'robot' | 'media', string> = {
    camera: text('管理相机', 'Manage cameras'), device: text('管理设备', 'Manage devices'), robot: text('管理机器人', 'Manage robots'), media: text('打开媒体库', 'Open media library')
  };
  const optionsForParameter = (parameter: ParameterDescriptor) => {
    if (parameter.name === 'tagId') return tagOptions;
    const resource = resourceForParameter(parameter);
    return resource ? resourceOptions[resource] : [];
  };
  const filterKeyword = parameterFilter.trim().toLowerCase();
  const matchesParameterFilter = (parameter: ParameterDescriptor) => !filterKeyword
    || [parameter.label, parameter.name, parameter.group, parameter.description]
      .some((value) => String(value ?? '').toLowerCase().includes(filterKeyword));

  // 参数值预检（与“校验”问题列表共用同一套判定）：数字缺失/非法/越界、选择项越界
  const paramIssues = new Map(validateParameterValues(catalogItem.parameters, parameters).map((issue) => [issue.name, issue.message]));
  const modified = catalogItem.parameters.filter((parameter) => parameters[parameter.name] !== undefined
    && parameter.defaultValue !== undefined
    && !sameValue(parameters[parameter.name], parameter.defaultValue));
  const modifiedNames = new Set(modified.map((parameter) => parameter.name));
  const configuredRoiFields = roiFields ?? [{ key: 'roi', label: text('感兴趣区域', 'Region of interest') }];
  // 节点弹窗只看本次暂存修改；独立属性面板把已有 ROI 也视为非默认配置。
  const changedNames = new Set(sessionChangedNames ?? modifiedNames);
  if (!sessionChangedNames) {
    configuredRoiFields.forEach((field) => {
      if (parameters[field.key] !== undefined) changedNames.add(field.key);
    });
  }
  const roiFieldIssue = (field: { key: string; label: string }) => {
    const value = parameters[field.key];
    return value === undefined ? undefined : roiConfigurationIssue(value, field.label, 1024, lang);
  };
  const roiFieldPresent = (field: { key: string; showEmpty?: boolean }) =>
    parameters[field.key] !== undefined || Boolean(field.showEmpty);
  const visibleRoiFields = configuredRoiFields.filter((field) => {
    if (!roiFieldPresent(field)) return false;
    if (filterKeyword && !`${field.label} ${field.key}`.toLowerCase().includes(filterKeyword)) return false;
    return !reviewMode || changedNames.has(field.key) || Boolean(roiFieldIssue(field));
  });

  /** 高级参数默认折叠；上下文参数（由 visibleWhen 控制）保持原有“条件满足即出现”的行为，
   *  已修改、有错误或正在筛选时也始终露出，避免“改了却看不见”。 */
  const shouldShowParameter = (parameter: ParameterDescriptor) => isRequiredParameter(parameter)
    || !parameter.advanced
    || showAdvanced
    || Boolean(parameter.visibleWhen)
    || Boolean(parameter.visibleWhenAll?.length)
    || Boolean(filterKeyword)
    || reviewMode
    || paramIssues.has(parameter.name)
    || modifiedNames.has(parameter.name)
    || Boolean(sessionChangedNames?.has(parameter.name));

  /** 可见且未被专用编辑器接管的参数；筛选计数与分组渲染共用这一口径。 */
  const eligibleParameters = sections.flatMap((section) => section.parameters.filter((parameter) =>
    !hiddenParameterNames?.includes(parameter.name)
    && isParameterVisible(parameter, catalogItem.parameters, parameters)));
  const visibleSections = sections.map((section) => ({
    ...section,
    parameters: section.parameters.filter((parameter) => !hiddenParameterNames?.includes(parameter.name)
      && isParameterVisible(parameter, catalogItem.parameters, parameters)
      && matchesParameterFilter(parameter)
      && shouldShowParameter(parameter)
      && (!reviewMode || changedNames.has(parameter.name) || paramIssues.has(parameter.name))),
  })).filter((section) => section.parameters.length > 0);
  const presentRoiFields = configuredRoiFields.filter(roiFieldPresent);
  const visibleParameterCount = visibleSections.reduce((total, section) => total + section.parameters.length, 0)
    + visibleRoiFields.length;
  const filterableParameterCount = eligibleParameters.length + presentRoiFields.length;
  const advancedParameterCount = eligibleParameters.filter((parameter) => parameter.advanced).length;
  const showParameterFilter = filterableParameterCount > PARAMETER_FILTER_THRESHOLD;
  const reviewCount = eligibleParameters
    .filter((parameter) => changedNames.has(parameter.name) || paramIssues.has(parameter.name)).length
    + presentRoiFields.filter((field) => changedNames.has(field.key) || roiFieldIssue(field)).length;

  const resetAll = () => {
    if (modified.length === 0) return;
    setResetUndoSnapshot(Object.fromEntries(modified.map((parameter) => [parameter.name, parameters[parameter.name]])));
    modified.forEach((parameter) => onChange(parameter.name, parameter.defaultValue));
  };
  const undoResetAll = () => {
    if (!resetUndoSnapshot) return;
    Object.entries(resetUndoSnapshot).forEach(([key, value]) => onChange(key, value));
    setResetUndoSnapshot(undefined);
  };

  const renderRow = (parameter: ParameterDescriptor) => {
    const wide = parameter.type === 'textarea' || parameter.type === 'text';
    const resourceKind = resourceForParameter(parameter);
    const isModified = parameters[parameter.name] !== undefined
      && parameter.defaultValue !== undefined
      && !sameValue(parameters[parameter.name], parameter.defaultValue);
    const issue = paramIssues.get(parameter.name);
    const changedInSession = changedNames.has(parameter.name);
    const focused = focusedParameter === parameter.name;
    const help = parameterHelp(catalogItem.type, parameter.name);
    // 参考性说明（描述 + 典型值/影响/失败后果）收进 ? 悬停提示，面板里只留必填、改动、错误这些状态信息。
    const helpTooltip = parameter.description || help ? (
      <div className="property-help-tooltip">
        {parameter.description && <div>{parameter.description}</div>}
        {help && <div className="property-param-help">
          <span><strong>{text('典型值', 'Typical')}</strong>{lang === 'en' ? help.typical.en : help.typical.zh}</span>
          <span><strong>{text('影响', 'Impact')}</strong>{lang === 'en' ? help.impact.en : help.impact.zh}</span>
          <span><strong>{text('失败后果', 'If wrong')}</strong>{lang === 'en' ? help.failure.en : help.failure.zh}</span>
        </div>}
      </div>
    ) : null;
    return (
      <div className={`property-row${wide ? ' wide' : ''}`} key={parameter.name} data-parameter={parameter.name}
        style={focused ? { outline: '2px solid var(--vs-accent)', outlineOffset: -2, borderRadius: 4, background: 'var(--vs-accent-soft)' } : undefined}>
        <label>
          <span className="property-label-text">
            <span className="property-label-name">
              {parameter.label}{parameter.unit ? ` (${parameter.unit})` : ''}
            </span>
            {isRequiredParameter(parameter) && <em className="property-required">{text('必填', 'Required')}</em>}
            {helpTooltip && <Tooltip title={helpTooltip} trigger={['hover', 'focus']}>
              <button type="button" className="property-help" aria-label={text(`${parameter.label}说明`, `${parameter.label} help`)}>?</button>
            </Tooltip>}
            {(isModified || changedInSession) && (
              <span className="property-label-actions">
                <em className="property-modified">{changedInSession ? text('本次已改', 'Changed') : text('非默认', 'Non-default')}</em>
                <button
                  type="button"
                  className="property-reset"
                  title={text(`恢复默认值 ${String(parameter.defaultValue)}`, `Restore default ${String(parameter.defaultValue)}`)}
                  aria-label={text(`恢复 ${parameter.label} 的默认值`, `Restore the default value of ${parameter.label}`)}
                  disabled={disabled}
                  onClick={() => onChange(parameter.name, parameter.defaultValue)}
                >↺</button>
              </span>
            )}
          </span>
        </label>
        <div className="property-control">
          <PropertyControlRenderer
            parameter={parameter}
            catalogItem={catalogItem}
            parameters={parameters}
            issue={issue}
            disabled={disabled}
            connectedInputPorts={connectedInputPorts}
            onRunPreview={onRunPreview}
            previewBusy={previewBusy}
            scriptPreview={scriptPreview}
            scriptPreviewBlockedReason={scriptPreviewBlockedReason}
            resourceKind={resourceKind}
            candidateOptions={optionsForParameter(parameter)}
            onChange={onChange}
            text={text}
          />
          {resourceKind && resourceLoading[resourceKind] && <span className="property-context-loading" role="status">{text('正在加载候选项…', 'Loading candidates…')}</span>}
          {resourceKind && resourceErrors[resourceKind] && <div className="property-context-error" role="alert">
            <span>{resourceErrors[resourceKind]}</span>
            <Button size="small" type="link" disabled={resourceLoading[resourceKind]}
              onClick={() => setResourceRetry((retry) => retry + 1)}>{text('重试', 'Retry')}</Button>
          </div>}
          {resourceKind && onOpenResourcePanel && <Button className="property-context-action" size="small" type="link"
            disabled={disabled} onClick={() => onOpenResourcePanel(resourceKind)}>
            {resourcePanelLabel[resourceKind]}
          </Button>}
          {issue && <div style={{ color: 'var(--vs-text-danger)', fontSize: 11, lineHeight: 1.45 }}>{issue}</div>}
        </div>
      </div>
    );
  };

  const presets = readParameterPresets(catalogItem);
  const applyPreset = (preset: ParameterPreset) => {
    if (onChangeMany) onChangeMany(preset.values);
    else Object.entries(preset.values).forEach(([key, value]) => onChange(key, value));
  };

  return (
    <div className="property-panel" ref={panelRef}>
      {disabled && (
        <div className="property-frozen-note">{text('运行/调试进行中：参数编辑已冻结，结果对应提交时的流程；结束后可继续编辑。', 'Run or debug in progress: parameter editing is frozen and results match the submitted workflow; editing resumes when it ends.')}</div>
      )}
      {presets.length > 0 && <div className="property-presets" role="group" aria-label={text('场景预设', 'Scene presets')}>
        <span className="property-presets-label">{text('场景预设', 'Scene presets')}</span>
        <div className="property-presets-buttons">
          {presets.map((preset) => {
            const copy = parameterPresetText(catalogItem.type, preset, lang);
            const selected = presetIsActive(preset, parameters, catalogItem.parameters);
            return <Button key={preset.id} size="small" type={selected ? 'primary' : 'default'}
              aria-pressed={selected} disabled={disabled} title={copy.description}
              onClick={() => applyPreset(preset)}>{copy.label}</Button>;
          })}
        </div>
        <p className="property-presets-note">{text('一次写入这一组联动参数。搜索几何、模型文件和网络输入尺寸保持不变。',
          'Writes this linked set. Search geometry, model files, and network input size stay as they are.')}</p>
      </div>}
      {catalogItem.parameters.length > 0 && <div className="property-subtitle property-actions">
        {filterableParameterCount > PARAMETER_FILTER_THRESHOLD && <Button size="small" type={reviewMode ? 'primary' : 'text'}
          aria-pressed={reviewMode} disabled={reviewCount === 0 && !reviewMode}
          title={sessionChangedNames
            ? reviewCount === 0 ? text('本次没有修改参数，也没有校验问题', 'No staged parameter changes or validation issues')
              : text('只列出本次修改和校验未通过的参数，便于应用前核对', 'Show only staged changes and invalid parameters for review before applying')
            : reviewCount === 0 ? text('没有偏离出厂默认值的参数，也没有校验问题', 'No non-default parameters or validation issues')
              : text('只列出偏离出厂默认值和校验未通过的参数', 'Show only parameters that differ from factory defaults or have validation issues')}
          onClick={() => setReviewMode((value) => !value)}>
          {reviewMode ? text('退出核对', 'Exit review')
            : text(`只看改动${reviewCount > 0 ? `（${reviewCount}）` : ''}`, `Review changes${reviewCount > 0 ? ` (${reviewCount})` : ''}`)}
        </Button>}
        {/* 单条操作不再藏在“更多参数操作 ···”菜单里：直接可见、一次点击（与“还原为打开时”互补：
            本按钮回到节点出厂默认值，弹窗标题栏的“还原为打开时”回到打开弹窗那一刻的值） */}
        {advancedParameterCount > 0 && <Button size="small" type="text" aria-pressed={showAdvanced}
          title={showAdvanced ? text('只展示首屏常用参数；已修改与有错误的参数始终可见', 'Show only the common first-screen parameters; changed and invalid parameters stay visible') : text('展开首屏之外的参数；已修改与有错误的参数始终可见', 'Expand parameters beyond the first screen; changed and invalid parameters stay visible')}
          onClick={() => setShowAdvanced((value) => !value)}>
          {showAdvanced ? text('仅显示常用参数', 'Show common only') : text(`显示全部参数（还有 ${advancedParameterCount} 项）`, `Show all parameters (${advancedParameterCount} more)`)}
        </Button>}
        <Button size="small" type="text" disabled={disabled || modified.length === 0}
          title={text('把已改参数恢复为节点出厂默认值；如需恢复为打开弹窗时的值，用标题栏的“还原为打开时”', 'Restore changed parameters to the node factory defaults; to restore the values from when the dialog opened, use “Revert to opened” in the title bar')}
          onClick={resetAll}>{text(`恢复出厂默认（${modified.length}）`, `Restore defaults (${modified.length})`)}</Button>
        {resetUndoSnapshot && modified.length === 0 && (
          <Button size="small" type="link" disabled={disabled}
            title={text('撤销刚才的「恢复出厂默认」，还原之前的暂存参数', 'Undo the last “restore factory defaults” and bring back the previous staged parameters')}
            onClick={undoResetAll}>{text('撤销重置', 'Undo reset')}</Button>
        )}
      </div>}
      {showParameterFilter && <div className="property-filter">
        <Input size="small" allowClear value={parameterFilter} disabled={disabled}
          aria-label={text('筛选参数', 'Filter parameters')} placeholder={text('筛选参数：名称、分组或说明', 'Filter parameters: name, group or description')}
          prefix={<span aria-hidden="true">⌕</span>}
          onChange={(event) => setParameterFilter(event.target.value)} />
        <span className="property-filter-count" role="status">
          {filterKeyword ? text(`${visibleParameterCount}/${filterableParameterCount} 个参数`, `${visibleParameterCount}/${filterableParameterCount} parameters`)
            : advancedParameterCount > 0 ? text(`常用 ${visibleParameterCount} / 共 ${filterableParameterCount} 个参数`, `${visibleParameterCount} common / ${filterableParameterCount} total parameters`)
              : text(`共 ${filterableParameterCount} 个参数`, `${filterableParameterCount} parameters`)}
        </span>
      </div>}

      <div className="property-list">
        {visibleRoiFields.map((field) => {
          const value = parameters[field.key];
          const roi = isVisionRoi(value) ? value : undefined;
          const roiIssue = roiFieldIssue(field);
          const roiFocused = focusedParameter === field.key;
          return <div className="roi-property" key={field.key} data-parameter={field.key}
            style={roiFocused ? { outline: '2px solid var(--vs-accent)', outlineOffset: -2, borderRadius: 4, background: 'var(--vs-accent-soft)' } : undefined}>
            <div className="roi-property-title">
              <span>{field.label}</span>
              {onLocateRoi && <button type="button" className="text-button" disabled={disabled}
                onClick={() => onLocateRoi(field.key)} title={text('在图像查看器中编辑此选区', 'Edit this region in the image viewer')}>{text('在图像中编辑', 'Edit on image')}</button>}
            </div>
            {roiIssue ? <div role="alert" className="roi-invalid-state" style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
              <span className="roi-polygon-note" style={{ color: 'var(--vs-text-danger)', flex: 1 }}>{roiIssue}</span>
              <Button size="small" danger disabled={disabled} onClick={() => onChange(field.key, undefined)}>{text('清除无效区域', 'Clear invalid region')}</Button>
            </div> : roi ? <PropertyRoiEditor roi={roi} disabled={disabled} onChange={(next) => onChange(field.key, next)} />
              : value !== undefined ? <code>{JSON.stringify(value)}</code>
                : <span className="roi-polygon-note">{field.emptyText ?? text('未设置', 'Not set')}</span>}
          </div>;
        })}
        {catalogItem.parameters.length === 0 && !parameters.roi && !roiFields && <div className="property-empty">{text('无可配置参数', 'No configurable parameters')}</div>}
        {visibleSections.map((section, index) => (
          <div key={section.title ?? `section-${index}`}>
            {section.title && <div className="property-group">{section.title}</div>}
            {section.parameters.map(renderRow)}
          </div>
        ))}
        {reviewMode && visibleParameterCount === 0 && <div className="property-empty" role="status">
          {text('当前筛选下没有改动或异常参数。', 'No changed or invalid parameters match the current filter.')}
          <Button size="small" type="link" onClick={() => { setReviewMode(false); setParameterFilter(''); }}>
            {text('显示全部参数', 'Show all parameters')}
          </Button>
        </div>}
        {!reviewMode && showParameterFilter && filterKeyword && visibleSections.length === 0 && <div className="property-empty">
          {text(`没有匹配“${parameterFilter.trim()}”的参数`, `No parameters match “${parameterFilter.trim()}”`)}
          <Button size="small" type="link" onClick={() => setParameterFilter('')}>{text('清除筛选', 'Clear filter')}</Button>
        </div>}
      </div>
    </div>
  );
}
