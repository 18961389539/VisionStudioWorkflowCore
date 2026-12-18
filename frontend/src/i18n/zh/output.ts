// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'output.database': '结果落库',
  'output.saveImage': '保存图像',
 'output.exportResult': '导出结果',
 'output.httpRequest': 'HTTP 请求',
  'output.notify': '发送告警通知',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'output.saveImage': '支持连续图像归档：时间戳/模板/固定命名、按日期与 OK/NG 分类、同名报错/覆盖/另存/跳过。path/partId 可动态接入，sequence 来自上游，runId 使用本次流程运行标识。临时文件先刷盘再原子发布，published/persisted 区分重命名可见与内容持久化；saved=false 时通过 reason 区分跳过原因。旧流程保留固定路径与覆盖语义。',
  'output.exportResult': '将结果写为 JSON 或 CSV，支持编码、换行、创建目录、文件冲突策略和原子写入。临时文件先刷盘再重命名，persisted/published 区分持久化与发布。',
  'output.httpRequest': '支持动态 url、body 原文或 value JSON 输入及幂等键。GET/HEAD 默认可按 retries 重试；写请求须显式开启并提供幂等键才重试，未开启时抑制重试并报告诊断。服务端必须支持幂等去重。总截止时间限制全部尝试，429 的 Retry-After 会在有界范围内采用。请求/响应均有大小上限，非 2xx 最终使节点失败。',
  'output.database': '将输入结果写入宿主存储。同一数据集内，幂等键标识一次业务操作，重试复用首次记录。业务键或结果内容不一致时，可选择告警后复用或报错。告警会输出幂等冲突标志。业务键可重复，用于按产品或批次查询。留空幂等键时每次追加。也可连接 batch（Json 数组，元素为 {value,key} 对象）：节点先完成全部校验与序列化，再一次性调用 AppendBatchAsync，Sqlite 在单个事务中提交整批，任一条失败整批回滚。批量模式拒绝节点级 key/idempotencyKey，输出 recordIds 与 batchCount。',
  'output.notify': '把告警送出流程：Webhook（结构化 JSON POST）、企业微信群机器人（文本）、SMTP 邮件。接了 value 会一并序列化进 webhook 载荷（图像降级成宽高）。只对可恢复错误重试（超时/连接失败/5xx），4xx 立即失败；默认发不出去就让流程失败——静默成功会让"告警已上报"变成假象。每条告警带稳定 notificationId，接收方可对超时重试去重；显式 ID 在本进程已送达时按配置跳过。响应体按 maxResponseBytes 有界读取并标记 responseTruncated。凭据只从服务端 credentialRef 读取，配方不保存明文；webhook/企业微信/SMTP 目的地逐跳做 egress 校验，跨主机重定向被拒绝，SMTP TLS 不能静默关闭。本节点声明外部副作用，调试运行需要审批。',
};

export const parameterDescriptions: Record<string, string> = {
  'output.database.dataset': '逻辑数据集名，用于分组记录（如 caliper-width、ng-parts）；最长 96 字符。',
  'output.database.key': '可选业务键（产品序列号、批次号），便于按件追溯；key 端口接线时覆盖此参数，最长 256 字符。',
  'output.database.idempotencyKey': '可选，最长 256 字符，接线优先。在同一数据集内，同一次业务操作的重试复用同一幂等键，返回首次落库的记录；新操作使用新键。留空时每次追加。',
  'output.database.idempotencyConflictPolicy': '仅在提供幂等键时生效。默认复用首条记录。选择告警或报错时，会比对规范化后的业务键和序列化后的完整结果。',
  'output.database.maxPayloadBytes': '超过上限直接拒绝写入，而不是截断后落库；批量模式下按每条记录生效。',
  'output.database.maxBatchRecords': '单次 batch 输入允许的最大记录数；超过时在写入前失败。',
  'output.database.timeoutMs': '写入结果记录的总超时时间（毫秒，含重试）。',
  'output.database.retryPolicy': '瞬时存储故障的重试策略。仅在提供幂等键时生效；空幂等键和批量写入会抑制自动重试。',
  'output.exportResult.conflictPolicy': '失败：拒绝已有文件；覆盖：原子替换；后缀：按 _1、_2 等生成不冲突的文件名。',
  'output.saveImage.format': '按扩展名选择编码，或指定 PNG/JPEG/BMP；指定格式必须与文件扩展名一致。',
  'output.saveImage.pixelPolicy': '写出前按所选位深做饱和转换，不做灰度归一化。',
  'output.saveImage.failOnEmpty': '启用时空图像报错；关闭时跳过写出并返回 saved=false。',
  'output.httpRequest.retries': 'GET/HEAD 对传输错误、超时、5xx、408、429 的额外尝试次数。POST/PUT/DELETE 默认不重试；须显式启用并提供幂等键。',
  'output.httpRequest.retryDelayMs': '重试间隔基数，实际等待随尝试次数线性增加。',
  'output.saveImage.path': '基础文件路径，扩展名决定编码；path 接线优先。时间戳或模板模式会替换文件名部分，目录作为归档根目录。',
  'output.exportResult.maxBytes': '序列化载荷字节上限，超限则写入前失败。',
  'output.httpRequest.url': '绝对 http/https 地址，url 接线优先于此参数。',
  'output.httpRequest.method': 'HTTP 方法：GET/POST/PUT/DELETE/HEAD。GET/HEAD 不接受正文输入。',
  'output.httpRequest.body': 'body 输入发送原文；value 输入序列化为 JSON 并使用 application/json。二者不能同时连接，接线优先于此参数。GET/HEAD 不发送正文。',
  'output.httpRequest.contentType': 'body 原文的 Content-Type；value 接线时自动使用 application/json。',
  'output.httpRequest.maxResponseBytes': '保留的最大响应字节数。',
  'output.exportResult.path': '序列化结果的绝对或主机相对路径。',
  'output.exportResult.format': '序列化格式：缩进 JSON 或带引号 CSV 行。',
  'output.exportResult.overwrite': '目标已存在时覆盖而非失败。',
  'output.exportResult.pretty': 'format=json 时美化缩进。',
  'output.exportResult.encoding': '文件导出文本编码。',
  'output.saveImage.jpegQuality': '保存 .jpg/.jpeg 时的 JPEG 质量。',
  'output.httpRequest.timeoutMs': '每次尝试的超时时间（毫秒），不是包含全部重试的总时限；流程取消会终止请求。',
  'output.httpRequest.totalTimeoutMs': '跨全部尝试的总截止时间。用尽后不再开始新的尝试，并在诊断中置 deadlineExceeded；0 关闭总截止时间。',
  'output.httpRequest.followRedirects': '为真时跟随 HTTP 重定向。',
  'output.exportResult.createDirectories': '导出前创建缺失的父目录。',
  'output.exportResult.appendNewline': '文本导出确保以换行结尾。',
  'output.exportResult.newline': '文本导出的换行风格。',
  'output.exportResult.diagnosticsLevel': '诊断 JSON 的详细程度。',
  'output.exportResult.retryPolicy': '首次 IO/超时软失败时的重试策略；不掩盖硬校验失败。',
  'output.httpRequest.diagnosticsLevel': '诊断 JSON 的详细程度。',
  'output.saveImage.createDirectories': '保存前创建缺失的父目录。',
  'output.saveImage.pngCompression': '保存 .png 时的压缩级别 0..9。',
  'output.saveImage.colorMode': '编码前的可选颜色转换。',
  'output.saveImage.maxWidth': '可选最大宽度；超限直接失败而不静默缩放，0 为关闭。',
  'output.saveImage.maxHeight': '可选最大高度；超限直接失败，0 为关闭。',
  'output.saveImage.diagnosticsLevel': '诊断 JSON 的详细程度。',
  'output.httpRequest.maxRequestBytes': '发送前按 UTF-8 字节数校验，超限则拒绝发送。',
  'output.httpRequest.retryWriteRequests': '启用且 retries>0 时必须提供幂等键；重试期间保持同一键。服务端需实现 Idempotency-Key 去重，不能保证不支持此协议的服务只执行一次。',
  'output.httpRequest.idempotencyKey': 'idempotencyKey 接线优先；最多 256 个无空格的可打印 ASCII 字符。应使用每件产品/业务操作的稳定唯一编号；同次重试复用，不同操作使用不同键。',
  'output.saveImage.namingMode': '新节点默认用基础名加本机时间戳与保存标识，便于连续保存。旧流程缺省保留固定文件名；重试复用同一保存标识。',
  'output.saveImage.filenameTemplate': '不含目录和扩展名。支持 {timestamp}/{date}/{runId}/{saveId}/{nodeId}/{result}/{partId}/{sequence}；result 需 pass，sequence 需非负整数输入并至少补齐 6 位。',
  'output.saveImage.partId': '仅模板使用 {partId} 时生效，partId 接线优先。非法文件名字符会替换并加内容指纹，避免不同标识被清洗成同名文件。',
  'output.saveImage.splitByDate': '按运行主机本地时间追加 yyyy-MM-dd 目录；与结果分类组合时目录为 日期/OK 或 日期/NG。',
  'output.saveImage.resultMode': '分类和筛选需连接 pass。只保存 OK/NG 时也放入对应结果目录；被筛掉的图像返回 saved=false，不编码、不创建文件或目录。',
  'output.saveImage.conflictPolicy': '另存时追加唯一标识，不自行维护全局流水号。文件发布时再次原子判断冲突；仅显式覆盖会替换已有文件。',
  'output.saveImage.overwrite': '旧流程覆盖别名；缺少 conflictPolicy 时兼容。新配置仅使用同名文件处理策略。',
  'output.saveImage.retryPolicy': '仅对原子发布前的临时文件写入与文件发布 IO 错误进行有限重试；编码、目录创建和参数错误直接报错。',
  'output.notify.channel': 'Webhook 给 MES 或自建告警平台，企业微信给值班群，SMTP 给质量/设备部门留书面记录。',
  'output.notify.url': 'http/https 绝对地址。连了 url 端口以端口为准，地址可以来自配方或设备标签。含 token 的地址优先用服务端 credentialRef：配方只保存凭据名。',
  'output.notify.credentialRef': '宿主凭据库中的通知凭据名。Webhook/企业微信凭据提供地址，SMTP 凭据提供用户名和密码；配方、导出和 API 读取都不含明文，凭据缺失时失败关闭。',
  'output.notify.allowInlineUrlCredential': '默认关闭：地址带 user-info 或 key/token/api_key/signature 等令牌参数时，必须改用 credentialRef 才能发送。只对审计过的旧端点开启。',
  'output.notify.subject': '通知首行与邮件主题。写短一点：值班工程师是在锁屏上读这一行的。',
  'output.notify.message': '正文。连了 message 端口以端口为准；正文为空但有 value 输入时仍会带上序列化后的值。',
  'output.notify.failOnError': '发不出去就让流程失败（默认）。静默成功会把"告警已发送"变成一句假话，往往到事后追责才发现没人收到。',
  'output.notify.timeoutMs': '单次尝试超时。通知永远不能拖住产线：请显著小于节拍时间。',
  'output.notify.retries': '只对可恢复失败重试（超时、连接失败、5xx）。4xx 是配置错误，重试只会把一次错配置刷成 N 条重复告警。',
  'output.notify.retryDelayMs': '两次尝试之间的等待，给短暂不可用的端点一点恢复时间。',
  'output.notify.maxPayloadBytes': '发送前拒绝超大通知。企业微信 text 另有 2048 字节上限，超长会截断并把 truncated 置真。',
  'output.notify.maxResponseBytes': '最多读取这么多字节的响应；更大的远端响应会被截断并把 responseTruncated 置真，而不是无界缓冲。',
  'output.notify.notificationId': '每条告警的稳定 ID，随 X-Notification-Id 请求头和 webhook JSON 发送，接收方据此对"响应超时但实际已送达"的重试去重。接线优先。',
  'output.notify.deduplicate': '开启时，本宿主进程已成功送达的显式 notificationId 会在一小时内跳过发送并把 deduplicated 置真；自动生成的 ID 只发送、不抑制发送。',
  'output.notify.allowPrivateNetwork': '默认关闭：webhook/企业微信/SMTP 目的地解析到回环、链路本地、私有、CGNAT 或元数据地址时拒绝发送。只对审计过的隔离产线网络开启。',
  'output.notify.smtpHost': '邮件服务器主机名或 IP。',
  'output.notify.smtpPort': '提交端口：587 配 STARTTLS 最常用，465 是隐式 TLS。',
  'output.notify.smtpFrom': '发件地址。很多服务器拒绝与认证账号不一致的发件人。',
  'output.notify.smtpTo': '收件人，逗号或分号分隔。',
  'output.notify.smtpUser': '登录名。只有厂内匿名中继才留空。填写用户名时必须使用 credentialRef，配方中的明文密码不再读取。',
  'output.notify.smtpSsl': '启用 TLS。关闭必须同时开启 allowInsecureSmtp，否则直接拒绝。',
  'output.notify.allowInsecureSmtp': '显式允许 smtpSsl=false。明文 SMTP 会把凭据和邮件内容暴露在网络上，只对审计过的本地中继开启。',
  'output.notify.source': '只对 Webhook 生效：这个值会原样写进 webhook JSON 的 source 字段，接收方据此按线体、工位或产品过滤。企业微信与 SMTP 忽略它。',
  "output.httpRequest.allowPrivateNetwork": "执行器读取该参数，用于调优与追溯。原文：Read by the executor; exposed for tuning and traceability.",
};

export const statusNames: Record<string, string> = {
};
