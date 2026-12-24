# FTPDX v2.4.9 Auto-Command 2.0 WAN Benchmark Suite

Reproducible loopback benchmark comparing `Auto-Command 2.0 OFF` vs `ON` across:
- **Transfer Modes**: `NewUpload`, `OverwriteUpload`, `NewDownload`, `OverwriteDownload`
- **Auto-Backup**: `0` (OFF) and `1` (ON) — verifies backup SHA-256 integrity on existing files and records `N/A` / `null` when no backup targets exist (`NewUpload` or `Backup OFF`).
- **Simulated Server Command Delays**: `0, 1, 10, 30, 50, 100, 200` ms (`SimulatedCommandDelayMs`), clearly distinguished from `MeasuredNoopResponseMs` (3 control `NOOP` commands including server delay; `unmeasured` / `null` when unavailable).
- **Configurable / Auto-Scaled Timeout**: Full benchmarks are never capped at the 120s unit-test timeout; timeout scales automatically with `fileCount`, `SimulatedCommandDelayMs`, and `workers` (or override via `-TimeoutSeconds` / `--timeout-seconds`).
- **Incremental Persistence**: Every individual run appends immediately to `ftpdx_v249_wan_benchmark.csv` and updates `ftpdx_v249_wan_benchmark.json` (with `RunStatus`, `PeakWorkingSetMiB`, per-phase timings, and group `median`/`min`/`max`/`spread`).

## Run Representative Benchmark (534 & 1,000 files, 0/50/100ms, 5 iterations)
- Windows: `./benchmarks/run_ftpdx_v249_benchmark.ps1 -Files 534 -Iterations 5 -Workers 8 -RttMsList @(0,50,100) -Modes "OverwriteUpload" -Backup "0,1"`
- macOS / Linux: `./benchmarks/run_ftpdx_v249_benchmark.sh --files 534 --iterations 5 --workers 8 --rtts "0,50,100" --modes "OverwriteUpload" --backup "0,1"`

> **v2.3.32 & External Clients Comparison**: Run the identical dataset against the same server/network with FTPDX v2.3.32, v2.4.9 (OFF/ON), FileZilla, WinSCP, and FFFTP, documenting concurrency, encryption, two-stage swap, auto-backup, and WAL differences.
