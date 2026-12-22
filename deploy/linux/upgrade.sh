#!/usr/bin/env bash
set -euo pipefail

BUNDLE_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
INSTALL_DIR="/opt/visionstudio/app"
DATA_ROOT="/var/lib/visionstudio"
SERVICE_NAME="visionstudio-api"
URL="http://127.0.0.1:5080"
SERVICE_TOKEN=""
TRUSTED_THUMBPRINT=""
ALLOW_UNSIGNED=0
REQUIRE_ALLOWLIST=0
INCLUDE_MEDIA=0
INCLUDE_ARTIFACTS=0
NO_SYSTEMD=0
STOP_CMD=""
START_CMD=""
MIN_FREE_MB=512
HEALTH_TIMEOUT=90

while [[ $# -gt 0 ]]; do
  case "$1" in
    --install-dir) INSTALL_DIR="$2"; shift 2 ;;
    --data-root) DATA_ROOT="$2"; shift 2 ;;
    --service-name) SERVICE_NAME="$2"; shift 2 ;;
    --url) URL="$2"; shift 2 ;;
    --service-token) SERVICE_TOKEN="$2"; shift 2 ;;
    --trusted-thumbprint) TRUSTED_THUMBPRINT="$2"; shift 2 ;;
    --allow-unsigned) ALLOW_UNSIGNED=1; shift ;;
    --require-allowlist) REQUIRE_ALLOWLIST=1; shift ;;
    --include-media) INCLUDE_MEDIA=1; shift ;;
    --include-artifacts) INCLUDE_ARTIFACTS=1; shift ;;
    --no-systemd) NO_SYSTEMD=1; shift ;;
    --stop-cmd) STOP_CMD="$2"; shift 2 ;;
    --start-cmd) START_CMD="$2"; shift 2 ;;
    --min-free-mb) MIN_FREE_MB="$2"; shift 2 ;;
    --timeout) HEALTH_TIMEOUT="$2"; shift 2 ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

if [[ "$NO_SYSTEMD" -eq 0 ]]; then
  if [[ -z "$STOP_CMD" ]]; then STOP_CMD="systemctl stop ${SERVICE_NAME}.service || true"; fi
  if [[ -z "$START_CMD" ]]; then START_CMD="systemctl start ${SERVICE_NAME}.service"; fi
fi

args=(
  "upgrade"
  "--bundle-dir" "$BUNDLE_ROOT"
  "--install-dir" "$INSTALL_DIR"
  "--data-root" "$DATA_ROOT"
  "--min-free-mb" "$MIN_FREE_MB"
  "--timeout" "$HEALTH_TIMEOUT"
)
if [[ -n "$URL" ]]; then args+=("--base-url" "$URL"); fi
if [[ -n "$SERVICE_TOKEN" ]]; then args+=("--service-token" "$SERVICE_TOKEN"); fi
if [[ -n "$TRUSTED_THUMBPRINT" ]]; then args+=("--trusted-thumbprint" "$TRUSTED_THUMBPRINT"); fi
if [[ "$ALLOW_UNSIGNED" -eq 1 ]]; then args+=("--allow-unsigned"); fi
if [[ "$REQUIRE_ALLOWLIST" -eq 1 ]]; then args+=("--require-allowlist"); fi
if [[ "$INCLUDE_MEDIA" -eq 1 ]]; then args+=("--include-media"); fi
if [[ "$INCLUDE_ARTIFACTS" -eq 1 ]]; then args+=("--include-artifacts"); fi
if [[ -n "$STOP_CMD" ]]; then args+=("--stop-cmd" "$STOP_CMD"); fi
if [[ -n "$START_CMD" ]]; then args+=("--start-cmd" "$START_CMD"); fi

bin="$BUNDLE_ROOT/tools/VisionStudio.OfflineTool"
dll="$BUNDLE_ROOT/tools/VisionStudio.OfflineTool.dll"
if [[ -x "$bin" ]]; then
  "$bin" "${args[@]}"
elif [[ -f "$dll" ]]; then
  dotnet "$dll" "${args[@]}"
else
  echo "ERROR: VisionStudio.OfflineTool not found in $BUNDLE_ROOT/tools" >&2
  exit 1
fi
