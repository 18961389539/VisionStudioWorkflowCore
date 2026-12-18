// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsValue: Record<string, Record<string, Record<string, string>>> = {
  'value.arithmetic': {
    'onNonFinite': {
      'fail': '失败',
      'zero': '零值限制',
    },
    'op': {
      'abs': '绝对值 (a)',
      'add': '加 (a + b)',
      'clamp': '钳位 (a)',
      'divide': '除 (a ÷ b)',
      'max': '较大值',
      'min': '较小值',
      'multiply': '乘 (a × b)',
      'pow': '幂 (a ^ b)',
      'sqrt': '平方根 (a)',
      'subtract': '减 (a − b)',
    },
  },
  "value.counter": {
    "durability": {
      "snapshot": "周期快照",
      "wal": "快照 + 写前日志（WAL）",
      "durable": "按事件持久化",
    },
    "scope": {
      "run": "单次运行（每轮重置）",
      "workflow": "工作流（跨 run 保留）",
    },
    "resetScope": {
      "streak": "选项：Streak only",
      "all": "选项：All statistics",
    },
  },
  "value.jsonBuild": {
    "mode": {
      "array": "数组（按端口顺序）",
      "object": "对象（键: 值）",
    },
    "emptyPolicy": {
      "compact": "选项：Compact",
      "preserveNull": "选项：Preserve null slots",
    },
  },
  "value.jsonParse": {
    "type": {
      "auto": "自动（保留 JSON 类型）",
      "boolean": "布尔值",
      "number": "数值",
      "text": "文本",
    },
    "source": {
      "auto": "选项：Auto",
      "document": "选项：Typed document port",
      "json": "选项：JSON text port",
      "parameter": "选项：JSON parameter",
    },
    "duplicatePropertyPolicy": {
      "fail": "选项：Fail",
      "first": "选项：Keep First",
      "last": "选项：Keep Last",
    },
  },
  'value.number': {
    'rounding': {
      'away': '远离零',
      'even': '取偶',
    },
  },
  "value.range": {
    "boundPolicy": {
      "exclusive": "不包含端点",
      "inclusive": "包含端点",
    },
    "boundOrderPolicy": {
      "fail": "边界逆序时失败",
      "swap": "显式交换边界并记录",
    },
  },
  "value.statistics": {
    "deviation": {
      "population": "总体（n）",
      "sample": "样本（n-1）",
    },
    "capabilityMethod": {
      "within": "选项：Within (Cp/Cpk)",
      "overall": "选项：Overall (Pp/Ppk)",
    },
    "passPolicy": {
      "allSamples": "选项：All samples in spec",
      "mean": "选项：Mean in spec",
      "cpkMin": "最小 Cpk/Ppk",
    },
  },
  "value.string": {
    "op": {
      "join": "按分隔符拼接",
      "length": "求长度",
      "lower": "转小写",
      "numbertostring": "数值转文本",
      "pad": "补齐",
      "replace": "替换",
      "substring": "截取子串",
      "template": "模板拼接（命名占位符）",
      "tonumber": "文本转数值",
      "trim": "去除空白",
      "upper": "转大写",
    },
    "padSide": {
      "left": "左侧",
      "right": "右侧",
    },
    "trimSide": {
      "both": "两端",
      "end": "仅结尾",
      "start": "仅开头",
    },
    "emptyPolicy": {
      "skip": "选项：Skip empty",
      "preserve": "选项：Preserve connected empty fields",
    },
  },
};
