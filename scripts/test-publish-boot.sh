#!/usr/bin/env bash
# Linux 发布包启动测试：真实发布链 → 用最终包目录 + 持久外部数据根启动 → 健康检查 →
# SQLite 落位校验 → 优雅退出。
#
# 与 publish-runtime.sh 的边界：
#   publish-runtime.sh 在**候选暂存包**上跑两次启动冒烟（测试配置 + 目标安全姿态）后原子切换；
#   本脚本验证**切换后的最终包**从真实发布目录启动的生命周期：
#     · /api/health 返回 status=ok + ready=true（与发布冒烟同一健康契约）；
#     · 数据库建在外部数据根（visionstudio.db），发布目录内不出现 data/（R08 数据分离）；
#     · SIGTERM 优雅退出（30s 内），不留下半写状态。
#
# 环境变量：
#   VISIONSTUDIO_BOOT_SKIP_PUBLISH=1  跳过发布，直接用已有 artifacts/runtime-publish（本地迭代用）。
#   VISIONSTUDIO_DATA_ROOT           数据根（默认 artifacts/boot-smoke-data）。
#   VISIONSTUDIO_PUBLISH_DIR         发布目录（默认 artifacts/runtime-publish）。
#   VISIONSTUDIO_BOOT_PORT           监听端口（默认随机 20000-39999）。
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PUBLISH_DIR="${VISIONSTUDIO_PUBLISH_DIR:-$ROOT/artifacts/runtime-publish}"
DATA_ROOT="${VISIONSTUDIO_DATA_ROOT:-$ROOT/artifacts/boot-smoke-data}"
PORT="${VISIONSTUDIO_BOOT_PORT:-$(( (RANDOM % 20000) + 20000 ))}"
LOG_DIR="$ROOT/artifacts/test-results/publish-boot"
mkdir -p "$LOG_DIR"

echo "== VisionStudio Publish Boot Test =="
echo "   publish: $PUBLISH_DIR"
echo "   data:    $DATA_ROOT"
echo "   url:     http://127.0.0.1:$PORT"

if [[ "${VISIONSTUDIO_BOOT_SKIP_PUBLISH:-0}" != "1" ]]; then
  echo "-- publish (includes candidate + secure-posture smoke stages)"
  VISIONSTUDIO_DATA_ROOT="$DATA_ROOT" bash "$ROOT/scripts/publish-runtime.sh" "$PUBLISH_DIR"
else
  echo "-- publish skipped (VISIONSTUDIO_BOOT_SKIP_PUBLISH=1), reusing existing package"
fi

if [[ ! -f "$PUBLISH_DIR/VisionStudio.Api.dll" ]]; then
  echo "ERROR: 发布目录缺少 VisionStudio.Api.dll：$PUBLISH_DIR" >&2
  exit 1
fi

API_PID=""
cleanup() {
  if [[ -n "$API_PID" ]] && kill -0 "$API_PID" 2>/dev/null; then
    kill -KILL "$API_PID" 2>/dev/null || true
    wait "$API_PID" 2>/dev/null || true
  fi
}
trap cleanup EXIT

echo "-- boot final package against persistent data root"
mkdir -p "$DATA_ROOT"
(
  cd "$PUBLISH_DIR" || exit 1
  VISIONSTUDIO_DATA_ROOT="$DATA_ROOT" \
  ASPNETCORE_ENVIRONMENT=Production \
  Security__Enabled=false \
  Security__AllowDisabledInProduction=true \
  RobotTcpSimulator__Enabled=false \
  exec dotnet "$PUBLISH_DIR/VisionStudio.Api.dll" --contentRoot "$PUBLISH_DIR" --urls "http://127.0.0.1:$PORT" \
    >"$LOG_DIR/host.out.log" 2>&1
) &
API_PID=$!

HEALTHY=0
DEADLINE=$(( SECONDS + 120 ))
while (( SECONDS < DEADLINE )); do
  if ! kill -0 "$API_PID" 2>/dev/null; then break; fi
  health_body="$(curl -fsS --max-time 3 "http://127.0.0.1:$PORT/api/health" 2>/dev/null)" || true
  if [[ -n "$health_body" ]] \
    && printf '%s' "$health_body" | grep -q '"status":"ok"' \
    && printf '%s' "$health_body" | grep -q '"ready":true'; then
    HEALTHY=1
    break
  fi
  sleep 0.5
done
if [[ "$HEALTHY" -ne 1 ]]; then
  echo "ERROR: 最终发布包未能进入健康状态（/api/health status=ok ready=true）。" >&2
  tail -n 40 "$LOG_DIR/host.out.log" 2>/dev/null || true
  exit 1
fi
echo "   health: status=ok ready=true"

# R08 数据分离 + SQLite 落位：数据库只允许出现在外部数据根。
if [[ ! -f "$DATA_ROOT/visionstudio.db" ]]; then
  echo "ERROR: 数据库未建在外部数据根（缺少 $DATA_ROOT/visionstudio.db）。" >&2
  tail -n 20 "$LOG_DIR/host.out.log" 2>/dev/null || true
  exit 1
fi
echo "   sqlite: $DATA_ROOT/visionstudio.db"
if [[ -e "$PUBLISH_DIR/data" ]]; then
  echo "ERROR: 发布目录内出现 data/，数据分离契约（R08）被破坏：$PUBLISH_DIR/data" >&2
  exit 1
fi
if [[ -e "$PUBLISH_DIR/visionstudio.db" ]]; then
  echo "ERROR: 数据库写进了发布目录，数据分离契约（R08）被破坏：$PUBLISH_DIR/visionstudio.db" >&2
  exit 1
fi
echo "   separation: package clean (no data/ or db inside publish dir)"

echo "-- graceful shutdown (SIGTERM)"
kill -TERM "$API_PID"
EXIT_CODE=0
for _ in $(seq 1 60); do
  if ! kill -0 "$API_PID" 2>/dev/null; then break; fi
  sleep 0.5
done
if kill -0 "$API_PID" 2>/dev/null; then
  echo "ERROR: SIGTERM 后 30s 内未退出，判定为不优雅退出。" >&2
  exit 1
fi
set +e
wait "$API_PID"
EXIT_CODE=$?
set -e
if [[ "$EXIT_CODE" -ne 0 && "$EXIT_CODE" -ne 143 ]]; then
  echo "ERROR: 进程退出码 $EXIT_CODE（预期 0 或 143=SIGTERM）。" >&2
  tail -n 20 "$LOG_DIR/host.out.log" 2>/dev/null || true
  exit 1
fi
API_PID=""
echo "   exit: $EXIT_CODE (graceful)"

echo "Publish Boot Test PASSED"
