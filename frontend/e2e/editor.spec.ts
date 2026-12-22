import { test, expect, type Page } from '@playwright/test';

/**
 * 只覆盖 jsdom 无法验证的层次：真实布局、Canvas、React Flow 的命中判定与事件链。
 * 所有 /api 请求走桩——e2e 不依赖 .NET 进程，后端行为由 VisionStudio.Api.Tests 覆盖。
 */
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

test.describe('编辑器画布（真实浏览器）', () => {
  test('拖拽批注期间不写批注存储，松手后合并保存最终位置', async ({ page }) => {
    await stubApi(page);
    await page.addInitScript(() => {
      localStorage.setItem('visionstudio.onboarding-done', '1');
      localStorage.setItem('visionstudio.canvas-annotations', JSON.stringify({
        'demo-linear': [{ id: 'drag-note', type: 'canvasNote', position: { x: 200, y: 350 }, content: 'drag test' }]
      }));
    });
    await page.goto('/');
    const heading = page.locator('[data-id="drag-note"] .canvas-note-heading');
    await expect(heading).toBeVisible({ timeout: 15_000 });
    const writes = await page.evaluateHandle(() => {
      const keys: string[] = [];
      const original = Storage.prototype.setItem;
      Storage.prototype.setItem = function (key, value) {
        if (this === localStorage) keys.push(key);
        return original.call(this, key, value);
      };
      return keys;
    });
    const box = await heading.boundingBox();
    if (!box) throw new Error('Note heading has no layout');
    await page.mouse.move(box.x + 20, box.y + box.height / 2);
    await page.mouse.down();
    await page.mouse.move(box.x + 100, box.y + box.height / 2 + 30, { steps: 20 });
    // A held drag must not flush even when it pauses longer than the debounce window.
    await page.waitForTimeout(700);
    expect(await writes.evaluate((keys) => keys.filter((key) => key === 'visionstudio.canvas-annotations'))).toEqual([]);
    await page.mouse.up();
    await expect.poll(() => page.evaluate(() => {
      const stored = JSON.parse(localStorage.getItem('visionstudio.canvas-annotations') ?? '{}');
      return stored['demo-linear']?.find((node: { id: string }) => node.id === 'drag-note')?.position.x;
    })).toBeGreaterThan(200);
    expect(await writes.evaluate((keys) => keys.filter((key) => key === 'visionstudio.canvas-annotations'))).toHaveLength(1);
  });

  for (const targetId of ['demo-linear', 'draft-target']) {
    test(`草稿身份在批注恢复前确定（${targetId}）`, async ({ page }) => {
      await stubApi(page);
      await page.addInitScript((id) => {
        localStorage.setItem('visionstudio.onboarding-done', '1');
        localStorage.setItem('visionstudio.canvas-annotations', JSON.stringify({
          [id]: [{ id: 'correct-note', type: 'canvasNote', position: { x: 200, y: 350 }, content: 'correct owner' }],
          'payload-old': [{ id: 'wrong-note', type: 'canvasNote', position: { x: 450, y: 350 }, content: 'wrong owner' }]
        }));
        localStorage.setItem('visionstudio.draft.workflow', JSON.stringify({
          version: 1, savedAt: new Date().toISOString(), workflowId: id, workflowName: 'Recovered draft', demoKey: 'linear',
          payload: { id: 'payload-old', name: 'Old payload name', edges: [], nodes: [
            { id: 'restored-node', type: 'image.threshold', position: { x: 150, y: 100 }, parameters: {} }
          ] }
        }));
      }, targetId);
      await page.goto('/');
      await page.getByRole('button', { name: '恢复草稿', exact: true }).click();
      const guard = page.getByRole('dialog', { name: '存在未保存的修改' });
      await expect(guard.or(page.locator('[data-id="restored-node"]'))).toBeVisible();
      if (await guard.isVisible()) await guard.getByRole('button', { name: '丢弃修改', exact: true }).click();
      await expect(page.locator('[data-id="restored-node"]')).toBeVisible();
      await expect(page.locator('[data-id="correct-note"]')).toBeVisible();
      await expect(page.locator('[data-id="wrong-note"]')).toHaveCount(0);
      await expect.poll(() => page.evaluate(() => {
        const draft = JSON.parse(localStorage.getItem('visionstudio.draft.workflow') ?? '{}');
        return { workflowId: draft.workflowId, id: draft.payload?.id, name: draft.payload?.name };
      })).toEqual({ workflowId: targetId, id: targetId, name: 'Recovered draft' });
      expect(await page.evaluate((id) => {
        const stored = JSON.parse(localStorage.getItem('visionstudio.canvas-annotations') ?? '{}');
        return [stored[id].map((node: { id: string }) => node.id), stored['payload-old'].map((node: { id: string }) => node.id)];
      }, targetId)).toEqual([['correct-note'], ['wrong-note']]);
    });
  }

  test('首屏渲染画布与初始流程，且无未捕获异常', async ({ page }) => {
    const pageErrors: string[] = [];
    page.on('pageerror', (error) => pageErrors.push(error.message));

    await stubApi(page);
    await page.goto('/');

    await expect(page.locator('.react-flow')).toBeVisible();
    // 初始画布载入 linearDemo（见 appEditorShared.initial），应当有多个节点。
    await expect(page.locator('.react-flow__node').first()).toBeVisible();
    expect(await page.locator('.react-flow__node').count()).toBeGreaterThan(1);

    expect(pageErrors).toEqual([]);
  });

  test('画布搜索定位后可分组并撤销', async ({ page }) => {
    await stubApi(page);
    await page.addInitScript(() => localStorage.setItem('visionstudio.onboarding-done', '1'));
    await page.goto('/');
    const node = page.locator('.react-flow__node').first();
    await expect(node).toBeVisible();
    const id = await node.getAttribute('data-id');
    if (!id) throw new Error('Node has no id');
    const toolbar = page.getByRole('toolbar', { name: '画布编辑工具' });
    await toolbar.getByRole('combobox').fill(id);
    const option = page.getByRole('option').filter({ hasText: id });
    await expect(option).toBeVisible();
    await option.click();
    await expect(page.locator('.react-flow__node.selected')).toHaveCount(1);
    await toolbar.getByRole('button', { name: '分组', exact: true }).click();
    await expect(page.locator('.canvas-group-node')).toHaveCount(1);
    const undo = toolbar.getByRole('button', { name: '撤销', exact: true });
    await expect(undo).toBeEnabled();
    await undo.click();
    await expect(page.locator('.canvas-group-node')).toHaveCount(0);
  });

  test('脚本编辑器按需加载并可编辑', async ({ page }) => {
    const codeMirrorRequests: string[] = [];
    page.on('request', (request) => {
      if (/\/vendor-codemirror-[\w-]+\.js(?:\?|$)/.test(request.url())) codeMirrorRequests.push(request.url());
    });
    await stubApi(page);
    await page.addInitScript(() => {
      localStorage.setItem('visionstudio.onboarding-done', '1');
      localStorage.setItem('visionstudio.draft.workflow', JSON.stringify({
        version: 1, savedAt: new Date().toISOString(), workflowId: 'demo-linear', workflowName: 'Script test', demoKey: 'linear',
        payload: { id: 'demo-linear', name: 'Script test', edges: [], nodes: [
          { id: 'script-node', type: 'script.csharp', position: { x: 150, y: 100 }, parameters: { source: 'Output.Number = 2;' } }
        ] }
      }));
    });
    await page.goto('/');
    await page.getByRole('button', { name: '恢复草稿', exact: true }).click();
    const guard = page.getByRole('dialog', { name: '存在未保存的修改' });
    await expect(guard.or(page.locator('[data-id="script-node"]'))).toBeVisible();
    if (await guard.isVisible()) await guard.getByRole('button', { name: '丢弃修改', exact: true }).click();
    const scriptNode = page.locator('[data-id="script-node"]');
    await expect(scriptNode).toBeVisible();
    expect(codeMirrorRequests).toEqual([]);
    await scriptNode.dblclick();
    const editor = page.locator('.script-editor .cm-content');
    await expect(editor).toBeVisible();
    await expect(editor).toContainText('Output.Number = 2;');
    await editor.click();
    await page.keyboard.press('Control+End');
    await page.keyboard.type(' // updated');
    await expect(editor).toContainText('// updated');
    if (process.env.VISIONSTUDIO_TEST_PRODUCTION_BUNDLE === '1') expect(codeMirrorRequests).toHaveLength(1);
  });

  test('分组颜色跟随主题切换并兼容已有本机数据', async ({ page }) => {
    test.setTimeout(90_000);
    await stubApi(page);
    await page.addInitScript(() => {
      if (!localStorage.getItem('visionstudio.canvas-annotations')) {
        localStorage.setItem('visionstudio.canvas-annotations', JSON.stringify({
          'demo-linear': [
            { id: 'legacy-group', type: 'canvasGroup', position: { x: 60, y: -30 },
              width: 260, height: 140, title: '旧分组', color: '#13a8a8', memberIds: [] },
            { id: 'custom-group', type: 'canvasGroup', position: { x: 400, y: -30 },
              width: 260, height: 140, title: '自定义分组', color: '#987654', memberIds: [] }
          ]
        }));
        localStorage.setItem('visionstudio.theme-mode', 'dark');
      }
      localStorage.setItem('visionstudio.onboarding-done', '1');
    });
    await page.goto('/');

    const group = page.locator('.react-flow__node[data-id="legacy-group"] .canvas-group-node');
    const customGroup = page.locator('.react-flow__node[data-id="custom-group"] .canvas-group-node');
    const choices = [
      { name: '蓝色', value: '#1677ff' },
      { name: '青色', value: '#13a8a8' },
      { name: '绿色', value: '#52c41a' },
      { name: '橙色', value: '#fa8c16' },
      { name: '粉色', value: '#eb2f96' }
    ];
    await expect(group.getByRole('button', { name: '选择分组颜色 青色' })).toHaveAttribute('aria-pressed', 'true');
    await expect(customGroup).toHaveCSS('border-top-color', 'rgb(152, 118, 84)');
    await expect(customGroup.locator('button[aria-pressed="true"]')).toHaveCount(0);
    const darkColors = await Promise.all(choices.map(({ name }) =>
      group.getByRole('button', { name: `选择分组颜色 ${name}` }).evaluate((element) => getComputedStyle(element).backgroundColor)));
    await expect(group).toHaveCSS('border-top-color', darkColors[1]);
    const darkTint = await group.evaluate((element) => getComputedStyle(element).backgroundColor);
    expect(darkTint).not.toBe('rgba(0, 0, 0, 0)');
    expect(await group.locator('.canvas-group-heading').evaluate((element) => getComputedStyle(element).backgroundColor))
      .not.toBe('rgba(0, 0, 0, 0)');

    await page.getByRole('button', { name: '打开命令面板' }).click();
    await page.getByLabel('命令面板搜索').fill('切换深浅主题');
    await page.keyboard.press('Enter');
    await expect(page.locator('html')).toHaveAttribute('data-vs-theme', 'light');

    for (const [index, choice] of choices.entries()) {
      const swatch = group.getByRole('button', { name: `选择分组颜色 ${choice.name}` });
      const lightColor = await swatch.evaluate((element) => getComputedStyle(element).backgroundColor);
      expect(lightColor).not.toBe(darkColors[index]);
      await swatch.click();
      await expect(swatch).toHaveAttribute('aria-pressed', 'true');
      await expect(group).toHaveCSS('border-top-color', lightColor);
      await expect.poll(async () => page.evaluate(() => {
        const stored = JSON.parse(localStorage.getItem('visionstudio.canvas-annotations') ?? '{}');
        return stored['demo-linear']?.find((item: { id: string }) => item.id === 'legacy-group')?.color;
      })).toBe(choice.value);
      await page.reload();
      await expect(page.locator('html')).toHaveAttribute('data-vs-theme', 'light');
      await expect(swatch).toHaveAttribute('aria-pressed', 'true');
      await expect(group).toHaveCSS('border-top-color', lightColor);
    }
    expect(await group.evaluate((element) => getComputedStyle(element).backgroundColor)).not.toBe('rgba(0, 0, 0, 0)');

    await expect(customGroup).toHaveCSS('border-top-color', 'rgb(152, 118, 84)');
    await page.getByRole('button', { name: '切换界面语言' }).click();
    await expect(group.getByRole('button', { name: 'Select group color pink' })).toHaveAttribute('aria-pressed', 'true');
  });

  test('节点在真实布局中获得非零尺寸并落在画布可视区内', async ({ page }) => {
    await stubApi(page);
    await page.goto('/');

    const node = page.locator('.react-flow__node').first();
    await expect(node).toBeVisible();
    const box = await node.boundingBox();
    expect(box).not.toBeNull();
    // jsdom 里所有元素都是 0×0，只有真实布局引擎才会给出实际尺寸。
    expect(box!.width).toBeGreaterThan(20);
    expect(box!.height).toBeGreaterThan(20);

    const canvasBox = await page.locator('.react-flow').boundingBox();
    expect(canvasBox!.width).toBeGreaterThan(300);
    expect(box!.x).toBeGreaterThanOrEqual(canvasBox!.x - 1);
    expect(box!.y).toBeGreaterThanOrEqual(canvasBox!.y - 1);
  });

  test('双击节点打开节点配置面板', async ({ page }) => {
    await stubApi(page);
    await page.goto('/');

    const node = page.locator('.react-flow__node').first();
    await expect(node).toBeVisible();
    await node.dblclick();

    // 配置面板是 React.lazy 加载，首帧需要给动态 import 留出时间。
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible({ timeout: 20_000 });
  });

  test('插件接口返回非数组时画布仍可用（契约漂移防御）', async ({ page }) => {
    // 回归护栏：这条用例最初是失败的——/api/plugins 返回对象时，工具栏标签里的
    // plugins.filter 抛错，而该处位于面板级错误边界之外，整个编辑器被顶层边界
    // 替换成错误页。修复点是 App.tsx 两处 setPlugins 的 Array.isArray 校验。
    // 先装兜底桩，再覆盖单点——Playwright 的路由匹配是后注册优先。
    await stubApi(page);
    await page.route('**/api/plugins', (route) => route.fulfill({ json: { items: 'not-an-array' } }));
    await page.goto('/');

    await expect(page.locator('.react-flow')).toBeVisible();
    await expect(page.locator('.react-flow__node').first()).toBeVisible();

    // 打不开面板不算失败；关键是画布仍在，且未被错误边界外的异常清空。
    expect(await page.locator('.react-flow__node').count()).toBeGreaterThan(1);
  });

  test('Ctrl+K 命令面板可直接加节点（真实画布命中链路）', async ({ page }) => {
    await stubApi(page);
    await page.goto('/');
    // 画布可见只代表 DOM 渲染完成，Ctrl+K 的全局监听随首个 effect 挂载；满载并发时
    // 按键会抢在监听器注册前。`.react-flow` 可见与监听器就绪之间没有可观察信号，
    // 固定等待在满载下仍会随机失败，因此改为「已打开就通过，否则再按一次」的重试。
    // 每轮先探测可见性，避免连按两次把已经打开的面板关掉。
    await expect(page.locator('.react-flow')).toBeVisible();
    const search = page.getByLabel('命令面板搜索');
    await expect.poll(async () => {
      if (await search.isVisible()) return true;
      await page.keyboard.press('Control+KeyK');
      await page.waitForTimeout(150);
      return search.isVisible();
    }, { timeout: 15_000 }).toBe(true);
    await search.fill('阈值分割（单阈值）');
    // 画布里的同名节点会作为“画布节点”排在前面，Enter 只会定位、不新增；
    // 显式点中“添加节点”组里带类型提示的那一行，才走 addNode 与最近使用写入。
    await page.getByRole('option', { name: /image\.threshold/ }).click();

    // 不能再用"DOM 节点数 +1"断言：画布开了 onlyRenderVisibleElements，新节点若落在视口外就不在 DOM 里。
    // 改用"最近使用"被写入（addNode 的必经副作用）——它不依赖视口，也不挑具体命中了哪个阈值节点。
    await expect.poll(
      async () => page.evaluate(() => JSON.parse(window.localStorage.getItem('visionstudio.recent-node-types') ?? '[]').length),
      { timeout: 10_000 }
    ).toBeGreaterThan(0);
    await expect(search).toBeHidden();
  });

  test('大流程运行结果分页渲染，不把上百行一次塞进底部结果区', async ({ page }) => {
    // 性能（2026-10-26）：RunPanel 此前 pagination={false}，200 条节点报告会一次渲染 200 行；
    // 分页后首屏只渲染 50 行，且单页时不显示分页条。
    const reports = Array.from({ length: 200 }, (_, i) => ({
      nodeId: `n${i}`, nodeType: 'image.threshold', success: true, durationMs: i + 1, summary: { count: i }
    }));
    await stubApi(page);
    await page.route('**/api/run', (route) => route.fulfill({
      json: { runId: 'run-big', success: true, totalDurationMs: 5000, previewAvailable: false, nodeReports: reports }
    }));
    await page.goto('/');

    await page.getByRole('button', { name: /^运\s*行$/ }).click();
    // 本地预检发现阻断项时允许明确选择“仍然运行”，后端再作最终裁决。
    const preflight = page.getByRole('dialog', { name: /运行前发现/ });
    const runAnyway = preflight.getByRole('button', { name: '仍然运行' });
    if (await preflight.waitFor({ state: 'visible', timeout: 2_000 }).then(() => true).catch(() => false)) {
      await runAnyway.click();
      await expect(preflight).toBeHidden();
    }
    await expect(page.getByText(/共 200 条报告/)).toBeVisible({ timeout: 15_000 });
    const rows = await page.locator('.bottom-panel tbody tr.ant-table-row').count();
    expect(rows).toBeGreaterThan(0);
    expect(rows).toBeLessThanOrEqual(50);
  });

  test('切换界面语言后 <html lang> 与工具箱文案同步（i18n 接线）', async ({ page }) => {
    // 这条用例守的是"Provider 真的挂上了"：词表与 Provider 早就存在，但 main.tsx 没挂、
    // 也没有切换入口，语言只能靠手改 localStorage。jsdom 里测不到 <html lang> 的副作用链。
    await stubApi(page);
    await page.goto('/');

    // 按钮的 aria-label 随语言切换；用两种文案的并集定位，切换后同一个 locator 仍能命中。
    const toggle = page.getByRole('button', { name: /^(切换界面语言|Switch interface language)$/ });
    await expect(toggle).toBeVisible();
    await expect(page.locator('html')).toHaveAttribute('lang', 'zh-CN');

    await toggle.click();

    await expect(page.locator('html')).toHaveAttribute('lang', 'en');
    await expect(page.getByLabel('Search nodes')).toBeVisible();
    await expect(toggle).toHaveText('中');
    // 语言偏好必须落盘：刷新后仍是英文
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  });
});
