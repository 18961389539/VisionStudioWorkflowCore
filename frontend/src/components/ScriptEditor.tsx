import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Select, Space, Tag, Tooltip } from 'antd';
import CodeMirror from '@uiw/react-codemirror';
import { autocompletion, startCompletion, type CompletionContext, type CompletionResult } from '@codemirror/autocomplete';
import { StreamLanguage } from '@codemirror/language';
import { csharp } from '@codemirror/legacy-modes/mode/clike';
import { forceLinting, linter, type Diagnostic } from '@codemirror/lint';
import { oneDark } from '@codemirror/theme-one-dark';
import { EditorView, keymap } from '@codemirror/view';
import { apiJson, isAbortError } from '../services/apiClient';
import { scripts } from '../services/endpoints';
import { signatureAt, type SignatureHint } from '../domain/scriptSignature';
import { useThemeMode } from '../editor/theme';
import { useI18n } from '../i18n/provider';
import type { Lang } from '../i18n/lang';
import {
  buildApiGroups,
  buildSnippets,
  localCompletions,
  scriptHoverExtension,
  type ScriptCompletion
} from './scriptEditorCompletions';
import type { ScriptDiagnostic, ScriptPreviewReport, ScriptPreviewValue } from './scriptPreviewHelpers';
import { ScriptDiagnosticsList, ScriptPreviewPanel } from './ScriptDiagnosticsAndPreview';
import { ScriptAiAssistantPanel } from './ScriptAiAssistantPanel';

export type { ScriptDiagnostic, ScriptPreviewReport, ScriptPreviewValue };

const txt = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

type ValidationResponse = {
  valid: boolean;
  diagnostics: ScriptDiagnostic[];
};

type FormatResponse = ValidationResponse & { formatted: string };

type Props = {
  value: string;
  disabled?: boolean;
  connectedInputPorts?: readonly string[];
  /** 使用暂存参数运行当前节点；由节点配置弹窗提供。 */
  onRunPreview?: () => void;
  previewBusy?: boolean;
  preview?: ScriptPreviewReport;
  /** 配置弹窗判定当前不能测试时的原因。 */
  previewBlockedReason?: string;
  onChange: (value: string) => void;
};

export default function ScriptEditor({ value, disabled, connectedInputPorts, onRunPreview, previewBusy, preview, previewBlockedReason, onChange }: Props) {
  const { mode } = useThemeMode();
  const { lang } = useI18n();
  const langRef = useRef(lang);
  langRef.current = lang;
  const text = useCallback((zh: string, en: string) => txt(langRef.current, zh, en), []);
  const snippetItems = useMemo(() => buildSnippets(lang), [lang]);
  const apiGroups = useMemo(() => buildApiGroups(lang), [lang]);
  const viewRef = useRef<EditorView | null>(null);
  const cacheRef = useRef(new Map<string, ScriptCompletion[]>());
  const [diagnostics, setDiagnostics] = useState<ScriptDiagnostic[]>([]);
  const [valid, setValid] = useState(true);
  // 校验结果对应的源码：输入后、防抖请求返回前不能再显示上一次的“通过”。
  const [validatedSource, setValidatedSource] = useState<string>();
  const [validating, setValidating] = useState(false);
  const [formatting, setFormatting] = useState(false);
  const [formatError, setFormatError] = useState<string>();
  const [serverError, setServerError] = useState<string>();
  const [fullscreen, setFullscreen] = useState(false);
  const [showApi, setShowApi] = useState(false);
  const [showAi, setShowAi] = useState(false);
  const [snippet, setSnippet] = useState<string>();
  const [previewOpen, setPreviewOpen] = useState(true);
  const [signature, setSignature] = useState<SignatureHint>();

  const ports = useMemo(
    () => (connectedInputPorts ?? []).filter(port => /^[a-h]$/i.test(port)).map(port => port.toLowerCase()),
    [connectedInputPorts]
  );
  const errorCount = diagnostics.filter(item => item.severity.toLowerCase() === 'error').length;
  const pendingValidation = validatedSource !== value;
  // 全屏时给预览面板留出固定高度；否则固定 100vh-210px 的编辑器会把面板裁出视口。
  const editorHeight = fullscreen ? (preview ? 'calc(100vh - 370px)' : 'calc(100vh - 210px)') : '260px';

  // 每次新结果（或请求失败）自动展开预览，避免用户只看到变化的标签却看不到内容。
  useEffect(() => {
    if (preview?.receivedAt || preview?.error) setPreviewOpen(true);
  }, [preview?.receivedAt, preview?.error]);

  const validate = useCallback(async (source: string, signal?: AbortSignal) => {
    setValidating(true);
    try {
      const result = await apiJson<ValidationResponse>(scripts.validate, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ source }),
        signal,
        timeoutMs: 5000,
        errorLabel: text('脚本校验失败', 'Script validation failed')
      });
      setDiagnostics(result.diagnostics ?? []);
      setValid(result.valid);
      setValidatedSource(source);
      setServerError(undefined);
    } catch (error) {
      if (isAbortError(error)) return;
      setServerError(text('脚本校验服务不可用；仍可保存并运行，但错误会在执行时返回。', 'The script validation service is unavailable; you can still save and run, but errors will surface at execution time.'));
    } finally {
      setValidating(false);
    }
  }, [text]);

  const formatSource = useCallback(async () => {
    if (disabled || formatting) return;
    const view = viewRef.current;
    const source = view ? view.state.doc.toString() : value;
    if (!source.trim()) return;
    setFormatting(true);
    setFormatError(undefined);
    try {
      const result = await apiJson<FormatResponse>(scripts.format, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ source }),
        timeoutMs: 5000,
        errorLabel: text('脚本格式化失败', 'Script formatting failed')
      });
      if (!result.valid) {
        setDiagnostics(result.diagnostics ?? []);
        setValid(false);
        setValidatedSource(source);
        setFormatError(text('脚本存在语法错误，已保留原内容。', 'The script has syntax errors; the original content was kept.'));
        return;
      }
      if (!view || result.formatted === source) return;
      const anchor = Math.min(view.state.selection.main.head, result.formatted.length);
      view.dispatch({
        changes: { from: 0, to: view.state.doc.length, insert: result.formatted },
        selection: { anchor }
      });
      setDiagnostics([]);
      setValidatedSource(undefined);
      view.focus();
    } catch (error) {
      if (isAbortError(error)) return;
      setFormatError(text('格式化服务不可用，请稍后重试。', 'The formatting service is unavailable. Please try again later.'));
    } finally {
      setFormatting(false);
    }
  }, [disabled, formatting, text, value]);
  const formatRef = useRef(formatSource);
  formatRef.current = formatSource;

  useEffect(() => {
    // 源码变化后旧的格式化失败提示已过期。
    setFormatError(undefined);
    if (disabled) return;
    const controller = new AbortController();
    const timer = window.setTimeout(() => void validate(value, controller.signal), 500);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [disabled, validate, value]);

  useEffect(() => {
    if (!fullscreen) return;
    const close = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return;
      event.preventDefault();
      event.stopPropagation();
      setFullscreen(false);
    };
    window.addEventListener('keydown', close, true);
    return () => window.removeEventListener('keydown', close, true);
  }, [fullscreen]);

  const insertText = useCallback((rawText: string, cursorOffset = rawText.length) => {
    const view = viewRef.current;
    if (!view || disabled) return;
    const { from, to } = view.state.selection.main;
    view.dispatch({
      changes: { from, to, insert: rawText },
      selection: { anchor: from + Math.max(0, Math.min(cursorOffset, rawText.length)) }
    });
    view.focus();
  }, [disabled]);

  const completionSource = useCallback(async (context: CompletionContext): Promise<CompletionResult | null> => {
    const portContext = context.matchBefore(/Input\.(?:Number|Integer|Boolean|Text|Numbers|Points)\("[^"]*$/);
    if (portContext) {
      const quote = portContext.text.lastIndexOf('"');
      const partial = portContext.text.slice(quote + 1);
      const from = context.pos - partial.length;
      const source = context.state.doc.toString();
      const key = `port:${partial}|${ports.join(',')}`;
      let items = cacheRef.current.get(key);
      if (!items) {
        try {
          items = await apiJson<ScriptCompletion[]>(scripts.complete, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ source, offset: context.pos, ports }),
            timeoutMs: 2500
          });
          cacheRef.current.set(key, items);
        } catch {
          items = (ports.length ? ports : ['a', 'b', 'c', 'd', 'e', 'f', 'g', 'h'])
            .filter(port => port.startsWith(partial))
            .map(port => ({ label: port, kind: 'Port', detail: text('脚本输入', 'Script input'), insertText: port }));
        }
      }
      return {
        from,
        options: items.map(item => ({
          label: item.label,
          detail: item.detail,
          type: item.kind.toLowerCase(),
          apply: (view, _completion, applyFrom, applyTo) => {
            view.dispatch({
              changes: { from: applyFrom, to: applyTo, insert: item.insertText },
              selection: { anchor: applyFrom + item.insertText.length }
            });
          }
        }))
      };
    }

    const match = context.matchBefore(/[\w.]*/);
    if (!match || (match.from === match.to && !context.explicit)) return null;
    const source = context.state.doc.toString();
    const afterDot = match.text.includes('.') ? match.from + match.text.lastIndexOf('.') + 1 : match.from;
    // 不在前端缓存这里的成员补全：var gray = new Mat() 等声明会改变 gray. 的结果，
    // 而缓存键只有 match.text，会在后续输入中复用过期候选。
    let items: ScriptCompletion[];
    try {
      items = await apiJson<ScriptCompletion[]>(scripts.complete, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ source, offset: context.pos, ports }),
        timeoutMs: 2500
      });
    } catch {
      const token = match.text.split('.').pop() ?? match.text;
      items = localCompletions(lang).filter(item => item.label.toLowerCase().startsWith(token.toLowerCase()));
    }
    return {
      from: afterDot,
      options: items.map(item => ({
        label: item.label,
        detail: item.detail,
        type: item.kind.toLowerCase(),
        apply: (view, _completion, applyFrom, applyTo) => {
          const insert = item.insertText;
          const cursor = insert.endsWith('""') ? insert.length - 1 : insert.length;
          view.dispatch({
            changes: { from: applyFrom, to: applyTo, insert },
            selection: { anchor: applyFrom + cursor }
          });
        }
      }))
    };
  }, [lang, ports, text]);

  // 诊断结果放进 ref 而不是依赖数组：linter 扩展一旦依赖 diagnostics，每次校验返回（500ms 防抖后）
  // 都会重建整个 extensions 数组，连带 StreamLanguage 语言定义与自动补全一起 reconfigure，
  // 长脚本下等于每敲一次就整编辑器重建一次。
  const diagnosticsRef = useRef<ScriptDiagnostic[]>([]);
  const lintExtension = useMemo(() => linter((view): Diagnostic[] => {
    const doc = view.state.doc;
    return diagnosticsRef.current.map(item => {
      const lineNumber = Math.max(1, Math.min(item.line, doc.lines));
      const line = doc.line(lineNumber);
      const from = Math.min(line.to, line.from + Math.max(0, item.column - 1));
      const to = Math.min(line.to, Math.max(from + 1, from));
      return {
        from,
        to,
        severity: item.severity.toLowerCase() === 'warning' ? 'warning' : 'error',
        message: `${item.code}: ${item.message}`
      };
    });
  }, { delay: 0 }), []);

  useEffect(() => {
    diagnosticsRef.current = diagnostics;
    // 诊断是服务端异步返回的：doc 没变也要让编辑器重新取一次。
    if (viewRef.current) forceLinting(viewRef.current);
  }, [diagnostics]);

  const signatureListener = useMemo(() => EditorView.updateListener.of((update) => {
    if (!update.selectionSet && !update.docChanged) return;
    const head = update.state.selection.main.head;
    setSignature(signatureAt(update.state.doc.toString(), head));
  }), []);

  const extensions = useMemo(() => [
    // legacy-modes 与 language 各自打包了 streamparser 类型，运行时对象兼容；仅类型声明不同。
    StreamLanguage.define(csharp as never),
    EditorView.lineWrapping,
    autocompletion({ override: [completionSource], activateOnTyping: true }),
    lintExtension,
    scriptHoverExtension(lang),
    signatureListener,
    // Ctrl+Enter 交给节点配置弹窗的全局快捷键，避免编辑器内再绑一次导致同一次按键
    // 既校验又触发节点测试（keymap 只 preventDefault，不阻断冒泡）。
    keymap.of([
      { key: 'Mod-Space', run: startCompletion },
      { key: 'Shift-Alt-f', run: () => { void formatRef.current(); return true; } }
    ])
  ], [completionSource, lintExtension, signatureListener, lang]);

  const jumpTo = (item: ScriptDiagnostic) => {
    const view = viewRef.current;
    if (!view) return;
    const lineNumber = Math.max(1, Math.min(item.line, view.state.doc.lines));
    const line = view.state.doc.line(lineNumber);
    const anchor = Math.min(line.to, line.from + Math.max(0, item.column - 1));
    view.dispatch({ selection: { anchor }, scrollIntoView: true });
    view.focus();
  };

  const jumpToLine = (lineNumber: number) => {
    const view = viewRef.current;
    if (!view) return;
    const line = view.state.doc.line(Math.max(1, Math.min(lineNumber, view.state.doc.lines)));
    view.dispatch({ selection: { anchor: line.from }, scrollIntoView: true });
    view.focus();
  };

  const handleAdoptAiSource = useCallback((nextSource: string) => {
    if (disabled) return;
    onChange(nextSource);
    setValidatedSource(undefined);
  }, [disabled, onChange]);

  return (
    <div className={'script-editor' + (fullscreen ? ' is-fullscreen' : '')} aria-label={text('C# 脚本编辑器', 'C# script editor')}>
      <div className="script-editor-toolbar">
        <Space size={6} wrap>
          <Tag color={serverError ? 'orange' : pendingValidation ? 'default' : valid ? 'green' : 'red'}>
            {serverError ? text('校验不可用', 'Validation unavailable')
              : pendingValidation ? text('待校验', 'Pending validation')
                : validating ? text('校验中', 'Validating')
                  : valid ? text('通过', 'Passed')
                    : text(`${errorCount} 个错误`, `${errorCount} errors`)}
          </Tag>
          {onRunPreview && <Tooltip title={previewBlockedReason ?? text('用暂存参数运行当前节点，结果显示在下方（Ctrl+Enter）', 'Run the current node with staged parameters; results appear below (Ctrl+Enter)')}>
            <Button size="small" type="primary" loading={previewBusy}
              disabled={disabled || previewBusy || Boolean(previewBlockedReason)}
              onClick={onRunPreview}>{text('运行预览', 'Run preview')}</Button>
          </Tooltip>}
          <Button size="small" disabled={disabled || validating} onClick={() => void validate(value)}>{text('校验', 'Validate')}</Button>
          <Tooltip title={text('整理缩进与换行（Shift+Alt+F）', 'Tidy indentation and line breaks (Shift+Alt+F)')}>
            <Button size="small" loading={formatting} disabled={disabled || formatting}
              onClick={() => void formatSource()}>{text('格式化', 'Format')}</Button>
          </Tooltip>
          <Select size="small" className="script-editor-snippet-select" placeholder={text('插入片段', 'Insert snippet')} value={snippet}
            disabled={disabled} options={snippetItems.map(item => ({ label: item.label, value: item.value }))}
            onChange={(next) => {
              const item = snippetItems.find(candidate => candidate.value === next);
              if (item) insertText(item.code, item.code.length);
              setSnippet(undefined);
            }} />
          <Tooltip title={text('显示可用脚本 API', 'Show available script API')}>
            <Button size="small" onClick={() => setShowApi(current => !current)}>{showApi ? text('隐藏 API', 'Hide API') : 'API'}</Button>
          </Tooltip>
          <Tooltip title={text('打开 AI 脚本生成、修复与安全审查助手', 'Open AI script generation, fix, and security review assistant')}>
            <Button size="small" type={showAi ? 'primary' : 'default'} aria-pressed={showAi}
              onClick={() => setShowAi(current => !current)}>
              {text('AI 助手', 'AI Assistant')}
            </Button>
          </Tooltip>
          <Tooltip title={fullscreen ? text('退出全屏（Esc）', 'Exit fullscreen (Esc)') : text('全屏编辑', 'Fullscreen editing')}>
            <Button size="small" onClick={() => setFullscreen(current => !current)}>{fullscreen ? text('退出全屏', 'Exit fullscreen') : text('全屏', 'Fullscreen')}</Button>
          </Tooltip>
        </Space>
      </div>
      {showAi && (
        <ScriptAiAssistantPanel
          source={value}
          ports={ports}
          diagnostics={diagnostics}
          disabled={disabled}
          onAdoptSource={handleAdoptAiSource}
          onJumpToLine={jumpToLine}
          text={text}
        />
      )}
      <div className={'script-editor-main' + (showApi ? ' with-api' : '')}>
        <div className="script-editor-code">
          <CodeMirror
            value={value}
            height={editorHeight}
            theme={mode === 'dark' ? oneDark : 'light'}
            editable={!disabled}
            extensions={extensions}
            basicSetup={{
              lineNumbers: true,
              foldGutter: true,
              highlightActiveLine: true,
              highlightActiveLineGutter: true,
              bracketMatching: true,
              closeBrackets: true,
              autocompletion: false
            }}
            onCreateEditor={(view) => {
              viewRef.current = view;
              setSignature(signatureAt(view.state.doc.toString(), view.state.selection.main.head));
            }}
            onChange={(next) => onChange(next)}
          />
          {signature && <div className="script-editor-signature" aria-label={text('当前函数签名', 'Current function signature')}>
            <code>{signature.name}(</code>
            {signature.parameters.map((parameter, index) => <span key={`${parameter}-${index}`}
              className={index === signature.active ? 'is-active' : undefined}>
              {parameter}{index < signature.parameters.length - 1 ? ', ' : ''}
            </span>)}
            <code>)</code>
          </div>}
          {serverError && <Alert type="warning" showIcon title={serverError} className="script-editor-alert" />}
          {formatError && <Alert type="warning" showIcon title={formatError} className="script-editor-alert" />}
          <ScriptDiagnosticsList diagnostics={diagnostics} onJumpToDiagnostic={jumpTo} />
        </div>
        {showApi && <aside className="script-editor-api">
          {apiGroups.map(group => <details key={group.title} open>
            <summary>{group.title}</summary>
            {group.items.map(([apiText, detail]) => <button key={apiText} type="button" disabled={disabled}
              onClick={() => insertText(apiText)} title={detail}>
              <code>{apiText}</code><span>{detail}</span>
            </button>)}
          </details>)}
        </aside>}
      </div>
      <ScriptPreviewPanel
        preview={preview}
        previewBusy={previewBusy}
        previewOpen={previewOpen}
        onTogglePreview={() => setPreviewOpen(current => !current)}
        onJumpToLine={jumpToLine}
        text={text}
      />
    </div>
  );
}
