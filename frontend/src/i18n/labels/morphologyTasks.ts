/**
 * 形态学的任务入口与搜索词映射（2026-12-17）。
 * 放在 i18n/labels 下：属于工具引导文案，与 UI 词表一起维护。
 */
import { morphologyPresetForOperation, type MorphologyOperation } from '../../domain/morphology';
import type { Bilingual } from './nodeUsage';

export type MorphologyTaskPreset = {
  operation: MorphologyOperation;
  label: Bilingual;
  hint: Bilingual;
};

export const MORPHOLOGY_TASK_PRESETS: MorphologyTaskPreset[] = [
  {
    operation: 'open',
    label: { zh: '去亮点 / 去毛刺', en: 'Remove bright specks / burrs' },
    hint: { zh: '开运算：先腐蚀后膨胀，抹掉比结构元素细的亮线、亮点和毛刺。', en: 'Open: erode then dilate; removes bright specks, thin lines and burrs smaller than the kernel.' }
  },
  {
    operation: 'close',
    label: { zh: '补窄缝 / 连接窄缺口', en: 'Bridge narrow gaps' },
    hint: { zh: '闭运算：先膨胀后腐蚀，连接比结构元素窄的缝隙和断口。', en: 'Close: dilate then erode; bridges gaps and breaks narrower than the kernel.' }
  },
  {
    operation: 'whiteTopHat',
    label: { zh: '提取细小亮缺陷', en: 'Extract small bright defects' },
    hint: { zh: '白顶帽：原图减去开运算，只保留比结构元素小的亮特征（需 8 位输入）。', en: 'White top-hat: original minus opening; keeps bright features smaller than the kernel (8-bit input).' }
  },
  {
    operation: 'blackBottomHat',
    label: { zh: '提取细小暗缺陷', en: 'Extract small dark defects' },
    hint: { zh: '黑底帽：闭运算减去原图，只保留比结构元素小的暗特征（需 8 位输入）。', en: 'Black bottom-hat: closing minus original; keeps dark features smaller than the kernel (8-bit input).' }
  },
  {
    operation: 'gradient',
    label: { zh: '提取边缘 / 轮廓', en: 'Extract edges / outlines' },
    hint: { zh: '形态学梯度：膨胀减腐蚀得到局部灰度极差（需 8 位输入）。', en: 'Morphological gradient: dilation minus erosion gives the local gray range (8-bit input).' }
  }
];

export const MORPHOLOGY_FILL_HOLES_HINT: Bilingual = {
  zh: '只填封闭小孔、不想连接相邻工件？请用「区域填孔（region.fillHoles）」，不要靠不断加大闭运算的核。',
  en: 'Only need to fill enclosed small holes without joining nearby parts? Use region.fillHoles instead of growing the close kernel.'
};

export const MORPHOLOGY_LEGEND: { removed: Bilingual; added: Bilingual; kept: Bilingual } = {
  removed: { zh: '红色 = 被去掉', en: 'Red = removed' },
  added: { zh: '绿色 = 新增连接', en: 'Green = added / connected' },
  kept: { zh: '浅色 = 保留前景', en: 'Light = kept foreground' }
};

const QUERY_OPERATIONS: Array<{ operation: MorphologyOperation; keywords: string[] }> = [
  { operation: 'blackBottomHat', keywords: ['提取细小暗缺陷', '细小暗缺陷', '暗缺陷', '暗瑕疵', '黑底帽', 'blackbottomhat', 'black bottom hat', 'bottom hat'] },
  { operation: 'whiteTopHat', keywords: ['提取细小亮缺陷', '细小亮缺陷', '亮缺陷', '亮瑕疵', '白顶帽', 'whitetophat', 'white top hat', 'top hat'] },
  { operation: 'close', keywords: ['补窄缝', '填窄缝', '补缝', '窄缝', '连接窄缝', '连接缺口', '闭运算', 'closing', 'close'] },
  { operation: 'open', keywords: ['去亮点', '去亮斑', '去毛刺', '去除亮点', '去小亮点', '去除小亮点', '去噪点', '开运算', 'opening', 'open'] }
];

/** 搜索任务词时返回对应形态学运算预设；无匹配时返回 undefined。 */
export function morphologySearchPreset(query: string): Record<string, unknown> | undefined {
  const keyword = query.trim().toLowerCase();
  if (!keyword) return undefined;
  const match = QUERY_OPERATIONS.find((entry) =>
    entry.keywords.some((word) => keyword.includes(word) || word.includes(keyword)));
  return match ? morphologyPresetForOperation(match.operation) : undefined;
}
