# VisionStudio 学习成本改进落地计划

**配套文档**：`USABILITY_LEARNING_COST_IMPROVEMENTS.md`（改进建议原文）
**文档状态**：待评审，评审通过后按批次执行
**落地原则**：先跑通一条教学链，再扩面；引导状态必须绑定当前文档；复用现有组件，不做第二套编辑器；每批以真实任务验收，不以"界面改完"验收。

---

## 一、现状核对：已具备什么，真缺口是什么

改进建议中的大部分"基础能力"在仓库中已经存在。落地时不应重写，只需补齐"任务语义"和"状态绑定"。

| 建议中的能力 | 代码现状 | 结论 |
|---|---|---|
| 五步上手卡 | [OnboardingCard.tsx](./frontend/src/components/OnboardingCard.tsx) 已有五步、进度条、下一步高亮、关闭后从工具菜单重开 | 骨架复用；进度语义必须改 |
| 上手进度探测 | [useOnboardingProgress.ts](./frontend/src/hooks/useOnboardingProgress.ts) 读相机/设备/机器人/配方；[EditorShell.tsx](./frontend/src/editor/EditorShell.tsx) 用 `nodes.length`、`lastSavedAt`、`validationState` 组合 | 有节点即开始、保存即调参、任意设备/配方即完成，不能证明当前工作流就绪 |
| 默认首屏 | [appEditorShared.tsx](./frontend/src/editor/appEditorShared.tsx) 的 `initialGraph = linearDemo()`；[flow.ts](./frontend/src/demos/flow.ts) 三节点直线流程 | 已有默认示例；缺"运行示例"主操作和结果解读路径 |
| 空画布 | [EditorCanvasArea.tsx](./frontend/src/components/EditorCanvasArea.tsx) 已提供模板、打开、导入 JSON | 缺按场景/无硬件入口 |
| 模板库 | [TemplateGalleryModal.tsx](./frontend/src/components/TemplateGalleryModal.tsx) 有分组、搜索、预览、替换守卫；[demos/index.ts](./frontend/src/demos/index.ts) 只有一句话描述 | 缺难度、耗时、角色、硬件/数据前置、预期结果、成功标准 |
| 节点工具箱 | [Toolbox.tsx](./frontend/src/components/Toolbox.tsx) 有搜索、收藏、最近、分类折叠、端口兼容；[toolboxModel.ts](./frontend/src/editor/toolboxModel.ts) 有拼音与别名 | 基础设施够用；缺任务式候选说明与推荐理由 |
| 节点配置 | `ParameterDescriptor` 已有 `group/description/unit`；[NodeConfigurationDialogView.tsx](./frontend/src/components/NodeConfigurationDialogView.tsx) 已有分组与提示；`openNodeConfiguration(nodeId, tab, focusParameter)` 已支持聚焦参数 | 缺"必填/常调/高级/诊断"分层与典型值、失败后果 |
| 校验定位 | [validation.ts](./frontend/src/domain/validation.ts) 的 `WorkflowIssue` 带 `nodeId/edgeId/parameter`；[EditorShell.tsx](./frontend/src/editor/EditorShell.tsx#L450) 点击问题已能定位到参数 | 缺"必需输入未连接"的参数级定位与修复动作 |
| 发布核对 | [RecipePublicationDialog.tsx](./frontend/src/components/RecipePublicationDialog.tsx) 已有验证结论、版本差异、并发与成熟度门禁；[StationSetupWizard.tsx](./frontend/src/components/StationSetupWizard.tsx) 已有工位核验 | 缺统一准备度视图（阻断/警告/未知/不适用） |
| 操作员现场 | [OperatorDashboard.tsx](./frontend/src/components/OperatorDashboard.tsx)、[OperatorAlarmQueue.tsx](./frontend/src/components/OperatorAlarmQueue.tsx)、[OperatorHandoffBar.tsx](./frontend/src/components/OperatorHandoffBar.tsx) 已有判定、产量、告警、呼叫、交接 | 缺首日三步引导与状态措辞统一 |
| 练习/交互式教程 | 无 | 首批核心新建项 |

**真正的缺口排序**（按对首日成功的影响）：

1. 没有"本次练习"这一层对象：所有进度来自全局探测或粗糙信号，无法回答"我这次做到哪了"。
2. 没有把默认 linear 示例变成一次可完成的练习：缺少主操作、结果解读、试调和断线恢复的串联。
3. 模板与节点只有"是什么"，没有"适不适合我、需要什么、做完得到什么"。
4. 校验问题能定位节点，但不能直接定位到要改的那一项输入/参数。
5. 发布前没有一张统一准备度清单，"配方已发布"与"工位已核验"仍容易混淆。
6. 操作员与帮助入口已有能力，但没有首日路径与统一入口。

---

## 二、总体批次与门槛

| 批次 | 目标 | 进入条件 | 退出条件 |
|---|---|---|---|
| M0 基线（约 1 周） | 固定练习样例、预期输出、失败场景；记录现有版本首次卡点 | 无 | 练习 fixture 可重复；5 人以内基线观察完成 |
| M1 首次检测闭环（约 2–3 周） | 用 linear 示例完成"运行 → 读结果 → 改参 → 断线修复" | M0 通过 | 5 位新手 ≥4 人自主完成首次结果；≥4 人自主修复断线；无未预期写入/草稿丢失/入口回归 |
| M2 P0 扩面（约 4–6 周） | 补齐工具箱、参数、校验、准备度、帮助、操作员引导 | M1 通过 | P0 剩余项按试点证据排序交付；发布/工位语义仍由现有服务端门禁决定 |
| M3 P1 核心（约 6–10 周） | 交互式教程、数据集/接线/变更摘要等任务链 | M2 稳定 | 至少两条跨角色任务链可独立完成 |
| M4 P2/P3（按证据） | 标定/交接/知识库/助手 | 元数据与术语稳定 | 只读辅助，不作为基础引导依赖 |

**不纳入 M1**：全目录重写、角色权限改造、自动接线、现场发布操作、PLC/机器人写入、智能助手。

---

## 三、M1 详细工作包（首批）

M1 只做一件事：让第一次使用者在不接设备的情况下，用默认 linear 示例完成一次真实运行，改一个参数看到差异，修复一次断线，并知道下一步。

### WP0 基线固化（2–3 天）

**目标**：把"练习"变成可重复的固定样例，而不是口头描述。

1. 固定起点：以 [flow.ts](./frontend/src/demos/flow.ts) 的 `linearDemo()` 和 [samples/linear-workflow.json](./samples/linear-workflow.json) 为准，确认三者一致：合成图 → 阈值（默认 128）→ 斑点测量（largest）。
2. 在隔离数据根跑一次真后端，记录每步预期：原图可打开、二值图非空、斑点数量为起始值 N（写入 fixture 记录，不写死在前端）。
3. 定义失败态：断开 `source-1.image → threshold-1.image`，保留控制线；记录校验问题文案与定位对象。
4. 准备观察表（不部署埋点）：进入时刻、首次运行时刻、是否读出斑点数量、是否改参、断线定位耗时、修复耗时、放弃位置。
5. 用当前版本找 3–5 位同事走一遍，记录基线卡点（只看不改）。

**完成标准**：一份练习 fixture 记录（起点参数、每步预期、失败态、预期问题文案）；任何人可在隔离环境重复。

### WP1 练习会话与状态机（核心，3–5 天）

**目标**：新增"本次练习"对象，所有引导状态绑定当前文档，不再用全局设备/配方探测代替。

1. 新建 `frontend/src/editor/practice.ts`（纯逻辑，先不碰 UI）：
   ```ts
   type PracticeStage = 'idle' | 'opened' | 'ran' | 'resultRead' | 'tuned' | 'broken' | 'repaired' | 'done';
   type PracticeSession = {
     id: string;              // 短期随机尝试 ID，仅用于观察/埋点
     workflowId: string;      // 练习副本 ID
     fingerprint: string;     // 文档指纹，切换/修改后用于判断过期
     stage: PracticeStage;
     startedAt: string;
     completedAt?: string;
   };
   ```
   转移只接受事实事件：`runSucceeded`、`resultViewed`、`parameterChanged`、`edgeBroken`、`validatedOk`、`reset`。参数或连线改变后，旧运行结果标记过期，阶段不前进。
2. 新建 `frontend/src/hooks/usePracticeSession.ts`：sessionStorage 持久化；按 `workflowId + fingerprint` 绑定；切换工作流、草稿或账号时不沿用旧进度。
3. 练习副本隔离：
   - 进入练习前调用现有 `guardUnsaved('进入练习', ...)`（[EditorShell.tsx](./frontend/src/editor/EditorShell.tsx#L622)），有未保存修改先确认。
   - 应用 linear 示例后使用独立 `workflowId`（如 `practice-linear`），不自动保存到服务端。
   - 草稿使用独立键（`visionstudio.draft.practice`），不覆盖正式草稿；恢复时标明"练习草稿"。
   - "退出练习/重置练习"恢复初始 linear，原工作流、配方和现场状态不受影响。
4. 入口：在 [OnboardingCard.tsx](./frontend/src/components/OnboardingCard.tsx) 增加"体验一次检测"按钮；不改现有五步投用路径，练习与投用分开显示。
5. 完成判定：必须依次满足"收到运行成功结果 → 打开结果区 → 改参后重跑 → 断线后重新校验通过"，不以点击按钮计完成。

**测试**：`practice.test.ts` 覆盖正常转移、指纹变化重置、跳步不成立、重置；组件测试覆盖入口与关闭后重开。

**完成标准**：刷新、切换工作流、切换草稿都不会把别的对象算作完成；练习关闭后可从工具菜单重开且状态正确。

### WP2 模板与练习元数据（2–3 天）

**目标**：让用户在打开前判断"这个模板适不适合我、需要什么、能得到什么"。

1. 新建 `frontend/src/demos/templateGuide.ts`（或并入 `demos/index.ts`，优先新文件避免污染）：
   ```ts
   type TemplateGuide = {
     difficulty: 'demo' | 'debug' | 'engineering' | 'calibration';
     estimatedMinutes: number;
     roles: string[];
     hardware: 'none' | 'camera' | 'plc' | 'robot' | 'sensor';
     dataPrerequisites: string[];
     expectedResult: string;
     successCriteria: string;
     failureExample?: string;
     nextActions: string[];
   };
   ```
2. 先填 `linear` 与 `defects`（金样差分，对应 `samples/reference-diff-workflow.json`）两个模板；其余模板使用保守默认值，不阻塞。
3. [TemplateGalleryModal.tsx](./frontend/src/components/TemplateGalleryModal.tsx)：
   - 卡片增加难度、预计耗时、硬件前置、"仿真可跑"标记；
   - 选中预览区按"做什么 / 先准备什么 / 流程预览 / 跑通后做什么"四组展示；
   - 使用前显示替换影响（是否覆盖当前画布、未保存参数是否丢失、是否可恢复草稿）。
4. 空画布 [EditorCanvasArea.tsx](./frontend/src/components/EditorCanvasArea.tsx) 增加"不需要硬件：体验一次检测"和"最常用的三条流程"（linear / roi / inspection）。
5. 文案走 `text('中文','English')` 或 i18n 词表，避免新增裸中文触发 [check-i18n-coverage.mjs](./frontend/scripts/check-i18n-coverage.mjs) 门禁。

**完成标准**：linear 卡片明确写"无需硬件、约 10–15 分钟、查看斑点数量"；模板选择前可判断是否可完成。

### WP3 运行与结果引导（3–4 天）

**目标**：首屏只给一个主操作，运行后把用户带到真实结果。

1. 练习模式下，画布主 CTA 改为"运行示例"（仅一个主按钮）；运行中禁用并显示状态；失败用现有 [ProblemAlert.tsx](./frontend/src/components/ProblemAlert.tsx) 给"发生了什么 + 下一步"。
2. 运行成功后自动切到底部 `result` 标签（复用 [useRunController.ts](./frontend/src/hooks/useRunController.ts) 的 `setBottomTab`），并显示练习结果提示卡：
   - 原图：`source-1.image`
   - 二值图：`threshold-1.image`
   - 斑点数量：`blob-1.count`
3. 数据来自本次 `RunResult.nodeReports`，禁止用静态演示图冒充；未运行或结果过期时明确显示"需重新运行"。
4. 练习卡只高亮一个下一步：读到斑点数量后进入"改一个参数"。

**完成标准**：新用户运行后能在当前界面读出三个结果；运行失败能看到原因和下一步。

### WP4 参数试调（2–3 天）

**目标**：让用户通过一次可解释的参数变化理解"程序成功运行"不等于"结果正确"。

1. 练习卡第二步按钮"打开阈值参数"：选中 `threshold-1` 并调用 `openNodeConfiguration('threshold-1', 'parameters', 'threshold')`（现已支持聚焦参数）。
2. 引导文案：把阈值 `128` 改为 `255` → 运行 → 观察前景变空、斑点数量变为 `0` → 改回 `128` 再运行。
3. 参数变更后旧结果立即标记过期（复用现有 `needsRevalidate`/结果指纹机制，不新增一套）。
4. 仅对 threshold 节点补充"典型值、影响、失败后果"就地说明；不在此批重排全部参数面板。
5. 完成判定：改参后重跑得到 `0`，恢复后重跑回到起始值，练习阶段才进入下一关。

**完成标准**：用户能解释"运行成功但没找到斑点"可以同时成立；恢复后数量回到起始样例预期。

### WP5 断线修复（3–4 天）

**目标**：让用户经历一次"执行顺序还在，但图像没传过来"的定位与修复。

1. 练习卡提供"制造一次断线"（仅练习副本可用）：删除 `source-1.image → threshold-1.image` 数据边，保留 `source-1.next → threshold-1.exec` 控制边。
2. 用户点击"校验"，问题面板出现"必需数据输入 image 未连接"。
3. 扩展 [validation.ts](./frontend/src/domain/validation.ts)：`WorkflowIssue` 增加 `port?: string`；`port-missing-*`、`port-dup-*` 填入端口名。
4. 问题卡主操作改为"定位到输入端口"：打开节点配置并聚焦/高亮对应输入；没有端口信息时给明确的人工排查步骤。首批不做自动重连。
5. 用户手动重连后重新校验通过 → 练习完成。练习卡提供"重置练习"恢复初始状态。

**完成标准**：无人工提示下，用户能完成定位、修复、复核；能解释"控制线还在但图像未传递"。

### WP6 测试与验收门禁（贯穿 M1）

1. 单元测试：
   - `practice.test.ts`：阶段转移、指纹失效、跳过不算通过；
   - `validation` 测试：断线问题带 `nodeId + port`；
   - `templateGuide` 完整性测试：linear 必填字段齐全。
2. 组件测试：OnboardingCard 练习入口、关闭后重开、键盘焦点回到触发处。
3. E2E 新增 `frontend/e2e/practice-onboarding.spec.ts`，全部 `/api` 走桩（参考 [recipe-publication.spec.ts](./frontend/e2e/recipe-publication.spec.ts)）：
   - stub `POST /api/run` 返回三节点 `nodeReports`，`blob-1.count` 为起始值；
   - 走"进入练习 → 运行 → 读结果 → 改阈值 → 再运行（stub 返回 0）→ 制造断线 → 校验 → 定位 → 修复 → 校验通过"；
   - 覆盖关闭重开、语言切换、键盘焦点。
4. 真后端冒烟：在隔离数据根运行 `samples/linear-workflow.json`，断言三节点执行成功、斑点数量输出存在；前端桩测试不能替代这一层。
5. 门禁命令：
   ```powershell
   ./scripts/quality-gate.ps1 -Scope Frontend
   ./scripts/quality-gate.ps1 -Scope E2E
   ./scripts/quality-gate.ps1 -Scope Backend
   ```
   局部开发时至少跑：`cd frontend; npm test; npm run lint; npm run check:i18n; npm run build`。

**M1 通过线**：5 位第一次使用的流程工程师，至少 4 位在 15 分钟内自主完成首次结果；至少 4 位自主完成断线修复；无非预期写入、草稿丢失、打开/导入入口回归。未通过先修主要卡点，不扩面。

---

## 四、M2：P0 扩面工作包

M1 通过后，按试点卡点排序选择，不要求一次全部交付。

| 工作包 | 对应建议 | 主要改动 | 完成标准 |
|---|---|---|---|
| WP7 工具箱任务化 | P0-5 / P0-6 | 在 [toolboxModel.ts](./frontend/src/editor/toolboxModel.ts) 的别名之上增加"场景词→候选节点+用途+前置"映射；[Toolbox.tsx](./frontend/src/components/Toolbox.tsx) 结果项展示用途、是否需硬件/标定、常搭配节点；选中节点时在 [NodeDescription.tsx](./frontend/src/components/NodeDescription.tsx) 附近给推荐理由 | 输入"找边"等任务词能判断候选差异；不需要先懂端口 |
| WP8 参数分层与解释 | P0-7 / P0-8 | 参数按"必填 / 常调 / 高级 / 诊断"分组，必填置顶；复用 `description/unit/defaultValue/min/max`，补典型值与失败后果；错误涉及隐藏字段时自动展开并聚焦 | 新用户不被全部参数同时占用注意力；不打开文档能理解参数 |
| WP9 校验修复卡 | P0-9 | 在 WP5 的 `port` 基础上，为"缺少输入、必填参数"两类高频问题加"定位并修复"主操作；修复后可重新校验；无定位信息时给人工排查步骤 | 问题卡能回答"改哪一项、改完如何验证" |
| WP10 准备度视图 | P0-10 | 在 [RecipePublicationDialog.tsx](./frontend/src/components/RecipePublicationDialog.tsx) 内汇总现有证据：流程结构、输入与设备、参数、数据集验证、节点成熟度、配方版本、工位准备、现场影响；复用服务端规则，不设第二套门禁；链接 [StationSetupWizard.tsx](./frontend/src/components/StationSetupWizard.tsx) | 区分阻断/警告/未知/不适用；发布成功不显示为工位已启用 |
| WP11 帮助入口 | P0-11 | 顶栏、工具箱、节点配置、校验、发布、操作员界面统一"帮助/解释"入口；每个条目绑定稳定 `helpId` | 任意高频功能可在当前界面内找到说明 |
| WP12 操作员首日引导 | P0-12 | [OperatorDashboard.tsx](./frontend/src/components/OperatorDashboard.tsx) 增加"正常状态、异常状态、呼叫工程师、交接班"三步引导；状态用文字区分未确认/已确认未恢复/未知/已恢复 | 新操作员不打开工程模式也能完成首班作业 |

M2 仍不做：角色权限改造、自动发布、设备写入自动化。

---

## 五、M3：P1 核心任务链

按实施成本与依赖排序，依次评估，不承诺全部进入同一迭代：

1. **P1-1 交互式教程**：在 M1 practice 状态机上扩展暂停、重播、跳过、定位已完成节点；不另建编辑器。
2. **P1-7 训练与验证入口解释**：先用现有面板做一张静态流程图，说明"运行 → 留图 → 标记 → 数据集 → 批量验证 → 关联配方"。
3. **P1-6 数据集创建向导**：统一追溯、媒体库、上传三条路径，预先显示缺标签/重复/异常项。
4. **P1-3 智能接线引导**：从端口兼容筛选升级为"推荐下一节点 + 为什么兼容"。
5. **P1-4 参数联动预览**：只更新受影响节点，标明输入来源和参数版本；未运行不显示为通过。
6. **P1-9 变更摘要**：保存/验证/发布前用自然语言概括节点、阈值、资产和版本变化。
7. **P1-5 一键修复库**：白名单、可预览、可撤销；发布/回滚/设备写入仍走现有确认流程。
8. **P1-8 示例实验区**：复杂节点提供最小输入、预期输出、三种失败例，不改正式流程。
9. **P1-2 模板生成向导**：使用模板后只问相机、图像来源、输出方向等少量变量。
10. **P1-10 支持会话摘要**：复用关联号，按授权展示版本/错误码/时间范围，复制前脱敏。

---

## 六、M4：P2/P3 启动门槛

- P2 只在 M2/M3 的术语表、模板 manifest、节点帮助元数据稳定后启动；优先做 P2-1 引导偏好、P2-2 项目模板、P2-3 标定向导、P2-6 错误知识库。
- P3 只在观察到"现有查找手段确实解决不了"的问题后试点，且必须是只读辅助：不替代校验、不直接执行发布/回滚/设备写入。帮助助手只能引用系统内已验证文档和实时状态，不确定时要求人工核对。

---

## 七、验收、指标与埋点

### 7.1 首批验收任务

| 角色 | 任务 | 成功标准 |
|---|---|---|
| 流程工程师 | 首次运行、试调与恢复 | 依次读到原图、二值图、斑点数量；改阈值能解释差异；修复断线后通过校验 |
| 设备集成工程师 | 接相机并取图 | 区分注册、连通、实际取图 |
| 算法/视觉工程师 | 验证候选版本 | 找到误判或执行失败，并解释是否足以通过验证 |
| 流程工程师/运维 | 核对发布与工位 | 识别阻断项、核对差异并发布；确认实际工位版本 |
| 现场操作员 | 处置告警并交接 | 区分确认与恢复；按预案升级、记录交接；不进入工程视图 |
| 工程支持 | 接收问题并定位 | 凭关联号、版本、时间定位记录，不要求用户发原图/令牌/完整日志 |

### 7.2 指标口径

- **15 分钟首次结果完成率（主指标）**：进入干净编辑器并开始练习的首次参与者中，15 分钟内无人工提示完成一次真实运行并正确读出图像与斑点数量的人数占比。首批 5 人至少 4 人。
- **校验自主恢复率**：遇到同一断线练习的人中，未受提示完成定位、修复并再次通过校验的人数占比。首批 5 人至少 4 人。
- 同时报告成功耗时中位数、超时/放弃人数、语言、任务版本、测试环境；前置失败（登录、宿主不可达）单独报告；开始任务后的超时或退出留在分母。
- 发布与工位核验分开记录；告警处置分别记录到确认、升级、恢复的时间；不以提前点击确认作为提速。

### 7.3 埋点

首批先用观察表，不以部署采集系统为前提。若增加事件，只记录白名单字段：

- `onboarding.started` / `onboarding.skipped`
- `template.applied`
- `practice.run_completed`（收到运行结论才记成功，点击"运行"不算）
- `practice.result_viewed`（不能证明用户理解，仍需人工任务验证）
- `validation.completed`

使用短期随机尝试 ID；不记录图像、令牌、文件路径、参数明文、搜索原文、交接备注或原始日志；默认不外传，采集失败不影响任务。

---

## 八、风险与对策

| 风险 | 对策 |
|---|---|
| 引导过多影响熟练用户 | 练习入口可跳过；关闭后不自动出现；不改变现有快捷键、导入、打开和权限语义 |
| 练习污染正式草稿 | 独立 workflowId + 独立草稿键；进入前走 `guardUnsaved`；退出/重置可恢复 |
| 模板/帮助过时 | 元数据绑定模板键、节点类型与 `helpId`；与目录生成一起做门禁 |
| 参数解释漂移 | 参数说明、范围、单位以节点目录为准，UI 不复制常量 |
| 中英文不一致 | 新增文案一律 `text('zh','en')` 或词表；`check:i18n` 数字只能降不能升 |
| 引导代替用户做危险操作 | 发布、回滚、设备写入仍保留二次确认与影响范围预览 |
| 指标只看完成不看效果 | 同时记录误操作、回退、草稿丢失、发布成功与现场稳定性 |
| 首批范围膨胀 | M1 只做 linear 一条链；其他模板和 P1 项在验收后按卡点排序 |

---

## 九、本周即可开工的 6 件事

1. 冻结练习 fixture：确认 `linearDemo()`、`samples/linear-workflow.json` 与真后端输出一致，记录起始斑点数量。
2. 新建 `practice.ts` + 单元测试：先把状态机和不串对象的规则定下来，再接 UI。
3. 在 OnboardingCard 加"体验一次检测"入口，接 `guardUnsaved` 和独立练习草稿。
4. 在练习模式加唯一主操作"运行示例"，运行成功后切结果区并显示三项结果提示。
5. 加"制造一次断线"和问题卡的端口级定位（`WorkflowIssue.port`）。
6. 写 `practice-onboarding.spec.ts` 桩测试，把整条教学链固定下来，再开始改视觉。

完成这 6 件事后做一次 5 人小样本验证；通过后再进入 M2，不通过先修卡点。

---

## 十、实施状态与建议闭环清单（2026-12-10）

本轮按 M1 → M2 → M3 顺序落地。P2/P3 中依赖现场证据、遥测授权或离线打包决策的项目，按改进建议自身的门槛标注为"未启动（有门槛）"，不把未验证项做成默认依赖。

### 10.1 P0（12 项）

| 建议 | 状态 | 实现位置 |
|---|---|---|
| P0-1 首次任务入口 | 已落地 | `PracticeCard.tsx`、`OnboardingCard.tsx`、`EditorCanvasArea.tsx`（空态与默认画布均可进入练习） |
| P0-2 模板学习元信息 | 已落地 | `demos/templateGuide.ts`、`TemplateGalleryModal.tsx`（难度/耗时/角色/硬件/数据/预期/下一步） |
| P0-3 空画布场景入口 | 已落地 | `EditorCanvasArea.tsx`（体验检测 + linear/roi/inspection 三条常用流程） |
| P0-4 增强上手卡 | 已落地 | `useOnboardingProgress.ts`（三态证据、当前流程设备、同名配方、重查）、`OnboardingCard.tsx`、`EditorShell.tsx`（调参只认本次应用） |
| P0-5 工具箱任务搜索 | 已落地 | `toolboxModel.ts`（`TASK_SCENES`、任务词排序）、`i18n/labels/taskScenes.ts`、`Toolbox.tsx` 场景提示 |
| P0-6 节点推荐理由 | 已落地 | `i18n/labels/nodeUsage.ts`、`NodeUsageHints.tsx`、工具箱详情与节点"详细说明" |
| P0-7 参数分组 | 已落地 | `PropertyPanel.tsx`（必填优先排序、必填标记、高级参数不隐藏必填项） |
| P0-8 参数就地解释 | 已落地 | `i18n/labels/parameterHelp.ts`、`PropertyPanel.tsx`（典型值/影响/失败后果） |
| P0-9 校验修复卡 | 已落地 | `validation.ts`（`WorkflowIssue.port`）、`EditorBottomDock.tsx`（修复建议 + 动作名）、`EditorShell.tsx`（端口级定位） |
| P0-10 发布准备度 | 已落地 | `PublicationReadiness.tsx`、`RecipePublicationDialog.tsx`（阻断/警告/通过/未知/不适用，工位核验标注为发布后步骤） |
| P0-11 通用帮助入口 | 已落地 | `ShortcutHelpModal.tsx`（常用任务 + 快捷键，顶栏 `?`）、`EditorHeader.tsx`、节点/校验/发布/操作员就地说明 |
| P0-12 操作员首日引导 | 已落地 | `OperatorDashboard.tsx`（正常/异常/呼叫与交接三步，可关闭） |

### 10.2 P1（10 项）

| 建议 | 状态 | 说明 / 实现位置 |
|---|---|---|
| P1-1 交互式教程 | 已落地（首批范围） | 练习卡在真实画布上串联运行、试调、断线与修复；支持重置/退出；`practice-onboarding.spec.ts` 固定链路 |
| P1-2 模板生成向导 | 未启动（有门槛） | 需要模板变量 schema 与逐模板维护；当前由 `templateGuide.nextActions` 给下一步，不伪造自动填写 |
| P1-3 智能接线引导 | 已落地 | `Toolbox.tsx` 连线模式解释"为什么只显示兼容节点"；底层沿用 `compatiblePorts` |
| P1-4 参数联动预览 | 已有能力 | `NodeConfigurationDialog` 的预览、ROI/卡尺联动与过期标记；本轮未重复造第二套预览 |
| P1-5 一键修复库 | 部分落地 | 重复数据源"删除多余连线"白名单修复（可撤销）；缺输入仍以定位 + 手动重连为主，避免自动改写流程 |
| P1-6 数据集创建向导 | 已落地（面板内） | `DatasetValidationPanel.tsx` 新增"运行 → 留图 → 标记 → 数据集 → 批量验证 → 关联配方"流程条；沿用现有创建/添加/标注/验证动作 |
| P1-7 训练与验证入口解释 | 已落地 | 同上流程条，明确每步关系 |
| P1-8 示例实验区 | 部分落地 | 练习卡 + 模板预期结果 + 节点用法；尚未为每个复杂节点维护三种失败例 |
| P1-9 变更摘要 | 已落地 | `workflowChangeSummary.ts`、`WorkflowChangeSummaryView.tsx`，在未保存守卫中展示节点/参数/连线/资产变化 |
| P1-10 支持会话摘要 | 已落地 | `ProblemAlert.tsx`（版本/时间/关联号/错误码/结论，复制前弹窗预览，不含图像/令牌/日志） |

### 10.3 P2（8 项）

| 建议 | 状态 | 说明 |
|---|---|---|
| P2-1 引导偏好 | 部分落地 | 关闭后不再自动出现，工具菜单可重开；"简洁/详细"偏好未做，避免增加新的设置面 |
| P2-2 可复用项目模板 | 未启动（有门槛） | 需要把流程、参数、资产、数据集、设备配置一起版本化；当前模板只覆盖流程 |
| P2-3 校准和标定向导化 | 已有能力 | `CalibrationIntrinsicsWizard`、`CalibrationHandEyeWizard`、`CalibrationHandEye3DWizard` 已覆盖前置检查与步骤结果 |
| P2-4 分角色导航与权限视图 | 已有能力 | `ProductionShell` 与操作员工作台已与工程编辑分离；本轮未改造权限模型 |
| P2-5 学习热力图 | 未启动（有门槛） | 需要遥测授权、留存策略与脱敏评审；首批继续用观察表 |
| P2-6 错误知识库 | 部分落地 | `alarmGuidance`、问题修复建议、帮助"常用任务"提供可检索的处置口径；独立错误库未新建 |
| P2-7 变更感知与培训提示 | 已落地（版本级） | `useVersionNotice.ts`：升级后提示一次并链接帮助；配方/节点级迁移提示未做 |
| P2-8 可离线分发的教学包 | 未启动（有门槛） | 涉及宿主与数据打包方式，不能在纯前端承诺离线执行 |

### 10.4 P3（6 项）

| 建议 | 状态 | 说明 |
|---|---|---|
| P3-1 情境帮助助手 | 未启动（按建议书门槛） | 需要稳定的帮助元数据与检索评测；本轮先把模板/节点/参数/错误说明做成结构化数据 |
| P3-2 自适应推荐 | 部分落地 | 工具箱收藏/最近 + 任务场景排序；未按角色与失败历史做个性化 |
| P3-3 语义搜索 | 部分落地 | 任务场景词（取图/定位/测量/判定/写回）近似语义入口；未引入语义服务 |
| P3-4 流程健康摘要 | 已有能力（非自然语言） | `RunObservabilityPanel`、`TraceAnalysisPanel` 提供运行观测与对比；LLM 诊断未做 |
| P3-5 带反馈的文档 | 已落地（最小闭环） | `ShortcutHelpModal` 增加"有帮助/没帮助"本地记录，作为后续文档维护队列的输入 |
| P3-6 学习型回放 | 已有能力（非教学化） | `ReplayDebuggerPanel` 可回放运行；自动生成教学回放未做 |

### 10.5 本轮验证结果

- `npx tsc -b`、`npm run lint`、`npm run check:theme`、`npm run check:i18n`（基线已收紧到 4095）、`npm run build`、`python scripts/check-bundle-budget.py` 全部通过。
- 前端单元测试 167 个文件、1599 个用例全部通过（含新增练习状态机、变更摘要、上手卡三态测试）。
- Playwright 全量：30 通过、7 跳过（跳过项为性能诊断与真后端冒烟，需要对应环境）；新增 `practice-onboarding.spec.ts` 覆盖完整教学链。
- 未改后端契约、发布门禁、权限语义；练习与帮助数据均不写入正式配方或现场状态。

### 10.6 仍需现场证据才能继续的项目

P1-2、P1-8（逐节点失败例）、P2-2、P2-5、P2-8、P3-1、P3-4（自然语言诊断）不属于"代码没写完"，而是需要模板变量规范、内容维护人力、遥测授权或离线宿主方案。建议按 M1 的 5 人试点结果决定先后，不把这些项作为首次使用的依赖。

