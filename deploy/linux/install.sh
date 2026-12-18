#!/usr/bin/env bash
set -euo pipefail

BUNDLE_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
INSTALL_DIR="/opt/visionstudio"
DATA_ROOT="/var/lib/visionstudio"
ENV_FILE="/etc/visionstudio/visionstudio.env"
SERVICE_NAME="visionstudio-api"
URL="http://127.0.0.1:5080"
TRUSTED_THUMBPRINT=""
ALLOW_UNSIGNED=0
NO_SYSTEMD=0
NO_START=0
HEALTH_TIMEOUT=90

while [[ $# -gt 0 ]]; do
  case "$1" in
    --install-dir) INSTALL_DIR="$2"; shift 2 ;;
    --data-root) DATA_ROOT="$2"; shift 2 ;;
    --service-name) SERVICE_NAME="$2"; shift 2 ;;
    --url) URL="$2"; shift 2 ;;
    --trusted-thumbprint) TRUSTED_THUMBPRINT="$2"; shift 2 ;;
    --allow-unsigned) ALLOW_UNSIGNED=1; shift ;;
    --no-systemd) NO_SYSTEMD=1; shift ;;
    --no-start) NO_START=1; shift ;;
    --timeout) HEALTH_TIMEOUT="$2"; shift 2 ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

run_offline_tool() {
  local bin="$BUNDLE_ROOT/tools/VisionStudio.OfflineTool"
  local dll="$BUNDLE_ROOT/tools/VisionStudio.OfflineTool.dll"
  if [[ -x "$bin" ]]; then
    "$bin" "$@"
  elif [[ -f "$dll" ]]; then
    dotnet "$dll" "$@"
  else
    echo "ERROR: VisionStudio.OfflineTool not found in $BUNDLE_ROOT/tools" >&2
    exit 1
  fi
}

echo "== VisionStudio Linux Offline Installer =="
echo "  Bundle     : $BUNDLE_ROOT"
echo "  InstallDir : $INSTALL_DIR"
echo "  DataRoot   : $DATA_ROOT"

sig_args=("verify-signature" "$BUNDLE_ROOT")
if [[ -n "$TRUSTED_THUMBPRINT" ]]; then sig_args+=("--trusted-thumbprint" "$TRUSTED_THUMBPRINT"); fi
if [[ "$ALLOW_UNSIGNED" -eq 1 ]]; then sig_args+=("--allow-unsigned"); fi
run_offline_tool "${sig_args[@]}"
run_offline_tool "verify-sbom" "$BUNDLE_ROOT/sbom.cdx.json"

if [[ -f "$INSTALL_DIR/app/VisionStudio.Api.dll" || -f "$INSTALL_DIR/VisionStudio.Api.dll" ]]; then
  echo "ERROR: Existing installation found at '$INSTALL_DIR'. Run upgrade.sh instead." >&2
  exit 1
fi

case "$DATA_ROOT" in
  "$INSTALL_DIR"|"$INSTALL_DIR"/*)
    echo "ERROR: DataRoot '$DATA_ROOT' must live outside InstallDir '$INSTALL_DIR'." >&2
    exit 1
    ;;
esac

mkdir -p "$INSTALL_DIR/app" "$INSTALL_DIR/tools" "$DATA_ROOT"
cp -a "$BUNDLE_ROOT/app/." "$INSTALL_DIR/app/"
cp -a "$BUNDLE_ROOT/tools/." "$INSTALL_DIR/tools/"
for meta in manifest.json sbom.cdx.json SHA256SUMS signature.json publisher.cer; do
  if [[ -f "$BUNDLE_ROOT/$meta" ]]; then cp -a "$BUNDLE_ROOT/$meta" "$INSTALL_DIR/"; fi
done
chmod +x "$INSTALL_DIR/app/VisionStudio.Api" "$INSTALL_DIR/tools/VisionStudio.OfflineTool" 2>/dev/null || true

if [[ "$NO_SYSTEMD" -eq 0 ]]; then
  if ! getent group visionstudio >/dev/null 2>&1; then groupadd --system visionstudio; fi
  if ! getent passwd visionstudio >/dev/null 2>&1; then
    useradd --system --gid visionstudio --home-dir "$DATA_ROOT" --shell /usr/sbin/nologin visionstudio
  fi

  mkdir -p "$(dirname "$ENV_FILE")"
  if [[ ! -f "$ENV_FILE" && -f "$BUNDLE_ROOT/systemd/visionstudio-api.env.example" ]]; then
    sed "s|/var/lib/visionstudio|$DATA_ROOT|g" "$BUNDLE_ROOT/systemd/visionstudio-api.env.example" > "$ENV_FILE"
  fi
  chown -R visionstudio:visionstudio "$DATA_ROOT" "$(dirname "$ENV_FILE")"
  chmod 0750 "$DATA_ROOT" "$(dirname "$ENV_FILE")"

  UNIT_DST="/etc/systemd/system/${SERVICE_NAME}.service"
  sed -e "s|/opt/visionstudio/app|$INSTALL_DIR/app|g" \
      -e "s|/opt/visionstudio|$INSTALL_DIR|g" \
      -e "s|/var/lib/visionstudio|$DATA_ROOT|g" \
      -e "s|/etc/visionstudio/visionstudio.env|$ENV_FILE|g" \
      "$BUNDLE_ROOT/systemd/visionstudio-api.service" > "$UNIT_DST"

  systemctl daemon-reload
  systemctl enable "${SERVICE_NAME}.service"
  if [[ "$NO_START" -eq 0 ]]; then
    systemctl restart "${SERVICE_NAME}.service"
    run_offline_tool "healthcheck" "--base-url" "$URL" "--timeout" "$HEALTH_TIMEOUT" "--log-dir" "$DATA_ROOT/logs"
  fi
fi

echo "VisionStudio Linux offline installation completed successfully."
