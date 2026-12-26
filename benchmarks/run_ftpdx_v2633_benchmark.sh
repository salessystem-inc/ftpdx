#!/usr/bin/env bash
set -euo pipefail
ITERATIONS=5
FILES=534
WORKERS=8
RTTS="0,50,100"
MODES="OverwriteUpload"
BACKUP="0,1"
TIMEOUT_SECONDS=0
OUTPUT_DIR="./benchmark_results_v2633"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --iterations) ITERATIONS="$2"; shift 2 ;;
    --files) FILES="$2"; shift 2 ;;
    --workers) WORKERS="$2"; shift 2 ;;
    --rtts) RTTS="$2"; shift 2 ;;
    --modes) MODES="$2"; shift 2 ;;
    --backup) BACKUP="$2"; shift 2 ;;
    --timeout-seconds) TIMEOUT_SECONDS="$2"; shift 2 ;;
    --output-dir) OUTPUT_DIR="$2"; shift 2 ;;
    *) shift ;;
  esac
done

mkdir -p "$OUTPUT_DIR"
ABS_OUT="$(cd "$OUTPUT_DIR" && pwd)"
STAMP="$(date -u +%Y%m%d_%H%M%S)"
SHORT_ID="$(printf '%06x' $((RANDOM * 256 + RANDOM % 256)))"
RUN_ID="v2.6.33_${STAMP}_${FILES}files_${WORKERS}w_${SHORT_ID}"
RUN_FOLDER="${ABS_OUT}/${RUN_ID}"

export FTPDX_BENCH_RUN=1
export FTPDX_BENCH_RUN_ID="$RUN_ID"
export FTPDX_BENCH_RTTS="$RTTS"
export FTPDX_BENCH_FILES="$FILES"
export FTPDX_BENCH_ITERATIONS="$ITERATIONS"
export FTPDX_BENCH_WORKERS="$WORKERS"
export FTPDX_BENCH_MODES="$MODES"
export FTPDX_BENCH_BACKUP="$BACKUP"
if [[ "$TIMEOUT_SECONDS" -gt 0 ]]; then
  export FTPDX_BENCH_TIMEOUT_SECONDS="$TIMEOUT_SECONDS"
else
  unset FTPDX_BENCH_TIMEOUT_SECONDS || true
fi
export FTPDX_BENCH_OUTDIR="$ABS_OUT"

echo "=== FTPDX v2.6.33 Auto-Command 2.0 Loopback WAN Benchmark ==="
echo "RunId: $RUN_ID | Files: $FILES | Iterations: $ITERATIONS | Workers: $WORKERS | Modes: $MODES | Backup: $BACKUP | Delays: $RTTS ms"
echo "Output Folder (unique per run): $RUN_FOLDER"

set +e
dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release \
  --filter "FullyQualifiedName~V241_P2_06_WanBenchmarkEngine_MeasuresActualTransferTimeRttCommandsAndExportsCsvJson" \
  --logger "console;verbosity=normal"
BENCH_EXIT=$?
set -e

echo "Raw CSV : $RUN_FOLDER/results.csv"
echo "Raw JSON: $RUN_FOLDER/results.json"
if [[ "$BENCH_EXIT" -ne 0 ]]; then
  echo "ERROR: Benchmark finished with one or more failed/timed-out conditions (exit code $BENCH_EXIT). Raw data preserved at $RUN_FOLDER." >&2
  exit "$BENCH_EXIT"
fi
