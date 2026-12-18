// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsOutput: Record<string, Record<string, Record<string, string>>> = {
  'output.database': {
    'idempotencyConflictPolicy': {
      'reuse': '复用首条记录',
      'warn': '告警后复用',
      'fail': '冲突时报错',
    },
    'retryPolicy': {
      'backoff': '退避',
      'none': '无',
      'once': '一次',
    },
  },
  'output.exportResult': {
    'conflictPolicy': {
      'fail': '失败',
      'overwrite': '覆盖',
      'suffix': '后缀',
    },
    'diagnosticsLevel': {
      'minimal': '最小',
      'standard': '标准',
      'verbose': '详细',
    },
    'encoding': {
      'utf8': 'UTF-8 编码',
      'utf8bom': 'UTF-8 BOM 编码',
    },
    'format': {
      'csv': 'CSV 数据',
      'json': 'JSON 数据',
    },
    'newline': {
      'crlf': 'CRLF 换行',
      'lf': 'LF 换行',
    },
    'retryPolicy': {
      'backoff': '退避',
      'none': '无',
      'once': '一次',
    },
  },
  "output.httpRequest": {
    "diagnosticsLevel": {
      "minimal": "最小",
      "standard": "标准",
      "verbose": "详细",
    },
    "method": {
      "DELETE": "DELETE 请求",
      "GET": "GET 请求",
      "HEAD": "HEAD 请求",
      "POST": "POST 请求",
      "PUT": "PUT 请求",
      "PATCH": "选项：PATCH",
    },
    "retryPolicy": {
      "backoff": "退避",
      "none": "无",
      "once": "一次",
    },
  },
  'output.notify': {
    'channel': {
      'smtp': 'SMTP 邮件',
      'webhook': 'Webhook（结构化 JSON POST）',
      'wecom': '企业微信群机器人（文本）',
    },
    'retryPolicy': {
      'backoff': '退避',
      'none': '无',
      'once': '一次',
    },
  },
  'output.saveImage': {
    'colorMode': {
      'asIs': '保持原样',
      'bgr': '强制 BGR',
      'gray': '强制灰度',
    },
    'conflictPolicy': {
      'fail': '报错',
      'overwrite': '显式覆盖',
      'skip': '跳过',
      'suffix': '另存唯一文件',
    },
    'diagnosticsLevel': {
      'minimal': '最小',
      'standard': '标准',
      'verbose': '详细',
    },
    'format': {
      'auto': '按扩展名',
      'bmp': 'BMP 格式',
      'jpeg': 'JPEG 格式',
      'png': 'PNG 格式',
    },
    'namingMode': {
      'fixed': '固定文件名',
      'template': '文件名模板',
      'timestamp': '时间戳与唯一标识',
    },
    'pixelPolicy': {
      'asIs': '保持原样',
      'u16': '16 位',
      'u8': '8 位',
    },
    'resultMode': {
      'all': '全部保存，不分结果目录',
      'byResult': '全部保存，分 OK/NG 目录',
      'ngOnly': '只保存 NG',
      'okOnly': '只保存 OK',
    },
    'retryPolicy': {
      'backoff': '退避',
      'none': '无',
      'once': '一次',
    },
  },
};
