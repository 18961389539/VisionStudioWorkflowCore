import { Alert, Button, Space, Tag } from 'antd';
import { useEffect, useState } from 'react';
import { useI18n } from '../i18n/provider';
import type { MonitorConnectionInfo } from '../hooks/useMonitorStream';
import type { NetworkStatus } from '../hooks/useNetworkStatus';

export function DataFreshnessIndicator({
  lastUpdatedAt,
  stale,
}: {
  lastUpdatedAt?: Date;
  stale: boolean;
}) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [now, setNow] = useState(() => Date.now());

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1_000);
    return () => window.clearInterval(timer);
  }, []);

  const ageSec = lastUpdatedAt ? Math.max(0, Math.floor((now - lastUpdatedAt.getTime()) / 1_000)) : null;
  const ageLabel = ageSec === null
    ? text('未读取', 'No data')
    : ageSec < 2
      ? text('刚刚', 'just now')
      : text(`${ageSec}秒前`, `${ageSec}s ago`);

  return (
    <Space size={6} data-testid="data-freshness-indicator" aria-live="polite">
      <Tag color={stale ? 'red' : 'green'} style={{ marginInlineEnd: 0, fontWeight: 600 }}>
        <span aria-hidden="true">{stale ? '⚠ ' : '● '}</span>
        {stale ? text('已过期 [STALE]', 'Stale [STALE]') : text('实时 [LIVE]', 'Live [LIVE]')}
      </Tag>
      <strong style={{ fontVariantNumeric: 'tabular-nums' }}>
        {lastUpdatedAt ? `${lastUpdatedAt.toLocaleTimeString(dateLocale)} (${ageLabel})` : '—'}
      </strong>
    </Space>
  );
}

export function SignalRStatusBadge({
  connection,
  onReconnect,
}: {
  connection: MonitorConnectionInfo;
  onReconnect?: () => void;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);

  const meta = (() => {
    switch (connection.state) {
      case 'connected':
        return { color: 'green', icon: '●', code: 'WS-OK', label: text('推送已连接', 'Stream connected') };
      case 'connecting':
        return { color: 'processing', icon: '◌', code: 'WS-INIT', label: text('正在连接推送', 'Connecting stream') };
      case 'reconnecting':
        return {
          color: 'orange',
          icon: '↻',
          code: `WS-RETRY#${connection.retryAttempt}`,
          label: text(`重连中 (第${connection.retryAttempt}次)`, `Reconnecting (#${connection.retryAttempt})`),
        };
      case 'disconnected':
      default:
        return { color: 'red', icon: '✕', code: 'WS-DOWN', label: text('推送已断开', 'Stream disconnected') };
    }
  })();

  return (
    <Space size={4} data-testid="signalr-status-badge">
      <Tag color={meta.color} style={{ marginInlineEnd: 0, fontWeight: 600 }}>
        <span aria-hidden="true">{meta.icon} </span>
        <span>{meta.label}</span>
        <span style={{ opacity: 0.85, marginLeft: 4, fontFamily: 'ui-monospace, monospace' }}>[{meta.code}]</span>
      </Tag>
      {(connection.state === 'reconnecting' || connection.state === 'disconnected') && onReconnect && (
        <Button size="small" onClick={onReconnect}>{text('立即重连', 'Reconnect')}</Button>
      )}
    </Space>
  );
}

export function ConnectionStatusBanner({
  network,
  signalr,
  stale,
  lastUpdatedAt,
  error,
  onRefresh,
  onReconnect,
}: {
  network: NetworkStatus;
  signalr?: MonitorConnectionInfo;
  stale: boolean;
  lastUpdatedAt?: Date;
  error?: string;
  onRefresh?: () => void;
  onReconnect?: () => void;
}) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);

  if (!network.online) {
    return (
      <Alert
        data-testid="network-offline-banner"
        type="error"
        showIcon
        role="alert"
        aria-live="assertive"
        title={text('⚠ 网络已断开 (OFFLINE) · 当前仅展示缓存数据', '⚠ Network offline (OFFLINE) · Showing cached data only')}
        description={text(
          `断网开始时间：${network.offlineSince?.toLocaleTimeString(dateLocale) ?? '未知'}。已禁用远程控制操作，恢复网络后将自动重连。`,
          `Offline since ${network.offlineSince?.toLocaleTimeString(dateLocale) ?? 'unknown'}. Remote control actions are disabled until connectivity returns.`
        )}
      />
    );
  }

  if (signalr && (signalr.state === 'reconnecting' || signalr.state === 'disconnected')) {
    return (
      <Alert
        data-testid="signalr-reconnect-banner"
        type="warning"
        showIcon
        role="status"
        aria-live="polite"
        title={
          signalr.state === 'reconnecting'
            ? text(`↻ SignalR 实时推送重连中（第 ${signalr.retryAttempt} 次尝试）`, `↻ SignalR stream reconnecting (attempt #${signalr.retryAttempt})`)
            : text('✕ SignalR 实时推送已断开', '✕ SignalR stream disconnected')
        }
        description={text(
          '页面已降级为定时轮询兜底；如长时间未恢复，可点击右侧按钮手动重连。',
          'Falling back to periodic polling; click reconnect if the stream does not recover.'
        )}
        action={onReconnect ? <Button size="small" onClick={onReconnect}>{text('立即重连', 'Reconnect')}</Button> : undefined}
      />
    );
  }

  if (stale) {
    return (
      <Alert
        data-testid="production-stale-banner"
        type="error"
        showIcon
        role="alert"
        aria-live="assertive"
        title={text('⚠ 生产数据已过期 [STALE]（网络异常或读取超时）', '⚠ Production data is stale [STALE] (network issue or read timeout)')}
        description={text(
          `以下数值为 ${lastUpdatedAt?.toLocaleTimeString(dateLocale) ?? '未知时间'} 的最后一次成功读数，并非当前实时产量。${error ?? ''}`,
          `Values shown are from the last successful read at ${lastUpdatedAt?.toLocaleTimeString(dateLocale) ?? 'unknown'}, not live data. ${error ?? ''}`
        )}
        action={onRefresh ? <Button size="small" onClick={onRefresh}>{text('立即刷新', 'Refresh now')}</Button> : undefined}
      />
    );
  }

  return null;
}
