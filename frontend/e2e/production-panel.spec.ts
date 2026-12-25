import { test, expect } from '@playwright/test';
import {
  createProductionConsoleFixture,
  FIXED_HASH_A,
  FIXED_RUNNING_STATUS,
  FIXED_STOPPED_STATUS,
} from './fixtures/productionConsole';

test.describe('Production console (real browser)', () => {
  for (const [url, runtimeOnly] of [
    ['/', true],
    ['/?view=operator', false],
    ['/?view=operator&kiosk=1', false],
    ['/?view=spc', true],
  ] as const) {
    test(`${url} does not load editor modules, catalog APIs, or local drafts`, async ({ page }) => {
      await createProductionConsoleFixture(page, { runtimeOnly });
      const requested: string[] = [];
      page.on('request', (request) => requested.push(new URL(request.url()).pathname));
      await page.goto(url);
      if (url.includes('spc')) {
        await expect(page.locator('.spc-page')).toBeVisible();
      } else {
        await expect(page.getByTestId('operator-dashboard')).toBeVisible();
      }
      expect(requested.filter((path) => /EditorShell|useEditor|useRunController|appEditor|@xyflow/.test(path))).toEqual([]);
      expect(requested.filter((path) => /^\/api\/(catalog|plugins)$/.test(path))).toEqual([]);
      expect(await page.evaluate(() => Object.keys(localStorage).filter((key) => /draft|canvas-annotations|node-compact/i.test(key)))).toEqual([]);
    });
  }

  test('navigates from hero pending alarm to alarms tab, acknowledges, and preserves history pagination', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page);
    await fixture.gotoAndWaitReady('/');

    await expect(page.getByTestId('production-hero')).toHaveAttribute('data-status-fresh', 'true');
    await expect(page.getByTestId('operator-dashboard')).toBeVisible();
    await expect(page.getByTestId('production-active-alarms-alert')).toBeVisible();

    const pendingBtn = page.getByTestId('production-view-pending-alarms-btn');
    await expect(pendingBtn).toBeVisible();
    await pendingBtn.click();

    await expect(page.getByTestId('production-alarms-filter-pending')).toBeChecked();
    await expect(page.getByTestId('production-alarms-table').locator('[data-row-key="alarm-1"]')).toBeVisible();

    const ackResponse = fixture.waitForResponse('/api/alarms/alarm-1/ack', 'POST');
    await page.getByTestId('production-alarm-ack-alarm-1').click();
    await ackResponse;

    await expect(page.getByTestId('production-alarms-empty')).toBeVisible();
    await expect(pendingBtn).toHaveCount(0);

    const activeAlarmsRes = fixture.waitForResponse('/api/alarms');
    await page.getByTestId('production-alarms-filter-active-btn').click();
    await activeAlarmsRes;
    await expect(page.getByTestId('production-alarm-acked-alarm-1')).toBeVisible();

    const allAlarmsRes = fixture.waitForResponse('/api/alarms');
    await page.getByTestId('production-alarms-filter-all-btn').click();
    await allAlarmsRes;
    await expect(page.getByTestId('production-alarms-table').locator('[data-row-key="recent-0"]')).toBeVisible();
    await expect(page.getByTestId('production-alarms-table').locator('[data-row-key="alarm-1"]')).toHaveCount(0);

    const page2Res = fixture.waitForResponse('/api/alarms');
    await page.getByTitle('2', { exact: true }).click();
    await page2Res;
    await expect(page.getByTestId('production-alarm-acked-alarm-1')).toBeVisible();
  });

  test('acknowledges alarm from operator queue without losing active alarm summary', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page);
    await fixture.gotoAndWaitReady('/');

    const queue = page.getByTestId('operator-alarm-queue');
    await expect(queue).toBeVisible();

    const ackResponse = fixture.waitForResponse('/api/alarms/alarm-1/ack', 'POST');
    await page.getByTestId('operator-alarm-ack-alarm-1').click();
    await ackResponse;

    await expect(queue).toHaveCount(0);
    await expect(page.getByTestId('production-active-alarms-alert')).toBeVisible();
  });

  test('tracks station rollout progress and preserves station state when rollout history fails', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page, { runtimeOnly: false });
    const status = {
      stationId: 'line-a',
      state: 'Running',
      jobId: 'job-1',
      job: { name: 'Front Inspection', publishedVersion: 2, publishedWorkflowHash: 'old' },
      lockedVersion: 2,
      lockedWorkflowHash: 'old',
      activeAlarms: 0,
      pendingAlarms: 0,
    };
    fixture.setStations([
      {
        id: 'line-a',
        name: 'Line A',
        operatorUrl: 'https://example.com/?view=operator',
        connection: 'Online',
        versionCheck: 'NotConfigured',
        lastSeenAt: '2026-11-23T08:32:00Z',
        status,
        target: null,
      },
      {
        id: 'line-b',
        name: 'Line B',
        operatorUrl: 'https://example.com/?view=operator',
        connection: 'Offline',
        versionCheck: 'NotConfigured',
        status: null,
        target: null,
      },
    ]);
    fixture.setLatestRollouts([
      {
        batchId: 'batch-1',
        jobId: 'job-1',
        jobName: 'Front Inspection',
        sourceVersion: 3,
        workflowHash: FIXED_HASH_A,
        createdAt: '2026-11-23T08:31:00Z',
        delivery: { stationId: 'line-a', stationName: 'Line A', localVersion: 7, outcome: 'Received' },
      },
    ]);

    const stationsRes = fixture.waitForResponse('/api/production/stations');
    await page.goto('/?view=stations');
    await stationsRes;

    const overview = page.getByTestId('production-stations-overview');
    const rowA = overview.locator('[data-row-key="line-a"]');
    const rowB = overview.locator('[data-row-key="line-b"]');
    await expect(rowA).toBeVisible();
    await expect(rowB).toBeVisible();

    await overview.getByTestId('production-stations-search').fill('Front Inspection');
    await expect(rowB).toHaveCount(0);
    await expect(rowA).toBeVisible();

    status.job.publishedVersion = 7;
    status.job.publishedWorkflowHash = FIXED_HASH_A;
    const refresh1 = fixture.waitForResponse('/api/production/stations');
    await overview.getByTestId('production-stations-refresh-btn').click();
    await refresh1;
    await expect(rowA).toBeVisible();

    status.lockedVersion = 7;
    status.lockedWorkflowHash = FIXED_HASH_A;
    fixture.setLatestRolloutsError({ status: 503, detail: 'Station rollout service unavailable' });
    const refresh2 = fixture.waitForResponse('/api/production/recipe-rollouts/latest-by-station');
    await overview.getByTestId('production-stations-refresh-btn').click();
    await refresh2;

    await expect(overview.getByTestId('production-stations-rollout-error')).toBeVisible();
    await expect(rowA).toBeVisible();
  });

  test('configures operator layout title and widget order regardless of viewport size', async ({ page }) => {
    await page.setViewportSize({ width: 1024, height: 700 });
    const fixture = await createProductionConsoleFixture(page, { runtimeOnly: false });
    await fixture.gotoAndWaitReady('/?view=operator');

    await page.getByTestId('operator-configure-layout-btn').click();
    await expect(page.getByTestId('operator-layout-title-input')).toBeVisible();

    await page.getByTestId('operator-layout-title-input').fill('Front Line Vision');
    await page.getByTestId('operator-layout-move-up-Counts').click();

    const saveRes = fixture.waitForResponse('/api/production/operator-layout/job-1', 'PUT');
    await page.getByTestId('operator-layout-save-btn').click();
    await saveRes;

    await expect(page.getByTestId('operator-dashboard-title')).toHaveText('Front Line Vision');
    const widgetOrder = await page.locator('[data-widget]').evaluateAll((els) =>
      els.map((el) => el.getAttribute('data-widget'))
    );
    expect(widgetOrder).toEqual(['Counts', 'Result', 'Timing']);
  });

  test('station rollout dialog sends batch and re-selects pending stations', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page, { runtimeOnly: false });
    fixture.setStations(['a', 'b'].map((id) => ({
      id,
      name: `Station ${id.toUpperCase()}`,
      operatorUrl: `https://${id}.example/?view=operator`,
      connection: 'Online',
      versionCheck: 'NotConfigured',
      status: null,
      target: null,
      recipeDeliveryEnabled: true,
    })));
    let sourceVersion = 3;
    fixture.setJobs([
      {
        id: 'job-1',
        name: 'Inspection Recipe A',
        publishedVersion: sourceVersion,
        versions: [{ version: sourceVersion, workflowHash: FIXED_HASH_A }],
      },
    ]);

    const stationsRes = fixture.waitForResponse('/api/production/stations');
    await page.goto('/?view=stations');
    await stationsRes;

    await page.getByTestId('production-stations-rollout-btn').click();
    await expect(page.getByTestId('production-rollout-job-select')).toBeVisible();
    await page.getByTestId('production-rollout-job-select').click();
    await page.locator('.ant-select-item-option').first().click();
    await expect(page.getByTestId('production-rollout-send-btn')).toBeVisible();

    await page.locator('.recipe-rollout-stations input[type="checkbox"]').nth(0).check();
    await page.locator('.recipe-rollout-stations input[type="checkbox"]').nth(1).check();

    const sendRes = fixture.waitForResponse('/api/production/recipe-rollouts', 'POST');
    await page.getByTestId('production-rollout-send-btn').click();
    await sendRes;
    expect(fixture.getRolloutRequests()).toHaveLength(1);

    await page.getByTestId('production-rollout-retry-batch-1').click();
    await expect(page.getByTestId('production-rollout-retry-alert')).toBeVisible();
    await expect(page.locator('.recipe-rollout-stations input[type="checkbox"]').nth(0)).not.toBeChecked();
    await expect(page.locator('.recipe-rollout-stations input[type="checkbox"]').nth(1)).toBeChecked();

    sourceVersion = 4;
    fixture.setJobs([
      {
        id: 'job-1',
        name: 'Inspection Recipe A',
        publishedVersion: sourceVersion,
        versions: [{ version: sourceVersion, workflowHash: FIXED_HASH_A }],
      },
    ]);
    const refreshJobs = fixture.waitForResponse('/api/jobs');
    await page.getByTestId('production-rollout-refresh-source-btn').click();
    await refreshJobs;
    await expect(page.getByTestId('production-rollout-send-btn')).toBeDisabled();
  });

  test('maturity modal requires explicit node acknowledgement before publishing local version', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page, { runtimeOnly: false, deferDeliveries: true });
    await fixture.gotoAndWaitReady('/?view=operator');

    const deliveriesRes = fixture.waitForResponse('/api/production/recipe-deliveries');
    await page.getByTestId('production-tab-deliveries').click();
    await expect(page.getByTestId('production-deliveries-loading')).toBeVisible();
    fixture.releaseDeliveries();
    await deliveriesRes;
    await expect(page.getByTestId('production-deliveries-table')).toBeVisible();

    await page.getByTestId('production-delivery-reconcile-delivery-1').click();
    await expect(page.getByTestId('production-maturity-modal')).toBeVisible();

    const confirmBtn = page.getByTestId('production-confirm-maturity');
    await expect(confirmBtn).toBeEnabled();

    const firstPublish = fixture.waitForResponse('/api/production/recipe-deliveries/delivery-1/publish', 'POST');
    await confirmBtn.click();
    expect((await firstPublish).status()).toBe(409);

    await expect(page.getByTestId('production-maturity-findings')).toBeVisible();
    await expect(page.getByTestId('production-maturity-finding-n1')).toBeVisible();
    await expect(confirmBtn).toBeDisabled();

    await page.getByTestId('production-maturity-ack-checkbox').check();
    await expect(confirmBtn).toBeEnabled();

    const secondPublish = fixture.waitForResponse('/api/production/recipe-deliveries/delivery-1/publish', 'POST');
    await confirmBtn.click();
    expect((await secondPublish).status()).toBe(200);

    await expect(page.getByTestId('production-delivery-published-delivery-1')).toBeVisible();
    expect(fixture.getMaturityAcknowledgements()).toEqual([false, true]);
  });

  test('operator preview binds to running session and clears after stop confirmation', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page, {
      initialStatus: FIXED_RUNNING_STATUS,
    });
    fixture.setLayout({ title: 'Station Camera', widgets: ['Preview'] });
    await fixture.gotoAndWaitReady('/');

    await expect(page.getByTestId('operator-preview-img')).toBeVisible();
    await page.getByTestId('operator-preview-filter-ng-btn').click();
    await expect(page.getByTestId('operator-preview-status')).toBeVisible();
    await expect(page.getByTestId('operator-preview-img')).toHaveCount(0);

    fixture.setRetainedNg(true);
    await page.getByTestId('operator-preview-filter-latest-btn').click();
    await page.getByTestId('operator-preview-filter-ng-btn').click();
    await expect(page.getByTestId('operator-preview-img')).toBeVisible();
    await expect(page.getByTestId('operator-preview-link')).toHaveAttribute('href', '/api/traces/ng-run/preview');

    await page.getByTestId('production-stop-btn').click();
    const stopRes = fixture.waitForResponse('/api/production/stop', 'POST');
    await page.getByTestId('production-stop-confirm-btn').click();
    await stopRes;

    await expect(page.getByTestId('operator-preview-empty')).toBeVisible();
    await expect(page.getByTestId('operator-preview-img')).toHaveCount(0);
  });

  test('degrades cleanly on status error state without blank screen', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page, {
      statusError: { status: 500, detail: 'Status service unavailable' },
    });
    await fixture.gotoAndWaitReady('/');

    await expect(page.getByTestId('production-hero')).toHaveAttribute('data-status-fresh', 'false');
    await expect(page.getByTestId('production-start-btn')).toBeDisabled();
    await expect(page.getByTestId('production-tab-alarms')).toBeVisible();
    await expect(page.getByTestId('production-tab-config')).toHaveCount(0);
  });

  test('renders explicit empty states for alarms, deliveries, and stations', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page, {
      runtimeOnly: false,
      emptyAlarms: true,
      emptyDeliveries: true,
      emptyStations: true,
    });
    await fixture.gotoAndWaitReady('/?view=operator');

    await expect(page.getByTestId('operator-alarm-queue')).toHaveCount(0);
    await page.getByTestId('production-tab-alarms').click();
    await expect(page.getByTestId('production-alarms-empty')).toBeVisible();

    await page.getByTestId('production-tab-deliveries').click();
    await expect(
      page.getByTestId('production-deliveries-empty').or(page.getByTestId('production-deliveries-simulation'))
    ).toBeVisible();

    await page.getByTestId('production-tab-stations').click();
    await expect(
      page.getByTestId('production-stations-empty').or(page.getByTestId('production-stations-simulation'))
    ).toBeVisible();
  });

  test('recovers cleanly from network disconnect and reconnect', async ({ page }) => {
    const fixture = await createProductionConsoleFixture(page, {
      initialStatus: FIXED_STOPPED_STATUS,
    });
    await fixture.gotoAndWaitReady('/');
    await expect(page.getByTestId('production-hero')).toHaveAttribute('data-status-fresh', 'true');
    await expect(page.getByTestId('operator-dashboard-stale-alert')).toHaveCount(0);

    fixture.setNetworkOffline(true);
    await expect(page.getByTestId('production-hero')).toHaveAttribute('data-status-fresh', 'false', { timeout: 15_000 });
    await expect(page.getByTestId('operator-dashboard-stale-alert')).toBeVisible();

    fixture.setNetworkOffline(false);
    const recoveredStatus = fixture.waitForResponse('/api/production/status');
    await recoveredStatus;
    await expect(page.getByTestId('production-hero')).toHaveAttribute('data-status-fresh', 'true', { timeout: 15_000 });
    await expect(page.getByTestId('operator-dashboard-stale-alert')).toHaveCount(0);
  });
});
