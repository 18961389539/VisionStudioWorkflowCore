# PP-OCR (PaddleOCR PP-OCRv3 mobile) 插件安装脚本
#
# 为什么单独一个脚本而不是靠 dotnet build：插件是独立发布单元，必须按 win-x64 RID 发布到
# 宿主插件目录，并剔除 OCR 用不到的原生库，否则包体会从 113 MB 膨胀到 363 MB。
#
# 用法：
#   ./scripts/install-ppocr-plugin.ps1                 # Debug 发布并安装
#   ./scripts/install-ppocr-plugin.ps1 -Configuration Release
#   ./scripts/install-ppocr-plugin.ps1 -SkipPublish     # 仅裁剪已安装目录
#
# 安装后：Plugins 页面点“重新扫描”，或重启 API。宿主以 WorkerProcess 隔离加载，
# 插件的 ONNX Runtime / OpenCvSharp 版本与宿主互不影响。

param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'backend/src/VisionStudio.Plugin.PpOcr/VisionStudio.Plugin.PpOcr.csproj'
$pluginOut = Join-Path $root 'backend/src/VisionStudio.Api/plugins/ppocr'

if (-not $SkipPublish) {
    if (-not (Test-Path $project)) { throw "插件项目不存在：$project" }
    Write-Host "发布 PP-OCR 插件 -> $pluginOut" -ForegroundColor Cyan
    dotnet publish $project -c $Configuration -r win-x64 --self-contained false -p:UseAppHost=false -o $pluginOut --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（退出码 $LASTEXITCODE）" }
}

# OCR 不做视频解码，ffmpeg 与 .lib 导入库都不需要。
$junk = @(
    (Join-Path $pluginOut 'opencv_videoio_ffmpeg500_64.dll'),
    (Join-Path $pluginOut 'onnxruntime.lib'),
    (Join-Path $pluginOut 'onnxruntime_providers_shared.lib')
)
foreach ($file in $junk) {
    if (Test-Path $file) { Remove-Item $file -Force }
}

$models = Join-Path $pluginOut 'models'
$det = Join-Path $models 'ch_PP-OCRv3_det_infer.onnx'
$rec = Join-Path $models 'ch_PP-OCRv3_rec_infer.onnx'
foreach ($model in @($det, $rec)) {
    if (-not (Test-Path $model)) {
        throw "缺少模型文件：$model。PP-OCR 插件包必须自带 det/rec 两个 ONNX 模型。"
    }
}

$size = [math]::Round((Get-ChildItem $pluginOut -Recurse -File | Measure-Object -Property Length -Sum).Sum / 1MB, 1)
Write-Host "已安装：$pluginOut（$size MB）" -ForegroundColor Green
Write-Host "重启 API，或在 Plugins 页面点“重新扫描”使其生效。" -ForegroundColor Green
