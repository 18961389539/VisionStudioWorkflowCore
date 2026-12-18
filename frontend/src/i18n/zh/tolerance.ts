// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'tolerance.datum': '基准坐标系（A + B 投影）',
 'tolerance.position': '真实位置度',
 'tolerance.runout': '圆跳动 / 全跳动',
  'tolerance.profile': '轮廓度',
  'tolerance.stackup': '公差叠加',
  'tolerance.drf': '双基准基准系（A|B 交点）',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'tolerance.datum': '用基准 A 线 + 可选基准 B 点建立二维基准坐标系：原点是 B 在 A 上的投影（无 B 时取线中点），X 轴沿 A 并可翻转。输出 pose/origin/axisAngleDeg，可直接接 tolerance.position、tolerance.runout 以及需要 Pose2D 的 coordinate.* 节点。secondaryOffset 是 B 到基准 A 的有符号垂距（正值 = 轴 +90° 法向一侧，右向轴即图像下方），也就是基准要素本身形状误差带来的固定偏置。单位完全跟随输入坐标，节点不做换算。零长度线、非法单位标注直接报错。仅平面（2D）基准。',
  'tolerance.position': '真实位置度：被测要素中心相对基准系里的基本尺寸，输出图纸标注的 Ø 偏差。接线：point 或 circle 二选一（同时接或都不接都报错），可选 datum（来自 tolerance.datum，缺省用图像坐标原点）；circle 的直径可作为 MMC 用的实测尺寸，size 端口会覆盖它。输出 deviationX/deviationY（基准坐标）、radialDeviation、diametralDeviation（2×径向，图纸值）、positionDeviation 与 utilization（SPC 用）。支持 Ø 圆形公差带与 ±X/±Y 矩形公差带；MMC 补偿按孔/轴方向自动取正，缺实测尺寸时直接报错而不是静默不计补偿。公差填 0 表示关闭判定。仅平面（2D）位置度。',
  'tolerance.runout': '圆跳动 / 全跳动：在基准坐标系里取采样点读数的极差（FIM = 最大读数 − 最小读数）。接线：samples 点列 + datum 基准位姿（都是必需）。radial 模式量到基准轴的距离（圆柱面），axial 模式量沿基准轴的坐标（端面）。输出 runout、min/max/mean 读数、最高/最低点（radial 模式还输出角度）与 coverageDeg。样本少于 3 个或角度覆盖不足返回 found=false。基准轴是二维投影，主轴倾斜与轴线直线度不在模型内。',
  'tolerance.profile': '轮廓度：逐点算实测轮廓到理论轮廓的有符号法向距离。直线正值在 +90° 法向侧（右向线的图像下方），圆正值在圆外。双侧模式取 max−min（公差带总宽）；单侧外侧/内侧只取允许侧，且有任何点跨到另一侧就判不合格并在 crossedSampleCount 里写明——这是计量室的口径。少于 3 个样本返回 found=false。单位跟随输入坐标，理论轮廓必须是图纸值而不是金标件拟合值。',
  "tolerance.stackup": "按最坏情况、独立/相关 RSS 或蒙特卡洛合并一维尺寸链，报告极限模型、目标判定值、裕量与单位。correlationsJson 支持完整 n×n 矩阵或 {i,j,rho} 对（对称、对角为 1、半正定）：启用后 rssVariance=ΣΣρ_ijσ_iσ_j、limitModel=correlatedThreeSigmaWithMeanShift，蒙特卡洛用确定性种子抽取联合正态并给出置信分位。unit 必填非空且长度 1..16，数值按原值使用不做换算；输出 contributionsJson 的每个贡献项带 schemaVersion=1 和 unit，contributionSchemaVersion 同步输出版本。RSS/蒙特卡洛把完整公差宽度视为六西格玛，非对称 plus/minus 会移动分布中心；必须声明 assumeSixSigma 且具备 assumeIndependent 或非零相关矩阵，否则只报告数值，withinTolerance=false、evaluationState=not-evaluated、reason=assumptions-undeclared。",
  'tolerance.drf': '双基准基准系：A|B 交点作原点，输出基准正交误差与位姿。',
};

export const parameterDescriptions: Record<string, string> = {
  'tolerance.datum.datumName': '写进 datumJson、叠加层与报表的基准标号，图纸常用 A/B/C。',
  'tolerance.datum.flipAxis': '把 +X 方向反过来。拟合直线本身没有极性，图纸 X 轴方向相反时打开它。',
  'tolerance.datum.unit': '仅作标注，不做换算（1..16 字符）。上游坐标已标定成 mm 时填 mm，报表与追溯记录才对得上。',
  'tolerance.position.basicX': '沿基准 X 轴的框式基本尺寸。基本尺寸是理论精确值，本身不带公差。',
  'tolerance.position.basicY': '沿基准 Y 轴的框式基本尺寸。',
  'tolerance.position.zoneType': '孔/轴位置度通常用圆形公差带，实测值按 2×径向误差报；矩形带则逐轴对各自的半宽判定。',
  'tolerance.position.diameterTolerance': '圆形公差带的直径，即框格里的 Ø 值。填 0 关闭判定，utilization 输出 0。',
  'tolerance.position.toleranceX': '矩形公差带在 X 向的半宽。填 0 表示该轴不参与判定。',
  'tolerance.position.toleranceY': '矩形公差带在 Y 向的半宽。填 0 表示该轴不参与判定。',
  'tolerance.position.mmcBonus': '把最大实体补偿（实测尺寸相对 MMC 的偏离量）加到公差上。需要实测尺寸：size 端口或 circle 输入。',
  'tolerance.position.mmcSize': '最大实体状态下的要素尺寸：孔取最小允许直径，轴取最大允许直径。开启补偿时必须 > 0。',
  'tolerance.position.featureType': '决定补偿方向：孔越大于 MMC 补偿越多，轴越小于 MMC 补偿越多。',
  'tolerance.position.unit': '仅作标注，不做换算（1..16 字符）。上游坐标已标定时填 mm。',
  'tolerance.runout.mode': 'radial 量到基准轴的距离，对应圆柱面圆跳动；axial 量沿基准轴的坐标，对应端面全跳动。',
  'tolerance.runout.tolerance': '允许的最大读数差（FIM = 最大读数 − 最小读数）。填 0 关闭判定。',
  'tolerance.runout.minCoverageDeg': '仅 radial 模式：采样弧段覆盖角小于该值时判为无效。覆盖角 = 360° − 最大角度缺口；填 0 关闭。只测半圈的跳动永远看起来比实际好。',
  'tolerance.runout.unit': '仅作标注，不做换算（1..16 字符）。上游坐标已标定时填 mm。',
  'tolerance.profile.mode': '双侧报的是 max−min 的整条带宽；单侧只报允许侧，并且任一点跨到另一侧即判不合格。',
  'tolerance.profile.tolerance': '轮廓度公差带的**总宽**（框格里的那个值）。填 0 关闭判定；节点不输出利用率，直接比较 profile。',
  "tolerance.stackup.contributionsJson": "输入尺寸链数组，每项为 {name, nominal, plus, minus, sign}；plus/minus 为非负幅度，sign=+1 为增环、-1 为减环。端口 a..f 覆盖前六项名义值。输出 contributionsJson 的每个贡献项带 schemaVersion=1 和 unit。",
  "tolerance.stackup.method": "worstCase 合并全部有符号公差边界；rss 把完整公差宽度视为六西格玛并使用独立方差或相关矩阵；monteCarlo 抽取联合正态并输出置信分位。非对称 plus/minus 会移动分布中心。",
  "tolerance.stackup.gateMode": "nominal 只检查尺寸链闭合值；interval 要求计算上下限都落在目标公差内。",
  "tolerance.stackup.targetNominal": "验收区间中心，0 也是合法目标值。",
  "tolerance.stackup.tolerance": "相对目标值的允许绝对偏差，0 关闭门限。",
  "tolerance.stackup.unit": "输入使用的非空单位，长度 1..16。数值按原值使用，空单位被拒绝，不做隐式换算。",
  'tolerance.drf.datumName': '写进 datumJson 与叠加层的基准标签，如 A|B。',
  'tolerance.drf.maxOrthogonalityErrorDeg': '次基准与主基准偏离 90° 的上限。0 关闭。',
  'tolerance.drf.flipAxis': '反转 +X 方向：拟合线本身没有极性。',
  'tolerance.drf.unit': '仅作标签，不做换算。',
  "tolerance.runout.maxAngularGapDeg": "执行器读取该参数，用于调优与追溯。原文：Independent limit on the largest gap between adjacent samples, so total coverage cannot hide one large unsampled arc.",
  "tolerance.runout.minAxialSamples": "执行器读取该参数，用于调优与追溯。原文：Axial mode only: minimum sample count; concentrated sparse sampling cannot pass.",
  "tolerance.runout.minAxialSpan": "执行器读取该参数，用于调优与追溯。原文：Axial mode only: minimum max(reading)-min(reading) span. 0 disables the span check.",
  "tolerance.datum.maxFitRms": "执行器读取该参数，用于调优与追溯。原文：Optional quality threshold for the primary datum line fit supplied on quality. Exceeding it sets datumQuality=insufficient; without quality evidence datumQuality stays unknown.",
  "tolerance.datum.minSupportLength": "执行器读取该参数，用于调优与追溯。原文：Optional minimum supporting length of the primary datum fit. A short datum line cannot localize the frame reliably, so datumQuality becomes insufficient.",
  "tolerance.datum.allowOriginExtrapolation": "执行器读取该参数，用于调优与追溯。原文：When false, the projected origin must lie within the measured primary support; outside it datumValid=false with outsideSupport=true unless explicitly allowed.",
  "tolerance.drf.maxConditionNumber": "执行器读取该参数，用于调优与追溯。原文：Condition number of the A|B intersection (1/|sin theta|). Near-parallel datums amplify direction noise into the origin; exceeding the limit sets originUnreliable=true and datumValid=false.",
  "tolerance.drf.maxIntersectionDistance": "执行器读取该参数，用于调优与追溯。原文：Allowed distance from the computed intersection to the nearest measured datum segment. Exceeding it means the origin is an extrapolation and sets originUnreliable=true.",
  "tolerance.drf.allowOriginExtrapolation": "执行器读取该参数，用于调优与追溯。原文：When false, an intersection outside both measured datum segments sets originWithinMeasuredSegments=false and datumValid=false unless explicitly allowed.",
  "tolerance.profile.measurementOnly": "执行器读取该参数，用于调优与追溯。原文：Required when tolerance=0. Makes report-only usage explicit so a recipe that forgot the tolerance cannot be mistaken for a PASS.",
  "tolerance.profile.unit": "执行器读取该参数，用于调优与追溯。原文：Label only, no conversion (1..16 chars). px reports calibrationSource=pixel-uncalibrated; any other label reports declared-unit.",
  "tolerance.stackup.assumeIndependent": "声明各贡献项统计独立。未提供非零相关矩阵时 RSS/MC 结果要用于放行必须开启；与相关矩阵互斥。",
  "tolerance.stackup.assumeSixSigma": "声明每个完整公差宽度等于六西格玛，即每侧三西格玛。RSS/MC 结果要用于放行必须开启。",
  "tolerance.stackup.correlationsJson": "贡献项间的相关系数，顺序与 contributionsJson 一致。支持完整 n×n 矩阵或 {i,j,rho} 稀疏对；对角为 1、范围 -1..1、对称且半正定；非零非对角项替代独立假设（assumeIndependent 必须为 false）。单位矩阵视为独立。",
  "tolerance.stackup.monteCarloSamples": "method=monteCarlo 的确定性联合正态样本数，输出 monteCarloMean/StdDev 与 confidenceLevel 对应的经验上下分位。",
  "tolerance.stackup.monteCarloSeed": "确定性随机种子（xorshift + Box-Muller），相同输入与种子必得相同分位结果。",
  "tolerance.stackup.confidenceLevel": "蒙特卡洛经验区间的双侧覆盖率：下分位 (1-c)/2，上分位 1-(1-c)/2。",
  "tolerance.position.measurementOnly": "执行器读取该参数，用于调优与追溯。原文：Required when every tolerance axis is 0. Makes 'no gate' an explicit decision instead of an accidental pass; withinTolerance stays false.",
  "tolerance.position.requireDatum": "执行器读取该参数，用于调优与追溯。原文：Fail with found=false / reason=datum-required when no datum Pose2D is wired. Use for release and SPC flows.",
  "tolerance.position.requireCalibratedUnit": "执行器读取该参数，用于调优与追溯。原文：Fail with found=false / reason=unit-not-calibrated when unit is px. Use when the result is a physical tolerance decision.",
};

export const statusNames: Record<string, string> = {
};
