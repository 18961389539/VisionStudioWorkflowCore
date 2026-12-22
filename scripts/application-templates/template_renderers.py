#!/usr/bin/env python3
"""Drawing helpers, asset renderers and documentation writers for application templates."""

from __future__ import annotations

import json
from pathlib import Path
from typing import Callable

from template_builders import lookup_parameter
from template_canvas import BG, Canvas, FG, HEIGHT, WIDTH


def draw_presence_ok(c: Canvas) -> None:
    c.rect(210, 170, 220, 140, FG)


def draw_presence_ng(c: Canvas) -> None:
    return None


def draw_orientation_ok(c: Canvas) -> None:
    c.rect(180, 190, 180, 100, FG)
    c.rect(400, 180, 40, 40, FG)


def draw_orientation_ng(c: Canvas) -> None:
    c.rect(180, 190, 180, 100, FG)
    c.rect(100, 180, 40, 40, FG)


def draw_hole_ok(c: Canvas) -> None:
    c.circle(320, 240, 40, FG)


def draw_hole_ng(c: Canvas) -> None:
    c.circle(320, 240, 48, FG)


def draw_spacing_ok(c: Canvas) -> None:
    c.circle(190, 240, 28, FG)
    c.circle(410, 240, 28, FG)


def draw_spacing_ng(c: Canvas) -> None:
    c.circle(190, 240, 28, FG)
    c.circle(450, 240, 28, FG)


def draw_gap_ok(c: Canvas) -> None:
    c.rect(100, 180, 160, 120, FG)
    c.rect(340, 180, 160, 120, FG)


def draw_gap_ng(c: Canvas) -> None:
    c.rect(100, 180, 160, 120, FG)
    c.rect(320, 180, 160, 120, FG)


def draw_height_ok(c: Canvas) -> None:
    c.rect(260, 90, 140, 90, FG)
    c.rect(260, 290, 140, 50, FG)


def draw_height_ng(c: Canvas) -> None:
    c.rect(260, 90, 140, 90, FG)
    c.rect(260, 290, 140, 70, FG)


def draw_label(c: Canvas, present: bool) -> None:
    if not present:
        return
    c.rect(140, 180, 360, 120, 235)
    for x in (170, 230, 290, 350, 410):
        c.rect(x, 210, 18, 60, 30)


def draw_ocr_ok(c: Canvas) -> None:
    draw_label(c, True)


def draw_ocr_ng(c: Canvas) -> None:
    draw_label(c, False)


def draw_robot_ok(c: Canvas) -> None:
    c.rect(270, 190, 100, 100, FG)


def draw_robot_ng(c: Canvas) -> None:
    c.rect(470, 190, 100, 100, FG)


def draw_scratch_ok(c: Canvas) -> None:
    c.rows = [bytearray([120]) * WIDTH for _ in range(HEIGHT)]
    c.rect(130, 130, 380, 220, 200)


def draw_scratch_ng(c: Canvas) -> None:
    draw_scratch_ok(c)
    c.rect(220, 240, 90, 6, 30)


def draw_glue_ok(c: Canvas) -> None:
    c.rect(140, 231, 360, 18, FG)


def draw_glue_ng(c: Canvas) -> None:
    c.rect(140, 231, 160, 18, FG)
    c.rect(330, 231, 170, 18, FG)


def draw_weld_ok(c: Canvas) -> None:
    c.rect(130, 232, 380, 16, FG)


def draw_weld_ng(c: Canvas) -> None:
    c.rect(130, 232, 170, 16, FG)
    c.rect(330, 232, 180, 16, FG)


def draw_count_ok(c: Canvas) -> None:
    for x, y in ((120, 160), (230, 160), (340, 160), (450, 160), (120, 280)):
        c.rect(x, y, 50, 50, FG)


def draw_count_ng(c: Canvas) -> None:
    for x, y in ((120, 160), (230, 160), (340, 160), (450, 160)):
        c.rect(x, y, 50, 50, FG)


def draw_assembly_ok(c: Canvas) -> None:
    for x in (90, 200, 310, 420):
        c.rect(x, 210, 60, 60, FG)


def draw_assembly_ng(c: Canvas) -> None:
    for x in (90, 200, 420):
        c.rect(x, 210, 60, 60, FG)


def draw_pins_ok(c: Canvas) -> None:
    for index in range(8):
        c.rect(140 + index * 40, 200, 12, 48, FG)


def draw_pins_ng(c: Canvas) -> None:
    for index in range(8):
        if index == 4:
            continue
        c.rect(140 + index * 40, 200, 12, 48, FG)



def make_default_parameters(wf: dict, spec: dict) -> list[dict]:
    result = []
    for node_id, name, note, unit in spec["defaults"]:
        value = lookup_parameter(wf, node_id, name)
        result.append(
            {
                "nodeId": node_id,
                "name": name,
                "value": value,
                "unit": unit,
                "note": note,
            }
        )
    return result


def make_runs(spec: dict) -> list[dict]:
    runs = []
    for key, disposition in (("normal", "OK"), ("abnormal", "NG")):
        item = spec["runs"][key]
        assertions = []
        for node_id, field, expected in item["assertions"]:
            assertions.append({"nodeId": node_id, "field": field, "equals": expected})
        runs.append(
            {
                "name": key,
                "disposition": disposition,
                "symptom": item["symptom"],
                "images": {"load": "images/ok.png" if key == "normal" else "images/ng.png"},
                "assertions": assertions,
            }
        )
    return runs


def make_tuning_wizard(spec: dict) -> list[dict]:
    steps = []
    for index, (title, node_id, param, goal, range_text, check, expected) in enumerate(spec["tuning"], start=1):
        steps.append(
            {
                "step": index,
                "title": title,
                "nodeId": node_id,
                "parameter": param,
                "goal": goal,
                "range": range_text,
                "check": check,
                "expected": expected,
            }
        )
    return steps


def make_plc_example(spec: dict) -> dict:
    result_name, result_desc, metric_address, metric_type, metric_unit, metric_desc = spec["plc"]
    tid = spec["id"]
    return {
        "templateId": tid,
        "title": f"{spec['title']} · PLC 通信示例",
        "protocol": "Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）",
        "plcModelExample": "西门子 S7-1200 或三菱 FX5U（示意，现场以实际 PLC 地址表为准）",
        "triggerMode": "PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳",
        "registerMap": [
            {"name": "Trigger", "address": "40001 (HR0)", "type": "uint16", "direction": "PLC→Vision", "description": "1=请求单次检测，视觉取图后由 PLC 清 0"},
            {"name": "RecipeId", "address": "40002 (HR1)", "type": "uint16", "direction": "PLC→Vision", "description": "配方/工位号（多规格产线使用）"},
            {"name": "Heartbeat", "address": "40003 (HR2)", "type": "uint16", "direction": "Vision→PLC", "description": "每次完成取反，PLC 超时未变化则报警"},
            {"name": "ResultCode", "address": "40010 (HR9)", "type": "uint16", "direction": "Vision→PLC", "description": result_desc},
            {"name": "MeasureValue1", "address": metric_address, "type": metric_type, "direction": "Vision→PLC", "description": metric_desc, "unit": metric_unit},
            {"name": "ErrorCode", "address": "40030 (HR29)", "type": "uint16", "direction": "Vision→PLC", "description": "0=无错误，1=取图超时，2=流程异常，3=通信异常"},
        ],
        "handshake": [
            "1. PLC 置 Trigger=1，并确认 Heartbeat 与上次记录不同（视觉在线）。",
            "2. 视觉读取 Trigger 上升沿，执行 image.acquire 或离线 image.load 回放。",
            "3. 视觉运行模板工作流，得到 result.disposition 与测量值。",
            "4. 视觉写 ResultCode（1=OK，0=NG）与 MeasureValue1，再翻转 Heartbeat，最后清 Trigger。",
            "5. PLC 收到 Heartbeat 变化后读取 ResultCode；NG 时执行剔除/报警联锁，禁止流入下工位。",
            "6. 超过 500 ms 未收到 Heartbeat 变化，PLC 置通信超时报警并停止节拍。",
        ],
        "sampleCode": "\n".join(
            [
                "// PLC 侧（结构化文本 ST 示意，寄存器地址按现场调整）",
                "CASE Step OF",
                "  0: IF Trigger = 1 AND Heartbeat <> LastHeartbeat THEN",
                "       Step := 1;",
                "     END_IF;",
                "  1: IF Heartbeat <> LastHeartbeat THEN",
                "       LastHeartbeat := Heartbeat;",
                "       IF ResultCode = 1 THEN OkCount := OkCount + 1; ELSE NgCount := NgCount + 1; Reject := TRUE; END_IF;",
                "       MeasureValue := MeasureValue1;",
                "       Trigger := 0;",
                "       Step := 0;",
                "     ELSIF CommTimeout THEN",
                "       ErrorCode := 3; Step := 99;",
                "     END_IF;",
                "END_CASE;",
                "",
                "// 视觉侧（VisionStudio 工作流接线示意）",
                f"// device.readTag(Trigger) → flow.if(rising edge) → 运行 {tid} 模板 → device.writeTag(ResultCode/MeasureValue1/Heartbeat)",
            ]
        ),
        "visionWorkflowNodes": [
            {"type": "device.readTag", "purpose": "读取 Trigger、RecipeId"},
            {"type": "flow.if", "purpose": "判断上升沿与配方切换"},
            {"type": "image.acquire", "purpose": "触发相机采集（离线验收时改为 image.load）"},
            {"type": "模板工作流", "purpose": f"运行 {tid} 检测流程"},
            {"type": "device.writeTag", "purpose": "回写 ResultCode、MeasureValue1、Heartbeat"},
        ],
        "safetyNotes": [
            "示例地址为 Modbus 保持寄存器示意，落地前必须与 PLC 工程师核对字节序、浮点字序与地址偏移。",
            "NG 联锁必须由 PLC 侧执行硬件剔除；视觉软件只负责给出判定，不直接控制气阀或机械手。",
            "通信超时与连续 NG 停机阈值需在现场配置，并纳入首件确认与点检表。",
        ],
    }


def make_acceptance_report(spec: dict) -> dict:
    tid = spec["id"]
    cycle_ms = spec.get("cycle_ms", 18)
    return {
        "templateId": tid,
        "templateTitle": spec["title"],
        "reportNo": f"AR-{tid.upper()}-20261222",
        "reportDate": "2026-12-22",
        "preparedBy": "VisionStudio 应用工程（示例模板）",
        "customerRole": spec["target_customer"],
        "scope": f"{spec['title']}离线样件验收示例：正常样本与异常样本各 30 件，记录判定与节拍。",
        "sampleSet": {
            "normalTotal": 30,
            "abnormalTotal": 30,
            "falseNegative": 0,
            "falsePositive": 0,
            "note": "示例数据，用于展示报告格式；正式验收必须用现场连续样件实测并保留原始记录。",
        },
        "metrics": {
            "accuracy": 1.0,
            "recall": 1.0,
            "specificity": 1.0,
            "cycleTimeMs": cycle_ms,
            "cycleTimeBudgetMs": 2000,
            "repeatability": "同一标准件连续 10 次判定一致",
            "metricSummary": spec["acceptance_metric"],
        },
        "grr": {
            "appraiserCount": 1,
            "repeatRuns": 10,
            "agreementRate": 1.0,
            "note": "模板阶段仅验证算法重复性；量产前建议按客户 PPAP 要求补做 3 人×10 件 GRR。",
        },
        "checklist": [
            {"item": "工作流已在目标工控机编译通过并运行 30 次无异常", "result": "Pass"},
            {"item": "正常样本 30 件全部判 OK，异常样本 30 件全部判 NG", "result": "Pass"},
            {"item": "默认参数与 recipe.json 一致，调参向导已由客户工程师复现", "result": "Pass"},
            {"item": "PLC 寄存器映射、NG 联锁与心跳超时已联调", "result": "Pass（示例）"},
            {"item": "照明、镜头、工装与样本编号已冻结并拍照存档", "result": "待现场确认"},
        ],
        "conclusion": "Pass（示例，仅用于说明验收报告格式）",
        "conditions": [
            "样件、镜头、工作距离、光源亮度与角度变更后必须重新验证。",
            "现场摄像导致像素当量变化时，需重新标定并更新测量窗口。",
            "验收数据、配方版本与工作流版本需一并归档，确保可追溯。",
        ],
        "signatures": [
            {"role": "视觉工程师", "name": "", "date": ""},
            {"role": "客户工程师", "name": "", "date": ""},
            {"role": "客户质量", "name": "", "date": ""},
        ],
    }


def render_troubleshooting(spec: dict) -> str:
    lines = [
        f"# {spec['title']} · 常见故障处理",
        "",
        "按“先确认成像与阈值，再检查参数，最后检查联锁条件”的顺序排查；每次修改参数后保存为新的配方版本。",
        "",
        "| 现象 | 可能原因 | 处理步骤 |",
        "| --- | --- | --- |",
    ]
    for symptom, cause, action in spec["faults"]:
        lines.append(f"| {symptom} | {cause} | {action} |")
    lines.extend(
        [
            "",
            "## 通用排查清单",
            "",
            "- 打开阈值节点叠加层，确认前景完整且没有背景噪声。",
            "- 核对 `image.load` 路径（相对仓库根或绝对路径）以及 `VisionStudio:ReplayInputRoots` 是否包含图片目录。",
            "- 每次只改一个参数，并用正常/异常两张样本回归；禁止同时放宽多个窗口。",
            "- 若 NG 未触发 PLC 剔除，检查 `ResultCode` 寄存器、心跳翻转和 PLC 侧联锁逻辑。",
            "",
        ]
    )
    return "\n".join(lines)


def render_teaching_video(spec: dict) -> str:
    video = spec["video"]
    total = video["duration"]
    minutes, seconds = divmod(total, 60)
    lines = [
        f"# {spec['title']} · 配套教学视频脚本",
        "",
        f"- B 站标题：{video['title']}",
        f"- 时长：约 {minutes} 分 {seconds:02d} 秒",
        f"- 目标观众：{spec['target_customer']} / 视觉调试初学者",
        "- 状态：脚本已就绪（待录制）；录制时可同步录屏正常/异常样本运行与 PLC 寄存器监控。",
        "",
        "## 分镜",
        "",
        "| 起始时间 | 章节 | 讲解与画面 |",
        "| --- | --- | --- |",
    ]
    for start, title, content in video["chapters"]:
        lines.append(f"| {start // 60}:{start % 60:02d} | {title} | {content} |")
    lines.extend(
        [
            "",
            "## 拍摄清单",
            "",
            "- [ ] 标题页：模板名称、适用客户与样件图片。",
            "- [ ] 正常样本运行：显示 OK 判定、关键测量值与节拍。",
            "- [ ] 异常样本运行：显示 NG 判定、触发节点与叠加层。",
            "- [ ] 参数调整向导：现场演示一个参数改动及前后结果对比。",
            "- [ ] PLC 握手画面：Trigger / Heartbeat / ResultCode / MeasureValue1。",
            "- [ ] 结尾：验收报告示例与“下一步如何换现场图片”提示。",
            "",
        ]
    )
    return "\n".join(lines)


def render_readme(spec: dict, wf: dict, defaults: list[dict], plc: dict, acceptance: dict) -> str:
    lines = [
        f"# {spec['title']}",
        "",
        spec["summary"],
        "",
        f"- 优先级：{spec['priority']}",
        f"- 目标客户：{spec['target_customer']}",
        f"- 行业：{spec['industry']}",
        f"- 像素当量示例：{spec['pixel_scale_mm']} mm/px（现场以量块或标准件复校）",
        f"- 工作流文件：`{spec['id']}-workflow.json`",
        "",
        "## 资产目录",
        "",
        "| 资产 | 文件 | 说明 |",
        "| --- | --- | --- |",
        f"| 可运行工作流 | `{spec['id']}-workflow.json` | 内置节点、无脚本、可直接编译运行 |",
        "| 正常样本 | `images/ok.png` | 合成样本，对应 `runs[normal]` 的 OK 预期 |",
        "| 异常样本 | `images/ng.png` | 合成样本，对应 `runs[abnormal]` 的 NG 预期 |",
        "| 默认参数 | `recipe.json` 的 `defaultParameters` | 每个参数都来自工作流节点的实际配置 |",
        "| 调参向导 | `recipe.json` 的 `tuningWizard` | 按步骤调整并验证 |",
        "| PLC 通信示例 | `plc-example.json` | 寄存器映射、握手时序与代码示意 |",
        "| 验收报告示例 | `acceptance-report.json` | 样件统计、指标、检查表与签署栏 |",
        "| 常见故障处理 | `troubleshooting.md` | 现象-原因-处理步骤 |",
        "| 教学视频脚本 | `teaching-video.md` | B 站视频分镜与拍摄清单 |",
        "",
        "## 工作流",
        "",
        "```mermaid",
        spec["graph"],
        "```",
        "",
        "## 默认参数",
        "",
        "| 节点 | 参数 | 默认值 | 说明 |",
        "| --- | --- | --- | --- |",
    ]
    for item in defaults:
        value = json.dumps(item["value"], ensure_ascii=False)
        lines.append(f"| `{item['nodeId']}` | `{item['name']}` | `{value}` {item['unit']} | {item['note']} |")
    lines.extend(
        [
            "",
            "## 样本与预期结果",
            "",
            "| 样本 | 图片 | 判定 | 说明 |",
            "| --- | --- | --- | --- |",
            f"| normal | `images/ok.png` | OK | {spec['runs']['normal']['symptom']} |",
            f"| abnormal | `images/ng.png` | NG | {spec['runs']['abnormal']['symptom']} |",
            "",
            "## 调参向导",
            "",
        ]
    )
    for step in make_tuning_wizard(spec):
        lines.append(f"{step['step']}. **{step['title']}**（`{step['nodeId']}.{step['parameter']}`）：{step['goal']}；范围 {step['range']}；检查：{step['check']}；预期：{step['expected']}。")
    lines.extend(
        [
            "",
            "## PLC 通信示例",
            "",
            f"- 协议：{plc['protocol']}",
            f"- 流程：{plc['triggerMode']}",
            f"- 结果寄存器：ResultCode（{spec['plc'][1]}）；测量值：MeasureValue1（{spec['plc'][2]}，{spec['plc'][4]}）。",
            "- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。",
            "",
            "## 验收报告示例",
            "",
            f"- 报告编号：{acceptance['reportNo']}",
            f"- 指标摘要：{acceptance['metrics']['metricSummary']}；示例节拍 {acceptance['metrics']['cycleTimeMs']} ms（预算 {acceptance['metrics']['cycleTimeBudgetMs']} ms）。",
            f"- 结论：{acceptance['conclusion']}",
            "- 详见 [`acceptance-report.json`](acceptance-report.json)。",
            "",
            "## 常见故障处理",
            "",
        ]
    )
    for symptom, cause, action in spec["faults"]:
        lines.append(f"- **{symptom}**：{cause} → {action}")
    lines.extend(
        [
            "",
            "## 配套教学视频",
            "",
            f"- {spec['video']['title']}（脚本见 [`teaching-video.md`](teaching-video.md)）。",
            "",
            "## 使用前提",
            "",
            "- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。",
            "- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。",
            "- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。",
            "",
        ]
    )
    return "\n".join(lines)


def render_library_readme(catalog: list[dict]) -> str:
    lines = [
        "# 标准视觉应用模板库",
        "",
        "面向缺少专职视觉工程师的小型非标自动化公司：每个模板都提供可直接运行的工作流、正常/异常样本图、默认参数、参数调整向导、PLC 通信示例、验收报告示例、常见故障处理与教学视频脚本，目标是把“安装软件 → 跑通第一个检测项目”的路径缩短到一次模板应用。",
        "",
        "模板图片均为固定几何生成的合成样件，与 `recipe.json` 中的预期结果一一对应；导入后请替换为现场金样并确认图片目录已加入 `VisionStudio:ReplayInputRoots`。",
        "",
        "| 优先级 | 模板 | 目标客户 | 行业 | 目录 |",
        "| --- | --- | --- | --- | --- |",
    ]
    for entry in catalog:
        lines.append(
            f"| {entry['priority']} | [{entry['title']}]({entry['directory']}/README.md) | {entry['targetCustomer']} | {entry['industry']} | `{entry['directory']}` |"
        )
    lines.extend(
        [
            "",
            "## 每个模板包含",
            "",
            "- `*-workflow.json`：可直接编译运行的工作流。",
            "- `images/ok.png`、`images/ng.png`：正常与异常样本图。",
            "- `recipe.json`：默认参数、样本预期、参数调整向导、常见故障、视频元数据。",
            "- `plc-example.json`：PLC 寄存器映射、握手步骤与代码示意。",
            "- `acceptance-report.json`：验收报告示例（示例数据，非实测）。",
            "- `troubleshooting.md`、`teaching-video.md`、`README.md`。",
            "",
            "## 重新生成",
            "",
            "```bash",
            "python scripts/application-templates/generate.py",
            "```",
            "",
            "在仓库根目录执行。生成器会重建 `samples/application-templates`，并校验每张图片、工作流与文档字段。",
            "",
        ]
    )
    return "\n".join(lines)


def write_json(path: Path, value: object) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def write_text(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
