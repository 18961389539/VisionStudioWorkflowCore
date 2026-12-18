// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
  'recognition.barcode': '条码 / 二维码识别',
 'recognition.ocr': '文字识别 / OCR',
  'recognition.barcodeQuality': '条码质量指标',
 'recognition.aruco': 'ArUco 标记识别',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'recognition.ocr': '文字识别（algorithmBackend=tesseract，Tesseract 5）。接线：image + 可选矩形 ROI → text、confidence、words/chars JSON。lines、count、confidence 与 recognition.ppocr 相同：lines 是 JSON 数组，每行含 text、confidence（0–1，score 为同值）、水平框 x/y/width/height 和四点 quad（左上、右上、右下、左下，原图像素），count 为行数，因此接到这几个端口后可与 PP-OCR 互换而不改接线。关键参数：语言包（tessdata 须齐全）、页面分割/引擎模式、字符白名单、DPI、放大与二值化、低置信过滤。引擎按目录/语言/模式池化且每次清自适应状态，结果不依赖上一张图。不支持字体训练/示教。失败：语言包缺失、分辨率过低、白名单过严、版面分割模式不匹配。',
  'recognition.barcode': '工业读码（algorithmBackend=zxing-cpp，整图无结果时回退 ZXing.Net）：QR、DataMatrix、PDF417、Aztec 与常见一维码。接线：image → text/format/count/points；可限 ROI；预览叠加定位点。关键参数：解码引擎（auto/zxingcpp/zxingnet）、码制过滤、多码数量、预处理链（灰度/Otsu/自适应/反色，仅回退链路使用）、极性重试。原生引擎单次调用已含降采样/旋转/反色，实测比旧链路快约 70 倍；同一符号被多次命中会合并，不同位置相同内容计为多条。失败：对比度低、模糊、ROI 切掉静区、未启用码制、透视过强。',
  'recognition.barcodeQuality': '测量符号对比度、模块调制比近似值、轴向非均匀性（AN）、网格不均匀性（GN）与固定图形损伤（FPD），逐参数输出指示等级与 gradeReportJson 结构化报告。把条码识别的 found 接到 decodeOk 后才能获得默认策略下的放行判定。解码失败判 F，未验证时仍可查看指标。FPD 按 symbolType 核对 QR 定位图形/时钟轨或 DataMatrix L 边/时钟轨（auto 自动识别，识别不出则不适用而非给假分）；GN 用扫描线穿越拟合均匀网格估计模块中心偏移。UEC 与校准反射率不在范围内，认证评级需使用专用检测仪。整块 ROI 模式只测对比度。',
  'recognition.aruco': '识别 ArUco/AprilTag 标记，并在提供相机标定时求解标记到相机的 3D 位姿。输出标记 ID、类型化检测列表、角点 JSON；有 calibrationJson 时额外输出 poses JSON 与首个标记的 Transform3D。位姿使用针孔 Brown-Conrady 模型，鱼眼/远心模型会被拒绝。失败：空图、未知字典、标记数超过上限、标定 JSON 非法或位姿参数非法。algorithmBackend=opencv。',
};

export const parameterDescriptions: Record<string, string> = {
  'recognition.barcodeQuality.gridMode': '按模块行列最准（矩阵码知道尺寸时用）；只知道单元间距时用单元尺寸；整块 ROI 只算符号对比度。',
  'recognition.barcodeQuality.rows': '符号的模块行数（如 20x20 DataMatrix 填 20）。',
  'recognition.barcodeQuality.cols': '符号的模块列数。',
  'recognition.barcodeQuality.cellSizePx': '模块间距（像素）；网格由 ROI 尺寸除以此间距推导。',
  'recognition.barcodeQuality.enableGrade': '开启后输出指示等级，并按解码判定策略提供可选的合格判定。',
  'recognition.barcodeQuality.decodePolicy': '把条码识别的 found 接到 decodeOk。要求解码结果时，未接线仍可查看指标和指示等级，pass 端口无值。旧配方的兼容模式在未接线时仍会给出判定，并记录提示。',
  'recognition.barcodeQuality.minGrade': '最低合格等级。具备判定条件时，达到此等级输出 pass=true。',
  'recognition.barcodeQuality.symbolType': '固定图形损伤（FPD）按码制核对：auto 从模块网格自动识别 QR/DataMatrix；识别不出的符号用 generic 跳过 FPD（fpdApplicable=false），不给假分数。',
  'recognition.barcode.preprocess': '自动模式依次尝试原始灰度、Otsu 阈值和自适应阈值。光照不均或背景渐变时可用自适应模式。',
  'recognition.barcode.tryInverted': '常规极性未读到码时自动尝试反色；多码模式也会检查反色结果，以支持同一画面内混合极性。',
  'recognition.barcode.dedupRadiusPx': '同一码制、同一内容的两条读数只有中心距离不超过该值才合并：位置不同的同内容码按两个零件计数，同一码被不同预处理或反色重复读到只计一次。',
  'recognition.barcode.tileSearch': 'DataMatrix 多码读取为空或不完整时，使用有限的两级二维分块和四象限区域补读。各分块沿用已启用的预处理与反色设置，坐标映射回原图后按位置去重；关闭后不执行分块补读。',
  'recognition.barcode.adaptiveBlockSize': '局部阈值窗口必须为奇数；小图像会自动缩小窗口。',
  'recognition.ocr.psm': '页面分割模式：整行标签选单行，单个编号选单字符/单字，整页文档用自动。',
  'recognition.ocr.oem': '引擎模式：默认 LSTM 精度最好；传统引擎适合旧字库。',
  'recognition.ocr.whitelist': '字符白名单：只允许出现的字符，如纯数字填 0123456789，可明显减少误读。',
  'recognition.ocr.dpi': '图像 DPI 提示（0 为自动）：小字识别不准时可填 300。',
  'recognition.ocr.upscale': '识别前放大倍数：小字常在 2 倍时读得更准；词框会自动映射回原图坐标。',
  'recognition.ocr.binarize': '二值化：光照均匀选 Otsu，阴影/渐变选自适应；默认灰度直接识别。',
  'recognition.ocr.invert': '反色：深底浅字时开启。',
  'recognition.ocr.minConfidence': '最低词置信度：低于它的词会被丢弃；大于 0 时文本由保留词重组。',
  'recognition.ocr.packagePath': '已导入的 OCR 外部训练包目录（含 manifest.json 与 .traineddata）；设置后覆盖 dataPath。',
  'recognition.barcode.mode': '选择要解码的码制。all 扫描全部支持的一维/二维码，速度较慢；已知码制时请收窄范围。',
  'recognition.barcode.tryHarder': '对模糊、低对比度、小模块的码投入更多解码时间。调试时保持开启；节拍优先且码面清晰时可关闭。',
  'recognition.barcode.multiple': '返回图像中的全部可读码。只允许每张图一个码时关闭，避免同一码的重复读取被重复上报。',
  'recognition.barcode.adaptiveConstant': '回退自适应阈值时的偏移量：数值越大只保留更强对比，负值会保留更多低对比模块。',
  'recognition.barcode.tryDenoise': '仅原生引擎：二值化前抑制斑点与点阵噪声。对激光刻蚀（DPM）与点针打标有帮助；印刷标签上会多花 2-4 倍时间，默认关闭。',
  'recognition.barcode.engine': '解码后端。自动先跑 zxing-cpp 原生引擎（降采样、旋转、反色都在库内完成），整图解不出任何码时才回退到托管 ZXing.Net 的多变体与分块补扫链路。选 zxingnet 可完全复现旧行为；选 zxingcpp 则跳过回退，始终走最快路径。',
  'recognition.barcode.maxResults': '本图最多返回的解码数量；重复合并后仍超出时丢弃多余结果。',
  'recognition.ocr.dataPath': '包含语言 .traineddata 文件的目录。',
  'recognition.ocr.language': 'Tesseract 语言代码，例如 eng 或 eng+chi_sim。',
  'recognition.ocr.blacklist': '可选禁止字符（tessedit_char_blacklist）；不能同时出现在白名单和黑名单。',
  'recognition.aruco.dictionary': '必须与现场标记族一致；字典不匹配时不会给出错误 ID，而是检测不到。',
  'recognition.aruco.maxMarkers': '检测标记数量硬上限；超过时失败而不是静默丢弃标记。',
  'recognition.aruco.cornerRefinement': '可选亚像素角点细化。subpixel 提高干净标记的位姿稳定性；contour 可恢复模糊边缘但更慢。',
  'recognition.aruco.adaptiveThreshWinSizeMin': '自适应阈值最小窗口；小标记需要较小的最小值。',
  'recognition.aruco.adaptiveThreshWinSizeMax': '自适应阈值最大窗口，须不小于最小值；越大越能适应光照渐变。',
  'recognition.aruco.adaptiveThreshWinSizeStep': '自适应阈值窗口步长；步长越小越慢，但对标记尺寸变化更宽容。',
  'recognition.aruco.adaptiveThreshConstant': '局部阈值偏移；低对比标记可调高，背景过亮时可调低。',
  'recognition.aruco.minMarkerPerimeterRate': '标记周长占图像长边的最小比例；小标记调低，噪声多时调高。',
  'recognition.aruco.minDistanceToBorder': '标记距图像边界的最小像素数；标记周围应保留静区。',
  'recognition.aruco.errorCorrectionRate': '允许纠正的错误位比例；越高越容忍破损，但误识别风险也越高。',
  'recognition.aruco.markerSize': 'solvePnP 使用的标记物理边长；仅在提供标定时读取。',
  'recognition.aruco.markerSizeUnit': '标记尺寸与输出三维变换的单位，1..16 个字符，例如 mm 或 m。',
  'recognition.aruco.calibrationJson': '可接 calibration.cameraIntrinsics 的 CameraCalibrationModel JSON；接线优先。没有标定时仍可检测，但 poseAvailable=false。鱼眼/远心模型不做位姿。',
};

export const statusNames: Record<string, string> = {
};
