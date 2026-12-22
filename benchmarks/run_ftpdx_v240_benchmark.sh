#!/usr/bin/env bash
set -euo pipefail
ITERATIONS=5
OUTPUT_DIR="./benchmark_results_v240"
FILTER="FullyQualifiedName~AutoCommand2Tests"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --iterations) ITERATIONS="$2"; shift 2 ;;
    --output-dir) OUTPUT_DIR="$2"; shift 2 ;;
    --filter) FILTER="$2"; shift 2 ;;
    *) shift ;;
  esac
done

mkdir -p "$OUTPUT_DIR"
TS="$(date -u +%Y%m%d_%H%M%SZ)"
CSV_PATH="$OUTPUT_DIR/ftpdx_v240_benchmark_${TS}.csv"
echo "Iteration,TimestampUtc,Filter,WallSeconds,OS" > "$CSV_PATH"

echo "=== FTPDX v2.4.0 Auto-Command 2.0 Reproducible Benchmark Harness ==="
for i in $(seq 1 "$ITERATIONS"); do
  START_NS=$(date +%s%N 2>/dev/null || python3 -c 'import time; print(int(time.time()*1e9))')
  dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release --filter "$FILTER" --logger "console;verbosity=minimal"
  END_NS=$(date +%s%N 2>/dev/null || python3 -c 'import time; print(int(time.time()*1e9))')
  WALL_SEC=$(python3 -c "print(f'{($END_NS - $START_NS)/1e9:.3f}')")
  echo "${i},$(date -u +%Y-%m-%dT%H:%M:%SZ),\"${FILTER}\",${WALL_SEC},\"$(uname -srm)\"" >> "$CSV_PATH"
done
echo "Saved raw benchmark CSV: $CSV_PATH"
