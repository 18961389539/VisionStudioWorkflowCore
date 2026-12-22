import { useMemo, useState } from 'react';
import { Alert, Button, Checkbox, InputNumber, Select, Space, Tag } from 'antd';
import { useI18n } from '../i18n/provider';

export interface AssemblyRuleItem {
  id: string;
  kind: 'required' | 'count' | 'extraCount' | 'position' | 'distance' | 'ordered' | 'equalSpacing';
  ids?: string[];
  a?: string;
  b?: string;
  maxDistance?: number;
  nominal?: number;
  nominalSpacing?: number;
  tolerance?: number;
  min?: number;
  max?: number;
  exact?: number;
  axis?: 'x' | 'y' | 'dx' | 'dy';
  direction?: 'asc' | 'desc';
}

export interface AssemblyRuleSet {
  schemaVersion: number;
  frame: string;
  unit: string;
  ruleVersion?: string;
  referenceVersion?: string;
  rules: AssemblyRuleItem[];
}

export interface AssemblyViolationItem {
  RuleId?: string;
  ruleId?: string;
  ObjectId?: string;
  objectId?: string;
  ReasonCode?: string;
  reasonCode?: string;
  Actual?: number;
  actual?: number;
  Lower?: number;
  lower?: number;
  Upper?: number;
  upper?: number;
  Deviation?: number;
  deviation?: number;
}

export interface AssemblyRuleEditorProps {
  rulesJson: string;
  referenceJson?: string;
  violationsJson?: string;
  disabled?: boolean;
  onChange: (nextRulesJson: string) => void;
  onDryRun?: () => void;
  onSelectViolationId?: (objectId: string) => void;
}

interface ParsedReference {
  frame: string;
  unit: string;
  ids: string[];
  items: { id: string; x: number; y: number }[];
}

function parseReference(referenceJson?: string): ParsedReference {
  if (!referenceJson?.trim()) return { frame: 'Workpiece', unit: 'mm', ids: [], items: [] };
  try {
    const parsed = JSON.parse(referenceJson) as {
      frame?: string;
      unit?: string;
      items?: Array<{ id?: string; x?: number; y?: number }>;
    };
    const items = Array.isArray(parsed.items)
      ? parsed.items.filter((i) => typeof i.id === 'string' && i.id.trim().length > 0)
        .map((i) => ({ id: i.id!.trim(), x: Number(i.x ?? 0), y: Number(i.y ?? 0) }))
      : [];
    return {
      frame: typeof parsed.frame === 'string' ? parsed.frame : 'Workpiece',
      unit: typeof parsed.unit === 'string' ? parsed.unit : 'mm',
      ids: items.map((i) => i.id),
      items,
    };
  } catch {
    return { frame: 'Workpiece', unit: 'mm', ids: [], items: [] };
  }
}

export function validateAssemblyRules(ruleSet: AssemblyRuleSet, ref: ParsedReference): string[] {
  const errors: string[] = [];
  if (!ruleSet.unit?.trim()) errors.push('Unit is required.');
  if (ref.ids.length > 0 && ruleSet.unit.trim().toLowerCase() !== ref.unit.trim().toLowerCase()) {
    errors.push(`Unit mismatch: rules='${ruleSet.unit}', reference='${ref.unit}'.`);
  }
  const seen = new Set<string>();
  const knownIds = new Set(ref.ids);
  for (const r of ruleSet.rules) {
    if (!r.id?.trim()) {
      errors.push('Rule ID cannot be empty.');
      continue;
    }
    if (seen.has(r.id)) errors.push(`Duplicate rule ID '${r.id}'.`);
    seen.add(r.id);

    if (knownIds.size > 0) {
      for (const id of r.ids ?? []) {
        if (!knownIds.has(id)) errors.push(`Rule '${r.id}' references unknown ID '${id}'.`);
      }
      if (r.a && !knownIds.has(r.a)) errors.push(`Rule '${r.id}' references unknown ID '${r.a}'.`);
      if (r.b && !knownIds.has(r.b)) errors.push(`Rule '${r.id}' references unknown ID '${r.b}'.`);
    }
    if ((r.kind === 'required' || r.kind === 'position') && (!r.ids || r.ids.length === 0)) {
      errors.push(`Rule '${r.id}' requires non-empty ids.`);
    }
    if (r.kind === 'position' && (r.maxDistance === undefined || r.maxDistance < 0)) {
      errors.push(`Rule '${r.id}' requires non-negative maxDistance.`);
    }
    if (r.kind === 'distance' && (r.tolerance === undefined || r.tolerance < 0)) {
      errors.push(`Rule '${r.id}' requires non-negative tolerance.`);
    }
    if (r.kind === 'equalSpacing' && ((r.ids?.length ?? 0) < 2 || r.tolerance === undefined || r.tolerance < 0)) {
      errors.push(`Rule '${r.id}' requires >= 2 ids and non-negative tolerance.`);
    }
  }
  return errors;
}

export function AssemblyRuleEditor({
  rulesJson,
  referenceJson,
  violationsJson,
  disabled,
  onChange,
  onDryRun,
  onSelectViolationId,
}: AssemblyRuleEditorProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const ref = useMemo(() => parseReference(referenceJson), [referenceJson]);

  const parsedRuleSet = useMemo<AssemblyRuleSet>(() => {
    try {
      const obj = JSON.parse(rulesJson || '{}') as Partial<AssemblyRuleSet>;
      return {
        schemaVersion: obj.schemaVersion ?? 1,
        frame: obj.frame ?? ref.frame,
        unit: obj.unit ?? ref.unit,
        rules: Array.isArray(obj.rules) ? obj.rules : [],
      };
    } catch {
      return { schemaVersion: 1, frame: ref.frame, unit: ref.unit, rules: [] };
    }
  }, [rulesJson, ref.frame, ref.unit]);

  const [selectedIds, setSelectedIds] = useState<string[]>([]);
  const [batchKind, setBatchKind] = useState<'required' | 'position' | 'distance' | 'equalSpacing'>('position');
  const [paramValue, setParamValue] = useState<number>(0.10);
  const [compileErrors, setCompileErrors] = useState<string[]>([]);

  const violations = useMemo<AssemblyViolationItem[]>(() => {
    if (!violationsJson?.trim()) return [];
    try {
      const parsed = JSON.parse(violationsJson) as { items?: AssemblyViolationItem[] };
      return Array.isArray(parsed.items) ? parsed.items : [];
    } catch {
      return [];
    }
  }, [violationsJson]);

  const commitRuleSet = (next: AssemblyRuleSet) => {
    const errors = validateAssemblyRules(next, ref);
    setCompileErrors(errors);
    if (errors.length === 0) {
      onChange(JSON.stringify(next, null, 2));
    }
  };

  const addBatchRules = () => {
    const targetIds = selectedIds.length > 0 ? selectedIds : ref.ids;
    if (targetIds.length === 0) return;
    const nextRules = [...parsedRuleSet.rules];
    const nextIdx = () => `R${nextRules.length + 1}`;

    if (batchKind === 'required') {
      nextRules.push({ id: nextIdx(), kind: 'required', ids: [...targetIds] });
    } else if (batchKind === 'position') {
      nextRules.push({ id: nextIdx(), kind: 'position', ids: [...targetIds], maxDistance: paramValue });
    } else if (batchKind === 'equalSpacing') {
      nextRules.push({ id: nextIdx(), kind: 'equalSpacing', ids: [...targetIds], tolerance: paramValue });
    } else if (batchKind === 'distance') {
      for (let i = 0; i < targetIds.length - 1; i++) {
        const aId = targetIds[i];
        const bId = targetIds[i + 1];
        const pa = ref.items.find((p) => p.id === aId);
        const pb = ref.items.find((p) => p.id === bId);
        const nominal = pa && pb ? Math.hypot(pb.x - pa.x, pb.y - pa.y) : 2.54;
        nextRules.push({
          id: nextIdx(),
          kind: 'distance',
          a: aId,
          b: bId,
          nominal: Number(nominal.toFixed(4)),
          tolerance: paramValue,
        });
      }
    }
    commitRuleSet({ ...parsedRuleSet, rules: nextRules });
  };

  const unitMismatch = ref.ids.length > 0 && parsedRuleSet.unit.toLowerCase() !== ref.unit.toLowerCase();

  return (
    <div data-testid="assembly-rule-editor" style={{ padding: '8px 10px', border: '1px solid var(--vs-border, #d9d9d9)', borderRadius: 6, marginBottom: 8 }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 6 }}>
        <strong>{text('装配规则编辑器', 'Assembly Rule Editor')}</strong>
        <Space size={4}>
          <Tag color={unitMismatch ? 'red' : 'blue'}>{text('单位', 'Unit')}: {parsedRuleSet.unit}</Tag>
          {onDryRun && (
            <Button size="small" onClick={onDryRun} disabled={disabled || compileErrors.length > 0}>
              {text('规则试跑', 'Dry Run Rules')}
            </Button>
          )}
        </Space>
      </div>

      {unitMismatch && (
        <Alert
          type="error"
          showIcon
          style={{ marginBottom: 6 }}
          title={text(`单位冲突：规则为 ${parsedRuleSet.unit}，参考表为 ${ref.unit}`, `Unit mismatch: rules=${parsedRuleSet.unit}, reference=${ref.unit}`)}
        />
      )}

      {compileErrors.length > 0 && (
        <Alert
          data-testid="assembly-rule-compile-errors"
          type="error"
          showIcon
          style={{ marginBottom: 6 }}
          title={text('规则编译失败，未替换当前配方', 'Rule compilation failed; production recipe unchanged')}
          description={compileErrors.join(' | ')}
        />
      )}

      {ref.ids.length > 0 && (
        <div style={{ marginBottom: 8 }}>
          <div style={{ fontSize: 12, marginBottom: 4 }}>{text('对象点选（留空表示全部）', 'Select Reference IDs (empty = all)')}:</div>
          <Checkbox.Group
            value={selectedIds}
            disabled={disabled}
            onChange={(vals) => setSelectedIds(vals.map(String))}
          >
            <Space wrap size={[4, 4]}>
              {ref.ids.map((id) => (
                <Checkbox key={id} value={id}>{id}</Checkbox>
              ))}
            </Space>
          </Checkbox.Group>
        </div>
      )}

      <Space wrap style={{ marginBottom: 8 }}>
        <Select
          size="small"
          aria-label={text('批量规则类型', 'Batch rule kind')}
          value={batchKind}
          disabled={disabled}
          onChange={(v) => setBatchKind(v)}
          options={[
            { label: text('位置公差 (position)', 'Position (position)'), value: 'position' },
            { label: text('相邻间距 (distance)', 'Adjacent Distance (distance)'), value: 'distance' },
            { label: text('等间距 (equalSpacing)', 'Equal Spacing (equalSpacing)'), value: 'equalSpacing' },
            { label: text('必检集合 (required)', 'Required Set (required)'), value: 'required' },
          ]}
        />
        {batchKind !== 'required' && (
          <InputNumber
            size="small"
            min={0}
            step={0.01}
            value={paramValue}
            disabled={disabled}
            aria-label={text('公差/最大偏差', 'Tolerance / Max Distance')}
            onChange={(v) => setParamValue(typeof v === 'number' ? v : 0)}
          />
        )}
        <Button size="small" type="primary" disabled={disabled || ref.ids.length === 0} onClick={addBatchRules}>
          {text('相邻批量建规则', 'Add Batch Rule')}
        </Button>
      </Space>

      <div style={{ fontSize: 12, color: 'var(--vs-text-2)' }}>
        {text(`当前规则数：${parsedRuleSet.rules.length}`, `Active rules: ${parsedRuleSet.rules.length}`)}
      </div>

      {violations.length > 0 && (
        <div style={{ marginTop: 8 }}>
          <div style={{ fontSize: 12, fontWeight: 600, marginBottom: 4 }}>{text('超差定位', 'Out-of-tolerance Items')}:</div>
          <Space wrap size={4}>
            {violations.map((v, idx) => {
              const objId = v.ObjectId ?? v.objectId ?? '';
              const ruleId = v.RuleId ?? v.ruleId ?? '';
              return (
                <Button
                  key={`${ruleId}-${objId}-${idx}`}
                  size="small"
                  danger
                  onClick={() => objId && onSelectViolationId?.(objId)}
                >
                  {ruleId}: {objId}
                </Button>
              );
            })}
          </Space>
        </div>
      )}
    </div>
  );
}
