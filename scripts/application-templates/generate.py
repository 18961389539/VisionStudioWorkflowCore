#!/usr/bin/env python3
"""Generate the standard application template library under samples/application-templates.

Usage (from repository root):
    python scripts/application-templates/generate.py
"""

from __future__ import annotations

import shutil
from pathlib import Path

from template_canvas import _render_png
from template_renderers import (
    make_acceptance_report,
    make_default_parameters,
    make_plc_example,
    make_runs,
    make_tuning_wizard,
    render_library_readme,
    render_readme,
    render_teaching_video,
    render_troubleshooting,
    write_json,
    write_text,
)
from template_specs import SPECS

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "samples" / "application-templates"
COMMERCIAL = ROOT / "samples" / "commercial"


def generate() -> None:
    if OUT.exists():
        shutil.rmtree(OUT)
    OUT.mkdir(parents=True)
    catalog = []
    for spec in SPECS:
        tid = spec["id"]
        directory = OUT / tid
        images = directory / "images"
        images.mkdir(parents=True, exist_ok=True)
        if "copy" in spec:
            ok_source, ng_source = spec["copy"]
            shutil.copyfile(COMMERCIAL / "traceability" / "images" / ok_source, images / "ok.png")
            shutil.copyfile(COMMERCIAL / "traceability" / "images" / ng_source, images / "ng.png")
        else:
            ok_writer, ng_writer = spec["png"]
            (images / "ok.png").write_bytes(_render_png(ok_writer))
            (images / "ng.png").write_bytes(_render_png(ng_writer))

        wf = spec["build"](tid)
        defaults = make_default_parameters(wf, spec)
        plc = make_plc_example(spec)
        acceptance = make_acceptance_report(spec)
        recipe = {
            "id": tid,
            "title": spec["title"],
            "priority": spec["priority"],
            "targetCustomer": spec["target_customer"],
            "industry": spec["industry"],
            "summary": spec["summary"],
            "workflow": f"{tid}-workflow.json",
            "pixelScaleMm": spec["pixel_scale_mm"],
            "sampleImages": {"normal": "images/ok.png", "abnormal": "images/ng.png"},
            "defaultParameters": defaults,
            "runs": make_runs(spec),
            "tuningWizard": make_tuning_wizard(spec),
            "commonFaults": [
                {"symptom": symptom, "cause": cause, "action": action}
                for symptom, cause, action in spec["faults"]
            ],
            "plcExample": "plc-example.json",
            "acceptanceReport": "acceptance-report.json",
            "troubleshooting": "troubleshooting.md",
            "teachingVideo": "teaching-video.md",
            "readme": "README.md",
            "teachingVideoMeta": {
                "title": spec["video"]["title"],
                "bilibiliTitle": spec["video"]["title"],
                "status": "脚本已就绪（待录制）",
                "durationSeconds": spec["video"]["duration"],
                "audience": spec["target_customer"],
                "chapters": [
                    {"startSeconds": start, "title": title, "content": content}
                    for start, title, content in spec["video"]["chapters"]
                ],
            },
            "graph": spec["graph"],
        }
        write_json(directory / f"{tid}-workflow.json", wf)
        write_json(directory / "recipe.json", recipe)
        write_json(directory / "plc-example.json", plc)
        write_json(directory / "acceptance-report.json", acceptance)
        write_text(directory / "troubleshooting.md", render_troubleshooting(spec))
        write_text(directory / "teaching-video.md", render_teaching_video(spec))
        write_text(directory / "README.md", render_readme(spec, wf, defaults, plc, acceptance))
        catalog.append(
            {
                "id": tid,
                "title": spec["title"],
                "priority": spec["priority"],
                "targetCustomer": spec["target_customer"],
                "industry": spec["industry"],
                "summary": spec["summary"],
                "directory": tid,
                "workflow": f"{tid}/{tid}-workflow.json",
                "recipe": f"{tid}/recipe.json",
                "plcExample": f"{tid}/plc-example.json",
                "acceptanceReport": f"{tid}/acceptance-report.json",
                "troubleshooting": f"{tid}/troubleshooting.md",
                "teachingVideo": f"{tid}/teaching-video.md",
                "readme": f"{tid}/README.md",
                "images": {"normal": f"{tid}/images/ok.png", "abnormal": f"{tid}/images/ng.png"},
            }
        )
        print(f"generated {tid}")
    write_json(OUT / "catalog.json", {"version": 1, "templates": catalog})
    write_text(OUT / "README.md", render_library_readme(catalog))
    print(f"application templates ready: {len(catalog)}")


if __name__ == "__main__":
    generate()
