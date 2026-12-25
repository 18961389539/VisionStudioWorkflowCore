# VisionStudio 运行时与原生依赖兼容性矩阵

> **单一版本源**：后端包版本统一由 [`backend/Directory.Packages.props`](../backend/Directory.Packages.props) 集中管理，平台判定与原生库裁剪逻辑位于 [`backend/Directory.Build.props`](../backend/Directory.Build.props)，CI 门禁定义位于 [`.github/workflows/quality-gate.yml`](../.github/workflows/quality-gate.yml)。

---

## 1. 核心组件兼容性矩阵

| 组件 / 包 | 版本 | Windows x64 (`win-x64`) | Linux x64 (`linux-x64`) | Linux ARM64 (`linux-arm64`) | 策略与说明 |
|---|---|---|---|---|---|
| **.NET SDK / Runtime** | `10.0.x` (`net10.0`) | 支持（CI `windows-latest`） | 支持（CI `ubuntu-22.04` / `ubuntu-24.04`） | 实验性支持（CI `ubuntu-24.04-arm`） | 目标框架为 `net10.0`，Roslyn 工具链由 `Microsoft.Net.Compilers.Toolset` (`5.9.0`) 固定。 |
| **ASP.NET Core** | `10.0.16` | 支持 | 支持 | 支持（托管层） | `Microsoft.AspNetCore.OpenApi` / `Microsoft.AspNetCore.Mvc.Testing` 与 `Microsoft.AspNetCore.App` 共享框架对齐。 |
| **Microsoft.Extensions.*** | `10.0.16` | 支持 | 支持 | 支持 | 涵盖 `DependencyInjection`、`Logging`、`Hosting.WindowsServices`；`WindowsServices` 在 Linux 下仅作托管引用，不注册 SCM 宿主。 |
| **Entity Framework Core** | `10.0.16` | 支持 | 支持 | 支持 | `Microsoft.EntityFrameworkCore.Sqlite` 统一固定为 `10.0.16`。 |
| **SQLite (`Microsoft.Data.Sqlite`)** | `10.0.16` | 支持（自带 `e_sqlite3`） | 支持（glibc x64） | 支持（glibc arm64） | 数据根通过 `VISIONSTUDIO_DATA_ROOT` 外置，与安装目录隔离；支持 WAL 与并发持久化。 |
| **ONNX Runtime (`Microsoft.ML.OnnxRuntime`)** | `1.31.0` | CPU 默认内置；DirectML / CUDA 按需启用 | CPU 默认内置；CUDA 按需启用 | CPU 默认内置（ARM64 原生支持） | 推理调度策略见下节 **ONNX Runtime 执行提供程序策略**。 |
| **OpenCvSharp5** | `5.1.0.20261213` | `OpenCvSharp5.runtime.win` | `OpenCvSharp5.official.runtime.linux-x64` | 无官方 NuGet runtime pack；需外部注入 | `Directory.Build.props` 通过 `VisionLinuxX64` / `VisionLinuxArm64` 自动裁剪；ARM64 策略见下节 **OpenCvSharp5 跨平台策略**。 |
| **System.IO.Ports** | `10.0.16` | 支持（Win32 串口 COMx） | 支持（`/dev/ttyUSB*` / `/dev/ttyS*`） | 支持（`/dev/ttyAMA*` / `/dev/ttyUSB*`） | Linux 非 root 用户需具备 `dialout` 组或 udev 串口权限。 |
| **JLVisionLib**（商业算法包） | `1.0.0` | 支持（默认宿主路径） | 禁用（`JLVisionCopyNativeCore=false` + `ExcludeJlVisionOnLinux`） | 禁用（`JLVisionCopyNativeCore=false` + `ExcludeJlVisionOnLinux`） | 仅限 Windows x64；Linux 下由调度器平台守卫 fail-fast，不加载原生库。 |

---

## 2. 原生运行时策略详述

### 2.1 ONNX Runtime (`1.31.0`) CPU / DirectML / CUDA 策略

实现位于 [`backend/src/VisionStudio.Algorithms.Onnx/OnnxAlgorithmPackage.cs`](../backend/src/VisionStudio.Algorithms.Onnx/OnnxAlgorithmPackage.cs)：

- **默认基线（CPU）**：主仓库引用 `Microsoft.ML.OnnxRuntime` (`1.31.0`)，在 Windows x64、Linux x64 与 Linux ARM64 上均开箱提供 CPU 执行提供程序（EP）。
- **执行提供程序路由**：
  - `cpu`：直接使用 `new InferenceSession(path)`。
  - `cuda` / `dml`：分别调用 `SessionOptions.AppendExecutionProvider_CUDA(0)` / `AppendExecutionProvider_DML(0)`。若运行环境未部署对应 GPU 运行时包（如 `Microsoft.ML.OnnxRuntime.Gpu` / `Microsoft.ML.OnnxRuntime.DirectML`）或驱动不可用，且未开启回退，将抛出 `[execution-provider-unavailable]`。
  - `auto`：按 `cuda -> dml -> cpu` 顺序探测；任一 GPU EP 初始化失败或发生显存/OOM 异常（`cudaMalloc`、`BFCArena`、`DXGI_ERROR_DEVICE_REMOVED`、`E_OUTOFMEMORY` 等）时自动回退至 `cpu`，并在 `ProviderFallbackReason` 中记录原因（OOM 场景带 `[vram-oom-fallback]` 前缀）。
  - `cuda+cpu`（别名 `cuda:fallback`）与 `dml+cpu`（别名 `dml:fallback`）：仅尝试指定 GPU EP，失败时回退至 `cpu`。

### 2.2 OpenCvSharp5 (`5.1.0.20261213`) Windows / Linux-x64 / Linux-ARM64 策略

- **Windows x64**：自动引用 `OpenCvSharp5.runtime.win`，输出 `OpenCvSharpExtern.dll` 及相关 OpenCV DLL。
- **Linux x64**：`VisionLinuxX64=true` 时引用 `OpenCvSharp5.official.runtime.linux-x64`，同时跳过 `JLVision` 原生复制。
- **Linux ARM64**：
  - `OpenCvSharp5` 官方未提供 `linux-arm64` runtime pack，若仅按 `VisionLinuxX64 != true` 判定会错误复制 Windows 原生 DLL。
  - [`backend/Directory.Build.props`](../backend/Directory.Build.props) 显式检测 `VisionLinuxArm64`（`RuntimeIdentifier == 'linux-arm64'` 或 Linux + `Arm64` 架构）：
    1. 将 `JLVisionCopyNativeCore` 设为 `false`，并在 `ExcludeJlVisionOnLinux` 中排除 `JLVisionLib` / `JLVisionCore` / `VisionStudio.Algorithms.JLVision`。
    2. 通过 `StripWinOpenCvNativeOnLinuxArm64Build` 与 `StripWinOpenCvNativeOnLinuxArm64Publish` 移除 `OpenCvSharp5.runtime.win` 的原生资产，避免静默带入 `.dll`。
    3. 支持通过以下任一方式提供 ARM64 原生 OpenCV 库（`libOpenCvSharpExtern.so` 与 `libopencv_*.so*`）：
       - **构建/发布期覆盖**：传入 `-p:OpenCvSharpArm64NativeDir=/path/to/arm64/native`，由 `CopyOpenCvSharpArm64NativeOverride` 自动拷贝到输出/发布目录；
       - **运行期加载**：通过 `LD_LIBRARY_PATH=/path/to/arm64/native` 指定系统/自编译库路径；
       - **自定义 NuGet 包**：在私有源提供 `OpenCvSharp5.runtime.linux-arm64` 运行时包。

---

## 3. 八维验收清单与验证命令

| 维度 | 验收目标 | 验证命令 | 通过判据 |
|---|---|---|---|
| **1. Windows x64** | 全量静态审计、构建、单元/集成测试、覆盖率及发布包冒烟 | `pwsh ./scripts/quality-gate.ps1 -Scope Backend -Mode Release` | 退出码为 `0`；行覆盖率 `>= 84%`、分支覆盖率 `>= 62%`；生成 `artifacts/test-results/`。 |
| **2. Linux x64** | OpenCvSharp Linux 原生加载、节点可执行性矩阵、SQLite/SHM/管道及发布冒烟 | `bash ./scripts/quality-gate.sh --scope Backend --mode release && bash ./scripts/linux-platform-gate.sh` | 退出码为 `0`；生成 `artifacts/test-results/linux-node-executability.json`，无 `JLVision` 原生加载残留。 |
| **3. Linux ARM64** | `VisionLinuxArm64` 生效、不复制 `win` DLL、托管编译与非原生回归通过（有 ARM64 OpenCV 时验证原生加载） | `cd backend && dotnet build VisionStudio.slnx -c Release -r linux-arm64 --no-self-contained && dotnet test tests/VisionStudio.Engine.Tests/VisionStudio.Engine.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~CatalogTypesHaveDeterministic\|FullyQualifiedName~JlVisionExecutorsFailFast\|FullyQualifiedName~AssemblyBoundaryTests"`（可选追加 `-p:OpenCvSharpArm64NativeDir=/opt/opencv-arm64`） | 输出/发布目录中无 `OpenCvSharpExtern.dll` 与 `JLVisionCore.dll`；筛选测试全部通过。 |
| **4. 无 GPU** | ONNX `cpu` 与 `auto` 回退路径正常推理，不因缺少 CUDA/DirectML 崩溃 | `cd backend && dotnet test tests/VisionStudio.Engine.Tests/VisionStudio.Engine.Tests.csproj -c Release --filter "FullyQualifiedName~Onnx"` | `cpu` 推理通过；`auto` / `*:fallback` 在无 GPU 时稳定回退至 `cpu` 并记录 `ProviderFallbackReason`。 |
| **5. 有 GPU** | ONNX `cuda` / `dml` 执行提供程序成功创建会话并完成推理，OOM 可触发 `[vram-oom-fallback]` | `cd backend && dotnet test tests/VisionStudio.Engine.Tests/VisionStudio.Engine.Tests.csproj -c Release --filter "FullyQualifiedName~Onnx"`（在具备 CUDA/DirectML 运行时宿主机执行，并在节点配置中指定 `cuda` 或 `dml`） | `OnnxSessionHandle.ExecutionProvider` 返回目标 GPU EP（`cuda` 或 `dml`），推理结果与 CPU 基线一致。 |
| **6. 中文路径** | 仓库路径、模型路径与 `VISIONSTUDIO_DATA_ROOT` 包含中文字符时，构建、发布、SQLite 与 ONNX 加载正常 | Windows: `$env:VISIONSTUDIO_DATA_ROOT="G:\测试数据\视觉工作区"; pwsh ./scripts/publish-runtime.ps1`；Linux: `VISIONSTUDIO_DATA_ROOT="$PWD/测试数据/视觉工作区" bash ./scripts/test-publish-boot.sh` | 候选包冒烟通过，`/api/health` 返回 `200`，SQLite 数据库与日志无乱码或路径截断错误。 |
| **7. 非 ASCII 用户名** | 当前系统用户目录（`USERPROFILE` / `HOME`、NuGet 缓存、临时目录）含非 ASCII 字符时还原与测试正常 | `pwsh -Command '$env:DOTNET_CLI_HOME="$PWD\测试用户_αβ"; $env:NUGET_PACKAGES="$PWD\测试用户_αβ\.nuget"; dotnet test backend\tests\VisionStudio.Engine.Tests\VisionStudio.Engine.Tests.csproj -c Release --filter "FullyQualifiedName~AssemblyBoundaryTests"'` | `dotnet restore` / `dotnet test` 退出码为 `0`，无编码异常。 |
| **8. 无管理员权限** | 普通标准用户（非 Administrator / 非 root）运行后端服务、读写外置数据根与执行冒烟 | Windows（普通用户终端）: `$env:VISIONSTUDIO_DATA_ROOT="$PWD\artifacts\user-data"; dotnet run --project backend\src\VisionStudio.Api\VisionStudio.Api.csproj -- --urls http://127.0.0.1:5099`；Linux（非 root）: `VISIONSTUDIO_DATA_ROOT="$PWD/artifacts/user-data" bash ./scripts/run-runtime.sh` | 服务正常监听 `127.0.0.1` 非特权端口，无 `AccessDenied` / UAC 提权需求（注：安装 Windows 服务或占用 `<1024` 端口除外）。 |
