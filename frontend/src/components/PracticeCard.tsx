/**
 * 「体验一次检测」练习卡（2026-12-10）。
 *
 * 与 OnboardingCard 分开：上手卡描述"投用一个配方"的五步，练习卡只描述本次线性示例的
 * 运行 → 读结果 → 试调 → 断线修复。卡片只高亮一个下一步，所有动作都在当前界面完成。
 */
import { Button, Tag } from 'antd';
import { useI18n } from '../i18n/provider';
import { PRACTICE_BASELINE_THRESHOLD, type PracticeStage } from '../editor/practice';

type Props = {
  stage: PracticeStage;
  /** 四步完成标记：与 practiceStepDone 同一口径。 */
  steps: boolean[];
  running: boolean;
  threshold: number;
  resultCount?: number;
  resultStale: boolean;
  hasResult: boolean;
  issueCount: number;
  sawLowCount: boolean;
  onRun: () => void;
  onOpenThreshold: () => void;
  onBreakEdge: () => void;
  onValidate: () => void;
  onLocateInput: () => void;
  onViewNode: (nodeId: string, tab: 'image' | 'result') => void;
  onReset: () => void;
  onExit: () => void;
};

export default function PracticeCard({
  stage, steps, running, threshold, resultCount, resultStale, hasResult, issueCount, sawLowCount,
  onRun, onOpenThreshold, onBreakEdge, onValidate, onLocateInput, onViewNode, onReset, onExit,
}: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const completed = steps.filter(Boolean).length;
  const current = steps.findIndex((done) => !done);
  const title = [
    text('运行示例，读出斑点数量', 'Run the sample and read the blob count'),
    text('把阈值改为 255，观察斑点数量变为 0', 'Set the threshold to 255 and watch the blob count drop to 0'),
    text('恢复阈值 128，再运行回起始结果', 'Restore the threshold to 128 and run back to the starting result'),
    text('断开图像线，校验、定位并接回', 'Break the image line, validate, locate and reconnect it'),
  ];
  const nextAction = () => {
    if (stage === 'done') {
      return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
        <Button size="small" type="primary" onClick={onReset}>{text('再练一次', 'Practice again')}</Button>
        <Button size="small" onClick={onExit}>{text('退出练习', 'Exit practice')}</Button>
      </div>;
    }
    if (stage === 'broken') {
      return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
        <Button size="small" type="primary" loading={running} onClick={onValidate}>{text('重新校验', 'Validate again')}</Button>
        <Button size="small" onClick={onLocateInput}>{text('定位到输入端口', 'Locate the input port')}</Button>
      </div>;
    }
    if (stage === 'restored') {
      return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
        <Button size="small" type="primary" onClick={onBreakEdge}>{text('制造一次断线', 'Break the image line')}</Button>
        <Button size="small" onClick={onOpenThreshold}>{text('打开阈值参数', 'Open threshold')}</Button>
      </div>;
    }
    if (stage === 'tuned') {
      if (!sawLowCount) {
        return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
          <Button size="small" type="primary" loading={running} onClick={onRun}>{text('运行示例', 'Run sample')}</Button>
          <Button size="small" onClick={onOpenThreshold}>{text('打开阈值参数', 'Open threshold')}</Button>
        </div>;
      }
      if (threshold !== PRACTICE_BASELINE_THRESHOLD) {
        return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
          <Button size="small" type="primary" onClick={onOpenThreshold}>{text('改回 128', 'Back to 128')}</Button>
          <Button size="small" loading={running} onClick={onRun}>{text('运行一次', 'Run')}</Button>
        </div>;
      }
      return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
        <Button size="small" type="primary" loading={running} onClick={onRun}>{text('运行一次', 'Run')}</Button>
      </div>;
    }
    if (stage === 'resultRead') {
      return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
        <Button size="small" type="primary" onClick={onOpenThreshold}>{text('打开阈值参数', 'Open threshold')}</Button>
        <Button size="small" loading={running} onClick={onRun}>{text('再运行一次', 'Run again')}</Button>
      </div>;
    }
    return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
      <Button size="small" type="primary" loading={running} onClick={onRun}>{text('运行示例', 'Run sample')}</Button>
    </div>;
  };

  return <aside aria-label={text('首次检测练习', 'First inspection practice')} data-testid="practice-card" style={{
    position: 'absolute', top: 12, right: 12, zIndex: 45, width: 324, padding: '12px 14px',
    border: '1px solid var(--vs-border-frame)', borderRadius: 10, background: 'var(--vs-bg-card)', color: 'var(--vs-text-2)',
  }}>
    <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8, marginBottom: 2 }}>
      <strong style={{ fontSize: 13, color: 'var(--vs-text-1)' }}>{text('体验一次检测', 'Try an inspection')}</strong>
      <Button type="text" size="small" aria-label={text('退出练习', 'Exit practice')} onClick={onExit}
        style={{ flex: 'none', width: 22, height: 22, padding: 0, color: 'var(--vs-text-5)' }}>×</Button>
    </div>
    <div style={{ fontSize: 11, color: 'var(--vs-text-5)', marginBottom: 8 }}>
      {text('不用接设备，约 10–15 分钟；只改本次练习副本，不会保存到后端。', 'No hardware needed, about 10–15 minutes. Only this practice copy changes; nothing is saved to the server.')}
    </div>
    <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8, marginBottom: 6 }}>
      <span style={{ fontSize: 11, color: 'var(--vs-text-4)' }}>{text(`已完成 ${completed}/4`, `${completed}/4 completed`)}</span>
      <Tag color={stage === 'done' ? 'green' : 'blue'} style={{ marginInlineEnd: 0 }}>{text(`阈值 ${threshold}`, `Threshold ${threshold}`)}</Tag>
    </div>
    <div style={{ height: 4, borderRadius: 2, background: 'var(--vs-bg-track)', overflow: 'hidden', marginBottom: 10 }}>
      <div style={{ width: `${(completed / 4) * 100}%`, height: '100%', background: 'var(--vs-accent)', transition: 'width .2s ease' }} />
    </div>
    <ol style={{ display: 'grid', gap: 5, margin: 0, padding: 0, listStyle: 'none' }}>
      {title.map((label, index) => {
        const isDone = steps[index];
        const isNext = index === current;
        return <li key={label} aria-current={isNext ? 'step' : undefined} data-testid={`practice-step-${index + 1}`} data-done={isDone ? 'true' : 'false'}
          style={{
            display: 'grid', gridTemplateColumns: '18px minmax(0, 1fr)', gap: 6, padding: '5px 7px', borderRadius: 7,
            border: isNext ? '1px solid var(--vs-accent)' : '1px solid transparent',
            background: isNext ? 'var(--vs-accent-soft)' : undefined,
            opacity: isDone ? .62 : 1,
          }}>
          <span aria-hidden="true" style={{
            display: 'grid', placeItems: 'center', width: 18, height: 18, borderRadius: 9,
            background: isDone ? 'var(--vs-accent)' : 'var(--vs-bg-track)',
            color: isDone ? 'var(--vs-bg-card)' : 'var(--vs-text-4)', fontSize: 11, fontWeight: 600,
          }}>{isDone ? '✓' : index + 1}</span>
          <span style={{ fontSize: 12, lineHeight: 1.5, color: isNext ? 'var(--vs-text-1)' : 'var(--vs-text-2)' }}>{label}</span>
        </li>;
      })}
    </ol>
    {hasResult && <div style={{
      marginTop: 9, padding: '7px 9px', borderRadius: 7, background: 'var(--vs-bg-subtle)', fontSize: 12,
      display: 'grid', gap: 4,
    }}>
      <span style={{ color: 'var(--vs-text-1)', fontWeight: 600 }}>{text('本次运行结果', 'This run')}</span>
      <span>{text('斑点数量', 'Blob count')}：<strong data-testid="practice-result-count">{resultCount ?? '—'}</strong></span>
      {resultStale && <span style={{ color: 'var(--vs-text-brand)' }}>
        {text('结果已过期：参数或连线已改变，请重新运行。', 'Result is stale: parameters or edges changed. Run again.')}
      </span>}
      <span style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
        <Button type="link" size="small" style={{ padding: 0, height: 'auto', fontSize: 12 }} onClick={() => onViewNode('source-1', 'image')}>{text('查看原图', 'View source')}</Button>
        <Button type="link" size="small" style={{ padding: 0, height: 'auto', fontSize: 12 }} onClick={() => onViewNode('threshold-1', 'image')}>{text('查看二值图', 'View binary')}</Button>
        <Button type="link" size="small" style={{ padding: 0, height: 'auto', fontSize: 12 }} onClick={() => onViewNode('blob-1', 'result')}>{text('查看斑点结果', 'View blob result')}</Button>
      </span>
      <span style={{ fontSize: 11, color: 'var(--vs-text-5)' }}>
        {text('结果来自本次运行；修改参数或连线后需要重新运行。', 'From this run only. Re-run after changing parameters or edges.')}
      </span>
    </div>}
    <div style={{ marginTop: 9 }}>{nextAction()}</div>
    {stage === 'broken' && <div style={{ marginTop: 6, fontSize: 11, color: issueCount > 0 ? 'var(--vs-text-brand)' : 'var(--vs-text-5)' }}>
      {issueCount > 0
        ? text(`校验发现 ${issueCount} 个问题：阈值的图像输入未连接。先定位，再从「合成图」的 image 输出拖回阈值。`, `${issueCount} issue(s): the threshold image input is not connected. Locate it, then drag from the sample image output.`)
        : text('图像线已断开，控制线仍在。点击「重新校验」看看问题面板怎么说。', 'The image line is gone while the control line remains. Validate to see the issue.')}
    </div>}
    {stage === 'done' && <div style={{ marginTop: 6, fontSize: 11, color: 'var(--vs-text-brand)' }}>
      {text('断线已修复并通过校验。你已经完成一次完整的运行、试调和恢复。', 'The line is restored and validation passes. You have completed a full run, tune and recovery cycle.')}
    </div>}
    <div style={{ marginTop: 8, display: 'flex', justifyContent: 'space-between', gap: 8 }}>
      <Button type="link" size="small" style={{ padding: 0, height: 'auto', fontSize: 11 }} onClick={onReset}>
        {text('重置练习', 'Reset practice')}
      </Button>
      <span style={{ fontSize: 11, color: 'var(--vs-text-5)' }}>{text('练习进度只跟随当前副本', 'Progress follows this copy only')}</span>
    </div>
  </aside>;
}
