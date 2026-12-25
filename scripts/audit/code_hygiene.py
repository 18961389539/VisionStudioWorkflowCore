from __future__ import annotations

import json
import pathlib
import re
from .context import AuditContext

EMPTY_CATCH_BASELINE = "scripts/empty-catch-baseline.json"

# 只有统一适配层可以直接消费 Response 的 JSON 体；其余代码必须走 apiJson/readJsonResponse/apiJsonResult。
FRONTEND_JSON_PARSE_ALLOWLIST = {
    "frontend/src/services/apiClient.ts",
    "frontend/src/services/apiErrors.ts",
}
FRONTEND_SKIP_PARTS = {"__tests__", "e2e", "dist", "node_modules", "generated"}


def audit_frontend_json_parsing(ctx: AuditContext) -> None:
    """禁止组件/hook 手写 response.json()：网关 HTML 错误页会变成 Unexpected token '<'。"""
    source_root = ctx.root / "frontend/src"
    if not source_root.is_dir():
        return
    violations: list[str] = []
    for path in sorted([*source_root.rglob("*.ts"), *source_root.rglob("*.tsx")]):
        rel = path.relative_to(ctx.root).as_posix()
        if rel in FRONTEND_JSON_PARSE_ALLOWLIST:
            continue
        if FRONTEND_SKIP_PARTS.intersection(path.parts) or path.name.endswith(".d.ts"):
            continue
        for index, line in enumerate(path.read_text(encoding="utf-8", errors="replace").splitlines()):
            stripped = line.strip()
            if stripped.startswith(("//", "*", "/*")):
                continue
            if "response.json(" in stripped:
                violations.append(f"{rel}:{index + 1}")
    if violations:
        preview = ", ".join(violations[:8])
        ctx.fail(
            "Manual response.json() found in frontend code (use apiJson/readJsonResponse/apiJsonResult): "
            f"{preview}{' …' if len(violations) > 8 else ''}"
        )
    else:
        ctx.ok("Frontend JSON parsing is centralized in apiClient/apiErrors (no manual response.json())")


def audit_changelog_version(ctx: AuditContext) -> None:
    version_meta = json.loads(ctx.read_safe("version.json"))
    api_version = str(version_meta.get("version", "")).strip()
    plugin_sdk_api = version_meta.get("pluginSdkApiVersion")
    api_major = str(version_meta.get("apiMajorVersion", "")).strip()
    if not api_version:
        ctx.fail("version.json is missing 'version'")
        return

    for csproj_rel in [
        "backend/src/VisionStudio.Api/VisionStudio.Api.csproj",
        "backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj",
    ]:
        csproj_text = ctx.read_safe(csproj_rel)
        if re.search(r"<Version>\s*[^<\s]+\s*</Version>", csproj_text):
            ctx.fail(f"{csproj_rel} must not hardcode <Version>; version is injected by backend/Directory.Build.props from version.json")

    frontend_pkg = json.loads(ctx.read_safe("frontend/package.json"))
    if frontend_pkg.get("version") != api_version:
        ctx.fail(f"frontend/package.json version ({frontend_pkg.get('version')}) != version.json ({api_version})")

    openapi = json.loads(ctx.read_safe("frontend/src/generated/openapi.json"))
    openapi_ver = openapi.get("info", {}).get("version")
    if openapi_ver != api_version:
        ctx.fail(f"frontend/src/generated/openapi.json info.version ({openapi_ver}) != version.json ({api_version})")

    expected_generated_ts = "\n".join([
        "/**",
        " * AUTO-GENERATED FILE — DO NOT EDIT MANUALLY.",
        " * Source: version.json",
        " * Generator: scripts/sync-version.mjs",
        " */",
        f'export const GENERATED_APP_VERSION = {json.dumps(api_version)} as const;',
        f'export const GENERATED_PLUGIN_SDK_API_VERSION = {plugin_sdk_api} as const;',
        f'export const GENERATED_API_MAJOR_VERSION = {json.dumps(api_major)} as const;',
        "",
    ])
    actual_generated_ts = ctx.read_safe("frontend/src/generated/version.generated.ts").replace("\r\n", "\n")
    if actual_generated_ts != expected_generated_ts:
        ctx.fail("frontend/src/generated/version.generated.ts is out of sync with version.json or was manually modified (run: node scripts/sync-version.mjs)")

    changelog = ctx.read_safe("CHANGELOG.md")
    if f"## {api_version}" not in changelog:
        ctx.fail(
            f"CHANGELOG.md has no section for version {api_version} "
            f'(expected a "## {api_version} - YYYY-MM-DD" heading)'
        )
    else:
        ctx.ok(f"Unified version {api_version} is consistent across version.json, csproj, frontend, OpenAPI, and CHANGELOG")


def scan_empty_catch_violations(root: pathlib.Path) -> dict[str, list[int]]:
    violations: dict[str, list[int]] = {}
    source_root = root / "backend/src"
    if not source_root.exists():
        return violations
    for path in sorted(source_root.rglob("*.cs")):
        rel = path.relative_to(root).as_posix()
        if "/obj/" in rel or "/bin/" in rel:
            continue
        lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
        for i, line in enumerate(lines):
            stripped = line.strip()
            if stripped.startswith("//") or not re.search(r"\bcatch\b", stripped):
                continue
            inline = re.search(r"\bcatch\b\s*(\([^)]*\))?\s*\{\s*\}", stripped)
            if inline:
                after = stripped[inline.end():].strip()
                if not (after.startswith("//") or after.startswith("/*")):
                    violations.setdefault(rel, []).append(i + 1)
                continue
            tail = re.sub(r"^.*?\bcatch\b", "catch", stripped)
            if "{" in tail:
                continue
            j = i + 1
            while j < len(lines) and not lines[j].strip():
                j += 1
            if j >= len(lines) or lines[j].strip() != "{":
                continue
            k = j + 1
            while k < len(lines) and not lines[k].strip():
                k += 1
            if k >= len(lines) or lines[k].strip() != "}":
                continue
            explained = any("//" in lines[m] or "/*" in lines[m] for m in range(i, k + 1))
            if not explained:
                violations.setdefault(rel, []).append(i + 1)
    return violations


def audit_empty_catch_baseline(ctx: AuditContext, write_baseline: bool) -> bool:
    empty_catch_hits = scan_empty_catch_violations(ctx.root)
    if write_baseline:
        payload = {
            "_comment": (
                '空 catch 的存量基线（棘轮）：值是该文件中"未写忽略原因"的空 catch 数量。'
                "只许降不许升——新增空 catch 必须写成 `catch { /* 或 // 原因 */ }` 或补注释，"
                "否则 static-audit 直接失败。行号会漂移，故按文件计数而不是锁行号。"
            ),
            "_updated": "2026-11-12",
            "unexplainedByFile": {rel: len(items) for rel, items in sorted(empty_catch_hits.items())},
        }
        (ctx.root / EMPTY_CATCH_BASELINE).write_text(
            json.dumps(payload, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8",
        )
        print(
            f"Empty-catch baseline written: {sum(len(v) for v in empty_catch_hits.values())} "
            f"unexplained clause(s) across {len(empty_catch_hits)} file(s) -> {EMPTY_CATCH_BASELINE}"
        )
        print("Other audit results were ignored because --write-empty-catch-baseline only refreshes the baseline.")
        return True

    baseline_file = ctx.root / EMPTY_CATCH_BASELINE
    if not baseline_file.exists():
        ctx.fail(
            f"Missing empty-catch baseline: {EMPTY_CATCH_BASELINE} "
            "(run static-audit.py --write-empty-catch-baseline once)"
        )
        return False

    allowed_by_file = json.loads(baseline_file.read_text(encoding="utf-8")).get("unexplainedByFile", {})
    for rel in sorted(set(allowed_by_file) | set(empty_catch_hits)):
        allowed = allowed_by_file.get(rel, 0)
        actual_lines = empty_catch_hits.get(rel, [])
        if len(actual_lines) > allowed:
            ctx.fail(
                f"Unexplained empty catch added in {rel}: {len(actual_lines)} > {allowed} "
                f'(lines {actual_lines}). Add a "// reason" comment or handle the error.'
            )
    baseline_total = sum(allowed_by_file.values())
    actual_total = sum(len(v) for v in empty_catch_hits.values())
    if actual_total > baseline_total:
        ctx.fail(f"Unexplained empty catch total grew: {actual_total} > {baseline_total}")
    elif actual_total < baseline_total:
        ctx.ok(
            f"Empty catch: {baseline_total - actual_total} baseline entr(y/ies) now explained — "
            "downshift scripts/empty-catch-baseline.json"
        )
    ctx.ok(f"Empty catch: {actual_total} unexplained clause(s) locked by baseline ({EMPTY_CATCH_BASELINE})")
    return False
