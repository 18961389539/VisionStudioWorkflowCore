import pathlib
import subprocess
import sys
import tempfile
import unittest

from scripts.audit.catalog_contracts import audit_opencv_node_calls
from scripts.audit.context import AuditContext


class OpenCvNodeGateTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = pathlib.Path(self.temp.name)
        self.nodes = self.root / "backend" / "src" / "VisionStudio.Engine" / "Nodes"
        self.nodes.mkdir(parents=True)
        (self.nodes.parent / "VisionStudio.Engine.csproj").write_text(
            '<PackageReference Include="JLVisionLib"/><PackageReference Include="Microsoft.ML.OnnxRuntime"/>',
            encoding="utf-8",
        )
        # 审计同时校验三条算法后端依赖被隔离在各自算法包内，测试夹具需提供最小 csproj。
        for project, package in (
            ("VisionStudio.Algorithms.JLVision", "JLVisionLib"),
            ("VisionStudio.Algorithms.Onnx", "Microsoft.ML.OnnxRuntime"),
            ("VisionStudio.Algorithms.Ocr", "TesseractOCR"),
        ):
            project_dir = self.root / "backend" / "src" / project
            project_dir.mkdir(parents=True)
            (project_dir / f"{project}.csproj").write_text(
                f'<PackageReference Include="{package}"/>', encoding="utf-8"
            )
        self.ctx = AuditContext(self.root)

    def test_direct_algorithm_call_fails_even_with_old_baseline(self) -> None:
        nested = self.nodes / "Matching"
        nested.mkdir()
        (nested / "ExampleNode.cs").write_text(
            "class ExampleNode : IVisionNodeExecutor { void Run() { Cv2.GaussianBlur(); } }",
            encoding="utf-8",
        )
        baseline = self.root / "scripts" / "opencv-call-baseline.json"
        baseline.parent.mkdir()
        baseline.write_text('[["ExampleNode.cs", "ExampleNode", "GaussianBlur"]]', encoding="utf-8")
        audit_opencv_node_calls(self.ctx)
        self.assertEqual(
            self.ctx.errors,
            ["OpenCV algorithm call remains in node: ExampleNode.cs: Cv2.GaussianBlur"],
        )

    def test_existing_io_and_drawing_allowed_but_handeye_requires_algorithm_layer(self) -> None:
        (self.nodes / "ExampleNode.cs").write_text(
            "class ExampleNode : IVisionNodeExecutor { void Run() { Cv2.ImRead(); Cv2.Circle(); } }",
            encoding="utf-8",
        )
        (self.nodes / "HandEye3DCalibrationNode.cs").write_text(
            "class HandEye3DCalibrationNode : IVisionNodeExecutor { void Run() { Cv2.CalibrateHandEye(); } }",
            encoding="utf-8",
        )
        audit_opencv_node_calls(self.ctx)
        self.assertEqual(
            self.ctx.errors,
            ["OpenCV algorithm call remains in node: HandEye3DCalibrationNode.cs: Cv2.CalibrateHandEye"],
        )

    def test_helper_file_without_executor_interface_is_also_checked(self) -> None:
        (self.nodes / "NodeHelper.cs").write_text(
            "internal static class NodeHelper { static void Prep() { Cv2.Threshold(); } }",
            encoding="utf-8",
        )
        audit_opencv_node_calls(self.ctx)
        self.assertEqual(
            self.ctx.errors,
            ["OpenCV algorithm call remains in node: NodeHelper.cs: Cv2.Threshold"],
        )

    def test_node_layer_budget_is_frozen_and_only_shrinks(self) -> None:
        # 架构分离 ratchet：节点层 OpenCV 直调的“历史登记”上限被冻结，只允许随迁移下降。
        # 任何人新增例外使 len 超过预算，静态审计都会失败——强制把新实现放进算法包。
        from scripts.audit import catalog_contracts as module

        self.assertEqual(len(module.ALLOWED_CV_NODE_EXCEPTIONS), module.NODE_LAYER_CV_CALL_BUDGET)

    def test_removed_baseline_writer_is_rejected(self) -> None:
        script = pathlib.Path(__file__).resolve().parents[1] / "static-audit.py"
        result = subprocess.run(
            [sys.executable, str(script), "--write-opencv-baseline"],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(result.returncode, 2)
        self.assertIn("Unknown option", result.stderr)


if __name__ == "__main__":
    unittest.main()
