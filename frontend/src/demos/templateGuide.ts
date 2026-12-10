/**
 * 模板学习元数据（2026-12-10）。
 *
 * 模板库此前只有一句话描述，用户无法在打开前判断"适不适合我、需要什么、做完得到什么"。
 * 这里把难度、耗时、角色、硬件/数据前置、预期结果和下一步放在模板旁边；
 * 只先填写首批教学链用到的模板，其余走保守默认值，避免一次维护全部目录。
 *
 * 本文件位于 demos 目录：文案是模板资产的一部分，由模板作者维护，不参与界面裸中文统计。
 */

export type TemplateDifficulty = '演示' | '调试' | '工程' | '标定';

export type TemplateGuide = {
  /** 演示：只看结果；调试：要改参数；工程：接设备；标定：含标定前置。 */
  difficulty: TemplateDifficulty;
  estimatedMinutes: number;
  /** 适合的角色，用于减少专业角色误入。 */
  roles: string[];
  /** 硬件前置；无硬件模板必须能仿真跑通。 */
  hardware: string;
  /** true 表示不接设备即可运行。 */
  simulation: boolean;
  dataPrerequisites: string[];
  expectedResult: string;
  successCriteria: string;
  /** 跑通后可以继续做什么。 */
  nextActions: string[];
};

const DEFAULT_GUIDE: TemplateGuide = {
  difficulty: '工程',
  estimatedMinutes: 30,
  roles: ['流程工程师'],
  hardware: '按模板节点依赖准备设备或仿真源',
  simulation: false,
  dataPrerequisites: ['可用的输入图像或设备连接'],
  expectedResult: '流程可校验并得到节点输出',
  successCriteria: '校验通过，运行结果与预期一致',
  nextActions: ['校验流程', '用数据集验证', '发布配方'],
};

const GUIDES: Record<string, TemplateGuide> = {
  linear: {
    difficulty: '演示',
    estimatedMinutes: 15,
    roles: ['流程工程师', '新用户'],
    hardware: '无需硬件：内置合成图节点',
    simulation: true,
    dataPrerequisites: ['无'],
    expectedResult: '原图、二值图和斑点数量；阈值改为 255 后斑点数量变为 0',
    successCriteria: '能读出斑点数量，并解释"运行成功但未找到斑点"',
    nextActions: ['改一个阈值再运行', '修复一次断线', '换成相机取图'],
  },
  defects: {
    difficulty: '调试',
    estimatedMinutes: 30,
    roles: ['流程工程师', '视觉工程师'],
    hardware: '无需硬件：内置参考图与差分示例',
    simulation: true,
    dataPrerequisites: ['无需外部数据；正式使用需正常/异常样本'],
    expectedResult: '参考图差分后得到缺陷数量与区域，并给出 OK/NG',
    successCriteria: '能解释默认为何判 NG，并修改参数验证 OK',
    nextActions: ['建立带标签数据集', '批量验证', '关联配方版本'],
  },
};

export function templateGuide(key: string): TemplateGuide {
  return GUIDES[key] ?? DEFAULT_GUIDE;
}

export function hasCuratedGuide(key: string): boolean {
  return Boolean(GUIDES[key]);
}
