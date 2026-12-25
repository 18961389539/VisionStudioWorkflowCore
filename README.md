# VisionStudio WorkflowCore

工业机器视觉流程编排与产线运行宿主。工程师在浏览器画布上编排检测流程、调参并用数据集验证，
通过后固化成"配方"发布到产线；宿主侧负责执行、留证（trace / 依赖清单 / 审计）与现场运维。

版本：V0.63 · 后端 .NET 10 · 前端 React 19 + TypeScript 7 + Vite 8

---

## 1. 目录结构

| 路径 | 内容 |
|---|---|
| [`VisionStudio.slnx`](VisionStudio.slnx) | Windows 下统一打开、构建后端；分层解决方案仍保留 |
| [`version.json`](version.json) | 单一版本来源（MSBuild、OpenAPI、前端、节点合约与安装包统一读取；修改后运行 `node scripts/sync-version.mjs`） |
| `backend/src/VisionStudio.Api` | 宿主：Minimal API、认证/审计、限流、存储、发布与运行入口 |
| `backend/src/VisionStudio.Engine` | 执行引擎：节点执行器、图调度、设备/机器人实现、诊断 |
| `backend/src/VisionStudio.Abstractions` | 跨层契约：图定义、目录条目、数据值、相机/溯源/标定/卡尺诊断 DTO、成熟度 |
| `backend/src/VisionStudio.Hardware.Abstractions` | 硬件适配契约：`ICameraDevice` 与 6 个 provider 接口、`VisionFrame`、`HardwareProvenanceData`、适配器共用辅助（SDK 诊断 / profile 哈希 / PTP 映射 / 帧池） |
| `backend/src/VisionStudio.Imaging` | 图像基础类型：`VisionImage` / `VisionRoi` / `VisionDomainImage` / `VisionFrameSet`、执行上下文取图扩展 |
| `backend/src/VisionStudio.Algorithms.Contracts` | 算法契约与授权：纯托管包注册、商业授权验签（`algorithm-license.json`）与后端接口（零原生依赖） |
| `backend/src/VisionStudio.Algorithms.OpenCv` | OpenCV 算法包：跨平台传统视觉、几何拟合、度量与标定分析 |
| `backend/src/VisionStudio.Algorithms.JLVision` | JLVision 商业算法包（仅 Windows x64）：原生算子、模板匹配、平面映射与轮廓测量 |
| `backend/src/VisionStudio.Algorithms.Onnx` | ONNX Runtime 推理算法包：CPU/CUDA/DirectML 会话管理与张量推理 |
| `backend/src/VisionStudio.Algorithms.Ocr` | Tesseract OCR 算法包：引擎池与多语言字符布局识别 |
| `backend/src/VisionStudio.Algorithms.ThreeD` | 3D 商业算法包：3D 手眼标定、双相机立体外参、PnP 与三角测量 |
| `backend/src/VisionStudio.Camera.*` | 厂商相机适配（Basler pylon / 海康 MVS），只依赖 `Hardware.Abstractions`，按需装载 |
| `backend/src/VisionStudio.Plugin.*` | 插件打包、Worker、示例插件与 PP-OCR 文字识别插件（自带 ONNX 模型，WorkerProcess 隔离） |
| `backend/src/VisionStudio.*Tool`/`SqliteSnapshot`/`Benchmark.Cli` | 目录导出、快照维护、基准 CLI、离线部署工具 |
| `backend/tests` | xUnit：`VisionStudio.Api.Tests`（宿主/接口）、`VisionStudio.Engine.Tests`（算法/调度）；`Contracts/AssemblyBoundaryTests` 守护程序集依赖方向 |
| `frontend/src` | 编辑器：画布、节点配置、调参工作区、配方与生产面板 |
| `frontend/src/generated` | 生成物：目录快照、OpenAPI 快照、由快照生成的 TS 类型 |
| `scripts` | 开发/发布/质量门禁脚本（见下） |
| `samples` | 可直接导入的示例流程；`samples/commercial/` 是完整行业工序 |

### 后端程序集依赖方向

```
Api ──► Engine ──► Algorithms.{OpenCv,JLVision(win-x64)} ──► Algorithms.Contracts ──► Imaging ──► Abstractions
 │        │                                                        ▲
 │        ├──► (按需/插件化装载) Algorithms.{Onnx,Ocr,ThreeD} ────────┘
 │        └──► Hardware.Abstractions ──► Abstractions
 └──► Camera.Basler / Camera.Hikrobot ──► Hardware.Abstractions
```

只允许向下依赖：算法不得引用引擎，图像层不得引用算法，厂商适配器不得引用引擎。
这条边界由 `backend/tests/VisionStudio.Engine.Tests/Contracts/AssemblyBoundaryTests.cs`
读 csproj 断言（项目依赖白名单），违反即失败。2026-12-10 起 namespace 已与程序集名对齐：
`VisionStudio.Algorithms.*` / `VisionStudio.Imaging.*`；契约类型仍位于 `VisionStudio.Abstractions`，
各消费项目通过全局 using 引入，无需逐文件补 `using`。

## 2. 本地开发

Windows 下可从根目录打开统一解决方案，或使用
[`backend/VisionStudio.slnx`](backend/VisionStudio.slnx)：

```powershell
dotnet build .\VisionStudio.slnx
```

### Linux x64 本地开发

使用 .NET 10 SDK、Node.js 24 和 glibc 版 Linux x64。在仓库根目录执行：

```bash
# 终端 1，Development 仅绑定本机，默认数据目录 artifacts/dev-data
dotnet build backend/src/VisionStudio.Api
bash scripts/run-dev.sh --no-build

# 终端 2，检查宿主并启动前端（匿名探针：/health/live、/health/ready、/health/production-ready，兼容别名 /healthz）
curl -fsS http://127.0.0.1:5280/health/ready
cd frontend && npm ci && npm run dev
```

Linux x64 使用 OpenCvSharp 的官方原生库。Windows x64 保留原有 JLVision 初始化和 Windows 服务支持。
交叉发布时显式指定目标，例如 `dotnet publish backend/src/VisionStudio.Api -r linux-x64 --self-contained false`。
换平台后请重新还原依赖，不能直接复用另一平台的 bin 和 obj。

- 健康检查只反映宿主状态。节点目录包含跨平台共享的定义，不能据此判断某个配方可在 Linux 执行。
- 依赖 JLVisionCore 的节点或参数组合在 Linux 上不可用。不会模拟检测结果。相机和其他设备仍需对应厂商的 SDK 和驱动。
- 图像拼接、标记叠加、识别灰度转换及部分掩膜操作改用 OpenCV。部署前用现场样本复核检测阈值和标定结果。
- Linux 下不使用 Windows Job Object。开发环境仅供本机调试，不能直接作为生产服务部署。

可在仓库根目录运行跨平台回归测试：

```bash
dotnet test backend/tests/VisionStudio.Engine.Tests -m:1 --filter 'FullyQualifiedName~RuntimeChecksActualNativeOperatorsAndInferenceDependency|FullyQualifiedName~UnsupportedNativeNode|FullyQualifiedName~OpenCvExtraNodeTests|FullyQualifiedName~AssemblyBoundaryTests|FullyQualifiedName~CompileWarningTests|FullyQualifiedName~NodeDurationStatisticsTests'
```

Linux 专项门禁（原生库加载、节点目录可执行性、文件权限/路径、IPC/持久化、发布包启动）见
`scripts/linux-platform-gate.sh`，CI 矩阵见「4. 质量门禁」。

### Windows Web 开发

```powershell
# 一键拉起（打包示例插件 + 后端 5280 + 前端 5273；支持 -Port / -SkipPlugin / -BackendOnly）
./run-dev.ps1

# 或分终端手动启动：
# 终端 1：后端（Development 环境，自动登录内置管理员，端口 5280）
./scripts/run-dev.ps1

# 终端 2：前端（Vite 5273，/api 与 /hubs 代理到 5280）
cd frontend; npm install; npm run dev
```

- 后端**必须**以 Development 运行：Production 会拒绝 `Security:AutoLoginAdmin=true`（免密码管理员
  不得进入现场），直接用 `dotnet run` 默认按 Production 处理并拒绝启动。
- 数据根默认 `artifacts/dev-data`，与发布数据根分离，调试不会污染现场数据。
- `image.load` 可直接读取已授权的服务端目录；用进程环境变量
  `VisionStudio__ReplayInputRoots=D:\Images` 授权多个开发目录（多个根用 `;` 分隔）。
  `scripts/run-dev.ps1` 也会读取同名用户级环境变量，用户级配置可在重启后保留。
- Development 桌面模式下，绝对路径遵循运行进程的 Windows/Linux 文件系统权限，可直接选择任意有权访问的目录。
  生产环境默认仍只读 `ReplayInputRoots`、数据根和媒体根；远程部署必须显式设置
  `VisionStudio__AllowUnrestrictedReplayInput=true` 才会放开绝对路径，因此不会默认暴露服务器文件系统。

## 3. 发布与现场运行

```powershell
./scripts/publish-runtime.ps1 -Output D:\VisionStudio\0.63 -DataRoot D:\VisionStudioData
./scripts/run-runtime.ps1      # 或手工 dotnet <publish>/VisionStudio.Api.dll --contentRoot <publish>
# Windows 服务方式（长期运行）：安装/卸载/崩溃转储见 scripts/install-windows-service.ps1 头部说明
./scripts/install-windows-service.ps1 -PublishDir D:\VisionStudio\0.63 -DataRoot D:\VisionStudioData
```

发布链的硬约束（都有回归测试守着，不要绕过）：

- 数据根必须在版本目录**之外**，升级换目录不会迁移或重建数据库；
- 目录快照过期会直接失败（`--check`），不允许发布与代码不一致的节点目录；
- 老数据迁移是"暂存 → 校验 → 标记 → 原子切换"，中断重试不会留下半份数据。

### 离线部署与现场升级包

针对工业现场断网/弱网环境，仓库提供独立的离线打包与现场升级工具链（[`VisionStudio.OfflineTool`](backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj)）：

```powershell
# 1. 在联网构建机生成离线 NuGet + npm 依赖缓存（可复现断网还原）
./scripts/create-offline-cache.ps1 -OutputDir artifacts/offline-cache
# Linux: bash scripts/create-offline-cache.sh artifacts/offline-cache

# 2. 生成带 CycloneDX 1.5 SBOM、SHA256SUMS 与 X.509 RSA/ECDSA 签名的离线安装包
./scripts/package-offline.ps1 -Runtime win-x64 -OfflineCache artifacts/offline-cache -SigningPfx <release.pfx> -SigningPassword <pwd>
./scripts/package-offline.ps1 -Runtime linux-x64 -OfflineCache artifacts/offline-cache -SigningPfx <release.pfx> -SigningPassword <pwd>
# Linux 打包脚本同时产出 .tar.gz 与 .deb：bash scripts/package-offline.sh --offline-cache artifacts/offline-cache --signing-pfx <release.pfx> --signing-password <pwd>
```

离线包内自带一键操作入口（均先校验 `SHA256SUMS`、版本签名与 SBOM）：

- **Windows**：`install.cmd` / `install.ps1`（注册 Windows 服务与 WER 崩溃转储 + 健康检查）、`upgrade.cmd` / `upgrade.ps1`、一键卸载 `uninstall.cmd` / `uninstall.ps1`（默认保留配置与数据根，仅 `-PurgeData` 才清理）
- **Linux（`.tar.gz` 与 `.deb`）**：`install.sh`、`upgrade.sh`、`uninstall.sh` 与 [`deploy/systemd/visionstudio-api.service`](deploy/systemd/visionstudio-api.service)（优雅 `SIGTERM` 停机、`TimeoutStopSec=90`、数据根 `/var/lib/visionstudio` 与环境配置 `/etc/visionstudio/visionstudio.env` 隔离）
- **升级闭环**：`VisionStudio.OfflineTool upgrade` 按「升级前检查（路径隔离 / 包签名与 SHA-256 / SBOM / 磁盘空间 / SQLite 完整性 / 插件 API 2 & Worker 协议 v3 兼容性预检查 / 在线配方兼容性）→ 停服 → 配置（`config/`）与数据（`data/` + SQLite Online Backup）独立双轨备份 → 暂存与原子切换 → 启服 → 升级后健康检查（`/health/live`、`/health/ready`、`/health/production-ready`、兼容别名 `/healthz` + 前端 + 匿名 401 + 插件日志）」执行；任一环节失败时自动将旧包与备份的配置/数据库一并回滚并复检健康状态。

### 现场配置要点

| 配置 | 默认 | 说明 |
|---|---|---|
| `Security:Enabled` / `AutoLoginAdmin` | `true` / 生产 `false` | 现场必须登录；免密码仅限 Development |
| `Security:AllowInsecureRemoteTransport` | `false` | 非 loopback 明文监听默认拒绝启动（只给隔离测试网开） |
| `ReverseProxy:Enabled` | `false` | 部署在 TLS 终止代理后**必须**打开，否则限流按代理 IP 分区（全厂共享 10 次/分钟登录配额）、会话 Cookie 丢掉 Secure、审计来源 IP 全是代理地址。开启后按 `KnownProxies` / `KnownNetworks` 声明可信代理 |
| `RobotTcpSimulator:Enabled` | 开发 `true` / 生产 `false` | 内置 TCP 模拟机器人；生产环境代码层面强制不启动（配了也跳过并告警），避免"以为在驱动真机" |
| `VISIONSTUDIO_DATA_ROOT` | `artifacts/runtime-data` | 生产数据根，随系统备份往返 |

### 安装为桌面应用（PWA）

宿主已内置 manifest 与图标，浏览器地址栏会出现"安装应用"入口，装出来是独立窗口（无地址栏、
任务栏有自己的图标）。现场需要提前知道两件事：

- 入口只在**安全上下文**出现：`https://`，或本机 `localhost` / `127.0.0.1`。直接访问
  `http://<内网IP>` 不会出现这个图标——这是浏览器策略，不是配置项；那种情况只能从浏览器菜单
  "安装页面为应用"得到一个快捷方式。
- 刻意**不注册 service worker**：没有离线启动、没有资源缓存。前端由 `wwwroot` 整包替换发布，
  cache-first 会让现场长期跑旧版 JS，这类事故比"不能离线"严重得多。要离线能力另立议题。
- 图标配色与形状改 `scripts/generate-app-icons.py` 顶部常量后重跑（依赖 Pillow），产物直接落在
  `frontend/public/`，随构建进 `dist`、随发布进 `wwwroot`。

## 4. 质量门禁

```powershell
./scripts/quality-gate.ps1                          # 全量（提交前本地跑这个）
./scripts/quality-gate.ps1 -Scope Backend           # 后端段
./scripts/quality-gate.ps1 -Scope Frontend          # 前端段（lint + 单测覆盖率 + 构建 + 产物体积预算）
./scripts/quality-gate.ps1 -Scope E2E               # Playwright 真浏览器
./scripts/quality-gate.ps1 -Scope Frontend -SkipInstall   # 本地迭代：复用现成 node_modules
```

口径、棘轮与阈值由来直接看脚本本身：`scripts/check-coverage.py`（行/分支下限与棘轮）、
`scripts/check-size-budget.py`（单文件行数预算）、`scripts/check-metric-floor.py`（目录条数与测试数下限）、
`scripts/bundle-budget.json`（前端产物体积预算），每个脚本头部都写了"为什么这么定"。CI 把三段并行跑，
三段全绿才算通过。`-SkipInstall` 只在本地迭代时用，它跳过 `npm ci`，因此可能掩盖
`package-lock.json` 漂移——提交前请至少跑一次不带该开关的 `-Scope Frontend`。

> 脚本被系统执行策略拦下（`因为在此系统上禁止运行脚本`）时，用进程级放开即可，不改机器策略：
> `powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/quality-gate.ps1 -Scope Backend`
> 或在当前会话先执行 `Set-ExecutionPolicy -Scope Process Bypass -Force`。

### CI 门禁矩阵（.github/workflows/quality-gate.yml）

| 任务 | 平台 | 职责 |
| --- | --- | --- |
| `backend` | Windows x64 | 后端全量质量门（JLVision 初始化、Windows 服务/厂商相机默认宿主） |
| `backend-linux` | Ubuntu 22.04 / 24.04 x64 | 同一套质量门（`quality-gate.sh --scope Backend`）：OpenCV Linux 运行时、无硬件模拟环境的算法与引擎回归 |
| `linux-platform` | Ubuntu 24.04 x64 | Linux 专项门禁（`linux-platform-gate.sh`）：OpenCvSharp 原生库加载、节点目录 Linux 可执行性矩阵（`artifacts/test-results/linux-node-executability.json`）、文件权限/路径回归（`scripts/tests/test-linux-fs.sh`）、SQLite/共享内存/管道通信专项、发布包启动测试（`scripts/test-publish-boot.sh`） |
| `cross-platform-report` | Ubuntu 24.04 | Windows × Linux 按用例对账 TRX（`scripts/compare-test-results.py`）：平台行为差异、仅单侧运行、跳过差异、耗时异常。报告性质，不阻塞门禁 |
| `linux-arm64` | Ubuntu 24.04 arm64（实验性，`workflow_dispatch` 开关） | 边缘设备/工控机目标。前置条件未齐（OpenCvSharp 官方 runtime pack 仅 linux-x64，`VisionLinuxX64` 判定只覆盖 X64），当前只跑托管编译 + 无原生依赖回归子集，`continue-on-error` |
| `frontend` / `e2e` | Windows x64 | 前端门与 Playwright 真浏览器（同前） |

`soak-gate.yml` 长稳同样双平台（Windows + Ubuntu 24.04）。引擎/插件/节点级性能门禁（`engine-performance-gate.yml`、
`plugin-performance-gate.yml`、`node-performance-gate.yml`）刻意留在固定 self-hosted 机器上：绝对耗时基线绑定机器指纹，
换平台就没有可比性。

Linux 侧的跨平台脚本入口：

```bash
bash scripts/quality-gate.sh --scope Backend     # 与 Windows 腿同一口径的后端质量门
./scripts/linux-platform-gate.sh                 # Linux 专项门禁（--skip-publish-boot 跳过发布冒烟）
./scripts/test-publish-boot.sh                   # 发布包启动测试（发布 → 最终包启动 → SQLite 落位 → 优雅退出）
bash scripts/tests/test-linux-fs.sh              # 文件权限/路径回归
python3 scripts/compare-test-results.py --windows <dir> --linux <dir>   # 两侧 TRX 差异报告
```

### 节点级性能基准（第 11 项）

节点级基准使用确定性合成数据集 `node-bench-v1`（6 分辨率：640x480、1920x1080、2448x2048、4096x3000、
5472x3648、7680x4320 × gray8/gray16/bgr8 × 高斯模糊/阈值/卡尺测宽，另含 4096x3000 大 ROI、4×4 多 ROI 与
4 工位并发，standard 共 63 个用例），记录 first/avg/P50/P95/P99/max、托管分配、原生内存、图像复制次数、
CPU 与 GPU 显存（无 NVIDIA 驱动时记录 `Unavailable`，不伪造 0）。同一固定机器与数据集下，核心节点 P95
退化超过 10% 进入人工复核并令门禁失败（退出码 10）；跨机器返回 `MACHINE_MISMATCH` 跳过门禁，数据集指纹
不一致返回 `DATASET_MISMATCH`（退出码 12）。

```powershell
# 本地快速冒烟 / 标准矩阵 / 更新基线（基线记录机器名，只能由固定基准机生成后提交）
dotnet run --project backend/src/VisionStudio.Benchmark.Cli -- --node-bench --profile quick --baseline artifacts/baseline.json --output artifacts/node-benchmark-result.json --update-baseline
./scripts/node-benchmark-gate.ps1 -Profile standard -Samples 5 -Warmup 2 -TolerancePercent 10

# 取消 / 超时 / 异常后的图像资源释放检查
dotnet run --project backend/src/VisionStudio.Benchmark.Cli -- --node-lifecycle-check --output artifacts/node-lifecycle-result.json

# 浸泡：24h（1440 分钟）无持续内存增长、72h（4320 分钟）无未处理异常/崩溃，需在专用浸泡机执行并归档证据
dotnet run --project backend/src/VisionStudio.Benchmark.Cli -- --node-soak --duration-minutes 1440 --interval-seconds 60 --output artifacts/node-soak-24h.json
dotnet run --project backend/src/VisionStudio.Benchmark.Cli -- --node-soak --duration-minutes 4320 --interval-seconds 60 --output artifacts/node-soak-72h.json
```

`ci/node-benchmark-baseline.json` 为当前基准机（`DESKTOP-BLRGGS8`，28 逻辑 CPU，31 GiB RAM，Windows x64，无 NVIDIA GPU）
在 Release 构建、`--profile standard --samples 5 --warmup 2` 下生成的基线；`node-performance-gate.yml` 每夜在固定
self-hosted 机器运行 node-bench 与生命周期检查并上传 `artifacts/node-benchmark-result.json`、`artifacts/node-lifecycle-result.json`，
支持手动 `update_baseline`。24h/72h 浸泡不建议放进单次 CI 作业，由专用机器按上表命令执行；证据 JSON 的 `completed=true`
是进程未崩溃完成的标记，默认阈值为工作集增长 64 MiB 或 10%（预热默认 5 秒、封顶为运行时长，采样前强制完整 GC 并丢弃起始基线点）。

### 视觉调试体验（第 12 项）

调试能力覆盖与边界见 `docs/debugging-experience.md`。工程师常用的单节点缓存执行、参数实时预览、图像对比、断点与
历史/版本对比按以下约定工作：

- 参数调优（`参数调优工作区`）连续拖动/输入采用 80ms 合并窗口，修改立即取消旧预览；轻量节点目标响应 ≤100ms，
  超目标只显示黄色提示。预览标签直接显示质量评分、关键结果字段（宽度/均值/边缘点数/拟合指标等）与响应/流程/节点耗时，
  “参数历史”可恢复任意一次预览参数，“版本差异对比”以“修改前 → 修改后”高亮参数与连线变化。
- 图像查看器在有输入/输出对比源时提供“左右分屏”：同一视口下左右分别显示当前图与对比图，拖动分屏滑块并同步缩放/平移；
  尺寸不同自动退回“按住对比”。图像预览面板的“锁定结果”冻结当前运行批次用于检查中间结果，“解锁结果”回到最新结果。
- 画布工具栏“耗时热力图”按节点累计耗时占比给节点着色并显示百分比角标；调试菜单“NG 判定时中断（NG 断点）”让断点会话
  在 `flow.result`/测量节点给出 `NG` 后暂停。
- 已知边界：条件断点（字段表达式）、跨运行跳过未变化上游的缓存、不同工件任意多图同步缩放尚未实现；参数历史仅当前
  调优会话内存保存，结果锁定仅当前编辑器会话有效。

### 统一视觉工站握手机制（第 14 项）

协议细节、状态表与状态码见 `docs/station-handshake.md`。工站通过 `/api/station-handshake/{stationId}` 暴露统一握手：
`Trigger+CycleId → Busy+Ack → FrameAcquired → CompleteInspection(Done+Result+CycleId) → Publish → ResultAck → Ready`。
同一 `CycleId` 重复触发返回 `DUPLICATE_CYCLE` 且绝不重复执行生产动作；旧周期读取返回 `STALE_CYCLE` 且不返回结果；断线、
PLC 重启或视觉软件重启后通过 `Reconnect/Resync` 重新确认状态与待 ACK 结果；相机超时/取消/异常/写或 ACK 超时均有明确
状态码；生产中切换配方只影响后续周期。握手会话按工站持久化并在文件损坏时 fail-closed；10 万周期确定性仿真回归测试
覆盖重复触发、断线重连、旧结果读取、ACK 丢失与配方切换。真实 PLC/机器人 I/O 与安全运动仍由现场适配层/控制器负责。

## 5. 契约生成链（改了后端 DTO 就看这里）

```
Produces<T>()  →  frontend/src/generated/openapi.json  →  api-types.ts  →  apiContractParity.ts 编译期对账
                                                      ↘  typeBindings.ts（手写视图的键集绑定）
```

```powershell
dotnet build backend/VisionStudio.slnx            # 导出脚本用 --no-build 启动
pwsh scripts/export-openapi.ps1                    # 刷新 OpenAPI 快照
cd frontend; npm run generate:api-types            # 刷新 TS 类型（tools/contract-gen 固定 TS5 + lockfile，不污染应用依赖）
npm run generate:type-bindings                     # 刷新手写视图的键集绑定（后端删/改字段会红）
bash scripts/generate-frontend-catalog.sh          # 节点目录有改动时刷新目录快照
```

`apiContractParity.ts` 用 `Backend extends Frontend` 做编译期对账：后端新增字段不会失败，但前端
声明了后端没有的字段会失败——这正是"手写镜像先漂移、运行时才发现"的那类问题。

`typeBindings.ts` 管的是另一半：`types.ts` 是**刻意更宽松的 UI 视图**（可选字段、可空性按渲染需要放宽），
不能直接替换成生成的 DTO。生成器对 147 个同名类型断言"手写键集 ⊆ 后端键集"：后端加字段不红，
后端删字段/改名而手写还在用就红。三个刻意的 UI 扩展在生成器里列了豁免与原因。

## 6. 工业检测节点（实验性）

在工具箱搜索下表中的中文名。输入图像支持 8 位灰度、BGR、BGRA，最多 1600 万像素。
位置从 0 开始，几何量以像素为单位。位置和宽度只在 `found=true` 时有效，未找到时的零值不能参与合格判定。

| 节点 | 接线与判读 |
|---|---|
| 智能边缘对测量 `measure.fuzzyCaliper` | 接 image，指定行和半带高。找反向边缘对，输出 leftX、rightX、width、score。期望宽度为 0 时不按宽度加权。 |
| 模糊边缘定位 `measure.fuzzyEdge` | 接 image，指定期望横坐标与容差。输出 x、amplitude、score。期望横坐标为 -1 时只按边缘评分筛选。 |
| 灰度投影分析 `measure.grayProjection` | 接 image，取中心行上下各 halfHeight 行。输出从 startX 开始的 profile，可连数值列表工具。 |
| 网格畸变校正 `calibration.gridRectification` | 接 image 和已提取的 points（PointList）。每行从左至右，逐行向下，数量等于行数乘列数。原图叠加行优先编号；行列对调、列优先或方向反了只提示，不自动改顺序。求解前标记翻转/压扁单元、重复点和严重非均匀边。spacing 是输出点间距。成功时输出校正图、与之同尺寸的 validMask，以及保留点相对理想网格的位置误差（与 targetSpacing 并排）。校正图只含网格内部，网格外不受校正保证。顺序不对、单元翻转或点重复时 found=false，不输出校正图。点数、越界或输出超过 16 MP 仍直接失败。Windows 能建成 JLVision 网格映射时仍用该映射；建不成时改用与其他平台相同的分片双线性，algorithmBackend 记为 opencv。每次执行重新计算映射。 |
| 模板质量评估 `match.modelQuality` | 输入裁剪后的模板，输出各层 coverage 和 usableLevels。覆盖率仅反映特征密度，不能证明定位唯一。 |
| 轮廓距离场匹配 `match.contourDistance` | 把已经对齐的两个轮廓分别转为 PointList，接 reference 和 points。输出待测点到最近参考采样点的距离及最大值。容差须小于截断上限。若需检测缺失，交换两路再测一次。 |
| 胶路连续性检测 `defect.glueBead` | 输入暗底单条亮胶。检查连通分量、端点及分支，输出骨架图。passed 仅表示拓扑符合开环或闭环要求，不检查路径和宽度。 |
| 表面划痕检测 `defect.scratch` | 输入亮底暗线图。输出候选掩膜、数量和长度。found 为真表示存在候选，不能直接解释为合格。 |

Windows x64 使用 JLVision。Linux 的扫描带采用列均值、相邻差分和距离加权，网格使用分片双线性插值，
模板使用 Canny，轮廓使用空间分桶近邻，胶路使用细化骨架，划痕使用黑帽和细长区域筛选（长度为外接矩形长边）。
两种后端的分数、灰度、输出边界及长度定义可能不同。切换平台后应使用已标注样本重新验证参数。

## 7. 轮廓、纹理与表面检测（实验性）

以下节点处理 8 位图像（至少 3×3，最多 1600 万像素）。彩色图像先转灰度，mask 和 markers 须为同尺寸的 8 位单通道图，非零像素表示选中。轮廓输入须为同一坐标系的开放像素轮廓，最多 512 条、总计 20 万个点。

| 节点 | 接线、参数与输出 |
|---|---|
| 亚像素中心线提取 `feature.centerline` | 输入 image，默认暗线，亮线开启 light。输出 contours 和条数。Windows 使用 LinesFacet，Linux 按连通分量的长轴逐行或逐列求灰度差加权中心。适合均匀背景下不分叉的线条。 |
| 轮廓合并 `contour.merge` | 输入 contours，mode 选择合并方式。repair 按 gap 连接断口，没有方向约束，邻近独立轮廓可能误连；linear 以 gap、角度差（度）和横向偏移（像素）筛选直线段；circular 以 gap、圆心距及半径差筛选圆弧，Linux 用首、中、末三个点估圆，短弧或接近共线时不宜用于尺寸判定。 |
| 图像区域修复 `image.inpaint` | image 接原图，mask 标记待修复区域，至少保留一处背景。Windows 使用调和插值 precision，Linux 使用 Telea 半径 radius。输出仅供预处理，保留原图用于复核。 |
| 局部纹理异常检测 `defect.localTexture` | 输入 image，使用奇数窗口，低于 minEntropy 的像素置白。输出二值图和异常像素数，不是缺陷个数。 |
| 区域纹理评价 `measure.textureEntropy` | 输入 image 与 mask，输出选区灰度熵及像素数。可先采集良品建立基线。 |
| 粘连工件分离 `region.markerSplit` | 输入 image 和 markers，每个工件内部放一个独立种子（2 至 255 个）。输出标签图，不同正整数代表不同分区，0 为边界。不要直接二值化后计数。 |
| 光照不均缺陷检测 `defect.unevenLight` | 输入 image，以局部均值为背景，默认找暗缺陷。窗口应大于目标缺陷，输出掩膜与像素数。 |

Windows x64 的轮廓合并三种模式使用 JLVision XLD。Linux 按输入顺序选择最近的兼容端点，避免丢失原生属性时会拒绝带属性的轮廓。
Linux 的局部熵使用滑动直方图，分水岭使用 OpenCV 彩色梯度。不同后端的响应尺度、边界和分割结果可能不同，请分别验证样本与阈值。

## 8. 坐标系与单位约定

| 类型 | 约定 |
|---|---|
| 图像坐标 | X 向右，Y 向下（`LeftHanded`） |
| 机器人坐标 | 右手坐标系（`RightHanded`） |
| 世界坐标 | 由标定资产（`VisionFrameContract`）显式定义 |
| 像素坐标 | `px` |
| 机械坐标 | `mm`（默认工程机械单位；严禁把未标定 `px` 当 `mm` 使用） |
| 角度 | 统一使用度（`deg`）；明确标注为弧度（`rad`）的原生算子除外 |

- 节点不得通过参数隐式猜测或升级坐标系（例如裸 `Point2D`/`Line2D` 不得仅凭参数标注为 `mm` 或机器人/世界坐标系；`robot.j4TcpCompensation` 统一使用 `deg`）。
- 所有坐标、角度、矩阵与误差计算统一使用双精度 `double`，禁止用 `float` 作为内部计算类型；禁止将 `NaN` / `Infinity` 传递到下游（[`VisionNodeDispatcher`](backend/src/VisionStudio.Engine/Runtime/VisionNodeDispatcher.cs) 输出守卫拦截），禁止用 `0` 表示计算失败，禁止用空字符串表示坐标系缺失。
- 相关契约与校验集中定义在 [`CoordinateConventions.cs`](backend/src/VisionStudio.Abstractions/CoordinateConventions.cs)、[`CoordinateValidation.cs`](backend/src/VisionStudio.Abstractions/CoordinateValidation.cs) 与 [`unifiedCoordinate.ts`](frontend/src/domain/unifiedCoordinate.ts)。

