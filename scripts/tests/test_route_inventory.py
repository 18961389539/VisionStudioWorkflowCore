from __future__ import annotations

import importlib.util
import json
import pathlib
import sys
import unittest

SCRIPTS_DIR = pathlib.Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("sync_route_inventory", SCRIPTS_DIR / "sync-route-inventory.py")
assert SPEC is not None and SPEC.loader is not None
sri = importlib.util.module_from_spec(SPEC)
sys.modules["sync_route_inventory"] = sri
SPEC.loader.exec_module(sri)


class RouteInventoryTests(unittest.TestCase):
    def test_inventory_and_generated_docs_are_valid(self) -> None:
        committed = json.loads(sri.INVENTORY_PATH.read_text(encoding="utf-8"))
        errors = sri.validate_inventory_document(committed)
        self.assertEqual(errors, [])

    def test_every_route_carries_required_metadata(self) -> None:
        committed = json.loads(sri.INVENTORY_PATH.read_text(encoding="utf-8"))
        self.assertGreater(len(committed["routes"]), 500)
        for route in committed["routes"]:
            for key in sri.REQUIRED_KEYS:
                self.assertIn(key, route)
            self.assertIn(route["method"], ("get", "post", "put", "delete", "patch"))

    def test_destructive_and_critical_routes_have_audit_and_idempotency(self) -> None:
        committed = json.loads(sri.INVENTORY_PATH.read_text(encoding="utf-8"))
        by_key = {(r["method"], r["path"]): r for r in committed["routes"]}
        for method, path in (
            ("post", "/api/ai/plans/{id}/execute"),
            ("post", "/api/ai/plans/{id}/rollback"),
            ("post", "/api/workflows/{id}/versions/{versionId}/restore"),
            ("post", "/api/traces/archive"),
            ("post", "/api/storage/backups/{backupId}/drill"),
            ("post", "/api/storage/tiering/run"),
            ("post", "/api/production/maturity-policy"),
        ):
            self.assertIn((method, path), by_key)
            entry = by_key[(method, path)]
            self.assertTrue(entry["idempotent"], f"{method.upper()} {path} should be idempotent")
            self.assertTrue(entry["requiresAudit"], f"{method.upper()} {path} should require audit")
            self.assertIsNotNone(entry["auditAction"], f"{method.upper()} {path} should declare auditAction")
            self.assertIn(entry["authPolicy"], ("Engineer", "Administrator"))

    def test_generated_openapi_and_frontend_types_are_deterministic(self) -> None:
        openapi_text = (sri.ROOT / "frontend/src/generated/openapi.json").read_text(encoding="utf-8")
        self.assertNotRegex(openapi_text, r"http://127\.0\.0\.1:\d+")
        api_types_text = (sri.ROOT / "frontend/src/generated/api-types.ts").read_text(encoding="utf-8")
        self.assertNotIn("Updated at:", api_types_text)
        type_bindings_text = (sri.ROOT / "frontend/src/generated/typeBindings.ts").read_text(encoding="utf-8")
        self.assertNotIn("更新时间：", type_bindings_text)


if __name__ == "__main__":
    unittest.main()
