#!/usr/bin/env python3
from __future__ import annotations

import json
import pathlib
import re
import sys

try:
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
except Exception:
    pass

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))

from audit.catalog_contracts import audit_executor_and_catalog_contracts
from audit.context import AuditContext


def main() -> int:
    ctx = AuditContext(ROOT)
    catalog_ctx = audit_executor_and_catalog_contracts(ctx)

    generated_items = catalog_ctx["generated_catalog_items"]
    metadata_path = ROOT / "contracts/node-catalog-metadata.json"
    if not metadata_path.is_file():
        ctx.fail("Missing contracts/node-catalog-metadata.json")
    else:
        metadata_doc = json.loads(metadata_path.read_text(encoding="utf-8"))
        meta_by_id = {n["id"]: n for n in metadata_doc.get("nodes", [])}
        cat_by_id = {item["type"]: item for item in generated_items}

        if set(meta_by_id.keys()) != set(cat_by_id.keys()):
            missing = sorted(set(cat_by_id.keys()) - set(meta_by_id.keys()))
            extra = sorted(set(meta_by_id.keys()) - set(cat_by_id.keys()))
            if missing:
                ctx.fail(f"Metadata missing node types: {', '.join(missing[:10])}")
            if extra:
                ctx.fail(f"Metadata has extra node types: {', '.join(extra[:10])}")

        for node_type, item in sorted(cat_by_id.items()):
            meta = meta_by_id.get(node_type)
            if meta is None:
                continue
            cat_params = {p["name"]: p for p in item.get("parameters", [])}
            meta_params = {p["name"]: p for p in meta.get("parameters", [])}
            if set(cat_params.keys()) != set(meta_params.keys()):
                ctx.fail(f"Parameter set mismatch between catalog.generated.json and node-catalog-metadata.json on {node_type}")
                continue
            for pname, cp in cat_params.items():
                mp = meta_params[pname]
                for field in ("type", "defaultValue", "unit", "sinceVersion", "deprecatedSince"):
                    if cp.get(field) != mp.get(field):
                        ctx.fail(
                            f"Metadata drift on {node_type}.{pname}.{field}: "
                            f"catalog={cp.get(field)!r} metadata={mp.get(field)!r}"
                        )

    # Verify versioned parameters have migration backfill coverage in NodeParameterMigration.cs
    migration_src = (ROOT / "backend/src/VisionStudio.Engine/NodeParameterMigration.cs").read_text(encoding="utf-8")
    # Parse rule blocks: NodeType: "x" ... Backfills: [ new("param", ...), ... ]
    rule_blocks = re.findall(
        r'NodeType:\s*"([^"]+)".*?Backfills:\s*\[(.*?)\]',
        migration_src,
        flags=re.S,
    )
    migrated_params_by_node: dict[str, set[str]] = {}
    for node_type, backfills_block in rule_blocks:
        params = set(re.findall(r'new\(\s*"([^"]+)"', backfills_block))
        migrated_params_by_node.setdefault(node_type, set()).update(params)

    for item in generated_items:
        node_type = item["type"]
        for p in item.get("parameters", []):
            since = p.get("sinceVersion")
            if since == "v0.63":
                pname = p["name"]
                if pname not in migrated_params_by_node.get(node_type, set()):
                    ctx.fail(
                        f"Versioned parameter {node_type}.{pname} (sinceVersion={since}) "
                        "is missing a backfill rule in NodeParameterMigration.cs"
                    )

    if ctx.errors:
        print("CATALOG PARAMETER CONSISTENCY AUDIT FAILED")
        for err in ctx.errors:
            print(" -", err)
        return 1

    print(f"CATALOG PARAMETER CONSISTENCY AUDIT PASSED ({len(generated_items)} nodes)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
