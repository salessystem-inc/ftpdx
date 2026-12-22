#!/usr/bin/env bash
set -euo pipefail
ITERATIONS=5
FILES=534
WORKERS=8
RTTS="0,1,10,30,50,100,200"
MODES="OverwriteUpload,NewUpload,NewDownload,OverwriteDownload"
BACKUP="0,1"
OUTPUT_DIR="./benchmark_results_v244"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --iterations) ITERATIONS="$2"; shift 2 ;;
    --files) FILES="$2"; shift 2 ;;
    --workers) WORKERS="$2"; shift 2 ;;
    --rtts) RTTS="$2"; shift 2 ;;
    --modes) MODES="$2"; shift 2 ;;
    --backup) BACKUP="$2"; shift 2 ;;
    --output-dir) OUTPUT_DIR="$2"; shift 2 ;;
    *) shift ;;
  esac
done

mkdir -p "$OUTPUT_DIR"
ABS_OUT="$(cd "$OUTPUT_DIR" && pwd)"

export FTPDX_BENCH_RUN=1
export FTPDX_BENCH_RTTS="$RTTS"
export FTPDX_BENCH_FILES="$FILES"
export FTPDX_BENCH_ITERATIONS="$ITERATIONS"
export FTPDX_BENCH_WORKERS="$WORKERS"
export FTPDX_BENCH_MODES="$MODES"
export FTPDX_BENCH_BACKUP="$BACKUP"
export FTPDX_BENCH_OUTDIR="$ABS_OUT"

echo "=== FTPDX v2.4.4 Auto-Command 2.0 Loopback WAN Benchmark ==="
echo "Files: $FILES | Iterations: $ITERATIONS | Workers: $WORKERS | Modes: $MODES | Backup: $BACKUP | Delays: $RTTS ms"

dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release \
  --filter "FullyQualifiedName~V241_P2_06_WanBenchmarkEngine_MeasuresActualTransferTimeRttCommandsAndExportsCsvJson" \
  --logger "console;verbosity=normal"

echo "Raw CSV : $ABS_OUT/ftpdx_v244_wan_benchmark.csv"
echo "Raw JSON: $ABS_OUT/ftpdx_v244_wan_benchmark.json"
