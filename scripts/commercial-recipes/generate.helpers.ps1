# 商用配方生成脚本的纯函数辅助（由 generate.ps1 点源加载）。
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

