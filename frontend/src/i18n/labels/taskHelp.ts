/**
 * 常用任务帮助（2026-12-10）：回答"这件事怎么做"，作为快捷键说明之前的入口。
 * 放在 i18n/labels 下，与界面文案一起维护。
 */
import type { Bilingual } from './nodeUsage';

export type TaskHelpRow = { task: Bilingual; steps: Bilingual };

export const TASK_HELP_ROWS: TaskHelpRow[] = [
  {
    task: { zh: '做一次检测（无需硬件）', en: 'Run an inspection (no hardware)' },
    steps: {
      zh: '上手卡点「体验一次检测」→ 运行示例 → 读斑点数量 → 改阈值 → 修复断线',
      en: 'Onboarding → Try an inspection → Run → read blob count → change threshold → repair a broken line',
    },
  },
  {
    task: { zh: '接相机并取图', en: 'Connect a camera and acquire' },
    steps: {
      zh: '设备 → 相机注册 → 检查连通 → 在流程里接「采集图像」；注册不等于已连通',
      en: 'Devices → register camera → check connection → add Acquire; registered is not connected',
    },
  },
  {
    task: { zh: '接 PLC 或机器人', en: 'Connect a PLC or robot' },
    steps: {
      zh: '设备 → 注册 PLC/机器人 → 核对地址与握手标签 → 先用仿真设备验证',
      en: 'Devices → register PLC/robot → verify addresses and handshake tags → test with simulation',
    },
  },
  {
    task: { zh: '验证一个配方版本', en: 'Validate a recipe version' },
    steps: {
      zh: '校验流程 → 数据集验证 → 查看误判/失败样本 → 关联候选版本',
      en: 'Validate → dataset validation → inspect misses/failures → link the candidate version',
    },
  },
  {
    task: { zh: '发布到工位', en: 'Publish to a station' },
    steps: {
      zh: '配方管理 → 发布核对 → 看准备度清单 → 发布 → 到工位核验实际版本',
      en: 'Recipes → publication review → readiness list → publish → verify the actual version at the station',
    },
  },
  {
    task: { zh: '排查一次异常', en: 'Troubleshoot an alarm' },
    steps: {
      zh: '操作员工作台看告警 → 先确认再处置 → 确认不等于恢复 → 需要时呼叫工程师',
      en: 'Operator screen → inspect alarm → acknowledge then handle → ack is not recovery → call an engineer if needed',
    },
  },
];
