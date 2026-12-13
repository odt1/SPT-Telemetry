---
name: spt-telemetry
description: >-
  Run offline zip/crash forensics, live QPC-synchronized captures, bracketed A/B sweeps, per-stage D3D11 GPU/ComputeBuffer probes, surgical Harmony probes, Mono allocation profiling, and 200-mod bug/Harmony/leak audits against an SPT 4.1 client via SPT-Telemetry v2.0 (`telem.exe` / `telem.ps1`).
---

# SPT-Telemetry v2.0 Agent Runbook

Use this skill whenever triaging player `.zip` / `CrashReport-*.zip` archives, profiling shaders/GPU passes, A/B benchmarking, or debugging an SPT 4.1 client (`EscapeFromTarkov.exe`) using `SPT-Telemetry` v2.0 (`ODT-Telemetry.dll` + `ODT-Telemetry.Preloader.dll` + self-contained NativeAOT `telem.exe`, wrapped by `.\telem.ps1`).

## 1. Zero-Setup Bootstrap

Always start by probing the local setup:

```powershell
.\telem.ps1 doctor --json
```

Check:

- `control_plane.reachable`, `control_plane.version`, and `control_plane.remote_control_enabled`: `Control Plane -> Enable HTTP Control Plane` and `Control Plane -> Enable Remote Control` both default to `false` in BepInEx `F12` for safe 24/7 play (live-toggleable without restart).
- `is_admin`, `tools.duckdb.found`, `tools.wpr.found`, `tools.xperf.found`, `tools.presentmon.found`: All four external tools are **optional** in v2.0 (`report`, `triage`, `diff`, `explain`, `logs`, `timeline`, `errors`, `harmony`, `configs`, `snap`, `crash`, `gpuprobe`, `probe`, `alloc`, `bench`, and `smoke` run natively inside `telem.exe` with zero Python and zero DuckDB). Only `--wpr` / `--presentmon`, `waits`, and `butterfly` require WPT/PresentMon + Administrator elevation; only `sql` requires `duckdb.exe`.
- Path overrides: `SPT_PATH` / `TELEM_SPT_PATH`, `TELEM_CAPTURES_DIR`, `TELEM_SYMBOLS_PATH` (default `srv*C:\symbols`), `TELEM_DUCKDB_EXE`, `TELEM_PRESENTMON_EXE`, `TELEM_WPR_EXE`, `TELEM_XPERF_EXE`.

## 2. Universal Offline Forensics (`telem.exe` - Zero Python, Zero DuckDB)

Every offline command accepts an unzipped capture folder, a player `.zip` archive (including raw-log-only zips), a bare capture name, `latest`, or `latest~N`:

- `list [--limit 15] [--json]` - List recent captures and `.zip` archives with map, size, and stream flags.
- `report <cap> [--window t1:t2] [--filter <mod>] [--html] [--json] [-o file]` - Render canonical `SUMMARY.md` (plus shadows/top-spikes rollups) and optionally write self-contained offline `REPORT.html`.
- `triage <cap_or_dir...> [--html] [--json] [-o file]` - Chronologically batch-triage multiple `.zip`s or folders (trend table, cross-raid RAM/VRAM growth, deduplicated findings, and consolidated `REPORT.html`).
- `diff <A> <B> [--only perf,memory,scene,mipstreaming,configs,errors,hangs,harmony] [--guid g]` (alias `compare`) - Covariate-matched A/B diff across frametimes, memory/pools, mip streaming, changed configs, new/resolved errors, hangs, and Harmony collisions.
- `explain <cap> [--top 5|--frame N] [--min-ms 30]` (alias `spikes`) - Explain the worst spike frames by cross-referencing `frames.csv` stage splits, `events.jsonl`, `errors.json`, and `hangs.json` (with offline PDB symbolization of native frames).
- `waits <cap> [--tid main|render|<id>] [--min-gap-ms 5] [--frame N]` - Analyze ETW CSwitch/wait chains from `trace.etl` (`xperf -quiet`).
- `butterfly <cap> [--symbol re] [--module sub] [--callers|--callees]` - ETW CPU hotspot butterfly rollup from `trace.etl` / `etw_butterfly.json`.
- `logs <cap> [--file LogOutput|Player|Player-prev|eft:*|spt|all] [--grep re] [--around-frame N] [--around-time S] [--unloads] [--traces]` - Search logs inside any `.zip` or folder, including nested `logs/eft/log_*/*` and sibling server `spt*.log`.
- `timeline <cap> [--window f1:f2|--last-sec N]` - Merged chronological event + state-transition timeline.
- `errors <cap> [--filter re] [--exclude-noise] [--dedupe] [--since-frame F]` - Deduplicated errors table prioritizing `COROUTINE_KILLED` failures and separating throwing-frame patchers from ancestor `DMD` frames.
- `harmony <cap> [--target re] [--owner re] [--collisions-only] [--subsystems]` - Search Harmony patches, same-method collisions, same-type overlaps, or 12-domain Subsystem Suspects.
- `configs <cap> [--guid sub] [--grep re] [--changed-only]` - Query full `configs.json` (or legacy `configs_changed.json`) from any capture/zip.
- `snap <d1,d2,...> --from <cap> [--summary] [--guid g] [--changed-only]` - Read one or more offline domain snapshots cleanly.
- `crash <crash_raw.json|zip|dir> [--symbols srv*C:\symbols] [--html] [--json]` - Symbolize native crash frames via WDK `dbghelp.dll`, disassemble faulting x64 instruction bytes via `Iced`, and check Windows Event Log Event 4101 for GPU TDR resets.
- `sql <cap> "<SQL>" [--json]` / `sql <cap> --schema` - Run read-only SQL via optional `duckdb.exe`.

## 3. Live Control Plane & Profiling Commands

- `status` / `caps` / `flush [--seconds 60] [--tag name]`
- `snap <d1,d2,...> [--summary] [--param k=v]` - Live main-thread domain snapshots (`mods`, `configs`, `player_state`, `shadows`, `scene`, `mipstreaming`, `culling`, `memory`, `bots`, `harmony`, `leaks`, `errors`, `hangs`, `session_raids`, `ui`).
- `inspect <Type.Member ...> [--non-public] [--max-items 20] [--instance-id N] [--scene name]` - Batched runtime Unity/C# member inspection with bracket indexing, `<destroyed Type>` detection, and fuzzy member suggestions.
- `action <domain>/<verb> [--json '{...}' | --file body.json|-]` - Execute a live control action. In Windows PowerShell 5.1, always pipe JSON via stdin (`@' {...} '@ | .\telem.ps1 action <domain>/<verb> --file -`) or use `--file`.
- `gpuprobe [--duration 3] [--camera <name>] [--no-buffers] [--no-d3d-hook] [--json]` - Time-boxed 4-frame non-stalling D3D11 GPU timestamp + RenderThread QPC + `ID3D11DeviceContext` vtable + managed `ComputeBuffer` caller profiler (outputs per-stage RT CPU ms, GPU p50/p95 ms, dispatches/draws, upload/readback KB, UAV hazards, and `ComputeBuffer` callers).
- `probe <preset> [--duration 5] [--no-callers] [--last]` - Time-boxed surgical Harmony probe (`mods`, `bot_update`, `physics_casts`, `shadow_hooks`).
- `alloc [--duration 5]` - Time-boxed native Mono BDWGC allocation profiler (`OdtAllocProf.dll`).
- `bench [--list | --validate [preset] | --preset <name> | --file spec.json] [--no-wait]` - Bracketed interleaved A/B sweep (`Base_0 -> Test_0 -> Base_1`, supporting `camera_pan`, `capture_screenshots`, automatic GPU clock confound checks, and safe rollback).
- `capture [--duration 10] [--tag name] [--wpr] [--presentmon] [--probe <preset>] [--gpuprobe] [--no-player-loop]` - Synchronized capture generating `SUMMARY.md` and `REPORT.html` on stop.
- `smoke [--map factory4_day] [--raids 2] [--raid-sec 15] [--check-leaks]` - Multi-raid automated load/unload/anomaly/leak soak test (now works even after visiting Hideout, as `menu/start_raid` unloads `HideoutGame` cleanly).
- `watch [--port 7778] [--duration 10] [--wpr] [--presentmon]` - Listener for zero-Alt-Tab `Shift+F10` captures.
- `harvest [--out <dir>]` - Offline collector for Unity/BepInEx/EFT/server logs and `crash_raw.json` (generates `SUMMARY.md` + `REPORT.html` even when EFT is closed).

## 4. Key v2.0 Diagnostic Recipes

### Triaging a Player `.zip` or Hard Crash in < 10 Seconds

1. Run `.\telem.ps1 report path\to\replay.zip --html` (or `triage folder\ --html` for multi-zip sessions, or `crash path\to\CrashReport.zip --html` for crashes).
2. Check **Key Findings**, **What Changed Since Last Clean Session**, **Subsystem Suspects**, and **Top Real Errors** (`COROUTINE_KILLED` first, distinguishing `throwing_frame_patchers` from `ancestor_dmd_patchers`).
3. Drill into worst spikes with `.\telem.ps1 explain path\to\replay.zip --top 5`, or compare a good vs bad zip with `.\telem.ps1 diff good.zip bad.zip`.

### Profiling Shader & Post-FX Passes (`XeGTAO` / `NRD` / Compute Shaders)

1. Run `.\telem.ps1 gpuprobe --duration 4 --camera "FPS Camera"` to get per-stage RT CPU ms, GPU p50/p95 ms, `Dispatch` dimensions, `ComputeBuffer` upload/readback KB, UAV hazards, and managed caller attribution.
2. Check `.\telem.ps1 snap scene` (`temporal_state` jitter/motion-vector/SSAA flags and `duplicate_render_textures`).
3. Run a deterministic A/B sweep with `"camera_pan"` + `"capture_screenshots": true` via `.\telem.ps1 bench --file shader_ab.json` and check for `GPU_CLOCK_CONFOUND` warnings (>8% clock drift across phases).
