# FTPDX v2.6.17 Auto-Command 2.0 WAN Benchmark Suite

Reproducible loopback benchmark comparing `Auto-Command 2.0 OFF` vs `ON` across:
- **Unique Run Folders (Non-Overwriting)**: Every run creates `benchmark_results_v2617/v2.6.17_<YYYYMMDD_HHMMSS>_<Files>files_<Workers>w_<id>/results.csv` and `results.json` automatically so previous runs are never overwritten.
- **Separated Telemetry**: Separates `ActualTransferredBytes` (network transfer counter; `0` stays `0`, unmeasured is `N/A`/`null`) from `VerifiedDataBytes` (SHA-256 verified file total), and separates `PeakWorkingSetMiB` from `EndWorkingSetMiB`.
- **Transfer Modes & Backup**: `OverwriteUpload`, `NewUpload`, `NewDownload`, `OverwriteDownload` × Backup `0`/`1`, with `N/A` backup integrity when no backup targets exist.
- **Atomic Persistence & Exit Code**: Appends CSV and atomically replaces JSON (`.tmp` -> `results.json`) after every run; returns non-zero exit code if any condition fails or times out.

## Run
- Windows (1-run smoke): `./benchmarks/run_ftpdx_v2617_benchmark.ps1 -Files 534 -Iterations 1 -Workers 8 -RttMsList @(0,50,100) -Modes "OverwriteUpload" -Backup "0,1"`
- Windows (5-run full): `./benchmarks/run_ftpdx_v2617_benchmark.ps1 -Files 534 -Iterations 5 -Workers 8 -RttMsList @(0,50,100) -Modes "OverwriteUpload" -Backup "0,1"`
- macOS / Linux: `./benchmarks/run_ftpdx_v2617_benchmark.sh --files 534 --iterations 5 --workers 8 --rtts "0,50,100" --modes "OverwriteUpload" --backup "0,1"`
