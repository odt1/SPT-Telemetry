# AGENTS.md - Zero-Setup Guide for Coding Agents

This file gives an AI coding agent everything needed to discover, verify, and operate `SPT-Telemetry` v2.0 from a cold start with zero prior context.

## 1. First-Step Discovery (Always Run First)

Run the self-contained native `telem.exe` doctor in JSON mode before issuing any capture, benchmark, or build command:

```powershell
.\telem.ps1 doctor --json
# Or directly with the NativeAOT binary:
.\telem.exe doctor --json
```

Inspect the JSON output to determine:

- `control_plane.reachable`, `control_plane.version`, and `control_plane.remote_control_enabled`: Whether `EscapeFromTarkov.exe` is currently running with `ODT-Telemetry.dll` listening on `http://127.0.0.1:7777` and whether remote control (`action`, `inspect`, `bench`, `probe`, `gpuprobe`, `alloc`, `smoke`) is enabled. Both `Control Plane -> Enable HTTP Control Plane` and `Control Plane -> Enable Remote Control` default to `false` for end-user safety and toggle live in BepInEx `F12` without restarting.
- `tools.duckdb.found`, `tools.wpr.found`, `tools.xperf.found`, `tools.presentmon.found`, and `is_admin`: All four external tools are **strictly optional** in v2.0 (`report`, `triage`, `diff`, `explain`, `logs`, `timeline`, `errors`, `harmony`, `configs`, `snap`, `crash`, `gpuprobe`, `probe`, `alloc`, `bench`, and `smoke` run natively inside `telem.exe` with zero Python and zero DuckDB). DuckDB is only needed for ad-hoc `telem sql`; WPR/xperf/PresentMon are only needed for `--wpr` / `--presentmon`, `telem waits`, and `telem butterfly`. When `is_admin` is `false`, hand the user a copy-paste **Administrator PowerShell** command for `--wpr` / `--presentmon` runs instead of running them un-elevated.
- `spt_root` and `captures_dir`: Resolved automatically from `TELEM_SPT_PATH`, `SPT_PATH`, parent directory auto-detection, or default `C:\Games\SPT`.

## 2. Read the Operational Skill & Reference Docs

- **[`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md)**: Full operational runbook (every v2.0 CLI subcommand, domain, mutator, confound check, and step-by-step workflow). Load this before running captures, benchmarks, or offline triage.
- **[`docs/HTTP_API.md`](docs/HTTP_API.md)**: Exact REST endpoints (`/gpuprobe/*`, batched `/action/core/inspect`, `/snapshot/player_state`, mutators, `ExperimentSpec` with `camera_pan` and `capture_screenshots`, `ProbeSpec`).
- **[`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md)**: All 70 `frames.csv` columns, `session_heartbeat.csv`, `crash_raw.json`, `BundleSummary` JSON schema, and SQL schema.
- **[`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)**: Shared C# core (`Telemetry.Shared`), NativeAOT `telem.exe`, 3-layer Crash Watchdog (`Preloader` + `OdtHangWatch.dll` + `telem crash`), and D3D11 `gpuprobe`.

## 3. Hard Operational Rules (Prevent Common Agent Mistakes)

1. **Never guess CLI flags or HTTP payloads**: Check `.\telem.exe --help`, `skills/spt-telemetry/SKILL.md`, or `docs/HTTP_API.md` first.
2. **Windows PowerShell 5.1 quote stripping**: PowerShell 5.1 strips unescaped `"` passed to native executables (`telem.exe`, `duckdb.exe`, etc.). Always pass JSON bodies via `--file <path>` or stdin (`@' {...} '@ | .\telem.exe action <domain>/<verb> --file -`), never inline double-quoted JSON strings.
3. **Never run `xperf` without `-quiet`**: Unquiet `xperf` writes directly to `CONOUT$` and corrupts interactive terminals. `telem.exe` enforces `-quiet` and strictly offline `_NT_SYMBOL_PATH` (`srv*C:\symbols`) automatically; preserve this if invoking `xperf` directly.
4. **Always build `Client` with `-p:SptDeploy=false` while EFT is running**: Never stop a running `EscapeFromTarkov.exe` or `SPT.Server.exe` you did not start.
5. **Control confounds in A/B benchmarks & shader runs**:
   - Check `GPU_CLOCK_CONFOUND` warnings (>8% median GPU clock swing across phases) before trusting small GPU deltas.
   - Lock clear sun (`"lock_weather": true`, `"weather": {"cloud_density": -1.0, "fog": 0.0, "rain": 0.0}`) for rendering/shadow tests so clouds never cross `0.4`.
   - Use `"camera_pan"` for temporal shaders (`XeGTAO + NRD`, TAA, DLSS) and `"capture_screenshots": true` for paired visual QA across phases.
   - Run `.\telem.exe bench --validate <preset>` against the live game before running a sweep to verify every `bepinex:` mutator key still exists.
6. **Never overwrite user configs permanently**: `core/set_config` defaults to `persist: false` and `BenchRunner` sets `SaveOnConfigSet = false` during sweeps and restores all mutations on finish or abort.
7. **BepInEx version safety when modifying C#**: `[BepInPlugin]` requires a numeric `System.Version`. `build/Spt.Common.targets` strips `-prerelease` suffixes into `ModInfo.Version` while exposing the full string in `ModInfo.DisplayVersion`.
8. **Shared wire contract (`Telemetry.Shared`)**: `Client` serializes DTOs with `Newtonsoft.Json` (`SnakeCaseNamingStrategy`) and `Host` parses them with `System.Text.Json` source-gen (`TelemetryJsonContext`, `SnakeCaseLower`). Keep `SharedV2Tests` passing whenever modifying shared DTOs.

## 4. Build & Test Verification

```powershell
# Build preloader and client plugin (pass -p:SptDeploy=false while EFT is running)
dotnet build Preloader\Telemetry.Preloader.csproj -c Debug
dotnet build Client\Telemetry.Client.csproj -c Debug -p:SptDeploy=false

# Publish self-contained NativeAOT telem.exe (requires MSVC linker via VS devshell)
devshell; dotnet publish Host\Telem.Cli.csproj -c Release -r win-x64

# Rebuild native DLLs (Native/OdtAllocProf.dll + Native/OdtHangWatch.dll) via MSYS2 UCRT64 gcc
# Required after editing Native/*.c (enforces -Wall -Wextra -Werror and verifies zero msvcrt.dll imports)
& 'C:\Program Files\Git\bin\bash.exe' Native/build.sh

# Full offline C# + Shared v2 + Host v2 + PrivacyScrubber canary + NativeAOT golden-zip test suite (34 tests)
dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj

# Release ZIP packaging -> dist/SPT-Telemetry-<version>.zip
pwsh -NoProfile -File tools\package.ps1
```
