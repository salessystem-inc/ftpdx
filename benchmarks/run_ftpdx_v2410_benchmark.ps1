param(
    [int]$Iterations = 5,
    [int]$Files = 534,
    [int]$Workers = 8,
    [int[]]$RttMsList = @(0, 50, 100),
    [string]$Modes = "OverwriteUpload",
    [string]$Backup = "0,1",
    [int]$TimeoutSeconds = 0,
    [string]$OutputDir = ".\benchmark_results_v2410"
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$env:FTPDX_BENCH_RUN = "1"
$env:FTPDX_BENCH_RTTS = ($RttMsList -join ",")
$env:FTPDX_BENCH_FILES = "$Files"
$env:FTPDX_BENCH_ITERATIONS = "$Iterations"
$env:FTPDX_BENCH_WORKERS = "$Workers"
$env:FTPDX_BENCH_MODES = $Modes
$env:FTPDX_BENCH_BACKUP = $Backup
if ($TimeoutSeconds -gt 0) { $env:FTPDX_BENCH_TIMEOUT_SECONDS = "$TimeoutSeconds" } else { Remove-Item Env:\FTPDX_BENCH_TIMEOUT_SECONDS -ErrorAction SilentlyContinue }
$env:FTPDX_BENCH_OUTDIR = (Resolve-Path $OutputDir).Path

Write-Host "=== FTPDX v2.4.10 Auto-Command 2.0 Loopback WAN Benchmark ==="
Write-Host "Files: $Files | Iterations: $Iterations | Workers: $Workers | Modes: $Modes | Backup: $Backup | SimulatedDelays: $($env:FTPDX_BENCH_RTTS) ms"
Write-Host "TimeoutSeconds: $(if ($TimeoutSeconds -gt 0) { $TimeoutSeconds } else { 'Auto-scaled per dataset & delay' })"
Write-Host "CSV & atomic JSON results are flushed incrementally after each individual run."

dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release `
    --filter "FullyQualifiedName~V241_P2_06_WanBenchmarkEngine_MeasuresActualTransferTimeRttCommandsAndExportsCsvJson" `
    --logger "console;verbosity=normal"
$benchExit = $LASTEXITCODE

Write-Host "Raw CSV : $(Join-Path $env:FTPDX_BENCH_OUTDIR 'ftpdx_v2410_wan_benchmark.csv')"
Write-Host "Raw JSON: $(Join-Path $env:FTPDX_BENCH_OUTDIR 'ftpdx_v2410_wan_benchmark.json')"
if ($benchExit -ne 0) {
    Write-Error "Benchmark finished with one or more failed/timed-out conditions (exit code $benchExit). Raw data was preserved."
    exit $benchExit
}
