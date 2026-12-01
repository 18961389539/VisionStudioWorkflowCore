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

New-Code 'PDF_417' 'VS-PDF417-20261203' 520 320 12 'pdf417-sample.png'
New-Code 'AZTEC' 'VS-AZTEC-20261203' 420 420 8 'aztec-sample.png'
New-Code 'QR_CODE' 'VS-20261203-SN006731' 160 160 2 'qr-sample-small.png'
