param(
  [string]$Baseline = "ci/node-benchmark-baseline.json",
  [string]$Output = "artifacts/node-benchmark-result.json",
  [string]$Profile = "standard",
  [int]$Samples = 5,
  [int]$Warmup = 2,
  [int]$TolerancePercent = 10,
  [string]$Only = "",
  [string]$MachineLabel = "",
  [switch]$UpdateBaseline
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

function Resolve-RepoPath([string]$Path) {
  if ([System.IO.Path]::IsPathRooted($Path)) { return $Path }
  return Join-Path $root $Path
}

$project = Join-Path $root "backend/src/VisionStudio.Benchmark.Cli/VisionStudio.Benchmark.Cli.csproj"
$resolvedBaseline = Resolve-RepoPath $Baseline
$resolvedOutput = Resolve-RepoPath $Output

$benchArgs = @(
  "run", "--project", $project, "--configuration", "Release", "--",
  "--node-bench",
  "--baseline", $resolvedBaseline,
  "--output", $resolvedOutput,
  "--profile", $Profile,
  "--samples", $Samples,
  "--warmup", $Warmup,
  "--p95-tolerance-percent", $TolerancePercent
)
if ($Only) { $benchArgs += @("--only", $Only) }
if ($MachineLabel) { $benchArgs += @("--machine-label", $MachineLabel) }
if ($UpdateBaseline) { $benchArgs += "--update-baseline" }

dotnet @benchArgs
$exitCode = $LASTEXITCODE
if ($exitCode -ne 0) {
  [Console]::Error.WriteLine("Node benchmark exited with code $exitCode (10=P95 regression requires review, 11=benchmark failure, 12=config/infrastructure/dataset mismatch).")
}
exit $exitCode
