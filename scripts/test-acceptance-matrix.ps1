<#
.SYNOPSIS
    9.2 兼容矩阵与 8 维验收检查脚本。
.DESCRIPTION
    覆盖：Windows x64、Linux x64/ARM64 编译探测、无 GPU CPU 回退、有 GPU 探测、
    中文路径、非 ASCII 用户名、无管理员权限。
#>
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$backend = Join-Path $root 'backend'

Write-Host '=== 1. Windows x64 构建与兼容矩阵基线 ===' -ForegroundColor Cyan
dotnet build (Join-Path $backend 'src\VisionStudio.Api\VisionStudio.Api.csproj') -c $Configuration --no-restore
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '=== 2. Linux x64 / Linux ARM64 跨平台编译验证 ===' -ForegroundColor Cyan
dotnet build (Join-Path $backend 'src\VisionStudio.Algorithms.Onnx\VisionStudio.Algorithms.Onnx.csproj') -c $Configuration -r linux-x64 --no-self-contained
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet build (Join-Path $backend 'src\VisionStudio.Algorithms.Onnx\VisionStudio.Algorithms.Onnx.csproj') -c $Configuration -r linux-arm64 --no-self-contained
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '=== 3. 中文路径、非 ASCII 用户名、无管理员权限与 CPU/GPU 回退验证 ===' -ForegroundColor Cyan
dotnet test (Join-Path $backend 'tests\VisionStudio.Api.Tests\VisionStudio.Api.Tests.csproj') -c $Configuration --filter "FullyQualifiedName~CompatibilityAcceptanceTests"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '=== 4. 串口 (System.IO.Ports 10.0.16) 回归验证 ===' -ForegroundColor Cyan
dotnet test (Join-Path $backend 'tests\VisionStudio.Engine.Tests\VisionStudio.Engine.Tests.csproj') -c $Configuration --no-build --filter "FullyQualifiedName~CustomProtocolEnhancementTests"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '8 维验收脚本（本机可执行维度）全部通过。Linux x64 / Linux ARM64 运行时请在对应 CI 腿执行。' -ForegroundColor Green
