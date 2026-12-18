// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsDevice: Record<string, Record<string, Record<string, string>>> = {
  'device.readTable': {
    'delimiter': {
      'auto': '自动（按表头推断）',
      'comma': '逗号',
      'pipe': '竖线',
      'semicolon': '分号',
      'tab': '制表符',
    },
    'encoding': {
      'gb18030': 'GB18030（中文 Excel 默认）',
      'latin1': 'Latin-1（西欧编码）',
      'utf8': 'UTF-8（识别 BOM）',
    },
    'wrapMode': {
      'auto': '自动（沿用旧版循环开关）',
      'cycle': '循环（回绕并按圈递增 generation）',
      'off': '关闭（仅显式行号）',
      'singlePass': '单遍（耗尽后停止）',
    },
  },
  "device.serialPort": {
    "parity": {
      "even": "偶校验",
      "mark": "标记校验",
      "none": "无",
      "odd": "奇校验",
      "space": "空格校验",
    },
    "responseChecksum": {
      "crc16modbus": "CRC-16/MODBUS（小端）",
      "none": "无",
      "sum8": "选项：Sum8",
      "xor8": "选项：XOR8",
    },
    "payloadEncoding": {
      "hex": "十六进制",
      "text": "文本（UTF-8）",
    },
    "readMode": {
      "fixedLength": "固定长度",
      "none": "不读应答",
      "untilTerminator": "读到终止符",
    },
    "readTerminator": {
      "cr": "回车（CR）",
      "crlf": "CRLF 换行",
      "lf": "LF 换行",
    },
    "sendTerminator": {
      "cr": "回车（CR）",
      "crlf": "CRLF 换行",
      "lf": "LF 换行",
      "none": "无",
    },
    "flowControl": {
      "none": "无",
      "xonxoff": "XON/XOFF 软件流控",
      "rtscts": "RTS/CTS 硬件流控",
    },
    "stopBits": {
      "one": "1 位",
      "onePointFive": "1.5 位",
      "two": "2 位",
    },
    "sequenceFormat": {
      "none": "选项：None (legacy)",
      "ascii": "选项：ASCII decimal",
      "hex": "选项：ASCII hex32",
      "binary2": "二值 uint16 LE",
      "binary4": "二值 uint32 LE",
    },
    "matchOn": {
      "text": "选项：UTF-8 text",
      "binary": "选项：Raw bytes (Latin-1)",
      "hex": "选项：Hex bytes",
    },
  },
  "device.tcpRequest": {
    "connectionMode": {
      "perRequest": "单次请求（默认）",
      "persistent": "长连接池",
    },
    "payloadEncoding": {
      "hex": "十六进制",
      "text": "文本（UTF-8）",
    },
    "readMode": {
      "fixedLength": "固定长度",
      "none": "不读应答",
      "untilTerminator": "读到终止符",
    },
    "readTerminator": {
      "cr": "回车（CR）",
      "crlf": "CRLF 换行",
      "lf": "LF 换行",
    },
    "sendTerminator": {
      "cr": "回车（CR）",
      "crlf": "CRLF 换行",
      "lf": "LF 换行",
      "none": "无",
    },
    "sequenceFormat": {
      "none": "选项：None (legacy)",
      "ascii": "选项：ASCII decimal",
      "hex": "选项：ASCII hex32",
      "binary2": "二值 uint16 LE",
      "binary4": "二值 uint32 LE",
    },
  },
  "device.udpMessage": {
    "payloadEncoding": {
      "hex": "十六进制",
      "text": "文本（UTF-8）",
    },
    "sendTerminator": {
      "cr": "回车（CR）",
      "crlf": "CRLF 换行",
      "lf": "LF 换行",
      "none": "无",
    },
    "sequenceFormat": {
      "none": "选项：None (legacy)",
      "ascii": "选项：ASCII decimal",
      "hex": "选项：ASCII hex32",
      "binary2": "二值 uint16 LE",
      "binary4": "二值 uint32 LE",
    },
  },
  'device.waitTag': {
    'onTimeout': {
      'Continue': '超时继续（未匹配）',
      'Fail': '超时失败',
    },
    'operator': {
      '!=': '不等于 (!=)',
      '<': '小于 (<)',
      '<=': '小于等于 (<=)',
      '==': '等于 (==)',
      '>': '大于 (>)',
      '>=': '大于等于 (>=)',
      'False': '否',
      'True': '是',
    },
    'qualityMode': {
      'Any': '任意',
      'Good': '良好',
      'GoodOrUncertain': '良好或不确定',
    },
    'qualityLossPolicy': {
      'fail': '立即失败',
      'resetHold': '重置稳定保持与边沿基线',
    },
    'triggerMode': {
      'Falling': '下降沿',
      'Level': '电平',
      'Rising': '上升沿',
    },
  },
  'device.readTag': {
    'retryPolicy': {
      'backoff': '退避',
      'none': '无',
      'once': '一次',
    },
  },
  'device.writeTag': {
    'retryPolicy': {
      'backoff': '退避',
      'none': '无',
      'once': '一次',
    },
    'valueType': {
      'Boolean': '布尔值',
      'Double': '双精度',
      'Integer': '整数',
      'String': '文本',
    },
  },
  'device.writeVisionResult': {
    'missingCoordinatePolicy': {
      'fail': '报错并拒绝整次写入',
      'skip': '跳过该坐标',
      'zero': '显式写入零',
    },
    'retryPolicy': {
      'backoff': '退避',
      'none': '无',
      'once': '一次',
    },
  },
};
