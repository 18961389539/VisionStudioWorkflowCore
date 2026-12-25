import { lazy, Suspense, useCallback, useEffect, useState } from 'react';
import { Button, Select, Space, Tag } from 'antd';
import { SecurityAccountBadge, useSecurityAccount } from '../services/security';
import {
  canAccessStation,
  getCachedStations,
  loadStationsOnDemand,
  validateStationId,
  type StationSummary,
} from '../services/stationCatalog';
import { useI18n } from '../i18n/provider';
import ProductionPanel from '../components/ProductionPanel';
import ErrorBoundary from '../components/ErrorBoundary';
import { AccessibilityToolbar } from '../components/AccessibilityToolbar';

const DiagnosticsPanel = lazy(() => import('../components/DiagnosticsPanel'));
const StoragePanel = lazy(() => import('../components/StoragePanel'));
const SecurityAdminPanel = lazy(() => import('../components/SecurityAdminPanel'));

type ProductionView = 'operator' | 'stations' | 'deliveries' | 'monitor' | 'alarms' | 'parallel';
type Props = { runtimeOnly: boolean; initialView: ProductionView; stationId?: string; kiosk: boolean };

export default function ProductionShell({ runtimeOnly, initialView, stationId, kiosk }: Props) {
  const { enabled, user } = useSecurityAccount();
  const { t } = useI18n();
  const canAdmin = enabled ? user?.role === 'Administrator' : !runtimeOnly;
  const safeInitialStationId = canAccessStation(stationId, user, enabled) ? validateStationId(stationId) : undefined;
  const [activeStationId, setActiveStationId] = useState<string | undefined>(safeInitialStationId);
  const [stations, setStations] = useState<StationSummary[]>(() => getCachedStations());

  useEffect(() => {
    const next = canAccessStation(stationId, user, enabled) ? validateStationId(stationId) : undefined;
    setActiveStationId(next);
  }, [stationId, user, enabled]);

  const ensureStationsLoaded = useCallback(async (signal?: AbortSignal) => {
    if (kiosk) return;
    const list = await loadStationsOnDemand({ signal });
    if (!signal?.aborted && list.length > 0) setStations(list);
  }, [kiosk]);

  useEffect(() => {
    if (kiosk || initialView !== 'stations') return;
    const controller = new AbortController();
    void ensureStationsLoaded(controller.signal);
    return () => controller.abort();
  }, [kiosk, initialView, ensureStationsLoaded]);

  const handleStationChange = (nextStationId: string) => {
    const valid = validateStationId(nextStationId);
    if (!valid || !canAccessStation(valid, user, enabled)) return;
    setActiveStationId(valid);
    if (typeof window === 'undefined') return;
    const params = new URLSearchParams(window.location.search);
    if (valid !== 'default') params.set('stationId', valid);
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
  const selectOptions = stations.length > 0
    ? stations.map((item) => ({ value: item.id, label: item.name }))
    : [{ value: activeStationId ?? 'default', label: currentStationName }];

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
          <Select
            size="small"
            aria-label={t('production.shell.stationLabel')}
            value={activeStationId ?? stations[0]?.id ?? 'default'}
            style={{ minWidth: 140 }}
            options={selectOptions}
            onOpenChange={(isOpen) => {
              if (isOpen) void ensureStationsLoaded();
            }}
            onChange={handleStationChange}
          />
          <Button onClick={openProductionConsole}>
            {t('production.shell.console')}
          </Button>
          {canAdmin && <Button onClick={() => setSecurityOpen(true)}>{t('production.shell.security')}</Button>}
          {canAdmin && <Button onClick={() => setStorageOpen(true)}>{t('production.shell.storage')}</Button>}
          <Button type="primary" ghost onClick={() => setDiagnosticsOpen(true)}>{t('production.shell.diagnostics')}</Button>
          <AccessibilityToolbar compact />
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
