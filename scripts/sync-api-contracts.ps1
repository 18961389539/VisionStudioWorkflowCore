<#
.SYNOPSIS
    统一同步后端 OpenAPI 快照与前端生成类型，并可选校验工作区是否存在未提交差异。
.DESCRIPTION
    流程：
      1. 构建后端 VisionStudio.Api（除非指定 -SkipBuild）；
      2. 导出 OpenAPI 快照到 frontend/src/generated/openapi.json；
      3. 生成 frontend/src/generated/api-types.ts；
      4. 生成 frontend/src/generated/typeBindings.ts；
      5. 若指定 -Check，执行 git diff --exit-code frontend/src/generated，存在差异时失败退出。
#>
param(
    [switch]$Check,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$apiProject = Join-Path $root 'backend/src/VisionStudio.Api/VisionStudio.Api.csproj'
$exportScript = Join-Path $PSScriptRoot 'export-openapi.ps1'
$frontendDir = Join-Path $root 'frontend'

function Assert-ExitCode([string]$Step) {
    if ($LASTEXITCODE -ne 0) {
        throw "Step '$Step' failed with exit code $LASTEXITCODE."
    }
}

if (-not $SkipBuild) {
    Write-Host '[1/4] Building VisionStudio.Api...'
    dotnet build $apiProject
    Assert-ExitCode 'dotnet build'
}
else {
    Write-Host '[1/4] Skipping dotnet build (-SkipBuild).'
}

Write-Host '[2/4] Exporting OpenAPI snapshot...'
& $exportScript

Write-Host '[3/4] Generating TypeScript API types and type bindings...'
Push-Location $frontendDir
try {
    npm run generate:api-types
    Assert-ExitCode 'npm run generate:api-types'

    npm run generate:type-bindings
    Assert-ExitCode 'npm run generate:type-bindings'
}
finally {
    Pop-Location
}

if ($Check) {
    Write-Host '[4/4] Checking git diff for frontend/src/generated...'
    Push-Location $root
    try {
        git --no-pager diff --exit-code -- frontend/src/generated
        if ($LASTEXITCODE -ne 0) {
            Write-Host ''
            Write-Host 'ERROR: frontend/src/generated is out of sync with backend DTOs.' -ForegroundColor Red
            Write-Host 'Run "pwsh scripts/sync-api-contracts.ps1" locally and commit the updated files.' -ForegroundColor Yellow
            exit 1
        }
        Write-Host 'OK: frontend/src/generated is in sync with backend DTOs.'
    }
    finally {
        Pop-Location
    }
}
else {
    Write-Host '[4/4] Done. Review git diff in frontend/src/generated and commit if changed.'
}
