#!/usr/bin/env bash
set -euo pipefail

INSTALL_DIR="/opt/visionstudio"
DATA_ROOT="/var/lib/visionstudio"
ENV_DIR="/etc/visionstudio"
SERVICE_NAME="visionstudio-api"
REMOVE_PREVIOUS=0
PURGE_DATA=0
YES=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --install-dir) INSTALL_DIR="$2"; shift 2 ;;
    --data-root) DATA_ROOT="$2"; shift 2 ;;
    --service-name) SERVICE_NAME="$2"; shift 2 ;;
    --remove-previous) REMOVE_PREVIOUS=1; shift ;;
    --purge-data) PURGE_DATA=1; shift ;;
    --yes|-y) YES=1; shift ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

echo "== VisionStudio Linux Uninstaller =="
echo "  InstallDir : $INSTALL_DIR"
echo "  DataRoot   : $DATA_ROOT"

if command -v systemctl >/dev/null 2>&1 && [[ -d /run/systemd/system ]]; then
  if systemctl list-unit-files | grep -q "^${SERVICE_NAME}\.service"; then
    systemctl stop "${SERVICE_NAME}.service" || true
    systemctl disable "${SERVICE_NAME}.service" || true
  fi
  rm -f "/etc/systemd/system/${SERVICE_NAME}.service" "/lib/systemd/system/${SERVICE_NAME}.service"
  systemctl daemon-reload || true
fi

if [[ -d "$INSTALL_DIR" ]]; then
  rm -rf -- "$INSTALL_DIR"
  echo "Removed application directory: $INSTALL_DIR"
fi
if [[ "$REMOVE_PREVIOUS" -eq 1 && -d "${INSTALL_DIR}.previous" ]]; then
  rm -rf -- "${INSTALL_DIR}.previous"
  echo "Removed previous rollback directory: ${INSTALL_DIR}.previous"
fi
if [[ "$REMOVE_PREVIOUS" -eq 1 && -d "${INSTALL_DIR}/app.previous" ]]; then
  rm -rf -- "${INSTALL_DIR}/app.previous"
fi

if [[ "$PURGE_DATA" -eq 1 ]]; then
  if [[ "$YES" -ne 1 ]]; then
    read -r -p "Type DELETE to permanently purge DataRoot '$DATA_ROOT' and '$ENV_DIR': " confirm
    if [[ "$confirm" != "DELETE" ]]; then
      echo "Purge cancelled; data preserved at '$DATA_ROOT'."
      exit 0
    fi
  fi
  rm -rf -- "$DATA_ROOT" "$ENV_DIR"
  echo "Purged DataRoot and configuration: $DATA_ROOT, $ENV_DIR"
else
  echo "Preserved DataRoot and configuration: $DATA_ROOT, $ENV_DIR"
fi

echo "VisionStudio uninstall completed."
