import { lazy, Suspense, useEffect, useState } from 'react';
import { Button, Select, Space, Tag } from 'antd';
import { SecurityAccountBadge, useSecurityAccount } from '../services/security';
import { apiFetch } from '../services/apiClient';
import { production } from '../services/endpoints';
import { useI18n } from '../i18n/provider';
import ProductionPanel from '../components/ProductionPanel';
import ErrorBoundary from '../components/ErrorBoundary';

const DiagnosticsPanel = lazy(() => import('../components/DiagnosticsPanel'));
const StoragePanel = lazy(() => import('../components/StoragePanel'));
const SecurityAdminPanel = lazy(() => import('../components/SecurityAdminPanel'));

type ProductionView = 'operator' | 'stations' | 'deliveries' | 'monitor' | 'alarms' | 'parallel';
type Props = { runtimeOnly: boolean; initialView: ProductionView; stationId?: string; kiosk: boolean };

export default function ProductionShell({ runtimeOnly, initialView, stationId, kiosk }: Props) {
  const { enabled, user } = useSecurityAccount();
  const { t } = useI18n();
  const canAdmin = enabled ? user?.role === 'Administrator' : !runtimeOnly;
  const [activeStationId, setActiveStationId] = useState<string | undefined>(stationId);
  const [stations, setStations] = useState<Array<{ id: string; name: string }>>([]);

  useEffect(() => {
    setActiveStationId(stationId);
  }, [stationId]);

  useEffect(() => {
    const controller = new AbortController();
    void (async () => {
      try {
        const response = await apiFetch(production.stations, { signal: controller.signal });
        if (!response.ok) return;
        const data: unknown = await response.json();
        const rawList = Array.isArray(data)
          ? data
          : (typeof data === 'object' && data !== null && 'stations' in data && Array.isArray((data as { stations: unknown }).stations))
            ? (data as { stations: unknown[] }).stations
            : [];
        const list = rawList
          .filter((item): item is { stationId?: unknown; id?: unknown; displayName?: unknown; name?: unknown } => typeof item === 'object' && item !== null)
          .map((item) => {
            const id = typeof item.stationId === 'string' ? item.stationId : typeof item.id === 'string' ? item.id : '';
            const name = typeof item.displayName === 'string' ? item.displayName : typeof item.name === 'string' ? item.name : id;
            return { id, name };
          })
          .filter((item) => item.id.length > 0);
        if (!controller.signal.aborted) setStations(list);
      } catch {
        // 工位列表不可用时保持单工位默认行为。
      }
    })();
    return () => controller.abort();
  }, []);

  const handleStationChange = (nextStationId: string) => {
    setActiveStationId(nextStationId);
    if (typeof window === 'undefined') return;
    const params = new URLSearchParams(window.location.search);
    if (nextStationId && nextStationId !== 'default') params.set('stationId', nextStationId);
    else params.delete('stationId');
    const query = params.toString();
    const nextUrl = `${window.location.pathname}${query ? `?${query}` : ''}${window.location.hash}`;
    window.history.replaceState(null, '', nextUrl);
  };

  const openProductionConsole = () => {
    const params = new URLSearchParams();
    params.set('view', 'production');
    if (activeStationId && activeStationId !== 'default') params.set('stationId', activeStationId);
    const nextUrl = `${window.location.pathname}?${params.toString()}`;
    window.history.pushState(null, '', nextUrl);
    window.dispatchEvent(new PopStateEvent('popstate'));
  };

  const [diagnosticsOpen, setDiagnosticsOpen] = useState(false);
  const [storageOpen, setStorageOpen] = useState(false);
  const [securityOpen, setSecurityOpen] = useState(false);
  const currentStationName = stations.find((item) => item.id === (activeStationId ?? 'default'))?.name ?? activeStationId ?? 'default';

  return <>
    <ErrorBoundary variant="panel" scope={t('production.shell.scope')}>
      <ProductionPanel open onClose={() => undefined} embedded runtimeOnly={runtimeOnly} kiosk={kiosk}
        stationId={activeStationId} initialView={initialView}
        kioskStatus={kiosk ? <Space size="small" wrap>
          <Tag color="blue">{t('production.shell.kioskMode')}</Tag>
          <span>{t('production.shell.stationLabel')}: <strong>{currentStationName}</strong></span>
          <SecurityAccountBadge />
        </Space> : undefined}
        headerActions={!kiosk ? <>
          {stations.length > 1 && <Select
            size="small"
            aria-label={t('production.shell.stationLabel')}
            value={activeStationId ?? stations[0]?.id ?? 'default'}
            style={{ minWidth: 140 }}
            options={stations.map((item) => ({ value: item.id, label: item.name }))}
            onChange={handleStationChange}
          />}
          <Button onClick={openProductionConsole}>
            {t('production.shell.console')}
          </Button>
          {canAdmin && <Button onClick={() => setSecurityOpen(true)}>{t('production.shell.security')}</Button>}
          {canAdmin && <Button onClick={() => setStorageOpen(true)}>{t('production.shell.storage')}</Button>}
          <Button type="primary" ghost onClick={() => setDiagnosticsOpen(true)}>{t('production.shell.diagnostics')}</Button>
          <SecurityAccountBadge />
        </> : undefined} />
    </ErrorBoundary>
    {!kiosk && diagnosticsOpen && <ErrorBoundary variant="panel" scope={t('production.shell.diagnosticsScope')} onDismiss={() => setDiagnosticsOpen(false)}>
      <Suspense fallback={<div className="panel-loading" role="status" aria-live="polite"><span className="panel-loading-label">{t('production.shell.diagnosticsLoading')}</span></div>}>
        <DiagnosticsPanel open={diagnosticsOpen} onClose={() => setDiagnosticsOpen(false)} />
      </Suspense>
    </ErrorBoundary>}
    {!kiosk && canAdmin && storageOpen && <ErrorBoundary variant="panel" scope={t('production.shell.storageScope')} onDismiss={() => setStorageOpen(false)}>
      <Suspense fallback={<div className="panel-loading" role="status" aria-live="polite"><span className="panel-loading-label">{t('production.shell.storageLoading')}</span></div>}>
        <StoragePanel open={storageOpen} onClose={() => setStorageOpen(false)} />
      </Suspense>
    </ErrorBoundary>}
    {!kiosk && canAdmin && securityOpen && <ErrorBoundary variant="panel" scope={t('production.shell.securityScope')} onDismiss={() => setSecurityOpen(false)}>
      <Suspense fallback={<div className="panel-loading" role="status" aria-live="polite"><span className="panel-loading-label">{t('production.shell.securityLoading')}</span></div>}>
        <SecurityAdminPanel open={securityOpen} onClose={() => setSecurityOpen(false)} />
      </Suspense>
    </ErrorBoundary>}
  </>;
}
