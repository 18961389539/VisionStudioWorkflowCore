/**
 * 高频参数的就地解释（2026-12-10）：典型值、影响、失败后果。
 *
 * 只维护少量最容易调错的参数；默认值、单位、范围仍以节点目录为准，不在这里复制常量。
 * 放在 i18n/labels 下：属于本地化教学内容，随节点说明一起维护。
 */
import type { Bilingual } from './nodeUsage';

export type ParameterHelp = {
  typical: Bilingual;
  impact: Bilingual;
  failure: Bilingual;
};

const HELP: Record<string, ParameterHelp> = {
  'image.threshold:threshold': {
    typical: { zh: '128（明暗适中的目标）', en: '128 (moderately lit target)' },
    impact: { zh: '越高保留的前景越少；越低越容易把背景算成目标。', en: 'Higher keeps less foreground; lower may include background as target.' },
    failure: { zh: '设到 255 时前景可能为空，斑点数量变为 0，但流程仍显示运行成功。', en: 'At 255 the foreground can be empty and blob count becomes 0 even though the run succeeds.' },
  },
  'image.threshold:invert': {
    typical: { zh: '暗目标在上时开启', en: 'Enable when the target is darker than the background' },
    impact: { zh: '反转前景/背景；目标与背景亮度关系改变时必须同步调整。', en: 'Swaps foreground/background; adjust whenever target/background brightness changes.' },
    failure: { zh: '反相后若仍按原阈值，可能只留下背景。', en: 'With inversion, the old threshold may keep only the background.' },
  },
  'image.filter:kernelSize': {
    typical: { zh: '5（轻度降噪）', en: '5 (light denoising)' },
    impact: { zh: '核越大越平滑，但边缘和细小缺陷也会被抹掉。', en: 'Larger kernels smooth more but can erase edges and small defects.' },
    failure: { zh: '过大时目标消失或测量值偏小。', en: 'Too large can remove the target or shrink measurements.' },
  },
  'measure.blobs:minArea': {
    typical: { zh: '按最小真实目标面积设置，如 100–1000 px²', en: 'Set from the smallest real target, e.g. 100–1000 px²' },
    impact: { zh: '过滤小噪点；越大保留的目标越少。', en: 'Filters small noise; larger values keep fewer targets.' },
    failure: { zh: '设置过大时真实目标被过滤，count 变为 0。', en: 'Too large filters real targets and count becomes 0.' },
  },
  'measure.blobs:mode': {
    typical: { zh: '计数用 all；只看最大目标用 largest', en: 'Use all for counting; largest for the dominant target' },
    impact: { zh: '决定输出全部检测还是单个最大/最小目标。', en: 'Chooses all detections or a single largest/smallest target.' },
    failure: { zh: '用 largest 时 count 只代表被选中的那一个，不是总数。', en: 'With largest, count represents the selected target, not the total.' },
  },
  'flow.if:threshold': {
    typical: { zh: '按工艺规格设置比较值', en: 'Set from the process specification' },
    impact: { zh: '决定走 true 还是 false 分支。', en: 'Chooses the true or false branch.' },
    failure: { zh: '阈值设在测量值附近时，产品波动会导致分支来回跳。', en: 'Near the measured value, normal variation makes the branch flip.' },
  },
  'value.range:min': {
    typical: { zh: '规格下限', en: 'Lower specification limit' },
    impact: { zh: '低于该值判为不合格。', en: 'Values below this are rejected.' },
    failure: { zh: '把下限设得过高会把合格品判成 NG。', en: 'Too high a minimum rejects good parts.' },
  },
  'value.range:max': {
    typical: { zh: '规格上限', en: 'Upper specification limit' },
    impact: { zh: '高于该值判为不合格。', en: 'Values above this are rejected.' },
    failure: { zh: '把上限设得过低会把合格品判成 NG。', en: 'Too low a maximum rejects good parts.' },
  },
  'device.writeTag:tagId': {
    typical: { zh: '使用设备注册时核对过的标签名', en: 'Use the tag name verified during device registration' },
    impact: { zh: '决定写入 PLC 的哪个地址；写错会影响现场。', en: 'Chooses the PLC address; a wrong tag affects the line.' },
    failure: { zh: '标签不存在或类型不匹配时写入失败，先查设备状态再重试。', en: 'Missing tag or type mismatch fails the write; check device state before retrying.' },
  },
  'match.shape:scoreThreshold': {
    typical: { zh: '0.7–0.9，按现场对比度调整', en: '0.7–0.9, adjusted to line contrast' },
    impact: { zh: '越高越严格，漏检增加；越低误检增加。', en: 'Higher is stricter (more misses); lower increases false matches.' },
    failure: { zh: '过低会把相似背景当成目标，导致测量对象错误。', en: 'Too low can match similar background and measure the wrong object.' },
  },
};

export function parameterHelp(nodeType: string, parameterName: string): ParameterHelp | undefined {
  return HELP[`${nodeType.toLowerCase()}:${parameterName}`];
}
