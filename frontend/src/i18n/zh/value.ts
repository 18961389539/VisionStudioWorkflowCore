// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'value.number': '数值常量',
 'value.arithmetic': '数值运算',
 'value.range': '数值区间判断',
 'value.string': '字符串加工',
  'value.numberList': '数值列表',
 'value.statistics': '数值统计',
  'value.jsonBuild': 'JSON 组包',
  'value.jsonParse': 'JSON 解析',
  'value.counter': '跨轮计数',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'value.arithmetic': '对测量值做加、减、乘、除、幂、开方、绝对值、较小值、较大值或钳位。开方、绝对值和钳位只读 A。未知运算、除数为 0、负数开方或结果不是有限数时，节点直接失败。',
  "value.range": "对有限值做包含或不包含端点的区间判断。默认拒绝 min>max，boundOrderPolicy=swap 才使用排序后的窗口并在诊断中记录原始/有效边界。窗口内 deviation=0，窗外为有符号距离；clamped 是限制到窗口内的值，margin 是到最近边界的有符号距离。invert 只反转 pass。NaN 与正负无穷返回 valid=false 和诊断，不产生 pass 输出。",
  'value.numberList': '把最多 8 个标量测量值汇成一个数值列表，供数值统计等节点消费。只有已接线的输入会被收集（按 a..h 端口顺序），未接线视为“这一路没有值”而不是补 0 —— 补 0 会让均值、极差与 CP/CPK 静默失真。非有限值失败；一个都没接也会明确失败，而不是产出空列表。',
  'value.statistics': '对数值列表求 count/均值/标准差/min/max/中位数/极差/合计。偶数个样本的中位数取中间两值平均。启用规格上下限后再输出 cp=(USL-LSL)/(6σ)、cpk=min(USL-mean, mean-LSL)/(3σ) 与 pass（均值落在 [LSL, USL] 内），σ 口径与所选偏差口径一致；启用限值但 σ=0 时明确失败而不是返回无穷大。空列表与非有限值失败。',
  "value.number": "输出常量数值、整数端口和 isInteger，用于比较、算术与阈值。非有限值或超出有符号 64 位整数范围的值确定失败。enforceBounds 要求显式有限 min/max、min≤max，并且 boundsConfirmed=true；界面物化的 [0,0] 默认值不能当作已确认边界。包含 JSON 诊断。",
  'value.string': '对条码文本、OCR 文本、时间戳等字符串做加工，补齐此前只能原样转交下发的空白。接线：可选字符串输入 a/b/c/d 与可选数值输入 value；textValue 为结果，charCount 是 UTF-16 码元长度，truncated 表示子串被裁剪，numberValue 仅由"文本转数值"输出。模板模式用 {a}..{d}、{value} 与 {0}..{3} 组装，{{ 与 }} 输出字面花括号；拼接跳过空段；数值转文本用固定区域性的格式串；文本转数值按浮点规则严格解析，非数字与非有限值直接失败；截取越界自动裁剪并置 truncated；去空白、替换、补齐、大小写与求长度都作用于输入 a。查找内容为空、补齐字符不是单字符、占位符未知、数字格式非法都会明确失败；未接线的字符串输入按空串处理。',
  'value.jsonBuild': '把最多 6 个标量打包成一份 JSON：a..f 按 keys 指定的键名组装，数值/整数/布尔/文本各自保留 JSON 类型，图像、区域、检测列表一律拒绝（避免把内部字段整坨发出去）。适合"SN + OK/NG + X/Y + 时间戳"这类 device.writeVisionResult 表达不了的报文。键重复、超长、负载超 maxBytes 都直接失败。只做标量组包，嵌套结构请串两次 value.jsonParse/jsonBuild 或用 script.csharp。',
  'value.jsonParse': '按固定路径从 JSON 里取一个字段：$.a.b[0].c，空路径或 $ 取整份文档。对象/数组原样返回 JSON 文本（再串一个节点继续下钻），text/number/boolean 按所选类型返回。路径缺失默认硬失败（静默给 null 会在几轮之后才炸），required=false 时返回 found=false 交给 flow.if。负载超过 maxBytes 在解析前就拒绝。',
  'value.counter': '跨轮计数和良率统计。复位在计数之前生效。周期快照模式按工作流或单次运行隔离。按事件持久化模式需要连接 eventId，同一工作流和计数器内重复提交返回首次结果。',
};

export const parameterDescriptions: Record<string, string> = {
  'value.string.op': '严格按所选运算执行；未知运算直接失败，不做透传兜底。仅拼接、文本转数值需要 A；数值转文本需要 value 输入。',
  'value.string.template': '占位符 {a} {b} {c} {d} {value} 与序号别名 {0}..{3} 会被替换，{{ 和 }} 输出字面花括号。未知占位符、未闭合花括号、引用 {value} 却未接数值输入都会失败；未接线的字符串输入展开为空串。',
  'value.string.separator': '插入到 a、b、c、d 的非空段之间。空段被跳过；分隔符为空时直接相连。',
  'value.string.format': '使用固定区域性（invariant）的 .NET 数字格式串：0.### 去掉末尾零，F3 固定三位小数，D6 对整数补零。格式非法时失败。',
  'value.string.startIndex': '输入 a 的零基 UTF-16 下标。超出长度时裁剪到末尾并置 truncated=true。',
  'value.string.takeLength': '截取的 UTF-16 码元个数。0 表示取到结尾；超出剩余长度时裁剪并置 truncated=true。',
  'value.string.trimSide': '去除输入 a 哪一端的 Unicode 空白字符。',
  'value.string.find': '按字面量匹配；启用正则时作为 .NET 正则表达式。不能为空，最长 4096 个字符。',
  'value.string.replaceWith': '按字面量写入，不做 $1 捕获组展开；留空表示删除匹配内容。',
  'value.string.replaceAll': '关闭时只替换第一处匹配；开启时替换全部匹配。',
  'value.string.useRegex': '把查找内容当作 .NET 正则，固定 100 毫秒匹配超时。模式非法或超时都会失败。',
  'value.string.ignoreCase': '字面量与正则两种模式都按不区分大小写匹配。',
  'value.string.padWidth': '以 UTF-16 码元计的目标总长度。文本已达到或超过该长度时原样返回，绝不截断。',
  'value.string.padChar': '用于补齐的单个字符；长度不是 1 时失败。',
  'value.string.padSide': '补齐字符加在哪一端。',
  'value.string.maxLength': '结果字符串的 UTF-16 码元上限。超出时失败，而不是静默截断后存储。',
  'value.statistics.deviation': '标准差的分母：样本用 n-1（默认，适合测量样本），总体用 n（把列表当作全体）。',
  'value.statistics.enableLimits': '关闭时不输出 cp/cpk/pass，避免下游把“没有规格”误判成“合格”。',
  'value.statistics.lsl': '规格下限，必须严格小于规格上限。',
  'value.statistics.usl': '规格上限，必须严格大于规格下限。',
  'value.arithmetic.overflowPolicy': '结果非有限时的处理策略。',
  "value.range.boundPolicy": "inclusive 包含 min/max；exclusive 不包含端点，仅接受 min<value<max。",
  'value.arithmetic.onNonFinite': '算术结果非有限时：fail 终止流程；zero 输出 0 并置 isFinite=false。',
  'value.arithmetic.op': '加、减、乘、除、幂、较小值、较大值需要 A 和 B。平方根、绝对值和钳位只读 A。未知运算会失败。',
  'value.arithmetic.clampMin': '仅钳位运算使用的下限。下限大于上限时节点失败。',
  'value.arithmetic.clampMax': '仅钳位运算使用的上限。',
  "value.range.min": "有限下界。默认 min>max 直接失败，只有 boundOrderPolicy=swap 才交换并记录。",
  "value.range.max": "有限上界，必须不小于 min，除非显式选择 swap 策略。",
  "value.range.invert": "true 时只反转 pass；inside、deviation、clamped 和 margin 仍按原窗口计算。",
  "value.number.min": "显式包含端点的下界。enforceBounds 时必须提供并复核确认，不能依赖物化默认值。",
  "value.number.max": "显式包含端点的上界。enforceBounds 时必须提供、不小于 min 并复核确认。",
  "value.number.enforceBounds": "开启时要求显式有限 min/max 且 min≤max；界面物化的 [0,0] 默认值不能作为已确认边界。",
  "value.number.value": "位于有符号 64 位整数范围 [-9223372036854775808, 9223372036854775807] 内的有限常量；非有限值确定失败。",
  'value.number.rounding': '整数端口从 value 舍入的方式。',
  'value.jsonBuild.keys': '按端口顺序书写的键名，逗号分隔：第 1 个对应 a，第 2 个对应 b。空或 "-" 表示跳过该端口；数组模式下忽略。',
  'value.jsonBuild.mode': '对象是 MES/HTTP 端点期望的形态；数组保持端口顺序、丢掉键名，适合位置型协议。',
  'value.jsonBuild.pretty': '为日志和报告缩进。走传输时关掉：每分钟 60 件的线体上，每个空格都是字节。',
  'value.jsonBuild.maxBytes': '产出 UTF-8 载荷的硬上限。超出直接失败，而不是发一个接收端稍后才拒的半包。',
  'value.jsonParse.json': 'json 端口未连接时的备用载荷；连了端口以端口为准。',
  'value.jsonParse.path': '点号路径 + 可选 [n] 下标，例如 data.items[0].code。$ 或留空取整份文档。不支持通配与过滤：工业响应是"读"不是"查"。',
  'value.jsonParse.type': '自动按 JSON 原类型返回，对象/数组给回原始 JSON 文本（再解析一次）。强制 number/boolean 会尝试转换文本，转不了就失败。',
  'value.jsonParse.required': '路径缺失时：true 让整轮失败（默认，静默的 null 总在三个节点之后才爆）；false 返回 found=false 供 flow.if 分支。',
  'value.jsonParse.maxBytes': '解析前先拒绝超大载荷。100 MB 的错误页不该变成一次 JSON 解析尝试。',
  'value.counter.counterId': '计数器在本作用域内的名字。两个节点共用同一个 id 就共享状态——"连续 NG"与"班次总数"正是这样挂在同一条分支上的。',
  'value.counter.step': '每次执行加到 count 上的值；做剩余件数倒计时用 -1。',
  'value.counter.durability': '按事件持久化模式使用工作流作用域，要求接入稳定的业务事件 ID。调试运行只预演。',
  'value.counter.scope': '工作流作用域跨 run 累计，用于班次良率与连续 NG；run 作用域每轮重置，适合单件内的多次采样。',
  'value.counter.resetOnPass': 'pass 为真时清零，并把这次执行算作第 1 件。这是连续 NG 计数器的复位点。',
  'value.counter.resetOnFail': 'pass 为假时清零，并把这次执行算作第 1 件。用于连续 OK / 无故障连击。',
  "value.jsonBuild.emptyPolicy": "执行器读取该参数，用于调优与追溯。原文：compact omits unconnected ports; preserveNull emits null placeholders so fieldCount equals the six-slot array length.",
  "value.numberList.expectedCount": "执行器读取该参数，用于调优与追溯。原文：When non-zero, require exactly this many connected finite samples; bit 0..7 in portMask identifies a..h.",
  "value.jsonParse.source": "执行器读取该参数，用于调优与追溯。原文：auto fails when document and json are both connected; otherwise it prefers document, then json, then the parameter. Diagnostics record the actual source.",
  "value.jsonParse.maxDepth": "执行器读取该参数，用于调优与追溯。原文：Maximum object/array nesting depth. Exceeding it terminates parsing with errorCode=maxDepthExceeded.",
  "value.jsonParse.duplicatePropertyPolicy": "执行器读取该参数，用于调优与追溯。原文：How repeated object property names are handled. fail terminates parsing with errorCode=duplicateKey; first/last select that occurrence.",
  "value.range.boundOrderPolicy": "默认 fail 拒绝 min>max；swap 使用排序后的窗口，并在诊断中记录原始边界和有效边界。",
  "value.counter.resetScope": "streak 只清计数，保留 total/passCount/failCount；all 在计数前清除全部统计。新定义的目录默认值为 streak；历史定义缺省该键时按 all 处理。",
  "value.counter.flushOnRunEnd": "执行器读取该参数，用于调优与追溯。原文：Snapshot mode flushes before reporting success and emits lastSnapshotCount plus snapshotPersisted. A flush failure reports snapshotPersisted=false, keeps lastSnapshotCount at the previous durable value and never claims the new count was persisted; durable debug previews never flush or commit.",
  "value.statistics.capabilityMethod": "执行器读取该参数，用于调优与追溯。原文：within emits cp/cpk using the selected standard deviation; overall emits pp/ppk using the whole-batch population deviation.",
  "value.statistics.passPolicy": "执行器读取该参数，用于调优与追溯。原文：Default allSamples fails if any sample is outside LSL/USL, even when the mean is inside.",
  "value.statistics.cpkMin": "执行器读取该参数，用于调优与追溯。原文：Minimum cpk or ppk required by passPolicy=cpkMin.",
  "value.string.emptyPolicy": "执行器读取该参数，用于调优与追溯。原文：preserve prevents positional fields from shifting; unconnected ports are still omitted.",
  "value.number.boundsConfirmed": "复核 min/max 后的作者确认。合法边界必须有限且在有符号 64 位整数范围内，界面默认值不算确认。",
};

export const statusNames: Record<string, string> = {
};
