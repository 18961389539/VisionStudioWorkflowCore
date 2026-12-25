import { lazy, Suspense, useEffect, useState } from 'react';
import { Alert, Button } from 'antd';
import { apiJson } from './services/apiClient';
import { apiUrl } from './services/endpoints';
import { useSecurityAccount } from './services/security';
import { useI18n } from './i18n/provider';
import ErrorBoundary from './components/ErrorBoundary';

const EditorShell = lazy(() => import('./editor/EditorShell'));
const ProductionShell = lazy(() => import('./editor/ProductionShell'));
const ProductionPage = lazy(() => import('./pages/production/ProductionPage'));
const MetrologyPage = lazy(() => import('./pages/metrology/MetrologyPage'));
const SpcDashboard = lazy(() => import('./components/SpcDashboard'));
const OpticalTuningWorkspace = lazy(() => import('./components/OpticalTuningWorkspace'));
const FailureAnalysisCenter = lazy(() => import('./components/FailureAnalysisCenter'));
const AcceptanceReportPanel = lazy(() => import('./components/AcceptanceReportPanel'));
const CommercialDeliveryPanel = lazy(() => import('./components/CommercialDeliveryPanel'));
const EngineeringTemplatePanel = lazy(() => import('./components/EngineeringTemplatePanel'));

function LoadingView() {
  const { t } = useI18n();
  return <div className="panel-loading" role="status" aria-live="polite">
    <span className="panel-loading-label">{t('app.loadingView')}</span>
  </div>;
}

type HostState = { runtimeOnly: boolean; error?: never } | { error: string; runtimeOnly?: never };

function HostView({ view, stationId, kiosk }: { view: string | null; stationId?: string; kiosk: boolean }) {
  const { enabled, user } = useSecurityAccount();
  const { t } = useI18n();
  const [host, setHost] = useState<HostState>();
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setHost(undefined);
    apiJson(apiUrl('host-mode'), {
      signal: controller.signal, timeoutMs: 15_000, errorLabel: 'Host-mode request failed',
      parse: (raw) => {
        if (typeof raw !== 'object' || raw === null || !('runtimeOnly' in raw) || typeof raw.runtimeOnly !== 'boolean')
          throw new Error('Invalid host-mode response: expected runtimeOnly to be a boolean');
        return raw.runtimeOnly;
      },
    }).then((runtimeOnly) => {
      if (!controller.signal.aborted) setHost({ runtimeOnly });
    }).catch((error: unknown) => {
      if (!controller.signal.aborted)
        setHost({ error: error instanceof Error ? error.message : 'Host-mode request failed' });
    });
    return () => controller.abort();
  }, [attempt]);

  if (!host) return <LoadingView />;
  if (host.error !== undefined) return <Alert type="error" showIcon title={t('app.hostModeUnavailable')}
    description={host.error} action={<Button onClick={() => setAttempt((value) => value + 1)}>{t('app.retryHostMode')}</Button>} />;
  const productionViews = new Set(['operator', 'stations', 'deliveries', 'monitor', 'alarms', 'parallel']);
  const production = host.runtimeOnly || (enabled && user?.role === 'Operator') || (view !== null && productionViews.has(view));
  const initialView = (view !== null && productionViews.has(view) ? view : 'operator') as
    'operator' | 'stations' | 'deliveries' | 'monitor' | 'alarms' | 'parallel';
  return <ErrorBoundary key={production ? 'production' : 'editor'}>
    <Suspense fallback={<LoadingView />}>
      {production
        ? <ProductionShell runtimeOnly={host.runtimeOnly} initialView={initialView}
          stationId={stationId} kiosk={kiosk} />
        : <EditorShell />}
    </Suspense>
  </ErrorBoundary>;
}

export default function App() {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [search, setSearch] = useState(() => window.location.search);
  useEffect(() => {
    const onPopState = () => setSearch(window.location.search);
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, []);
  const query = new URLSearchParams(search);
  const view = query.get('view');
  const stationId = view === 'stations' ? undefined : (query.get('stationId') ?? undefined);
  const kiosk = ['1', 'true'].includes(query.get('kiosk') ?? '') && view !== 'stations';
  if (view === 'production') return <ErrorBoundary variant="panel" scope="Production">
    <Suspense fallback={<LoadingView />}>
      <ProductionPage stationId={stationId} kiosk={kiosk} />
    </Suspense>
  </ErrorBoundary>;
  if (view === 'spc') return <ErrorBoundary variant="panel" scope={text('SPC 看板', 'SPC dashboard')}>
    <Suspense fallback={<LoadingView />}><SpcDashboard open onClose={() => undefined} embedded /></Suspense>
  </ErrorBoundary>;
  if (view === 'metrology') return <ErrorBoundary variant="panel" scope={text('计量中心', 'Metrology')}>
    <Suspense fallback={<LoadingView />}><MetrologyPage /></Suspense>
  </ErrorBoundary>;
  if (view === 'optical-tuning') return <ErrorBoundary variant="panel" scope={text('多光源自动调试', 'Optical tuning')}>
    <Suspense fallback={<LoadingView />}><OpticalTuningWorkspace open embedded /></Suspense>
  </ErrorBoundary>;
  if (view === 'failure-analysis') return <ErrorBoundary variant="panel" scope={text('检测失败分析中心', 'Failure analysis center')}>
    <Suspense fallback={<LoadingView />}><FailureAnalysisCenter open embedded /></Suspense>
  </ErrorBoundary>;
  if (view === 'acceptance-report') return <ErrorBoundary variant="panel" scope={text('客户验收报告', 'Acceptance report')}>
    <Suspense fallback={<LoadingView />}><AcceptanceReportPanel open embedded /></Suspense>
  </ErrorBoundary>;
  if (view === 'commercial-delivery') return <ErrorBoundary variant="panel" scope={text('商业交付与授权', 'Commercial delivery')}>
    <Suspense fallback={<LoadingView />}><CommercialDeliveryPanel /></Suspense>
  </ErrorBoundary>;
  if (view === 'engineering-templates') return <ErrorBoundary variant="panel" scope={text('工程模板', 'Engineering templates')}>
    <Suspense fallback={<LoadingView />}><EngineeringTemplatePanel /></Suspense>
  </ErrorBoundary>;
  return <HostView view={view} stationId={stationId} kiosk={kiosk} />;
}
