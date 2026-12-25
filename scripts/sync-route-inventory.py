#!/usr/bin/env python3
from __future__ import annotations

import argparse
import json
import pathlib
import re
import sys

try:
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = pathlib.Path(__file__).resolve().parents[1]
ENDPOINTS_DIR = ROOT / "backend/src/VisionStudio.Api/Endpoints"
CONTROLLERS_DIR = ROOT / "backend/src/VisionStudio.Api/Controllers"
INVENTORY_PATH = ROOT / "contracts/api-route-inventory.json"
VERSION = "v0.63"

MAP_PATTERN = re.compile(r'\.Map(Get|Post|Put|Delete|Patch)\("([^"]+)"\s*,')
GROUP_PATTERN = re.compile(r'\.MapGroup\("([^"]+)"\)')
PRODUCES_PATTERN = re.compile(r'\.Produces<([^>]+)>\s*\(')
AUTH_POLICY_PATTERN = re.compile(r'\.RequireAuthorization\(\s*SecurityPolicies\.([A-Za-z0-9_]+)\s*\)')
ROLE_AUDIT_PATTERN = re.compile(r'\.Require(Operator|Engineer|Administrator)\(\s*"([^"]+)"\s*,\s*"([^"]+)"\s*\)')
WITH_AUDIT_PATTERN = re.compile(r'\.WithAudit\(\s*"([^"]+)"\s*,\s*"([^"]+)"\s*\)')

PRIMITIVE_OR_INFRA_TYPES = {
    "string", "int", "long", "double", "float", "bool", "decimal", "guid",
    "datetime", "datetimeoffset", "cancellationtoken", "httpcontext", "httprequest",
    "httpresponse", "claimsprincipal", "iformfile", "iformfilecollection",
    "ilogger", "iconfiguration", "iwebhostenvironment", "ihostenvironment",
    "cancellationtoken", "stream",
}


def find_statement_end(source: str, start_idx: int) -> int:
    """Find the terminating semicolon of a Minimal API .Map*(...) statement."""
    depth_paren = 0
    depth_brace = 0
    in_string = False
    escape = False
    i = start_idx
    n = len(source)
    while i < n:
        ch = source[i]
        if in_string:
            if escape:
                escape = False
            elif ch == "\\":
                escape = True
            elif ch == '"':
                in_string = False
            i += 1
            continue
        if ch == '"':
            in_string = True
        elif ch == "(":
            depth_paren += 1
        elif ch == ")":
            depth_paren = max(0, depth_paren - 1)
        elif ch == "{":
            depth_brace += 1
        elif ch == "}":
            depth_brace = max(0, depth_brace - 1)
        elif ch == ";" and depth_paren == 0 and depth_brace == 0:
            return i
        i += 1
    return n


def extract_handler_params(stmt: str) -> str | None:
    """Extract the request body DTO type from the Minimal API lambda parameter list, if any."""
    arrow_idx = stmt.find("=>")
    if arrow_idx < 0:
        return None
    header = stmt[:arrow_idx]
    # Find the parameter list of the lambda (after the route path comma)
    comma_idx = header.find(",")
    if comma_idx < 0:
        return None
    params_part = header[comma_idx + 1:]
    open_paren = params_part.find("(")
    close_paren = params_part.rfind(")")
    if open_paren < 0 or close_paren <= open_paren:
        return None
    raw_params = params_part[open_paren + 1:close_paren]

    # Split top-level parameters respecting generic angle brackets
    parts: list[str] = []
    cur: list[str] = []
    angle = 0
    for ch in raw_params:
        if ch == "<":
            angle += 1
        elif ch == ">":
            angle = max(0, angle - 1)
        elif ch == "," and angle == 0:
            parts.append("".join(cur).strip())
            cur = []
            continue
        cur.append(ch)
    if cur:
        parts.append("".join(cur).strip())

    for p in parts:
        if not p:
            continue
        # Remove attributes like [FromBody], [FromQuery]
        cleaned = re.sub(r"\[[^\]]+\]\s*", "", p).strip()
        tokens = cleaned.split()
        if len(tokens) < 2:
            continue
        param_type = tokens[-2].rstrip("?")
        short_type = param_type.split(".")[-1]
        low = short_type.lower()
        if low in PRIMITIVE_OR_INFRA_TYPES:
            continue
        if (
            short_type.endswith("Request")
            or short_type.endswith("Payload")
            or short_type.endswith("Dto")
            or short_type.endswith("Definition")
            or short_type.endswith("Command")
            or short_type.endswith("Options")
            or "[FromBody]" in p
        ):
            return short_type
    return None


def is_runtime_only_allowed(method: str, path: str) -> bool:
    m = method.lower()
    if m in ("get", "head", "options"):
        return True
    p = path.lower()
    if p.startswith("/api/auth/") and m == "post":
        return True
    if p.startswith("/api/security/") and m in ("post", "put", "delete"):
        return True
    if p in (
        "/api/storage/cleanup",
        "/api/storage/backups",
        "/api/storage/restore",
        "/api/storage/maintenance/recover",
        "/api/upgrade/preflight",
        "/api/production/start",
        "/api/production/stop",
        "/api/production/recover",
        "/api/production/recipe-preflight",
        "/api/production/recipe-switch",
        "/api/production/stations/control",
        "/api/production/runtimes/start-all",
        "/api/production/runtimes/stop-all",
        "/api/production/recipe-deliveries",
        "/api/production/device-actions/resolve",
    ) and m == "post":
        return True
    if p.startswith("/api/storage/backups/") and m == "delete":
        return True
    if p.startswith("/api/production/recipe-deliveries/") and p.endswith("/publish") and m == "post":
        return True
    if p.startswith("/api/leases/") and p.endswith("/release") and m == "post":
        return True
    if p.startswith("/api/production/stations/") and m == "post":
        return True
    if p.startswith("/api/alarms/") and m == "post":
        return True
    return False


def is_offline_allowed(path: str) -> bool:
    p = path.lower()
    # External AI provider endpoints may require remote LLM connectivity when configured for cloud
    if p in ("/api/ai/investigate", "/api/ai/workflows/refactor", "/api/ai/solutions/propose"):
        return False
    return True


def collect_routes() -> list[dict]:
    routes: list[dict] = []
    seen: set[tuple[str, str]] = set()

    for cs_file in sorted(ENDPOINTS_DIR.glob("*.cs")):
        source = cs_file.read_text(encoding="utf-8")
        groups = GROUP_PATTERN.findall(source)
        prefix = groups[0] if groups else ""

        for match in MAP_PATTERN.finditer(source):
            method = match.group(1).lower()
            raw_path = match.group(2)
            full_path = f"{prefix.rstrip('/')}/{raw_path.lstrip('/')}" if prefix else raw_path
            stmt_end = find_statement_end(source, match.start())
            stmt = source[match.start():stmt_end + 1]

            key = (method, full_path)
            if key in seen:
                continue
            seen.add(key)

            auth_policy = "Authenticated"
            audit_action: str | None = None
            audit_resource: str | None = None

            if ".AllowAnonymous()" in stmt:
                auth_policy = "Anonymous"
            else:
                role_match = ROLE_AUDIT_PATTERN.search(stmt)
                if role_match:
                    auth_policy = role_match.group(1)
                    audit_action = role_match.group(2)
                    audit_resource = role_match.group(3)
                else:
                    auth_match = AUTH_POLICY_PATTERN.search(stmt)
                    if auth_match:
                        auth_policy = auth_match.group(1)
                    elif ".RequireAuthorization()" in stmt:
                        auth_policy = "Authenticated"

            audit_match = WITH_AUDIT_PATTERN.search(stmt)
            if audit_match:
                audit_action = audit_match.group(1)
                audit_resource = audit_match.group(2)

            produces_match = PRODUCES_PATTERN.search(stmt)
            output_model = produces_match.group(1).strip() if produces_match else None
            input_model = extract_handler_params(stmt)

            idempotent = (
                method in ("get", "put", "delete")
                or ".WithIdempotency(" in stmt
            )

            routes.append({
                "method": method,
                "path": full_path,
                "authPolicy": auth_policy,
                "runtimeOnlyAllowed": is_runtime_only_allowed(method, full_path),
                "idempotent": idempotent,
                "offlineAllowed": is_offline_allowed(full_path),
                "auditAction": audit_action,
                "auditResource": audit_resource,
                "inputModel": input_model,
                "outputModel": output_model,
            })

    routes.sort(key=lambda r: (r["method"], r["path"]))
    return routes


def build_inventory() -> dict:
    return {
        "version": VERSION,
        "routes": collect_routes(),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate or verify contracts/api-route-inventory.json")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--write", action="store_true", help="Regenerate contracts/api-route-inventory.json")
    group.add_argument("--check", action="store_true", help="Verify contracts/api-route-inventory.json matches endpoints")
    args = parser.parse_args()

    generated = build_inventory()
    if args.write:
        INVENTORY_PATH.write_text(json.dumps(generated, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"Wrote {len(generated['routes'])} routes to {INVENTORY_PATH}")
        return 0

    if not INVENTORY_PATH.exists():
        print(f"Route inventory missing: {INVENTORY_PATH}", file=sys.stderr)
        return 1

    current = json.loads(INVENTORY_PATH.read_text(encoding="utf-8"))
    if current != generated:
        cur_keys = {(r["method"], r["path"]) for r in current.get("routes", [])}
        gen_keys = {(r["method"], r["path"]) for r in generated["routes"]}
        missing = sorted(gen_keys - cur_keys)
        extra = sorted(cur_keys - gen_keys)
        print("Route inventory is out of sync with backend endpoints!", file=sys.stderr)
        if missing:
            print("Missing in inventory:", ", ".join(f"{m.upper()} {p}" for m, p in missing), file=sys.stderr)
        if extra:
            print("Extra in inventory:", ", ".join(f"{m.upper()} {p}" for m, p in extra), file=sys.stderr)
        if not missing and not extra:
            print("Route metadata differs from endpoint definitions. Run: python scripts/sync-route-inventory.py --write", file=sys.stderr)
        return 1

    print(f"Route inventory OK: {len(generated['routes'])} routes in sync.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
