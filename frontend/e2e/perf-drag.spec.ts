import { test, type Page } from '@playwright/test';

/**
 * 拖拽性能测量（诊断工具，非回归用例）：不做断言，只输出指标。
 * 关注 LoAF（long-animation-frame）里每帧的脚本耗时——它直接反映 React 提交 + React Flow
 * 命中判定的成本，不受合成器/绘制干扰。
 *
 * 用法：
 *   VISIONSTUDIO_PERF=1 npx playwright test e2e/perf-drag.spec.ts --reporter=list
 *   VISIONSTUDIO_PERF=1 VISIONSTUDIO_TEST_PRODUCTION_BUNDLE=1 npx playwright test e2e/perf-drag.spec.ts
 *
 * 两种构建必须都看：dev 下 StrictMode 会双跑渲染、代码未压缩且带 dev 检查，
 * 同一份代码实测能差两个数量级（dev 长帧脚本均值 112 ms vs 生产 0 个长帧）。
 */
test.skip(process.env.VISIONSTUDIO_PERF !== '1', '性能诊断用例：仅在 VISIONSTUDIO_PERF=1 时运行');

const AUTH_DISABLED = { enabled: false, bootstrapRequired: false, autoLogin: false };

async function stubApi(page: Page): Promise<void> {
  await page.route('**/api/**', async (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith('/auth/status')) return route.fulfill({ json: AUTH_DISABLED });
    if (path.endsWith('/host-mode')) return route.fulfill({ json: { runtimeOnly: false } });
    if (route.request().method() !== 'GET') return route.fulfill({ json: {} });
    return route.fulfill({ json: [] });
  });
}

async function startSampling(page: Page): Promise<void> {
  await page.evaluate(() => {
    const w = window as unknown as { __loaf: unknown[]; __frames: number[]; __rafOn: boolean };
    w.__loaf = [];
    w.__frames = [];
    w.__rafOn = true;
    try {
      const observer = new PerformanceObserver((list) => {
        for (const entry of list.getEntries() as unknown as Array<{
          startTime: number; duration: number; blockingDuration?: number;
          scripts?: Array<{ duration: number; invoker?: string; sourceFunctionName?: string; sourceURL?: string }>;
        }>) {
          w.__loaf.push({
            startTime: entry.startTime,
            duration: entry.duration,
            blockingDuration: entry.blockingDuration ?? 0,
            scripts: (entry.scripts ?? []).reduce((sum, s) => sum + s.duration, 0),
            scriptCount: (entry.scripts ?? []).length,
            details: (entry.scripts ?? []).map((s) => ({
              ms: +s.duration.toFixed(1),
              invoker: s.invoker ?? '',
              fn: (s.sourceFunctionName ?? '').slice(0, 40),
              url: (s.sourceURL ?? '').replace(location.origin, '').slice(-70)
            }))
          });
        }
      });
      observer.observe({ type: 'long-animation-frame', buffered: false } as PerformanceObserverInit);
    } catch { /* 老内核不支持 LoAF：只剩帧间隔可用 */ }
    const tick = (t: number) => { w.__frames.push(t); if (w.__rafOn) requestAnimationFrame(tick); };
    requestAnimationFrame(tick);
  });
}

/** 对可见节点做一次 60 步的拖拽，返回聚合指标。 */
async function dragAndCollect(page: Page, label: string): Promise<void> {
  const node = page.locator('.react-flow__node').first();
  const box = await node.boundingBox();
  if (!box) throw new Error('node has no layout');
  const startX = box.x + Math.min(box.width / 2, 40);
  const startY = box.y + Math.min(box.height / 2, 20);

  await page.mouse.move(startX, startY);
  await page.mouse.down();
  for (let i = 1; i <= 60; i += 1) {
    // 每个事件之间隔一帧，模拟真实拖拽节奏（一次性 steps 会把多个移动压进同一帧）。
    await page.mouse.move(startX + i * 3, startY + Math.sin(i / 6) * 24);
    await page.waitForTimeout(16);
  }
  await page.mouse.up();
  await page.waitForTimeout(200);

  const stats = await page.evaluate(() => {
    const w = window as unknown as { __loaf: Array<{ startTime: number; duration: number; blockingDuration: number; scripts: number; scriptCount: number; details: Array<{ ms: number; invoker: string; fn: string; url: string }> }>; __frames: number[]; __rafOn: boolean };
    w.__rafOn = false;
    const frames = w.__frames;
    const deltas = frames.slice(1).map((t, i) => t - frames[i]);
    const sorted = [...deltas].sort((a, b) => a - b);
    const sum = (xs: number[]) => xs.reduce((a, b) => a + b, 0);
    const pick = (p: number) => sorted.length ? sorted[Math.min(sorted.length - 1, Math.floor(sorted.length * p))] : 0;
    const scripts = w.__loaf.map((x) => x.scripts);
    const buckets = new Map<string, { total: number; count: number; max: number }>();
    for (const loaf of w.__loaf) {
      for (const d of loaf.details) {
        const key = `${d.invoker || '?'} | ${d.fn || '(anonymous)'} | ${d.url || '-'}`;
        const prev = buckets.get(key) ?? { total: 0, count: 0, max: 0 };
        buckets.set(key, { total: prev.total + d.ms, count: prev.count + 1, max: Math.max(prev.max, d.ms) });
      }
    }
    const top = [...buckets.entries()]
      .map(([key, v]) => ({ key, total: +v.total.toFixed(1), count: v.count, max: +v.max.toFixed(1) }))
      .sort((a, b) => b.total - a.total)
      .slice(0, 5);
    return {
      frameCount: frames.length,
      avgFrameMs: +(sum(deltas) / Math.max(1, deltas.length)).toFixed(2),
      p50FrameMs: +pick(0.5).toFixed(2),
      p95FrameMs: +pick(0.95).toFixed(2),
      maxFrameMs: +Math.max(0, ...deltas).toFixed(2),
      framesOver16: deltas.filter((d) => d > 16.7).length,
      framesOver33: deltas.filter((d) => d > 33.4).length,
      loafCount: w.__loaf.length,
      scriptTotalMs: +sum(scripts).toFixed(2),
      scriptAvgMs: +(sum(scripts) / Math.max(1, scripts.length)).toFixed(2),
      scriptMaxMs: +Math.max(0, ...scripts).toFixed(2),
      blockingTotalMs: +sum(w.__loaf.map((x) => x.blockingDuration)).toFixed(2),
      topScripts: top
    };
  });

  process.stdout.write(`\nDRAG_PERF ${label} ${JSON.stringify(stats)}\n`);
}

/** 导入一张 N 节点的阈值图，并走完"未保存修改"守卫。 */
async function importBigGraph(page: Page, count: number): Promise<void> {
  const nodes = Array.from({ length: count }, (_, i) => ({
    id: `perf-${i}`,
    type: 'image.threshold',
    name: `阈值 ${i}`,
    position: { x: (i % 10) * 260, y: Math.floor(i / 10) * 180 },
    parameters: {}
  }));
  const document = { id: 'perf-200', name: 'perf 200', schemaVersion: 1, nodes, edges: [] };
  await page.setInputFiles('input[aria-label="导入工作流 JSON 文件"]', {
    name: 'perf-200.json',
    mimeType: 'application/json',
    buffer: Buffer.from(JSON.stringify(document))
  });
  // 示例流程本身是未保存状态，导入会先弹"存在未保存的修改"守卫。
  // 用容错点击：可能叠了不止一层守卫，也可能 dirty=false 时压根不弹。
  const discardButtons = page.locator('button:has-text("丢弃修改")');
  if (await discardButtons.first().isVisible({ timeout: 5_000 }).catch(() => false)) {
    const total = await discardButtons.count();
    for (let i = 0; i < total; i += 1) {
      await discardButtons.nth(i).click({ force: true }).catch(() => {});
    }
  }
  // 画布开了 onlyRenderVisibleElements，DOM 里不会出现全部节点，用顶栏工作流名判断导入是否生效。
  await page.waitForFunction(() => document.body.innerText.includes('perf 200'), null, { timeout: 30_000 });
  const rendered = await page.locator('.react-flow__node').count();
  process.stdout.write(`\nGRAPH_SIZE declared=${count} rendered_in_dom=${rendered}\n`);
  // 等 fitView 动画与首帧稳定。
  await page.waitForTimeout(2000);
}

test('measure node drag scripting cost (demo graph)', async ({ page }) => {
  await stubApi(page);
  await page.addInitScript(() => {
    localStorage.setItem('visionstudio.onboarding-done', '1');
  });
  await page.goto('/');
  await page.locator('.react-flow__node').first().waitFor({ state: 'visible' });
  await page.waitForTimeout(1200);
  await startSampling(page);
  await dragAndCollect(page, 'demo');
});

test('measure node drag scripting cost (200-node graph)', async ({ page }) => {
  test.setTimeout(120_000);
  await stubApi(page);
  await page.addInitScript(() => {
    localStorage.setItem('visionstudio.onboarding-done', '1');
    // 导入大图前先清掉可能存在的草稿恢复，避免与导入合并。
    localStorage.removeItem('visionstudio.draft');
  });
  await page.goto('/');
  await page.locator('.react-flow__node').first().waitFor({ state: 'visible' });
  await importBigGraph(page, 200);
  await startSampling(page);
  await dragAndCollect(page, 'graph200');
});

test('measure node drag scripting cost (200-node graph, 4x CPU throttle)', async ({ page }) => {
  test.setTimeout(180_000);
  await stubApi(page);
  await page.addInitScript(() => {
    localStorage.setItem('visionstudio.onboarding-done', '1');
    localStorage.removeItem('visionstudio.draft');
  });
  await page.goto('/');
  await page.locator('.react-flow__node').first().waitFor({ state: 'visible' });
  await importBigGraph(page, 200);
  // 模拟现场工控机：4 倍 CPU 降速下才能暴露渲染预算问题，未降速时两种图都已满帧。
  const cdp = await page.context().newCDPSession(page);
  await cdp.send('Emulation.setCPUThrottlingRate', { rate: 4 });
  await page.waitForTimeout(500);
  await startSampling(page);
  await dragAndCollect(page, 'graph200_4x');
  await cdp.send('Emulation.setCPUThrottlingRate', { rate: 1 });
});
