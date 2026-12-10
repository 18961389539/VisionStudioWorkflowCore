import { test, expect, type Page } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

/**
 * 「体验一次检测」首次教学链（2026-12-10）。
 *
 * 为什么放在真浏览器：教学链依赖真实的画布命中判定、连线拖拽和节点配置弹窗；
 * jsdom 能验证状态机，但无法证明用户真的能把断开的图像线接回去。
 *
 * 所有 /api 走桩：运行结果按请求里的阈值返回斑点数量，校验按客户端问题合并。
 */
const AUTH_DISABLED = { enabled: false, bootstrapRequired: false, autoLogin: false };
const CATALOG = (JSON.parse(readFileSync(fileURLToPath(new URL(
  '../src/generated/catalog.generated.json', import.meta.url)), 'utf8')) as { items: unknown[] }).items;

let runSequence = 0;

function runResult(threshold: number) {
  runSequence += 1;
  const count = threshold >= 200 ? 0 : 1;
  return {
    runId: `practice-run-${runSequence}`,
    success: true,
    totalDurationMs: 12,
    previewAvailable: false,
    qualityDisposition: 'OK',
    nodeReports: [
      { nodeId: 'source-1', nodeType: 'image.synthetic', success: true, durationMs: 2, summary: { size: '640x480' } },
      { nodeId: 'threshold-1', nodeType: 'image.threshold', success: true, durationMs: 3, summary: { threshold } },
      { nodeId: 'blob-1', nodeType: 'measure.blobs', success: true, durationMs: 2, summary: { count } },
    ],
    controlFlowDecisions: [],
  };
}

async function stubApi(page: Page): Promise<void> {
  await page.route('**/api/**', async (route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path.endsWith('/auth/status')) return route.fulfill({ json: AUTH_DISABLED });
    if (path.endsWith('/host-mode')) return route.fulfill({ json: { runtimeOnly: false } });
    if (path.endsWith('/catalog')) return route.fulfill({ json: CATALOG });
    if (path.endsWith('/run') && request.method() === 'POST') {
      const body = JSON.parse(request.postData() ?? '{}') as { nodes?: { id: string; parameters?: Record<string, unknown> }[] };
      const threshold = Number(body.nodes?.find((node) => node.id === 'threshold-1')?.parameters?.threshold ?? 128);
      return route.fulfill({ json: runResult(Number.isFinite(threshold) ? threshold : 128) });
    }
    if (path.endsWith('/validate') && request.method() === 'POST') {
      return route.fulfill({ json: {
        valid: true,
        orderedNodeIds: ['source-1', 'threshold-1', 'blob-1'],
        pipelineSegmentCount: 1,
        structuredRegionCount: 0,
      } });
    }
    if (/\/api\/runs\/[^/]+\/images$/.test(path)) return route.fulfill({ json: { images: [] } });
    if (request.method() !== 'GET') return route.fulfill({ json: {} });
    return route.fulfill({ json: [] });
  });
}

test('首次检测练习：运行 → 读结果 → 改参 → 断线 → 修复 → 完成', async ({ page }) => {
  await stubApi(page);
  await page.goto('/');

  const onboarding = page.getByRole('complementary', { name: '上手引导' });
  await expect(onboarding).toBeVisible();
  await onboarding.getByRole('button', { name: '体验一次检测' }).click();

  const card = page.getByTestId('practice-card');
  await expect(card).toBeVisible();
  await expect(page.locator('.topbar')).toContainText('练习：线性检测');

  // 1. 运行示例并读到斑点数量
  await card.getByRole('button', { name: '运行示例' }).click();
  await expect(card.getByTestId('practice-result-count')).toHaveText('1');
  await expect(card.getByTestId('practice-step-1')).toHaveAttribute('data-done', 'true');

  // 2. 阈值改为 255，运行后斑点数量变为 0
  await card.getByRole('button', { name: '打开阈值参数' }).click();
  const thresholdInput = page.getByRole('spinbutton', { name: /threshold|阈值/i }).first();
  await expect(thresholdInput).toBeVisible();
  await thresholdInput.fill('255');
  await page.getByRole('button', { name: '应用', exact: true }).click();
  await expect(card.getByText('阈值 255', { exact: true })).toBeVisible();
  await card.getByRole('button', { name: '运行示例' }).click();
  await expect(card.getByTestId('practice-result-count')).toHaveText('0');
  await expect(card.getByTestId('practice-step-2')).toHaveAttribute('data-done', 'true');

  // 3. 恢复 128 并运行回起始结果
  await card.getByRole('button', { name: '改回 128' }).click();
  const restoredInput = page.getByRole('spinbutton', { name: /threshold|阈值/i }).first();
  await restoredInput.fill('128');
  await page.getByRole('button', { name: '应用', exact: true }).click();
  await expect(card.getByText('阈值 128', { exact: true })).toBeVisible();
  await card.getByRole('button', { name: '运行一次' }).click();
  await expect(card.getByTestId('practice-result-count')).toHaveText('1');
  await expect(card.getByTestId('practice-step-3')).toHaveAttribute('data-done', 'true');

  // 4. 制造断线 → 校验 → 定位输入端口
  await card.getByRole('button', { name: '制造一次断线' }).click();
  await expect(card.getByTestId('practice-step-4')).toHaveAttribute('data-done', 'false');
  await card.getByRole('button', { name: '重新校验' }).click();
  await expect(card.getByText(/图像输入未连接|必需数据输入/)).toBeVisible();
  await card.getByRole('button', { name: '定位到输入端口' }).click();
  await expect(page.locator('.node-info-table tr.node-info-port-focus')).toBeVisible();
  await page.getByRole('button', { name: '取消' }).click();

  // 5. 手动把「合成图」的 image 输出接回「阈值」的 image 输入
  const sourceHandle = page.locator('.react-flow__node[data-id="source-1"] .react-flow__handle.source[data-handleid="image"]');
  const targetHandle = page.locator('.react-flow__node[data-id="threshold-1"] .react-flow__handle.target[data-handleid="image"]');
  await expect(sourceHandle).toBeVisible();
  await expect(targetHandle).toBeVisible();
  const sourceBox = await sourceHandle.boundingBox();
  const targetBox = await targetHandle.boundingBox();
  if (!sourceBox || !targetBox) throw new Error('找不到图像端口位置');
  await page.mouse.move(sourceBox.x + sourceBox.width / 2, sourceBox.y + sourceBox.height / 2);
  await page.mouse.down();
  await page.mouse.move(targetBox.x + targetBox.width / 2, targetBox.y + targetBox.height / 2, { steps: 12 });
  await page.mouse.up();

  // 6. 再次校验，练习完成
  await card.getByRole('button', { name: '重新校验' }).click();
  await expect(card.getByTestId('practice-step-4')).toHaveAttribute('data-done', 'true');
  await expect(card.getByText(/断线已修复并通过校验/)).toBeVisible();
});
