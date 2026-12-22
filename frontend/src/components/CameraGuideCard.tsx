import { useState } from 'react';
import { Button, Tag } from 'antd';
import type { CameraDescriptor } from '../domain/types';
import type { MessageKey } from '../i18n';
import { useI18n } from '../i18n/provider';

export const CAMERA_GUIDE_DISMISSED_KEY = 'visionstudio.camera.guide.dismissed';

type Props = {
  cameras: CameraDescriptor[];
  selected?: CameraDescriptor;
  selectedId: string;
  busy?: string;
  onSelectTab: (tab: string) => void;
  onOpen: (cameraId: string) => void;
  onStart: (cameraId: string) => void;
};

/** 接相机首日引导：每一步都用真实状态判定，不做手动勾选。 */
export default function CameraGuideCard({ cameras, selected, selectedId, busy, onSelectTab, onOpen, onStart }: Props) {
  const { t } = useI18n();
  const [guideDismissed, setGuideDismissed] = useState(() => {
    try { return window.localStorage.getItem(CAMERA_GUIDE_DISMISSED_KEY) === '1'; } catch { return false; }
  });

  const guideSteps: { titleKey: MessageKey; hintKey: MessageKey; done: boolean }[] = [
    { titleKey: 'camera.guide.step.register', hintKey: 'camera.guide.hint.register', done: cameras.length > 0 },
    { titleKey: 'camera.guide.step.open', hintKey: 'camera.guide.hint.open', done: Boolean(selected && selected.state !== 'Closed' && selected.state !== 'Faulted') },
    { titleKey: 'camera.guide.step.start', hintKey: 'camera.guide.hint.start', done: Boolean(selected && ['Running', 'WaitingTrigger', 'Starting'].includes(selected.acquisition.acquisitionState)) },
    { titleKey: 'camera.guide.step.frame', hintKey: 'camera.guide.hint.frame', done: Boolean(selected && selected.acquisition.lastSequence > 0) }
  ];
  const guideNext = guideSteps.findIndex((step) => !step.done);
  const guideActionLabel = guideNext === 0 ? t('camera.guide.action.register')
    : guideNext === 1 ? t('camera.guide.action.open')
      : guideNext === 2 ? t('camera.guide.action.start')
        : t('camera.guide.action.preview');
  const guideBusy = guideNext === 1 ? busy === `${selectedId}:open` : guideNext === 2 ? busy === `${selectedId}:start` : false;
  const runGuideAction = () => {
    if (guideNext === 0) { onSelectTab('registration'); return; }
    if (guideNext === 1 && selected) { onOpen(selected.id); return; }
    if (guideNext === 2 && selected) { onStart(selected.id); return; }
    onSelectTab('acquisition');
  };
  const dismissGuide = () => {
    setGuideDismissed(true);
    try { window.localStorage.setItem(CAMERA_GUIDE_DISMISSED_KEY, '1'); } catch { /* 本地存储不可用不影响操作 */ }
  };
  const reopenGuide = () => {
    setGuideDismissed(false);
    try { window.localStorage.removeItem(CAMERA_GUIDE_DISMISSED_KEY); } catch { /* 忽略 */ }
  };

  return guideDismissed
    ? <Button size="small" type="link" style={{ padding: 0, marginBottom: 8 }}
      onClick={reopenGuide}>{t('camera.guide.reopen')}</Button>
    : <section className="camera-onboarding" aria-label={t('camera.guide.title')}>
      <div className="camera-onboarding-head">
        <strong>{t('camera.guide.title')}</strong>
        <Button type="text" size="small" aria-label={t('camera.guide.dismiss')}
          style={{ flex: 'none', width: 22, height: 22, padding: 0, color: 'var(--vs-text-5)' }} onClick={dismissGuide}>×</Button>
      </div>
      <ol>
        {guideSteps.map((step, index) => <li key={step.titleKey}
          data-done={step.done ? 'true' : 'false'} data-current={index === guideNext ? 'true' : 'false'}>
          <span className="camera-onboarding-index" aria-hidden="true">{step.done ? '✓' : index + 1}</span>
          <div>
            <strong>{t(step.titleKey)}</strong>
            <span>{t(step.hintKey)}</span>
          </div>
        </li>)}
      </ol>
      <div className="camera-onboarding-actions">
        {guideNext >= 0
          ? <Button size="small" type="primary" loading={guideBusy}
            disabled={(guideNext === 1 || guideNext === 2) && !selected}
            onClick={runGuideAction}>{guideActionLabel}</Button>
          : <Tag color="green">{t('camera.guide.done')}</Tag>}
      </div>
    </section>;
}
