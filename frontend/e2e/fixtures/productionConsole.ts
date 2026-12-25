import { expect, type Page, type Response, type Route } from '@playwright/test';

export const AUTH_DISABLED = { enabled: false, bootstrapRequired: false, autoLogin: false };

export const FIXED_HASH_A = 'a'.repeat(64);
export const FIXED_HASH_C = 'c'.repeat(64);

export const FIXED_STOPPED_STATUS = {
  state: 'Stopped',
  productionLocked: false,
  jobId: 'job-1',
  lockedJobVersion: 1,
  lockedWorkflowHash: 'workflow-hash-1',
  lockedDependencyManifestHash: 'dependency-hash-1',
  cycleCount: 12,
  okCount: 10,
  ngCount: 2,
  errorCount: 1,
  consecutiveFailures: 0,
  watchdogTrips: 0,
  lastDurationMs: 42.5,
  ptpGuard: null,
  synchronizationGuard: null,
};

export const FIXED_RUNNING_STATUS = {
  ...FIXED_STOPPED_STATUS,
  state: 'Running',
  productionLocked: true,
  lockedJobVersion: 7,
  startedAt: '2026-11-23T04:00:00Z',
};

export const FIXED_PRODUCTION_CONFIG = {
  jobId: 'job-1',
  autoStart: false,
  cycleDelayMs: 25,
  maxCycleMs: 15000,
  maxConsecutiveFailures: 3,
  autoRecover: true,
  recoveryDelayMs: 1000,
  stopTimeoutMs: 5000,
  maxRecoveryAttempts: 3,
  ptpDriftGuardEnabled: true,
  ptpGuardWindowRuns: 20,
  ptpGuardMinimumEvidenceRuns: 5,
  ptpGuardMinimumReadyRate: 0.99,
  ptpGuardCheckEveryCycles: 10,
  ptpGuardFaultOnMasterClockChange: true,
  synchronizationHealthGuardEnabled: true,
  synchronizationGuardWindowRuns: 20,
  synchronizationGuardMinimumEvidenceRuns: 5,
  synchronizationGuardMaximumFailureRate: 0.05,
  synchronizationGuardMaximumFrameTimeoutRate: 0.05,
  synchronizationGuardMaxConsecutiveFailures: 2,
  synchronizationGuardMaxConsecutiveSkewViolations: 3,
  synchronizationGuardMaximumNativeFrameLossRate: 0.005,
  synchronizationGuardMaximumBufferUnderruns: 0,
  synchronizationGuardMaximumResynchronizations: 0,
  synchronizationGuardMaximumSequenceGapRate: 0.01,
  synchronizationGuardCheckEveryCycles: 5,
  synchronizationGuardUnhealthyChecksToFault: 2,
  synchronizationGuardHealthyChecksToRecover: 3,
  synchronizationGuardRecoveryTimeoutMs: 30000,
};

export const FIXED_ALARM = {
  id: 'alarm-1',
  code: 'PROD-FAULTED',
  severity: 'Critical',
  source: 'ProductionRuntime',
  message: 'Camera disconnected',
  active: true,
  acknowledged: false,
  raisedAt: '2026-11-13T08:00:00+00:00',
};

export const FIXED_RECENT_ALARMS = Array.from({ length: 8 }, (_, index) => ({
  ...FIXED_ALARM,
  id: `recent-${index}`,
  code: `RECOVERED-${index}`,
  active: false,
  acknowledged: true,
}));

export const FIXED_JOBS = [
  {
    id: 'job-1',
    name: 'Inspection Recipe A',
    publishedVersion: 1,
    versions: [{ version: 1, workflowHash: FIXED_HASH_A }],
  },
];

export const FIXED_DELIVERY_RECEIPT = {
  id: 'delivery-1',
  stationId: 'line-a',
  jobId: 'job-1',
  jobName: 'Inspection Recipe A',
  sourceVersion: 8,
  localVersion: 3,
  workflowHash: FIXED_HASH_C,
  receivedAt: '2026-11-23T04:00:00Z',
  requiresValidation: false,
  jobUpdatedAt: '2026-11-23T04:00:01.0000001Z',
  publishedVersion: 2,
};

export const FIXED_PREVIEW_PNG = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR1sAAAAASUVORK5CYII=',
  'base64'
);

export type ProductionFixtureOptions = {
  runtimeOnly?: boolean;
  emptyAlarms?: boolean;
  emptyStations?: boolean;
  emptyDeliveries?: boolean;
  statusError?: { status: number; detail: string } | null;
  statusDelayMs?: number;
  deliveriesDelayMs?: number;
  deferDeliveries?: boolean;
  initialStatus?: typeof FIXED_STOPPED_STATUS;
};

export async function createProductionConsoleFixture(
  page: Page,
  options: ProductionFixtureOptions = {}
) {
  let runtimeOnly = options.runtimeOnly ?? true;
  let networkOffline = false;
  let statusError = options.statusError ?? null;
  let statusDelayMs = options.statusDelayMs ?? 0;
  let deliveriesDelayMs = options.deliveriesDelayMs ?? 0;
  let deliveriesGate: Promise<void> | null = null;
  let resolveDeliveriesGate: (() => void) | null = null;
  if (options.deferDeliveries) {
    deliveriesGate = new Promise<void>((resolve) => {
      resolveDeliveriesGate = resolve;
    });
  }
  let currentStatus: typeof FIXED_STOPPED_STATUS = { ...(options.initialStatus ?? FIXED_STOPPED_STATUS) };
  let acknowledged = false;
  let emptyAlarms = options.emptyAlarms ?? false;
  let layout = { title: null as string | null, widgets: ['Result', 'Counts', 'Timing'] };
  let layoutRevision = '"layout-1"';
  let jobs = structuredClone(FIXED_JOBS);
  let deliveries = options.emptyDeliveries ? [] : [structuredClone(FIXED_DELIVERY_RECEIPT)];
  let stations: Record<string, unknown>[] = [];
  let latestRollouts: Record<string, unknown>[] = [];
  let rolloutBatches: Record<string, unknown>[] = [];
  let latestRolloutsError: { status: number; detail: string } | null = null;
  let retainedNg = false;
  const maturityAcknowledgements: boolean[] = [];
  const rolloutRequests: unknown[] = [];

  const fulfillWithDelay = async (route: Route, delayMs: number, handler: () => Promise<void>) => {
    if (delayMs > 0) {
      await new Promise((resolve) => setTimeout(resolve, delayMs));
    }
    await handler();
  };

  await page.route('**/api/**', async (route) => {
    const url = new URL(route.request().url());
    const path = url.pathname;
    const method = route.request().method();

    if (networkOffline && (path.endsWith('/production/status') || path.endsWith('/alarms/summary') || path.endsWith('/alarms'))) {
      return route.abort('internetdisconnected');
    }

    if (path.endsWith('/auth/status')) {
      return route.fulfill({ json: AUTH_DISABLED });
    }
    if (path.endsWith('/host-mode')) {
      return route.fulfill({ json: { runtimeOnly } });
    }
    if (path.endsWith('/production/operator-layout/job-1')) {
      if (method === 'PUT') {
        layout = route.request().postDataJSON();
        layoutRevision = layout.title ? '"layout-2"' : '"layout-1"';
      }
      return route.fulfill({ json: layout, headers: { ETag: layoutRevision } });
    }
    if (path.endsWith('/production/status')) {
      return fulfillWithDelay(route, statusDelayMs, async () => {
        if (statusError) {
          await route.fulfill({ status: statusError.status, json: { detail: statusError.detail } });
          return;
        }
        await route.fulfill({ json: currentStatus });
      });
    }
    if (path.endsWith('/production/stop') && method === 'POST') {
      currentStatus = { ...currentStatus, state: 'Stopped', productionLocked: false };
      return route.fulfill({ json: currentStatus });
    }
    if (path.endsWith('/production/config')) {
      return route.fulfill({ json: FIXED_PRODUCTION_CONFIG, headers: { ETag: '"runtime-config"' } });
    }
    if (path.endsWith('/production/device-actions/pending')) {
      return route.fulfill({ status: 204, body: '' });
    }
    if (path.endsWith('/jobs')) {
      return route.fulfill({ json: jobs });
    }
    if (path.endsWith('/alarms/summary')) {
      if (emptyAlarms) {
        return route.fulfill({ json: { activeCount: 0, criticalCount: 0, latestActiveMessage: null, pendingCount: 0 } });
      }
      return route.fulfill({
        json: {
          activeCount: 1,
          criticalCount: 1,
          latestActiveMessage: FIXED_ALARM.message,
          pendingCount: acknowledged ? 0 : 1,
        },
      });
    }
    if (path.endsWith('/alarms')) {
      if (emptyAlarms) {
        return route.fulfill({ headers: { 'X-Total-Count': '0' }, json: [] });
      }
      const active = [{ ...FIXED_ALARM, acknowledged }];
      const matching = url.searchParams.has('pendingOnly')
        ? active.filter((item) => !item.acknowledged)
        : url.searchParams.has('activeOnly')
          ? active
          : [...FIXED_RECENT_ALARMS, ...active];
      const skip = Number(url.searchParams.get('skip') ?? '0');
      const take = Number(url.searchParams.get('take') ?? '8');
      return route.fulfill({
        headers: { 'X-Total-Count': String(matching.length) },
        json: matching.slice(skip, skip + take),
      });
    }
    if (path.endsWith('/alarms/alarm-1/ack') && method === 'POST') {
      acknowledged = true;
      return route.fulfill({ json: { ...FIXED_ALARM, acknowledged: true } });
    }
    if (path.endsWith('/production/stations')) {
      return route.fulfill({ json: stations });
    }
    if (path.endsWith('/production/recipe-rollouts/latest-by-station')) {
      if (latestRolloutsError) {
        return route.fulfill({ status: latestRolloutsError.status, json: { detail: latestRolloutsError.detail } });
      }
      return route.fulfill({ json: latestRollouts });
    }
    if (path.endsWith('/production/recipe-rollouts')) {
      if (method === 'GET') {
        return route.fulfill({ json: rolloutBatches });
      }
      const payload = route.request().postDataJSON();
      rolloutRequests.push(payload);
      const batch = {
        id: 'batch-1',
        jobId: 'job-1',
        jobName: jobs[0]?.name ?? 'Inspection Recipe A',
        sourceVersion: payload.sourceVersion,
        workflowHash: payload.workflowHash,
        createdAt: '2026-11-23T04:00:00Z',
        stations: [
          { stationId: 'a', stationName: 'Station A', outcome: 'Received', localVersion: 7 },
          { stationId: 'b', stationName: 'Station B', outcome: 'Unconfirmed', detail: 'timeout' },
        ],
      };
      rolloutBatches = [batch];
      return route.fulfill({ json: batch });
    }
    if (path.endsWith('/production/recipe-deliveries')) {
      if (deliveriesGate) {
        await deliveriesGate;
      }
      return fulfillWithDelay(route, deliveriesDelayMs, async () => {
        await route.fulfill({ json: deliveries });
      });
    }
    if (path.endsWith('/production/recipe-deliveries/delivery-1/publish') && method === 'POST') {
      const request = route.request().postDataJSON();
      maturityAcknowledgements.push(Boolean(request.acknowledgeMaturityNodes));
      if (!request.acknowledgeMaturityNodes) {
        return route.fulfill({
          status: 409,
          json: {
            code: 'NODE_MATURITY_ACK_REQUIRED',
            findings: [{ nodeId: 'n1', nodeType: 'measure.thread', reason: 'Field verification required' }],
          },
        });
      }
      if (deliveries[0]) {
        deliveries[0].publishedVersion = deliveries[0].localVersion;
      }
      return route.fulfill({ json: { id: 'job-1', publishedVersion: deliveries[0]?.localVersion ?? 3 } });
    }
    if (path.endsWith('/production/operator-preview')) {
      const ngOnly = url.searchParams.get('ngOnly') === 'true';
      if (ngOnly && !retainedNg) return route.fulfill({ status: 204 });
      return route.fulfill({
        json: ngOnly
          ? { runId: 'ng-run', jobVersion: 7, startedAt: '2026-11-23T04:00:30Z', disposition: 'NG' }
          : { runId: 'image-run', jobVersion: 7, startedAt: '2026-11-23T04:01:00Z', disposition: 'OK' },
      });
    }
    if (/\/api\/traces\/(image-run|ng-run)\/preview$/.test(path)) {
      return route.fulfill({ contentType: 'image/png', body: FIXED_PREVIEW_PNG });
    }
    if (method !== 'GET') return route.fulfill({ json: {} });
    return route.fulfill({ json: [] });
  });

  return {
    setRuntimeOnly(value: boolean) { runtimeOnly = value; },
    setNetworkOffline(value: boolean) { networkOffline = value; },
    setStatusError(err: { status: number; detail: string } | null) { statusError = err; },
    setStatusDelayMs(ms: number) { statusDelayMs = ms; },
    setDeliveriesDelayMs(ms: number) { deliveriesDelayMs = ms; },
    releaseDeliveries() {
      resolveDeliveriesGate?.();
      deliveriesGate = null;
      resolveDeliveriesGate = null;
    },
    setStatus(next: typeof FIXED_STOPPED_STATUS) { currentStatus = { ...next }; },
    setLayout(next: { title: string | null; widgets: string[] }) { layout = next; },
    setEmptyAlarms(value: boolean) { emptyAlarms = value; },
    setJobs(next: typeof FIXED_JOBS) { jobs = next; },
    setStations(next: Record<string, unknown>[]) { stations = next; },
    setLatestRollouts(next: Record<string, unknown>[]) { latestRollouts = next; },
    setLatestRolloutsError(err: { status: number; detail: string } | null) { latestRolloutsError = err; },
    setDeliveries(next: (typeof FIXED_DELIVERY_RECEIPT)[]) { deliveries = next; },
    setRetainedNg(value: boolean) { retainedNg = value; },
    getMaturityAcknowledgements: () => [...maturityAcknowledgements],
    getRolloutRequests: () => [...rolloutRequests],

    waitForResponse(pathPart: string | RegExp, method = 'GET'): Promise<Response> {
      return page.waitForResponse((response) => {
        const matchesPath = typeof pathPart === 'string'
          ? new URL(response.url()).pathname.endsWith(pathPart)
          : pathPart.test(new URL(response.url()).pathname);
        return matchesPath && response.request().method() === method;
      });
    },

    async gotoAndWaitReady(url: string) {
      const statusResponse = this.waitForResponse('/api/production/status');
      await page.goto(url);
      await statusResponse;
      if (!url.includes('spc') && !url.includes('stations') && !url.includes('deliveries')) {
        await expect(page.getByTestId('production-hero')).toBeVisible();
      }
    },
  };
}
