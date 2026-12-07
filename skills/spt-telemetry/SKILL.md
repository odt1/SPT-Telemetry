---
name: spt-telemetry
description: >-
  Run live QPC-synchronized performance captures, bracketed interleaved A/B sweeps, surgical Harmony probes, WPR/xperf native+Mono-JIT CPU profiles, PresentMon GPU captures, DuckDB queries, and full-modlist bug/Harmony/leak audits against an SPT 4.1 client via SPT-Telemetry (`telem.ps1` / `python tools/telem/cli.py`).
---

# SPT-Telemetry Agent Runbook

Use this skill whenever profiling, A/B benchmarking, or debugging an SPT 4.1 client (`EscapeFromTarkov.exe`) using `SPT-Telemetry` (`ODT-Telemetry.dll` on `http://127.0.0.1:7777` and the host CLI `.\telem.ps1` or `python tools/telem/cli.py`).

## 1. Zero-Setup Bootstrap

Always start by probing the local setup:

```powershell
.\telem.ps1 doctor --json
```

Check:

- `tools.duckdb.found` - required for `bundle`, `report`, `compare`, and `sql`.
- `is_admin`, `tools.wpr.found`, `tools.xperf.found`, `tools.presentmon.found` - required for `--etw` and `--presentmon`. If `is_admin` is `false`, provide copy-paste **Administrator PowerShell** commands for the user to run instead of silently dropping ETW/PresentMon.
- `control_plane.reachable` and `control_plane.remote_control_enabled` - `Control Plane -> Enable HTTP Control Plane` and `Control Plane -> Enable Remote Control` both default to `false` in BepInEx `F12` for end-user safety (live-toggleable without restart). Enable HTTP Control Plane for `status`/`snap`/`capture`/`flush`/`watch`, and also enable Remote Control for `action`/`bench`/`probe`/`alloc`/`smoke`.
- Path overrides (when SPT is not in `C:\Games\SPT`): set `SPT_PATH` / `TELEM_SPT_PATH`, `TELEM_CAPTURES_DIR`, `TELEM_SYMBOLS_PATH`, `TELEM_PRESENTMON_EXE`, `TELEM_DUCKDB_EXE`, or pass `--spt-root` / `--captures-dir`.

## 2. Clock Alignment & Capture Layout

Every stream shares Windows' hardware `QueryPerformanceCounter` (QPC) clock via `kernel32!QueryPerformanceCounter` (`QpcClock.Now()` in C#, `ODT-SPT-Telemetry` ETW provider `{6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}` in `tools/eft_cpu.wprp`, and `PresentMon --qpc_time --v2_metrics`).

Captures are written under `<SPT_PATH>\BepInEx\plugins\ODT-Telemetry\captures\<yyyyMMdd-HHmmss>_<map>_<tag>\` and bundle into `frames.parquet`, `presentmon.parquet`, `etw_samples.parquet`, `capture.duckdb`, `manifest.json`, `report.md`, and `report.json`.

- Always resolve Mono JIT addresses while the game is still running (`capture`, `bench --etw`, and `smoke` do this automatically right after `wpr -stop`).
- Always invoke `xperf` with `-quiet` and strictly offline `_NT_SYMBOL_PATH` (`srv*C:\symbols` by default) so post-processing never hangs on symbol servers or corrupts terminal output.

## 3. Core CLI Commands

Invoke via `.\telem.ps1 <cmd>` (PowerShell), `python tools/telem/cli.py <cmd>`, or `telem <cmd>` (if installed with `pip install -e .`).

- `doctor [--json]` - Verify Python, DuckDB, WPR/xperf, PresentMon, symbol cache, elevation, SPT path, and live control plane.
- `status` - Live raid state, screen, map, profile, pose, FPS/p50/p95, GC/heap, weather/sun/shadows, bot counts, and active capture/bench/probe.
- `caps` - List all registered domains, snapshot names, action verbs, mutator prefixes, and surgical probe presets.
- `snap <domain> [--out file.json] [--param k=v]` - Main-thread snapshot (`mods`, `configs`, `shadows`, `scene`, `mipstreaming`, `culling`, `memory`, `bots`, `harmony`, `leaks`, `errors`, `hangs`, `session_raids`, `ui`).
- `action <domain> <verb> [--json '{...}' | --file body.json | --file -]` (or shorthand `action <domain>/<verb> ...`) - Execute a live control action. In Windows PowerShell 5.1, always pipe JSON via stdin (`@' {...} '@ | .\telem.ps1 action <domain>/<verb> --file -`) or use `--file` so inner double quotes are never stripped.
- `capture [--duration 15] [--tag name] [--delay 3] [--beep|--no-beep] [--snapshots shadows,bots] [--no-etw] [--no-presentmon] [--no-harvest] [--print]` - Synchronized capture (WPR + PID-targeted PresentMon + frame ring + PlayerLoop stages + post-stop snapshots + live JIT/cave resolve + log harvest + DuckDB bundle + `report.md`; auto-skips PresentMon/foreground warnings on Headless clients).
- `bench <preset_or_json> [--tag name] [--file body.json|-] [--delay 3] [--beep|--no-beep] [--etw] [--presentmon] [--snapshots shadows] [--no-harvest]` - Declarative bracketed interleaved A/B sweep (`Base_0 -> Test_0 -> Base_1 -> ...`, supporting `"wait_distant_shadow_idle"` and `--tag`) with automatic rollback on completion, abort, or `Ctrl+C`.
- `probe <preset_or_json> [--file body.json|-] [--delay 3] [--beep|--no-beep] [--duration 5] [--callers | --no-callers] [--alloc] [--out file.json]` - Zero-residue time-boxed Harmony probe (`mods`, `bot_update`, `physics_casts`, `shadow_hooks`, or custom `ProbeSpec`; pass `--alloc` to run native Mono allocation profiling in sync over the same window), printing per-mod `by_mod` rollups plus per-method `calls/f`, `self ms/f`, `incl ms/f`, `avg us`, `max_frame_ms`, and top callers.
- `alloc [--duration 5] [--sample-kb 4] [--large-kb 1] [--no-stacks] [--top 20] [--gc-after] [--delay 3] [--beep|--no-beep] [--out file.json]` - Zero-residue time-boxed native Mono BDWGC allocation profiler (`OdtAllocProf.dll`), reporting exact per-type/per-thread `MB/s`, owner-assembly rollups, and byte-weighted 12-frame managed call stacks.
- `flush [--seconds 60] [--tag replay] [--harvest] [--no-zip]` - Flush the trailing ring buffer after a hitch (writing `SUMMARY.md` and archiving a privacy-scrubbed `<capture_id>.zip` by default unless `--no-zip` or disabled in F12) and bundle into DuckDB + `report.md`.
- `triage <dir_or_zip...> [--out report.md] [--json]` - Batch-triage multiple `F10` `.zip` archives or replay folders chronologically (trend table, cross-raid RAM/VRAM growth, periodic hitch interval detector, known mod conflict rules, Harmony hazards, and freeze/hitch watchdog stacks).
- `harvest [--out dir]` - Harvest `LogOutput.log`, latest `*application.log` GC lines, `Player.log` / `Player-prev.log`, Application Event 1000 + WER `.dmp` list, WAL-safe `RaidReview` SQLite copy, and recent `ModProfiler` exports.
- `bundle <capture_dir|capture.zip|latest|latest~N>` / `report <capture_dir|capture.zip|latest|latest~N> [--rebuild] [--print]` - Build or regenerate Parquet files, `capture.duckdb`, `report.md`, and `report.json`. Also accepts raw `F10` instant-replay folders or shared `<capture_id>.zip` archives directly.
- `compare <cap_a|latest~1> <cap_b|latest> [--phases-a 0,2,4] [--phases-b 0,2,4] [--top 12] [--json]` - Diff frametimes, PresentMon CPU/GPU, PlayerLoop stages, camera cull/draw, render counters, and top ETW movers (`s/1k frames` and `% Role`) across any two captures.
- `smoke [--location tarkovstreets] [--duration 600] [--bot-amount AsOnline] [--delay 3] [--beep|--no-beep]` - Staged 10-minute systems smoke suite from `MainMenu` (`01_menu_ui`, `02_raid_load`, `03_bots_pause_ab` + surgical probes, `04_midraid_bots`, `05_lateraid_bots`, `06_raid_unload`, `timeline.jsonl` heap/bot trajectory, post-raid static leak scan across all loaded assemblies, and `smoke_summary.md`).
- `sql <capture_dir|latest|latest~N> "<query>" [--json]` - Run read-only SQL against `capture.duckdb` via `duckdb.exe`.
- `watch [--port 7778] [--duration 15] [--snapshots shadows,bots]` - Host listener for zero-Alt-Tab `Shift+F10` deep captures.

## 4. Domains, Snapshots, Actions, Mutators & Probe Presets

- **Core**: snapshots `mods` (`guid`, `name`, `assembly_name`, `version`, `product_version`, `file_version`, `location`, `config_count`, `has_instance`, `enabled`, plus `patchers`, `extra_plugin_dlls`, `root_graphics_dlls`; Chainloader dependency errors are reported under `harmony`), `configs` (`guid`, `section`, `changed_only=true`); actions `core/set_config`, `core/inspect` (`find_objects`, `get_member`, `set_member`), `core/screenshot`, `core/modprofiler` (`{"headless": true | false}`, or `{}` to query `com.maschine.ModProfiler` `[Capture] Headless`); mutator `bepinex:<guid>:<section>:<key>`; probe preset `mods`.
- **Render & Shadows**: snapshots `shadows` (`fast=true`, `include_inactive_lights=true`; sun/moon light, cascades, `DistantShadow`, 32-layer & size-bucket shadow caster census), `scene` (`fast=true`; cameras with plugin ownership, `mod_gpu_footprint`, culling diagnostics, post-processing, reflection probes, RenderTextures, graphics mods); actions `weather/set`, `weather/lock`; mutators `unity:QualitySettings.<prop>`, `eft:SunLight.intensity`, `eft:SunLight.shadows`, `eft:SunLight.shadowResolution`, `eft:DistantShadow.enabled`, `eft:Weather.CloudDensity`, `eft:Weather.Fog`, `eft:Weather.Rain`, `eft:Weather.WindMagnitude`, `eft:Weather.Hour`; probe preset `shadow_hooks`.
- **Mipmap Streaming, Culling & Memory (`mipstreaming`, `culling`, `memory`)**: snapshots `mipstreaming` (`top=15`, `include_all_1p=true`, `fast=true`; Unity mipmap streaming budgets/VRAM, DXGI `dxgi_vram`, EngineFixes state & anomalies, camera biases, 1P weapon mips, GPU-driven census, `TextureQuadTree`), `culling` (`top=20`, `fast=true`; PerfectCulling, `ScreenDistanceSwitcher`, `LODGroup`/`GPUInstancer` LOD bias parity, EngineFixes culling state), `memory` (`top=25`; managed/native/Win32 process memory, DXGI local/non-local VRAM spillover, GC + `RaidGcController`, `AssetBundle` census, EngineFixes native cave/toggle health).
- **Raid & Menu Control**: actions `raid/pose` (`save` / `load` / direct `x,y,z,yaw,pitch` / `{}` to list saved poses), `raid/freeze_cam` (`{"enabled": true | false}`, or `{}` to toggle), `raid/ads` (`aiming` / `aim` / `enabled`), `menu/state` (current screen, `in_raid`, `in_hideout`, `map`, profile, raid elapsed time, game status), `menu/leave_raid`, `menu/start_raid`.
- **Bots**: snapshot `bots` (spawner queue + per-bot state, brain/layer, animator culling, optional SAIN/BigBrain/ORBIT fields, automatic FIKA `ObservedPlayerView` fallback); actions `bots/pause_ai`, `bots/clear`, `bots/spawn`; mutator `eft:Bots.PauseAI`; probe presets `bot_update`, `physics_casts`.
- **Harmony Audit**: snapshot `harmony` (`collisions_only=true`, `all=true`) - multi-mod collisions, prefix short-circuits, stacked transpilers, `IAsyncStateMachine.MoveNext` async transpiler hazards, Mono `gshared` generic patch hazards, small JIT-inline suspects (`<=48 B` IL), and Chainloader dependency errors.
- **Leaks & Watchdogs**: snapshot `leaks` (`now=true` runs an immediate per-assembly budgeted static + plugin-instance leak scan with `truncated_fields`; `resources=true` captures Unity resource counts/deltas; note `Watchdogs -> Enable Post-Raid Static Leak Scan` defaults to `false` for zero post-raid stutter in 24/7 play), snapshot `errors` (deduplicated Unity + BepInEx + passive EFT NLog exceptions with Harmony `DMD<...>` patchers, deduplicated `GCMode` flips, `PlayerLoop` replacements), snapshot `hangs` (native `OdtHangWatch.dll` freeze/hitch/low-FPS-burst stacks with live JIT symbols and `mod_cpu_summary`; standalone disk dumps opt-in via `AutoSaveFreezeDumps = false`), snapshot `session_raids` (cross-raid memory/load ledger); actions `watchdogs/clear_errors`, `debug/hang`, `debug/burst`.
- **UI Diagnostics**: snapshot `ui` (root canvases with `mod_ui_canvases`, `willRenderCanvases` subscribers, last rebuild capture); action `ui/capture` (`{"duration_sec": 1.0}`) measuring `RectTransform` redundant setter % and `LayoutRebuilder.MarkLayoutForRebuild` callers.

## 5. DuckDB Views (`capture.duckdb`)

- `phases` - Materialized `phases.json` (`phase_idx`, `phase_name`, `is_baseline`, `settle_sec`, `measure_sec`, `settle_start_qpc`, `measure_start_qpc`, `measure_end_qpc`).
- `v_frames_gpu` - All 66 `RingRecorder` columns (including `render_thread_ms`, `stage_present_wait_ms`, 2 Hz DXGI VRAM, and NVML GPU metrics; legacy 56/57-column captures auto-project defaults) `ASOF LEFT JOIN`ed to `presentmon` on nearest `qpc_ticks` within ±50 ms (`cpu_busy_ms`, `cpu_wait_ms`, `gpu_busy_ms`, `gpu_wait_ms`, `gpu_time_ms`, `display_latency_ms`, `present_mode`, `dropped`).
- `v_phase_summary` - Per-`phase_idx` measured-frame (`is_settle = 0`) summary joined with `phases` (`mean_dt`, `p50_dt`, `p95_dt`, `p99_dt`, `mean_abs_jitter`, camera cull/draw, 5 `PlayerLoop` stages, `mean_render_thread_ms`, `mean_present_wait_ms`, DXGI VRAM & NVML GPU aggregates, render counters, `gc_frames`, `max_cam_turn`, `cloud_min`/`cloud_max`, `bots_alive_mean`, PresentMon medians).
- `v_etw_hotspots` - Noise-filtered (`is_noise = 0`) Native + `NativeCave` + `DynamicCode` + resolved `MonoJIT` CPU samples joined with `phases`, grouped by `(phase_idx, thread_role, module, symbol)` with `phase_name`, `is_baseline`, `is_jit`, `samples`, and `pct_role`.

## 6. Standard Diagnostic Recipes

### A/B Benchmarking Any Mod Setting

1. Inspect the plugin's exact GUID, section, and key: `.\telem.ps1 snap configs --param guid=com.example.mod`.
2. Save your test camera pose: `@' {"save":"test_spot"} '@ | .\telem.ps1 action raid pose --file -`.
3. Write an `ExperimentSpec` JSON (copy `examples/presets/ab_config_toggle.json`) with `"interleave_baselines": true`, `"freeze_cam": true`, `"lock_weather": true`, clear `"weather"` if testing rendering, and `settle_sec` long enough for any lazy/budgeted rebuild.
4. Run elevated with `--etw --presentmon` (keep the game focused during the entire sweep): `.\telem.ps1 bench --file my_ab.json --etw --presentmon`.
5. Read `report.md`: check **Executive Verdict**, **Confound Checks** (`clouds >= 0.4`, `BASELINE_DRIFT`, `SAWTOOTH_JITTER`, `ENGINE_BURST`), flanking-baseline `Δmedian` + 95% CI, and **A/B ETW Phase Deltas**.
6. For rendering/culling/optics changes, test **both unscoped and scoped** (or run a mixed capture and read the automatic **Scoped vs. Unscoped Split**).

### Isolating Bot CPU & Managed Hotspots

1. Split bot AI/raycasts from bot rendering/animators at constant bot count: `.\telem.ps1 bench bots_pause_ab.json --etw --presentmon --snapshots bots`.
2. Attach zero-residue 5-second probes: `.\telem.ps1 probe bot_update --duration 5` and `.\telem.ps1 probe physics_casts --duration 5 --callers`.
3. For a custom mod method, copy `examples/presets/probe_custom_mod.json` and run `.\telem.ps1 probe --file my_probe.json --duration 5 --callers`.
4. Read **Bot-Scaling OLS Regression** in `report.md` on multi-minute raid captures for marginal `ms/bot`.

### Full-Modlist Stability, Harmony & Leak Audit

1. Patch conflicts, `gshared` generic traps, and small-method inline hazards: `.\telem.ps1 snap harmony --param collisions_only=true --out harmony.json`.
2. Live exceptions, `GCMode` flips, and `PlayerLoop` hijackers: `.\telem.ps1 snap errors`.
3. Post-raid static & plugin-instance reference leaks across every loaded plugin assembly: `Watchdogs -> Enable Post-Raid Static Leak Scan` defaults to `false` (for zero post-raid stutter), so either enable it in `F12` before the raid (wait ~10-15 s after leaving for `post_raid_auto` and run `.\telem.ps1 snap leaks --param resources=true`) or trigger manually ~10 s after returning to `MainMenu` via `.\telem.ps1 snap leaks --param now=true --param resources=true` (avoid `--param now=true` if `post_raid_auto` already ran).
4. UI layout rebuild storms: `@' {"duration_sec":2.0} '@ | .\telem.ps1 action ui capture --file -`, wait 2.5 s, then `.\telem.ps1 snap ui`.
5. Hitch or crash bundle: `.\telem.ps1 flush --seconds 60 --harvest` or `.\telem.ps1 harvest`.
