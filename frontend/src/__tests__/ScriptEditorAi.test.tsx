import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ScriptEditor from '../components/ScriptEditor';
import { ThemeProvider } from '../editor/theme';
import { I18nProvider } from '../i18n/provider';

function okJson(body: unknown) {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' }
  });
}

describe('ScriptEditor AI assistant integration', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class {
      observe() { /* jsdom */ }
      unobserve() { /* jsdom */ }
      disconnect() { /* jsdom */ }
    });
    Object.defineProperty(window, 'matchMedia', {
      configurable: true,
      value: vi.fn((query: string) => ({
        matches: false,
        media: query,
        onchange: null,
        addListener: vi.fn(),
        removeListener: vi.fn(),
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
        dispatchEvent: vi.fn()
      }))
    });
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('generates script preview with connectedInputPorts and only calls onChange after manual adoption', async () => {
    const requests: Array<{ url: string; body: Record<string, unknown> }> = [];
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const parsedBody = init?.body ? JSON.parse(String(init.body)) as Record<string, unknown> : {};
      requests.push({ url, body: parsedBody });

      if (url === '/api/scripts/validate') {
        return okJson({ valid: true, diagnostics: [] });
      }
      if (url === '/api/ai/scripts/generate') {
        return okJson({
          source: 'var a = Input.Has("a") ? Input.Number("a") : 0;\nOutput.Result = a > 0;',
          validation: { valid: true, diagnostics: [] },
          explanation: '已根据需求与端口 a, b 生成脚本骨架。',
          portsUsed: ['a', 'b'],
          providerId: 'local-script-rules',
          modelVersion: 'script-assistant-v1',
          aiUsed: false,
          auditTraceId: 'ai-script-gen-1'
        });
      }
      return okJson({});
    }));

    const onChange = vi.fn();
    render(
      <I18nProvider initialLang="zh">
        <ThemeProvider>
          <ScriptEditor
            value="Output.Number = 1;"
            connectedInputPorts={['a', 'b']}
            onChange={onChange}
          />
        </ThemeProvider>
      </I18nProvider>
    );

    fireEvent.click(screen.getByRole('button', { name: 'AI 助手' }));

    const textarea = screen.getByPlaceholderText(/描述脚本需求/);
    fireEvent.change(textarea, { target: { value: '判断端口 a 是否大于 0' } });
    fireEvent.click(screen.getByRole('button', { name: '生成预览' }));

    await waitFor(() => {
      expect(screen.getByText('已根据需求与端口 a, b 生成脚本骨架。')).toBeInTheDocument();
    });
    expect(screen.getByText(/Output\.Result = a > 0;/)).toBeInTheDocument();
    // 生成预览后不能自动覆盖编辑器内容
    expect(onChange).not.toHaveBeenCalled();

    const genReq = requests.find(r => r.url === '/api/ai/scripts/generate');
    expect(genReq?.body).toMatchObject({
      requirement: '判断端口 a 是否大于 0',
      ports: ['a', 'b']
    });

    fireEvent.click(screen.getByRole('button', { name: '采纳到编辑器' }));
    expect(onChange).toHaveBeenCalledTimes(1);
    expect(onChange).toHaveBeenCalledWith('var a = Input.Has("a") ? Input.Number("a") : 0;\nOutput.Result = a > 0;');
  });

  it('fetches AI fix candidate with diff summary and adopts fixed source only on click', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url === '/api/scripts/validate') {
        return okJson({
          valid: false,
          diagnostics: [{ line: 1, column: 1, severity: 'Error', code: 'CS1002', message: '; expected' }]
        });
      }
      if (url === '/api/ai/scripts/fix') {
        return okJson({
          fixedSource: 'Output.Number = 42;',
          beforeValidation: {
            valid: false,
            diagnostics: [{ line: 1, column: 1, severity: 'Error', code: 'CS1002', message: '; expected' }]
          },
          afterValidation: { valid: true, diagnostics: [] },
          changes: ['补全第 1 行末尾缺失的分号'],
          diffSummary: '行数 1 → 1，共 1 项修复：补全第 1 行末尾缺失的分号',
          providerId: 'local-script-rules',
          modelVersion: 'script-fixer-v1',
          aiUsed: false,
          auditTraceId: 'ai-script-fix-1'
        });
      }
      return okJson({});
    }));

    const onChange = vi.fn();
    render(
      <I18nProvider initialLang="zh">
        <ThemeProvider>
          <ScriptEditor
            value="Output.Number = 42"
            connectedInputPorts={['a']}
            onChange={onChange}
          />
        </ThemeProvider>
      </I18nProvider>
    );

    fireEvent.click(screen.getByRole('button', { name: 'AI 助手' }));
    fireEvent.click(screen.getByRole('tab', { name: /AI 修复/ }));
    fireEvent.click(screen.getByRole('button', { name: '生成修复候选' }));

    await waitFor(() => {
      expect(screen.getByText('行数 1 → 1，共 1 项修复：补全第 1 行末尾缺失的分号')).toBeInTheDocument();
    });
    expect(screen.getByText('补全第 1 行末尾缺失的分号')).toBeInTheDocument();
    expect(screen.getByText('Output.Number = 42;')).toBeInTheDocument();
    expect(onChange).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: '采纳修复' }));
    expect(onChange).toHaveBeenCalledWith('Output.Number = 42;');
  });

  it('renders security review risk level and findings before approval', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url === '/api/scripts/validate') {
        return okJson({ valid: true, diagnostics: [] });
      }
      if (url === '/api/ai/scripts/review') {
        return okJson({
          sourceSha256: 'abc123',
          riskLevel: 'High',
          recommendApproval: false,
          summary: '检测到 1 项高风险阻塞调用，建议拦截并修改后再审批。',
          findings: [
            {
              ruleId: 'SEC-BLOCKING-SLEEP',
              severity: 'High',
              category: 'BlockingCycleTime',
              line: 1,
              message: '检测到 Thread.Sleep(...) 阻塞调用。',
              recommendation: '移除阻塞等待。'
            }
          ],
          validation: { valid: true, diagnostics: [] },
          auditTraceId: 'ai-script-rev-1'
        });
      }
      return okJson({});
    }));

    render(
      <I18nProvider initialLang="zh">
        <ThemeProvider>
          <ScriptEditor
            value="System.Threading.Thread.Sleep(100);"
            onChange={vi.fn()}
          />
        </ThemeProvider>
      </I18nProvider>
    );

    fireEvent.click(screen.getByRole('button', { name: 'AI 助手' }));
    fireEvent.click(screen.getByRole('tab', { name: '安全审查' }));
    fireEvent.click(screen.getByRole('button', { name: '执行安全审查' }));

    await waitFor(() => {
      expect(screen.getByText('高风险 (High)')).toBeInTheDocument();
    });
    expect(screen.getByText('建议拦截复核')).toBeInTheDocument();
    expect(screen.getByText('SEC-BLOCKING-SLEEP')).toBeInTheDocument();
    expect(screen.getByText('检测到 Thread.Sleep(...) 阻塞调用。')).toBeInTheDocument();
    expect(screen.getByText(/移除阻塞等待。/)).toBeInTheDocument();
  });
});
