# 生成 samples/commercial 下的行业配方、合成图像和说明。
# 图像关闭抗锯齿，斑点外接矩形与这里写入的尺寸一致。
# 在仓库根目录执行：
#   powershell -NoProfile -File scripts/commercial-recipes/generate.ps1

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -Path (Join-Path $env:USERPROFILE '.nuget\packages\newtonsoft.json\13.0.4\lib\net45\Newtonsoft.Json.dll')

$RepoRoot = (Get-Location).Path
$OutRoot = Join-Path $RepoRoot 'samples\commercial'
$Zxing = Join-Path $env:USERPROFILE '.nuget\packages\zxing.net\0.16.11\lib\net45\zxing.dll'
if (-not (Test-Path $Zxing)) { throw "ZXing.Net 0.16.11 not found at $Zxing. Run dotnet restore first." }
Add-Type -Path $Zxing

function Unwrap($value) {
    if ($null -eq $value) { return $null }
    while ($value -is [System.Management.Automation.PSObject] -and $null -ne $value.PSObject.BaseObject -and -not [object]::ReferenceEquals($value, $value.PSObject.BaseObject)) {
        $value = $value.PSObject.BaseObject
    }
    return ,$value
}

function To-JToken([object]$value) {
    $value = Unwrap $value
    if ($null -eq $value) { return ,([Newtonsoft.Json.Linq.JValue]::CreateNull()) }
    if ($value -is [string] -or $value -is [bool] -or $value -is [int] -or $value -is [long] -or $value -is [double]) {
        return ,(New-Object Newtonsoft.Json.Linq.JValue($value))
    }
    if ($value -is [System.Collections.IDictionary]) {
        $o = New-Object Newtonsoft.Json.Linq.JObject
        foreach ($k in $value.Keys) {
            $child = To-JToken $value[$k]
            [void]$o.Add([string]$k, $child)
        }
        return ,$o
    }
    if ($value -is [System.Collections.IEnumerable]) {
        $a = New-Object Newtonsoft.Json.Linq.JArray
        foreach ($item in $value) {
            $child = To-JToken $item
            [void]$a.Add($child)
        }
        return ,$a
    }
    return ,(New-Object Newtonsoft.Json.Linq.JValue([string]$value))
}

function Save-Json([string]$path, $value) {
    $dir = Split-Path $path -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $sw = New-Object System.IO.StringWriter
    $writer = New-Object Newtonsoft.Json.JsonTextWriter($sw)
    $writer.Formatting = [Newtonsoft.Json.Formatting]::Indented
    $writer.StringEscapeHandling = [Newtonsoft.Json.StringEscapeHandling]::Default
    (To-JToken $value).WriteTo($writer)
    $writer.Flush()
    [System.IO.File]::WriteAllText($path, $sw.ToString() + "`n", [System.Text.UTF8Encoding]::new($false))
}

function Save-Text([string]$path, [string]$text) {
    $dir = Split-Path $path -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    [System.IO.File]::WriteAllText($path, $text.Replace("`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))
}

function L {
    $list = New-Object 'System.Collections.Generic.List[object]'
    foreach ($item in $args) { $list.Add($item) }
    return ,$list
}

function N([string]$id, [string]$type, [string]$name, $params) {
    if ($null -eq $params) { $params = [ordered]@{} }
    $node = [ordered]@{
        id = $id
        type = $type
        name = $name
        position = [ordered]@{ x = 0; y = 180 }
        parameters = $params
    }
    return ,$node
}

function E([string]$id, [string]$from, [string]$fromPort, [string]$to, [string]$toPort, [string]$kind) {
    return ,[ordered]@{
        id = $id
        sourceNodeId = $from
        sourcePort = $fromPort
        targetNodeId = $to
        targetPort = $toPort
        kind = $kind
    }
}

function Place($nodes, [int]$y = 180) {
    $x = 40
    foreach ($n in $nodes) {
        $n['position']['x'] = $x
        $n['position']['y'] = $y
        $x += 270
    }
}

function Connect-Linear($nodes) {
    $edges = New-Object 'System.Collections.Generic.List[object]'
    for ($i = 0; $i -lt $nodes.Count - 1; $i++) {
        $edges.Add((E ("c{0}" -f ($i + 1)) $nodes[$i]['id'] 'next' $nodes[$i + 1]['id'] 'exec' 'control'))
    }
    return ,$edges
}

function Add-Data($edges, [string]$from, [string]$fromPort, [string]$to, [string]$toPort) {
    $edges.Add((E ("d{0}" -f ($edges.Count + 1)) $from $fromPort $to $toPort 'data'))
}

function New-Canvas([int]$w, [int]$h, [int]$gray) {
    $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::None
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::Half
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::NearestNeighbor
    $g.Clear([System.Drawing.Color]::FromArgb($gray, $gray, $gray))
    return [ordered]@{ Bitmap = $bmp; Graphics = $g }
}

function Add-Rect($canvas, [int]$x, [int]$y, [int]$w, [int]$h, [int]$gray) {
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb($gray, $gray, $gray))
    $canvas.Graphics.FillRectangle($brush, $x, $y, $w, $h)
    $brush.Dispose()
}

function Save-Canvas($canvas, [string]$path) {
    $dir = Split-Path $path -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $canvas.Graphics.Dispose()
    $canvas.Bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $canvas.Bitmap.Dispose()
}

function New-CodeBitmap([string]$payload) {
    $writer = New-Object ZXing.BarcodeWriter
    $opts = New-Object ZXing.Common.EncodingOptions
    $opts.Width = 520
    $opts.Height = 140
    $opts.Margin = 20
    $opts.PureBarcode = $true
    $writer.Options = $opts
    $writer.Format = [ZXing.BarcodeFormat]::CODE_128
    return $writer.Write($payload)
}

function Draw-Label([string]$path, [string]$payload) {
    $canvas = New-Canvas 640 480 245
    if ($payload) {
        $code = New-CodeBitmap $payload
        $canvas.Graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::NearestNeighbor
        $canvas.Graphics.DrawImage($code, 60, 120, $code.Width, $code.Height)
        $code.Dispose()
        $font = New-Object System.Drawing.Font 'Arial', 28, ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
        $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(20, 20, 20))
        $canvas.Graphics.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::SingleBitPerPixelGridFit
        $canvas.Graphics.DrawString($payload, $font, $brush, 60, 320)
        $brush.Dispose()
        $font.Dispose()
    }
    Save-Canvas $canvas $path
}

function Draw-Variant([string]$recipeId, [string]$variant, [string]$path) {
    switch ($recipeId) {
        'electronic-dimension' {
            $c = New-Canvas 640 480 32
            switch ($variant) {
                'ok' { Add-Rect $c 230 190 180 100 230; Add-Rect $c 178 210 36 60 210; Add-Rect $c 426 210 36 60 210 }
                'oversized' { Add-Rect $c 195 190 250 100 230; Add-Rect $c 143 210 36 60 210; Add-Rect $c 461 210 36 60 210 }
                'missing-pad' { Add-Rect $c 230 190 180 100 230; Add-Rect $c 178 210 36 60 210 }
                default { throw "unknown variant $recipeId/$variant" }
            }
            Save-Canvas $c $path
        }
        'injection-appearance' {
            $c = New-Canvas 640 480 28
            Add-Rect $c 100 80 440 320 200
            switch ($variant) {
                'ok' { }
                'sink' { Add-Rect $c 280 200 40 30 28 }
                'flash' { Add-Rect $c 20 200 40 70 200 }
                default { throw "unknown variant $recipeId/$variant" }
            }
            Save-Canvas $c $path
        }
        'hardware-defect' {
            $c = New-Canvas 640 480 180
            switch ($variant) {
                'ok' { }
                'scratch' { Add-Rect $c 140 230 360 4 30 }
                'pit' { Add-Rect $c 290 210 36 36 30 }
                default { throw "unknown variant $recipeId/$variant" }
            }
            Save-Canvas $c $path
        }
        'thread-inspection' {
            $c = New-Canvas 640 480 25
            for ($i = 0; $i -lt 12; $i++) {
                $x = 47 + ($i * 48)
                if ($variant -eq 'missing-tooth' -and $i -eq 6) { continue }
                if ($variant -eq 'damaged-crest' -and $i -eq 6) { Add-Rect $c $x 237 4 6 235; continue }
                Add-Rect $c $x 226 18 28 235
            }
            if ($variant -notin @('ok', 'missing-tooth', 'damaged-crest')) { throw "unknown variant $recipeId/$variant" }
            Save-Canvas $c $path
        }
        'glue-bead' {
            $c = New-Canvas 640 480 30
            switch ($variant) {
                'ok' { Add-Rect $c 60 231 520 18 235 }
                'break' { Add-Rect $c 60 231 220 18 235; Add-Rect $c 360 231 220 18 235 }
                'thin' { Add-Rect $c 60 237 520 6 235 }
                default { throw "unknown variant $recipeId/$variant" }
            }
            Save-Canvas $c $path
        }
        'vacuum-part' {
            $c = New-Canvas 640 480 24
            Add-Rect $c 280 200 80 80 230
            Add-Rect $c 376 224 90 32 230
            Add-Rect $c 174 224 90 32 230
            Add-Rect $c 304 100 32 84 230
            Add-Rect $c 304 296 32 84 230
            if ($variant -ne 'missing-blade') { Add-Rect $c 390 120 40 40 230 }
            Add-Rect $c 200 320 40 40 230
            if ($variant -eq 'debris') { Add-Rect $c 40 40 28 28 230 }
            if ($variant -notin @('ok', 'missing-blade', 'debris')) { throw "unknown variant $recipeId/$variant" }
            Save-Canvas $c $path
        }
        'battery-housing' {
            $c = New-Canvas 640 480 22
            switch ($variant) {
                'ok' { Add-Rect $c 120 120 400 240 210 }
                'dent' { Add-Rect $c 120 120 400 240 210; Add-Rect $c 250 190 50 40 22 }
                'warped' { Add-Rect $c 80 120 470 240 210 }
                default { throw "unknown variant $recipeId/$variant" }
            }
            Save-Canvas $c $path
        }
        'connector-pins' {
            $c = New-Canvas 640 480 26
            for ($i = 0; $i -lt 8; $i++) {
                if ($variant -eq 'missing-pin' -and $i -eq 4) { continue }
                $x = 187 + ($i * 36)
                if ($variant -eq 'bent-pin' -and $i -eq 3) { Add-Rect $c $x 232 14 16 240 }
                else { Add-Rect $c $x 216 14 48 240 }
            }
            if ($variant -notin @('ok', 'missing-pin', 'bent-pin')) { throw "unknown variant $recipeId/$variant" }
            Save-Canvas $c $path
        }
        'multi-camera' {
            switch ($variant) {
                'top-ok' { $c = New-Canvas 640 480 30; Add-Rect $c 160 200 320 90 220; Save-Canvas $c $path }
                'top-wide' { $c = New-Canvas 640 480 30; Add-Rect $c 120 200 400 90 220; Save-Canvas $c $path }
                'side-ok' { $c = New-Canvas 640 480 30; Add-Rect $c 280 100 80 280 220; Save-Canvas $c $path }
                'side-short' { $c = New-Canvas 640 480 30; Add-Rect $c 280 150 80 180 220; Save-Canvas $c $path }
                default { throw "unknown variant $recipeId/$variant" }
            }
        }
        default { throw "unknown recipe $recipeId" }
    }
}

function Assert-Node($nodes, [string]$port) {
    return ,[ordered]@{ Id = $port; Port = $port; Min = 0; Max = 0; Name = $port }
}

function Build-Chain($spec) {
    $nodes = New-Object 'System.Collections.Generic.List[object]'
    $nodes.Add((N 'load' 'image.load' '读入工件图' ([ordered]@{
        path = "samples/commercial/$($spec.Id)/images/$($spec.OkFile)"
        pathMode = 'file'
        colorMode = 'gray'
    })))
    $threshold = [ordered]@{ mode = 'manual'; threshold = $spec.Threshold }
    if ($spec.Contains('Invert') -and $spec.Invert) { $threshold['invert'] = $true }
    $nodes.Add((N 'threshold' 'image.threshold' '分割前景' $threshold))
    $blob = [ordered]@{ mode = 'all'; minArea = $spec.MinArea; threshold = 0; maxCount = 32 }
    if ($spec.Contains('BlobExtra') -and $spec.BlobExtra) {
        foreach ($k in @($spec.BlobExtra.Keys)) { $blob[$k] = $spec.BlobExtra[$k] }
    }
    $nodes.Add((N 'blobs' 'measure.blobs' '斑点测量' $blob))
    foreach ($check in $spec.Checks) {
        $nodes.Add((N ("range-" + $check.Id) 'value.range' $check.Name ([ordered]@{ min = $check.Min; max = $check.Max })))
    }
    $passFrom = "range-$($spec.Checks[0].Id)"
    $passPort = 'pass'
    if ($spec.Checks.Count -gt 1) {
        $left = "range-$($spec.Checks[0].Id)"
        for ($i = 1; $i -lt $spec.Checks.Count; $i++) {
            $judgeId = $(if ($i -eq $spec.Checks.Count - 1) { 'judge' } else { "judge-$i" })
            $nodes.Add((N $judgeId 'logic.boolean' '合并判定' ([ordered]@{ op = 'and' })))
            $passFrom = $judgeId
            $passPort = 'result'
        }
    }
    $nodes.Add((N 'result' 'flow.result' '放行判定' ([ordered]@{ okLabel = 'OK'; ngLabel = 'NG' })))
    Place $nodes
    $edges = Connect-Linear $nodes
    Add-Data $edges 'load' 'image' 'threshold' 'image'
    Add-Data $edges 'threshold' 'image' 'blobs' 'image'
    foreach ($check in $spec.Checks) {
        Add-Data $edges 'blobs' $check.Port ("range-" + $check.Id) 'value'
    }
    if ($spec.Checks.Count -gt 1) {
        $left = "range-$($spec.Checks[0].Id)"
        $leftPort = 'pass'
        for ($i = 1; $i -lt $spec.Checks.Count; $i++) {
            $judgeId = $(if ($i -eq $spec.Checks.Count - 1) { 'judge' } else { "judge-$i" })
            Add-Data $edges $left $leftPort $judgeId 'a'
            Add-Data $edges ("range-" + $spec.Checks[$i].Id) 'pass' $judgeId 'b'
            $left = $judgeId
            $leftPort = 'result'
        }
    }
    Add-Data $edges $passFrom $passPort 'result' 'pass'
    return ,[ordered]@{ nodes = $nodes; edges = $edges }
}

function Build-Hardware($spec) {
    $nodes = New-Object 'System.Collections.Generic.List[object]'
    $nodes.Add((N 'load' 'image.load' '读入金属表面' ([ordered]@{
        path = "samples/commercial/$($spec.Id)/images/ok.png"; pathMode = 'file'; colorMode = 'gray'
    })))
    $nodes.Add((N 'plate-threshold' 'image.threshold' '提取板面' ([ordered]@{ mode = 'manual'; threshold = 90 })))
    $nodes.Add((N 'plate-blobs' 'measure.blobs' '板面连通域' ([ordered]@{ mode = 'all'; minArea = 1000; threshold = 0; maxCount = 8 })))
    $nodes.Add((N 'range-plate' 'value.range' '板面必须在视场内' ([ordered]@{ min = 1; max = 1 })))
    $nodes.Add((N 'defect-threshold' 'image.threshold' '提取暗缺陷' ([ordered]@{ mode = 'manual'; threshold = 90; invert = $true })))
    $nodes.Add((N 'defect-blobs' 'measure.blobs' '缺陷斑点' ([ordered]@{ mode = 'all'; minArea = 20; threshold = 0; maxCount = 16 })))
    $nodes.Add((N 'range-defect' 'value.range' '暗缺陷数量' ([ordered]@{ min = 0; max = 0 })))
    $nodes.Add((N 'judge' 'logic.boolean' '板面且无缺陷' ([ordered]@{ op = 'and' })))
    $nodes.Add((N 'result' 'flow.result' '放行判定' ([ordered]@{ okLabel = 'OK'; ngLabel = 'NG' })))
    Place $nodes
    $edges = Connect-Linear $nodes
    Add-Data $edges 'load' 'image' 'plate-threshold' 'image'
    Add-Data $edges 'plate-threshold' 'image' 'plate-blobs' 'image'
    Add-Data $edges 'plate-blobs' 'count' 'range-plate' 'value'
    Add-Data $edges 'load' 'image' 'defect-threshold' 'image'
    Add-Data $edges 'defect-threshold' 'image' 'defect-blobs' 'image'
    Add-Data $edges 'defect-blobs' 'count' 'range-defect' 'value'
    Add-Data $edges 'range-plate' 'pass' 'judge' 'a'
    Add-Data $edges 'range-defect' 'pass' 'judge' 'b'
    Add-Data $edges 'judge' 'result' 'result' 'pass'
    return ,[ordered]@{ nodes = $nodes; edges = $edges }
}

function Build-Multi($spec) {
    $nodes = New-Object 'System.Collections.Generic.List[object]'
    $nodes.Add((N 'load-top' 'image.load' '顶视相机' ([ordered]@{
        path = 'samples/commercial/multi-camera/images/top-ok.png'; pathMode = 'file'; colorMode = 'gray'
    })))
    $nodes.Add((N 'threshold-top' 'image.threshold' '顶视分割' ([ordered]@{ mode = 'manual'; threshold = 80 })))
    $nodes.Add((N 'blobs-top' 'measure.blobs' '顶视外形' ([ordered]@{ mode = 'all'; minArea = 200; threshold = 0; maxCount = 8 })))
    $nodes.Add((N 'range-width' 'value.range' '顶视宽度' ([ordered]@{ min = 310; max = 330 })))
    $nodes.Add((N 'load-side' 'image.load' '侧视相机' ([ordered]@{
        path = 'samples/commercial/multi-camera/images/side-ok.png'; pathMode = 'file'; colorMode = 'gray'
    })))
    $nodes.Add((N 'threshold-side' 'image.threshold' '侧视分割' ([ordered]@{ mode = 'manual'; threshold = 80 })))
    $nodes.Add((N 'blobs-side' 'measure.blobs' '侧视外形' ([ordered]@{ mode = 'all'; minArea = 200; threshold = 0; maxCount = 8 })))
    $nodes.Add((N 'range-height' 'value.range' '侧视高度' ([ordered]@{ min = 270; max = 290 })))
    $nodes.Add((N 'judge' 'logic.boolean' '两路都合格' ([ordered]@{ op = 'and' })))
    $nodes.Add((N 'result' 'flow.result' '放行判定' ([ordered]@{ okLabel = 'OK'; ngLabel = 'NG' })))
    Place $nodes
    $edges = Connect-Linear $nodes
    Add-Data $edges 'load-top' 'image' 'threshold-top' 'image'
    Add-Data $edges 'threshold-top' 'image' 'blobs-top' 'image'
    Add-Data $edges 'blobs-top' 'width' 'range-width' 'value'
    Add-Data $edges 'load-side' 'image' 'threshold-side' 'image'
    Add-Data $edges 'threshold-side' 'image' 'blobs-side' 'image'
    Add-Data $edges 'blobs-side' 'height' 'range-height' 'value'
    Add-Data $edges 'range-width' 'pass' 'judge' 'a'
    Add-Data $edges 'range-height' 'pass' 'judge' 'b'
    Add-Data $edges 'judge' 'result' 'result' 'pass'
    return ,[ordered]@{ nodes = $nodes; edges = $edges }
}

function Build-Trace($spec) {
    $nodes = New-Object 'System.Collections.Generic.List[object]'
    $nodes.Add((N 'load' 'image.load' '读入标签' ([ordered]@{
        path = 'samples/commercial/traceability/images/ok.png'; pathMode = 'file'; colorMode = 'gray'
    })))
    $nodes.Add((N 'barcode' 'recognition.barcode' '解码一维码' ([ordered]@{
        mode = '1d'; engine = 'auto'; tryHarder = $false; multiple = $false; preprocess = 'none'; tryInverted = $true; tileSearch = 'off'
    })))
    $nodes.Add((N 'validate' 'text.validate' '批号必须一致' ([ordered]@{
        mode = 'equals'; expected = 'VS-LOT-20261218'; trim = $true; allowEmpty = $false; text = ''
    })))
    $nodes.Add((N 'trace' 'value.string' '拼追溯号' ([ordered]@{ op = 'template'; template = 'LOT={a}' })))
    $nodes.Add((N 'guard' 'flow.try' 'OCR 失败不停线' ([ordered]@{
        maxRetries = 0; retryDelayMs = 0; failurePolicy = 'route'
    })))
    $nodes.Add((N 'ocr' 'recognition.ocr' '识别人读文本' ([ordered]@{
        dataPath = ''; language = 'eng'; psm = 'singleline'; minConfidence = 0
    })))
    $nodes.Add((N 'log-ok' 'flow.log' '记录 OCR 文本' ([ordered]@{ level = 'info'; message = 'OCR text captured' })))
    $nodes.Add((N 'log-err' 'flow.log' '记录 OCR 未就绪' ([ordered]@{ level = 'warning'; message = 'OCR skipped' })))
    $nodes.Add((N 'merge' 'flow.merge' '汇合' ([ordered]@{})))
    $nodes.Add((N 'result' 'flow.result' '放行判定' ([ordered]@{ okLabel = 'OK'; ngLabel = 'NG' })))
    $positions = @{
        load = @(40, 180); barcode = @(310, 180); validate = @(580, 180); trace = @(850, 180); guard = @(1120, 180)
        ocr = @(1390, 180); 'log-ok' = @(1660, 60); 'log-err' = @(1660, 320); merge = @(1930, 180); result = @(2200, 180)
    }
    foreach ($n in $nodes) {
        $p = $positions[$n['id']]
        $n['position']['x'] = $p[0]
        $n['position']['y'] = $p[1]
    }
    $edges = New-Object 'System.Collections.Generic.List[object]'
    $edges.Add((E 'c1' 'load' 'next' 'barcode' 'exec' 'control'))
    $edges.Add((E 'c2' 'barcode' 'next' 'validate' 'exec' 'control'))
    $edges.Add((E 'c3' 'validate' 'next' 'trace' 'exec' 'control'))
    $edges.Add((E 'c4' 'trace' 'next' 'guard' 'exec' 'control'))
    $edges.Add((E 'c5' 'guard' 'body' 'ocr' 'exec' 'control'))
    $edges.Add((E 'c6' 'ocr' 'next' 'merge' 'case1' 'control'))
    $edges.Add((E 'c7' 'guard' 'success' 'log-ok' 'exec' 'control'))
    $edges.Add((E 'c8' 'log-ok' 'next' 'merge' 'case2' 'control'))
    $edges.Add((E 'c9' 'guard' 'error' 'log-err' 'exec' 'control'))
    $edges.Add((E 'c10' 'log-err' 'next' 'merge' 'default' 'control'))
    $edges.Add((E 'c11' 'merge' 'next' 'result' 'exec' 'control'))
    Add-Data $edges 'load' 'image' 'barcode' 'image'
    Add-Data $edges 'load' 'image' 'ocr' 'image'
    Add-Data $edges 'barcode' 'text' 'validate' 'text'
    Add-Data $edges 'barcode' 'text' 'trace' 'a'
    Add-Data $edges 'validate' 'pass' 'result' 'pass'
    Add-Data $edges 'ocr' 'text' 'log-ok' 'message'
    Add-Data $edges 'guard' 'errorMessage' 'log-err' 'message'
    return ,[ordered]@{ nodes = $nodes; edges = $edges }
}

function A([string]$nodeId, [string]$field, $equals) {
    return ,[ordered]@{ nodeId = $nodeId; field = $field; equals = $equals }
}

function Run([string]$name, [string]$disposition, [string]$symptom, $images, $assertions) {
    return ,[ordered]@{
        name = $name
        disposition = $disposition
        symptom = $symptom
        images = $images
        assertions = $assertions
    }
}

function Img([string]$nodeId, [string]$file) {
    return ,[ordered]@{ Node = $nodeId; File = $file }
}

function Build-Runs($pairs) {
    $runs = New-Object 'System.Collections.Generic.List[object]'
    foreach ($pair in $pairs) { $runs.Add($pair) }
    return ,$runs
}

$reference = @{
    'electronic-dimension' = 6
    'injection-appearance' = 4
    'hardware-defect' = 8
    'thread-inspection' = 9
    'glue-bead' = 4
    'vacuum-part' = 8
    'battery-housing' = 4
    'connector-pins' = 7
    'traceability' = 7
    'multi-camera' = 9
}

$runtimeNote = '参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。'

function Render-Readme($spec) {
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# $($spec.Title)")
    $lines.Add('')
    $lines.Add($spec.Summary)
    $lines.Add('')
    $lines.Add("- 行业：$($spec.Industry)")
    $lines.Add("- 像素当量：$($spec.PixelScaleMm) mm/px（示例标定，现场以量块或标准件复校）")
    $lines.Add("- 配方文件：$($spec.Id)-workflow.json")
    $lines.Add("- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 ``VisionStudio:ReplayInputRoots``。")
    $lines.Add('')
    $lines.Add('## 节点连接')
    $lines.Add('')
    $lines.Add('```mermaid')
    $lines.Add($spec.Graph.Trim())
    $lines.Add('```')
    $lines.Add('')
    $lines.Add('## 参数')
    $lines.Add('')
    $lines.Add('| 节点 | 参数 | 说明 |')
    $lines.Add('| --- | --- | --- |')
    foreach ($p in $spec.Parameters) {
        $lines.Add("| ``$($p.nodeId)`` | ``$($p.name)`` | $($p.note) |")
    }
    $lines.Add('')
    $lines.Add('## 图像、预期结果与错误示例')
    $lines.Add('')
    $lines.Add('| 样本 | 图像 | 判定 | 说明 |')
    $lines.Add('| --- | --- | --- | --- |')
    foreach ($run in $spec.Runs) {
        $files = @()
        foreach ($k in @($run.images.Keys)) { $files += "$k → ``$($run.images[$k])``" }
        $expect = @()
        foreach ($a in $run.assertions) { $expect += "$($a.nodeId).$($a.field)=$($a.equals)" }
        $lines.Add("| $($run.name) | $($files -join '；') | $($run.disposition) | $($run.symptom)。断言：$($expect -join '，') |")
    }
    $lines.Add('')
    $lines.Add('## 运行耗时')
    $lines.Add('')
    $ref = $reference[$spec.Id]
    if ($ref -gt 0) {
        $lines.Add("合格件稳态参考 **$ref ms**。自动化测试预算 **$($spec.Budget) ms**。$runtimeNote")
    } else {
        $lines.Add("参考耗时尚未写入。自动化测试预算 **$($spec.Budget) ms**。$runtimeNote")
    }
    $lines.Add('')
    $lines.Add('## 现场部署')
    $lines.Add('')
    foreach ($item in $spec.Deployment) { $lines.Add("- $item") }
    $lines.Add('')
    return ($lines -join "`n")
}

function Add-Parameter($list, [string]$nodeId, [string]$name, [string]$note) {
    $list.Add([ordered]@{ nodeId = $nodeId; name = $name; note = $note })
}

# ---------- 规格 ----------

$chain = @()

$electronicParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $electronicParams 'load' 'path' '仓库根目录下的相对路径。从其他工作目录启动时改成绝对路径。'
Add-Parameter $electronicParams 'threshold' 'threshold' '80。背景约 32，本体和焊盘高于 200，中间留出光照余量。'
Add-Parameter $electronicParams 'blobs' 'minArea' '200。滤掉阈值噪声，保留焊盘（约 36×60）。'
Add-Parameter $electronicParams 'range-width' 'min/max' '175–185 px。按 0.02 mm/px，本体名义 3.60 mm，公差 ±0.10 mm。'
Add-Parameter $electronicParams 'range-height' 'min/max' '95–105 px。名义高度 2.00 mm。'
Add-Parameter $electronicParams 'range-count' 'min/max' '3–3。本体加两侧焊盘。缺一颗焊盘数量变成 2。'

$injectionParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $injectionParams 'threshold' 'threshold' '100。零件约 200，背景和缩痕约 28。'
Add-Parameter $injectionParams 'blobs' 'minArea' '200。飞边约 40×70，低于此值的反光点不计数。'
Add-Parameter $injectionParams 'range-count' 'min/max' '1–1。多一块亮斑就是飞边或异物。'
Add-Parameter $injectionParams 'range-area' 'min/max' '140700–140900。完整外形 440×320=140800。内部缩痕少 1200，落到窗口外。'

$threadParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $threadParams 'threshold' 'threshold' '80。背光下牙顶约 235，背景约 25。'
Add-Parameter $threadParams 'blobs' 'minArea' '100。正常牙顶 18×28=504。压溃牙顶 4×6=24 会被滤掉，数量因此少 1。'
Add-Parameter $threadParams 'range-count' 'min/max' '12–12。少牙和烂牙都表现为牙顶数量不足。'

$glueParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $glueParams 'threshold' 'threshold' '80。胶路约 235，背景约 30。'
Add-Parameter $glueParams 'blobs' 'minArea' '80。断胶后每一段仍要能留下。'
Add-Parameter $glueParams 'range-count' 'min/max' '1–1。两段及以上就是断胶。'
Add-Parameter $glueParams 'range-height' 'min/max' '16–20 px。水平胶路的外接高度就是胶宽，名义 18 px。过细、过宽都出这个窗口。'

$vacuumParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $vacuumParams 'threshold' 'threshold' '80。叶片和轮毂约 230，背景约 24。'
Add-Parameter $vacuumParams 'blobs' 'minArea' '200。滤掉灰尘，保留最小叶片（40×40）。'
Add-Parameter $vacuumParams 'range-count' 'min/max' '7–7。轮毂加 6 片叶片。少片是 6，多一块碎屑是 8。'
Add-Parameter $vacuumParams 'range-width' 'min/max' '76–84。最大斑点是轮毂，宽度 80。叶片粘连到轮毂时宽度会突然变大。'

$batteryParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $batteryParams 'threshold' 'threshold' '80。壳体约 210，背景约 22。'
Add-Parameter $batteryParams 'blobs' 'minArea' '1000。只保留壳体本身。'
Add-Parameter $batteryParams 'range-width' 'min/max' '390–410。名义宽度 400 px。'
Add-Parameter $batteryParams 'range-height' 'min/max' '230–250。名义高度 240 px。'
Add-Parameter $batteryParams 'range-area' 'min/max' '95500–96500。完整面积 96000。内部凹坑少 2000，外接矩形可以不变。'

$connectorParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $connectorParams 'threshold' 'threshold' '80。针约 240，塑壳背景约 26。'
Add-Parameter $connectorParams 'blobs' 'minArea' '50。短针面积仍可能超过此值，不能单靠面积剔除。'
Add-Parameter $connectorParams 'blobs' 'minHeight' '40。正常针高 48。弯针/短针高 16，会被滤掉，数量少 1。'
Add-Parameter $connectorParams 'range-count' 'min/max' '8–8。缺针和短针都是数量不足，用叠加层区分是哪一根。'
Add-Parameter $connectorParams 'range-height' 'min/max' '44–52。最大针的高度。全部偏短时即使数量被滤成 0 也会在这里失败。'

$hardwareParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $hardwareParams 'plate-threshold' 'threshold' '90，不反相。金属约 180，成为一块连通域。'
Add-Parameter $hardwareParams 'range-plate' 'min/max' '1–1。视场里必须有板面。全黑或过曝会变成 0 或碎裂。'
Add-Parameter $hardwareParams 'defect-threshold' 'threshold' '90，反相。只有低于 90 的暗划痕、凹坑成为前景。'
Add-Parameter $hardwareParams 'defect-blobs' 'minArea' '20。4 px 宽的划痕仍能留下，单像素噪声去掉。'
Add-Parameter $hardwareParams 'range-defect' 'min/max' '0–0。有任意一块暗缺陷即 NG。'

$traceParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $traceParams 'barcode' 'mode' '1d。这张标签是 Code 128。二维码工位改成 2d 或 all。'
Add-Parameter $traceParams 'barcode' 'preprocess' 'none。干净打印用 none 省节拍；激光刻印改 auto，并打开 tryDenoise。'
Add-Parameter $traceParams 'validate' 'expected' 'VS-LOT-20261218。放行只认这个批号，空文本和错号都是 NG。'
Add-Parameter $traceParams 'trace' 'template' 'LOT={a}。用条码文本拼追溯号，不要在日志节点里再写一套模板。'
Add-Parameter $traceParams 'ocr' 'dataPath' '留空时语言包缺失会进入 flow.try 的错误分支，只记警告，不把工站打成故障。现场填入 tessdata 目录（或设置 VISIONSTUDIO_TESSDATA 对应的目录）后，成功分支会记下识别文本。'
Add-Parameter $traceParams 'ocr' 'psm' 'singleline。人读行是一行批号。整版标签改成 auto 或 singleblock。'
Add-Parameter $traceParams 'guard' 'failurePolicy' 'route。OCR 失败走错误分支。改成 rethrow 会在语言包缺失时停线。'

$multiParams = New-Object 'System.Collections.Generic.List[object]'
Add-Parameter $multiParams 'load-top' 'path' '顶视离线图，代替顶视相机。现场改成 camera.syncCapture 加 frameset.image。'
Add-Parameter $multiParams 'load-side' 'path' '侧视离线图。两路像素当量不要混用。'
Add-Parameter $multiParams 'threshold-top' 'threshold' '80。顶视零件约 220，背景约 30。'
Add-Parameter $multiParams 'threshold-side' 'threshold' '80。侧视与顶视分开设，侧光往往更暗。'
Add-Parameter $multiParams 'range-width' 'min/max' '310–330。顶视名义宽度 320 px。'
Add-Parameter $multiParams 'range-height' 'min/max' '270–290。侧视名义高度 280 px。'
Add-Parameter $multiParams 'judge' 'op' 'and。任一路 NG，整件 NG。'

$specs = @(
    [ordered]@{
        Kind = 'chain'; Id = 'electronic-dimension'; Title = '电子元件尺寸检测'; Industry = 'SMT / 电子组装'
        Summary = '背光或同轴光下测量片式元件本体的宽高，并确认两侧焊盘都在。尺寸用最大斑点的外接矩形，数量用来抓缺焊盘。'
        PixelScaleMm = 0.02; Budget = 5000; Threshold = 80; MinArea = 200; OkFile = 'ok.png'
        Checks = (L ([ordered]@{ Id = 'width'; Port = 'width'; Min = 175; Max = 185; Name = '本体宽度' }) ([ordered]@{ Id = 'height'; Port = 'height'; Min = 95; Max = 105; Name = '本体高度' }) ([ordered]@{ Id = 'count'; Port = 'count'; Min = 3; Max = 3; Name = '本体加焊盘' }))
        Parameters = $electronicParams
        Graph = @'
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[斑点]
  blobs --> width[宽度窗口]
  blobs --> height[高度窗口]
  blobs --> count[数量窗口]
  width --> judge[与]
  height --> judge
  count --> judge
  judge --> result[OK/NG]
'@
        Deployment = (L '用远心或低畸变镜头，本体边缘不要被焊盘反光吞掉。焊盘和本体在二值图里必须断开，否则数量会从 3 变成 1，宽度也会把焊盘算进去。' '公差紧于 1 像素时，把宽度窗口换成 measure.caliper，不要继续用外接矩形。' '元件不能贴着视场边缘，贴边的斑点会被标成 touchesDomainBoundary，尺寸不可信。' '换料号只改三个窗口和像素当量，不要改分割阈值，除非照明变了。' '示例图没有丝印和基板纹理。基板反光多时在阈值前加 image.filter，method=median，核不要大于焊盘间隙。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '本体 180×100，左右焊盘都在' ([ordered]@{ load = 'images/ok.png' }) (L (A 'blobs' 'count' 3) (A 'blobs' 'width' 180) (A 'blobs' 'height' 100) (A 'blobs' 'area' 18000)))
            (Run 'ng-oversized' 'NG' '本体宽 250 px，约 5.00 mm，超出 ±0.10 mm' ([ordered]@{ load = 'images/ng-oversized.png' }) (L (A 'blobs' 'width' 250) (A 'blobs' 'count' 3) (A 'result' 'disposition' 'NG')))
            (Run 'ng-missing-pad' 'NG' '右侧焊盘缺失，尺寸仍合格但数量为 2' ([ordered]@{ load = 'images/ng-missing-pad.png' }) (L (A 'blobs' 'count' 2) (A 'blobs' 'width' 180) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('ok', 'oversized', 'missing-pad')
        Files = @{ ok = 'ok.png'; oversized = 'ng-oversized.png'; 'missing-pad' = 'ng-missing-pad.png' }
    }
    [ordered]@{
        Kind = 'chain'; Id = 'injection-appearance'; Title = '注塑件外观检测'; Industry = '注塑'
        Summary = '先确认视场里只有一个零件轮廓，再用面积抓内部缩痕。飞边是轮廓外的第二块亮斑。'
        PixelScaleMm = 0.05; Budget = 5000; Threshold = 100; MinArea = 200; OkFile = 'ok.png'
        Checks = (L ([ordered]@{ Id = 'count'; Port = 'count'; Min = 1; Max = 1; Name = '只有一个零件' }) ([ordered]@{ Id = 'area'; Port = 'area'; Min = 140700; Max = 140900; Name = '外形面积' }))
        Parameters = $injectionParams
        Graph = @'
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[斑点]
  blobs --> count[数量窗口]
  blobs --> area[面积窗口]
  count --> judge[与]
  area --> judge
  judge --> result[OK/NG]
'@
        Deployment = (L '高光塑料用穹顶光或偏振，避免把反光当成飞边。阈值 100 是按哑光件给的，换料后先看前景比例再动窗口。' '缩痕若与背景不同色，面积窗口会失效，改成第二路暗缺陷阈值，做法与五金件配方相同。' '零件必须完整落在视场内。被裁切的轮廓面积会掉出窗口，看起来像缩痕。' '飞边贴在轮廓上时两块斑点会粘成一块，数量仍是 1。间隙要留在二值图里，必要时把开运算核从无改为 3，但要同步放宽面积窗口。' '彩色件先走 image.channel 取饱和度或明度，不要直接对 BGR 原图阈值。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '单个完整轮廓，面积 140800' ([ordered]@{ load = 'images/ok.png' }) (L (A 'blobs' 'count' 1) (A 'blobs' 'area' 140800) (A 'blobs' 'width' 440)))
            (Run 'ng-sink' 'NG' '内部缩痕 40×30，外接矩形不变，面积少 1200' ([ordered]@{ load = 'images/ng-sink.png' }) (L (A 'blobs' 'count' 1) (A 'blobs' 'area' 139600) (A 'result' 'disposition' 'NG')))
            (Run 'ng-flash' 'NG' '轮廓外多一块飞边，数量为 2' ([ordered]@{ load = 'images/ng-flash.png' }) (L (A 'blobs' 'count' 2) (A 'blobs' 'width' 440) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('ok', 'sink', 'flash')
        Files = @{ ok = 'ok.png'; sink = 'ng-sink.png'; flash = 'ng-flash.png' }
    }
    [ordered]@{
        Kind = 'hardware'; Id = 'hardware-defect'; Title = '五金件缺陷检测'; Industry = '冲压 / 机加'
        Summary = '明场下金属板面应是一整块亮区域，暗划痕和凹坑走反相阈值。两路都通过才放行。'
        PixelScaleMm = 0.03; Budget = 5000
        Parameters = $hardwareParams
        Graph = @'
flowchart LR
  load[读图] --> plate[板面阈值]
  plate --> plateBlobs[板面斑点]
  plateBlobs --> plateOk[板面数量]
  load --> defect[暗缺陷阈值]
  defect --> defectBlobs[缺陷斑点]
  defectBlobs --> noDefect[缺陷数量为 0]
  plateOk --> judge[与]
  noDefect --> judge
  judge --> result[OK/NG]
'@
        Deployment = (L '这个示例是明场：缺陷比板面暗。拉丝、油污和刀纹会在反相阈值里变成假缺陷，现场先加 image.filter bilateral，再把缺陷 minArea 提到真实缺陷的下限。' '低角度暗场把划痕打成亮线时，关掉反相，改测亮缺陷。不要两套极性共用一个阈值。' '划痕如果横贯整张图，板面会被切成两块，板面数量窗口也会 NG。那是裁切到了视场边缘，不是算法把一条划痕数成两块。' '凹坑和划痕在这条配方里都是 NG，不区分类型。要分类时把缺陷斑点送进 flow.forEach，再量圆度。' '板面必须铺满标定过的区域。空工位是板面数量 0，应判 NG 或单独走空料分支，不要让它变成合格。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '均匀板面，暗缺陷数量 0' ([ordered]@{ load = 'images/ok.png' }) (L (A 'plate-blobs' 'count' 1) (A 'defect-blobs' 'count' 0) (A 'result' 'disposition' 'OK')))
            (Run 'ng-scratch' 'NG' '一条 360×4 的暗划痕' ([ordered]@{ load = 'images/ng-scratch.png' }) (L (A 'plate-blobs' 'count' 1) (A 'defect-blobs' 'count' 1) (A 'result' 'disposition' 'NG')))
            (Run 'ng-pit' 'NG' '一个 36×36 的暗凹坑' ([ordered]@{ load = 'images/ng-pit.png' }) (L (A 'defect-blobs' 'count' 1) (A 'defect-blobs' 'area' 1296) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('ok', 'scratch', 'pit')
        Files = @{ ok = 'ok.png'; scratch = 'ng-scratch.png'; pit = 'ng-pit.png' }
    }
    [ordered]@{
        Kind = 'chain'; Id = 'thread-inspection'; Title = '螺纹检测'; Industry = '紧固件'
        Summary = '背光轮廓里每个牙顶是一块独立亮斑。少牙和压溃牙顶都会让数量低于 12。'
        PixelScaleMm = 0.015; Budget = 5000; Threshold = 80; MinArea = 100; OkFile = 'ok.png'
        Checks = (L ([ordered]@{ Id = 'count'; Port = 'count'; Min = 12; Max = 12; Name = '牙顶数量' }))
        Parameters = $threadParams
        Graph = @'
flowchart LR
  load[读图] --> threshold[背光阈值]
  threshold --> blobs[牙顶斑点]
  blobs --> count[数量必须为 12]
  count --> result[OK/NG]
'@
        Deployment = (L '配方假设背光已把牙顶分成互不粘连的亮斑。正光或油膜会把相邻牙顶连成一块，数量立刻失真。' '压溃牙顶靠 minArea 滤掉，所以烂牙和少牙的判定都是数量不足。要区分时看被滤掉的 filteredOutCount。' '螺距没有在这条配方里测量。数量稳定后，用牙顶中心点做 measure 点距，窗口按螺距公差换算像素。' '螺栓转过一个角度，可见牙侧会变。固定旋转工装，或者先做外形定位再数牙。' '牙顶贴到图像上下边时高度会被裁切，可能被 minArea 误删。视场要包住完整牙型再留一圈背景。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '12 个完整牙顶' ([ordered]@{ load = 'images/ok.png' }) (L (A 'blobs' 'count' 12) (A 'blobs' 'height' 28) (A 'result' 'disposition' 'OK')))
            (Run 'ng-missing-tooth' 'NG' '第 7 牙缺失，数量 11' ([ordered]@{ load = 'images/ng-missing-tooth.png' }) (L (A 'blobs' 'count' 11) (A 'result' 'disposition' 'NG')))
            (Run 'ng-damaged-crest' 'NG' '第 7 牙只剩 4×6，被 minArea 滤掉，数量 11' ([ordered]@{ load = 'images/ng-damaged-crest.png' }) (L (A 'blobs' 'count' 11) (A 'blobs' 'filteredOutCount' 1) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('ok', 'missing-tooth', 'damaged-crest')
        Files = @{ ok = 'ok.png'; 'missing-tooth' = 'ng-missing-tooth.png'; 'damaged-crest' = 'ng-damaged-crest.png' }
    }
    [ordered]@{
        Kind = 'chain'; Id = 'glue-bead'; Title = '胶路检测'; Industry = '点胶'
        Summary = '水平胶路用连通域数量判断是否断开，用外接高度判断胶宽。过细和过宽走同一个高度窗口。'
        PixelScaleMm = 0.02; Budget = 5000; Threshold = 80; MinArea = 80; OkFile = 'ok.png'
        Checks = (L ([ordered]@{ Id = 'count'; Port = 'count'; Min = 1; Max = 1; Name = '胶路不断' }) ([ordered]@{ Id = 'height'; Port = 'height'; Min = 16; Max = 20; Name = '胶宽' }))
        Parameters = $glueParams
        Graph = @'
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[胶路斑点]
  blobs --> count[必须一段]
  blobs --> height[胶宽窗口]
  count --> judge[与]
  height --> judge
  judge --> result[OK/NG]
'@
        Deployment = (L '示例胶路是水平直线，外接高度等于胶宽。弯胶、折线胶不能用外接矩形当胶宽，应沿骨架或卡尺法向取样。' '断胶的间隙必须在二值图里断开。照明把间隙补亮时，数量仍是 1，漏检。' '胶宽窗口 16–20 对应名义 18 px、约 0.36 mm。换针头后重做像素当量，不要只改窗口。' '透明胶在浅色件上对比会反转。先确认胶是亮是暗，再决定要不要反相。' '节拍紧时不要加很大的闭运算去“补”断胶，那会把真断胶补成合格。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '一段 520×18 的胶' ([ordered]@{ load = 'images/ok.png' }) (L (A 'blobs' 'count' 1) (A 'blobs' 'height' 18) (A 'blobs' 'width' 520)))
            (Run 'ng-break' 'NG' '中间断开，变成两段' ([ordered]@{ load = 'images/ng-break.png' }) (L (A 'blobs' 'count' 2) (A 'result' 'disposition' 'NG')))
            (Run 'ng-thin' 'NG' '胶宽只剩 6 px' ([ordered]@{ load = 'images/ng-thin.png' }) (L (A 'blobs' 'count' 1) (A 'blobs' 'height' 6) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('ok', 'break', 'thin')
        Files = @{ ok = 'ok.png'; break = 'ng-break.png'; thin = 'ng-thin.png' }
    }
    [ordered]@{
        Kind = 'chain'; Id = 'vacuum-part'; Title = '吸尘器零部件检测'; Industry = '小家电'
        Summary = '叶轮按轮毂加 6 片叶片计数。少叶片和视场里的碎屑都会让数量离开 7，轮毂宽度用来确认没有粘连。'
        PixelScaleMm = 0.04; Budget = 5000; Threshold = 80; MinArea = 200; OkFile = 'ok.png'
        Checks = (L ([ordered]@{ Id = 'count'; Port = 'count'; Min = 7; Max = 7; Name = '轮毂加叶片' }) ([ordered]@{ Id = 'width'; Port = 'width'; Min = 76; Max = 84; Name = '轮毂宽度' }))
        Parameters = $vacuumParams
        Graph = @'
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[叶片斑点]
  blobs --> count[数量为 7]
  blobs --> width[轮毂宽度]
  count --> judge[与]
  width --> judge
  judge --> result[OK/NG]
'@
        Deployment = (L '叶片必须在二值图里和轮毂断开。背光不足时叶片根部会连上轮毂，数量变少、最大宽度变大，两个窗口会一起 NG。' '滤网孔检测是相反极性：孔是暗斑，不要把这套亮叶片参数直接套到滤网。' '碎屑只要大于 minArea 就会让数量变成 8。现场灰尘多时提高 minArea，但不要高过最小叶片。' '这个示例不看叶片角度。缺的是固定位置的一片时，改用模板位置或分区 ROI，而不是只看总数。' '塑料件反光会把一片叶子切成两块。优先改照明，再考虑 3×3 闭运算，闭完要重新数合格件的数量。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '轮毂加 6 片叶片' ([ordered]@{ load = 'images/ok.png' }) (L (A 'blobs' 'count' 7) (A 'blobs' 'width' 80) (A 'result' 'disposition' 'OK')))
            (Run 'ng-missing-blade' 'NG' '少一片叶片，数量 6' ([ordered]@{ load = 'images/ng-missing-blade.png' }) (L (A 'blobs' 'count' 6) (A 'blobs' 'width' 80) (A 'result' 'disposition' 'NG')))
            (Run 'ng-debris' 'NG' '视场里多一块碎屑，数量 8' ([ordered]@{ load = 'images/ng-debris.png' }) (L (A 'blobs' 'count' 8) (A 'blobs' 'width' 80) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('ok', 'missing-blade', 'debris')
        Files = @{ ok = 'ok.png'; 'missing-blade' = 'ng-missing-blade.png'; debris = 'ng-debris.png' }
    }
    [ordered]@{
        Kind = 'chain'; Id = 'battery-housing'; Title = '电池壳体检测'; Industry = '电池'
        Summary = '壳体同时卡宽度、高度和面积。内部凹坑不一定改变外接矩形，所以面积窗口单独存在。'
        PixelScaleMm = 0.05; Budget = 5000; Threshold = 80; MinArea = 1000; OkFile = 'ok.png'
        Checks = (L ([ordered]@{ Id = 'width'; Port = 'width'; Min = 390; Max = 410; Name = '壳体宽度' }) ([ordered]@{ Id = 'height'; Port = 'height'; Min = 230; Max = 250; Name = '壳体高度' }) ([ordered]@{ Id = 'area'; Port = 'area'; Min = 95500; Max = 96500; Name = '壳体面积' }))
        Parameters = $batteryParams
        Graph = @'
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[壳体斑点]
  blobs --> width[宽度]
  blobs --> height[高度]
  blobs --> area[面积]
  width --> judge[与]
  height --> judge
  area --> judge
  judge --> result[OK/NG]
'@
        Deployment = (L '铝合金壳体高光会在边缘缺一块，面积和宽度一起漂。用偏振或穹顶光，让边缘是连续的。' '凹坑若开在外轮廓上，外接矩形也会变，宽度窗口和面积窗口可能同时 NG。这是预期行为。' '壳体贴着图像边时，宽度是被裁过的，不能拿去和图纸比。视场四边留出背景。' '像素当量 0.05 mm/px 只对这组合成图有效。换相机或工作距离后用标准块重标，再换算三个窗口。' '要检出壳口密封面的细划痕时，这条外形配方不够，另加五金件那种暗缺陷支路，不要把面积窗口收得比照明噪声还紧。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '400×240 的完整壳体，面积 96000' ([ordered]@{ load = 'images/ok.png' }) (L (A 'blobs' 'width' 400) (A 'blobs' 'height' 240) (A 'blobs' 'area' 96000)))
            (Run 'ng-dent' 'NG' '内部凹坑 50×40，外宽仍是 400，面积 94000' ([ordered]@{ load = 'images/ng-dent.png' }) (L (A 'blobs' 'width' 400) (A 'blobs' 'area' 94000) (A 'result' 'disposition' 'NG')))
            (Run 'ng-warped' 'NG' '壳体宽 470 px，超出宽度窗口' ([ordered]@{ load = 'images/ng-warped.png' }) (L (A 'blobs' 'width' 470) (A 'blobs' 'height' 240) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('ok', 'dent', 'warped')
        Files = @{ ok = 'ok.png'; dent = 'ng-dent.png'; warped = 'ng-warped.png' }
    }
    [ordered]@{
        Kind = 'chain'; Id = 'connector-pins'; Title = '连接器检测'; Industry = '连接器'
        Summary = '数针，并用最小高度把弯针、短针滤掉。缺针和短针的放行结果都是数量不为 8。'
        PixelScaleMm = 0.02; Budget = 5000; Threshold = 80; MinArea = 50; OkFile = 'ok.png'
        BlobExtra = [ordered]@{ minHeight = 40 }
        Checks = (L ([ordered]@{ Id = 'count'; Port = 'count'; Min = 8; Max = 8; Name = '针数' }) ([ordered]@{ Id = 'height'; Port = 'height'; Min = 44; Max = 52; Name = '最高针' }))
        Parameters = $connectorParams
        Graph = @'
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[针脚斑点]
  blobs --> count[针数 8]
  blobs --> height[针高窗口]
  count --> judge[与]
  height --> judge
  judge --> result[OK/NG]
'@
        Deployment = (L '针和塑壳的对比要稳定。塑壳被打亮时针会和壳体粘成一块，数量变成 1。' 'minHeight 40 会把 16 px 的短针滤掉。缺针和短针因此都是 count=7，操作员要看叠加层才知道是缺还是短。' '针距没有测量。数量稳定后，按从左到右的中心点检查节距，弯针往往节距变而高度还在。' '金属针的反光可能把一根针切成两截。先把光改成偏振，不要靠提高 minArea 把半截针藏起来。' '不同孔位数是不同配方或不同窗口，不要在 8 针窗口里“兼容”6 针。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '8 根高度 48 的针' ([ordered]@{ load = 'images/ok.png' }) (L (A 'blobs' 'count' 8) (A 'blobs' 'height' 48) (A 'result' 'disposition' 'OK')))
            (Run 'ng-missing-pin' 'NG' '缺第 5 根针，数量 7' ([ordered]@{ load = 'images/ng-missing-pin.png' }) (L (A 'blobs' 'count' 7) (A 'blobs' 'height' 48) (A 'result' 'disposition' 'NG')))
            (Run 'ng-bent-pin' 'NG' '第 4 根针高只有 16，被 minHeight 滤掉' ([ordered]@{ load = 'images/ng-bent-pin.png' }) (L (A 'blobs' 'count' 7) (A 'blobs' 'height' 48) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('ok', 'missing-pin', 'bent-pin')
        Files = @{ ok = 'ok.png'; 'missing-pin' = 'ng-missing-pin.png'; 'bent-pin' = 'ng-bent-pin.png' }
    }
    [ordered]@{
        Kind = 'trace'; Id = 'traceability'; Title = 'OCR 和条码追溯'; Industry = '追溯'
        Summary = 'Code 128 批号等于 VS-LOT-20261218 才放行，并把批号拼成追溯字符串。OCR 放在 flow.try 里：语言包没配好只记警告，不把工站打成故障。'
        PixelScaleMm = 0.04; Budget = 15000
        Parameters = $traceParams
        Graph = @'
flowchart LR
  load[读标签] --> barcode[一维码]
  barcode --> validate[批号校验]
  validate --> trace[拼追溯号]
  trace --> guard[Try]
  guard --> ocr[OCR]
  guard --> logOk[记录识别文本]
  guard --> logErr[记录未就绪]
  ocr --> merge[汇合]
  logOk --> merge
  logErr --> merge
  merge --> result[OK/NG]
  validate --> result
'@
        Deployment = (L '示例的放行条件是条码文本，不是 OCR。人读行也必须一致时，把 OCR 成功分支里的文本再送进 text.validate，并和条码结果做与，然后再接到 flow.result。' 'ocr.dataPath 留空是为了让没装语言包的环境也能跑通条码。现场要填 tessdata 目录，语言用 eng 或 eng+chi_sim，并确认 eng.traineddata 在该目录。' '条码四周要留静区。ROI 不能裁进条码。预处理 none 只适合干净打印；DPM 改 preprocess=auto，并打开 tryDenoise。' '错号、无码都是 NG，工站应继续运行并出站 NG，不要把“没读到”做成异常停机。停机留给 flow.try 捕获不到的程序错误。' '追溯字符串不要拼客户隐私字段。这个示例只有批号。若标签上有序列号以外的个人信息，日志节点保持 redactSensitive。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '码文为 VS-LOT-20261218，追溯号 LOT=VS-LOT-20261218' ([ordered]@{ load = 'images/ok.png' }) (L (A 'barcode' 'count' 1) (A 'barcode' 'text' 'VS-LOT-20261218') (A 'validate' 'pass' $true) (A 'trace' 'textValue' 'LOT=VS-LOT-20261218') (A 'result' 'disposition' 'OK')))
            (Run 'ng-wrong-lot' 'NG' '码文是另一个批号' ([ordered]@{ load = 'images/ng-wrong-lot.png' }) (L (A 'barcode' 'text' 'VS-LOT-REJECTED') (A 'validate' 'pass' $false) (A 'result' 'disposition' 'NG')))
            (Run 'ng-no-code' 'NG' '标签上没有条码' ([ordered]@{ load = 'images/ng-no-code.png' }) (L (A 'barcode' 'count' 0) (A 'barcode' 'found' $false) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @()
        Files = @{}
    }
    [ordered]@{
        Kind = 'multi'; Id = 'multi-camera'; Title = '多相机联合检测'; Industry = '多工位 / 多相机'
        Summary = '顶视看宽度，侧视看高度，两路都在窗口内才放行。离线图像代替两台相机，连接顺序与现场同步采集后的处理一致。'
        PixelScaleMm = 0.05; Budget = 5000
        Parameters = $multiParams
        Graph = @'
flowchart LR
  top[顶视读图] --> topTh[顶视阈值]
  topTh --> topBlobs[顶视斑点]
  topBlobs --> width[宽度窗口]
  width --> side[侧视读图]
  side --> sideTh[侧视阈值]
  sideTh --> sideBlobs[侧视斑点]
  sideBlobs --> height[高度窗口]
  width --> judge[与]
  height --> judge
  judge --> result[OK/NG]
'@
        Deployment = (L '现场把两个 image.load 换成 camera.syncCapture 和 frameset.image，相机号与组号要和同步组配置一致。处理节点和窗口可以不动。' '顶视和侧视各自标定。这个示例顶视名义宽 320 px、侧视名义高 280 px，不能共用一个毫米当量去解释两个数。' '任一路 NG 整件 NG。不要因为顶视合格就把侧视短料放行。' '同步触发的时间差要进同步组的容差。离线示例没有触发等待，测得的耗时不含曝光和传输。' '两路照明独立。侧视往往更暗，阈值不要复制顶视后就不再看前景比例。')
        Runs = (Build-Runs @(
            (Run 'ok' 'OK' '顶视宽 320，侧视高 280' ([ordered]@{ 'load-top' = 'images/top-ok.png'; 'load-side' = 'images/side-ok.png' }) (L (A 'blobs-top' 'width' 320) (A 'blobs-side' 'height' 280) (A 'result' 'disposition' 'OK')))
            (Run 'ng-top-wide' 'NG' '顶视宽 400，侧视仍合格' ([ordered]@{ 'load-top' = 'images/top-wide.png'; 'load-side' = 'images/side-ok.png' }) (L (A 'blobs-top' 'width' 400) (A 'blobs-side' 'height' 280) (A 'result' 'disposition' 'NG')))
            (Run 'ng-side-short' 'NG' '侧视高 180，顶视仍合格' ([ordered]@{ 'load-top' = 'images/top-ok.png'; 'load-side' = 'images/side-short.png' }) (L (A 'blobs-top' 'width' 320) (A 'blobs-side' 'height' 180) (A 'result' 'disposition' 'NG')))
        ))
        Variants = @('top-ok', 'top-wide', 'side-ok', 'side-short')
        Files = @{ 'top-ok' = 'top-ok.png'; 'top-wide' = 'top-wide.png'; 'side-ok' = 'side-ok.png'; 'side-short' = 'side-short.png' }
    }
)

if (Test-Path $OutRoot) { Remove-Item $OutRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $OutRoot | Out-Null

$catalog = New-Object 'System.Collections.Generic.List[object]'
foreach ($spec in $specs) {
    $dir = Join-Path $OutRoot $spec.Id
    $imgDir = Join-Path $dir 'images'
    New-Item -ItemType Directory -Force -Path $imgDir | Out-Null
    if ($spec.Id -eq 'traceability') {
        Draw-Label (Join-Path $imgDir 'ok.png') 'VS-LOT-20261218'
        Draw-Label (Join-Path $imgDir 'ng-wrong-lot.png') 'VS-LOT-REJECTED'
        Draw-Label (Join-Path $imgDir 'ng-no-code.png') ''
    } else {
        foreach ($variant in $spec.Variants) {
            Draw-Variant $spec.Id $variant (Join-Path $imgDir $spec.Files[$variant])
        }
    }
    $built = switch ($spec.Kind) {
        'chain' { Build-Chain $spec }
        'hardware' { Build-Hardware $spec }
        'multi' { Build-Multi $spec }
        'trace' { Build-Trace $spec }
        default { throw "unknown kind $($spec.Kind)" }
    }
    $workflow = [ordered]@{
        id = $spec.Id
        name = $spec.Title
        nodes = $built.nodes
        edges = $built.edges
    }
    Save-Json (Join-Path $dir "$($spec.Id)-workflow.json") $workflow
    $recipe = [ordered]@{
        id = $spec.Id
        title = $spec.Title
        industry = $spec.Industry
        summary = $spec.Summary
        workflow = "$($spec.Id)-workflow.json"
        pixelScaleMm = $spec.PixelScaleMm
        parameters = $spec.Parameters
        graph = $spec.Graph.Trim()
        runs = $spec.Runs
        runtime = [ordered]@{
            budgetMs = $spec.Budget
            referenceMs = [int]$reference[$spec.Id]
            note = $runtimeNote
        }
        deployment = $spec.Deployment
    }
    Save-Json (Join-Path $dir 'recipe.json') $recipe
    Save-Text (Join-Path $dir 'README.md') (Render-Readme $spec)
    $catalog.Add([ordered]@{
        id = $spec.Id
        title = $spec.Title
        industry = $spec.Industry
        directory = $spec.Id
        workflow = "$($spec.Id)/$($spec.Id)-workflow.json"
    })
    Write-Output "generated $($spec.Id)"
}

$index = New-Object System.Collections.Generic.List[string]
$index.Add('# 商业化示例配方')
$index.Add('')
$index.Add('这里是完整工序，不是单节点演示。每个目录都可以单独导入：配方 JSON、合成图像、参数、节点连接、预期结果、耗时预算、错误样本和现场注意事项。')
$index.Add('')
$index.Add('图像用固定几何生成，和配方里的窗口对齐。它们不是产线照片。导入后把 `image.load` 的路径换成现场金样，并把目录加入 `VisionStudio:ReplayInputRoots`。')
$index.Add('')
$index.Add('| 配方 | 行业 | 目录 |')
$index.Add('| --- | --- | --- |')
foreach ($spec in $specs) {
    $index.Add("| [$($spec.Title)]($($spec.Id)/README.md) | $($spec.Industry) | ``$($spec.Id)`` |")
}
$index.Add('')
$index.Add('重新生成：')
$index.Add('')
$index.Add('```powershell')
$index.Add('powershell -NoProfile -File scripts/commercial-recipes/generate.ps1')
$index.Add('```')
$index.Add('')
$index.Add('在仓库根目录执行。生成器会先清空 `samples/commercial`。')
$index.Add('')
Save-Text (Join-Path $OutRoot 'README.md') ($index -join "`n")
Save-Json (Join-Path $OutRoot 'catalog.json') ([ordered]@{ version = 1; recipes = $catalog })
Write-Output 'commercial recipes ready'
