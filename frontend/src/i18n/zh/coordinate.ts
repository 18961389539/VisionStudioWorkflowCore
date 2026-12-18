// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
 'coordinate.transformCompose': '组合坐标变换',
 'coordinate.transformConstant': '固定坐标变换',
  'coordinate.distance': '坐标点距离',
 'coordinate.point': '坐标点',
 'coordinate.point3D': '三维坐标点',
 'coordinate.pose': '坐标位姿',
 'coordinate.frameTree': '坐标系树',
  'coordinate.transformInverse': '逆变换',
 'coordinate.poseToTransform': '位姿转变换',
 'coordinate.frameResolve': '解析坐标变换',
  'coordinate.transformCoordinatePoint': '坐标系间点变换（Frame 到 Frame）',
 'coordinate.transformCoordinatePose': '坐标系间位姿变换（Frame 到 Frame）',
  'coordinate.transformLine': '变换直线',
 'coordinate.transformPoint': '图像点变换为坐标点',
 'coordinate.transformPoint3D': '变换三维点',
 'coordinate.transformPose': '图像位姿变换为坐标位姿',
  'coordinate.transformAffine': '仿射变换',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'coordinate.transformCompose': '组合 A：S→M 与 B：M→T，生成 S→T，并检查坐标系和单位是否兼容。order=outerInner（默认）执行 Compose(A,B)，要求 A 的目标系等于 B 的源系；order=innerOuter 执行 Compose(B,A)，要求 B 的目标系等于 A 的源系。定位修正 ROI 与裁剪串联时，默认顺序下 A 接 roi.transform，B 接 image.crop。',
  'coordinate.transformConstant': '在指定的工程坐标系或图像像素坐标系之间创建二维刚性变换。',
  'coordinate.distance': '仅当坐标系和单位一致时，计算两个坐标点之间的距离。',
  'coordinate.point': '创建坐标系参考点。未连接 X/Y 时使用参数；连接后以输入为准，便于把匹配或检测结果写成坐标点。数值必须有限。坐标系不能为空；没有全局坐标系表，只有接上坐标系树时才按已知坐标系校验。单位只允许毫米、厘米、米，切换单位不会换算数值。',
  'coordinate.point3D': '创建带坐标系和单位的三维点。X/Y/Z 接线后覆盖对应本地参数；坐标须有限且在 ±1e9 内。输出长度、XY 长度、方位角和仰角，采用稳定范数避免极小坐标下溢；坐标系不能为空。',
  'coordinate.pose': '创建二维位姿。未连接 X/Y/角度时使用参数；连接后以输入为准。数值必须有限，输出角度会规范到 (−180, 180]。坐标系不能为空；没有全局坐标系表，只有接上坐标系树时才校验名称。单位只允许毫米、厘米、米。',
  'coordinate.frameTree': '构建双向坐标系图，并按命名路径解析坐标变换。',
  'coordinate.transformInverse': '求二维变换的逆，并交换源坐标系、目标坐标系及其单位。',
  'coordinate.poseToTransform': '将相对父坐标系的位姿解释为从源坐标系到父坐标系的刚性变换。可用于动态工具坐标系变换。',
  'coordinate.frameResolve': '解析坐标系树中的最短变换路径，必要时自动使用逆向变换。',
  'coordinate.transformCoordinatePoint': '坐标系间点变换：通过工程坐标系 Transform2D 变换带坐标系的 CoordinatePoint2D，并验证坐标系和单位兼容性；诊断列出两侧的坐标系/单位值，输出保留输入/输出、行列式与尺度感知的条件数门限。输入是裸图像像素点 Point2D 时请用 coordinate.transformPoint。',
  'coordinate.transformCoordinatePose': '坐标系间位姿变换：通过工程坐标系 Transform2D 变换带坐标系的 CoordinatePose2D，并验证坐标系和单位兼容性；方向使用归一化 Jacobian 局部 X 轴映射，诊断标记剪切/非均匀缩放畸变并记录条件数与 Jacobian 列。退化或病态 Jacobian 会被拒绝。输入是裸图像像素位姿 Pose2D 时请用 coordinate.transformPose。',
  'coordinate.transformLine': '将像素空间直线的两个端点转换为带坐标系信息的直线。',
  'coordinate.transformPoint': '图像像素点到坐标点的变换：用已校验的 Transform2D 把图像空间 Point2D（像素）映射为带坐标系/单位的 CoordinatePoint2D。接线：point + transform → 变换后点及 frame/unit/diagnostics。常接在模板/形状匹配或配准之后。点非有限或变换奇异会失败；不要对已变换过的几何重复乘同一变换。若输入已是带坐标系的 CoordinatePoint2D，请用 coordinate.transformCoordinatePoint。',
  'coordinate.transformPoint3D': '使用 4×4 刚性变换将三维坐标点映射到目标坐标系；源坐标系和长度单位必须完全匹配。',
  'coordinate.transformPose': '图像像素位姿到坐标位姿的变换：通过已校验的 Transform2D 将图像空间 Pose2D（X/Y/theta）及其局部方向转换到指定目标坐标系，输出 CoordinatePose2D。方向为归一化 Jacobian 局部 X 轴映射（对剪切/非均匀缩放正确）；诊断标识刚性/非刚性畸变与手性（镜像）变化，并保留源像素与变换 ID。镜像变换默认拒绝，除非 allowReflection=true。若输入已是带坐标系的 CoordinatePose2D，请用 coordinate.transformCoordinatePose。',
  'coordinate.transformAffine': '非刚体仿射变换：缩放、剪切、旋转、平移，行列式可追溯。',
};

export const parameterDescriptions: Record<string, string> = {
  'coordinate.point.requireFinite': '拒绝非有限的 X/Y 坐标。',
  'coordinate.pose.requireFinite': '拒绝非有限的位姿分量。',
  'coordinate.poseToTransform.requireFinite': '拒绝非有限的位姿分量。',
  'coordinate.transformConstant.unit': '处理图像坐标或连接卡尺测量时选“像素 (px)”；工程坐标变换使用 mm、cm 或 m。卡尺要求最终变换为 px→px，且只包含平移和旋转。',
  'coordinate.point.x': '参考点的 X。连接 X 输入后以输入为准。只改变坐标数值，不会按单位自动换算，且必须是有限数。',
  'coordinate.point.y': '参考点的 Y。连接 Y 输入后以输入为准，且必须是有限数。',
  'coordinate.point.frame': '点所在的坐标系名称，不能为空。没有全局坐标系表；连接坐标系树后，名称必须是树中的源或目标坐标系。',
  'coordinate.point.unit': 'X/Y 的长度单位。毫米、厘米、米只标记单位，不换算已经填写的数值。',
  'coordinate.point3D.x': '参考点的 X；连接 X 输入后以输入为准。必须是有限数。',
  'coordinate.point3D.y': '参考点的 Y；连接 Y 输入后以输入为准。必须是有限数。',
  'coordinate.point3D.z': '参考点的 Z；连接 Z 输入后以输入为准。必须是有限数。',
  'coordinate.point3D.frame': '点所在的坐标系名称，不能为空。',
  'coordinate.point3D.unit': 'X/Y/Z 的长度单位。毫米、厘米、米只标记单位，不会自动换算数值。',
  'coordinate.pose.x': '位姿原点的 X。连接 X 输入后以输入为准，且必须是有限数。',
  'coordinate.pose.y': '位姿原点的 Y。连接 Y 输入后以输入为准，且必须是有限数。',
  'coordinate.pose.thetaDeg': '位姿方向角，单位为度。连接角度输入后以输入为准。输出会规范到 (−180, 180]。',
  'coordinate.pose.frame': '位姿所在的坐标系，不能为空。没有全局坐标系表；连接坐标系树后，名称必须是树中的源或目标坐标系。',
  'coordinate.pose.unit': 'X/Y 的长度单位。切换单位不会换算已填写的 X/Y。',
  'coordinate.transformCompose.order': '组合变换时的矩阵乘法顺序：outerInner 执行 Compose(A,B)，innerOuter 执行 Compose(B,A)。',
  'coordinate.transformConstant.sourceFrame': '变换映射的源坐标系，必须非空。',
  'coordinate.transformConstant.targetFrame': '变换映射的目标坐标系，必须非空。',
  'coordinate.transformConstant.x': '沿目标坐标系 X 轴的有限平移。',
  'coordinate.transformConstant.y': '沿目标坐标系 Y 轴的有限平移。',
  'coordinate.transformConstant.angleDeg': '有限的逆时针旋转角（度）。',
  'coordinate.distance.metric': '两个坐标点之间的距离度量。',
  'coordinate.frameTree.transformsJson': '静态刚体变换；运行时动态变换仍可作为普通工作流数据组合。',
  'coordinate.poseToTransform.sourceFrame': '新变换命名的子/工具坐标系，必须与位姿坐标系不同。',
  'coordinate.frameResolve.sourceFrame': '解析的源坐标系，必须存在于坐标系树中。',
  'coordinate.frameResolve.targetFrame': '解析的目标坐标系；不可达时确定性失败。',
  'coordinate.transformLine.minLength': '可选的最小变换后长度门限，0 为关闭。',
  'coordinate.transformAffine.scaleX': 'X 缩放，端口优先；0 会被拒绝（塌陷的轴不可逆）。',
  'coordinate.transformAffine.scaleY': 'Y 缩放，端口优先。',
  'coordinate.transformAffine.rotationDeg': '平移前施加的逆时针旋转角。',
  'coordinate.transformAffine.shear': 'x′ = x + shear·y，在旋转前施加；行列式仍为 scaleX·scaleY。',
  'coordinate.transformAffine.translateX': '沿源 X 轴平移，单位为目标单位。',
  'coordinate.transformAffine.translateY': '沿源 Y 轴平移，单位为目标单位。',
  'coordinate.transformAffine.sourceFrame': '本变换的源坐标系名（非空，≤64 字符）。',
  'coordinate.transformAffine.targetFrame': '本变换的目标坐标系名。',
  'coordinate.transformAffine.sourceUnit': '源坐标的单位标签。',
  'coordinate.transformAffine.targetUnit': '目标坐标的单位标签。',
  "coordinate.distance.coincidenceTolerance": "执行器读取该参数，用于调优与追溯。原文：Distances at or below this value are reported as coincident. 0 means coincident only when the distance is exactly zero, so the flag can never contradict the distance.",
  "coordinate.point.requireVerifiedFrame": "执行器读取该参数，用于调优与追溯。原文：When enabled, publishing fails if no frame tree is connected (frameValidation=unverified). Off by default so offline/debug recipes can still emit points.",
  "coordinate.point3D.requireVerifiedFrame": "执行器读取该参数，用于调优与追溯。原文：When enabled, publishing fails if no frame tree is connected (frameValidation=unverified). Off by default so offline/debug recipes can still emit points.",
  "coordinate.pose.requireVerifiedFrame": "执行器读取该参数，用于调优与追溯。原文：When enabled, publishing fails if no frame tree is connected (frameValidation=unverified). Off by default so offline/debug recipes can still emit poses.",
  "coordinate.transformPoint3D.sourceImageId": "执行器读取该参数，用于调优与追溯。原文：Provenance identifier recorded in diagnostics; a connected sourceImageId port takes precedence.",
  "coordinate.transformPoint.sourceImageId": "执行器读取该参数，用于调优与追溯。原文：Provenance identifier for the source image; a connected sourceImageId port takes precedence. Required to distinguish equal pixels from different cameras/ROIs.",
  "coordinate.transformPose.allowReflection": "执行器读取该参数，用于调优与追溯。原文：Off by default: a transform with a negative determinant mirrors orientation and is rejected. Enable only when the mirror is intentional (for example a documented axis flip).",
};

export const statusNames: Record<string, string> = {
};
