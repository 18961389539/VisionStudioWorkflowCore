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
  'frameset.image': '从同步帧组中选取一台相机的图像，不复制底层图像数据。连接 cameraId 输入端口可覆盖相机 ID，便于循环遍历帧组；选取失败时会列出帧组已有的相机 ID。timestampSource 输出 device 或 host，用于区分设备时钟与主机时钟；追溯摘要记录所选帧相对帧组基准（最早帧时间）的偏移 frameOffsetUs（微秒）。',
};

export const parameterDescriptions: Record<string, string> = {
  'frameset.image.cameraId': '未连接 cameraId 输入端口时使用；必须匹配帧组中的相机键，缺失相机或空图像会失败并列出可用相机 ID。',
};

export const statusNames: Record<string, string> = {
};
