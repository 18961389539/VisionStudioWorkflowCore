#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
RUNTIME="linux-x64"
OUTPUT_DIR="$ROOT/artifacts/offline-packages"
OFFLINE_CACHE=""
SIGNING_PFX=""
SIGNING_PASSWORD=""
SIG_ALG="RSA-SHA256"
GENERATE_TEST_CERT=0
SELF_CONTAINED=true
SKIP_INSTALL=0
SKIP_FRONTEND_BUILD=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --runtime) RUNTIME="$2"; shift 2 ;;
    --output) OUTPUT_DIR="$2"; shift 2 ;;
    --offline-cache) OFFLINE_CACHE="$2"; shift 2 ;;
    --signing-pfx) SIGNING_PFX="$2"; shift 2 ;;
    --signing-password) SIGNING_PASSWORD="$2"; shift 2 ;;
    --sig-alg) SIG_ALG="$2"; shift 2 ;;
    --generate-test-cert) GENERATE_TEST_CERT=1; shift ;;
    --framework-dependent) SELF_CONTAINED=false; shift ;;
    --skip-install) SKIP_INSTALL=1; shift ;;
    --skip-frontend-build) SKIP_FRONTEND_BUILD=1; shift ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

mkdir -p "$OUTPUT_DIR"
VERSION="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"].strip())' "$ROOT/version.json" 2>/dev/null || node -e 'console.log(JSON.parse(require("fs").readFileSync(process.argv[1],"utf8")).version.trim())' "$ROOT/version.json")"
if [[ -z "$VERSION" ]]; then
  echo "Failed to read version from $ROOT/version.json" >&2
  exit 1
fi
BUNDLE_NAME="VisionStudio-${VERSION}-${RUNTIME}-offline"
BUNDLE_DIR="$OUTPUT_DIR/$BUNDLE_NAME"
rm -rf "$BUNDLE_DIR"
APP_DIR="$BUNDLE_DIR/app"
TOOLS_DIR="$BUNDLE_DIR/tools"
mkdir -p "$APP_DIR" "$TOOLS_DIR" "$TOOLS_DIR/sqlite-snapshot"

echo "== Packaging VisionStudio Offline Bundle ($BUNDLE_NAME) =="

RESTORE_EXTRA=()
if [[ -n "$OFFLINE_CACHE" ]]; then
  RESTORE_EXTRA=("--source" "$OFFLINE_CACHE/nuget-feed" "--configfile" "$OFFLINE_CACHE/nuget.config" "--packages" "$OFFLINE_CACHE/nuget-packages")
fi

(
  cd "$ROOT/backend"
  dotnet restore VisionStudio.slnx "${RESTORE_EXTRA[@]}"
  dotnet restore src/VisionStudio.Api/VisionStudio.Api.csproj -r "$RUNTIME" "${RESTORE_EXTRA[@]}"
  dotnet restore src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj -r "$RUNTIME" "${RESTORE_EXTRA[@]}"
  dotnet restore src/VisionStudio.SqliteSnapshot/VisionStudio.SqliteSnapshot.csproj -r "$RUNTIME" "${RESTORE_EXTRA[@]}"
  dotnet run --project src/VisionStudio.CatalogExporter/VisionStudio.CatalogExporter.csproj --no-restore -- --check "$ROOT/frontend/src/generated/catalog.generated.json"
)

if [[ "$SKIP_FRONTEND_BUILD" -eq 0 ]]; then
  (
    cd "$ROOT/frontend"
    if [[ "$SKIP_INSTALL" -eq 0 ]]; then
      if [[ -n "$OFFLINE_CACHE" ]]; then
        npm ci --offline --cache "$OFFLINE_CACHE/npm-cache" --no-audit --no-fund
      else
        npm ci --no-audit --no-fund
      fi
    fi
    npm run build
  )
elif [[ ! -f "$ROOT/frontend/dist/index.html" ]]; then
  echo "ERROR: --skip-frontend-build requires prebuilt frontend/dist/index.html." >&2
  exit 1
fi

WWWROOT="$ROOT/backend/src/VisionStudio.Api/wwwroot"
rm -rf "$WWWROOT"
mkdir -p "$WWWROOT"
cp -a "$ROOT/frontend/dist/." "$WWWROOT/"

dotnet publish "$ROOT/backend/src/VisionStudio.Api/VisionStudio.Api.csproj" -c Release -r "$RUNTIME" --self-contained "$SELF_CONTAINED" --no-restore -o "$APP_DIR"
dotnet publish "$ROOT/backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj" -c Release -r "$RUNTIME" --self-contained "$SELF_CONTAINED" --no-restore -o "$TOOLS_DIR"
dotnet publish "$ROOT/backend/src/VisionStudio.SqliteSnapshot/VisionStudio.SqliteSnapshot.csproj" -c Release -r "$RUNTIME" --self-contained "$SELF_CONTAINED" --no-restore -o "$TOOLS_DIR/sqlite-snapshot"

API_HASH="$(sha256sum "$APP_DIR/VisionStudio.Api.dll" | awk '{print $1}')"
COMMIT="$(git -C "$ROOT" rev-parse HEAD 2>/dev/null || true)"
BRANCH="$(git -C "$ROOT" rev-parse --abbrev-ref HEAD 2>/dev/null || true)"
BUILT_AT="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

cat > "$APP_DIR/build-info.json" <<EOF
{
  "version": "$VERSION",
  "targetRid": "$RUNTIME",
  "selfContained": $SELF_CONTAINED,
  "commit": "$COMMIT",
  "branch": "$BRANCH",
  "builtAt": "$BUILT_AT",
  "apiDllSha256": "$API_HASH"
}
EOF

cat > "$BUNDLE_DIR/manifest.json" <<EOF
{
  "schemaVersion": 1,
  "product": "VisionStudio.WorkflowCore",
  "version": "$VERSION",
  "targetRid": "$RUNTIME",
  "selfContained": $SELF_CONTAINED,
  "builtAt": "$BUILT_AT",
  "commit": "$COMMIT",
  "branch": "$BRANCH",
  "apiDllSha256": "$API_HASH",
  "sbomFile": "sbom.cdx.json",
  "checksumFile": "SHA256SUMS",
  "signatureFile": "signature.json",
  "requiredAssets": [
    "VisionStudio.Api.dll",
    "appsettings.json",
    "wwwroot/index.html",
    "VisionStudio.Plugin.Worker.dll",
    "VisionStudio.Script.Worker.dll",
    "build-info.json"
  ]
}
EOF

if [[ "$RUNTIME" == "linux-x64" ]]; then
  cp -a "$ROOT/deploy/linux/"*.sh "$BUNDLE_DIR/"
  chmod +x "$BUNDLE_DIR/"*.sh
  mkdir -p "$BUNDLE_DIR/systemd"
  cp -a "$ROOT/deploy/systemd/." "$BUNDLE_DIR/systemd/"
else
  cp -a "$ROOT/deploy/windows/." "$BUNDLE_DIR/"
fi

HOST_TOOL_DLL="$ROOT/backend/src/VisionStudio.OfflineTool/bin/Release/net10.0/VisionStudio.OfflineTool.dll"
if [[ ! -f "$HOST_TOOL_DLL" ]]; then
  dotnet build "$ROOT/backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj" -c Release --no-restore --nologo -v q
fi

dotnet "$HOST_TOOL_DLL" generate-sbom "$APP_DIR" "$BUNDLE_DIR/sbom.cdx.json" --npm-lock "$ROOT/frontend/package-lock.json" --version "$VERSION"
dotnet "$HOST_TOOL_DLL" write-sha256 "$BUNDLE_DIR"

if [[ "$GENERATE_TEST_CERT" -eq 1 && -z "$SIGNING_PFX" ]]; then
  SIGNING_PFX="$OUTPUT_DIR/test-release-signing.pfx"
  SIGNING_PASSWORD="${SIGNING_PASSWORD:-VisionStudioTestSigning!}"
  ALG_SHORT="RSA"
  if [[ "$SIG_ALG" == ECDSA* ]]; then ALG_SHORT="ECDSA"; fi
  THUMB="$(dotnet "$HOST_TOOL_DLL" create-test-cert "$SIGNING_PFX" "$SIGNING_PASSWORD" --alg "$ALG_SHORT")"
  echo "Generated test signing certificate (thumbprint=$THUMB): $SIGNING_PFX"
fi

if [[ -n "$SIGNING_PFX" ]]; then
  dotnet "$HOST_TOOL_DLL" sign "$BUNDLE_DIR" "$SIGNING_PFX" "$SIGNING_PASSWORD" --alg "$SIG_ALG"
  dotnet "$HOST_TOOL_DLL" verify-signature "$BUNDLE_DIR"
else
  dotnet "$HOST_TOOL_DLL" verify-sha256 "$BUNDLE_DIR"
  echo "WARNING: Package was NOT cryptographically signed (pass --signing-pfx or --generate-test-cert)." >&2
fi

if [[ "$RUNTIME" == "linux-x64" ]]; then
  TAR_PATH="$OUTPUT_DIR/${BUNDLE_NAME}.tar.gz"
  rm -f "$TAR_PATH"
  tar -czf "$TAR_PATH" -C "$OUTPUT_DIR" "$BUNDLE_NAME"
  (cd "$OUTPUT_DIR" && sha256sum "${BUNDLE_NAME}.tar.gz" > "${BUNDLE_NAME}.tar.gz.sha256")
  echo "Linux offline tar package: $TAR_PATH"

  DEB_STAGE="$OUTPUT_DIR/${BUNDLE_NAME}.deb-stage"
  rm -rf "$DEB_STAGE"
  mkdir -p "$DEB_STAGE/opt/visionstudio" "$DEB_STAGE/lib/systemd/system" "$DEB_STAGE/etc/visionstudio" "$DEB_STAGE/DEBIAN"
  cp -a "$BUNDLE_DIR/." "$DEB_STAGE/opt/visionstudio/"
  cp -a "$ROOT/deploy/systemd/visionstudio-api.service" "$DEB_STAGE/lib/systemd/system/"
  cp -a "$ROOT/deploy/systemd/visionstudio-api.env.example" "$DEB_STAGE/etc/visionstudio/visionstudio.env"
  sed -e "s/__VERSION__/$VERSION/g" -e "s/__ARCH__/amd64/g" "$ROOT/deploy/linux/debian/control.in" > "$DEB_STAGE/DEBIAN/control"
  printf '/etc/visionstudio/visionstudio.env\n' > "$DEB_STAGE/DEBIAN/conffiles"
  cp -a "$ROOT/deploy/linux/debian/postinst" "$ROOT/deploy/linux/debian/prerm" "$ROOT/deploy/linux/debian/postrm" "$DEB_STAGE/DEBIAN/"
  chmod 0755 "$DEB_STAGE/DEBIAN/postinst" "$DEB_STAGE/DEBIAN/prerm" "$DEB_STAGE/DEBIAN/postrm"

  DEB_PATH="$OUTPUT_DIR/visionstudio-workflowcore_${VERSION}_amd64.deb"
  if command -v dpkg-deb >/dev/null 2>&1; then
    dpkg-deb --build --root-owner-group "$DEB_STAGE" "$DEB_PATH"
  else
    python3 "$ROOT/scripts/build-deb.py" "$DEB_STAGE" "$DEB_PATH"
  fi
  (cd "$OUTPUT_DIR" && sha256sum "$(basename "$DEB_PATH")" > "$(basename "$DEB_PATH").sha256")
  rm -rf "$DEB_STAGE"
  echo "Linux .deb package: $DEB_PATH"
fi
