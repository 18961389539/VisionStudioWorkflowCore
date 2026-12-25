import { useCallback } from 'react';
import { Alert, Button, Input, InputNumber, Select, Space, Steps, Table, Tag, message } from 'antd';
import type { HandEyeCalibrationAssetDescriptor } from '../domain/types';
import {
  HandEyeCoordinateFramesPanel,
  HandEyeNearCoincidentAlert,
  HandEyeResidualTable,
  HandEyeSamplePreview,
  HandEyeSolveMetrics,
  HandEyeSolutionComparison
} from './CalibrationHandEyePanels';
import { HandEyeClosureChart } from './HandEyeClosureChart';
import { HandEyeSampleTable } from './HandEyeSampleTable';
import { useHandEyeWizardSession } from './useHandEyeWizardSession';
import CalibrationAiDiagnosisCard from './CalibrationAiDiagnosisCard';
import { useI18n } from '../i18n/provider';

type Props = {
  canApplyToSelectedNode: boolean;
  selectedNodeType?: string;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

const steps = (text: (zh: string, en: string) => string) => [
  text('配置', 'Setup'),
  text('录入位姿对', 'Enter pose pairs'),
  text('求解与残差', 'Solve & residuals'),
  text('导出', 'Export')
];

export default function CalibrationHandEyeWizard({ canApplyToSelectedNode, selectedNodeType, onApplyToSelectedNode }: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [messageApi, contextHolder] = message.useMessage();
  const s = useHandEyeWizardSession({ lang, text, messageApi, selectedNodeType, onApplyToSelectedNode });

  return (
    <div>
      {contextHolder}
      {!s.sessionId && s.lastSession && (
        <Alert type="info" showIcon style={{ marginBottom: 12 }}
          title={text(`发现上次未结束的手眼标定：${s.lastSession.sampleCount} 对位姿${s.lastSession.solved ? ' · 已求解' : ''}`,
            `Previous hand-eye session found: ${s.lastSession.sampleCount} pose pair(s)${s.lastSession.solved ? ' · solved' : ''}`)}
          description={text(`「${s.lastSession.name}」最后活动 ${new Date(s.lastSession.updatedAt).toLocaleString()}。会话保存在服务器，可继续录入、求解或导出。`,
            `"${s.lastSession.name}" last active ${new Date(s.lastSession.updatedAt).toLocaleString()}. The session is stored on the server; continue editing, solving or exporting.`)}
          action={<Space orientation="vertical" size={4}>
            <Button type="primary" size="small" loading={s.busy} onClick={() => void s.resumeLastSession()}>{text('继续上次', 'Resume')}</Button>
            <Button size="small" onClick={s.dismissLastSession}>{text('忽略', 'Dismiss')}</Button>
          </Space>} />
      )}
      <Steps size="small" current={s.step} items={steps(text).map((title) => ({ title }))} style={{ marginBottom: 16 }}
        onChange={s.setStep} />
      <Alert type="info" showIcon style={{ marginBottom: 12 }}
        title={text('二维手眼向导（平面 SE(2)）', '2D hand-eye wizard (planar SE(2))')}
        description={text('录入机器人位姿 + 视觉位姿对，求解前预览样本平面分布、角度跨度与近重合姿态，并排核对源/目标坐标系与换算比例；求解后区分拟合误差与留出样本误差，查看鲁棒权重与异常样本编号，可排除异常样本后并排对比两次解；支持会话持久化、CSV/JSON 导入导出、版本化资产保存，并导出到 calibration.handEye2D。仅平面手眼，非 3D。',
          'Enter robot pose + vision pose pairs; preview the planar distribution, angular span and near-coincident poses before solving, and verify the source/target frames and conversion scale side by side. After solving, distinguish fit error from held-out error, inspect robust weights and outlier sample IDs, exclude bad samples and compare both solutions side by side; supports session persistence, CSV/JSON import/export, versioned asset saving, and export to calibration.handEye2D. Planar hand-eye only, not 3D.')} />
      <CalibrationAiDiagnosisCard sessionId={s.sessionId} kind="HandEye" />

      {s.step === 0 && (
        <Space orientation="vertical" size="middle">
          <Space wrap>
            <Select style={{ width: 180 }} value={s.mode} onChange={s.setMode} options={[
              { value: 'eyeInHand', label: text('眼在手上 eyeInHand', 'Eye-in-hand (eyeInHand)') },
              { value: 'eyeToHand', label: text('眼在手外 eyeToHand', 'Eye-to-hand (eyeToHand)') }
            ]} />
            <Space.Compact style={{ width: 200 }}><Space.Addon>sourceFrame</Space.Addon><Input value={s.sourceFrame} onChange={(e) => s.setSourceFrame(e.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 240 }}><Space.Addon>targetFrame</Space.Addon><Input placeholder={text('默认 RobotTool/Base', 'Defaults to RobotTool/Base')} value={s.targetFrame} onChange={(e) => s.setTargetFrame(e.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 140 }}><Space.Addon>unit</Space.Addon><Input value={s.unit} onChange={(e) => s.setUnit(e.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 160 }}><Space.Addon>sourceUnit</Space.Addon><Input value={s.sourceUnit} onChange={(e) => s.setSourceUnit(e.target.value)} /></Space.Compact>
          </Space>
          <Space wrap>
            <Space.Compact style={{ width: 200 }}><Space.Addon>visionScale</Space.Addon><InputNumber min={1e-6} max={1e6} step={0.001} value={s.visionScale} onChange={(v) => s.setVisionScale(Number(v ?? 1))} /></Space.Compact>
            <Space.Compact style={{ width: 220 }}><Space.Addon>angularWeight</Space.Addon><InputNumber min={0.001} max={1e6} value={s.angularWeight} onChange={(v) => s.setAngularWeight(Number(v ?? 50))} /></Space.Compact>
            <Select style={{ width: 220 }} value={s.robustLoss} onChange={s.setRobustLoss} options={[
              { value: 'none', label: text('鲁棒加权：无（最小二乘）', 'Robust weighting: none (least squares)') },
              { value: 'tukey', label: text('鲁棒加权：Tukey（剔除坏样本）', 'Robust weighting: Tukey (rejects bad samples)') }
            ]} />
            <Space.Compact><Space.Addon>maxTrans</Space.Addon><InputNumber min={0} value={s.maxTranslationError} onChange={(v) => s.setMaxTranslationError(Number(v ?? 0))} /></Space.Compact>
            <Space.Compact><Space.Addon>maxAngle°</Space.Addon><InputNumber min={0} value={s.maxAngleErrorDeg} onChange={(v) => s.setMaxAngleErrorDeg(Number(v ?? 0))} /></Space.Compact>
          </Space>
          {s.sourceUnit !== s.unit && s.visionScale === 1 && (
            <Alert type="warning" showIcon title={text('单位不一致', 'Unit mismatch')} description={text(`sourceUnit=${s.sourceUnit} 与 unit=${s.unit} 不同且 visionScale=1：视觉坐标将按原值参与求解。请设置 visionScale（目标单位/视觉单位，如 mm/px）或预先换算样本。`, `sourceUnit=${s.sourceUnit} differs from unit=${s.unit} while visionScale=1: vision coordinates will take part in the solve at their raw values. Set visionScale (target unit / vision unit, e.g. mm/px) or pre-convert the samples.`)} />
          )}
          <HandEyeCoordinateFramesPanel sourceFrame={s.sourceFrame} sourceUnit={s.sourceUnit} targetFrame={s.effectiveTargetFrame} unit={s.unit} visionScale={s.visionScale} frameSummary={s.frameSummary} robotCoverage={s.precheck.robotCoverage} />
          <Button type="primary" onClick={() => s.setStep(1)}>{text('下一步：录入样本', 'Next: enter samples')}</Button>
        </Space>
      )}

      {s.step === 1 && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          <Alert type={s.precheck.ok ? 'success' : 'warning'} showIcon
            title={text(`样本预检：机器人角度覆盖 ${s.precheck.robotCoverage.toFixed(1)}° · 视觉角度覆盖 ${s.precheck.visionCoverage.toFixed(1)}° · 机器人跨度 ${s.precheck.robotSpan.toFixed(3)} · 视觉跨度 ${s.precheck.visionSpan.toFixed(3)}`,
              `Sample pre-check: robot angular coverage ${s.precheck.robotCoverage.toFixed(1)}° · vision angular coverage ${s.precheck.visionCoverage.toFixed(1)}° · robot span ${s.precheck.robotSpan.toFixed(3)} · vision span ${s.precheck.visionSpan.toFixed(3)}`)}
            description={s.precheck.ok
              ? text('满足求解条件（≥4 对互异位姿，角度覆盖 ≥8°，平移跨度 ≥0.001）。', 'Solving conditions met (≥4 distinct pose pairs, angular coverage ≥8°, translation span ≥0.001).')
              : s.precheck.issues.join(text('；', '; '))} />
          <HandEyeNearCoincidentAlert pairs={s.nearCoincidentPairs} />
          <HandEyeCoordinateFramesPanel sourceFrame={s.sourceFrame} sourceUnit={s.sourceUnit} targetFrame={s.effectiveTargetFrame} unit={s.unit} visionScale={s.visionScale} frameSummary={s.frameSummary} robotCoverage={s.precheck.robotCoverage} />
          <HandEyeSamplePreview samples={s.samples} visionScale={s.visionScale} unit={s.unit} nearPairs={s.nearCoincidentPairs} duplicate={s.precheck.duplicate} robotCoverage={s.precheck.robotCoverage} visionCoverage={s.precheck.visionCoverage} />
          <HandEyeSampleTable
            text={text} busy={s.busy} samples={s.samples} samplesJson={s.samplesJson}
            draft={s.draft} setDraft={s.setDraft} sessionName={s.sessionName} setSessionName={s.setSessionName}
            sessions={s.sessions} onAddSample={s.addSample} onRemoveSample={s.removeSample}
            onSaveSession={() => void s.handleSaveSession()} onImportFile={(file) => void s.importFile(file)}
            onExportCsv={s.exportCsv} onLoadSession={(id) => void s.loadSession(id)} onDeleteSession={(id) => void s.deleteSession(id)}
          />
          <Space>
            <Button onClick={() => s.setStep(0)}>{text('上一步', 'Back')}</Button>
            <Button type="primary" loading={s.busy} disabled={!s.precheck.ok} onClick={() => void s.solve()}>{text(`求解手眼（${s.samples.length} 对）`, `Solve hand-eye (${s.samples.length} pairs)`)}</Button>
          </Space>
        </Space>
      )}

      {s.step === 2 && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          {s.result && (
            <Alert type="success" showIcon
              title={text(`平移 RMS ${Number(s.result.translationRms ?? 0).toFixed(4)} · 角度 RMS ${Number(s.result.angleRmsDeg ?? 0).toFixed(3)}° · ${s.result.converged ? '已收敛' : '未收敛（迭代上限）'}（${String(s.result.iterations ?? '-')} 次）`,
                `Translation RMS ${Number(s.result.translationRms ?? 0).toFixed(4)} · angle RMS ${Number(s.result.angleRmsDeg ?? 0).toFixed(3)}° · ${s.result.converged ? 'converged' : 'not converged (iteration limit)'} (${String(s.result.iterations ?? '-')} iterations)`)}
              description={text(`最差样本 #${String(s.result.worstSampleIndex ?? '-')} · maxTrans ${Number(s.result.maxTranslationError ?? 0).toFixed(4)} · maxAngle ${Number(s.result.maxAngleErrorDeg ?? 0).toFixed(3)}° · 条件数 ${s.result.conditionNumber != null ? Number(s.result.conditionNumber).toExponential(2) : '-'} · σ(x,y,θ) = ${Number(s.result.stdDevX ?? 0).toFixed(4)}, ${Number(s.result.stdDevY ?? 0).toFixed(4)}, ${Number(s.result.angleStdDevDeg ?? 0).toFixed(4)}°`,
                `Worst sample #${String(s.result.worstSampleIndex ?? '-')} · maxTrans ${Number(s.result.maxTranslationError ?? 0).toFixed(4)} · maxAngle ${Number(s.result.maxAngleErrorDeg ?? 0).toFixed(3)}° · condition number ${s.result.conditionNumber != null ? Number(s.result.conditionNumber).toExponential(2) : '-'} · σ(x,y,θ) = ${Number(s.result.stdDevX ?? 0).toFixed(4)}, ${Number(s.result.stdDevY ?? 0).toFixed(4)}, ${Number(s.result.angleStdDevDeg ?? 0).toFixed(4)}°`) +
                (s.result.outlierSampleIndex != null ? text(` · 疑似坏样本 #${String(s.result.outlierSampleIndex)}（残差 > 3×中位数）`, ` · Suspected bad sample #${String(s.result.outlierSampleIndex)} (residual > 3× median)`) : '') +
                (s.result.crossCheckTranslationDelta != null ? text(` · 代数交叉验证 Δ平移 ${Number(s.result.crossCheckTranslationDelta).toFixed(4)} / Δ角度 ${Number(s.result.crossCheckAngleDeltaDeg ?? 0).toFixed(3)}°`, ` · Algebraic cross-check Δtranslation ${Number(s.result.crossCheckTranslationDelta).toFixed(4)} / Δangle ${Number(s.result.crossCheckAngleDeltaDeg ?? 0).toFixed(3)}°`) : '')} />
          )}
          {s.result?.unitWarning != null && <Alert type="warning" showIcon title={text('单位警告', 'Unit warning')} description={String(s.result.unitWarning)} />}
          {s.result && (
            <HandEyeSolveMetrics result={s.result} unit={s.unit} sampleCount={s.samples.length}
              heldOutTranslationRms={s.heldOutTranslationRms} heldOutAngleRmsDeg={s.heldOutAngleRmsDeg} outlierIndices={s.outlierIndices} />
          )}
          {s.baseline && s.result && (
            <HandEyeSolutionComparison
              baseline={{ result: s.baseline.result, samplesCount: s.baseline.samples.length, excludedIndices: s.baseline.excludedIndices }}
              result={s.result} samplesCount={s.samples.length} onRestore={s.restoreBaseline} />
          )}
          <HandEyeResidualTable residuals={s.residuals} worstSampleIndex={s.result && typeof s.result.worstSampleIndex === 'number' ? Number(s.result.worstSampleIndex) : undefined} outlierIndices={s.outlierIndices} selectedForExclusion={s.selectedForExclusion} robustWeights={s.robustWeights} onToggleExclusion={s.toggleExclusion} />
          <HandEyeClosureChart text={text} closures={s.closures} worstSampleIndex={s.result && typeof s.result.worstSampleIndex === 'number' ? Number(s.result.worstSampleIndex) : undefined} unit={s.unit} />
          <Space wrap>
            <Button onClick={s.selectOutlierSamples} disabled={!s.residuals.length}>{text('勾选异常样本', 'Select outlier samples')}</Button>
            <Button loading={s.busy} disabled={s.selectedForExclusion.length === 0} onClick={() => void s.excludeSelectedAndCompare()}>
              {text(`排除所选（${s.selectedForExclusion.length}）并重算对比`, `Exclude selected (${s.selectedForExclusion.length}) & compare`)}
            </Button>
            <Button danger onClick={s.removeWorst} disabled={!s.residuals.length}>{text('剔除最差样本', 'Remove worst sample')}</Button>
            <Button loading={s.busy} onClick={() => void s.solve()}>{text('重新求解', 'Re-solve')}</Button>
            <Button type="primary" disabled={!canApplyToSelectedNode} onClick={s.apply}>
              {text('导出到节点', 'Export to node')}{selectedNodeType ? `（${selectedNodeType}）` : ''}
            </Button>
            <Button onClick={() => s.setStep(1)}>{text('返回录入', 'Back to entry')}</Button>
          </Space>
          <Space wrap>
            <Space.Compact style={{ width: 240 }}><Space.Addon>{text('资产ID', 'Asset ID')}</Space.Addon><Input placeholder={text('如 handeye-cell1', 'e.g. handeye-cell1')} value={s.assetId} onChange={(e) => s.setAssetId(e.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 240 }}><Space.Addon>{text('资产名', 'Asset name')}</Space.Addon><Input placeholder={text('资产名称', 'Asset name')} value={s.assetName} onChange={(e) => s.setAssetName(e.target.value)} /></Space.Compact>
            <Button loading={s.busy} onClick={() => void s.saveAsset()}>{text('保存为版本化资产', 'Save as versioned asset')}</Button>
            {s.pinnedAssetId && <Tag color="blue">{text(`已锁定 ${s.pinnedAssetId} V${s.pinnedVersion}`, `Pinned ${s.pinnedAssetId} V${s.pinnedVersion}`)}</Tag>}
          </Space>
          {s.assets.length > 0 && (
            <Table size="small" pagination={false} rowKey="id" dataSource={s.assets}
              columns={[
                { title: text('资产', 'Asset'), dataIndex: 'id' },
                { title: text('名称', 'Name'), dataIndex: 'name' },
                {
                  title: text('版本', 'Version'), width: 110, render: (_: unknown, r: HandEyeCalibrationAssetDescriptor) => (
                    <Select size="small" style={{ width: 90 }} value={s.assetVersions[r.id] ?? r.latestVersion}
                      onChange={(v) => s.setAssetVersions((prev) => ({ ...prev, [r.id]: v }))}
                      options={r.versions.map((v) => ({ value: v.version, label: `V${v.version}${v.published ? text('（已发布）', ' (published)') : ''}` }))} />
                  )
                },
                { title: text('已发布', 'Published'), width: 80, render: (_: unknown, r: HandEyeCalibrationAssetDescriptor) => r.publishedVersion != null ? `V${r.publishedVersion}` : '-' },
                {
                  title: '', width: 220, render: (_: unknown, r: HandEyeCalibrationAssetDescriptor) => {
                    const version = s.assetVersions[r.id] ?? r.latestVersion;
                    return (
                      <Space size={4}>
                        <Button size="small" onClick={() => void s.loadAssetVersion(r.id, version)}>{text('加载', 'Load')}</Button>
                        <Button size="small" onClick={() => void s.publishAssetVersion(r.id, version)}>{text('发布', 'Publish')}</Button>
                        <Button size="small" danger onClick={() => void s.publishAssetVersion(r.id, version, true)}>{text('回滚', 'Rollback')}</Button>
                      </Space>
                    );
                  }
                }
              ]} />
          )}
        </Space>
      )}

      {s.step === 3 && (
        <Space orientation="vertical" style={{ width: '100%' }}>
          <Alert type="info" showIcon title={text('参数已导出', 'Parameters exported')}
            description={s.pinnedAssetId
              ? text(`附带资产锁定 ${s.pinnedAssetId} V${s.pinnedVersion}：发布/产线校验会复核求解结果与该版本一致。可在手眼节点中再次运行验证。`, `Asset pin ${s.pinnedAssetId} V${s.pinnedVersion} attached: release/line checks re-verify that the solve matches that version. You can run verification again in the hand-eye node.`)
              : text('可在手眼节点中再次运行验证。下方为当前 samplesJson。', 'You can run verification again in the hand-eye node. The current samplesJson is shown below.')} />
          <Input.TextArea rows={10} value={s.samplesJson} readOnly />
          <Button onClick={() => s.setStep(1)}>{text('继续编辑样本', 'Continue editing samples')}</Button>
        </Space>
      )}
    </div>
  );
}
