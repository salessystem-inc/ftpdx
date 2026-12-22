# FTPDX v2.4.0 WAN / Command-Efficiency Benchmark Suite

Reproducible benchmark harness comparing:
- FTPDX v2.3.x (latest stable)
- FTPDX v2.4.0 (`Auto-Command 2.0 OFF`)
- FTPDX v2.4.0 (`Auto-Command 2.0 ON`)
- External clients (FileZilla, WinSCP, FFFTP) when installed on the test machine

## Test Matrix
- **Simulated RTTs**: `0ms`, `1ms`, `10ms`, `30ms`, `50ms`, `100ms`, `200ms`
- **Datasets**:
  - `small_100`: 100 files (1–10 KiB)
  - `small_1000`: 1,000 files (1–10 KiB)
  - `small_10000`: 10,000 files (1–10 KiB)
  - `medium_1000`: 1,000 files (100 KiB–1 MiB)
  - `website_534`: 534 mixed-size website files
  - `large_10x100m`: 10 files x 100 MiB
  - `huge_1x1g`: 1 file x 1 GiB
- **Modes**: New Upload, Full Overwrite, Partial Overwrite, New Download, Overwrite Download, Auto-Backup ON/OFF, Auto-Command 2.0 ON/OFF.
- **Repetitions**: 5 runs per condition (records median, min, max, spread, data-arrival vs. UI-completion time, and raw JSON/CSV).

> **Safety Difference Note**: FileZilla / WinSCP / FFFTP perform direct `STOR` overwrites without FTPDX's safe two-stage swap, pre-overwrite auto-backup, post-publish verification, or crash-safe WAL journal. Always report both standard-settings comparisons and equal-concurrency comparisons alongside these safety differences.

## Execution
- Windows (PowerShell 7): `./benchmarks/run_ftpdx_v240_benchmark.ps1 -Iterations 5 -OutputDir ./benchmark_results`
- macOS / Linux (Bash): `./benchmarks/run_ftpdx_v240_benchmark.sh --iterations 5 --output-dir ./benchmark_results`
