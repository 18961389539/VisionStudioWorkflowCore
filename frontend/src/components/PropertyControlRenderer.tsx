import { lazy, Suspense } from 'react';
import { AutoComplete, Input, InputNumber, Select, Switch } from 'antd';
import type { NodeCatalogItem, ParameterDescriptor } from '../domain/types';
import { isParameterVisible, parameterPresentation } from '../domain/validation';
import { isJsonParameter, jsonExampleFor } from '../domain/jsonExamples';
import MatrixEditor from './MatrixEditor';
import JsonTextarea from './JsonTextarea';
import type { ScriptPreviewReport } from './ScriptEditor';
import { sameValue } from './propertyPanelHelpers';

const ScriptEditor = lazy(() => import('./ScriptEditor'));

/** 选项达到这个数量时下拉框支持输入筛选；JLVision 算子表最多有 100+ 项。 */
const SEARCHABLE_SELECT_THRESHOLD = 6;

type Props = {
  parameter: ParameterDescriptor;
  catalogItem: NodeCatalogItem;
  parameters: Record<string, unknown>;
  issue?: string;
  disabled: boolean;
  connectedInputPorts?: readonly string[];
  onRunPreview?: () => void;
  previewBusy?: boolean;
  scriptPreview?: ScriptPreviewReport;
  scriptPreviewBlockedReason?: string;
  resourceKind?: 'camera' | 'device' | 'robot' | 'media';
  candidateOptions: { label: string; value: string }[];
  onChange: (key: string, value: unknown) => void;
  text: (zh: string, en: string) => string;
};

export function PropertyControlRenderer({
  parameter,
  catalogItem,
  parameters,
  issue,
  disabled,
  connectedInputPorts,
  onRunPreview,
  previewBusy,
  scriptPreview,
  scriptPreviewBlockedReason,
  resourceKind,
  candidateOptions,
  onChange,
  text
}: Props) {
  if (catalogItem.type === 'script.csharp' && parameter.name === 'source') {
    return (
      <Suspense fallback={<div className="script-editor-loading">{text('加载脚本编辑器…', 'Loading script editor…')}</div>}>
        <ScriptEditor
          value={String(parameters[parameter.name] ?? parameter.defaultValue ?? '')}
          disabled={disabled}
          connectedInputPorts={connectedInputPorts ?? []}
          onRunPreview={onRunPreview}
          previewBusy={previewBusy}
          preview={scriptPreview}
          previewBlockedReason={scriptPreviewBlockedReason}
          onChange={next => onChange(parameter.name, next)}
        />
      </Suspense>
    );
  }
  if (catalogItem.type === 'jlvision.matrixOp' && ['matrixA', 'matrixB'].includes(parameter.name)) {
    return (
      <MatrixEditor
        label={parameter.label}
        disabled={disabled}
        value={String(parameters[parameter.name] ?? parameter.defaultValue ?? '')}
        onChange={value => onChange(parameter.name, value)}
      />
    );
  }

  const status = issue ? ('error' as const) : undefined;

  if (parameter.type === 'number') {
    return (
      <InputNumber
        size="small"
        aria-label={parameter.label}
        placeholder={parameter.optional ? text('留空自动', 'Leave empty for auto') : undefined}
        status={status}
        disabled={disabled}
        value={parameters[parameter.name] === null || parameter.optional && parameters[parameter.name] === undefined && parameter.defaultValue == null
          ? null : Number(parameters[parameter.name] ?? parameter.defaultValue ?? 0)}
        min={parameter.min ?? undefined}
        max={parameter.max ?? undefined}
        step={parameter.step ?? undefined}
        onChange={(value) => onChange(parameter.name, value)}
      />
    );
  }

  if (parameter.type === 'text') {
    if (parameter.options?.length || resourceKind || parameter.name === 'tagId') {
      return (
        <AutoComplete
          aria-label={parameter.label}
          disabled={disabled}
          status={status}
          placeholder={resourceKind ? text('选择或输入 ID / 路径', 'Select or type an ID / path') : undefined}
          value={String(parameters[parameter.name] ?? parameter.defaultValue ?? '')}
          options={[...(parameter.options ?? []).map(option => ({ label: option.label, value: option.value })), ...candidateOptions]}
          onChange={value => onChange(parameter.name, value)}
        />
      );
    }
    return (
      <Input
        size="small"
        aria-label={parameter.label}
        status={status}
        disabled={disabled}
        value={String(parameters[parameter.name] ?? '')}
        onChange={(event) => onChange(parameter.name, event.target.value)}
      />
    );
  }

  if (parameter.type === 'textarea') {
    const value = String(parameters[parameter.name] ?? parameter.defaultValue ?? '');
    if (isJsonParameter(catalogItem.type, parameter.name)) {
      return (
        <JsonTextarea
          label={parameter.label}
          value={value}
          description={parameter.description ?? undefined}
          example={jsonExampleFor(catalogItem.type, parameter.name)}
          status={status}
          disabled={disabled}
          onChange={(next) => onChange(parameter.name, next)}
        />
      );
    }
    return (
      <Input.TextArea
        size="small"
        aria-label={parameter.label}
        status={status}
        disabled={disabled}
        autoSize={{ minRows: 3, maxRows: 12 }}
        value={value}
        onChange={(event) => onChange(parameter.name, event.target.value)}
      />
    );
  }

  if (parameter.type === 'boolean') {
    return (
      <Switch
        size="small"
        aria-label={parameter.label}
        disabled={disabled}
        checked={Boolean(parameters[parameter.name])}
        onChange={(value) => onChange(parameter.name, value)}
      />
    );
  }

  return (
    <Select
      size="small"
      aria-label={parameter.label}
      status={status}
      disabled={disabled}
      showSearch={Boolean(parameter.options && parameter.options.length >= SEARCHABLE_SELECT_THRESHOLD)}
      optionFilterProp="label"
      filterOption={(input, option) => String(option?.label ?? '').toLowerCase().includes(input.toLowerCase())
        || String(option?.value ?? '').toLowerCase().includes(input.toLowerCase())}
      value={String(parameters[parameter.name] ?? parameter.defaultValue ?? '')}
      options={parameter.options ?? undefined}
      onChange={(value) => {
        onChange(parameter.name, value);
        if (parameter.variantParameter !== parameter.name) return;
        const nextValues = { ...parameters, [parameter.name]: value };
        for (const original of catalogItem.parameters) {
          if (original.name === parameter.name || !isParameterVisible(original, catalogItem.parameters, nextValues)) continue;
          const next = parameterPresentation(original, catalogItem.parameters, nextValues);
          const before = parameterPresentation(original, catalogItem.parameters, parameters);
          if (next.defaultValue !== undefined && (!isParameterVisible(original, catalogItem.parameters, parameters)
            || parameters[original.name] === undefined || sameValue(parameters[original.name], before.defaultValue)))
            onChange(original.name, next.defaultValue);
        }
      }}
    />
  );
}
