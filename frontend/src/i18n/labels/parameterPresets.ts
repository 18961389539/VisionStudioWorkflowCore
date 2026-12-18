import type { NodeCatalogItem, ParameterPreset } from '../../domain/types';
import type { Lang } from '../lang';

/** 目录快照上的场景预设。没有预设的节点省略该字段。 */
export function readParameterPresets(item: NodeCatalogItem): ParameterPreset[] {
  const presets = (item as NodeCatalogItem & { parameterPresets?: ParameterPreset[] | null }).parameterPresets;
  return presets ?? [];
}

type PresetCopy = { label: string; description: string };

const zh: Record<string, PresetCopy> = {
  'match.shape.speed': {
    label: '高速',
    description: '手调：金字塔 5 层、训练角步长 4°、最低分 0.7、贪心 0.9、关闭局部形变。层数变粗可能漏掉小特征。套用后需要重新训练。'
  },
  'match.shape.balanced': {
    label: '均衡',
    description: '手调起点：金字塔自动、角步长 1°、最低分 0.6、贪心 0.8。若层数或步长相对当前模型有变化，需要重新训练。'
  },
  'match.shape.accuracy': {
    label: '高精度',
    description: '手调：金字塔 2 层、角步长 0.5°、最低分 0.5、贪心 0.2、允许 2 px 局部形变。更慢，套用后需要重新训练。'
  },
  'match.shape.weak-contrast': {
    label: '弱对比度',
    description: '手调：特征对比度 2、杂波对比度 2、最低分 0.45、金字塔 2 层、贪心 0.4，并关闭运行时对比度门。套用后需要重新训练。'
  },
  'match.template.speed': {
    label: '高速',
    description: '手调：金字塔 5 层、搜索角步长 10°、最低分 0.7。下次运行会重建 NCC 模型。角度窗和尺度窗保持不变。'
  },
  'match.template.balanced': {
    label: '均衡',
    description: '手调起点：金字塔自动、角步长 5°、最低分 0.5。下次运行会重建 NCC 模型。'
  },
  'match.template.accuracy': {
    label: '高精度',
    description: '手调：金字塔 2 层、角步长 1°、最低分 0.4。更慢。下次运行会重建 NCC 模型。'
  },
  'match.template.weak-contrast': {
    label: '弱对比度',
    description: '手调：金字塔 2 层、角步长 2°、最低分 0.35。极性与角度窗保持不变。'
  },
  'inference.detection.speed': {
    label: '高速',
    description: '置信度 0.5、NMS 0.5、最多 20 个框、贪心 NMS。模型路径和输入尺寸不变。'
  },
  'inference.detection.balanced': {
    label: '均衡',
    description: '起点：置信度 0.25、NMS 0.45、100 个框、贪心 NMS。'
  },
  'inference.detection.recall': {
    label: '少漏检',
    description: '置信度 0.1、NMS 0.6、最多 300 个框。误报会变多，需要复核。'
  },
  'inference.detection.crowded': {
    label: '密集目标',
    description: '置信度 0.3、DIoU NMS 0.3、最多 200 个框，用来分开挨在一起的目标。'
  },
  'inference.classification.speed': {
    label: '高速',
    description: '单视图、只看第 1 名、置信度不低于 0.7。视图分歧门关闭。'
  },
  'inference.classification.balanced': {
    label: '均衡',
    description: '单视图、前 5 名、不设置信度下限。'
  },
  'inference.classification.accuracy': {
    label: '高精度',
    description: '五裁剪概率平均、前 5 名、置信度下限 0.35，视图分歧超过 0.2 则拒绝。会慢数倍。'
  },
  'inference.anomaly.strict': {
    label: '严苛',
    description: '图像阈值 0.7，再加 0.05 裕量，热区至少占 1%。使用手动阈值，不用逐帧大津。'
  },
  'inference.anomaly.balanced': {
    label: '均衡',
    description: '起点：阈值 0.5，无裕量、无面积门，手动阈值。'
  },
  'inference.anomaly.sensitive': {
    label: '灵敏',
    description: '阈值 0.3，无裕量、无面积门。报警会变多，需要复核。'
  },
  'inference.segmentation.strict': {
    label: '严苛',
    description: 'logits 布局：二值阈值 0.7，低置信标记 0.65。类别图布局会忽略二值阈值。'
  },
  'inference.segmentation.balanced': {
    label: '均衡',
    description: 'logits 布局：二值阈值 0.5，低置信标记 0.5。'
  },
  'inference.segmentation.sensitive': {
    label: '灵敏',
    description: 'logits 布局：二值阈值 0.35，低置信标记 0.35，弱类别得以保留。'
  },
  'inference.obb.speed': {
    label: '高速',
    description: '置信度 0.45、旋转 IoU 0.5、最多 20 个框。模型路径和输入尺寸不变。'
  },
  'inference.obb.balanced': {
    label: '均衡',
    description: '起点：置信度 0.25、旋转 IoU 0.45、100 个框。'
  },
  'inference.obb.recall': {
    label: '少漏检',
    description: '置信度 0.1、旋转 IoU 0.6、最多 200 个框。'
  },
  'inference.pose.speed': {
    label: '高速',
    description: '置信度 0.45、NMS 0.5、关键点从 0.6 起绘制、最多 10 人。'
  },
  'inference.pose.balanced': {
    label: '均衡',
    description: '起点：置信度 0.25、NMS 0.45、关键点 0.5、100 人。'
  },
  'inference.pose.accuracy': {
    label: '高精度',
    description: '保留弱姿态和关节：置信度 0.15、NMS 0.4、关键点 0.35、最多 50 人。'
  },
  'inference.instanceSegmentation.speed': {
    label: '高速',
    description: '置信度 0.45、NMS 0.5、掩膜阈值 0.6、最多 20 个实例。'
  },
  'inference.instanceSegmentation.balanced': {
    label: '均衡',
    description: '起点：置信度 0.25、NMS 0.45、掩膜阈值 0.5、100 个实例。'
  },
  'inference.instanceSegmentation.recall': {
    label: '少漏检',
    description: '保留弱实例和残缺掩膜：置信度 0.1、NMS 0.55、掩膜阈值 0.35、最多 200 个实例。'
  },
  'measure.caliper.normal': {
    label: '普通边缘',
    description: '阈值 12、投影 5 px、sigma 1、整像素、关闭歧义门。'
  },
  'measure.caliper.weak-contrast': {
    label: '弱对比度边缘',
    description: '阈值 6、投影 9 px、sigma 1.4、亚像素。歧义门关闭，避免把真实弱边缘拒掉。'
  },
  'measure.caliper.noisy': {
    label: '强噪声',
    description: '阈值 22、投影 11 px、sigma 2.5、亚像素，次强边缘差距小于 6 个灰度则拒绝。'
  },
  'measure.caliper.subpixel': {
    label: '亚像素',
    description: '阈值 8、投影 5 px、sigma 0.6、抛物线细化、歧义裕量 2。'
  },
  'measure.caliperLine.normal': {
    label: '普通边缘',
    description: '对比度 12、投影 5 px、sigma 1、9 条卡尺、整像素。'
  },
  'measure.caliperLine.weak-contrast': {
    label: '弱对比度边缘',
    description: '对比度 5、投影 9 px、sigma 1.4、15 条卡尺、亚像素。'
  },
  'measure.caliperLine.noisy': {
    label: '强噪声',
    description: '对比度 22、投影 11 px、sigma 2.5、15 条卡尺、亚像素。'
  },
  'measure.caliperLine.subpixel': {
    label: '亚像素',
    description: '对比度 8、投影 5 px、sigma 0.6、21 条卡尺、至少 5 个有效点、抛物线细化。'
  },
  'measure.caliperCircle.normal': {
    label: '普通边缘',
    description: '对比度 8、投影 3 px、sigma 1、径向半宽 8 px、按数量放 72 条卡尺。'
  },
  'measure.caliperCircle.weak-contrast': {
    label: '弱对比度边缘',
    description: '对比度 4、投影 7 px、sigma 1.2、径向半宽 16 px、96 条卡尺。边缘偏离名义圆时更容易碰到。'
  },
  'measure.caliperCircle.noisy': {
    label: '强噪声',
    description: '对比度 18、投影 11 px、sigma 2.4、径向半宽 10 px、72 条卡尺。'
  },
  'measure.caliperCircle.subpixel': {
    label: '亚像素',
    description: '对比度 8、投影 3 px、sigma 0.6、径向半宽 5 px、144 条卡尺。'
  },
  'measure.caliperWidth.normal': {
    label: '普通边缘',
    description: '阈值 12、投影 5 px。极性和名义宽度保持不变。'
  },
  'measure.caliperWidth.weak-contrast': {
    label: '弱对比度边缘',
    description: '阈值 6、投影 9 px。'
  },
  'measure.caliperWidth.noisy': {
    label: '强噪声',
    description: '阈值 20、投影 11 px。'
  },
  'measure.caliperArray.normal': {
    label: '普通边缘',
    description: '阈值 12、投影 5 px、9 个工位，至少一半有效。'
  },
  'measure.caliperArray.weak-contrast': {
    label: '弱对比度边缘',
    description: '阈值 6、投影 9 px、15 个工位，40% 有效即可。'
  },
  'measure.caliperArray.noisy': {
    label: '强噪声',
    description: '阈值 20、投影 11 px、15 个工位，要求 70% 有效才算测到。'
  }
};

export function parameterPresetText(
  nodeType: string,
  preset: { id: string; label: string; description: string },
  lang: Lang
): PresetCopy {
  if (lang === 'en') return { label: preset.label, description: preset.description };
  return zh[`${nodeType}.${preset.id}`] ?? { label: preset.label, description: preset.description };
}
