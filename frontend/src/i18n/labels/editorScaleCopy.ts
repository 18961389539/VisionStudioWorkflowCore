/**
 * 数百节点编辑器的界面文案。放在 i18n/labels 下，和节点用法说明一起维护。
 */
import type { NodeUsage } from './nodeUsage';

type Pair = { zh: string; en: string };

export function contractDriftAdvisory(nodeSchema: number, catalogSchema: number): string {
  return `画布上的契约是 v${nodeSchema}，目录已是 v${catalogSchema}。下面列出的默认值、单位和坐标系变化需要在替换或迁移前核对。`;
}

export function contractDriftIssue(label: string, nodeSchema: number, catalogSchema: number): string {
  return `节点「${label}」的契约版本 v${nodeSchema} 低于目录 v${catalogSchema}。打开节点说明中的版本迁移预览，核对默认值、单位和平台差异。`;
}

export function replaceHistoryLabel(): string {
  return '批量替换节点';
}

export function replaceSuccess(count: number, dropped: number): string {
  return dropped > 0
    ? `已替换 ${count} 个节点，${dropped} 条连线因端口不兼容已断开`
    : `已替换 ${count} 个节点`;
}

export function emptyPortMark(): string {
  return '无';
}

export function missingOutputHandle(): string {
  return '连线没有输出端口名';
}

export function missingOriginalOutput(handle: string): string {
  return `原输出 ${handle} 不存在`;
}

export function outputRemapFailure(dataType: string, handle: string, none: boolean): string {
  return none ? `目标节点没有 ${dataType} 输出承接 ${handle}` : `${dataType} 有多个输出，无法自动改接 ${handle}`;
}

export function unknownUpstreamType(): string {
  return '上游端口类型未知';
}

export function inputRemapFailure(sourceType: string, none: boolean): string {
  return none ? `没有可承接 ${sourceType} 的输入` : `${sourceType} 有多个可承接输入，无法自动改接`;
}

export function incompatiblePorts(sourceType: string, targetType: string): string {
  return `类型不兼容：${sourceType} → ${targetType}`;
}

export type GuideSectionCopy = { key: string; titleZh: string; titleEn: string; bodyZh: string; bodyEn: string };

export function guideSectionCopy(input: {
  category: string;
  displayName: string;
  description: string;
  requiredPorts: string;
  optionalPorts: string;
  parameters: { label: string; detail: string; unit?: string | null }[];
  hiddenParameterCount: number;
  outputs: string[];
  usage?: NodeUsage;
  multiOperator: boolean;
  parallel: boolean;
  deterministic?: boolean;
  executionMode?: string;
  platform?: { summary: string; windows?: string; linux?: string };
  presets: { label: string; description: string }[];
}): GuideSectionCopy[] {
  const scenario: Pair = input.usage?.purpose ?? {
    zh: input.description || `用于${input.category}：${input.displayName}。`,
    en: input.description || `Used in ${input.category}: ${input.displayName}.`
  };
  const inputs: Pair = input.usage?.inputs ?? {
    zh: `必需：${input.requiredPorts}。可选：${input.optionalPorts}。`,
    en: `Required: ${input.requiredPorts}. Optional: ${input.optionalPorts}.`
  };
  const parameters: Pair = input.parameters.length === 0
    ? { zh: '没有需要在配置页填写的参数。', en: 'No parameters to fill in on the configuration page.' }
    : {
      zh: `${input.parameters.map((parameter) => `${parameter.label}：${parameter.detail}${parameter.unit ? `，单位 ${parameter.unit}` : ''}`).join('；')}${input.hiddenParameterCount > 0 ? '。其余参数见配置页。' : '。'}`,
      en: `${input.parameters.map((parameter) => `${parameter.label}: ${parameter.detail}${parameter.unit ? `, unit ${parameter.unit}` : ''}`).join('; ')}${input.hiddenParameterCount > 0 ? '. Remaining parameters are on the configuration page.' : '.'}`
    };
  const outputs: Pair = input.outputs.length === 0
    ? { zh: '没有数据输出。', en: 'No data outputs.' }
    : { zh: `${input.outputs.join('；')}。`, en: `${input.outputs.join('; ')}.` };
  const failure: Pair = input.usage
    ? { zh: `${input.usage.inputs.zh} 静态检查会定位越界参数和未连接的必需输入。`, en: `${input.usage.inputs.en} The static check locates out-of-range parameters and missing required inputs.` }
    : {
      zh: '参数超出范围、必需输入未连接，或上游端口类型不兼容时，静态检查会定位到具体参数或连线。运行失败以该节点报告中的错误为准。',
      en: 'Out-of-range parameters, missing required inputs, or incompatible ports are located by the static check. Runtime failures use the error in the node report.'
    };
  const bitsZh: string[] = [];
  const bitsEn: string[] = [];
  if (input.multiOperator) {
    bitsZh.push('万能算子入口，单步处理请优先用对应的标准节点');
    bitsEn.push('multi-operator entry; prefer the matching standard node for a single step');
  }
  if (input.parallel) {
    bitsZh.push('允许并行');
    bitsEn.push('parallel execution is allowed');
  }
  if (input.deterministic === true) {
    bitsZh.push('同输入同参数时结果确定');
    bitsEn.push('same inputs and parameters produce a deterministic result');
  } else if (input.deterministic === false) {
    bitsZh.push('结果可能非确定');
    bitsEn.push('the result may be non-deterministic');
  }
  if (input.executionMode) {
    bitsZh.push(`执行模式 ${input.executionMode}`);
    bitsEn.push(`execution mode ${input.executionMode}`);
  }
  const performance: Pair = {
    zh: `${bitsZh.length ? `${bitsZh.join('，')}。` : ''}目录没有给出毫秒级耗时；图像尺寸、搜索范围和结构元素大小会主导耗时。`,
    en: `${bitsEn.length ? `${bitsEn.join('; ')}. ` : ''}No millisecond budget is declared; image size, search range and kernel size dominate runtime.`
  };
  const platform: Pair = input.platform
    ? {
      zh: `${input.platform.summary}${input.platform.windows ? ` Windows：${input.platform.windows}` : ''}${input.platform.linux ? ` Linux：${input.platform.linux}` : ''}`,
      en: `${input.platform.summary}${input.platform.windows ? ` Windows: ${input.platform.windows}` : ''}${input.platform.linux ? ` Linux: ${input.platform.linux}` : ''}`
    }
    : { zh: '目录未声明 Windows 与 Linux 的结果差异。', en: 'No Windows/Linux result variance is declared for this node.' };
  const example: Pair = input.usage
    ? {
      zh: `常见接法：${input.usage.pairs.join(' → ') || '按端口类型连接'}。${input.usage.next.zh}${input.presets.length ? ` 可套用参数模板：${input.presets.map((preset) => preset.label).join('、')}。` : ''}`,
      en: `Typical chain: ${input.usage.pairs.join(' → ') || 'connect by port type'}. ${input.usage.next.en}${input.presets.length ? ` Parameter templates: ${input.presets.map((preset) => preset.label).join(', ')}.` : ''}`
    }
    : input.presets.length
      ? {
        zh: `可套用参数模板：${input.presets.map((preset) => `${preset.label}（${preset.description}）`).join('；')}。`,
        en: `Parameter templates: ${input.presets.map((preset) => `${preset.label} (${preset.description})`).join('; ')}.`
      }
      : {
        zh: '添加到画布后按端口类型连接上游，再打开配置核对参数。',
        en: 'Add it, connect an upstream port of a compatible type, then check parameters in the configuration dialog.'
      };
  const section = (key: string, titleZh: string, titleEn: string, body: Pair): GuideSectionCopy => ({
    key, titleZh, titleEn, bodyZh: body.zh, bodyEn: body.en
  });
  return [
    section('scenario', '适用场景', 'Where it fits', scenario),
    section('inputs', '输入要求', 'Inputs', inputs),
    section('parameters', '参数说明', 'Parameters', parameters),
    section('outputs', '输出解释', 'Outputs', outputs),
    section('failure', '失败原因', 'Why it fails', failure),
    section('performance', '性能参考', 'Performance', performance),
    section('platform', '平台限制', 'Platform limits', platform),
    section('example', '示例配方', 'Example recipe', example)
  ];
}

export function migrationHeading(schemaVersion: number, minRuntime: string, backend: string, lang: 'zh' | 'en'): string {
  return lang === 'en'
    ? `Contract v${schemaVersion} · min runtime ${minRuntime} · backend ${backend}`
    : `契约 v${schemaVersion} · 最低运行时 ${minRuntime} · 后端 ${backend}`;
}

export function migrationDefaultLine(parameter: string, from: string, to: string, reason: string | undefined, lang: 'zh' | 'en'): string {
  return lang === 'en'
    ? `${parameter}: ${from} → ${to}${reason ? `. ${reason}` : ''}`
    : `参数 ${parameter}：${from} → ${to}${reason ? `。${reason}` : ''}`;
}

export function migrationUnitLine(target: string, fromUnit: string, toUnit: string, note: string | undefined, lang: 'zh' | 'en'): string {
  return lang === 'en'
    ? `Unit ${target}: ${fromUnit} → ${toUnit}${note ? `. ${note}` : ''}`
    : `单位 ${target}：${fromUnit} → ${toUnit}${note ? `。${note}` : ''}`;
}

export function migrationFrameLine(scope: string, fromFrame: string, toFrame: string, lang: 'zh' | 'en'): string {
  return lang === 'en' ? `Frame ${scope}: ${fromFrame} → ${toFrame}` : `坐标系 ${scope}：${fromFrame} → ${toFrame}`;
}

export function emptyValue(lang: 'zh' | 'en'): string {
  return lang === 'en' ? '(empty)' : '（空）';
}
