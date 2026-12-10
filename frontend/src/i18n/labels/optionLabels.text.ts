// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsText: Record<string, Record<string, Record<string, string>>> = {
  'text.validate': {
    'emptyInputPolicy': {
      'allow': '允许（按原样校验）',
      'fail': '空输入报错',
      'nomatch': '空输入判不合格',
    },
    'mode': {
      'contains': '包含文本',
      'endsWith': '以后缀结尾',
      'equals': '完全相等',
      'regex': '正则表达式',
      'startsWith': '以前缀开头',
    },
  },
};
