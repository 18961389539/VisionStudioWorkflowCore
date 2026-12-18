#!/usr/bin/env python3
"""Windows × Linux 测试结果差异报告。

解析两侧 dotnet test 产出的 TRX（Visual Studio Test Results XML），按完全限定用例名对账：
  · 平台行为差异——一侧 Passed 另一侧 Failed（真正需要人工看的差异）；
  · 仅单侧运行——发现/过滤条件不一致或平台条件跳过；
  · 共性失败与跳过差异；
  · 双侧耗时统计（同名用例的耗时对比可发现性能漂移）。

报告性质：默认永远退出 0（差异即信息，不阻塞门禁）；--fail-on-one-sided-failure
可把"单侧失败"升级为非零退出，供未来收紧门禁用。

用法：
  python3 scripts/compare-test-results.py \
    --windows artifacts/test-results-win --linux artifacts/test-results-linux \
    --output artifacts/cross-platform-report.md --json artifacts/cross-platform-report.json
"""
from __future__ import annotations

import argparse
import json
import pathlib
import sys
import xml.etree.ElementTree as ET
from collections.abc import Iterable

FAILED_OUTCOMES = {"failed", "error", "timeout", "aborted", "notrunnable"}
PASSED_OUTCOMES = {"passed"}
SKIPPED_OUTCOMES = {"notexecuted", "pending", "inconclusive"}

# 同名用例出现多次（理论数据行/重试）时的严重度优先级：失败 > 跳过 > 通过。
_SEVERITY = {"failed": 2, "skipped": 1, "passed": 0}


def normalize_outcome(raw: str | None) -> str:
    outcome = (raw or "").strip().lower()
    if outcome in PASSED_OUTCOMES:
        return "passed"
    if outcome in FAILED_OUTCOMES:
        return "failed"
    return "skipped"


def load_trx_results(paths: Iterable[pathlib.Path]) -> dict[str, dict]:
    """合并若干 TRX：testName -> {outcome, durationSeconds, source}。"""
    results: dict[str, dict] = {}
    for path in paths:
        try:
            root = ET.parse(path).getroot()
        except ET.ParseError as exc:  # 容错：单个坏文件不该毁掉整份报告
            print(f"WARN: 无法解析 {path}: {exc}", file=sys.stderr)
            continue
        for element in root.iter():
            if not element.tag.endswith("UnitTestResult"):
                continue
            name = element.get("testName")
            if not name:
                continue
            outcome = normalize_outcome(element.get("outcome"))
            duration = parse_duration_seconds(element.get("duration"))
            entry = {"outcome": outcome, "durationSeconds": duration, "source": str(path)}
            existing = results.get(name)
            if existing is None or _SEVERITY[outcome] > _SEVERITY[existing["outcome"]]:
                results[name] = entry
    return results


def parse_duration_seconds(raw: str | None) -> float | None:
    if not raw:
        return None
    # TRX duration 形如 00:00:01.2345678（[d.]hh:mm:ss[.fffffff]）。
    try:
        parts = raw.split(":")
        if len(parts) != 3:
            return None
        hours = int(parts[0])
        minutes = int(parts[1])
        seconds = float(parts[2])
        return hours * 3600 + minutes * 60 + seconds
    except ValueError:
        return None


def compare(windows: dict[str, dict], linux: dict[str, dict]) -> dict:
    all_names = sorted(set(windows) | set(linux))
    report = {
        "summary": {
            "windows": summarize(windows),
            "linux": summarize(linux),
        },
        "oneSidedFailures": {
            "windowsOnlyFail": [],
            "linuxOnlyFail": [],
        },
        "bothFailed": [],
        "runSetDifferences": {
            "windowsOnlyRun": [],
            "linuxOnlyRun": [],
        },
        "skippedDifferences": [],
        "durationAnomalies": [],
    }
    for name in all_names:
        win = windows.get(name)
        lin = linux.get(name)
        if win is not None and lin is not None:
            if win["outcome"] == "failed" and lin["outcome"] == "passed":
                report["oneSidedFailures"]["windowsOnlyFail"].append(name)
            elif win["outcome"] == "passed" and lin["outcome"] == "failed":
                report["oneSidedFailures"]["linuxOnlyFail"].append(name)
            elif win["outcome"] == "failed" and lin["outcome"] == "failed":
                report["bothFailed"].append(name)
            if (win["outcome"] == "skipped") != (lin["outcome"] == "skipped"):
                report["skippedDifferences"].append(
                    {"test": name, "windows": win["outcome"], "linux": lin["outcome"]}
                )
            win_seconds = win["durationSeconds"]
            lin_seconds = lin["durationSeconds"]
            if win_seconds and lin_seconds and win_seconds > 0:
                ratio = lin_seconds / win_seconds
                if ratio >= 2.0 or ratio <= 0.5:
                    report["durationAnomalies"].append(
                        {
                            "test": name,
                            "windowsSeconds": round(win_seconds, 3),
                            "linuxSeconds": round(lin_seconds, 3),
                            "ratio": round(ratio, 2),
                        }
                    )
        elif win is not None:
            report["runSetDifferences"]["windowsOnlyRun"].append(name)
        else:
            report["runSetDifferences"]["linuxOnlyRun"].append(name)
    return report


def summarize(results: dict[str, dict]) -> dict:
    counts = {"total": len(results), "passed": 0, "failed": 0, "skipped": 0}
    for entry in results.values():
        counts[entry["outcome"]] += 1
    return counts


def render_markdown(report: dict, windows_label: str, linux_label: str) -> str:
    win = report["summary"]["windows"]
    lin = report["summary"]["linux"]
    lines = [
        f"# Windows × Linux 测试结果差异报告（{windows_label} vs {linux_label}）",
        "",
        "| 指标 | Windows | Linux |",
        "| --- | ---: | ---: |",
        f"| 用例总数 | {win['total']} | {lin['total']} |",
        f"| 通过 | {win['passed']} | {lin['passed']} |",
        f"| 失败 | {win['failed']} | {lin['failed']} |",
        f"| 跳过 | {win['skipped']} | {lin['skipped']} |",
        "",
    ]

    one_sided = report["oneSidedFailures"]
    lines.append("## 平台行为差异（一侧通过、另一侧失败）")
    lines.append("")
    if not one_sided["windowsOnlyFail"] and not one_sided["linuxOnlyFail"]:
        lines.append("无——两侧失败集合一致。")
        lines.append("")
    else:
        lines.append("| 用例 | Windows | Linux |")
        lines.append("| --- | --- | --- |")
        for name in one_sided["windowsOnlyFail"]:
            lines.append(f"| `{name}` | Failed | Passed |")
        for name in one_sided["linuxOnlyFail"]:
            lines.append(f"| `{name}` | Passed | Failed |")
        lines.append("")

    lines.append("## 双侧失败（共性问题，与平台无关）")
    lines.append("")
    if report["bothFailed"]:
        for name in report["bothFailed"]:
            lines.append(f"- `{name}`")
    else:
        lines.append("无。")
    lines.append("")

    run_set = report["runSetDifferences"]
    lines.append("## 仅单侧运行的用例")
    lines.append("")
    if not run_set["windowsOnlyRun"] and not run_set["linuxOnlyRun"]:
        lines.append("无——两侧用例集合一致。")
        lines.append("")
    else:
        for name in run_set["windowsOnlyRun"]:
            lines.append(f"- 仅 Windows：`{name}`")
        for name in run_set["linuxOnlyRun"]:
            lines.append(f"- 仅 Linux：`{name}`")
        lines.append("")

    lines.append("## 跳过差异")
    lines.append("")
    if report["skippedDifferences"]:
        for item in report["skippedDifferences"]:
            lines.append(f"- `{item['test']}`（Windows={item['windows']}，Linux={item['linux']}）")
    else:
        lines.append("无。")
    lines.append("")

    lines.append("## 耗时异常（同名用例一侧 ≥ 2 倍或 ≤ 0.5 倍）")
    lines.append("")
    if report["durationAnomalies"]:
        for item in report["durationAnomalies"]:
            lines.append(
                f"- `{item['test']}`（Windows {item['windowsSeconds']}s，"
                f"Linux {item['linuxSeconds']}s，比值 {item['ratio']}）"
            )
    else:
        lines.append("无。")
    lines.append("")
    return "\n".join(lines)


def collect_trx(paths: list[str]) -> list[pathlib.Path]:
    files: list[pathlib.Path] = []
    for raw in paths:
        path = pathlib.Path(raw)
        if path.is_dir():
            files.extend(sorted(path.rglob("*.trx")))
        elif path.is_file():
            files.append(path)
        else:
            print(f"WARN: 路径不存在，跳过: {path}", file=sys.stderr)
    return files


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Compare Windows and Linux dotnet test TRX results.")
    parser.add_argument("--windows", action="append", required=True, help="Windows TRX file or directory")
    parser.add_argument("--linux", action="append", required=True, help="Linux TRX file or directory")
    parser.add_argument("--output", type=pathlib.Path, help="Markdown report output path")
    parser.add_argument("--json", type=pathlib.Path, help="JSON report output path")
    parser.add_argument("--windows-label", default="windows-latest")
    parser.add_argument("--linux-label", default="ubuntu")
    parser.add_argument(
        "--fail-on-one-sided-failure",
        action="store_true",
        help="Exit 1 when one side failed a test the other side passed (default: report only)",
    )
    args = parser.parse_args(argv)

    windows = load_trx_results(collect_trx(args.windows))
    linux = load_trx_results(collect_trx(args.linux))
    if not windows and not linux:
        print("ERROR: 两侧都没有可解析的 TRX 结果。", file=sys.stderr)
        return 2

    report = compare(windows, linux)
    markdown = render_markdown(report, args.windows_label, args.linux_label)

    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(markdown, encoding="utf-8")
    if args.json:
        args.json.parent.mkdir(parents=True, exist_ok=True)
        args.json.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")

    print(markdown)

    one_sided = report["oneSidedFailures"]
    if args.fail_on_one_sided_failure and (one_sided["windowsOnlyFail"] or one_sided["linuxOnlyFail"]):
        print(
            f"DIFF GATE FAILED: windows-only {len(one_sided['windowsOnlyFail'])}, "
            f"linux-only {len(one_sided['linuxOnlyFail'])}",
            file=sys.stderr,
        )
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
