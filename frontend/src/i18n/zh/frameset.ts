// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
 'frameset.image': '帧组图像',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'frameset.image': '从同步帧组中选取一台相机的图像，不复制底层图像数据。',
};

export const parameterDescriptions: Record<string, string> = {
  'frameset.image.required': '帧集缺少请求的相机 id 时失败。',
  'frameset.image.fallbackIndex': 'id 查找失败时的可选回退相机索引；-1 关闭。',
  'frameset.image.cameraId': '必须匹配 FrameSet 中的相机键；缺失相机或空图像会失败。',
};

export const statusNames: Record<string, string> = {
};
