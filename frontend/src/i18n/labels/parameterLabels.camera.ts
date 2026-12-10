// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const parameterLabelsCamera: Record<string, string> = {
  'camera.syncCapture.frameTimeoutMs': '帧等待超时',
  'camera.syncCapture.groupId': '同步组',
  'camera.syncCapture.leadTimeMs': '定时触发提前量',
  'camera.syncCapture.maxSkewUs': '最大同步偏差（µs，0 为关闭）',
  'camera.syncCapture.minCameraCount': '最少相机数',
  'camera.syncCapture.requireWithinTolerance': '要求同步偏差在容差内',
  'camera.syncCapture.scheduled': '定时触发',
  "camera.syncCapture.requireGroupedTrigger": "要求 Grouped 触发",
  "camera.syncCapture.captureAttempts": "高级参数：Capture Attempts",
};
