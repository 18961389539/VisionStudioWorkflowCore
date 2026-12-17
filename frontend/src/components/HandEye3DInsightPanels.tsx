import { Alert, Space, Tag, Typography } from 'antd';
import type { MotionCoverage } from './handEye3DMotion';
import { asHoldOut, coverageAxesText, formatAxis, parseRejectionHistory, type PoseCoverage, type TransformInfo } from './handEye3DResultModel';
import { useI18n } from '../i18n/provider';

export function MotionCoverageTags({ motion }: { motion: MotionCoverage }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return (
    <Space wrap size={[8, 8]}>
      <Typography.Text strong>{text('旋转轴方向覆盖', 'Rotation-axis direction coverage')}</Typography.Text>
      {motion.axisCount === 0 && <Tag>{text('暂无 ≥3° 的相对转动', 'No relative rotation ≥3° yet')}</Tag>}
      {motion.axes.map((cluster) => (
        <Tag key={`${formatAxis(cluster.axis)}|${cluster.count}`} color={motion.axisCount > 1 ? 'blue' : 'orange'}>
          {text(`轴 [${formatAxis(cluster.axis)}] · ${cluster.count} 组 · 最大 ${cluster.maxAngleDeg.toFixed(1)}° · 占比 ${Math.round(cluster.share * 100)}%`,
            `axis [${formatAxis(cluster.axis)}] · ${cluster.count} motion(s) · max ${cluster.maxAngleDeg.toFixed(1)}° · ${Math.round(cluster.share * 100)}%`)}
        </Tag>
      ))}
      {motion.singleAxis && <Tag color="red">{text('只绕同一轴转动', 'Single rotation axis only')}</Tag>}
      {motion.valid && <Tag color="green">{text(`轴间最大夹角 ${motion.maxSeparationDeg.toFixed(1)}°`, `Max inter-axis angle ${motion.maxSeparationDeg.toFixed(1)}°`)}</Tag>}
    </Space>
  );
}

export function RejectionDiagnosticsPanel({ result, unit, rejectedIndices, coverage }: {
  result?: Record<string, unknown>;
  unit: string;
  rejectedIndices: number[];
  coverage?: PoseCoverage;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  if (!result) return null;
  const history = parseRejectionHistory(result);
  const elapsedMs = typeof result.solverElapsedMs === 'number' && Number.isFinite(result.solverElapsedMs) ? result.solverElapsedMs : undefined;
  const solverCalls = typeof result.solverCalls === 'number' && Number.isFinite(result.solverCalls) ? result.solverCalls : undefined;
  const stopReason = typeof result.rejectionStopReason === 'string' ? result.rejectionStopReason : '';
  const stopReasonLabel = (() => {
    switch (stopReason) {
      case 'not-requested': return text('未启用鲁棒剔除（使用全部样本拟合）', 'Robust rejection not enabled (all samples used)');
      case 'disabled': return text('剔除已禁用（最大剔除次数为 0）', 'Rejection disabled (max rejections is 0)');
      case 'clean-fit': return text('残差已低于洁净阈值，无需继续剔除', 'Residual is already below the clean-fit threshold');
      case 'insufficient-rms-improvement': return text('继续剔除已无法显著降低平移 RMS', 'Another removal would not meaningfully reduce translation RMS');
      case 'max-rejections': return text('达到最大剔除次数上限', 'Reached the maximum rejection count');
      case 'minimum-samples': return text('剩余样本达到下限 6 组', 'Reached the 6-sample minimum');
      default: return stopReason || text('未返回剔除原因', 'No rejection reason returned');
    }
  })();
  const coverageAxes = coverage ? coverageAxesText(coverage) : [];
  return (
    <Alert type="info" showIcon
      title={text('求解诊断：耗时 · 剔除原因 · 剩余姿态覆盖', 'Solve diagnostics: timing · rejection reason · remaining pose coverage')}
      description={<Space orientation="vertical" size={4}>
        <span>{text(`求解耗时 ${elapsedMs !== undefined ? elapsedMs.toFixed(1) : '—'} ms${solverCalls !== undefined ? `（共 ${solverCalls} 次求解调用）` : ''}`,
          `Solve time ${elapsedMs !== undefined ? elapsedMs.toFixed(1) : '—'} ms${solverCalls !== undefined ? ` (${solverCalls} solver call(s))` : ''}`)}</span>
        <span>{rejectedIndices.length
          ? text(`剔除情况：已剔除 ${rejectedIndices.length} 组（#${rejectedIndices.join(', #')}）；停止原因：${stopReasonLabel}`, `Rejection: ${rejectedIndices.length} sample(s) removed (#${rejectedIndices.join(', #')}); stop reason: ${stopReasonLabel}`)
          : text(`剔除情况：未剔除任何样本；原因：${stopReasonLabel}`, `Rejection: no sample removed; reason: ${stopReasonLabel}`)}</span>
        {history.map((step) => (
          <span key={`${step.round}-${step.removedIndex}`}>{text(`第 ${step.round} 轮剔除 #${step.removedIndex}：平移 RMS ${step.previousRms.toFixed(4)} → ${step.newRms.toFixed(4)} ${unit}（降至 ${(step.improvementRatio * 100).toFixed(0)}%，剩余 ${step.remainingSampleCount} 组）`, `Round ${step.round} removed #${step.removedIndex}: translation RMS ${step.previousRms.toFixed(4)} → ${step.newRms.toFixed(4)} ${unit} (${(step.improvementRatio * 100).toFixed(0)}% of previous, ${step.remainingSampleCount} left)`)}</span>
        ))}
        {coverage && <span>{text(`剩余姿态覆盖：${coverage.sampleCount} 组有效样本 · ${coverage.motionCount} 个 ≥3° 转动 · ${coverage.axisCount} 个轴方向（最大轴间夹角 ${coverage.maxSeparationDeg.toFixed(1)}°）`, `Remaining pose coverage: ${coverage.sampleCount} kept sample(s) · ${coverage.motionCount} rotation(s) ≥3° · ${coverage.axisCount} axis direction(s) (max separation ${coverage.maxSeparationDeg.toFixed(1)}°)`)}</span>}
        {coverage && <Space wrap size={[6, 6]}>
          {coverageAxes.map((axis) => <Tag key={axis.key} color={coverage.valid ? 'blue' : 'orange'}>{text(`轴 [${formatAxis(axis.vector)}] · ${axis.count} 组 · 最大 ${axis.maxAngleDeg.toFixed(1)}° · 占比 ${Math.round(axis.share * 100)}%`, `axis [${formatAxis(axis.vector)}] · ${axis.count} motion(s) · max ${axis.maxAngleDeg.toFixed(1)}° · ${Math.round(axis.share * 100)}%`)}</Tag>)}
          {coverage.singleAxis && <Tag color="red">{text('仅覆盖单一轴', 'Single axis only')}</Tag>}
          {!coverage.valid && !coverage.singleAxis && <Tag color="orange">{text('剩余覆盖不足', 'Insufficient remaining coverage')}</Tag>}
          {coverage.valid && <Tag color="green">{text('剩余覆盖有效', 'Remaining coverage valid')}</Tag>}
        </Space>}
      </Space>} />
  );
}

export function CrossCheckPanel({ result, unit, primaryMethod, fallbackCrossCheckMethod }: {
  result?: Record<string, unknown>;
  unit: string;
  primaryMethod: string;
  fallbackCrossCheckMethod: string;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  if (!result) return null;
  const translationDelta = typeof result.crossCheckTranslationDelta === 'number' && Number.isFinite(result.crossCheckTranslationDelta) ? result.crossCheckTranslationDelta : undefined;
  const angleDelta = typeof result.crossCheckAngleDeltaDeg === 'number' && Number.isFinite(result.crossCheckAngleDeltaDeg) ? result.crossCheckAngleDeltaDeg : undefined;
  const hasCrossCheck = translationDelta !== undefined && angleDelta !== undefined;
  const summary = result.summary && typeof result.summary === 'object' ? result.summary as Record<string, unknown> : undefined;
  const appliedMethod = typeof result.crossCheckMethod === 'string' && result.crossCheckMethod
    ? result.crossCheckMethod
    : (typeof summary?.crossCheckMethod === 'string' && summary.crossCheckMethod && summary.crossCheckMethod !== 'NONE' ? summary.crossCheckMethod : fallbackCrossCheckMethod);
  return (
    <Alert type={hasCrossCheck ? 'success' : 'info'} showIcon
      title={text('主求解器与交叉校验解对比', 'Primary solver vs cross-check solution')}
      description={hasCrossCheck ? <Space wrap size={[16, 4]}>
        <Typography.Text>{text(`主求解器：${primaryMethod}`, `Primary solver: ${primaryMethod}`)}</Typography.Text>
        <Typography.Text>{text(`交叉校验：${appliedMethod}`, `Cross-check: ${appliedMethod}`)}</Typography.Text>
        <Typography.Text strong>{text(`交叉验证 Δ平移 ${translationDelta.toFixed(4)} ${unit}`, `Cross-check Δtranslation ${translationDelta.toFixed(4)} ${unit}`)}</Typography.Text>
        <Typography.Text strong>{text(`交叉验证 Δ旋转 ${angleDelta.toFixed(3)}°`, `Cross-check Δrotation ${angleDelta.toFixed(3)}°`)}</Typography.Text>
        <Typography.Text type="secondary">{text('Δ 是两个求解器各自输出的变换矩阵之间的直接差异，不是样本残差；用于判断解是否由数据唯一决定。', 'Δ is the direct difference between the transforms each solver produced, not a sample residual; it shows whether the data determines a unique solution.')}</Typography.Text>
      </Space> : text('未得到交叉校验解：交叉验证方法为「无」或与主求解器相同。请选择与主求解器不同的交叉验证方法，以对比两解的平移差与旋转差。',
        'No cross-check solution: the cross-check method is None or equal to the primary solver. Pick a different cross-check method to compare translation and rotation deltas.')} />
  );
}

export function HoldOutValidationPanel({ result, unit }: { result?: Record<string, unknown>; unit: string }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const holdOut = asHoldOut(result?.holdOutValidation);
  if (!holdOut) return null;
  const skipped = holdOut.skippedIndices ?? [];
  const reasonText = () => {
    if (holdOut.reason === 'insufficient-samples') return text(`留一闭环验证需要至少 7 组有效样本（当前 ${holdOut.keptCount} 组）：至少留出 1 组后仍需 6 组参与拟合。`, `Held-out closed-loop validation needs at least 7 kept samples (currently ${holdOut.keptCount}): one is held out and 6 still fit the transform.`);
    if (holdOut.reason === 'held-out-solve-failed') return text(`所有留出样本移出后都无法求解（剩余姿态覆盖不足或求解失败）${skipped.length ? `，已跳过 [#${skipped.join(', #')}]` : ''}。`, `Every held-out sample failed to solve with the remaining poses (insufficient coverage or solver failure)${skipped.length ? `; skipped [#${skipped.join(', #')}]` : ''}.`);
    return holdOut.reason ?? text('未知原因', 'Unknown reason');
  };
  return (
    <Alert type={holdOut.available ? 'success' : 'warning'} showIcon
      title={holdOut.available
        ? text(`留一闭环验证（未参与拟合）：最大平移 ${holdOut.maxTranslationError.toFixed(4)} ${unit} · 最大旋转 ${holdOut.maxRotationErrorDeg.toFixed(3)}° · 检查 ${holdOut.checkedCount}/${holdOut.keptCount} 组`,
          `Held-out closed-loop validation (not used in fit): max translation ${holdOut.maxTranslationError.toFixed(4)} ${unit} · max rotation ${holdOut.maxRotationErrorDeg.toFixed(3)}° · ${holdOut.checkedCount}/${holdOut.keptCount} checked`)
        : text(`留一闭环验证未执行：${reasonText()}`, `Held-out closed-loop validation unavailable: ${reasonText()}`)}
      description={holdOut.available ? <Space orientation="vertical" size={2}>
        <span>{text(`每组有效样本依次留出、不参与拟合，用其余样本求解后把变换回代到该板的机器人位姿，并与实测板姿态比较闭环误差（平均平移 ${holdOut.meanTranslationError.toFixed(4)} ${unit} · 平均旋转 ${holdOut.meanRotationErrorDeg.toFixed(3)}°）。留出误差通常大于拟合残差，用于判断泛化。`, `Each kept sample is left out in turn, the transform is fitted on the rest, then applied to the held-out robot pose and compared with the measured board pose (mean translation ${holdOut.meanTranslationError.toFixed(4)} ${unit} · mean rotation ${holdOut.meanRotationErrorDeg.toFixed(3)}°). Held-out error is usually larger than the fit residual and shows generalization.`)}</span>
        {(holdOut.attemptedCount ?? holdOut.checkedCount) < holdOut.keptCount && <span>{text(`有效样本较多，均匀抽取 ${holdOut.attemptedCount ?? holdOut.checkedCount} 组做留出检查。`, `Many kept samples: ${holdOut.attemptedCount ?? holdOut.checkedCount} were evenly sampled for held-out checks.`)}</span>}
        {skipped.length > 0 && <span>{text(`有 ${skipped.length} 组留出后剩余姿态覆盖不足或求解失败，已跳过 [#${skipped.join(', #')}]。`,
          `${skipped.length} held-out sample(s) could not be solved and were skipped [#${skipped.join(', #')}].`)}</span>}
      </Space> : undefined} />
  );
}

export function TransformDirectionPanel({ transform, resultMode, fallbackSourceFrame, fallbackTargetFrame }: {
  transform?: TransformInfo;
  resultMode: string;
  fallbackSourceFrame: string;
  fallbackTargetFrame: string;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const source = transform?.sourceFrame || fallbackSourceFrame;
  const target = transform?.targetFrame || fallbackTargetFrame;
  return (
    <Alert type="info" showIcon
      title={text(`变换方向：${source} → ${target}`, `Transform direction: ${source} → ${target}`)}
      description={resultMode === 'eyeInHand'
        ? text(`矩阵把点坐标从 ${source} 变换到 ${target}（眼在手上：相机安装于工具，标定板固定在基座）。反向 ${target} → ${source} 取该矩阵的逆。`,
          `The matrix maps points from ${source} to ${target} (eye-in-hand: camera on the tool, board fixed in the base). The reverse ${target} → ${source} uses the inverse matrix.`)
        : text(`矩阵把点坐标从 ${source} 变换到 ${target}（眼在手外：相机固定在基座，标定板随工具运动）。反向 ${target} → ${source} 取该矩阵的逆。`,
          `The matrix maps points from ${source} to ${target} (eye-to-hand: camera fixed in the base, board moving with the tool). The reverse ${target} → ${source} uses the inverse matrix.`)} />
  );
}
