$ErrorActionPreference = 'Stop'
$zxing = Join-Path $env:USERPROFILE '.nuget\packages\zxing.net\0.16.11\lib\net45\zxing.dll'
if (-not (Test-Path $zxing)) { throw "ZXing.Net 0.16.11 not found at $zxing. Run 'dotnet restore' first." }
Add-Type -Path $zxing
Add-Type -AssemblyName System.Drawing

$out = Join-Path $PSScriptRoot '..\..\samples\test_images\codes-and-ocr\Unlabeled'
New-Item -ItemType Directory -Force -Path $out | Out-Null

function New-Code([string]$format, [string]$payload, [int]$w, [int]$h, [int]$margin, [string]$file) {
    $writer = New-Object ZXing.BarcodeWriter
    $opts = New-Object ZXing.Common.EncodingOptions
    $opts.Width = $w
    $opts.Height = $h
    $opts.Margin = $margin
    $writer.Options = $opts
    $writer.Format = [ZXing.BarcodeFormat]::$format
    $bmp = $writer.Write($payload)
    $bmp.Save((Join-Path $out $file), [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Output "generated $file"
}

New-Code 'CODE_128' 'VS-LOT-20261202-07' 760 300 30 'barcode-code128-02.png'
New-Code 'CODE_128' '20261201A004829' 640 240 30 'barcode-code128-03.png'
New-Code 'QR_CODE' 'https://visionstudio.local/part/SN-005120' 400 400 4 'qr-sample-02.png'
New-Code 'DATA_MATRIX' 'VS-DM-20261201-01' 400 400 20 'datamatrix-sample-01.png'
