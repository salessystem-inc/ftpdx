# FTPDX v2.4.4 Auto-Command 2.0 WAN Benchmark Suite

Reproducible loopback benchmark comparing `Auto-Command 2.0 OFF` vs `ON` across:
- **Transfer Modes**: `NewUpload`, `OverwriteUpload`, `NewDownload`, `OverwriteDownload`
- **Auto-Backup**: `0` (OFF) and `1` (ON) — verifies backup file SHA-256 integrity
- **Simulated Server Command Delays**: `0, 1, 10, 30, 50, 100, 200` ms (clearly separated from `MeasuredNoopRttMs`, which measures 3 pure control-connection `NOOP` round-trips and records `unmeasured` / `null` when unavailable)
- **Datasets**: Arbitrary file count via `-Files` / `--files` (e.g., `534`, `1000`, `10000`)
- **Output**: Raw CSV (`ftpdx_v244_wan_benchmark.csv`) & JSON (`ftpdx_v244_wan_benchmark.json`) with per-phase timings (`PreScanMs`, `BackupMs`, `PreSwapMs`, `TempVerifyMs`, `RenameMs`, `PostVerifyMs`, `JournalMs`), SHA-256 match rate, and group `median`/`min`/`max`/`spread` across iterations.

## Run
- Windows: `./benchmarks/run_ftpdx_v244_benchmark.ps1 -Files 534 -Iterations 5 -Workers 8`
- macOS / Linux: `./benchmarks/run_ftpdx_v244_benchmark.sh --files 534 --iterations 5 --workers 8`

> **External Clients / v2.3 Comparison**: Run the same dataset on an external server or `tc netem` link with FileZilla, WinSCP, FFFTP, and FTPDX v2.3.32/v2.4.4, noting differences in concurrency, encryption, safe two-stage swap, auto-backup, and WAL journaling.
