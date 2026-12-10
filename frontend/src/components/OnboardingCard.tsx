/**
 * 首次上手引导（2026-11-23，2026-12-01 改为有状态进度）。
 *
 * 工具箱有 242 个节点、模板库是唯一入口，但新用户打开编辑器只看到一张空画布和几条菜单——
 * 从"选哪个模板"到"怎么发布到产线"之间没有任何路径提示。这张卡片给一条五步主线，
 * 并根据现有数据（画布节点、已保存、已校验、已注册设备、已发布配方）计算完成度，
 * 只高亮下一步；关掉后仍可从「工具」菜单重新打开并看到进度。
 *
 * 刻意不用 antd Card：卡片要在深浅两套主题下都贴合画布（背景/边框走主题令牌），
 * 而这块样式只有一处消费方，内联样式即可，不必占用主包 CSS 预算。
 */
import { Button } from 'antd';
import { useI18n } from '../i18n/provider';
import type { OnboardingProgress } from '../hooks/useOnboardingProgress';

type Props = {
  onClose: () => void;
  onOpenTemplates: () => void;
  onOpenCameras: () => void;
  onOpenCommand: () => void;
  onOpenValidation: () => void;
  onOpenJobs: () => void;
  progress?: OnboardingProgress;
};

type Step = { title: string; hint: string; action: string; run: () => void };

export default function OnboardingCard({ onClose, onOpenTemplates, onOpenCameras, onOpenCommand, onOpenValidation, onOpenJobs, progress }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const steps: Step[] = [
    { title: text('选一个起点', 'Pick a starting point'), hint: text('模板库里挑能直接跑的流程，比空画布快', 'Start from a runnable template instead of a blank canvas.'), action: text('模板库', 'Templates'), run: onOpenTemplates },
    { title: text('接上设备', 'Connect devices'), hint: text('相机、PLC、机器人各自注册后才能在流程里引用', 'Register cameras, PLCs and robots before referencing them.'), action: text('设备', 'Devices'), run: onOpenCameras },
    { title: text('调节点参数', 'Tune node parameters'), hint: text('双击节点打开配置；Ctrl+K 可以搜任何命令', 'Double-click a node to configure it; Ctrl+K searches commands.'), action: text('命令面板', 'Command palette'), run: onOpenCommand },
    { title: text('验证流程', 'Validate the workflow'), hint: text('先点顶栏「校验」，再用数据集跑一遍判定', 'Run Validate, then check the workflow against a dataset.'), action: text('数据集验证', 'Dataset validation'), run: onOpenValidation },
    { title: text('发布到产线', 'Publish to production'), hint: text('配方管理里发布版本，操作员端才能启动', 'Publish a recipe version before operators can start.'), action: text('配方管理', 'Recipe management'), run: onOpenJobs },
  ];
  const done = [
    progress?.started ?? true,
    progress?.devicesReady ?? false,
    progress?.parametersTuned ?? false,
    progress?.validated ?? false,
    progress?.published ?? false
  ];
  const completed = done.filter(Boolean).length;
  const nextIndex = done.findIndex((value) => !value);

  return <aside aria-label={text('上手引导', 'Onboarding guide')} style={{
    // 右上角：左上会被居中的命令面板压住一半，左下/右下分别被缩放控件和小地图占用
    position: 'absolute', top: 12, right: 12, zIndex: 45, width: 310, padding: '12px 14px',
    border: '1px solid var(--vs-border-frame)', borderRadius: 10, background: 'var(--vs-bg-card)', color: 'var(--vs-text-2)',
  }}>
    <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8, marginBottom: 8 }}>
      <strong style={{ fontSize: 13, color: 'var(--vs-text-1)' }}>{text('从零到一条产线流程', 'From zero to a production workflow')}</strong>
      <Button type="text" size="small" aria-label={text('关闭上手引导', 'Close onboarding guide')} onClick={onClose}
        style={{ flex: 'none', width: 22, height: 22, padding: 0, color: 'var(--vs-text-5)' }}>×</Button>
    </div>
    <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8, marginBottom: 6 }}>
      <span style={{ fontSize: 11, color: 'var(--vs-text-4)' }}>{text(`已完成 ${completed}/${steps.length}`, `${completed}/${steps.length} completed`)}</span>
      {progress?.loading && <span style={{ fontSize: 11, color: 'var(--vs-text-5)' }}>{text('正在核对设备与发布状态…', 'Checking devices and publication…')}</span>}
    </div>
    <div style={{ height: 4, borderRadius: 2, background: 'var(--vs-bg-track)', overflow: 'hidden', marginBottom: 10 }}>
      <div style={{ width: `${(completed / steps.length) * 100}%`, height: '100%', background: 'var(--vs-accent)', transition: 'width .2s ease' }} />
    </div>
    <ol style={{ display: 'grid', gap: 6, margin: 0, padding: 0, listStyle: 'none' }}>
      {steps.map((step, index) => {
        const isDone = done[index];
        const isNext = index === nextIndex;
        return <li key={step.title} aria-current={isNext ? 'step' : undefined}
          style={{
            display: 'grid', gridTemplateColumns: '18px minmax(0, 1fr)', gap: 6, padding: '5px 7px', borderRadius: 7,
            border: isNext ? '1px solid var(--vs-accent)' : '1px solid transparent',
            background: isNext ? 'var(--vs-accent-soft)' : undefined,
            opacity: isDone ? .62 : 1
          }}>
          <span aria-hidden="true" style={{
            display: 'grid', placeItems: 'center', width: 18, height: 18, borderRadius: 9,
            background: isDone ? 'var(--vs-accent)' : 'var(--vs-bg-track)',
            color: isDone ? 'var(--vs-bg-card)' : 'var(--vs-text-4)', fontSize: 11, fontWeight: 600
          }}>{isDone ? '✓' : index + 1}</span>
          <div style={{ display: 'grid', gap: 1 }}>
            <span style={{ display: 'flex', alignItems: 'baseline', gap: 6, flexWrap: 'wrap' }}>
              <span style={{ fontSize: 12, color: isNext ? 'var(--vs-text-1)' : isDone ? 'var(--vs-text-4)' : 'var(--vs-text-2)' }}>{step.title}</span>
              {isNext && <span style={{ fontSize: 10, color: 'var(--vs-accent-strong)' }}>{text('下一步', 'Next')}</span>}
              <Button type="link" size="small" onClick={step.run}
                style={{ padding: 0, height: 'auto', fontSize: 12, fontWeight: isNext ? 600 : undefined, color: isNext ? 'var(--vs-accent-strong)' : undefined }}>{step.action}</Button>
            </span>
            <span style={{ fontSize: 11, lineHeight: 1.5, color: 'var(--vs-text-5)' }}>{step.hint}</span>
          </div>
        </li>;
      })}
    </ol>
    {nextIndex < 0 && <div style={{ marginTop: 8, fontSize: 11, color: 'var(--vs-accent-strong)' }}>{text('五步都已完成，可以继续优化流程或查看运行观测。', 'All five steps are complete. Continue tuning or review run observability.')}</div>}
    <div style={{ marginTop: 8, fontSize: 11, color: 'var(--vs-text-5)' }}>
      {text('关闭后不再自动出现，可在「工具」菜单重新打开并查看完成进度。', 'After closing, reopen it from the Tools menu to review progress.')}
    </div>
  </aside>;
}
