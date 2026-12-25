#!/usr/bin/env python3
from __future__ import annotations

import argparse
import json
import pathlib
import subprocess
import sys

try:
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = pathlib.Path(__file__).resolve().parents[1]
INVENTORY_PATH = ROOT / "contracts/api-route-inventory.json"
EXPORTER_PROJECT = ROOT / "backend/src/VisionStudio.RouteExporter/VisionStudio.RouteExporter.csproj"
DOCS_DIR = ROOT / "docs/generated"
GENERATED_DOCS = (
    DOCS_DIR / "api-reference.md",
    DOCS_DIR / "api-permission-matrix.md",
    DOCS_DIR / "api-audit-requirements.md",
    DOCS_DIR / "api-idempotency-requirements.md",
)
_ver_parts = json.loads((ROOT / "version.json").read_text(encoding="utf-8"))["version"].split("-")[0].split(".")
VERSION = f"v{_ver_parts[0]}.{_ver_parts[1]}"
REGEN_COMMANDS = (
    "dotnet run --project backend/src/VisionStudio.RouteExporter/VisionStudio.RouteExporter.csproj -- --write",
    "npm --prefix frontend run generate:contracts",
)
REQUIRED_KEYS = (
    "method",
    "path",
    "module",
    "authPolicy",
    "runtimeOnlyAllowed",
    "idempotent",
    "offlineAllowed",
    "requiresAudit",
    "requiresApproval",
)
PRODUCTION_WRITE_PREFIXES = (
    "/api/production",
    "/api/station-handshake",
    "/api/defect",
    "/api/model-packages",
    "/api/ocr/templates",
)


def run_exporter(mode: str, no_build: bool = False) -> int:
    cmd = ["dotnet", "run", "--project", str(EXPORTER_PROJECT)]
    if no_build:
        cmd.append("--no-build")
    cmd.extend(["--", mode, str(ROOT)])
    proc = subprocess.run(cmd, cwd=str(ROOT))
    return proc.returncode


def validate_inventory_document(doc: dict) -> list[str]:
    errors: list[str] = []
    if doc.get("version") != VERSION:
        errors.append(f"Unexpected inventory version: {doc.get('version')!r} (expected {VERSION!r})")

    routes = doc.get("routes")
    if not isinstance(routes, list) or len(routes) < 500:
        errors.append(f"Expected >= 500 routes, got {len(routes) if isinstance(routes, list) else type(routes).__name__}")
        return errors

    if doc.get("routeCount") != len(routes):
        errors.append(f"routeCount ({doc.get('routeCount')}) != len(routes) ({len(routes)})")

    keys = [(r.get("method", ""), r.get("path", "")) for r in routes]
    if keys != sorted(keys):
        errors.append("Routes are not stably sorted by (method, path).")
    if len(keys) != len(set(keys)):
        errors.append("Duplicate (method, path) entries found in route inventory.")

    for r in routes:
        method = r.get("method", "")
        path = r.get("path", "")
        for k in REQUIRED_KEYS:
            if k not in r:
                errors.append(f"{method.upper()} {path}: missing key '{k}'")
        if method not in ("get", "post", "put", "delete", "patch"):
            errors.append(f"Invalid method {method!r} for {path}")
        if not r.get("module"):
            errors.append(f"{method.upper()} {path}: empty module")

        if method in ("post", "put", "delete", "patch") and any(
            path.lower().startswith(prefix) for prefix in PRODUCTION_WRITE_PREFIXES
        ):
            if r.get("authPolicy") == "Anonymous":
                errors.append(f"Production write route must not be Anonymous: {method.upper()} {path}")
            if not r.get("requiresAudit"):
                errors.append(f"Production write route must require audit: {method.upper()} {path}")

    for doc_path in GENERATED_DOCS:
        if not doc_path.exists() or doc_path.stat().st_size == 0:
            errors.append(f"Generated API doc missing or empty: {doc_path.relative_to(ROOT)}")

    return errors


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate or verify route inventory and API contract docs")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--write", action="store_true", help="Regenerate route inventory, docs, and OpenAPI via VisionStudio.RouteExporter")
    group.add_argument("--check", action="store_true", help="Verify route inventory and generated docs")
    parser.add_argument("--verify-host", action="store_true", help="Also run VisionStudio.RouteExporter --check against live EndpointDataSource")
    args = parser.parse_args()

    if args.write:
        rc = run_exporter("--write")
        if rc != 0:
            print("Failed to regenerate route artifacts.", file=sys.stderr)
        return rc

    if not INVENTORY_PATH.exists():
        print(f"Route inventory missing: {INVENTORY_PATH}", file=sys.stderr)
        print("Run:", file=sys.stderr)
        for cmd in REGEN_COMMANDS:
            print(f"  {cmd}", file=sys.stderr)
        return 1

    current = json.loads(INVENTORY_PATH.read_text(encoding="utf-8"))
    errors = validate_inventory_document(current)
    if errors:
        print("Route inventory validation failed:", file=sys.stderr)
        for err in errors[:20]:
            print(f"  - {err}", file=sys.stderr)
        print("Run:", file=sys.stderr)
        for cmd in REGEN_COMMANDS:
            print(f"  {cmd}", file=sys.stderr)
        return 1

    if args.verify_host:
        rc = run_exporter("--check")
        if rc != 0:
            return rc

    print(f"Route inventory OK: {len(current['routes'])} routes validated.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
