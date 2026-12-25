// 从 catalogLabels.ts 按领域拆分（纯移动）。
export const optionLabelsInference: Record<string, Record<string, Record<string, string>>> = {
  'inference.anomaly': {
    'mapLayout': {
      'auto': '自动',
      'channelsFirst': '通道优先',
      'channelsLast': '通道后置',
    },
    'thresholdMode': {
      'manual': '手动阈值',
      'otsu': 'Otsu 自动（空间图）',
    },
  },
  "inference.classification": {
    "layout": {
      "scores": "Logits / 分数（可选 softmax）",
      "yolo26": "YOLO26 分类（已 softmax）",
    },
    "multiCrop": {
      "five": "五裁剪",
      "none": "单视图",
      "ten": "五裁剪 + 水平翻转",
    },
    "aggregation": {
      "probability": "选项：Probabilities",
      "logits": "选项：Logits / scores",
    },
    "activation": {
      "none": "无",
      "sigmoid": "Sigmoid 激活",
      "softmax": "Softmax 归一化",
    },
  },
  "inference.detection": {
    "coordinates": {
      "normalized": "归一化 0–1",
      "pixels": "输入像素",
    },
    "layout": {
      "xyxy": "行格式 [x1,y1,x2,y2,分,类]",
      "yolo": "YOLO（中心+宽高+类别分）",
      "yolov5": "YOLOv5（含目标度）",
    },
    "tensorOrder": {
      "auto": "自动（较小维度为通道）",
      "channelsFirst": "通道优先 [1,C,N]",
      "channelsLast": "通道后置 [1,N,C]",
    },
    "nmsMode": {
      "auto": "选项：Automatic (raw=on, end-to-end=off)",
      "on": "选项：On",
      "off": "选项：Off",
    },
    "inputLayout": {
      "nchw": "NCHW 布局 [1,3,H,W]",
      "nhwc": "NHWC 布局 [1,H,W,3]",
    },
    "nmsVariant": {
      "greedy": "贪心 IoU NMS",
      "soft": "Soft-NMS（高斯衰减）",
      "diou": "DIoU-NMS（中心距离）",
      "ciou": "CIoU-NMS（距离+宽高比）",
    },
    "sortBy": {
      "score": "置信度",
      "area": "面积",
      "centerX": "中心 X",
      "centerY": "中心 Y",
      "classId": "类别 ID",
    },
    "sortDirection": {
      "desc": "降序",
      "asc": "升序",
    },
    "executionProvider": {
      "cpu": "CPU（中央处理器）",
      "auto": "自动（CUDA→DirectML→CPU）",
      "cuda": "CUDA（英伟达显卡）",
      "dml": "DirectML（Windows 显卡）",
    },
    "enhance": {
      "none": "无",
      "gamma": "伽马校正",
      "clahe": "CLAHE（LAB 亮度通道）",
      "autoContrast": "自动对比度（最小-最大拉伸）",
      "sharpen": "USM 锐化",
    },
  },
  'inference.instanceSegmentation': {
    'coordinates': {
      'normalized': '归一化 0–1',
      'pixels': '输入像素',
    },
    'layout': {
      'xyxy': 'YOLO26 端到端行',
      'yolo26-seg': '原始 YOLO-Seg 输出头',
    },
    'nmsMode': {
      'auto': '自动（原始头开启，端到端关闭）',
      'off': '关闭',
      'on': '开启',
    },
    'tensorOrder': {
      'auto': '自动（较小维度为通道）',
      'channelsFirst': '通道优先 [1,C,N]',
      'channelsLast': '通道后置 [1,N,C]',
    },
  },
  'inference.obb': {
    'activation': {
      'none': '无',
      'sigmoid': 'Sigmoid 激活',
    },
    'coordinates': {
      'normalized': '归一化 0–1',
      'pixels': '输入像素',
    },
    'layout': {
      'xywhr': 'YOLO26 端到端 xywhr 行',
      'yolo': 'YOLOv8/YOLO26 OBB 原始头',
    },
    'nmsMode': {
      'auto': '自动（原始头开启，端到端关闭）',
      'off': '关闭',
      'on': '开启',
    },
    'tensorOrder': {
      'auto': '自动（较小维度为通道）',
      'channelsFirst': '通道优先 [1,C,N]',
      'channelsLast': '通道后置 [1,N,C]',
    },
  },
  "inference.pose": {
    "coordinates": {
      "normalized": "归一化 0–1",
      "pixels": "输入像素",
    },
    "layout": {
      "xyxy": "YOLO26 端到端 xyxy+关键点",
      "yolo": "YOLO 原始输出（YOLOv8/YOLO26 nms=None）",
    },
    "tensorOrder": {
      "auto": "自动（较小维度为通道）",
      "channelsFirst": "通道优先 [1,C,N]",
      "channelsLast": "通道后置 [1,N,C]",
    },
    "keypointTopology": {
      "coco17": "选项：COCO-17",
      "custom": "选项：Custom",
    },
  },
  'inference.segmentation': {
    'layout': {
      'logits': 'Logits [1,C,H,W]（取最大）',
      'yolo26-semantic': 'YOLO26 语义类别图',
    },
  },
};
