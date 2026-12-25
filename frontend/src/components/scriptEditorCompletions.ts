import { hoverTooltip } from '@codemirror/view';
import { scriptDocAt } from '../domain/scriptSignature';
import type { Lang } from '../i18n/lang';

export type ScriptCompletion = {
  label: string;
  kind: string;
  detail: string;
  insertText: string;
};

const txt = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

export function localCompletions(lang: Lang): ScriptCompletion[] {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { label: 'Input', kind: 'Variable', detail: text('类型化输入', 'Typed input'), insertText: 'Input' },
    { label: 'Output', kind: 'Variable', detail: text('类型化输出', 'Typed output'), insertText: 'Output' },
    { label: 'Image', kind: 'Variable', detail: text('输入 Mat 或 null', 'Input Mat or null'), insertText: 'Image' },
    { label: 'Log', kind: 'Method', detail: 'void Log(string message)', insertText: 'Log(' },
    { label: 'Fail', kind: 'Method', detail: 'void Fail(string code, string message)', insertText: 'Fail(' },
    { label: 'Mat', kind: 'Type', detail: text('OpenCvSharp.Mat（推荐配合 using 语句）', 'OpenCvSharp.Mat (use with a using statement)'), insertText: 'Mat' },
    { label: 'using', kind: 'Snippet', detail: text('自动释放 Mat 非托管内存', 'Releases Mat unmanaged memory'), insertText: 'using (var mat = new Mat())\n{\n    \n}' },
    { label: 'Cv2', kind: 'Type', detail: 'OpenCvSharp.Cv2', insertText: 'Cv2' },
    { label: 'for', kind: 'Keyword', detail: text('循环', 'Loop'), insertText: 'for (var i = 0; i < ; i++) {\n    \n}' },
    { label: 'if', kind: 'Keyword', detail: text('条件', 'Condition'), insertText: 'if () {\n    \n}' }
  ];
}

export function buildSnippets(lang: Lang) {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  const noImage = text('未连接输入图像', 'Input image not connected');
  return [
    { label: text('数值输出', 'Numeric output'), value: 'number', code: 'Output.Number = Input.Number("a") * 2;' },
    { label: text('灰度转换', 'Grayscale conversion'), value: 'gray', code: `if (Image is null) Fail("E_NO_IMAGE", "${noImage}");\nusing (var gray = new Mat())\n{\n    Cv2.CvtColor(Image!, gray, ColorConversionCodes.BGR2GRAY);\n    Output.Image = gray;\n}` },
    { label: text('阈值', 'Threshold'), value: 'threshold', code: `if (Image is null) Fail("E_NO_IMAGE", "${noImage}");\nusing (var binary = new Mat())\n{\n    Cv2.Threshold(Image!, binary, 128, 255, ThresholdTypes.Binary);\n    Output.Image = binary;\n}` },
    {
      label: text('异常处理', 'Exception handling'), value: 'try',
      code: 'try {\n    \n} catch (OpenCvSharpException ex) {\n    Fail("E_CV", ex.Message);\n}'
    },
    { label: text('JSON 输出', 'JSON output'), value: 'json', code: 'Output.Json = "{\\"ok\\":true}";' },
    {
      label: text('轮廓统计', 'Contour stats'), value: 'contours',
      code: `if (Image is null) Fail("E_NO_IMAGE", "${noImage}");\nusing (var gray = new Mat())\nusing (var binary = new Mat())\n{\n    Cv2.CvtColor(Image!, gray, ColorConversionCodes.BGR2GRAY);\n    Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Otsu);\n    Cv2.FindContours(binary, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);\n    var areas = contours.Select(item => Cv2.ContourArea(item)).OrderByDescending(area => area).ToArray();\n    Output.Json = "{\\"count\\":" + contours.Length + ",\\"largest\\":" + (areas.Length > 0 ? areas[0] : 0) + "}";\n}`
    }
  ];
}

export function buildApiGroups(lang: Lang): Array<{ title: string; items: Array<[string, string]> }> {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    {
      title: text('脚本全局', 'Script globals'),
      items: [
        ['Input.Number("a")', text('读取数值输入', 'Read numeric input')],
        ['Input.Text("a")', text('读取文本输入', 'Read text input')],
        ['Input.Numbers("a")', text('读取数值列表', 'Read numeric list')],
        ['Input.Points("a")', text('读取点列表', 'Read point list')],
        ['Output.Result = ', text('写入主结果', 'Write primary result')],
        ['Output.Number = ', text('写入数值结果', 'Write numeric result')],
        ['Output.Text = ', text('写入文本结果', 'Write text result')],
        ['Output.Boolean = ', text('写入布尔结果', 'Write boolean result')],
        ['Output.Json = ', text('写入 JSON 结果', 'Write JSON result')],
        ['Output.Image = ', text('写入图像结果', 'Write image result')],
        ['Log("...")', text('写入脚本日志', 'Write script log')],
        ['Fail("E_CODE", "...")', text('终止脚本', 'Abort the script')]
      ]
    },
    {
      title: text('常用类型', 'Common types'),
      items: [
        ['using (var m = new Mat()) { }', text('自动释放 Mat 内存（赋值 Output.Image 会立即克隆）', 'Releases Mat memory automatically (assigning Output.Image clones immediately)')],
        ['Mat', text('OpenCV 图像', 'OpenCV image')],
        ['MatType', text('像素类型 CV_8UC1 等', 'Pixel type such as CV_8UC1')],
        ['Scalar', text('颜色/标量', 'Color / scalar')],
        ['Point', text('整数点', 'Integer point')],
        ['Point2f', text('浮点像素点', 'Floating-point pixel point')],
        ['Rect', text('矩形', 'Rectangle')],
        ['Size', text('尺寸', 'Size')],
        ['Cv2', text('OpenCV 静态方法', 'OpenCV static methods')]
      ]
    },
    {
      title: text('常量', 'Constants'),
      items: [
        ['ColorConversionCodes.BGR2GRAY', text('彩色转灰度', 'Color to grayscale')],
        ['ThresholdTypes.Otsu', text('自动阈值', 'Automatic threshold')],
        ['MorphTypes.Open', text('开运算', 'Opening')],
        ['MatType.CV_8UC1', text('8 位单通道', '8-bit single channel')],
        ['RetrievalModes.External', text('只取外轮廓', 'External contours only')],
        ['ContourApproximationModes.ApproxSimple', text('简化轮廓点', 'Simplify contour points')],
        ['TemplateMatchModes.CCoeffNormed', text('归一化模板匹配', 'Normalized template matching')],
        ['NormTypes.INF', text('无穷范数', 'Infinity norm')],
        ['InterpolationFlags.Linear', text('双线性插值', 'Bilinear interpolation')],
        ['BorderTypes.Constant', text('常量边界', 'Constant border')],
        ['Scalar.Red', text('红色标量', 'Red scalar')]
      ]
    },
    {
      title: text('允许的 Cv2', 'Allowed Cv2'),
      items: [
        ['Cv2.CvtColor(', text('颜色空间转换', 'Color space conversion')],
        ['Cv2.Mean(', text('均值', 'Mean')],
        ['Cv2.Threshold(', text('固定/自动阈值', 'Fixed / automatic threshold')],
        ['Cv2.GaussianBlur(', text('高斯滤波', 'Gaussian blur')],
        ['Cv2.FindContours(', text('轮廓提取', 'Contour extraction')],
        ['Cv2.ContourArea(', text('轮廓面积', 'Contour area')],
        ['Cv2.ApproxPolyDP(', text('多边形逼近', 'Polygon approximation')],
        ['Cv2.ConnectedComponentsWithStats(', text('连通域统计', 'Connected components with stats')],
        ['Cv2.Kmeans(', text('K-means 聚类', 'K-means clustering')],
        ['Cv2.MinMaxLoc(', text('极值定位', 'Min/max location')],
        ['Cv2.MatchTemplate(', text('模板匹配', 'Template matching')],
        ['Cv2.SolvePnP(', text('位姿求解', 'PnP pose solving')],
        ['Cv2.ImDecode(', text('字节解码', 'Decode bytes')],
        ['Cv2.ImEncode(', text('编码为字节', 'Encode to bytes')]
      ]
    }
  ];
}

export const scriptHoverExtension = (lang: Lang) => hoverTooltip((view, position) => {
  const line = view.state.doc.lineAt(position);
  const hit = scriptDocAt(line.text, position - line.from, lang);
  if (!hit) return null;
  return {
    pos: line.from + hit.from,
    end: line.from + hit.to,
    above: true,
    create: () => {
      const dom = document.createElement('div');
      dom.className = 'script-editor-hover-doc';
      if (hit.doc.signature) {
        const signature = document.createElement('code');
        signature.textContent = hit.doc.signature;
        dom.append(signature);
      }
      const description = document.createElement('p');
      description.textContent = hit.doc.description;
      dom.append(description);
      return { dom };
    }
  };
});
