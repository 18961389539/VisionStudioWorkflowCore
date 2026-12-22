import { useEffect, useState } from 'react';
import { useI18n } from '../i18n/provider';
import { cameras as cameraEndpoints } from '../services/endpoints';

/**
 * 实时预览缩略图：自己持有 500 ms tick。
 * 此前 tick 是 CameraPanel 的 state，一次 setState 就让整个面板（含媒体库表格与 6 个标签页的
 * items 数组）每 500 ms 重建一次；抽出来后只有 <img> 自己重渲染。
 */
export default function CameraPreviewThumb({ cameraId }: { cameraId: string }) {
  const { t } = useI18n();
  // 初值取时间戳：重新开始采集时组件会重新挂载，递增序号会从 0 重来而命中浏览器缓存，
  // 结果就是"刚启动却显示上一轮的旧帧"。
  const [tick, setTick] = useState(() => Date.now());
  useEffect(() => {
    const timer = window.setInterval(() => setTick((value) => value + 1), 500);
    return () => window.clearInterval(timer);
  }, []);
  return <img
    key={`${cameraId}-${tick}`}
    src={cameraEndpoints.preview(cameraId, `maxWidth=960&quality=78&t=${tick}`)}
    alt={t('camera.previewAlt', { id: cameraId })}
    onError={(event) => { event.currentTarget.style.opacity = '0.25'; }}
    onLoad={(event) => { event.currentTarget.style.opacity = '1'; }}
  />;
}
