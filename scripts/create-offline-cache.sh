#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
OUT_DIR="${1:-$ROOT/artifacts/offline-cache}"
RIDS="${VISIONSTUDIO_CACHE_RIDS:-linux-x64 win-x64}"
SKIP_NPM="${VISIONSTUDIO_CACHE_SKIP_NPM:-0}"

NUGET_FEED_DIR="$OUT_DIR/nuget-feed"
NPM_CACHE_DIR="$OUT_DIR/npm-cache"
mkdir -p "$NUGET_FEED_DIR" "$NPM_CACHE_DIR"

echo "== Building VisionStudio Offline Dependency Cache =="
echo "  Output : $OUT_DIR"
echo "  RIDs   : $RIDS"

dotnet restore "$ROOT/backend/VisionStudio.slnx"
for rid in $RIDS; do
  dotnet restore "$ROOT/backend/src/VisionStudio.Api/VisionStudio.Api.csproj" -r "$rid" -p:SelfContained=true
  dotnet restore "$ROOT/backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj" -r "$rid" -p:SelfContained=true
  dotnet restore "$ROOT/backend/src/VisionStudio.SqliteSnapshot/VisionStudio.SqliteSnapshot.csproj" -r "$rid" -p:SelfContained=true
done

GLOBAL_PKGS="$(dotnet nuget locals global-packages --list | sed 's/^[^:]*:[[:space:]]*//')"
dotnet build "$ROOT/backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj" -c Release --no-restore --nologo -v q
dotnet run --project "$ROOT/backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj" -c Release --no-build -- collect-nuget-feed "$ROOT/backend" "$GLOBAL_PKGS" "$NUGET_FEED_DIR"

cat > "$OUT_DIR/nuget.config" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="visionstudio-offline" value="./nuget-feed" />
  </packageSources>
</configuration>
EOF

if [[ "$SKIP_NPM" != "1" ]]; then
  (
    cd "$ROOT/frontend"
    npm ci --cache "$NPM_CACHE_DIR" --prefer-offline --no-audit --no-fund
    if [[ -f "tools/contract-gen/package-lock.json" ]]; then
      npm ci --prefix tools/contract-gen --cache "$NPM_CACHE_DIR" --prefer-offline --no-audit --no-fund
    fi
  )
fi

NUPKG_COUNT="$(find "$NUGET_FEED_DIR" -maxdepth 1 -type f -name '*.nupkg' | wc -l | tr -d ' ')"
cat > "$OUT_DIR/cache-manifest.json" <<EOF
{
  "schemaVersion": 1,
  "createdAt": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "nugetFeedPackages": $NUPKG_COUNT,
  "includesNpmCache": $([[ "$SKIP_NPM" != "1" ]] && echo true || echo false)
}
EOF

dotnet run --project "$ROOT/backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj" -c Release --no-restore -- write-sha256 "$OUT_DIR"
echo "Offline dependency cache ready: $OUT_DIR"
