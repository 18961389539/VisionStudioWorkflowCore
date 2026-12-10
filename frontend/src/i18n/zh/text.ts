// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'text.validate': '文本校验',
 'text.match': '文本匹配',
 'text.regex': '正则校验',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'text.validate': '可选普通文本比较或正则校验。接入的文本与期望文本优先于备用参数；正则模式可输出匹配文本和捕获分组 JSON，并带超时限制。',
  'text.match': '校验 OCR 或条码字符串，支持相等、包含、前缀和后缀。文本与期望值接线优先于参数，支持首尾空白处理和不依赖系统语言的大小写比较。默认任一文本为空即不通过。',
  'text.regex': '用 .NET 正则校验字符串，默认要求完整匹配，输出匹配文本及命名或编号分组 JSON。不匹配返回不通过；表达式错误或超过配置时间则节点失败。默认不接受空输入。',
};

export const parameterDescriptions: Record<string, string> = {
  'text.regex.pattern': '例如 LOT-(?<date>[0-9]{8})-(?<batch>[A-Z][0-9]{2})。默认完整匹配；\u005cd 在 .NET 中可匹配 Unicode 数字，只接受 ASCII 数字时使用 [0-9]。',
  'text.regex.fullMatch': '为 true 时模式须匹配整段（可先 trim）。',
  'text.regex.ignoreCase': '文化不变大小写折叠。',
  'text.regex.trim': '匹配前去掉首尾空白。',
  'text.regex.allowEmpty': '为 false 时空输入直接失败。',
  'text.regex.minMatchedLength': '匹配文本至少该字符数才判 pass；0 关闭。',
  'text.match.text': '未连接 text 输入时的回退实际文本。',
  'text.match.expected': '未连接 expected 输入时的回退期望文本。',
  'text.match.mode': '比较模式：equals/contains/startsWith/endsWith。',
  'text.match.ignoreCase': '文化不变大小写不敏感比较。',
  'text.match.trim': '比较前去掉两端空白。',
  'text.match.allowEmpty': '为 false 时空文本直接失败。',
  'text.regex.matchMode': '返回首个匹配或最多 maxMatches 个匹配。',
  'text.regex.emptyInputPolicy': '输入文本为空时的行为。',
  'text.regex.multiline': '启用 Multiline（^/$ 匹配行首尾）。',
  'text.regex.singleline': '启用 Singleline（点号匹配换行）。',
  'text.match.timeoutMs': '正则/通配匹配预算毫秒。',
  'text.match.captureGroups': '为真时输出正则捕获组 JSON。',
  'text.regex.timeoutMs': '正则搜索与匹配数量统计的共享时间预算（毫秒）；每次搜索受 .NET 超时限制，两次搜索之间检查累计耗时与流程取消。',
  'text.regex.maxMatches': '输出匹配数上限。',
  'text.validate.text': '文本输入未连接时使用的实际文本回退。',
  'text.validate.expected': '等值/包含模式的期望文本。',
  'text.validate.mode': '文本比较方式；正则模式改用正则表达式、全串匹配与超时设置，不再使用期望文本。',
  'text.validate.pattern': 'mode=regex 时使用的正则表达式。',
  'text.validate.fullMatch': '要求正则匹配整个字符串。',
  'text.validate.ignoreCase': '为真时忽略大小写进行比较。',
  'text.validate.singleline': '启用 Singleline 模式，让「.」也匹配换行。',
  'text.validate.minMatchedLength': '仅当匹配文本长度不小于该值才通过对齐；0 关闭。',
  'text.validate.emptyInputPolicy': '正则模式下的空输入处理：允许按原样校验、直接报错，或判定为不匹配。',
  'text.validate.countMatches': '额外遍历全部匹配以给出精确 matchCount；回溯型正则会因此更容易触发超时。',
  'text.validate.trim': '比较前去除首尾空白。',
  'text.validate.allowEmpty': '为真时允许空实际文本通过。',
  'text.validate.timeoutMs': '操作超时（毫秒）。',
};

export const statusNames: Record<string, string> = {
};
