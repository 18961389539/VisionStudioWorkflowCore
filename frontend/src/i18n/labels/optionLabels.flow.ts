// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsFlow: Record<string, Record<string, Record<string, string>>> = {
  'flow.delay': {
    'precision': {
      'hires': '高精度自旋',
      'standard': '标准',
    },
  },
  'flow.if': {
    'mode': {
      'boolean': '布尔条件',
      'range': '区间内',
      'threshold': '阈值比较',
    },
    'operator': {
      '!=': '不等于 (!=)',
      '<': '小于 (<)',
      '<=': '小于等于 (<=)',
      '==': '等于 (==)',
      '>': '大于 (>)',
      '>=': '大于等于 (>=)',
    },
  },
  'flow.log': {
    'level': {
      'debug': '调试',
      'error': '错误',
      'info': '信息',
      'warning': '警告',
    },
  },
  'flow.merge': {
    'policy': {
      'all': '全部就绪',
      'any': '任一就绪',
    },
  },
  "flow.try": {
    "failurePolicy": {
      "rethrow": "终止流程",
      "route": "转入错误分支",
    },
    "rethrowPolicy": {
      "never": "从不",
      "unhandled": "仅未处理异常",
    },
    "backoff": {
      "fixed": "选项：Fixed delay",
      "exponential": "选项：Exponential",
    },
  },
  "flow.join": {
    "mergePolicy": {
      "anyNg": "选项：Any NG (default)",
      "allPass": "选项：All Pass",
      "anyPass": "选项：Any Pass",
      "quorum": "选项：Quorum",
    },
  },
};
