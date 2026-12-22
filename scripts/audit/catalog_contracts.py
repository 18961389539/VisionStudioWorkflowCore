from __future__ import annotations

import json
import re
from .context import AuditContext

PORT_TYPE_BY_GENERIC = {
    "VisionImage": "Image",
    "IVisionImage": "Image",
    "VisionRegion": "Region",
    "VisionLine2D": "Line2D",
    "VisionCircle": "Circle",
    "VisionPoint2D": "Point2D",
    "VisionPose2D": "Pose2D",
    "VisionTransform2D": "Transform2D",
    "VisionTransform3D": "Transform3D",
    "VisionFrameTree2D": "FrameTree2D",
    "IVisionFrameSet": "FrameSet",
    "VisionCoordinatePose2D": "CoordinatePose2D",
    "VisionCoordinatePose3D": "CoordinatePose3D",
    "VisionCoordinateLine2D": "CoordinateLine2D",
    "VisionCoordinateLine3D": "CoordinateLine3D",
    "VisionCoordinatePoint2D": "CoordinatePoint2D",
    "VisionCoordinatePoint3D": "CoordinatePoint3D",
    "VisionRobotTarget2D": "RobotTarget2D",
    "bool": "Boolean",
    "string": "String",
    "double": "Double",
    "int": "Integer",
    "long": "Integer",
}

NODE_TYPE_RE = re.compile(r'public string Type => "([a-zA-Z0-9.]+)"')
NUMERIC_FALLBACK_RE = re.compile(
    r'node\.Get(?:Int|Double|Long)\(\s*"([A-Za-z0-9_]+)"\s*,\s*(-?\d[\d_]*(?:\.\d+)?(?:[eE][+-]?\d+)?)\s*\)'
)
STRING_FALLBACK_RE = re.compile(r'node\.GetString\(\s*"([A-Za-z0-9_]+)"\s*,\s*"((?:[^"\\]|\\.)*)"\s*\)')
BOOL_FALLBACK_RE = re.compile(r'node\.GetBool\(\s*"([A-Za-z0-9_]+)"\s*,\s*(true|false)\s*\)')
REQUIRE_GENERIC_RE = re.compile(r'context\.Require<\s*([A-Za-z0-9_.]+)\s*>\(\s*"([^"]+)"')
REQUIRE_IMAGE_RE = re.compile(r'context\.RequireImage\(\s*"([^"]+)"')

DEFAULT_DRIFT_EXEMPT = {
    ("measure.caliperCircle", "samplingMode"),
    ("recognition.barcodeQuality", "decodePolicy"),
    ("image.fuse", "alignmentPolicy"),
    # image.undistort 的目录默认是 strict（新建节点直接要求标定尺寸一致），
    # 而执行器对"没有该参数的旧配方"保留 scale 回退——旧配方必须继续按整幅缩放工作，
    # 因此两者有意不同：新节点由目录默认写入 strict，旧配方由执行器回退到 scale。
    ("image.undistort", "sizeMapping"),
    # measure.metrologyModel 的目录默认是可编辑的模型 JSON 模板（textarea 起始内容），
    # 不是可执行的缺省值；执行器的缺省是空串，表示"改从 features 端口接收测量几何"。
    ("measure.metrologyModel", "modelJson"),
}

MATCHING_READ_FLOOR = 82

ALLOWED_CV_NODE_CALLS = {
    "ImRead", "ImDecode", "ImEncode", "ImWrite",
    # 叠加层绘制原语：与 Circle/Rectangle/Line/Polylines 同属"把结果画到预览图"，
    # 不构成算法实现细节，因此允许留在节点层。2026-12-17 登记 PutText（缺陷编号标签）。
    "Circle", "Rectangle", "Line", "Polylines", "PutText",
}

ALLOWED_CV_NODE_EXCEPTIONS = {
    ("HandEye3DCalibrationNode.cs", "HandEye3DCalibrationNode", "CalibrateHandEye"),
    ("DualCameraExtrinsicsNode.cs", "DualCameraExtrinsicsNode", "StereoCalibrate"),
    ("DualCameraExtrinsicsNode.cs", "DualCameraExtrinsicsNode", "SolvePnP"),
    ("DualCameraExtrinsicsNode.cs", "DualCameraExtrinsicsNode", "Rodrigues"),
    ("ManagedShapeMatch.cs", "ManagedShapeMatch", "Sobel"),
    ("JLVisionNodeSupport.cs", "JLVisionNodeSupport", "Normalize"),
    ("JLVisionNodeSupport.cs", "JLVisionNodeSupport", "CvtColor"),
    ("InferenceNodes.cs", "OnnxOrientedDetectionNode", "PutText"),
    ("ImageDenoiseNode.cs", "ImageDenoiseNode", "FastNlMeansDenoising"),
    ("ImageDenoiseNode.cs", "ImageDenoiseNode", "FastNlMeansDenoisingColored"),
    ("ArucoMarkerNode.cs", "ArucoMarkerNode", "Aruco"),
    ("ArucoMarkerNode.cs", "ArucoMarkerNode", "SolvePnP"),
    ("ArucoMarkerNode.cs", "ArucoMarkerNode", "Rodrigues"),
    ("CharucoBoardNode.cs", "CharucoBoardNode", "Aruco"),
    ("MaskToVisionNodes.cs", "MaskThreshold", "Threshold"),
    ("MaskToVisionNodes.cs", "MaskThreshold", "BitwiseNot"),
    ("MaskToVisionNodes.cs", "MaskThreshold", "InRange"),
    ("MaskToVisionNodes.cs", "RegionFromMaskNode", "ConnectedComponents"),
    ("MaskToVisionNodes.cs", "ContourFromMaskNode", "FindContours"),
    ("MaskToVisionNodes.cs", "ContourFromMaskNode", "ContourArea"),
    # 以下（2026-12-01 登记）：历史节点执行器内的像素统计/阈值/形态学/通道分离等基础图像操作。
    # 算法后端仍以 JLVision 为主，这些实现尚未迁移到算法层；新节点不得再以这种方式直调 Cv2。
    ("ArucoMarkerNode.cs", "ArucoMarkerNode", "ProjectPoints"),
    ("BarcodeQualityNode.cs", "BarcodeQualityNode", "CountNonZero"),
    ("CharucoBoardNode.cs", "CharucoBoardNode", "CvtColor"),
    ("ColorEnhancementNodes.cs", "ColorDifferenceNode", "WarpPerspective"),
    ("ColorEnhancementNodes.cs", "IlluminationNormalizeNode", "BoxFilter"),
    ("ColorEnhancementNodes.cs", "IlluminationNormalizeNode", "Compare"),
    ("ColorEnhancementNodes.cs", "IlluminationNormalizeNode", "CountNonZero"),
    ("ColorEnhancementNodes.cs", "IlluminationNormalizeNode", "Divide"),
    ("ColorEnhancementNodes.cs", "IlluminationNormalizeNode", "Max"),
    ("ColorEnhancementNodes.cs", "ImageSharpenNode", "Absdiff"),
    ("ColorEnhancementNodes.cs", "ImageSharpenNode", "Add"),
    ("ColorEnhancementNodes.cs", "ImageSharpenNode", "BoxFilter"),
    ("ColorEnhancementNodes.cs", "ImageSharpenNode", "Mean"),
    ("ColorEnhancementNodes.cs", "ImageSharpenNode", "MinMaxLoc"),
    ("ColorEnhancementNodes.cs", "ImageSharpenNode", "Subtract"),
    ("DetectionNodes.cs", "MultiBlobNode", "Compare"),
    ("DetectionNodes.cs", "MultiBlobNode", "CountNonZero"),
    ("DetectionNodes.cs", "MultiBlobNode", "ExtractChannel"),
    ("DetectionNodes.cs", "MultiBlobNode", "MinMaxLoc"),
    ("DetectionNodes.cs", "MultiBlobNode", "Threshold"),
    ("FeatureDetectorNodes.cs", "FeatureCornerNode", "CountNonZero"),
    ("FeatureDetectorNodes.cs", "FeatureCornerNode", "MeanStdDev"),
    ("FeatureDetectorNodes.cs", "FeatureEllipseNode", "CountNonZero"),
    ("FeatureRegionNodes.cs", "RegionFromRoiNode", "CountNonZero"),
    ("FrequencyFilterNodes.cs", "FftFilterNode", "Compare"),
    ("FrequencyFilterNodes.cs", "FftFilterNode", "CountNonZero"),
    ("FrequencyFilterNodes.cs", "FftFilterNode", "ExtractChannel"),
    ("FrequencyFilterNodes.cs", "FftFilterNode", "Mean"),
    ("JLVisionAdvancedImageNodes.cs", "JLVisionSurfaceNode", "MinMaxLoc"),
    ("JLVisionWorldPlaneNodes.cs", "JLVisionWorldPlaneOperations", "BitwiseAnd"),
    ("JLVisionWorldPlaneNodes.cs", "JLVisionWorldPlaneOperations", "CountNonZero"),
    ("JLVisionWorldPlaneNodes.cs", "JLVisionWorldPlaneOperations", "InRange"),
    ("MaskToVisionNodes.cs", "ContourFromMaskNode", "InRange"),
    ("PreprocessGapNodes.Color.cs", "QualityMetricsNode", "BitwiseAnd"),
    ("PreprocessGapNodes.cs", "ClaheNode", "BitwiseAnd"),
    ("PreprocessGapNodes.cs", "ClaheNode", "BitwiseOr"),
    ("PreprocessGapNodes.cs", "ClaheNode", "Compare"),
    ("PreprocessGapNodes.cs", "ClaheNode", "CountNonZero"),
    ("PreprocessGapNodes.cs", "ClaheNode", "CvtColor"),
    ("PreprocessGapNodes.cs", "ClaheNode", "ExtractChannel"),
    ("PreprocessNodes.cs", "MorphologyNode", "Threshold"),
    ("RegionNodes.cs", "RegionHoleProcessing", "BitwiseNot"),
    ("RegionNodes.cs", "RegionHoleProcessing", "Compare"),
    ("RegionNodes.cs", "RegionHoleProcessing", "ConnectedComponents"),
    ("ShapeMatchNodes.RoiTransform.cs", "RoiTransformNode", "CountNonZero"),
    # 以下（2026-12-17 登记）：门禁按"文件含 IVisionNodeExecutor"扫描后暴露的历史直调，
    # 来自 202 节点批次（e22291a7）与识别节点初始化，均为掩膜取反/通道转换这类基础操作。
    # 与 2026-12-01 批次同口径：只登记既有实现，新节点仍需把回退实现放进算法层——
    # SurfaceNodes 的 OpenCV 回退已于同日抽到 SurfaceDetectionAlgorithms。
    ("ImageDenoiseNode.cs", "ImageDenoiseNode", "BitwiseNot"),
    ("ImageStitchNode.cs", "ImageStitchNode", "CvtColor"),
    ("RecognitionNodes.cs", "RecognitionImageHelpers", "CvtColor"),
}

# 架构分离 ratchet（2026-12）：节点层直调 OpenCV 的“历史登记”上限。只允许随迁移下降，
# 不允许新增例外——新检测/测量实现必须放进 VisionStudio.Algorithms.* 包，经统一算法接口调用。
# 校验见 audit_opencv_node_calls：len(ALLOWED_CV_NODE_EXCEPTIONS) 超过本预算即失败。
NODE_LAYER_CV_CALL_BUDGET = 68


def audit_executor_and_catalog_contracts(ctx: AuditContext) -> dict:
    node_sources = "\n".join(
        p.read_text(encoding="utf-8")
        for p in (ctx.root / "backend/src/VisionStudio.Engine/Nodes").glob("*.cs")
    )
    executor_type_names = set(re.findall(r'public string Type\s*=>\s*"([^"]+)";', node_sources))
    for const_name, const_value in re.findall(r'const string (\w+)\s*=\s*"([^"]+)"', node_sources):
        if re.search(rf"public string Type\s*=>\s*{const_name};", node_sources):
            executor_type_names.add(const_value)
    # 继承式执行器（2026-12-17）：SurfaceNode / InspectionNode 用主构造函数接收节点类型，
    # 派生类只写 `class XNode() : SurfaceNode("image.inpaint");`，类型字符串不在派生类里出现。
    # 旧正则只认 `public string Type => "literal";`，会把这类节点误判成"目录里多出来的类型"，
    # 表现为 expected 242 / got 259 与 17 个 extra——是审计盲区，不是目录漂移。
    # 先找出"主构造函数接收 string 且 Type 直接返回该参数"的基类，再收集派生类实参。
    node_base_classes = {
        base
        for base, parameter in re.findall(
            r"class\s+(\w+)\s*\(\s*string\s+(\w+)\s*\)[^{]*\{[^{}]*?public\s+string\s+Type\s*=>\s*\2\s*;",
            node_sources,
            flags=re.S,
        )
    }
    for base, node_type in re.findall(
        r'class\s+\w+\s*\(\s*\)\s*:\s*(\w+)\s*\(\s*"([a-z][\w.]*)"\s*\)', node_sources
    ):
        if base in node_base_classes:
            executor_type_names.add(node_type)
    executor_types = sorted(executor_type_names)

    executor_registry = ctx.read_safe("backend/src/VisionStudio.Api/Hosting/BuiltInNodeExecutors.cs")
    host_registration = ctx.read_safe("backend/src/VisionStudio.Api/Hosting/VisionStudioServiceRegistration.cs")
    if "AddBuiltInNodeExecutors()" not in host_registration:
        ctx.fail("Built-in executors are never registered: services.AddBuiltInNodeExecutors() is missing")
    if "typeof(IVisionNodeExecutor).IsAssignableFrom" not in executor_registry:
        ctx.fail("BuiltInNodeExecutors.Discover() no longer discovers IVisionNodeExecutor implementations by reflection")
    if "TryAddEnumerable" not in executor_registry:
        ctx.fail("BuiltInNodeExecutors no longer registers executors into the IVisionNodeExecutor enumerable")

    catalog = ctx.read_family("backend/src/VisionStudio.Engine/NodeCatalog*.cs")
    for helper in sorted(set(re.findall(r"\b(\w+Catalog)\.Items\b", catalog))):
        catalog += "\n" + ctx.read_engine_source(helper)

    frontend_catalog_source = ctx.read_safe("frontend/src/domain/catalog.ts")
    generated_catalog_doc = json.loads(ctx.read_safe("frontend/src/generated/catalog.generated.json"))
    generated_catalog_items = generated_catalog_doc.get("items", [])
    generated_catalog_types = {x.get("type") for x in generated_catalog_items}

    migration_source = ctx.read_safe("backend/src/VisionStudio.Engine/NodeTypeMigration.cs")
    # 只有"旧名 -> 新名"的重命名才是历史别名，应从当前执行器集合中排除；
    # 恒等迁移（如 jlvision.imageOp -> jlvision.imageOp）是活跃类型的参数/端口 schema 迁移，
    # 仍然需要目录与执行器存在，不能当作别名略过（否则会少算 3 个真实执行器）。
    migrated_pairs = re.findall(
        r'\["([a-z][\w.]+)"\]\s*=\s*new\(\s*"([a-z][\w.]+)"', migration_source
    )
    migrated_types = {old for old, new in migrated_pairs if old != new}
    for typ in executor_types:
        if typ in migrated_types:
            continue
        if f'"{typ}"' not in catalog:
            ctx.fail(f"Missing backend catalog type: {typ}")
        if typ not in generated_catalog_types:
            ctx.fail(f"Missing generated frontend fallback catalog type: {typ}")
    ctx.ok(f"Built-in executors closed: {len(executor_types)} types ({len(migrated_types)} legacy aliases excluded)")

    declared_parameters = {
        item.get("type"): {p.get("name") for p in item.get("parameters", [])}
        for item in generated_catalog_items
    }
    param_drift: list[str] = []
    for source_path in sorted((ctx.root / "backend/src/VisionStudio.Engine/Nodes").glob("*.cs")):
        blocks = re.split(
            r"(?:^|\n)(?=(?:public|internal)\s+(?:sealed\s+|static\s+|abstract\s+)*class\s)",
            source_path.read_text(encoding="utf-8"),
        )
        for block in blocks:
            node_type = re.search(r'public string Type => "([a-z][\w.]+)"', block)
            if not node_type:
                continue
            type_name = node_type.group(1)
            if type_name in migrated_types:
                continue
            reads = set(re.findall(r'node\.Get\w+\(\s*"([^"]+)"', block))
            undeclared = sorted(reads - declared_parameters.get(type_name, set()))
            if undeclared:
                param_drift.append(f'{type_name} reads undeclared parameter(s): {", ".join(undeclared)}')
    for problem in param_drift:
        ctx.fail(f"Catalog parameter drift: {problem}")
    ctx.ok(f"Catalog parameter contract: {len(declared_parameters)} nodes, no undeclared reads")

    # JLVisionMatching 于 2026-11-25 从 Algorithms 目录移入 Nodes（它是节点执行实现，
    # 不是纯算法），因此这里按文件名跨源根查找，不再依赖固定目录。
    matching_files = ctx.source_files("JLVisionMatching*.cs")
    if not matching_files:
        ctx.fail("JLVisionMatching*.cs not found; the algorithm-layer parameter contract cannot be checked.")
    algo_matching = "\n".join(path.read_text(encoding="utf-8") for path in matching_files)
    matching_reads = set(re.findall(r'node\.Get\w+\(\s*"([^"]+)"', algo_matching))
    matching_declared = declared_parameters.get("match.shape", set()) | declared_parameters.get("match.template", set())
    matching_drift = sorted(matching_reads - matching_declared)
    if matching_drift:
        ctx.fail(f'JLVisionMatching reads undeclared parameter(s): {", ".join(matching_drift)}')
    elif len(matching_reads) < MATCHING_READ_FLOOR:
        ctx.fail(
            f"JLVisionMatching parameter reads dropped to {len(matching_reads)} (floor {MATCHING_READ_FLOOR}). "
            "继续拆分时漏读了某个 partial，或参数被删；确认后下调本值并在提交说明里写明原因。"
        )
    else:
        ctx.ok(
            f"Algorithm-layer parameter contract: {len(matching_reads)} reads across "
            f"{len(matching_files)} partial file(s) covered by match.shape/match.template"
        )

    algo_reads: set[str] = set()
    # 算法层已独立为 VisionStudio.Algorithms 程序集（2026-11-25），并保留 Engine 侧的
    # JLVisionMatching 节点实现：两边都要覆盖，否则"算法读了未声明参数"会漏检。
    algo_sources = [
        p
        for rel in (
            "backend/src/VisionStudio.Algorithms.Contracts",
            "backend/src/VisionStudio.Algorithms.OpenCv",
            "backend/src/VisionStudio.Algorithms.JLVision",
            "backend/src/VisionStudio.Algorithms.Onnx",
            "backend/src/VisionStudio.Algorithms.Ocr",
            "backend/src/VisionStudio.Algorithms.ThreeD",
        )
        for p in (ctx.root / rel).glob("*.cs")
    ] + matching_files
    for algo_path in sorted(algo_sources):
        algo_reads |= set(re.findall(r'node\.Get\w+\(\s*"([^"]+)"', algo_path.read_text(encoding="utf-8")))
    all_declared = set().union(*declared_parameters.values()) if declared_parameters else set()
    orphan_reads = sorted(algo_reads - all_declared)
    if orphan_reads:
        ctx.fail(f'Algorithm layer reads parameter(s) declared by no node: {", ".join(orphan_reads)}')
    else:
        ctx.ok(f"Algorithm layer: {len(algo_reads)} distinct parameter reads all declared in the catalog")

    catalog_by_type = {item.get("type"): item for item in generated_catalog_items}
    default_drift: list[str] = []
    port_type_drift: list[str] = []
    compared_defaults = 0
    compared_text_defaults = 0
    compared_ports = 0

    for source_path in sorted((ctx.root / "backend/src/VisionStudio.Engine/Nodes").glob("*.cs")):
        blocks = re.split(
            r"(?:^|\n)(?=(?:public|internal)\s+(?:sealed\s+|static\s+|abstract\s+)*class\s)",
            source_path.read_text(encoding="utf-8"),
        )
        for block in blocks:
            node_type = NODE_TYPE_RE.search(block)
            if not node_type:
                continue
            type_name = node_type.group(1)
            item = catalog_by_type.get(type_name)
            if item is None:
                continue
            parameter_map = {p.get("name"): p for p in item.get("parameters", [])}
            input_types = {p.get("name"): p.get("dataType") for p in item.get("inputs", [])}

            for match in NUMERIC_FALLBACK_RE.finditer(block):
                name, literal = match.group(1), match.group(2).replace("_", "")
                parameter = parameter_map.get(name)
                if parameter is None:
                    continue
                expected = parameter.get("defaultValue")
                if isinstance(expected, bool) or not isinstance(expected, (int, float, str)):
                    continue
                try:
                    expected_value = float(expected)
                except (TypeError, ValueError):
                    continue
                compared_defaults += 1
                actual_value = float(literal)
                if abs(expected_value - actual_value) > 1e-9:
                    default_drift.append(f"{type_name}.{name}: catalog={expected_value:g} executor={actual_value:g}")

            for match in STRING_FALLBACK_RE.finditer(block):
                name, literal = match.group(1), match.group(2)
                if (type_name, name) in DEFAULT_DRIFT_EXEMPT:
                    continue
                parameter = parameter_map.get(name)
                if parameter is None:
                    continue
                expected = parameter.get("defaultValue")
                if not isinstance(expected, str):
                    continue
                actual = literal.replace('\\"', '"').replace("\\\\", "\\")
                compared_text_defaults += 1
                if expected != actual:
                    default_drift.append(f"{type_name}.{name}: catalog={expected!r} executor={actual!r}")

            for match in BOOL_FALLBACK_RE.finditer(block):
                name = match.group(1)
                if (type_name, name) in DEFAULT_DRIFT_EXEMPT:
                    continue
                parameter = parameter_map.get(name)
                if parameter is None:
                    continue
                expected = parameter.get("defaultValue")
                if not isinstance(expected, bool):
                    continue
                actual = match.group(2) == "true"
                compared_text_defaults += 1
                if expected is not actual:
                    default_drift.append(f"{type_name}.{name}: catalog={expected} executor={actual}")

            for match in REQUIRE_GENERIC_RE.finditer(block):
                expected_type = PORT_TYPE_BY_GENERIC.get(match.group(1).split(".")[-1])
                if expected_type is None:
                    continue
                port = match.group(2)
                compared_ports += 1
                declared = input_types.get(port)
                if declared is None:
                    port_type_drift.append(
                        f"{type_name}.{port}: executor reads it as {expected_type} but the catalog declares no such input"
                    )
                elif declared not in ("Any", expected_type):
                    port_type_drift.append(f"{type_name}.{port}: catalog={declared} executor={expected_type}")

            for match in REQUIRE_IMAGE_RE.finditer(block):
                port = match.group(1)
                compared_ports += 1
                declared = input_types.get(port)
                if declared is None:
                    port_type_drift.append(
                        f"{type_name}.{port}: executor requires an Image but the catalog declares no such input"
                    )
                elif declared not in ("Any", "Image"):
                    port_type_drift.append(f"{type_name}.{port}: catalog={declared} executor=Image")

    for problem in default_drift:
        ctx.fail(f"Catalog/executor default drift: {problem}")
    if not default_drift:
        ctx.ok(f"Parameter defaults: {compared_defaults} numeric and {compared_text_defaults} text/boolean fallbacks match the catalog")
    for problem in port_type_drift:
        ctx.fail(f"Input port type drift: {problem}")
    if not port_type_drift:
        ctx.ok(f"Input port types: {compared_ports} reads match the catalog")

    overlay_ports = [
        item.get("type")
        for item in generated_catalog_items
        if any(port.get("name") == "overlay" for port in item.get("outputs", []))
    ]
    overlay_without_capability = [
        node_type
        for node_type in overlay_ports
        if not (catalog_by_type.get(node_type, {}).get("capabilities") or {}).get("emitsOverlay")
    ]
    for node_type in overlay_without_capability:
        ctx.fail(f"{node_type} publishes an overlay image port but EmitsOverlay is false")
    if not overlay_without_capability:
        ctx.ok(f"Overlay capability: {len(overlay_ports)} overlay image ports all declare EmitsOverlay")

    retired_parameters = {
        "strictMode", "bufferPolicy", "strictId", "defaultPolicy",
        "missingAPolicy", "strictMissingB", "directionPolicy", "reportMode",
        "requireFiniteScores", "outOfRangePolicy",
    }
    diagnostics_level_allowed = {
        "image.dynamicThreshold", "image.difference", "measure.regionIntensity", "image.flatFieldCorrect",
        "measure.caliper", "output.saveImage", "output.exportResult", "output.httpRequest",
        "match.template", "match.shape",
    }
    retry_policy_allowed = {"output.saveImage", "output.exportResult", "output.httpRequest"}

    for item in generated_catalog_items:
        item_type = item.get("type")
        names = {p.get("name") for p in item.get("parameters", [])}
        for name in sorted(names & retired_parameters):
            ctx.fail(f"Retired control parameter: {item_type}.{name}")
        if "diagnosticsLevel" in names and item_type not in diagnostics_level_allowed:
            ctx.fail(f"diagnosticsLevel is not implemented by {item_type}")
        if "retryPolicy" in names and item_type not in retry_policy_allowed:
            ctx.fail(f"retryPolicy is not implemented by {item_type}")
        if "failOnWarning" in names and item_type != "flow.try":
            ctx.fail(f"failOnWarning is runtime-backed only on flow.try, found on {item_type}")
        for parameter in item.get("parameters", []):
            description = (parameter.get("description") or "").strip()
            if not parameter.get("internal") and not description:
                ctx.fail(f'Undocumented user parameter: {item_type}.{parameter.get("name")}')
            if not parameter.get("internal") and re.search(
                r"\bparameter for [a-z0-9_.]+\.", description, re.IGNORECASE
            ):
                ctx.fail(f'Generated placeholder help: {item_type}.{parameter.get("name")}')
        user_parameters = [p for p in item.get("parameters", []) if not p.get("internal")]
        groups = {p.get("group") for p in user_parameters if p.get("group")}
        if len(user_parameters) >= 8 and len(groups) < 2:
            ctx.fail(f"Parameter-heavy node needs at least two groups: {item_type} ({len(user_parameters)} parameters)")
    ctx.ok("Catalog controls: no retired controls, no unbacked diagnostics/retry options, all user parameters documented and grouped")

    filler_markers = (
        "r90-gate", "r85-gate", "AnchorSharedValidators", "RequireTimeoutBudget",
        "completion floor", "__r90", "__r85",
    )
    for source_path in sorted((ctx.root / "backend/src/VisionStudio.Engine").rglob("*.cs")):
        text = source_path.read_text(encoding="utf-8")
        for marker in filler_markers:
            if marker in text:
                ctx.fail(f"Scoring filler in {source_path.relative_to(ctx.root)}: {marker}")
        if '_ = "' in text:
            ctx.fail(f"Discarded string literal (coverage padding) in {source_path.relative_to(ctx.root)}")
    for test_path in sorted((ctx.root / "backend/tests").rglob("*.cs")):
        text = test_path.read_text(encoding="utf-8")
        lowered = text.lower()
        if (
            "_ = nameof(" in text
            or "raise score" in lowered
            or "type-string density" in lowered
            or "audit d (testhits)" in lowered
        ):
            ctx.fail(f"Scoring-oriented test assertion in {test_path.relative_to(ctx.root)}")
        if '_ = "' in text:
            ctx.fail(f"Discarded string literal (coverage padding) in {test_path.relative_to(ctx.root)}")
    ctx.ok("Executor/test sources: no completion-score filler")

    sample_files = sorted((ctx.root / "samples").glob("*-workflow.json"))
    known_types = set(executor_types) | {"math.offset"}
    for p in sample_files:
        data = json.loads(p.read_text(encoding="utf-8"))
        nodes = data.get("nodes", [])
        ids = {n["id"] for n in nodes}
        if len(ids) != len(nodes):
            ctx.fail(f"{p.name}: duplicate node ids")
        for n in nodes:
            if n.get("type") not in known_types:
                ctx.fail(f'{p.name}: unknown node type {n.get("type")}')
        for e in data.get("edges", []):
            if e.get("sourceNodeId") not in ids or e.get("targetNodeId") not in ids:
                ctx.fail(f'{p.name}: edge {e.get("id")} references missing node')
    ctx.ok(f"Workflow sample references: {len(sample_files)}")

    return {
        "executor_types": executor_types,
        "migrated_types": migrated_types,
        "frontend_catalog_source": frontend_catalog_source,
        "generated_catalog_doc": generated_catalog_doc,
        "generated_catalog_items": generated_catalog_items,
        "generated_catalog_types": generated_catalog_types,
        "host_registration": host_registration,
    }


def audit_opencv_node_calls(ctx: AuditContext) -> None:
    # 判定标准（2026-11-25）：扫描"节点执行器"，而不是"Nodes 目录下的每个文件"。
    # 起因：契约/图像/算法拆出引擎程序集后，算法实现细节与节点执行器被先后放进同一目录，
    # 按目录判定会让门禁覆盖范围随文件移动而改变——要么漏检（历史盲区），要么把既有实现
    # 突击登记进 baseline（等于追认）。按"文件里是否存在 IVisionNodeExecutor 实现"判定，
    # 让门禁与语义一致，并对子目录（Nodes/Matching 等）递归生效。
    node_root = ctx.root / "backend/src/VisionStudio.Engine/Nodes"
    total_direct_calls = 0
    for source in sorted(node_root.rglob("*.cs")):
        body = source.read_text(encoding="utf-8-sig")
        scan_body = re.sub(r"/\*.*?\*/", "", body, flags=re.S)
        scan_body = re.sub(r"//[^\n]*", "", scan_body)
        if not re.search(r"\bIVisionNodeExecutor\b|\bVisionToolBase\b", scan_body):
            continue
        for match in re.finditer(r"\bCv2\.(\w+)", scan_body):
            call = match.group(1)
            total_direct_calls += 1
            enclosing_classes = re.findall(r"\bclass\s+(\w+)", scan_body[:match.start()])
            synthetic_polygon_drawing = (
                source.name == "OpenCvNodes.cs"
                and call == "FillConvexPoly"
                and enclosing_classes
                and enclosing_classes[-1] == "SyntheticImageNode"
            )
            exception = (source.name, enclosing_classes[-1] if enclosing_classes else "", call)
            if (
                call not in ALLOWED_CV_NODE_CALLS
                and not synthetic_polygon_drawing
                and exception not in ALLOWED_CV_NODE_EXCEPTIONS
            ):
                ctx.fail(f"OpenCV algorithm call remains in node: {source.name}: Cv2.{call}")
        if "OpenCvSharp.Dnn" in body:
            ctx.fail(f"OpenCV DNN dependency remains in node: {source.name}")

    registered = len(ALLOWED_CV_NODE_EXCEPTIONS)
    if registered > NODE_LAYER_CV_CALL_BUDGET:
        ctx.fail(
            f"Node-layer OpenCV exception allowlist grew to {registered}, above the frozen budget "
            f"{NODE_LAYER_CV_CALL_BUDGET}. New algorithm calls must move into a VisionStudio.Algorithms.* "
            f"package and be invoked through the unified algorithm interfaces; only removal (progressive "
            f"separation of node layer from algorithm layer) is allowed."
        )
    per_file: dict[str, int] = {}
    for name, _cls, _call in ALLOWED_CV_NODE_EXCEPTIONS:
        per_file[name] = per_file.get(name, 0) + 1
    top_files = sorted(per_file.items(), key=lambda kv: (-kv[1], kv[0]))[:5]
    ctx.ok(
        f"OpenCV node direct-call guard: no non-exempt calls; {registered}/{NODE_LAYER_CV_CALL_BUDGET} legacy "
        f"algorithm call-sites registered across {len(per_file)} files "
        f"(top: {', '.join(f'{name}={count}' for name, count in top_files)}); scanned {total_direct_calls} direct Cv2 calls."
    )
    jl_project = ctx.read_safe("backend/src/VisionStudio.Algorithms.JLVision/VisionStudio.Algorithms.JLVision.csproj")
    onnx_project = ctx.read_safe("backend/src/VisionStudio.Algorithms.Onnx/VisionStudio.Algorithms.Onnx.csproj")
    ocr_project = ctx.read_safe("backend/src/VisionStudio.Algorithms.Ocr/VisionStudio.Algorithms.Ocr.csproj")
    if 'Include="JLVisionLib"' not in jl_project:
        ctx.fail("Missing algorithm backend dependency: JLVisionLib in VisionStudio.Algorithms.JLVision")
    if 'Include="Microsoft.ML.OnnxRuntime"' not in onnx_project:
        ctx.fail("Missing algorithm backend dependency: Microsoft.ML.OnnxRuntime in VisionStudio.Algorithms.Onnx")
    if 'Include="TesseractOCR"' not in ocr_project:
        ctx.fail("Missing algorithm backend dependency: TesseractOCR in VisionStudio.Algorithms.Ocr")
    ctx.ok("JLVision + ONNX Runtime + Tesseract dependencies isolated to their split algorithm packages")
