import importlib.util
import json
import pathlib
import subprocess
import sys
import tempfile
import unittest

_SCRIPT = pathlib.Path(__file__).resolve().parents[1] / "compare-test-results.py"
_SPEC = importlib.util.spec_from_file_location("compare_test_results", _SCRIPT)
compare_test_results = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(compare_test_results)

TRX_TEMPLATE = """<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
{results}
  </Results>
</TestRun>
"""

RESULT_TEMPLATE = """    <UnitTestResult testId="guid-{i}" testName="{name}" outcome="{outcome}" duration="{duration}" computerName="runner" />"""


def write_trx(directory: pathlib.Path, filename: str, rows: list[tuple[str, str, str]]) -> pathlib.Path:
    results = "\n".join(
        RESULT_TEMPLATE.format(i=index, name=name, outcome=outcome, duration=duration)
        for index, (name, outcome, duration) in enumerate(rows)
    )
    path = directory / filename
    path.write_text(TRX_TEMPLATE.format(results=results), encoding="utf-8")
    return path


class CompareTestResultsTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = pathlib.Path(self.temp.name)

    def test_identical_results_produce_no_differences(self) -> None:
        rows = [
            ("A.Tests.One", "Passed", "00:00:01.0000000"),
            ("A.Tests.Two", "Failed", "00:00:02.0000000"),
            ("A.Tests.Three", "NotExecuted", "00:00:00.0000000"),
        ]
        write_trx(self.root, "win.trx", rows)
        write_trx(self.root, "lin.trx", rows)
        windows = compare_test_results.load_trx_results(compare_test_results.collect_trx([str(self.root)]))
        linux = dict(windows)
        report = compare_test_results.compare(windows, linux)
        self.assertEqual(report["oneSidedFailures"], {"windowsOnlyFail": [], "linuxOnlyFail": []})
        self.assertEqual(report["bothFailed"], ["A.Tests.Two"])
        self.assertEqual(report["summary"]["windows"]["total"], 3)

    def test_one_sided_failures_are_classified_per_platform(self) -> None:
        win_file = self.root / "win"
        lin_file = self.root / "lin"
        win_file.mkdir()
        lin_file.mkdir()
        write_trx(win_file, "r.trx", [
            ("A.Tests.OnlyWindowsFails", "Failed", "00:00:01.0000000"),
            ("A.Tests.OnlyLinuxFails", "Passed", "00:00:01.0000000"),
            ("A.Tests.BothPass", "Passed", "00:00:01.0000000"),
        ])
        write_trx(lin_file, "r.trx", [
            ("A.Tests.OnlyWindowsFails", "Passed", "00:00:01.0000000"),
            ("A.Tests.OnlyLinuxFails", "Failed", "00:00:01.0000000"),
            ("A.Tests.BothPass", "Passed", "00:00:01.0000000"),
        ])
        report = compare_test_results.compare(
            compare_test_results.load_trx_results([win_file / "r.trx"]),
            compare_test_results.load_trx_results([lin_file / "r.trx"]),
        )
        self.assertEqual(report["oneSidedFailures"]["windowsOnlyFail"], ["A.Tests.OnlyWindowsFails"])
        self.assertEqual(report["oneSidedFailures"]["linuxOnlyFail"], ["A.Tests.OnlyLinuxFails"])

    def test_run_set_and_skip_differences_are_reported(self) -> None:
        write_trx(self.root, "win.trx", [
            ("A.Tests.WindowsOnly", "Passed", "00:00:01.0000000"),
            ("A.Tests.SkippedOnLinux", "Passed", "00:00:01.0000000"),
        ])
        write_trx(self.root, "lin.trx", [
            ("A.Tests.LinuxOnly", "Passed", "00:00:01.0000000"),
            ("A.Tests.SkippedOnLinux", "NotExecuted", "00:00:00.0000000"),
        ])
        windows = compare_test_results.load_trx_results([self.root / "win.trx"])
        linux = compare_test_results.load_trx_results([self.root / "lin.trx"])
        report = compare_test_results.compare(windows, linux)
        self.assertEqual(report["runSetDifferences"]["windowsOnlyRun"], ["A.Tests.WindowsOnly"])
        self.assertEqual(report["runSetDifferences"]["linuxOnlyRun"], ["A.Tests.LinuxOnly"])
        self.assertEqual(len(report["skippedDifferences"]), 1)
        self.assertEqual(report["skippedDifferences"][0]["test"], "A.Tests.SkippedOnLinux")

    def test_duplicate_names_keep_worst_outcome(self) -> None:
        write_trx(self.root, "win.trx", [
            ("A.Tests.Retry", "Passed", "00:00:01.0000000"),
            ("A.Tests.Retry", "Failed", "00:00:01.0000000"),
        ])
        results = compare_test_results.load_trx_results([self.root / "win.trx"])
        self.assertEqual(results["A.Tests.Retry"]["outcome"], "failed")

    def test_duration_anomaly_detection(self) -> None:
        write_trx(self.root, "win.trx", [("A.Tests.SlowOnLinux", "Passed", "00:00:01.0000000")])
        write_trx(self.root, "lin.trx", [("A.Tests.SlowOnLinux", "Passed", "00:00:05.0000000")])
        report = compare_test_results.compare(
            compare_test_results.load_trx_results([self.root / "win.trx"]),
            compare_test_results.load_trx_results([self.root / "lin.trx"]),
        )
        self.assertEqual(len(report["durationAnomalies"]), 1)
        self.assertEqual(report["durationAnomalies"][0]["ratio"], 5.0)

    def test_cli_writes_markdown_and_json_and_exits_zero_by_default(self) -> None:
        write_trx(self.root, "win.trx", [("A.Tests.X", "Passed", "00:00:01.0000000")])
        write_trx(self.root, "lin.trx", [("A.Tests.X", "Failed", "00:00:01.0000000")])
        output = self.root / "report.md"
        json_output = self.root / "report.json"
        completed = subprocess.run(
            [
                sys.executable, str(_SCRIPT),
                "--windows", str(self.root / "win.trx"),
                "--linux", str(self.root / "lin.trx"),
                "--output", str(output),
                "--json", str(json_output),
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(completed.returncode, 0, completed.stderr)
        self.assertIn("平台行为差异", output.read_text(encoding="utf-8"))
        payload = json.loads(json_output.read_text(encoding="utf-8"))
        self.assertEqual(payload["oneSidedFailures"]["linuxOnlyFail"], ["A.Tests.X"])

    def test_cli_fail_on_one_sided_failure_flag(self) -> None:
        write_trx(self.root, "win.trx", [("A.Tests.X", "Passed", "00:00:01.0000000")])
        write_trx(self.root, "lin.trx", [("A.Tests.X", "Failed", "00:00:01.0000000")])
        completed = subprocess.run(
            [
                sys.executable, str(_SCRIPT),
                "--windows", str(self.root / "win.trx"),
                "--linux", str(self.root / "lin.trx"),
                "--fail-on-one-sided-failure",
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(completed.returncode, 1)


if __name__ == "__main__":
    unittest.main()
