// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'script.csharp': 'C# 脚本',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'script.csharp': '运行受信 C# 脚本：可读取类型化输入 a..h 与可选 OpenCV Mat 图像，写入 Output.Result/Number/Text/Boolean/Json/Image。输入图在克隆前检查像素预算；脚本通过 CreateMat/Track 创建的工作 Mat 会在成功、异常或超时后释放；输入列表、源码字节、输出字符串/JSON 与图像像素都有上限，Result 数值必须有限。运行时使用语法树拒绝部分 API，未列入禁用表的 API 仍可调用；循环和函数入口注入协作式预算。宿主可配置进程内或 WorkerProcess，随仓库提供的生产配置默认使用 WorkerProcess，也可被部署配置覆盖。两种模式都不是 OS 沙箱；导入含脚本的工作流需要审批。algorithmBackend=roslyn。',
};

export const parameterDescriptions: Record<string, string> = {
  'script.csharp.source': 'C# 脚本体。使用 Input.Number/Integer/Boolean/Text/Numbers/Points、Image（Mat）、Output.Result/Number/Text/Boolean/Json/Image、Log 与 Fail；顶层 return 在 Output.Result 未设置时作为 result。工作 Mat 请用 using 块或显式 Dispose；当前 Roslyn 脚本解析器不接受顶层 using var 声明。',
  'script.csharp.timeoutMs': '墙钟预算，在注入的循环/函数入口 tick 处检查。进程内模式无法中断不主动让出的原生 OpenCV 或 BCL 调用；WorkerProcess 另有可终止工作进程的 IPC 超时。',
  'script.csharp.maxTicks': '循环和函数入口的最大 tick 数；超出后脚本停止。',
  'script.csharp.maxOutputBytes': 'Output.Result/Text/Json 的最大 UTF-8 字节数；结构化数据必须是合法 JSON，Result 数值必须有限。',
  'script.csharp.maxImagePixels': '输入/输出 Mat 的最大像素数；输入在克隆前就检查预算，输出再检查一次。',
  'script.csharp.maxInputItems': 'NumberList/PointList/StringList 输入的最大项数；超限直接拒绝，不复制进脚本。',
  'script.csharp.maxSourceBytes': 'Roslyn 编译的最大 UTF-8 源码字节数；编译缓存为 64 条 LRU。',
};

export const statusNames: Record<string, string> = {
};
