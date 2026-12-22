param(
    [int]$Iterations = 5,
    [int]$Files = 534,
    [int]$Workers = 8,
    [int[]]$RttMsList = @(0, 1, 10, 30, 50, 100, 200),
    [string]$OutputDir = ".\benchmark_results_v243"
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$env:FTPDX_BENCH_RUN = "1"
$env:FTPDX_BENCH_RTTS = ($RttMsList -join ",")
$env:FTPDX_BENCH_FILES = "$Files"
$env:FTPDX_BENCH_ITERATIONS = "$Iterations"
$env:FTPDX_BENCH_WORKERS = "$Workers"
$env:FTPDX_BENCH_OUTDIR = (Resolve-Path $OutputDir).Path

Write-Host "=== FTPDX v2.4.3 Auto-Command 2.0 Real WAN Loopback Benchmark ==="
Write-Host "Files: $Files | Iterations: $Iterations | Workers: $Workers | RTTs: $($env:FTPDX_BENCH_RTTS) ms"
Write-Host "OutputDir: $($env:FTPDX_BENCH_OUTDIR)"
Write-Host "NOTE: Transfer wall time, measured RTT, server commands, files/s, MiB/s, and SHA-256 100% verification are measured INSIDE the transfer engine (not dotnet test startup time)."

dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release `
    --filter "FullyQualifiedName~V241_P2_06_WanBenchmarkEngine_MeasuresActualTransferTimeRttCommandsAndExportsCsvJson" `
    --logger "console;verbosity=normal"

Write-Host "Raw CSV : $(Join-Path $env:FTPDX_BENCH_OUTDIR 'ftpdx_v243_wan_benchmark.csv')"
Write-Host "Raw JSON: $(Join-Path $env:FTPDX_BENCH_OUTDIR 'ftpdx_v243_wan_benchmark.json')"
