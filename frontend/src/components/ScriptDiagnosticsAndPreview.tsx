import { Alert, Button, Tag } from 'antd';
import {
  PREVIEW_OUTPUT_PORTS,
  previewLogs,
  previewNumber,
  previewText,
  previewValueText,
  runtimeErrorLine,
  type ScriptDiagnostic,
  type ScriptPreviewReport
} from './scriptPreviewHelpers';

type Props = {
  diagnostics: ScriptDiagnostic[];
  preview?: ScriptPreviewReport;
  previewBusy?: boolean;
  previewOpen: boolean;
  onTogglePreview: () => void;
  onJumpToDiagnostic: (item: ScriptDiagnostic) => void;
  onJumpToLine: (lineNumber: number) => void;
  text: (zh: string, en: string) => string;
};

export function ScriptDiagnosticsList({
  diagnostics,
  onJumpToDiagnostic
}: {
  diagnostics: ScriptDiagnostic[];
  onJumpToDiagnostic: (item: ScriptDiagnostic) => void;
}) {
  if (diagnostics.length === 0) return null;
  return (
    <div className="script-editor-diagnostics">
      {diagnostics.map((item, index) => (
        <button
          key={`${item.code}-${item.line}-${item.column}-${index}`}
          type="button"
          className={'script-editor-diagnostic ' + item.severity.toLowerCase()}
          onClick={() => onJumpToDiagnostic(item)}
        >
          <span>{item.line}:{item.column}</span>
          <span>{item.code}</span>
          <span>{item.message}</span>
        </button>
      ))}
    </div>
  );
}

export function ScriptPreviewPanel({
  preview,
  previewBusy,
  previewOpen,
  onTogglePreview,
  onJumpToLine,
  text
}: Omit<Props, 'diagnostics' | 'onJumpToDiagnostic'>) {
  if (!preview) return null;

  const previewSummary = preview.summary ?? {};
  const compileMs = previewNumber(previewSummary.compileMs);
  const executeMs = previewNumber(previewSummary.executeMs);
  const ticks = previewNumber(previewSummary.ticks);
  const sourceHash = previewText(previewSummary.sourceHash);
  const rawOutputImage = previewText(previewSummary.outputImage);
  const outputImageSize = rawOutputImage === 'none' ? undefined : rawOutputImage;
  const logs = previewLogs(previewSummary.logs);
  const inputEntries = Object.entries(preview.inputs ?? {});
  const outputEntries = Object.entries(preview.outputs ?? {}).filter(([name]) => PREVIEW_OUTPUT_PORTS.has(name.toLowerCase()));
  const errorLine = runtimeErrorLine(preview.error);

  return (
    <section className="script-editor-preview" aria-label={text('脚本运行预览', 'Script run preview')}>
      <button
        type="button"
        className="script-editor-preview-heading"
        aria-expanded={previewOpen}
        onClick={onTogglePreview}
      >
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
            onClick={() => onJumpToLine(errorLine)}>{text(`跳转到第 ${errorLine} 行`, `Jump to line ${errorLine}`)}</Button>}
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
    </section>
  );
}
