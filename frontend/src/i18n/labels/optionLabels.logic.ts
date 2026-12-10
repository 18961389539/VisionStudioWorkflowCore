// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsLogic: Record<string, Record<string, Record<string, string>>> = {
  'logic.boolean': {
    'op': {
      'and': '与 (AND)',
      'not': '非（仅 A）',
      'or': '或 (OR)',
      'xor': '异或 (XOR)',
    },
  },
};
