import { useCallback, useEffect, useRef, useState } from 'react';
import type { ParameterTuningPreviewResult, ValidationDatasetItem, WorkflowPayload } from '../domain/types';
import { isTuningPreview } from '../domain/tuningContracts';
import { withRequestTimeout } from '../services/requestTimeout';
import { apiJson } from '../services/apiClient';
import { apiUrl, runs } from '../services/endpoints';

type Params = { open: boolean; workflow: WorkflowPayload; nodeId?: string; sample?: ValidationDatasetItem; ready: boolean; autoPreview: boolean; revision: number };
type Operation = { controller: AbortController; key: string; fullWorkflow: boolean; automatic: boolean };

/** 连续拖动/输入时的合并窗口：轻量节点端到端预览目标 <=100ms，自动请求只保留最后一次修改。 */
export const AUTO_PREVIEW_DEBOUNCE_MS = 80;

export function useTuningPreview(params: Params) {
  const snapshot = JSON.stringify(params.workflow);
  const { sample } = params;
  const imageKey = JSON.stringify([params.nodeId, sample?.datasetId, sample?.itemId, sample?.sourceKind, sample?.sourceRef]);
  const key = JSON.stringify([snapshot, params.nodeId, params.revision, params.ready,
    sample?.datasetId, sample?.itemId, sample?.sourceKind, sample?.sourceRef, sample?.expectedDisposition, sample?.replayReady]);
  const latest = useRef({ ...params, snapshot, key, imageKey }); latest.current = { ...params, snapshot, key, imageKey };
  const active = useRef(false);
  const operation = useRef<Operation | undefined>(undefined);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const [state, setState] = useState<{ key: string; preview?: ParameterTuningPreviewResult; busy?: boolean; error?: string; automatic?: boolean; fullWorkflow?: boolean; roundTripMs?: number }>();
  const [background, setBackground] = useState<{ key: string; url: string; width?: number; height?: number }>();
  const invalidate = useCallback(() => {
    clearTimeout(timer.current); timer.current = undefined;
    operation.current?.controller.abort(); operation.current = undefined;
  }, []);
  useEffect(() => {
    active.current = params.open;
    setState(undefined);
    if (!params.open) setBackground(undefined);
    return () => { active.current = false; invalidate(); };
  }, [params.open, key, invalidate]);

  const run = useCallback(async (fullWorkflow: boolean, automatic = false): Promise<boolean> => {
    const context = latest.current;
    const sample = context.sample;
    if (!active.current || !context.ready || !sample?.replayReady || !context.nodeId) return false;
    const pending = operation.current;
    if (pending?.key === context.key && pending.fullWorkflow === fullWorkflow && (!pending.automatic || automatic)) return false;
    invalidate();
    const controller = new AbortController();
    const value: Operation = { controller, key: context.key, fullWorkflow, automatic };
    operation.current = value;
    setState({ key: context.key, busy: true, automatic, fullWorkflow });
    const owns = () => active.current && operation.current === value && latest.current.key === value.key;
    const startedAt = Date.now();
    try {
      const data: unknown = await withRequestTimeout(controller, 60_000, () =>
        apiJson<unknown>(apiUrl('tuning/preview'), {
          method: 'POST', signal: controller.signal,
          headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ datasetId: sample.datasetId,
            itemId: sample.itemId, workflow: JSON.parse(context.snapshot), targetNodeId: context.nodeId, fullWorkflow }),
          errorLabel: '离线预览失败'
        }));
      if (!owns() || controller.signal.aborted) return false;
      if (!isTuningPreview(data, sample.datasetId, sample.itemId, context.nodeId, fullWorkflow)
        || data.sourceKind !== sample.sourceKind || data.sourceRef !== sample.sourceRef
        || data.expectedDisposition !== sample.expectedDisposition
        || (data.selectedNodeReport && data.selectedNodeReport.nodeType !== context.workflow.nodes.find((node) => node.id === context.nodeId)?.type)) {
        throw new Error('预览响应与当前样本、节点或运行模式不匹配');
      }
      setState({ key: context.key, preview: data, roundTripMs: Math.max(0, Date.now() - startedAt) });
      setBackground(data.replay.previewAvailable ? { key: context.imageKey, url: runs.preview(data.replay.runId),
        width: data.replay.previewWidth, height: data.replay.previewHeight } : undefined);
      return true;
    } catch (reason) {
      if (owns()) setState({ key: context.key, error: controller.signal.aborted ? '离线预览超时（60 秒），请检查流程后重试。'
        : reason instanceof Error ? reason.message : '离线预览失败' });
      return false;
    } finally {
      if (operation.current === value) {
        operation.current = undefined;
        if (active.current && latest.current.key === context.key) setState((previous) => previous?.key === context.key ? { ...previous, busy: false } : previous);
      }
    }
  }, [invalidate]);

  const cancel = useCallback(() => {
    clearTimeout(timer.current); timer.current = undefined;
    const pending = operation.current;
    if (!pending) return;
    operation.current = undefined;
    pending.controller.abort();
    if (active.current) setState((previous) => previous?.key === latest.current.key ? { ...previous, busy: false } : previous);
  }, []);

  useEffect(() => {
    if (!params.open || !params.autoPreview || !params.ready || !sample?.replayReady || !params.nodeId) return;
    timer.current = setTimeout(() => { timer.current = undefined; void run(false, true); }, AUTO_PREVIEW_DEBOUNCE_MS);
    return () => {
      clearTimeout(timer.current); timer.current = undefined;
      if (operation.current?.automatic) {
        operation.current.controller.abort(); operation.current = undefined;
        if (active.current) setState((previous) => previous && { ...previous, busy: false });
      }
    };
  }, [params.open, params.autoPreview, params.ready, params.nodeId, sample?.replayReady, key, run]);

  const current = params.open && state?.key === key ? state : undefined;
  const preview = current?.preview;
  const image = params.open && background?.key === imageKey ? background : undefined;
  return { preview, busy: Boolean(current?.busy), error: current?.error, run, cancel,
    automatic: Boolean(current?.automatic), fullWorkflow: preview?.fullWorkflow ?? current?.fullWorkflow,
    roundTripMs: preview ? current?.roundTripMs : undefined,
    previewUrl: image?.url, imageWidth: image?.width, imageHeight: image?.height, backgroundStale: Boolean(image && !preview) };
}
