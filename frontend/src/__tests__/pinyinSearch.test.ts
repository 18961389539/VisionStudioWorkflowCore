import { describe, expect, it } from 'vitest';
import { pinyinInitials, pinyinMatchRange } from '../domain/pinyinSearch';
import { searchTools } from '../editor/toolboxModel';
import type { NodeCatalogItem } from '../domain/types';

const items: NodeCatalogItem[] = [
  { type: 'match.shape', displayName: '形状匹配', category: 'Feature', pluginId: 'builtin', inputs: [], outputs: [], parameters: [] },
  { type: 'match.feature', displayName: '特征点匹配', category: 'Feature', pluginId: 'builtin', inputs: [], outputs: [], parameters: [] },
  { type: 'measure.caliper', displayName: '卡尺', category: 'Measure', pluginId: 'builtin', inputs: [], outputs: [], parameters: [] }
];

describe('拼音首字母搜索', () => {
  it('builds initials for Chinese names and keeps ASCII letters', () => {
    expect(pinyinInitials('形状匹配')).toBe('xzpp');
    expect(pinyinInitials('特征点匹配')).toBe('tzdpp');
    expect(pinyinInitials('2D 轮廓')).toBe('2dlk');
  });

  it('matches node names by full or partial initials', () => {
    expect(searchTools(items, 'xzpp')[0]?.type).toBe('match.shape');
    expect(searchTools(items, 'xz')[0]?.type).toBe('match.shape');
    expect(searchTools(items, 'tzdp')[0]?.type).toBe('match.feature');
  });

  it('returns the source character range for highlighting', () => {
    expect(pinyinMatchRange('形状匹配', 'xz')).toEqual({ start: 0, end: 2 });
    expect(pinyinMatchRange('形状匹配', 'pp')).toEqual({ start: 2, end: 4 });
    expect(pinyinMatchRange('形状匹配', '不存在')).toBeUndefined();
  });
});
