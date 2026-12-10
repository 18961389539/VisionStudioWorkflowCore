// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
 'logic.boolean': '布尔运算',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  "logic.boolean": "严格校验 and/or/xor/not；not 只使用 a，未知运算直接失败而不是退回 AND。op=not 且 invertResult=true 时简化为 identity(a)，保留结果并输出规范化 operationApplied、warningCount=1 和简化告警。结果可接 flow.result / flow.if 做最终 OK/NG 处置，并提供 JSON 诊断。",
};

export const parameterDescriptions: Record<string, string> = {
  "logic.boolean.op": "严格限定 and/or/xor/not；not 只使用输入 a，未知运算直接失败。",
  "logic.boolean.invertResult": "true 时在 op 之后取反。op=not 时构成双重取反，结果保持不变，operationApplied 规范化为 identity(a)，并产生一条简化告警。",
  'logic.boolean.strictMissingB': '为真时二元运算在 b 未连接时失败。',
};

export const statusNames: Record<string, string> = {
};
