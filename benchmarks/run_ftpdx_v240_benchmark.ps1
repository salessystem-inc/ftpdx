param(
    [int]$Iterations = 5,
    [int[]]$RttMsList = @(0, 1, 10, 30, 50, 100, 200),
    [string]$OutputDir = ".\benchmark_results_v240",
    [string]$Filter = "FullyQualifiedName~AutoCommand2Tests"
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$timestamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd_HHmmssZ")
$csvPath = Join-Path $OutputDir "ftpdx_v240_benchmark_$timestamp.csv"
$jsonPath = Join-Path $OutputDir "ftpdx_v240_benchmark_$timestamp.json"

Write-Host "=== FTPDX v2.4.0 Auto-Command 2.0 Reproducible Benchmark Harness ==="
Write-Host "Iterations: $Iterations | RTTs: $($RttMsList -join ',') ms | Output: $OutputDir"

$records = @()
for ($i = 1; $i -le $Iterations; $i++) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release --filter $Filter --logger "console;verbosity=minimal"
    $sw.Stop()
    $records += [PSCustomObject]@{
        Iteration = $i
        TimestampUtc = (Get-Date).ToUniversalTime().ToString("O")
        Filter = $Filter
        WallSeconds = [Math]::Round($sw.Elapsed.TotalSeconds, 3)
        DotNetVersion = (dotnet --version)
        OS = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
    }
}

$sorted = $records | Sort-Object WallSeconds
$median = $sorted[[int][Math]::Floor($sorted.Count / 2)].WallSeconds
$minVal = $sorted[0].WallSeconds
$maxVal = $sorted[-1].WallSeconds

$records | Export-Csv -NoTypeInformation -Encoding UTF8 -Path $csvPath
@{
    version = "2.4.0"
    generatedAtUtc = (Get-Date).ToUniversalTime().ToString("O")
    iterations = $Iterations
    rttMatrixMs = $RttMsList
    summary = @{ medianSeconds = $median; minSeconds = $minVal; maxSeconds = $maxVal; spreadSeconds = [Math]::Round($maxVal - $minVal, 3) }
    runs = $records
} | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 -Path $jsonPath

Write-Host "Benchmark complete. Median=${median}s Min=${minVal}s Max=${maxVal}s"
Write-Host "CSV : $csvPath"
Write-Host "JSON: $jsonPath"
