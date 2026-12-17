param([string]$Python = 'python')

$ErrorActionPreference = 'Stop'
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..')
Push-Location $repoRoot
try {
    & (Join-Path $PSScriptRoot 'gen1_codes.ps1')
    & (Join-Path $PSScriptRoot 'gen2_codes.ps1')
    & (Join-Path $PSScriptRoot 'gen3_codes.ps1')

    foreach ($script in 'gen1_images.py', 'gen2_images.py', 'gen3_images.py', 'gen4_images.py') {
        & $Python (Join-Path $PSScriptRoot $script)
        if ($LASTEXITCODE -ne 0) { throw "$script failed with exit code $LASTEXITCODE." }
    }
}
finally {
    Pop-Location
}
