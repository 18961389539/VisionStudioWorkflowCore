$ErrorActionPreference = 'Stop'
$zxing = Join-Path $env:USERPROFILE '.nuget\packages\zxing.net\0.16.11\lib\net45\zxing.dll'
if (-not (Test-Path $zxing)) { throw "ZXing.Net 0.16.11 not found at $zxing. Run 'dotnet restore' first." }
Add-Type -Path $zxing
Add-Type -AssemblyName System.Drawing

$out = Join-Path $PSScriptRoot '_work'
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

New-Code 'CODE_128' 'VS-LOT-20261203-01' 600 220 20 'barcode-base.png'
New-Code 'QR_CODE' 'https://visionstudio.local/part/SN-006731' 400 400 4 'qr-base.png'
New-Code 'DATA_MATRIX' 'VS-DM-20261203-02' 400 400 20 'dm-base.png'
