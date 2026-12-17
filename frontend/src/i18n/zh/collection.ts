// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'collection.detections.filter': '筛选检测目标',
 'collection.detections.sort': '目标排序',
  'collection.detections.at': '按索引提取目标',
 'collection.detections.count': '目标计数',
 'collection.detectionNumbers': '检测数值列',
  'collection.detectionPoints': '检测点集',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
  'zeroHeightSkipped': '零高跳过数',
  'fieldUnit': '字段量纲',
  'listSource': '列表来源',
  'sourceIndices': '来源索引列表',
};

export const descriptions: Record<string, string> = {
  'collection.detections.sort': '按最多三级字段重排检测目标，并按新顺序从 0 重写索引。字段相同的目标保留输入顺序；缺少置信度或类别的目标在升序和降序中都排在最后。保留前 N 个为 0 时不截断。inputCount 和 truncated 只反映本节点的输入和截断，需另行连接上游截断标志以判断数据是否完整。',
  "collection.detections.count": "返回 DetectionList 的条目数、isEmpty 与 JSON 诊断。每次调用都执行 O(n) 全量校验，检查每个检测的有限几何和测量值后再计数，不使用缓存长度；因此结果反映当前列表内容而非仅反映列表容量。",
  'collection.detections.at': '按索引提取一个检测目标，输出标量与几何；可选整数索引输入（例如来自循环）会覆盖参数，索引越界时 found=false。listCount 报告输入列表长度，hasConfidence/hasClassId 区分字段缺失与目标未命中，sourceIndex 回传目标经上游排序/筛选前的原始索引（未命中为 -1）。',
  'collection.detections.filter': '按面积、圆度、可选置信度和类别筛选检测列表，输出保留/剔除数量与诊断。',
  'collection.detectionNumbers': '从检测列表取一列数值（x/y/宽高/面积/周长/圆度/置信度/类别/序号/宽高比）转成数值列表，交给数值统计节点做批次分布分析。fieldUnit 输出所选字段的量纲（px、px^2、ratio、classId、index），listSource 标明列表来自 detections 端口，防止不同量纲或不同来源的列混用；sourceIndices 以可接线的数值列表给出每个输出值对应的源索引（sourceIndicesJson 保留 JSON 形式）。可选列（置信度、类别）缺失时计入 skipped 而不是当 0；宽高比 aspectRatio=width/height，height=0 时无定义，计入 skipped 与 zeroHeightSkipped；requireComplete=true 时任何被跳过的条目都会直接失败并指出首个缺失检测，避免统计静默漏项；出现非有限值直接失败。',
  'collection.detectionPoints': '把各检测目标的中心收集为点集，交给点集拟合节点使用。点保持图像像素坐标与检测列表的坐标系。',
};

export const parameterDescriptions: Record<string, string> = {
  'collection.detectionNumbers.field': '要提取的逐检测数值列；可选列缺失时计入 skipped，而不是当 0 参与统计。宽高比 aspectRatio 为检测矩形的 width/height，height=0 时计入 skipped 与 zeroHeightSkipped。',
  'collection.detectionNumbers.requireComplete': '开启后要求所选字段在每个检测上都有值：缺失置信度/类别或宽高比零高都会直接失败并给出首个问题检测的索引，避免统计悄悄漏掉条目。默认关闭保持旧配方行为。',
  'collection.detections.sort.sortBy': '第一排序字段。可按面积、X、Y、圆度、周长、置信度、类别、宽度或高度排序。缺少置信度或类别的目标排在最后。',
  'collection.detections.sort.descending': '开启时该字段大值在前。按从左到右或从上到下排列时请关闭。',
  'collection.detections.sort.sortBy2': '第一字段相同后再按此字段排序。选“无”则忽略。',
  'collection.detections.sort.descending2': '第二字段是否降序。',
  'collection.detections.sort.sortBy3': '前两个字段都相同后再按此字段排序。选“无”则忽略。',
  'collection.detections.sort.descending3': '第三字段是否降序。',
  'collection.detections.sort.topN': '排序后只保留前 N 个并重新编号。0 表示不截断。',
  'collection.detections.at.index': '未连接 index 输入时使用的零基检测索引；可由循环的整数端口覆盖。越界 found=false。',
  'collection.detections.filter.minArea': '检测面积闭区间下限（像素）。',
  'collection.detections.filter.maxArea': '检测面积闭区间上限，须 ≥ minArea。',
  'collection.detections.filter.minCircularity': '圆度闭区间下限（0..1）。',
  'collection.detections.filter.maxCircularity': '圆度闭区间上限，须 ≥ minCircularity。',
  'collection.detections.filter.minConfidence': '置信度下限；无置信度的检测在 >0 时被拒。',
  'collection.detections.filter.classId': '仅保留该 classId；-1 保留全部。',
  "collection.detections.count.emptyPolicy": "DetectionList 为空时：zero 返回 count=0、isEmpty=true；fail 停止执行。计数前始终执行 O(n) 全量几何与测量校验。",
  'collection.detections.filter.emptyPolicy': '筛选后没有目标时的处理方式。',
};

export const statusNames: Record<string, string> = {
};
