#!/usr/bin/env python3
"""Workflow builders for the standard application template library."""

from __future__ import annotations

from typing import Iterable


def node(node_id: str, node_type: str, name: str, x: int, y: int, parameters: dict | None = None) -> dict:
    return {
        "id": node_id,
        "type": node_type,
        "name": name,
        "position": {"x": x, "y": y},
        "parameters": parameters or {},
    }


def edge(edge_id: str, source: str, source_port: str, target: str, target_port: str, kind: str) -> dict:
    return {
        "id": edge_id,
        "sourceNodeId": source,
        "sourcePort": source_port,
        "targetNodeId": target,
        "targetPort": target_port,
        "kind": kind,
    }


def control_edges(ids: Iterable[str]) -> list[dict]:
    chain = list(ids)
    return [edge(f"c{i + 1}", chain[i], "next", chain[i + 1], "exec", "control") for i in range(len(chain) - 1)]


def data_edges(pairs: Iterable[tuple[str, str, str, str]]) -> list[dict]:
    return [edge(f"d{i + 1}", a, ap, b, bp, "data") for i, (a, ap, b, bp) in enumerate(pairs)]


def load_node(tid: str, name: str = "读入样本图") -> dict:
    return node(
        "load",
        "image.load",
        name,
        40,
        180,
        {"path": f"samples/application-templates/{tid}/images/ok.png", "pathMode": "file", "colorMode": "gray"},
    )


RANGE_PARAMS = {"okLabel": "OK", "ngLabel": "NG"}


def blob_pipeline(
    tid: str,
    threshold: dict,
    blobs: dict,
    ranges: list[tuple[str, str, str, int, float, float]],
    load_name: str = "读入样本图",
) -> tuple[list[dict], list[dict]]:
    """Build load -> threshold -> blobs -> range checks -> judge(s) -> result."""
    nodes = [
        load_node(tid, load_name),
        node("threshold", "image.threshold", "阈值分割", 310, 180, {"mode": "manual", **threshold}),
        node("blobs", "measure.blobs", "斑点测量", 580, 180, {"mode": "all", "threshold": 0, "maxCount": 32, **blobs}),
    ]
    control_ids = ["load", "threshold", "blobs"]
    data_pairs: list[tuple[str, str, str, str]] = [
        ("load", "image", "threshold", "image"),
        ("threshold", "image", "blobs", "image"),
    ]
    x = 850
    for rid, title, field, _placeholder, minimum, maximum in ranges:
        nodes.append(node(rid, "value.range", title, x, 180, {"min": minimum, "max": maximum}))
        control_ids.append(rid)
        data_pairs.append(("blobs", field, rid, "value"))
        x += 270

    if len(ranges) == 1:
        nodes.append(node("result", "flow.result", "放行判定", x, 180, RANGE_PARAMS))
        control_ids.append("result")
        data_pairs.append((ranges[0][0], "pass", "result", "pass"))
    elif len(ranges) == 2:
        nodes.append(node("judge", "logic.boolean", "合并判定", x, 180, {"op": "and"}))
        control_ids.append("judge")
        data_pairs.extend([(ranges[0][0], "pass", "judge", "a"), (ranges[1][0], "pass", "judge", "b")])
        x += 270
        nodes.append(node("result", "flow.result", "放行判定", x, 180, RANGE_PARAMS))
        control_ids.append("result")
        data_pairs.append(("judge", "result", "result", "pass"))
    elif len(ranges) == 3:
        nodes.append(node("judge-1", "logic.boolean", "合并判定", x, 180, {"op": "and"}))
        control_ids.append("judge-1")
        data_pairs.extend([(ranges[0][0], "pass", "judge-1", "a"), (ranges[1][0], "pass", "judge-1", "b")])
        x += 270
        nodes.append(node("judge", "logic.boolean", "合并判定", x, 180, {"op": "and"}))
        control_ids.append("judge")
        data_pairs.extend([("judge-1", "result", "judge", "a"), (ranges[2][0], "pass", "judge", "b")])
        x += 270
        nodes.append(node("result", "flow.result", "放行判定", x, 180, RANGE_PARAMS))
        control_ids.append("result")
        data_pairs.append(("judge", "result", "result", "pass"))
    else:
        raise ValueError("blob_pipeline supports one to three range checks")

    return nodes, control_edges(control_ids) + data_edges(data_pairs)


def workflow(tid: str, title: str, nodes: list[dict], edges: list[dict]) -> dict:
    return {"id": tid, "name": title, "nodes": nodes, "edges": edges}


def lookup_parameter(wf: dict, node_id: str, name: str):
    target = next(item for item in wf["nodes"] if item["id"] == node_id)
    parameters = target["parameters"]
    if name not in parameters:
        raise KeyError(f"{wf['id']}: node {node_id} has no parameter {name}")
    return parameters[name]


# ---------------------------------------------------------------------------
# Workflow builders
# ---------------------------------------------------------------------------


def build_presence(tid: str) -> dict:
    nodes, edges = blob_pipeline(
        tid,
        {"threshold": 80},
        {"minArea": 1000},
        [("range-count", "零件数量", "count", 0, 1, 1)],
    )
    return workflow(tid, "有无检测", nodes, edges)


def build_orientation(tid: str) -> dict:
    nodes = [
        load_node(tid),
        node("threshold", "image.threshold", "阈值分割", 310, 180, {"mode": "manual", "threshold": 80}),
        node("body-blobs", "measure.blobs", "本体斑点", 580, 90, {"mode": "all", "threshold": 0, "maxCount": 8, "minArea": 5000}),
        node(
            "key-blobs",
            "measure.blobs",
            "右侧方向标记",
            580,
            280,
            {
                "mode": "all",
                "threshold": 0,
                "maxCount": 4,
                "minArea": 800,
                "roi": {"type": "Rectangle", "x": 380, "y": 160, "width": 100, "height": 100},
            },
        ),
        node("range-body", "value.range", "本体存在", 850, 90, {"min": 1, "max": 1}),
        node("range-key", "value.range", "方向标记在右侧", 850, 280, {"min": 1, "max": 1}),
        node("judge", "logic.boolean", "合并判定", 1120, 180, {"op": "and"}),
        node("result", "flow.result", "放行判定", 1390, 180, RANGE_PARAMS),
    ]
    edges = control_edges(["load", "threshold", "body-blobs", "key-blobs", "range-body", "range-key", "judge", "result"]) + data_edges(
        [
            ("load", "image", "threshold", "image"),
            ("threshold", "image", "body-blobs", "image"),
            ("threshold", "image", "key-blobs", "image"),
            ("body-blobs", "count", "range-body", "value"),
            ("key-blobs", "count", "range-key", "value"),
            ("range-body", "pass", "judge", "a"),
            ("range-key", "pass", "judge", "b"),
            ("judge", "result", "result", "pass"),
        ]
    )
    return workflow(tid, "正反检测", nodes, edges)


def build_hole_diameter(tid: str) -> dict:
    nodes, edges = blob_pipeline(
        tid,
        {"threshold": 80},
        {"mode": "largest", "maxCount": 1, "minArea": 1000},
        [
            ("range-width", "直径宽度", "width", 1, 75, 87),
            ("range-height", "直径高度", "height", 1, 75, 87),
        ],
    )
    return workflow(tid, "孔径测量", nodes, edges)


def build_hole_spacing(tid: str) -> dict:
    nodes = [
        load_node(tid),
        node("threshold", "image.threshold", "阈值分割", 310, 180, {"mode": "manual", "threshold": 80}),
        node(
            "left-blobs",
            "measure.blobs",
            "左孔中心",
            580,
            90,
            {
                "mode": "largest",
                "threshold": 0,
                "maxCount": 1,
                "minArea": 500,
                "roi": {"type": "Rectangle", "x": 120, "y": 170, "width": 140, "height": 140},
            },
        ),
        node(
            "right-blobs",
            "measure.blobs",
            "右孔中心",
            580,
            280,
            {
                "mode": "largest",
                "threshold": 0,
                "maxCount": 1,
                "minArea": 500,
                "roi": {"type": "Rectangle", "x": 340, "y": 170, "width": 160, "height": 140},
            },
        ),
        node("distance", "value.arithmetic", "孔距 = 右X - 左X", 850, 180, {"op": "subtract"}),
        node("range-distance", "value.range", "孔距窗口", 1120, 180, {"min": 205, "max": 235}),
        node("result", "flow.result", "放行判定", 1390, 180, RANGE_PARAMS),
    ]
    edges = control_edges(["load", "threshold", "left-blobs", "right-blobs", "distance", "range-distance", "result"]) + data_edges(
        [
            ("load", "image", "threshold", "image"),
            ("threshold", "image", "left-blobs", "image"),
            ("threshold", "image", "right-blobs", "image"),
            ("right-blobs", "x", "distance", "a"),
            ("left-blobs", "x", "distance", "b"),
            ("distance", "result", "range-distance", "value"),
            ("range-distance", "pass", "result", "pass"),
        ]
    )
    return workflow(tid, "孔距测量", nodes, edges)


def build_gap_measurement(tid: str) -> dict:
    nodes = [
        load_node(tid),
        node(
            "gap",
            "measure.caliperWidth",
            "卡尺测间隙",
            310,
            180,
            {
                "startX": 50,
                "startY": 240,
                "endX": 590,
                "endY": 240,
                "sampleWidth": 7,
                "edgeThreshold": 12,
                "polarity": "dark",
                "direction": "closestwidth",
                "nominalWidth": 80,
                "minWidth": 30,
                "maxWidth": 140,
            },
        ),
        node("range-gap", "value.range", "间隙窗口", 580, 180, {"min": 73, "max": 87}),
        node("result", "flow.result", "放行判定", 850, 180, RANGE_PARAMS),
    ]
    edges = control_edges(["load", "gap", "range-gap", "result"]) + data_edges(
        [
            ("load", "image", "gap", "image"),
            ("gap", "width", "range-gap", "value"),
            ("range-gap", "pass", "result", "pass"),
        ]
    )
    return workflow(tid, "间隙测量", nodes, edges)


def build_height_difference(tid: str) -> dict:
    nodes = [
        load_node(tid),
        node("threshold", "image.threshold", "阈值分割", 310, 180, {"mode": "manual", "threshold": 80}),
        node(
            "top-blobs",
            "measure.blobs",
            "上表面高度",
            580,
            90,
            {
                "mode": "largest",
                "threshold": 0,
                "maxCount": 1,
                "minArea": 500,
                "roi": {"type": "Rectangle", "x": 240, "y": 70, "width": 180, "height": 130},
            },
        ),
        node(
            "bottom-blobs",
            "measure.blobs",
            "下表面高度",
            580,
            280,
            {
                "mode": "largest",
                "threshold": 0,
                "maxCount": 1,
                "minArea": 500,
                "roi": {"type": "Rectangle", "x": 240, "y": 270, "width": 180, "height": 120},
            },
        ),
        node("height-diff", "value.arithmetic", "高度差 = 上 - 下", 850, 180, {"op": "subtract"}),
        node("range-height", "value.range", "高度差窗口", 1120, 180, {"min": 35, "max": 45}),
        node("result", "flow.result", "放行判定", 1390, 180, RANGE_PARAMS),
    ]
    edges = control_edges(["load", "threshold", "top-blobs", "bottom-blobs", "height-diff", "range-height", "result"]) + data_edges(
        [
            ("load", "image", "threshold", "image"),
            ("threshold", "image", "top-blobs", "image"),
            ("threshold", "image", "bottom-blobs", "image"),
            ("top-blobs", "height", "height-diff", "a"),
            ("bottom-blobs", "height", "height-diff", "b"),
            ("height-diff", "result", "range-height", "value"),
            ("range-height", "pass", "result", "pass"),
        ]
    )
    return workflow(tid, "高度差测量", nodes, edges)


def build_ocr_text(tid: str) -> dict:
    nodes = [
        load_node(tid, "读入标签图"),
        node("threshold", "image.threshold", "分割标签块", 310, 180, {"mode": "manual", "threshold": 100}),
        node("blobs", "measure.blobs", "标签块计数", 580, 180, {"mode": "all", "threshold": 0, "maxCount": 8, "minArea": 5000}),
        node("range-count", "value.range", "标签存在", 850, 180, {"min": 1, "max": 1}),
        node("guard", "flow.try", "OCR 失败可降级", 1120, 180, {"maxRetries": 0, "retryDelayMs": 0, "failurePolicy": "route"}),
        node("ocr", "recognition.ocr", "OCR 识别字符", 1120, 380, {"dataPath": "", "language": "eng", "psm": "singleline", "minConfidence": 0}),
        node("log-ok", "flow.log", "记录 OCR 文本", 1390, 80, {"level": "info", "message": "OCR text captured"}),
        node("log-err", "flow.log", "记录 OCR 未就绪", 1390, 300, {"level": "warning", "message": "OCR skipped"}),
        node("merge", "flow.merge", "汇合", 1660, 180, {}),
        node("result", "flow.result", "放行判定", 1930, 180, RANGE_PARAMS),
    ]
    edges = control_edges(["load", "threshold", "blobs", "range-count", "guard"]) + [
        edge("c-body", "guard", "body", "ocr", "exec", "control"),
        edge("c-ocr-merge", "ocr", "next", "merge", "case1", "control"),
        edge("c-ok", "guard", "success", "log-ok", "exec", "control"),
        edge("c-ok-merge", "log-ok", "next", "merge", "case2", "control"),
        edge("c-err-log", "guard", "error", "log-err", "exec", "control"),
        edge("c-err-merge", "log-err", "next", "merge", "default", "control"),
        edge("c-merge-result", "merge", "next", "result", "exec", "control"),
    ] + data_edges(
        [
            ("load", "image", "threshold", "image"),
            ("threshold", "image", "blobs", "image"),
            ("blobs", "count", "range-count", "value"),
            ("range-count", "pass", "result", "pass"),
            ("load", "image", "ocr", "image"),
            ("ocr", "text", "log-ok", "message"),
            ("guard", "errorMessage", "log-err", "message"),
        ]
    )
    return workflow(tid, "OCR字符识别", nodes, edges)


def build_barcode_poka_yoke(tid: str) -> dict:
    nodes = [
        load_node(tid, "读入标签图"),
        node(
            "barcode",
            "recognition.barcode",
            "解码一维码",
            310,
            180,
            {
                "mode": "1d",
                "engine": "auto",
                "tryHarder": False,
                "multiple": False,
                "preprocess": "none",
                "tryInverted": True,
                "tileSearch": "off",
            },
        ),
        node(
            "validate",
            "text.validate",
            "批号必须一致",
            580,
            180,
            {"mode": "equals", "expected": "VS-LOT-20261218", "trim": True, "allowEmpty": False, "text": ""},
        ),
        node("result", "flow.result", "放行判定", 850, 180, RANGE_PARAMS),
    ]
    edges = control_edges(["load", "barcode", "validate", "result"]) + data_edges(
        [
            ("load", "image", "barcode", "image"),
            ("barcode", "text", "validate", "text"),
            ("validate", "pass", "result", "pass"),
        ]
    )
    return workflow(tid, "条码防错", nodes, edges)


def build_robot_guidance(tid: str) -> dict:
    nodes, edges = blob_pipeline(
        tid,
        {"threshold": 80},
        {"mode": "largest", "maxCount": 1, "minArea": 2000},
        [
            ("range-count", "目标数量", "count", 0, 1, 1),
            ("range-x", "目标中心 X", "x", 1, 280, 360),
            ("range-y", "目标中心 Y", "y", 1, 200, 280),
        ],
    )
    return workflow(tid, "机器人视觉引导", nodes, edges)


def build_surface_scratch(tid: str) -> dict:
    nodes = [
        load_node(tid),
        node("plate-threshold", "image.threshold", "分割板材", 310, 180, {"mode": "manual", "threshold": 150}),
        node("plate-blobs", "measure.blobs", "板材斑点", 580, 180, {"mode": "all", "threshold": 0, "maxCount": 8, "minArea": 1000}),
        node("range-plate", "value.range", "板材存在", 850, 180, {"min": 1, "max": 1}),
        node("defect-threshold", "image.threshold", "暗划痕反相分割", 1120, 180, {"mode": "manual", "threshold": 90, "invert": True}),
        node("defect-blobs", "measure.blobs", "划痕斑点", 1390, 180, {"mode": "all", "threshold": 0, "maxCount": 16, "minArea": 20}),
        node("range-defect", "value.range", "无划痕", 1660, 180, {"min": 0, "max": 0}),
        node("judge", "logic.boolean", "合并判定", 1930, 180, {"op": "and"}),
        node("result", "flow.result", "放行判定", 2200, 180, RANGE_PARAMS),
    ]
    edges = control_edges(
        ["load", "plate-threshold", "plate-blobs", "range-plate", "defect-threshold", "defect-blobs", "range-defect", "judge", "result"]
    ) + data_edges(
        [
            ("load", "image", "plate-threshold", "image"),
            ("plate-threshold", "image", "plate-blobs", "image"),
            ("plate-blobs", "count", "range-plate", "value"),
            ("load", "image", "defect-threshold", "image"),
            ("defect-threshold", "image", "defect-blobs", "image"),
            ("defect-blobs", "count", "range-defect", "value"),
            ("range-plate", "pass", "judge", "a"),
            ("range-defect", "pass", "judge", "b"),
            ("judge", "result", "result", "pass"),
        ]
    )
    return workflow(tid, "表面划痕检测", nodes, edges)


def build_glue_bead(tid: str) -> dict:
    nodes, edges = blob_pipeline(
        tid,
        {"threshold": 80},
        {"minArea": 80},
        [
            ("range-count", "胶路连续", "count", 0, 1, 1),
            ("range-height", "胶宽", "height", 1, 16, 20),
        ],
    )
    return workflow(tid, "胶路检测", nodes, edges)


def build_weld_seam(tid: str) -> dict:
    nodes, edges = blob_pipeline(
        tid,
        {"threshold": 80},
        {"minArea": 80},
        [
            ("range-count", "焊缝连续", "count", 0, 1, 1),
            ("range-height", "焊缝宽度", "height", 1, 12, 20),
        ],
    )
    return workflow(tid, "焊缝检测", nodes, edges)


def build_part_count(tid: str) -> dict:
    nodes, edges = blob_pipeline(
        tid,
        {"threshold": 80},
        {"minArea": 300, "maxArea": 20000},
        [("range-count", "零件数量", "count", 0, 5, 5)],
    )
    return workflow(tid, "零件计数", nodes, edges)


def build_assembly_completeness(tid: str) -> dict:
    nodes, edges = blob_pipeline(
        tid,
        {"threshold": 80},
        {"minArea": 1000, "maxCount": 16, "roi": {"type": "Rectangle", "x": 0, "y": 0, "width": 640, "height": 480}},
        [("range-count", "装配件数量", "count", 0, 4, 4)],
    )
    return workflow(tid, "装配完整性检测", nodes, edges)


def build_connector_pins(tid: str) -> dict:
    nodes, edges = blob_pipeline(
        tid,
        {"threshold": 80},
        {"minArea": 50, "minHeight": 40},
        [
            ("range-count", "针数 8", "count", 0, 8, 8),
            ("range-height", "针高", "height", 1, 44, 52),
        ],
    )
    return workflow(tid, "连接器 PIN 针检测", nodes, edges)

