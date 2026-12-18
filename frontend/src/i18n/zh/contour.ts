// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'contour.merge': '轮廓合并',
  'contour.mergeLinear': '共线轮廓合并',
  'contour.mergeCircular': '共圆轮廓合并',
  'contour.repair': '断裂轮廓修复',
  'contour.fromPoints': '点列生成轮廓',
  'contour.extract': '轮廓提取',
 'contour.filter': '轮廓筛选',
 'contour.properties': '轮廓属性',
 'contour.fromMask': '掩码转轮廓',
  'contour.toPoints': '轮廓转点集',
  'contour.convexity': '轮廓凸性',
  'contour.matchXld': '轮廓形状匹配',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'contour.merge': '按合并方式连接相近的开放轮廓：断口连接只按端点间距连接，没有方向约束，邻近独立轮廓可能误连；共线合并按角度和偏移限制合并相邻直线段；共圆合并按半径和圆心偏差连接相邻圆弧。',
  'contour.fromPoints': '按顺序将 [x,y] 数组生成一条保留亚像素坐标的轮廓，接线 JSON 优先于参数。连续重复点去重，闭合模式去除重复尾点；空点列或仅有一个不同点时未找到。最多 20000 点，坐标须有限且绝对值不超过一亿像素。',
  'contour.extract': '提取轮廓并保留外轮廓/孔洞层级。接线：二值图（或可走 Otsu）→ Contour 列表；没有轮廓时 found=false，不当作硬失败。关键参数：层级、近似精度。可串联 contour.filter，再接厚度、圆度、直线度。提取前建议先阈值或形态学清理。',
  'contour.filter': '按面积、圆度、层级及包围盒中心位置筛选轮廓，保留父子引用并重新编号。droppedCount 包含条件过滤和数量限制；仅合格轮廓超过数量上限时 truncated=true。位置窗必须与轮廓使用同一坐标系。',
  'contour.properties': '计算轮廓重心、最小外接矩形、实心度等属性，并输出目标列表。面积为轮廓几何面积，不同于掩码转区域的前景像素数。大坐标下采用相对坐标累加；无效轮廓会明确报错，空列表需先分支处理。',
  'contour.fromMask': '直接从掩码图提取轮廓，让分割掩码能直接进测量与拟合链路，不必先转区域再 region.toDetections。阈值与取反语义和掩码转区域完全一致；轮廓几何面积不同于区域前景像素数。external 只取外轮廓（测量常用），all 保留层级，奇数深度为孔洞，孔洞内的前景岛不是孔洞；ParentIndex 指向已输出的父轮廓。minArea 去掉噪点；maxContours/maxPoints/maxTotalPoints 预算按 overflowPolicy 处理：fail（默认）原子失败不截断，keepLargest 按面积从小到大丢弃直到装下，decimate 对单轮廓超限均匀抽稀（保留首末点）后再按面积截断；truncated/droppedContours/decimatedContours 显式报告损耗。',
  'contour.toPoints': '把一条轮廓转成点集，喂给轮廓度 / 跳动 / 点集拟合节点；等弧长、按序号抽稀或保留全部点三档。',
  'contour.convexity': '轮廓凸性：面积比凸包、最深凹陷与缺陷个数，用于缺口/啃边判定。',
  'contour.matchXld': '轮廓形状匹配：半径签名 + 切线角，对平移/旋转/缩放不变。',
};

export const parameterDescriptions: Record<string, string> = {
  'contour.merge.mode': '合并方式：断口连接只按端点间距连接，没有方向约束，邻近独立轮廓可能误连；共线合并用于直线段；共圆合并用于圆弧。',
  'contour.merge.gap': '端点最大间距（像素）。超出该间距的端点不会连接。',
  'contour.merge.angle': '最大方向偏差（度），仅共线合并使用。',
  'contour.merge.shift': '允许的横向偏移（像素），仅共线合并使用。',
  'contour.merge.radiusTolerance': '最大半径差（像素），仅共圆合并使用。',
  'contour.merge.centerTolerance': '最大圆心距离（像素），仅共圆合并使用。',
  'contour.fromMask.threshold': '像素值达到该值即属于区域；1 表示任意非零像素。',
  'contour.fromMask.maskMode': '8 位模式沿用原有灰度转换。浮点概率模式直接比较单通道 float32/float64 图像的原始概率。',
  'contour.fromMask.probabilityThreshold': '概率达到此值即为前景。有效范围为 0 到 1，包含边界。',
  'contour.fromMask.invert': '前景背景互换。',
  'contour.fromMask.retrieval': '外轮廓只取最外层（测量常用）；含孔洞会保留嵌套层级，ParentIndex 指向已输出的父轮廓。',
  'contour.fromMask.approximation': '简化会压缩共线点；不简化保留每个边界像素。',
  'contour.fromMask.minArea': '丢弃面积小于该值的轮廓，用于滤掉分割噪点。',
  'contour.fromMask.maxContours': '轮廓数预算；超限按 overflowPolicy 处理。',
  'contour.fromMask.maxPoints': '单条轮廓点数预算；超限按 overflowPolicy 处理，避免噪点掩码把下游测量拖垮。',
  'contour.fromMask.overflowPolicy': '预算溢出处理：fail（默认）原子失败不截断；keepLargest 按面积从小到大丢弃轮廓直到预算装下（单轮廓超 maxPoints 整条丢弃）；decimate 对超 maxPoints 的轮廓均匀抽稀（保留首末点），轮廓数/总点数仍超限再按面积截断。',
  'contour.fromPoints.pointsJson': '未连接 pointsJson 输入时的回退 [x,y] 点列。最大 2 MiB / 20000 点。',
  'contour.fromPoints.closed': '将折线视为闭合（首点重复计入周长/面积）。',
  'contour.properties.selectBy': '标量输出对应的轮廓：最大面积、最小面积、首条、末条或按输入列表位置选择。',
  'contour.filter.minArea': '保留面积不小于该值的轮廓（px²）。',
  'contour.filter.maxArea': '保留面积不大于该值的轮廓；0 关闭上限。',
  'contour.filter.minCircularity': '圆度闭区间下限（0..1）。',
  'contour.filter.maxCircularity': '圆度闭区间上限，须 ≥ minCircularity。',
  'contour.filter.hierarchy': '保留任意/仅外轮廓/仅孔洞。',
  'contour.filter.windowX': '位置窗口原点 X；X/Y<0 或宽高为 0 时关闭窗口。',
  'contour.filter.windowY': '位置窗口原点 Y；包围盒中心须落在窗口内。',
  'contour.filter.windowWidth': '位置窗口宽度（像素）；0 关闭。',
  'contour.filter.windowHeight': '位置窗口高度（像素）；0 关闭。',
  'contour.filter.maxCount': '保留轮廓上限（1..2000）；仅因超出上限而丢弃合格轮廓时标记截断，普通条件过滤不算截断。',
  'contour.extract.mode': '提取外轮廓、外轮廓及孔洞，或仅孔洞；未知模式会报错。',
  'contour.extract.binarize': 'auto 使用 Otsu；fixed 使用固定阈值；direct 将所有非零像素视为前景。',
  'contour.extract.threshold': '仅固定阈值模式使用，范围 0..255；自动阈值和非零像素模式忽略此值。',
  'contour.extract.invert': '反转二值化极性，将亮底暗目标作为前景。',
  'contour.extract.minArea': '最小轮廓面积（像素）。',
  'contour.extract.maxCount': '保留通过面积筛选的前 1..2000 条轮廓，多余合格轮廓被截断。',
  'contour.extract.maxPoints': '轮廓均匀降采样到该预算，限制图数据规模。',
  'contour.properties.index': '仅按序号选择时使用：从 0 开始的输入列表位置；越界报错。',
  'contour.toPoints.resample': '等弧长给出等距样本（轮廓度/跳动要的就是这种）；按序号抽稀不插值；保留全部点用于回放原始折线。',
  'contour.toPoints.sampleStep': '等弧长采样的间距；其它两档忽略。',
  'contour.toPoints.maxPoints': '硬预算，超限直接失败而不是静默截断剖面。',
  'contour.toPoints.closed': '按闭合折线采样（隐式补回首点）。',
  'contour.convexity.index': '要度量的轮廓序号（0 起）。',
  'contour.convexity.closed': '按闭合轮廓处理。开放折线没有内部，凸性无意义，节点会返回 found=false。',
  'contour.convexity.minDefectDepth': '浅于该值的凹陷不计入缺陷。低于约 1 像素就是在数采样噪声。',
  'contour.convexity.maxDefectDepth': '可选门限：withinTolerance 判断最深凹陷是否超限。0 关闭。',
  'contour.matchXld.templateIndex': '模板列表里哪条轮廓是模型（0 起）。',
  'contour.matchXld.samples': '每条轮廓的签名采样点数。越大越能分辨细节，耗时线性增长；几十个顶点的多边形 256 足够。',
  'contour.matchXld.minScore': 'found 的分数线。分数是"1 − 归一化半径签名差的 RMS"，0.9 表示形状差异约为平均半径的 10%。',
  'contour.matchXld.allowRotation': '搜索签名的所有循环移位。零件朝向已知时关掉，匹配更严格也更快。',
  'contour.toPoints.index': '要转换的轮廓序号（0 起），越界返回 found=false。',
  'contour.matchXld.index': '要匹配的轮廓序号（0 起），越界返回 found=false。',
  "contour.convexity.maxDistanceEvaluations": "点 × 凸包边距离扫描的硬预算；超过即带 distance-budget 原因失败，避免稠密轮廓长时间占用 CPU。",
  "contour.extract.failOnTruncate": "执行器读取该参数，用于调优与追溯。原文：When enabled, candidateCount > maxCount fails atomically instead of emitting a truncated list.",
  "contour.filter.windowEnabled": "执行器读取该参数，用于调优与追溯。原文：Explicit enable switch. Disabled windows (including all-zero values) do not filter; enabled windows require positive finite dimensions.",
  "contour.filter.failOnTruncate": "执行器读取该参数，用于调优与追溯。原文：When enabled, exceeding maxCount fails atomically instead of emitting a partial contour list.",
  "contour.fromMask.maxTotalPoints": "通过 minArea 的保留轮廓的总点数预算；超限按 overflowPolicy 处理（默认原子失败）。",
  "contour.properties.metadataPolicy": "执行器读取该参数，用于调优与追溯。原文：Compares declared Area/Perimeter/BoundingBox with the current point list. report flags metadataConsistent=false (expected after point subsampling); reject fails explicitly.",
  "contour.matchXld.angleStartDeg": "执行器读取该参数，用于调优与追溯。原文：Inclusive start of the rotation search window in degrees. The actual discrete search range is reported in diagnostics.",
  "contour.matchXld.angleEndDeg": "执行器读取该参数，用于调优与追溯。原文：Inclusive end of the rotation search window in degrees. Keep the window narrow for rotationally symmetric parts.",
  "contour.matchXld.angleStepDeg": "执行器读取该参数，用于调优与追溯。原文：Maximum angular step in degrees. The implementation snaps it to the signature sample grid and reports the actual step.",
};

export const statusNames: Record<string, string> = {
};
