from __future__ import annotations

import importlib.util
import json
import pathlib
import sys
import unittest

SCRIPTS_DIR = pathlib.Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("sync_node_metadata", SCRIPTS_DIR / "sync-node-metadata.py")
assert SPEC is not None and SPEC.loader is not None
snm = importlib.util.module_from_spec(SPEC)
sys.modules["sync_node_metadata"] = snm
SPEC.loader.exec_module(snm)


class NodeMetadataTests(unittest.TestCase):
    def test_committed_metadata_and_artifacts_are_in_sync(self) -> None:
        self.assertEqual(snm.check_all(), 0)

    def test_production_recommended_nodes_have_dataset_and_budgets(self) -> None:
        doc = json.loads(snm.METADATA_JSON.read_text(encoding="utf-8"))
        prod = [n for n in doc["nodes"] if n["maturity"] == "ProductionRecommended"]
        self.assertGreater(len(prod), 0)
        for node in prod:
            self.assertTrue(node["testDataset"], f"{node['id']} missing testDataset")
            self.assertGreater(node["runtimeBudgetMs"], 0)
            self.assertGreater(node["memoryBudgetMb"], 0)


if __name__ == "__main__":
    unittest.main()
