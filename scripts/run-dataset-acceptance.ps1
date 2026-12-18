<#
.SYNOPSIS
    Run VisionStudio algorithm sample-level acceptance evaluation across datasets/.
#>
param(
    [string]$Category = '',
    [string]$Version = '',
    [string]$Output = 'artifacts/dataset-acceptance-report.json'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cli = Join-Path $root 'backend/src/VisionStudio.Benchmark.Cli/VisionStudio.Benchmark.Cli.csproj'
$ppocr = Join-Path $root 'backend/src/VisionStudio.Plugin.PpOcr/VisionStudio.Plugin.PpOcr.csproj'

dotnet build $ppocr --nologo -v q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Failed to build VisionStudio.Plugin.PpOcr.' }

$cliArgs = @('--dataset-acceptance', '--datasets-root', (Join-Path $root 'datasets'), '--output', (Join-Path $root $Output))
if (-not [string]::IsNullOrWhiteSpace($Category)) { $cliArgs += @('--category', $Category) }
if (-not [string]::IsNullOrWhiteSpace($Version)) { $cliArgs += @('--version', $Version) }

dotnet run --project $cli -- @cliArgs
exit $LASTEXITCODE
