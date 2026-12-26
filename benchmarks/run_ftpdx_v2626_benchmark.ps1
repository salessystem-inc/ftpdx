param(
    [int]$Iterations = 5,
    [int]$Files = 534,
    [int]$Workers = 8,
    [int[]]$RttMsList = @(0, 50, 100),
    [string]$Modes = "OverwriteUpload",
    [string]$Backup = "0,1",
    [int]$TimeoutSeconds = 0,
    [string]$OutputDir = ".\benchmark_results_v2626"
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$stamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd_HHmmss")
$shortGuid = [Guid]::NewGuid().ToString("N").Substring(0, 6)
$runId = "v2.6.26_${stamp}_${Files}files_${Workers}w_${shortGuid}"

$env:FTPDX_BENCH_RUN = "1"
$env:FTPDX_BENCH_RUN_ID = $runId
$env:FTPDX_BENCH_RTTS = ($RttMsList -join ",")
$env:FTPDX_BENCH_FILES = "$Files"
$env:FTPDX_BENCH_ITERATIONS = "$Iterations"
$env:FTPDX_BENCH_WORKERS = "$Workers"
$env:FTPDX_BENCH_MODES = $Modes
$env:FTPDX_BENCH_BACKUP = $Backup
if ($TimeoutSeconds -gt 0) { $env:FTPDX_BENCH_TIMEOUT_SECONDS = "$TimeoutSeconds" } else { Remove-Item Env:\FTPDX_BENCH_TIMEOUT_SECONDS -ErrorAction SilentlyContinue }
$env:FTPDX_BENCH_OUTDIR = (Resolve-Path $OutputDir).Path
$runFolder = Join-Path $env:FTPDX_BENCH_OUTDIR $runId

Write-Host "=== FTPDX v2.6.26 Auto-Command 2.0 Loopback WAN Benchmark ==="
Write-Host "RunId: $runId | Files: $Files | Iterations: $Iterations | Workers: $Workers | Modes: $Modes | Backup: $Backup | SimulatedDelays: $($env:FTPDX_BENCH_RTTS) ms"
Write-Host "Output Folder (unique per run; previous runs are never overwritten): $runFolder"

dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release `
    --filter "FullyQualifiedName~V241_P2_06_WanBenchmarkEngine_MeasuresActualTransferTimeRttCommandsAndExportsCsvJson" `
    --logger "console;verbosity=normal"
$benchExit = $LASTEXITCODE

Write-Host "Raw CSV : $(Join-Path $runFolder 'results.csv')"
Write-Host "Raw JSON: $(Join-Path $runFolder 'results.json')"
if ($benchExit -ne 0) {
    Write-Error "Benchmark finished with one or more failed/timed-out conditions (exit code $benchExit). Raw data was preserved at $runFolder."
    exit $benchExit
}
