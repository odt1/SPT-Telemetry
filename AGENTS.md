# AGENTS.md - Zero-Setup Guide for Coding Agents

This file gives an AI coding agent everything needed to discover, verify, and operate `SPT-Telemetry` from a cold start with zero prior context.

## 1. First-Step Discovery (Always Run First)

Run the built-in environment doctor in JSON mode before issuing any capture, benchmark, or build command:

```powershell
.\telem.ps1 doctor --json
```

If Python is invoked directly (without PowerShell):

```powershell
python tools\telem\cli.py doctor --json
```

Inspect the JSON output to determine:

- `tools.duckdb.found`: Required for `bundle`, `report`, `compare`, and `sql`. If missing, instruct the user to run `winget install DuckDB.cli`.
- `tools.wpr.found`, `tools.xperf.found`, `tools.presentmon.found`, and `is_admin`: Optional for basic snapshots/frametime A/B/probes/allocation profiling, required for `--etw` and `--presentmon`. When `is_admin` is `false`, hand the user a single copy-paste **Administrator PowerShell** command for `--etw --presentmon` runs instead of running them un-elevated.
- `control_plane.reachable` and `control_plane.remote_control_enabled`: Whether `EscapeFromTarkov.exe` is currently running with `ODT-Telemetry.dll` listening on `http://127.0.0.1:7777` and whether remote control (`action`, `bench`, `probe`, `alloc`, `smoke`) is enabled. Both `Control Plane -> Enable HTTP Control Plane` and `Control Plane -> Enable Remote Control` default to `false` for end-user safety and can be toggled live in BepInEx `F12` without restarting the game.
- `spt_root.path` and `captures_dir.path`: Resolved automatically from `TELEM_SPT_PATH`, `SPT_PATH`, parent directory auto-detection, or default `C:\Games\SPT`.

## 2. Read the Operational Skill & Reference Docs

- **[`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md)**: Full operational runbook (every CLI command, domain, mutator, DuckDB view, confound interpretation, and step-by-step workflows). Load this before running captures or benchmarks.
- **[`docs/HTTP_API.md`](docs/HTTP_API.md)**: Exact REST endpoints, snapshot query parameters, action payloads, mutator prefixes, `ExperimentSpec`, and `ProbeSpec` schemas.
- **[`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md)**: All 66 `frames.csv` columns, `capture.duckdb` tables/views, `report.json` schema, and parsing patterns.
- **[`docs/WORKFLOWS.md`](docs/WORKFLOWS.md)**: Detailed recipes for shadows, scopes, bots, UI rebuilds, 150-mod audits, and offline Unity/Mono PDB setup.
- **[`examples/`](examples/)**: Copy-ready preset templates, SQL cookbook, PowerShell script, and Python parser.

## 3. Hard Operational Rules (Prevent Common Agent Mistakes)

1. **Never guess CLI flags or HTTP payloads**: Check `skills/spt-telemetry/SKILL.md`, `docs/HTTP_API.md`, or `.\telem.ps1 <subcmd> --help` first.
2. **Windows PowerShell 5.1 quote stripping**: PowerShell 5.1 strips unescaped `"` passed to native executables (`python`, `duckdb`, etc.). Always pass JSON bodies via `--file <path>` or stdin (`@' {...} '@ | .\telem.ps1 action <domain> <verb> --file -`), never inline double-quoted JSON strings.
3. **Never run `xperf` without `-quiet`**: Unquiet `xperf` writes directly to `CONOUT$` and corrupts interactive terminals. The `telem` Python modules enforce `-quiet` and strictly offline `_NT_SYMBOL_PATH` automatically; preserve this if invoking `xperf` directly.
4. **Resolve Mono JIT symbols while the game is still running**: JIT code addresses change on every launch and are unresolvable once the process exits. `capture`, `bench --etw`, and `smoke` call `/jit/resolve` automatically immediately after `wpr -stop`.
5. **Respect Alt-Tab focus and countdown**: `capture`, `bench`, `probe`, and `alloc` wait `--delay 3` seconds by default, warn if the game window is not in the foreground, and beep on completion (`--beep`). Unfocused benchmarks can invert small CPU/render deltas, so instruct the user to keep the game focused during A/B runs.
6. **Control confounds in A/B benchmarks**:
   - Lock clear sun (`"lock_weather": true` and `"weather": {"cloud_density": -1.0, "fog": 0.0, "rain": 0.0}`) for rendering/shadow tests so clouds never cross `0.4` (where the game disables sun shadows).
   - Set `settle_sec` (globally or per-phase) long enough for the mutator being tested (`>= 1.3 s` for weather/sun updates; `>= 8–10 s` for multi-frame budgeted state machines).
   - Keep `"interleave_baselines": true` so `report.md` evaluates each test against the mean of its left and right flanking baselines and flags drift, sawtooth jitter, or engine bursts.
7. **Never stop a running game or server you did not start**, and never overwrite user plugin configs permanently (`core/set_config` defaults to `persist: false` and `BenchRunner` disables `SaveOnConfigSet` during sweeps and restores all mutations on finish or abort).
8. **BepInEx version safety when modifying C#**: `[BepInPlugin]` requires a numeric `System.Version`. `build/Spt.Common.targets` automatically strips `-prerelease` suffixes into `ModInfo.Version` while exposing the full string in `ModInfo.DisplayVersion`.

## 4. Build & Test Verification

```powershell
# Compile client plugin without deploying over a running game
dotnet build Client\Telemetry.Client.csproj -c Debug -p:SptDeploy=false

# Rebuild native DLLs (Native/OdtAllocProf.dll + Native/OdtHangWatch.dll) via MSYS2 UCRT64 gcc
# Required before Release builds if either DLL is missing or after editing Native/*.c (verifies zero msvcrt.dll imports)
& 'C:\Program Files\Git\bin\bash.exe' Native/build.sh

# Offline C# contract self-checks (66-column CSV alignment, presets, ETW GUID, numeric BepInVersion, M3/M6 & v0.21.4 wiring)
# Pass -p:SptPath="D:\Games\SPT" when SPT is not in C:\Games\SPT
dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj

# Host Python + DuckDB + ETW + PresentMon + triage + smoke pipeline test suite
python -W default -m unittest discover -s tools\telem\tests -v

# Release ZIP packaging -> dist/SPT-Telemetry-<version>.zip
# Cleans Client\bin\Release, verifies required plugin/native/preset/host files, and writes '/' ZIP entries
pwsh -NoProfile -File tools\package.ps1
# Optional non-default SPT path:
pwsh -NoProfile -File tools\package.ps1 -SptPath "D:\Games\SPT"
```
