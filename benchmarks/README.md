# FTPDX v2.4.10 Auto-Command 2.0 WAN Benchmark Suite

Reproducible loopback benchmark comparing `Auto-Command 2.0 OFF` vs `ON` across:
- **Transfer Modes**: `OverwriteUpload`, `NewUpload`, `NewDownload`, `OverwriteDownload`
- **Auto-Backup**: `0` (OFF) and `1` (ON) — verifies backup SHA-256 integrity on existing files and records `N/A` / `null` when no backup targets exist.
- **Accurate Failure/Timeout Telemetry**: Captures actual elapsed wall time, actual server command counts, and process memory even on timeout/failure; records unmeasured fields as `N/A` / `null` (never `0` / `0.0%`); computes `MiB/s` from actual transferred bytes; distinguishes `UnprocessedCount` and `Sha256Status` (`Verified` / `Mismatch` / `Unverified`).
- **Atomic Persistence & Exit Code**: Appends CSV and atomically replaces JSON (`.tmp` -> `.json`) after every run; reports `Total/Succeeded/Failed/TimedOut` summary and returns a non-zero exit code if any condition fails or times out.

## Run Representative Benchmark (534 & 1,000 files, 0/50/100ms, 5 iterations)
- Windows (1-run smoke first): `./benchmarks/run_ftpdx_v2410_benchmark.ps1 -Files 534 -Iterations 1 -Workers 8 -RttMsList @(0,50,100) -Modes "OverwriteUpload" -Backup "0,1"`
- Windows (5-run full): `./benchmarks/run_ftpdx_v2410_benchmark.ps1 -Files 534 -Iterations 5 -Workers 8 -RttMsList @(0,50,100) -Modes "OverwriteUpload" -Backup "0,1"`
- macOS / Linux: `./benchmarks/run_ftpdx_v2410_benchmark.sh --files 534 --iterations 5 --workers 8 --rtts "0,50,100" --modes "OverwriteUpload" --backup "0,1"`

> **v2.3.32 & External Clients Comparison**: Run the identical dataset against the same server/network with FTPDX v2.3.32, v2.4.10 (OFF/ON), FileZilla, WinSCP, and FFFTP, documenting differences in concurrency, encryption, safe two-stage swap, auto-backup, and WAL journaling.
