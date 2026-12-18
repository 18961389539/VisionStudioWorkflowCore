/**
 * 编辑器顶栏（App.tsx `Editor` 的 header）：菜单行 + 工作流身份行。
 * 从 App.tsx 拆出（巨型组件拆分，2026-10-23）；纯展示组件，闭包状态经分组 props 注入，
 * JSX 与原实现逐行一致。
 */
import { memo, useEffect, useState } from 'react';
import { Badge, Button, Dropdown, Tag, Tooltip, Typography, type MenuProps } from 'antd';
import { SecurityAccountBadge } from '../services/security';
import { APP_VERSION } from '../domain/version';
import { useI18n } from '../i18n/provider';
import { renameDecision } from '../domain/documentSync';
import { type LayoutPreset, type LayoutState } from '../editor/layout';

type EditorHeaderProps = {
  menus: {
    file?: MenuProps['items'];
    debug: MenuProps['items'];
    device: MenuProps['items'];
    production: MenuProps['items'];
    tools: MenuProps['items'];
    more: MenuProps;
  };
  onOpenCommand: () => void;
  onOpenShortcuts: () => void;
  /** 当前布局预设（工具菜单的选中态；custom 表示手动调整过） */
  layoutPreset: LayoutState['preset'];
  onApplyLayoutPreset: (preset: LayoutPreset) => void;
  templates: { show: () => void; openSaved: () => void };
  debug: { inSession: boolean; statusText: string };
  run: { running: boolean; debugBusy: boolean; onRun: () => void; onAbort: () => void; startedAt?: number; progress?: { completed: number; total: number } };
  workflow: { name: string; id: string; onRename: (name: string) => void; dirty: boolean; lastSavedAt?: Date };
  validation: { status: string; summary?: string; needsRevalidate: boolean; issueCount: number; busy: boolean; onValidate: () => void };
  catalogError?: string;
  save: { busy: boolean; onSave: () => void };
  scale?: {
    persona: 'engineer' | 'operator';
    readOnly: boolean;
    setPersona: (persona: 'engineer' | 'operator') => void;
    setReadOnly: (value: boolean) => void;
  };
};

/**
 * 运行中显示已用时间（2026-10-25）。长任务此前只有一个"中止"按钮：
 * 用户无法判断"后端在算"还是"连接掉了"，只能中止重来。
 */
function RunClock({ startedAt, label, progress }: { startedAt?: number; label: string; progress?: { completed: number; total: number } }) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);
  const seconds = startedAt ? Math.max(0, Math.floor((now - startedAt) / 1000)) : 0;
  const text = seconds >= 3600
    ? `${Math.floor(seconds / 3600)}:${String(Math.floor((seconds % 3600) / 60)).padStart(2, '0')}:${String(seconds % 60).padStart(2, '0')}`
    : `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
  const progressText = progress && progress.total > 0 ? ` · ${progress.completed}/${progress.total}` : '';
  return <span className="run-elapsed" title={label}>{label} {text}{progressText}</span>;
}

/**
 * 纯展示顶栏。memo 的前提是外壳侧把七个分组 props 全部 memo 化、回调全部稳定引用
 * （menus / templates / debug / run / workflow / validation / save），否则拖拽画布时
 * 这里会连同 6 组菜单构造结果一起重建。
 */
export default memo(function EditorHeader({ menus, layoutPreset, onApplyLayoutPreset, onOpenCommand, onOpenShortcuts, templates, debug, run, workflow, validation, catalogError, save, scale }: EditorHeaderProps) {
  // 语言切换入口此前不存在：词表与 Provider 都建好了，用户却只能靠改 localStorage 换语言（2026-10-25）。
  const { lang, toggleLang, dateLocale: locale } = useI18n();
  // 顶栏是英文界面里最显眼的一层：先把这一层的按钮/状态切过来，菜单项与面板内部文案仍按面板逐个迁移。
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return (
    <header className="topbar">
      <div className="topbar-menu-row">
        <div className="brand">VisionStudio <span>V{APP_VERSION}</span></div>
        {scale && <div className="topbar-scale" role="group" aria-label={text('编辑模式', 'Editor mode')}>
          <button type="button" aria-pressed={scale.persona === 'engineer'} onClick={() => scale.setPersona('engineer')}>{text('工程师', 'Engineer')}</button>
          <button type="button" aria-pressed={scale.persona === 'operator'} onClick={() => scale.setPersona('operator')}>{text('操作员', 'Operator')}</button>
          <button type="button" aria-pressed={scale.persona === 'operator' || scale.readOnly} disabled={scale.persona === 'operator'}
            title={text(scale.persona === 'operator' ? '操作员模式始终只读' : '只读运行：可以运行和查看，不能改流程', scale.persona === 'operator' ? 'Operator mode is always read-only' : 'Read-only run: inspect and run, without editing')}
            onClick={() => scale.setReadOnly(!scale.readOnly)}>{text('只读运行', 'Read-only')}</button>
        </div>}

        <div className="topbar-center">
          <Button className="topbar-file-action" type="text" onClick={templates.show}>{text('从模板新建', 'New from template')}</Button>
          <Button className="topbar-file-action" type="text" onClick={() => void templates.openSaved()}>{text('打开流程', 'Open workflow')}</Button>
          {menus.file && (
            <Dropdown menu={{ items: menus.file }} trigger={['click']}>
              <Button className="topbar-file-action" type="text">{text('文件', 'File')} <span className="menu-caret">▾</span></Button>
            </Dropdown>
          )}
          <span className="topbar-divider" />
          <Dropdown menu={{ items: menus.debug }} trigger={['click']}>
            <Button className="topbar-domain-action" type={debug.inSession ? 'primary' : 'default'} title={debug.inSession ? '打开调试菜单继续、运行节点或结束会话' : '节点运行、断点及调试会话'}>{debug.inSession ? `${text('调试', 'Debug')} · ${debug.statusText}` : text('运行与调试', 'Run & debug')} <span className="menu-caret">▾</span></Button>
          </Dropdown>
          <Dropdown menu={{ items: menus.device }} trigger={['click']}>
            <Button type="text" className="topbar-domain-action">{text('设备', 'Devices')} <span className="menu-caret">▾</span></Button>
          </Dropdown>
          <Dropdown menu={{ items: menus.production }} trigger={['click']}>
            <Button type="text" className="topbar-domain-action">{text('生产', 'Production')} <span className="menu-caret">▾</span></Button>
          </Dropdown>
          <Dropdown
            trigger={['click']}
            menu={{
              items: menus.tools,
              selectable: true,
              selectedKeys: layoutPreset === 'custom' ? [] : [layoutPreset],
              onClick: ({ key }) => {
                if (key === 'layout-edit') onApplyLayoutPreset('edit');
                else if (key === 'layout-image') onApplyLayoutPreset('image');
                else if (key === 'layout-reset') onApplyLayoutPreset(layoutPreset === 'custom' ? 'edit' : layoutPreset);
              }
            }}
          >
            <Button type="text" className="topbar-domain-action">{text('工具', 'Tools')} <span className="menu-caret">▾</span></Button>
          </Dropdown>
        </div>
        <Button className="topbar-command" type="text" title={text('搜索命令、面板、节点与画布内容', 'Search commands, panels, nodes and canvas')}
          aria-label={text('打开命令面板', 'Open command palette')}
          onClick={onOpenCommand}>{text('⌕ 命令', '⌕ Search')} <kbd>Ctrl+K</kbd></Button>
        <Dropdown trigger={['click']} menu={menus.more}>
          <Button className="topbar-more">{text('更多', 'More')} <span className="menu-caret">▾</span></Button>
        </Dropdown>
        <Tooltip title={text('帮助与键盘快捷键（F1）', 'Help and keyboard shortcuts (F1)')}>
          <Button className="topbar-shortcuts" type="text" aria-label={text('帮助与快捷键', 'Help and shortcuts')}
            onClick={onOpenShortcuts}>?</Button>
        </Tooltip>
        {/* 英文覆盖是增量的：生产运行与编辑器外壳已完整，其余面板按批次迁移
            （`npm run check:i18n` 给出实时缺口清单），tooltip 如实说明边界。 */}
        <Tooltip title={text('切换到英文界面（生产运行与编辑器外壳已完整，其余面板仍在迁移）', 'Switch to Chinese')}>
          <Button className="topbar-lang" type="text" aria-label={text('切换界面语言', 'Switch interface language')} onClick={toggleLang}>{lang === 'zh' ? 'EN' : '中'}</Button>
        </Tooltip>
        <div className="topbar-account"><SecurityAccountBadge /></div>
      </div>
      <div className="topbar-workflow-row">
        <div className="topbar-left">
          <div className="workflow-identity" title={`${workflow.name} · ${workflow.id}`}>
            {/* 名称可点击重命名；技术 ID 收进悬停详情，不再常驻占位 */}
            <Typography.Text
              className="workflow-name"
              editable={{
                onChange: (value) => {
                  // 重命名属于文档内容；统一载入入口比较完整快照，使旧响应失效。
                  const decision = renameDecision(value, workflow.name);
                  if (decision.changed) {
                    workflow.onRename(decision.name);
                  }
                },
                tooltip: text('点击重命名工作流', 'Click to rename workflow'),
                icon: <span className="workflow-rename-icon">✎</span>
              }}
            >{workflow.name}</Typography.Text>
            <Tag
              className="workflow-dirty"
              color={workflow.dirty ? 'gold' : 'default'}
              title={workflow.dirty
                ? text('有未保存的修改（Ctrl+S 保存）', 'Unsaved changes (Ctrl+S to save)')
                : workflow.lastSavedAt
                  ? `${text('已保存', 'Saved')} · ${workflow.lastSavedAt.toLocaleTimeString(locale)}`
                  : text('自上次保存或加载以来没有修改', 'No changes since last save or load')}
            >
              {workflow.dirty ? text('未保存', 'Unsaved') : workflow.lastSavedAt ? `${text('已保存', 'Saved')} ${workflow.lastSavedAt.toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit' })}` : text('已保存', 'Saved')}
            </Tag>
          </div>
        </div>
        <div className="topbar-right">
          {/* 目录回退常驻标签（P0）：后端节点目录不可用时只有一个转瞬即逝的提示——参数可能与运行时不一致，
              用户需要随时可见的状态；恢复成功后自动消失 */}
          {catalogError && (
            <Tooltip title={`后端节点目录不可用，正在使用本地回退目录（节点参数可能与运行时不一致）：${catalogError}`}>
              <Tag color="orange" className="catalog-fallback-tag">{text('目录回退', 'Catalog fallback')}</Tag>
            </Tooltip>
          )}

          <Tooltip title={validation.status === 'ok' && !validation.needsRevalidate ? validation.summary : undefined}>
            <Badge
              count={validation.status === 'issues' && !validation.needsRevalidate ? validation.issueCount : 0}
              dot={validation.needsRevalidate}
              color={validation.needsRevalidate ? 'gold' : undefined}
              size="small"
              offset={[10, 0]}
            >
              <Button onClick={() => void validation.onValidate()} loading={validation.busy}>
                {validation.needsRevalidate
                  ? text('需要重新校验', 'Revalidate')
                  : validation.status === 'ok'
                    ? text('校验通过 ✓', 'Valid ✓')
                    : validation.status === 'issues'
                      ? text(`校验 · ${validation.issueCount} 项问题`, `Validate · ${validation.issueCount} issues`)
                      : text('校验', 'Validate')}
              </Button>
            </Badge>
          </Tooltip>
          <Button onClick={save.onSave} loading={save.busy}>{text('保存', 'Save')}</Button>
          {/* P1：运行中把主按钮切换为“中止”——前端断开请求即触发后端取消（见 useRunController.abortRun） */}
          {run.running
            ? <>
                <RunClock startedAt={run.startedAt} label={text('已用', 'Elapsed')} progress={run.progress} />
                <Button danger onClick={run.onAbort} title={text('中止本次运行：断开请求并通知后端取消，设备动作按意图登记收尾', 'Abort run and notify backend cancellation')}>{text('中止', 'Abort')}</Button>
              </>
            : <Button type="primary" onClick={run.onRun} disabled={run.debugBusy || debug.inSession}
              title={debug.inSession
                ? text('请先结束调试会话，再运行流程', 'End the debug session before running the workflow')
                : text('运行整个流程（从起点到终点）；只跑单个节点请用左侧「运行与调试」', 'Run the whole workflow; use Run & debug for a single node')}>{text('运行', 'Run')}</Button>}
        </div>
      </div>
    </header>
  );
});
