#!/usr/bin/env bash
# Local development only. The development account must stay on loopback.
set -euo pipefail
cd "$(dirname "$0")/.."
export ASPNETCORE_ENVIRONMENT=Development
export DOTNET_ENVIRONMENT=Development
export VISIONSTUDIO_DATA_ROOT="${VISIONSTUDIO_DATA_ROOT:-$PWD/artifacts/dev-data}"
mkdir -p "$VISIONSTUDIO_DATA_ROOT"
exec dotnet run --project backend/src/VisionStudio.Api --no-launch-profile "$@" -- --urls http://127.0.0.1:5280
