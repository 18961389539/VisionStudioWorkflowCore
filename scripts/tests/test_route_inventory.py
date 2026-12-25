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
    def test_generated_inventory_matches_committed_contract(self) -> None:
        committed = json.loads(sri.INVENTORY_PATH.read_text(encoding="utf-8"))
        generated = sri.build_inventory()
        self.assertEqual(committed, generated)

    def test_every_route_carries_required_metadata(self) -> None:
        generated = sri.build_inventory()
        self.assertGreater(len(generated["routes"]), 500)
        for route in generated["routes"]:
            for key in ("method", "path", "authPolicy", "runtimeOnlyAllowed", "idempotent", "offlineAllowed"):
                self.assertIn(key, route)
            self.assertIn(route["method"], ("get", "post", "put", "delete", "patch"))

    def test_destructive_and_critical_routes_have_audit_and_idempotency(self) -> None:
        generated = sri.build_inventory()
        by_key = {(r["method"], r["path"]): r for r in generated["routes"]}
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
            self.assertIsNotNone(entry["auditAction"], f"{method.upper()} {path} should declare auditAction")
            self.assertIn(entry["authPolicy"], ("Engineer", "Administrator"))


if __name__ == "__main__":
    unittest.main()
