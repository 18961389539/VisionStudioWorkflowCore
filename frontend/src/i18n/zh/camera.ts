// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
 'camera.syncCapture': '同步采集',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'camera.syncCapture': '向同步组发送一次触发命令，收集每台成员相机的新图像，并输出包含实测时差的帧组。',
};

export const parameterDescriptions: Record<string, string> = {
  'camera.syncCapture.requireWithinTolerance': '若同步偏斜超出容差则节点失败。',
  'camera.syncCapture.minCameraCount': '最少相机数；部分采集低于该值则失败。',
  'camera.syncCapture.scheduled': '支持时使用定时触发采集。',
  'camera.syncCapture.leadTimeMs': '定时采集提前量（毫秒）；仅在开启“定时触发”时显示并生效，关闭时忽略。',
  'camera.syncCapture.frameTimeoutMs': '触发后等待全组帧的超时（毫秒）。',
  'camera.syncCapture.failOnEmptyGroup': '同步组返回 0 帧时失败。',
  'camera.syncCapture.maxSkewUs': '实测触发时偏超过该微秒数时失败；0 关闭。',
  'camera.syncCapture.maxSkewMs': '相机间时间戳偏斜超过该毫秒数时失败；0 关闭。',
  'camera.syncCapture.groupId': '非空同步组 ID（最多 128 字符）。',
  "camera.syncCapture.requireGroupedTrigger": "执行器读取该参数，用于调优与追溯。原文：Require every member to expose the same non-null triggerId when any member provides one; inconsistent groups are recaptured.",
  "camera.syncCapture.captureAttempts": "执行器读取该参数，用于调优与追溯。原文：Maximum attempts when duplicate frame storage or triggerId grouping is inconsistent.",
};

export const statusNames: Record<string, string> = {
};
