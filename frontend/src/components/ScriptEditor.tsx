import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Select, Space, Tag, Tooltip } from 'antd';
import CodeMirror from '@uiw/react-codemirror';
import { autocompletion, startCompletion, type CompletionContext, type CompletionResult } from '@codemirror/autocomplete';
import { StreamLanguage } from '@codemirror/language';
import { csharp } from '@codemirror/legacy-modes/mode/clike';
import { forceLinting, linter, type Diagnostic } from '@codemirror/lint';
import { oneDark } from '@codemirror/theme-one-dark';
import { EditorView, hoverTooltip, keymap } from '@codemirror/view';
import { apiJson, isAbortError } from '../services/apiClient';
import { scripts } from '../services/endpoints';
import { scriptDocAt, signatureAt, type SignatureHint } from '../domain/scriptSignature';
import { useThemeMode } from '../editor/theme';
import { useI18n } from '../i18n/provider';
import type { Lang } from '../i18n/lang';

const txt = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

export type ScriptDiagnostic = {
  line: number;
  column: number;
  severity: string;
  code: string;
  message: string;
};

type ScriptCompletion = {
  label: string;
  kind: string;
  detail: string;
  insertText: string;
};

type ValidationResponse = {
  valid: boolean;
  diagnostics: ScriptDiagnostic[];
};

type FormatResponse = ValidationResponse & { formatted: string };

export type ScriptPreviewValue = {
  type: string;
  display: string;
  value?: unknown;
};

/** 节点测试结果中与 script.csharp 相关的精简视图，由配置弹窗从 RunResult 提取。 */
export type ScriptPreviewReport = {
  success: boolean;
  error?: string | null;
  durationMs: number;
  summary: Record<string, unknown>;
  inputs?: Record<string, ScriptPreviewValue> | null;
  outputs?: Record<string, ScriptPreviewValue> | null;
  imageUrl?: string;
  receivedAt?: string;
  stale?: boolean;
  draft?: boolean;
};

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

/** 预览面板只展示脚本实际写出的标量结果；diagnostics 是字符串化端口，放进表格只会干扰阅读。 */
const PREVIEW_OUTPUT_PORTS = new Set(['result', 'number', 'text', 'boolean', 'json']);

function previewNumber(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

function previewText(value: unknown): string | undefined {
  return typeof value === 'string' && value.length > 0 ? value : undefined;
}

function previewLogs(value: unknown): string[] {
  return Array.isArray(value) ? value.filter((line): line is string => typeof line === 'string') : [];
}

function previewValueText(item: ScriptPreviewValue): string {
  if (item.display) return item.display;
  if (item.value === null || item.value === undefined) return '—';
  return typeof item.value === 'object' ? JSON.stringify(item.value) : String(item.value);
}

/** 运行时错误里的原始行号：generic 异常用 "at line N"，ScriptUserException 用 "(line N)"。 */
function runtimeErrorLine(error?: string | null): number | undefined {
  const match = error?.match(/\bline (\d+)\b/i);
  return match ? Number(match[1]) : undefined;
}

function localCompletions(lang: Lang): ScriptCompletion[] {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { label: 'Input', kind: 'Variable', detail: text('类型化输入', 'Typed input'), insertText: 'Input' },
    { label: 'Output', kind: 'Variable', detail: text('类型化输出', 'Typed output'), insertText: 'Output' },
    { label: 'Image', kind: 'Variable', detail: text('输入 Mat 或 null', 'Input Mat or null'), insertText: 'Image' },
    { label: 'Log', kind: 'Method', detail: 'void Log(string message)', insertText: 'Log(' },
    { label: 'Fail', kind: 'Method', detail: 'void Fail(string code, string message)', insertText: 'Fail(' },
    { label: 'Mat', kind: 'Type', detail: text('OpenCvSharp.Mat（推荐配合 using 语句）', 'OpenCvSharp.Mat (use with a using statement)'), insertText: 'Mat' },
    { label: 'using', kind: 'Snippet', detail: text('自动释放 Mat 非托管内存', 'Releases Mat unmanaged memory'), insertText: 'using (var mat = new Mat())\n{\n    \n}' },
    { label: 'Cv2', kind: 'Type', detail: 'OpenCvSharp.Cv2', insertText: 'Cv2' },
    { label: 'for', kind: 'Keyword', detail: text('循环', 'Loop'), insertText: 'for (var i = 0; i < ; i++) {\n    \n}' },
    { label: 'if', kind: 'Keyword', detail: text('条件', 'Condition'), insertText: 'if () {\n    \n}' }
  ];
}

function buildSnippets(lang: Lang) {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  const noImage = text('未连接输入图像', 'Input image not connected');
  return [
    { label: text('数值输出', 'Numeric output'), value: 'number', code: 'Output.Number = Input.Number("a") * 2;' },
    { label: text('灰度转换', 'Grayscale conversion'), value: 'gray', code: `if (Image is null) Fail("E_NO_IMAGE", "${noImage}");\nusing (var gray = new Mat())\n{\n    Cv2.CvtColor(Image!, gray, ColorConversionCodes.BGR2GRAY);\n    Output.Image = gray;\n}` },
    { label: text('阈值', 'Threshold'), value: 'threshold', code: `if (Image is null) Fail("E_NO_IMAGE", "${noImage}");\nusing (var binary = new Mat())\n{\n    Cv2.Threshold(Image!, binary, 128, 255, ThresholdTypes.Binary);\n    Output.Image = binary;\n}` },
    {
      label: text('异常处理', 'Exception handling'), value: 'try',
      code: 'try {\n    \n} catch (OpenCvSharpException ex) {\n    Fail("E_CV", ex.Message);\n}'
    },
    { label: text('JSON 输出', 'JSON output'), value: 'json', code: 'Output.Json = "{\\"ok\\":true}";' },
    {
      label: text('轮廓统计', 'Contour stats'), value: 'contours',
      code: `if (Image is null) Fail("E_NO_IMAGE", "${noImage}");\nusing (var gray = new Mat())\nusing (var binary = new Mat())\n{\n    Cv2.CvtColor(Image!, gray, ColorConversionCodes.BGR2GRAY);\n    Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Otsu);\n    Cv2.FindContours(binary, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);\n    var areas = contours.Select(item => Cv2.ContourArea(item)).OrderByDescending(area => area).ToArray();\n    Output.Json = "{\\"count\\":" + contours.Length + ",\\"largest\\":" + (areas.Length > 0 ? areas[0] : 0) + "}";\n}`
    }
  ];
}

function buildApiGroups(lang: Lang): Array<{ title: string; items: Array<[string, string]> }> {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    {
      title: text('脚本全局', 'Script globals'),
      items: [
        ['Input.Number("a")', text('读取数值输入', 'Read numeric input')],
        ['Input.Text("a")', text('读取文本输入', 'Read text input')],
        ['Input.Numbers("a")', text('读取数值列表', 'Read numeric list')],
        ['Input.Points("a")', text('读取点列表', 'Read point list')],
        ['Output.Result = ', text('写入主结果', 'Write primary result')],
        ['Output.Number = ', text('写入数值结果', 'Write numeric result')],
        ['Output.Text = ', text('写入文本结果', 'Write text result')],
        ['Output.Boolean = ', text('写入布尔结果', 'Write boolean result')],
        ['Output.Json = ', text('写入 JSON 结果', 'Write JSON result')],
        ['Output.Image = ', text('写入图像结果', 'Write image result')],
        ['Log("...")', text('写入脚本日志', 'Write script log')],
        ['Fail("E_CODE", "...")', text('终止脚本', 'Abort the script')]
      ]
    },
    {
      title: text('常用类型', 'Common types'),
      items: [
        ['using (var m = new Mat()) { }', text('自动释放 Mat 内存（赋值 Output.Image 会立即克隆）', 'Releases Mat memory automatically (assigning Output.Image clones immediately)')],
        ['Mat', text('OpenCV 图像', 'OpenCV image')],
        ['MatType', text('像素类型 CV_8UC1 等', 'Pixel type such as CV_8UC1')],
        ['Scalar', text('颜色/标量', 'Color / scalar')],
        ['Point', text('整数点', 'Integer point')],
        ['Point2f', text('浮点像素点', 'Floating-point pixel point')],
        ['Rect', text('矩形', 'Rectangle')],
        ['Size', text('尺寸', 'Size')],
        ['Cv2', text('OpenCV 静态方法', 'OpenCV static methods')]
      ]
    },
    {
      title: text('常量', 'Constants'),
      items: [
        ['ColorConversionCodes.BGR2GRAY', text('彩色转灰度', 'Color to grayscale')],
        ['ThresholdTypes.Otsu', text('自动阈值', 'Automatic threshold')],
        ['MorphTypes.Open', text('开运算', 'Opening')],
        ['MatType.CV_8UC1', text('8 位单通道', '8-bit single channel')],
        ['RetrievalModes.External', text('只取外轮廓', 'External contours only')],
        ['ContourApproximationModes.ApproxSimple', text('简化轮廓点', 'Simplify contour points')],
        ['TemplateMatchModes.CCoeffNormed', text('归一化模板匹配', 'Normalized template matching')],
        ['NormTypes.INF', text('无穷范数', 'Infinity norm')],
        ['InterpolationFlags.Linear', text('双线性插值', 'Bilinear interpolation')],
        ['BorderTypes.Constant', text('常量边界', 'Constant border')],
        ['Scalar.Red', text('红色标量', 'Red scalar')]
      ]
    },
    {
      title: text('允许的 Cv2', 'Allowed Cv2'),
      items: [
        ['Cv2.CvtColor(', text('颜色空间转换', 'Color space conversion')],
        ['Cv2.Mean(', text('均值', 'Mean')],
        ['Cv2.Threshold(', text('固定/自动阈值', 'Fixed / automatic threshold')],
        ['Cv2.GaussianBlur(', text('高斯滤波', 'Gaussian blur')],
        ['Cv2.FindContours(', text('轮廓提取', 'Contour extraction')],
        ['Cv2.ContourArea(', text('轮廓面积', 'Contour area')],
        ['Cv2.ApproxPolyDP(', text('多边形逼近', 'Polygon approximation')],
        ['Cv2.ConnectedComponentsWithStats(', text('连通域统计', 'Connected components with stats')],
        ['Cv2.Kmeans(', text('K-means 聚类', 'K-means clustering')],
        ['Cv2.MinMaxLoc(', text('极值定位', 'Min/max location')],
        ['Cv2.MatchTemplate(', text('模板匹配', 'Template matching')],
        ['Cv2.SolvePnP(', text('位姿求解', 'PnP pose solving')],
        ['Cv2.ImDecode(', text('字节解码', 'Decode bytes')],
        ['Cv2.ImEncode(', text('编码为字节', 'Encode to bytes')]
      ]
    }
  ];
}

const scriptHoverExtension = (lang: Lang) => hoverTooltip((view, position) => {
  const line = view.state.doc.lineAt(position);
  const hit = scriptDocAt(line.text, position - line.from, lang);
  if (!hit) return null;
  return {
    pos: line.from + hit.from,
    end: line.from + hit.to,
    above: true,
    create: () => {
      const dom = document.createElement('div');
      dom.className = 'script-editor-hover-doc';
      if (hit.doc.signature) {
        const signature = document.createElement('code');
        signature.textContent = hit.doc.signature;
        dom.append(signature);
      }
      const description = document.createElement('p');
      description.textContent = hit.doc.description;
      dom.append(description);
      return { dom };
    }
  };
});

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
  const [snippet, setSnippet] = useState<string>();
  const [previewOpen, setPreviewOpen] = useState(true);
  const [signature, setSignature] = useState<SignatureHint>();

  const ports = useMemo(
    () => (connectedInputPorts ?? []).filter(port => /^[a-h]$/i.test(port)).map(port => port.toLowerCase()),
    [connectedInputPorts]
  );
  const previewSummary = preview?.summary ?? {};
  const compileMs = previewNumber(previewSummary.compileMs);
  const executeMs = previewNumber(previewSummary.executeMs);
  const ticks = previewNumber(previewSummary.ticks);
  const sourceHash = previewText(previewSummary.sourceHash);
  const rawOutputImage = previewText(previewSummary.outputImage);
  const outputImageSize = rawOutputImage === 'none' ? undefined : rawOutputImage;
  const logs = previewLogs(previewSummary.logs);
  const inputEntries = Object.entries(preview?.inputs ?? {});
  const outputEntries = Object.entries(preview?.outputs ?? {}).filter(([name]) => PREVIEW_OUTPUT_PORTS.has(name.toLowerCase()));
  const errorCount = diagnostics.filter(item => item.severity.toLowerCase() === 'error').length;
  const pendingValidation = validatedSource !== value;
  const errorLine = runtimeErrorLine(preview?.error);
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
          <Tooltip title={fullscreen ? text('退出全屏（Esc）', 'Exit fullscreen (Esc)') : text('全屏编辑', 'Fullscreen editing')}>
            <Button size="small" onClick={() => setFullscreen(current => !current)}>{fullscreen ? text('退出全屏', 'Exit fullscreen') : text('全屏', 'Fullscreen')}</Button>
          </Tooltip>
        </Space>
      </div>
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
          {diagnostics.length > 0 && <div className="script-editor-diagnostics">
            {diagnostics.map((item, index) => (
              <button key={`${item.code}-${item.line}-${item.column}-${index}`} type="button"
                className={'script-editor-diagnostic ' + item.severity.toLowerCase()}
                onClick={() => jumpTo(item)}>
                <span>{item.line}:{item.column}</span>
                <span>{item.code}</span>
                <span>{item.message}</span>
              </button>
            ))}
          </div>}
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
      {preview && <section className="script-editor-preview" aria-label={text('脚本运行预览', 'Script run preview')}>
        <button type="button" className="script-editor-preview-heading" aria-expanded={previewOpen}
          onClick={() => setPreviewOpen(current => !current)}>
          <span aria-hidden="true">{previewOpen ? '▾' : '▸'}</span>
          <strong>{text('运行预览', 'Run preview')}</strong>
          {previewBusy
            ? <Tag color="processing">{text('运行中', 'Running')}</Tag>
            : preview.stale
              ? <Tag color="gold">{text('当前脚本已变更', 'Script changed since this run')}</Tag>
              : preview.success ? <Tag color="success">{text('成功', 'Success')}</Tag> : <Tag color="error">{text('失败', 'Failed')}</Tag>}
          {preview.draft === false && <Tag>{text('流程结果', 'Workflow result')}</Tag>}
          <span>{text(`${preview.durationMs.toFixed(2)} 毫秒`, `${preview.durationMs.toFixed(2)} ms`)}</span>
          {preview.receivedAt && <span>{new Date(preview.receivedAt).toLocaleTimeString()}</span>}
        </button>
        {previewOpen && <div className="script-editor-preview-body">
          {preview.error && <Alert type="error" showIcon title={text('脚本执行失败', 'Script execution failed')} description={<div>
            <pre>{preview.error}</pre>
            {errorLine !== undefined && !preview.stale && <Button type="link" size="small" className="script-editor-preview-jump"
              onClick={() => jumpToLine(errorLine)}>{text(`跳转到第 ${errorLine} 行`, `Jump to line ${errorLine}`)}</Button>}
          </div>} />}
          {(compileMs !== undefined || executeMs !== undefined || ticks !== undefined || sourceHash || outputImageSize) && <div className="script-editor-preview-metrics">
            {compileMs !== undefined && <span><b>{text('编译', 'Compile')}</b> {compileMs.toFixed(2)} ms</span>}
            {executeMs !== undefined && <span><b>{text('执行', 'Execute')}</b> {executeMs.toFixed(2)} ms</span>}
            {ticks !== undefined && <span><b>ticks</b> {ticks.toLocaleString()}</span>}
            {outputImageSize && <span><b>{text('图像', 'Image')}</b> {outputImageSize}</span>}
            {sourceHash && <span title={sourceHash}><b>{text('源码', 'Source')}</b> {sourceHash.length > 12 ? `${sourceHash.slice(0, 12)}…` : sourceHash}</span>}
          </div>}
          {(inputEntries.length > 0 || outputEntries.length > 0) && <div className="script-editor-preview-tables">
            {inputEntries.length > 0 && <div>
              <div className="script-editor-preview-title">{text('本次输入', 'Inputs for this run')}</div>
              <table>
                <thead><tr><th scope="col">{text('端口', 'Port')}</th><th scope="col">{text('类型', 'Type')}</th><th scope="col">{text('值', 'Value')}</th></tr></thead>
                <tbody>{inputEntries.map(([name, item]) => <tr key={name}>
                  <td>{name}</td><td>{item.type}</td><td title={previewValueText(item)}>{previewValueText(item)}</td>
                </tr>)}</tbody>
              </table>
            </div>}
            {outputEntries.length > 0 && <div>
              <div className="script-editor-preview-title">{text('脚本输出', 'Script outputs')}</div>
              <table>
                <thead><tr><th scope="col">{text('端口', 'Port')}</th><th scope="col">{text('类型', 'Type')}</th><th scope="col">{text('值', 'Value')}</th></tr></thead>
                <tbody>{outputEntries.map(([name, item]) => <tr key={name}>
                  <td>{name}</td><td>{item.type}</td><td title={previewValueText(item)}>{previewValueText(item)}</td>
                </tr>)}</tbody>
              </table>
            </div>}
          </div>}
          {logs.length > 0 && <div className="script-editor-preview-logs">
            <div className="script-editor-preview-title">{text('脚本日志', 'Script log')}</div>
            <ol>{logs.map((line, index) => <li key={index}>{line}</li>)}</ol>
          </div>}
          {preview.imageUrl && <figure className="script-editor-preview-image">
            <img src={preview.imageUrl} alt={text('脚本输出图像预览', 'Script output image preview')} loading="lazy" />
            <figcaption>{text('输出图像', 'Output image')}{outputImageSize ? ` · ${outputImageSize}` : ''}</figcaption>
          </figure>}
        </div>}
      </section>}
    </div>
  );
}
