/**
 * 拼音首字母搜索（2026-12-01）。
 *
 * 中文用户习惯用首字母找节点（例如 `xzpp` → 形状匹配）。这里只做首字母索引，
 * 不引入运行时拼音依赖：汉字→首字母表由 ../pinyinInitials.ts 在构建前生成。
 * ASCII 字母/数字原样保留，标点与空格跳过。
 */
import { PINYIN_INITIALS } from './pinyinInitials';

const CJK = /[\u4e00-\u9fff]/;
const ASCII_ALNUM = /[a-z0-9]/i;

function initialOf(char: string): string {
  if (CJK.test(char)) return PINYIN_INITIALS[char] ?? '';
  return ASCII_ALNUM.test(char) ? char.toLowerCase() : '';
}

/** 整段文本的首字母串；用于打分与包含匹配。 */
export function pinyinInitials(text: string): string {
  let result = '';
  for (const char of text) result += initialOf(char);
  return result;
}

/** 查询命中时返回原文中的字符区间（用于高亮）；未命中返回 undefined。 */
export function pinyinMatchRange(text: string, query: string): { start: number; end: number } | undefined {
  const keyword = query.trim().toLowerCase();
  if (!keyword || !/^[a-z0-9]+$/.test(keyword)) return undefined;
  const letters: string[] = [];
  const indexes: number[] = [];
  let index = 0;
  for (const char of text) {
    const initial = initialOf(char);
    if (initial) {
      letters.push(initial);
      indexes.push(index);
    }
    index += char.length;
  }
  const at = letters.join('').indexOf(keyword);
  if (at < 0) return undefined;
  return { start: indexes[at], end: indexes[at + keyword.length - 1] + 1 };
}
