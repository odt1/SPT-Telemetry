---
name: spt-telemetry
description: >-
  Zero-context operational runbook for SPT-Telemetry v2.0 (`telem.exe`): offline player `.zip` and hard-crash forensics, all 15 diagnostic domains, all 19 live control actions, batched C#/Unity inspection, per-stage D3D11 GPU and ComputeBuffer profiling, surgical Harmony probes, Mono allocation profiling, and bracketed A/B benchmarking against an SPT 4.1 client.
---

# SPT-Telemetry v2.0 - Zero-Context Agent Skill & Domain Runbook

Use this skill whenever triaging player `.zip` or `CrashReport-*.zip` bundles, diagnosing crashes or 200+ mod conflicts, profiling shaders (`XeGTAO` / `NRD` / `CommandBuffer` / `ComputeBuffer`), auditing memory/VRAM/pools/MipStreaming/culling/bots/UI/Harmony/leaks, or running repeatable A/B benchmarks against an SPT 4.1 client (`EscapeFromTarkov.exe`, Unity `2022.3.43f1`, Mono BDWGC, BepInEx `5.4.23.5`).

This runbook is completely self-contained: you do not need prior familiarity with SPT-Telemetry to operate every offline and live capability accurately.

## 1. Mental Model & Components

`SPT-Telemetry` v2.0 needs **zero Python, zero .NET runtime, zero DuckDB, and zero third-party mod cooperation**. It operates in two modes backed by one shared C# analysis engine (`Shared/Telemetry.Shared.csproj`):

- **In-game client stack**:
  - `BepInEx/patchers/ODT-Telemetry.Preloader.dll`: Early-boot preloader that loads `OdtHangWatch.dll` before plugins initialize, opens the 64 KB file-backed memory-mapped `blackbox.bin` flight recorder, and records every plugin load for startup/Wine crash forensics.
  - `BepInEx/plugins/ODT-Telemetry/ODT-Telemetry.dll` + `ODT-Telemetry.Shared.dll`: Zero-alloc 70-column frame ring (`36,000` frames), 1-hour 10-second `session_heartbeat.csv` ring, 15 diagnostic snapshot domains, 19 live actions, 4 time-boxed profilers/runners, privacy-scrubbed `F10` `.zip` bundler (`SUMMARY.md` + offline interactive `REPORT.html`), and opt-in loopback HTTP server (`127.0.0.1:7777`).
  - `OdtHangWatch.dll` + `OdtAllocProf.dll`: Native Win32 freeze/hitch/low-FPS-burst sampler, `SetUnhandledExceptionFilter` crash dumper (never VEH/VCH so handled Mono NREs stay untouched), 4-frame non-stalling D3D11 GPU timestamp + `ID3D11DeviceContext` vtable profiler, and time-boxed Mono BDWGC allocation profiler (`MB/s` by type and stack).
- **Host CLI (`telem.exe`)**: Self-contained NativeAOT `win-x64` executable (placed at the repo/host root). Every offline command transparently accepts a `.zip` archive (including raw-log-only zips), an extracted capture directory, a `CrashReport-*.zip`, a `crash_raw.json`, a bare capture name inside `TELEM_CAPTURES_DIR`, or `latest` / `latest~N`.

## 2. Step Zero: Bootstrap & Built-In Help

Always run `doctor --json` first to inspect environment state, live client reachability, F12 toggle flags, optional external tools, and elevation:

```powershell
.\telem.exe doctor --json
```

Check these fields before issuing follow-up commands:

- `control_plane.reachable` and `control_plane.remote_control_enabled`: Both `Control Plane -> Enable HTTP Control Plane` (`:7777`) and `Control Plane -> Enable Remote Control` default to `false` in BepInEx `F12` for 24/7 player safety and toggle live without restarting.
- `is_admin`: Only `--wpr` and `--presentmon` require an **Administrator PowerShell**. Every offline command, every live read (`status`, `caps`, `snap`, `flush`), and every remote action/profiler (`inspect`, `action`, `gpuprobe`, `probe`, `alloc`, `bench`, `smoke`, and frametime-only `capture`) runs in a **normal non-elevated shell**.
- `tools.duckdb/wpr/xperf/presentmon.found`: All four external tools are **optional** (`duckdb.exe` only for `sql`; `wpr`/`xperf`/`PresentMon` only for `--wpr` / `--presentmon`, `waits`, `butterfly`).
- On-demand embedded CLI docs (always up to date with the exact binary):
  - `.\telem.exe --help` and `.\telem.exe help <command>` (or `.\telem.exe <command> --help`)
  - `.\telem.exe help domains` (all 15 domains, query params, and anomaly codes)
  - `.\telem.exe help actions` (all 19 live actions and exact JSON bodies)
  - `.\telem.exe help mutators` (all mutator keys + `ExperimentSpec` & `ProbeSpec` schemas)
  - `.\telem.exe help env` (env vars, safe F12 defaults, elevation, PowerShell 5.1 quoting)

### Mandatory Operational Rules

- **PowerShell 5.1 quote safety**: Windows PowerShell 5.1 strips unescaped `"` passed to native `.exe` tools. Whenever passing JSON bodies to `action`, `bench`, or `probe`, pipe via stdin (`@' {...} '@ | .\telem.exe action <domain>/<verb> --file -`) or use `--file body.json`.
- **Never invoke `xperf` without `-quiet`**: `telem.exe` enforces `-quiet` and strictly offline `_NT_SYMBOL_PATH` (`srv*C:\symbols`) automatically.
- **Never stop EFT or SPT.Server** that you did not start, and always compile `Client` with `-p:SptDeploy=false` while EFT is running.
- **Never permanently overwrite user configs**: `core/set_config` defaults to `persist: false`, and `BenchRunner` restores all mutated state on finish or abort.

## 3. Complete CLI Reference (Offline & Live)

### Offline Forensics (No Game Needed, No Admin Needed)

| Command | Exact Flags | Purpose |
|---|---|---|
| `list` | `[--limit 15] [--json]` | Inventory of captures & `.zip`s in captures dir |
| `report` | `[<cap>] [--window t1:t2] [--filter <mod>] [--html] [--json] [-o file]` | Canonical `SUMMARY.md` / JSON + optional offline `REPORT.html` |
| `triage` | `<cap_or_dir...> [--html] [--json] [-o file]` | Chronological multi-zip trend table, deduplicated findings, `TRIAGE_REPORT.html` (skips corrupt zips) |
| `diff` (`compare`) | `[<A>] [<B>] [--only perf,memory,mipstreaming,scene,configs,errors,hangs,harmony] [--guid g] [--top 15] [-o file]` | Draw-call-matched covariate perf diff, GPU clock drift check, memory/bundle/pool/RT/config/error/Harmony diff |
| `explain` (`spikes`) | `[<cap>] [--top 5] [--min-ms 30] [--frame N] [-o file]` | Cross-references worst spikes across `frames.csv` stages, `events.jsonl`, `errors.json`, symbolized `hangs.json`, ETW, and auto CSwitch wait fallback |
| `waits` | `[<cap>] [--tid main\|render\|<id>] [--min-gap-ms 5] [--frame N] [--top 15]` | Off-CPU ETW `CSwitch` wait-chain gaps from `trace.etl` (optional `xperf`) |
| `butterfly` | `[<cap>] [--symbol re] [--module sub] [--callers] [--callees] [--top 20]` | ETW CPU hotspot rollup from `etw_butterfly.json` |
| `logs` | `[<cap>] [--file all\|LogOutput\|Player\|Player-prev\|eft:*\|spt] [--grep re] [--around-frame N\|--around-time S] [--window 2.0] [--unloads] [--traces] [--limit 100]` | Search logs inside `.zip`/dir without extraction (including nested EFT logs & sibling server `spt*.log`) |
| `timeline` | `[<cap>] [--window f1:f2] [--last-sec N] [--limit 120]` | Merged event + bot/ragdoll/physics/GC/spike timeline |
| `errors` | `[<cap>] [--filter re] [--exclude-noise] [--dedupe] [--since-frame F] [--limit 30]` | Deduplicated errors prioritizing `COROUTINE_KILLED` and splitting throwing-frame vs ancestor `DMD` patchers |
| `harmony` | `[<cap>] [--target re] [--owner re] [--collisions-only] [--subsystems] [--limit 80]` | Search Harmony patches, collisions, type overlaps, or 18-subsystem Suspects |
| `configs` | `[<cap>] [--guid sub] [--grep re] [--changed-only] [--limit 120]` | Search full `configs.json` (or v1 `configs_changed.json`) |
| `snap` | `<d1,d2,...> --from <cap> [--summary] [--guid g] [--changed-only]` | Read offline snapshots cleanly |
| `sql` | `<cap> "<SQL>" [--json]` or `<cap> --schema` | Read-only DuckDB SQL over `frames`, `events`, `session_heartbeat` (optional `duckdb.exe`) |
| `crash` | `<crash_raw.json\|zip\|dir> [--symbols srv*C:\symbols] [--html] [--json]` | WDK `dbghelp.dll` PDB symbolization + `Iced` x64 RIP disassembly + `+-10 min` Event 4101 TDR check + optional `gcdescr.exe` |
| `harvest` | `[--out <dir>]` | Offline log + `crash_raw.json` collector + `SUMMARY.md`/`REPORT.html` (works with EFT closed) |

### Live Control Plane & Profiling

- **Read / Flush** (requires `Enable HTTP Control Plane` in F12): `doctor [--json]`, `status`, `caps`, `snap <d1,d2,...> [--summary] [--guid g] [--section s] [--changed-only] [--param k=v]`, `flush [--seconds 60] [--tag name]`, `watch [--port 7778] [--duration 10] [--wpr] [--wpr-profile cpu|deep] [--presentmon]`.
- **Inspect & Control** (also requires `Enable Remote Control` in F12):
  - `inspect <Type.Member ...> [--non-public] [--max-items 20] [--instance-id N] [--scene name]` (batched `get_member`, up to 64 targets, bracket indexing, `<destroyed Type>`, fuzzy suggestions).
  - `action <domain>/<verb> [--file body.json|- | --json '{...}']` (all 19 actions listed in Section 5).
- **Time-Boxed Profilers & Benchmarks** (requires `Enable Remote Control`; normal non-elevated shell except `--wpr` / `--presentmon` on `capture`/`watch`):
  - `gpuprobe [--duration 3] [--camera <name>] [--no-buffers] [--no-d3d-hook] [--json]` (0.5..15 s).
  - `probe [<preset>] [--duration 5] [--no-callers] [--file spec.json|-] [--no-save] [--last]` (presets: `mods`, `bot_update`, `physics_casts`, `shadow_hooks`).
  - `alloc [--duration 5]` (native Mono BDWGC `OdtAllocProf.dll`, 0.5..60 s).
  - `bench [--list | --validate [preset] | --preset <name> | --file spec.json|-] [--no-wait] [--json-out]` (presets: `sun_shadows.json`, `enginefixes_ab.json`, `derp_scoped.json`, `bots_pause_ab.json`, `mipstreaming_ab.json`, `smoothie_odt.json`).
  - `capture [--duration 10] [--tag name] [--wpr] [--wpr-profile cpu|deep] [--presentmon] [--probe <preset>] [--gpuprobe] [--no-player-loop]` (**Administrator PowerShell** only when passing `--wpr`, `--wpr-profile`, or `--presentmon`; `cpu` = lean `ODT_EFT_CPU` default, `deep` = opt-in `ODT_EFT_DEEP` adding DiskIO/FileIO/HardFaults/VirtualAllocation/CPU Frequency & Power for ETWAnalyzer/WPA).
  - `smoke [--map factory4_day] [--raids 2] [--raid-sec 15] [--check-leaks]`.

## 4. Deep-Dive Reference: All 15 Diagnostic Domains

Every domain below is accessible live via `.\telem.exe snap <domain>` and stored inside every `F10` / `capture` `.zip` under `snapshots/<domain>.json`.

1. **`mods`** (`CoreDomain` | params: none): Loaded BepInEx plugins (`guid`, `name`, `assembly_name`, `version`, `product_version`, `file_version`, `location`, `config_count`, `has_instance`, `enabled`), `patchers`, extra plugin DLLs, root graphics DLLs, **`native_hooks`** (root proxy DLLs + loaded overlays like ReShade/RTSS/Discord/SpecialK/OBS), and **`install_hygiene`** (OneDrive, Program Files, non-ASCII paths, duplicate DLLs, low free disk). Anomalies: `DUPLICATE_PLUGIN_DLL`, `INSTALL_HYGIENE_*`.
2. **`configs`** (`CoreDomain` | params: `guid`, `section`, `changed_only=true`): Full BepInEx `ConfigEntry` dump across every loaded plugin (`guid`, `plugin_name`, `section`, `key`, `value`, `default_value`, `is_default`). Use to discover exact `bepinex:<guid>:<section>:<key>` mutators or audit non-default player tweaks.
3. **`player_state`** (`CoreDomain` | params: none): Live player posture, movement, active weapon/optic/ADS state, indoor flag, health/hydration/energy, and world position/rotation.
4. **`shadows`** (`RenderShadowsDomain` | params: `fast=true`, `include_inactive_lights=true`): Active sun/moon `Light`, Unity `QualitySettings` shadows/cascades/distance, `TOD_Sky` clouds (`cloud_density >= 0.4` disables sun shadows in EFT), `DistantShadow`, and 32-layer shadow caster census (`total_active`, `by_distance` buckets, `top_shaders`).
5. **`scene`** (`RenderShadowsDomain` | params: `fast=true`): Active Unity `Camera` list (with `owner_mod_guid`, `renderingPath`, `cullingMask`, `farClipPlane`, and **`temporal_state`** jitter/motion-vector/SSAA/DLSS/FSR/TAA flags), `mod_gpu_footprint`, O(1) culling summary, post-processing layers, reflection probes, and `RenderTexture` census with duplicate-RT grouping. Anomaly: `DUPLICATE_RENDER_TEXTURES`.
6. **`mipstreaming`** (`MipStreamingDomain` | params: `top`, `include_all_1p=true`, `fast=true`): Unity mipmap streaming budget/desired/current VRAM, DXGI VRAM, **120-slot 2 Hz rolling mip upload ring** (`upload_rate_10s_per_sec`, `upload_rate_60s_per_sec`), `dormant_nonstream_mb`, `budget_minus_desired_mb`, EngineFixes adaptive headroom state, 1P weapon mip sharpness, GPU-driven streaming census, and `TextureQuadTree` audit. Anomalies: `DESIRED_EXCEEDS_BUDGET`, `BUDGET_STARVED_BY_NON_STREAMING`, `HIGH_UPLOAD_CHURN`, `LOW_STREAMING_HEADROOM`, `DISCARD_UNUSED_MIPS_ON`, `FIRST_PERSON_WEAPON_BLURRED`, `MAIN_CAMERA_UPSCALER_BIAS_MISSING`, `OPTIC_CAMERA_OVERBIASED`, `VRAM_OVERSUBSCRIBED`, `SDMODE_GLOBAL_MIP_LIMIT_STUCK`, `UPLOAD_BUFFER_LEAKED`, `GPU_DRIVEN_STREAMING_BLIND`, `QUADTREE_WORKER_DEAD`, `QUADTREE_INVALID_BOUNDS`, `NATIVE_DISTSQ_PATCH_INACTIVE`.
7. **`culling`** (`CullingDiagDomain` | params: `top`, `fast=true`): PerfectCulling active cell/groups/snap rays (read via non-blocking locks), `ScreenDistanceSwitcher` proxy integrity, `LODGroup` and `GPUInstancer` LOD bias parity, EngineFixes culling state, and **`disabler_culling_audit`** (indoor/lock vs camera state mismatch). Anomalies: `DISABLER_CULLING_LOCKED_MISMATCH`, `PERFECT_CULLING_ACTIVE_CELL_NULL`, `PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED`, `PERFECT_CULLING_LOD_BIAS_DESYNC`, `GPU_INSTANCER_LOD_BIAS_DESYNC`, `SCREEN_SWITCHER_MISSING_PROXY`.
8. **`memory`** (`MemoryDiagDomain` | params: `top`): Win32 private/working-set/commit RAM, Mono heap + `GarbageCollector.GCMode` + `RaidGcController`, DXGI local VRAM / budget / non-local spillover, `AssetBundle` count & top prefixes, **`objects_factory`** pools + **`dependency_graph`** (`stale_cross_raid_total`, `zombie_total`), **`physics_extensions`** + active **`cloth`** count, `environment_manager`, `mod_contributors`, and `enginefixes_health` (`loaded`, `version`, `active_cave_count`, `failed_toggles`, `disabled_all`). Anomalies: `VRAM_SPILLOVER_HIGH`, `ASSET_BUNDLES_HIGH`, `OBJECTSFACTORY_STALE_CROSS_RAID_POOLS`, `OBJECTSFACTORY_ZOMBIE_POOLS`, `PLAYER_ZOMBIE_POOL_LEAKED`, `POOLED_PREFAB_LIVE_PHYSICS`, `PHYSICS_SIMULATE_ACTIVE_NO_RAGDOLLS`, `ZOMBIE_ENVIRONMENT_TRIGGER_GROUP`, `GC_MODE_ENABLED_WITH_PAUSE_RAID_GC`, `ENGINEFIXES_FAILED_TOGGLES`.
9. **`bots`** (`BotsDomain` | params: none): Spawner queue, per-bot brain/layer/animator state, ORBIT dormancy (`bots_dormant` cached delegate), **`active_ragdolls`** (velocity/angular-velocity spinning ragdoll & floating weapon checks), **`recent_deaths`** (`OnPlayerDeadStatic` ring), SAIN **`LookSensor.HeadPoint`** staleness check, and FIKA `ObservedPlayerView` fallback. Anomalies: `ANOMALY_SPINNING_RAGDOLL_OR_FLOATING_WEAPON`, `SAIN_VISION_COROUTINE_DEAD`.
10. **`harmony`** (`HarmonyAuditDomain` | params: `collisions_only=true`, `all=true`, `include_targets=true`): Multi-mod same-method collisions (resolved friendly mod names, patch phases, risk flags), full `all_targets` map, `same_type_overlaps`, **18-subsystem Suspects matrix** (plus `Other`) with cached IL API-touch scanning, Mono `gshared` closed-generic hazards, async-method transpilers, and Chainloader dependency errors.
11. **`leaks`** (`LeakWatchdogDomain` | params: `now=true`, `resources=true`, `include_uninitialized=true`): Post-raid static-reference leak scanner. Phase 0 runs an uncapped targeted pre-pass for high-risk crash singletons (`ServerAirDrop` -> `UNION_CRASH_HAZARD_SERVER_AIRDROP`); Phases 1-2 walk loaded plugin assemblies under per-assembly node budgets (`LEAK_SCAN_TRUNCATED` if capped) looking for retained `Player`, `BotOwner`, `GameWorld`, or raid references. Off by default on raid exit; run on demand ~10 s after returning to `MainMenu` with `--param now=true --param resources=true`.
12. **`errors`** (`LeakWatchdogDomain` | params: none): Deduplicated Unity, BepInEx, and multiline-deduped EFT NLog errors splitting depth <= 1 `throwing_frame_patchers` from depth >= 2 `ancestor_dmd_patchers`, head-10/tail-6 stack truncation, `UnityEngine (native)` attribution, `is_noise`, `kills_coroutine` (`COROUTINE_KILLED` + `coroutine_method`), `FirstChanceException` total/rate/samples, `UnobservedTaskException`, `GCMode` flips, and `PlayerLoop` replacements.
13. **`hangs`** (`Plugin` / `HangWatchdog` | params: none): Native `OdtHangWatch.dll` freeze (`>= 2,000 ms`), hitch (`>= 250 ms`), loading stall, and low-FPS burst (`>= 50 ms` for `>= 3 s`) stacks with live Mono JIT resolution, `mod_cpu_summary`, and `blackbox.bin` crash watchdog status.
14. **`session_raids`** (`Plugin` / `SessionRaidLedger` | params: none): Per-raid progression ledger (`load_sec`, `exfil_unload_sec`, `end_private_mb`, `end_mono_heap_mb`, `end_non_streaming_mb`, `end_bundle_count`, `end_pools_count`, `end_dont_destroy_pools_count`, `end_dxgi_local_mb`, `end_dxgi_nonlocal_mb`, `mip_uploads_delta`).
15. **`ui`** (`UiDiagDomain` | params: none): Root `Canvas` inventory (`owner_mod_guid`), `Canvas.willRenderCanvases` subscribers, and latest `ui/capture` results (`rect_transform_setters.redundant_pct` and top `LayoutRebuilder.MarkLayoutForRebuild` callers).

## 5. All 19 Live Actions & Mutator Namespaces

Pipe JSON bodies via stdin in Windows PowerShell 5.1 (`@' {...} '@ | .\telem.exe action <domain>/<verb> --file -`):

- **Core**: `core/set_config` (`guid`, `section`, `key`, `value`, `persist=false`), `core/inspect` (`op`: `find_objects` | `get_member` | `set_member`, or batched `queries[]` up to 64), `core/screenshot` (`path`, `super_size`), `core/modprofiler` (`headless`).
- **Weather**: `weather/set` (`cloud_density`, `fog`, `rain`, `wind_magnitude`, `hour`), `weather/lock` (`locked`).
- **Raid**: `raid/pose` (`save` | `load` | `action:list/delete`), `raid/freeze_cam` (`enabled`), `raid/ads` (`aiming`, `aim_index`).
- **Menu**: `menu/state` (`{}`), `menu/start_raid` (`location`, `bot_amount`, `difficulty`, `side`, `time`, `bosses`, `allow_locked`; safely unloads `HideoutGame` when started from Hideout), `menu/leave_raid` (`exit_status`).
- **Bots**: `bots/pause_ai` (`paused`), `bots/clear` (`{}`), `bots/spawn` (`count`, `role`, `difficulty`).
- **Watchdogs / UI / Debug**: `watchdogs/clear_errors` (`{}`), `ui/capture` (`duration_sec`), `debug/hang` (`ms`, `mode`), `debug/burst` (`samples`, `interval_ms`).
- **Bench Mutators**: `bepinex:<guid>:<section>:<key>`, `unity:QualitySettings.<shadowCascades|shadowDistance|shadowResolution|shadows|lodBias|maximumLODLevel|pixelLightCount|vSyncCount>`, `eft:SunLight.<shadows|shadowResolution|intensity>`, `eft:DistantShadow.enabled`, `eft:Weather.<CloudDensity|Fog|Rain|WindMagnitude|Hour>`, `eft:Bots.PauseAI`.

## 6. Symptom-Driven Diagnostic Playbooks

### A. Triaging Any Player `.zip` or Multi-Zip Report (200+ Mods)
1. Run `.\telem.exe report path\to\replay.zip --html` (or `triage path\to\folder\ --html` for multiple zips).
2. Read **Key Findings** (automatic `KnownIssuesEngine` + `SignalAnalyzer` waves/steps), **What Changed Since Last Clean Session** (newly added/updated mods or changed configs), **Subsystem Suspects**, and **Top Real Errors** (`COROUTINE_KILLED` first; distinguish `throwing_frame_patchers` from `ancestor_dmd_patchers`).
3. Drill down without extracting: `.\telem.exe explain <zip> --top 5`, `.\telem.exe harmony <zip> --subsystems`, `.\telem.exe errors <zip> --exclude-noise --dedupe`, `.\telem.exe configs <zip> --changed-only`, `.\telem.exe logs <zip> --file all --grep "..."`, or `.\telem.exe diff good.zip bad.zip`.

### B. Hard Crashes, Early-Boot Crashes, Wine/Proton & GPU TDRs
1. Run `.\telem.exe crash path\to\CrashReport.zip --symbols srv*C:\symbols --html` (or pass `crash_raw.json` directly).
2. Inspect symbolized stack frames, `Iced` x64 disassembly around `RIP`, `blackbox.bin` breadcrumbs (shows last loading plugin or raid phase before hard crash), `D3D11 DeviceRemovedReason`, `MonoGcDescriptorMatch` (`R14`), and Windows Event 4101 TDR matches within `+-10 min`.
3. Cross-check `.\telem.exe logs <zip> --file Player-prev --grep "Crash|Violation|mono_"` or run `.\telem.exe harvest` if EFT crashed before bundling.

### C. Shader, Post-FX & `ComputeBuffer` Optimization (`XeGTAO` / `NRD` / TAA / Optics)
1. Run `.\telem.exe gpuprobe --duration 4 --camera "FPS Camera"` to get exact per-stage RenderThread CPU ms, GPU p50/p95 ms, `Dispatch`/`Draw` counts, upload/readback KB, UAV read-after-write hazards, and managed `ComputeBuffer` caller attribution.
2. Check `.\telem.exe snap scene` for `temporal_state` (jitter, motion vectors, SSAA/DLSS/FSR/TAA) and `duplicate_render_textures`.
3. Run deterministic A/B sweeps with `"camera_pan": {"enabled": true, "yaw_deg": 45.0, "ping_pong": true}` and `"capture_screenshots": true` via `.\telem.exe bench --file shader_ab.json`, always checking for `GPU_CLOCK_CONFOUND` warnings (>8% boost drift) and locking clear weather (`"cloud_density": -1.0`).

### D. Multi-Raid Memory, VRAM, AssetBundle, Pool & MipStreaming Leaks
1. Check `.\telem.exe snap memory,mipstreaming,session_raids --from <cap> --summary` and query long-horizon trends with `.\telem.exe sql <cap> "SELECT utc, fps_p50, ram_private_mb, mono_used_mb, vram_local_mb, vram_nonlocal_mb, asset_bundles, objects_factory_pools FROM session_heartbeat"`.
2. After exiting a raid to `MainMenu`, wait ~10 s and run `.\telem.exe snap leaks --param now=true --param resources=true` (or automate multi-raid leak soak with `.\telem.exe smoke --map factory4_day --raids 2 --raid-sec 15 --check-leaks`).

### E. Bot AI CPU, Ragdolls, Physics & UI Rebuild Stutters
- **Bot AI vs rendering**: Run `.\telem.exe bench --preset bots_pause_ab.json`, then `.\telem.exe probe bot_update --duration 5` and `.\telem.exe probe physics_casts --duration 5`; check `snap bots` for `SAIN_VISION_COROUTINE_DEAD` and `ANOMALY_SPINNING_RAGDOLL_OR_FLOATING_WEAPON`.
- **UI layout stutters**: Run `@' {"duration_sec":2.0} '@ | .\telem.exe action ui/capture --file -`, wait 2.5 s while interacting with the UI, then inspect `.\telem.exe snap ui` (`redundant_pct` and top `MarkLayoutForRebuild` callers).
