#!/usr/bin/env bash
# Linux 平台门禁：Linux 独有/敏感的验证面单独成门，失败即失败（不做"报告即通过"）。
#
# 步骤（对应 CI 矩阵里 Linux 腿的"专项"职责）：
#   1. OpenCvSharp 原生库加载 + 节点目录 Linux 可执行性矩阵 + jlvision.* fail-fast
#      （LinuxCatalogExecutabilityTests，产出 artifacts/test-results/linux-node-executability.json）；
#   2. 文件权限与路径回归（scripts/tests/test-linux-fs.sh）；
#   3. SQLite / 共享内存 / 管道通信专项（插件工作进程、脚本工作进程、持久化存储）；
#   4. Linux 发布包启动冒烟（scripts/test-publish-boot.sh，--skip-publish-boot 可跳过）。
#
# 全量后端测试（含算法回归）由 quality-gate.sh --scope Backend 承担，这里不重复。
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

PUBLISH_BOOT=1
while [[ $# -gt 0 ]]; do
  case "$1" in
    --skip-publish-boot)
      PUBLISH_BOOT=0
      shift
      ;;
    *)
      echo "Unknown option: $1 (expected --skip-publish-boot)" >&2
      exit 2
      ;;
  esac
done

echo "== VisionStudio Linux Platform Gate =="

# ---- 1) 原生加载 + 目录可执行性 + jlvision fail-fast ----
echo "-- step 1/4: OpenCvSharp native load + node catalog executability"
(
  cd "$ROOT/backend"
  dotnet restore tests/VisionStudio.Engine.Tests/VisionStudio.Engine.Tests.csproj
  dotnet test tests/VisionStudio.Engine.Tests/VisionStudio.Engine.Tests.csproj \
    --configuration Release \
    --no-restore \
    --filter "FullyQualifiedName~LinuxCatalogExecutability"
)
if [[ ! -f "$ROOT/artifacts/test-results/linux-node-executability.json" ]]; then
  echo "ERROR: 节点目录可执行性矩阵未生成（artifacts/test-results/linux-node-executability.json）。" >&2
  exit 1
fi
echo "   matrix: artifacts/test-results/linux-node-executability.json"

# ---- 2) 文件权限与路径 ----
echo "-- step 2/4: file permissions & path checks"
bash "$ROOT/scripts/tests/test-linux-fs.sh"

# ---- 3) SQLite / 共享内存 / 管道通信专项 ----
# 名称过滤对应测试类：PluginWorkerTests（共享内存 + 命名管道）、ScriptWorker*（管道/进程生命周期）、
# Storage/ 命名空间（SQLite、WAL、并发持久化）、ResultRecordStore（结果落库）。
# 这些用例在 quality-gate 全量里也会跑；这里单独命名是为了让 Linux 门禁对这三类通信/持久化
# 机制给出显式的、可读的验证面。
echo "-- step 3/4: SQLite / shared memory / pipe communication tests"
(
  cd "$ROOT/backend"
  dotnet restore tests/VisionStudio.Api.Tests/VisionStudio.Api.Tests.csproj
  dotnet test tests/VisionStudio.Api.Tests/VisionStudio.Api.Tests.csproj \
    --configuration Release \
    --no-restore \
    --filter "FullyQualifiedName~PluginWorkerTests|FullyQualifiedName~ScriptWorker|FullyQualifiedName~VisionStudio.Api.Tests.Storage|FullyQualifiedName~ResultRecordStore|FullyQualifiedName~PersistenceConcurrency"
)

# ---- 4) 发布包启动冒烟 ----
if [[ "$PUBLISH_BOOT" -eq 1 ]]; then
  echo "-- step 4/4: Linux publish package boot smoke"
  bash "$ROOT/scripts/test-publish-boot.sh"
else
  echo "-- step 4/4: publish boot smoke skipped (--skip-publish-boot)"
fi

echo "Linux Platform Gate PASSED"
