import { describe, expect, it } from 'vitest';
import {
  API_BASE, apiUrl, jobs, validation, cameras, debug, runs,
  cameraSync, calibration, calibrations, cameraIntrinsics,
  devices, robots, investigations, media, storage, alarms, spc,
  modelPackages, modules, diagnostics, hardwareProvenance
} from '../services/endpoints';

describe('endpoints', () => {
  it('builds API paths from the base', () => {
    expect(API_BASE).toBe('/api');
    expect(apiUrl('jobs')).toBe('/api/jobs');
    expect(apiUrl('/jobs')).toBe('/api/jobs');
  });

  it('encodes ID segments', () => {
    expect(jobs.byId('my job')).toBe('/api/jobs/my%20job');
    expect(validation.dataset('ds/1')).toBe('/api/validation/datasets/ds%2F1');
    expect(cameras.action('cam-1', 'open')).toBe('/api/cameras/cam-1/open');
    expect(debug.session('s-1')).toBe('/api/debug/sessions/s-1');
  });

  it('builds parameterised paths', () => {
    expect(jobs.diff('j1', 1, 3)).toBe('/api/jobs/j1/versions/1/diff/3');
    expect(validation.datasetItem('ds1', 'item 1')).toBe('/api/validation/datasets/ds1/items/item%201');
    expect(runs.nodeImage('r1', 'n1', 'image')).toBe('/api/runs/r1/nodes/n1/image?portName=image');
    expect(runs.nodeImage('r1', 'n1')).toBe('/api/runs/r1/nodes/n1/image');
  });

  it('builds camera-sync paths', () => {
    expect(cameraSync.group('g1')).toBe('/api/camera-sync/groups/g1');
    expect(cameraSync.groupStatus('g1')).toBe('/api/camera-sync/groups/g1/status');
    expect(cameraSync.commissioningTestCancel('t1')).toBe('/api/camera-sync/commissioning-tests/t1/cancel');
    expect(cameraSync.commissioningTestReportHtml('t1')).toBe('/api/camera-sync/commissioning-tests/t1/report.html');
  });

  it('builds calibration wizard paths', () => {
    expect(calibration.wizardSession('s1')).toBe('/api/calibration/wizard/sessions/s1');
    expect(calibration.wizardSessionViewEnabled('s1', 2)).toBe('/api/calibration/wizard/sessions/s1/views/2/enabled');
    expect(calibration.wizardSessionExport('s1')).toBe('/api/calibration/wizard/sessions/s1/export');
    expect(calibrations.rollback('c1', 'v2')).toBe('/api/calibrations/c1/rollback/v2');
  });

  it('builds device / robot / media / storage / investigation paths', () => {
    expect(devices.tag('d1', 't1')).toBe('/api/devices/d1/tags/t1');
    expect(robots.ack('r1', 'cmd-1')).toBe('/api/robots/r1/ack/cmd-1');
    expect(media.preview('a/b.png')).toBe('/api/media/preview?path=a%2Fb.png');
    expect(media.linkedSourceItems('name=train&skip=0&take=20')).toBe('/api/media/linked-sources/items?name=train&skip=0&take=20');
    expect(media.linkedSourcePreview('train', 'sub/a.png')).toBe('/api/media/linked-sources/preview?name=train&path=sub%2Fa.png');
    expect(media.linkedSourceThumbnail('train', 'sub/a.png')).toBe('/api/media/linked-sources/thumbnail?name=train&path=sub%2Fa.png');
    expect(storage.backups).toBe('/api/storage/backups');
    expect(investigations.forTrace('run-1')).toBe('/api/investigations/for-trace/run-1');
    expect(hardwareProvenance.byKindAndId('camera', 'c1')).toBe('/api/hardware-provenance/camera/c1');
    // 2026-10-26：服务端改为分页（默认 200 条），客户端显式声明 take
    expect(alarms.page(8, 8)).toBe('/api/alarms?skip=8&take=8');
    expect(alarms.page(0, 8, 'active')).toBe('/api/alarms?skip=0&take=8&activeOnly=true');
    expect(alarms.page(0, 8, 'pending')).toBe('/api/alarms?skip=0&take=8&pendingOnly=true');
    expect(alarms.summary()).toBe('/api/alarms/summary');
    expect(alarms.summary('station-1')).toBe('/api/alarms/summary?stationId=station-1');
    expect(diagnostics.events).toBe('/api/diagnostics/events?take=250');
    expect(diagnostics.logLevel).toBe('/api/diagnostics/log-level');
    expect(diagnostics.reproPackage).toBe('/api/diagnostics/repro-package');
    expect(diagnostics.fieldObservability(20)).toBe('/api/observability/field?take=20');
    expect(spc.datasets).toBe('/api/spc/datasets');
    expect(spc.series('dataset=a&subgroupSize=5')).toBe('/api/spc/series?dataset=a&subgroupSize=5');
  });
});
