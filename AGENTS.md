# AGENTS.md - Zero-Context Complete Guide for AI Coding Agents

This document is designed for an AI coding agent arriving with **zero prior context** about `SPT-Telemetry` (also installed as `ODT-Telemetry`). Reading this file alone gives you the complete mental model, architecture, bundle anatomy, all 15 diagnostic domains, all 19 live actions, all mutators and time-boxed runners, every CLI command and help topic, safety rules, and symptom-driven diagnostic workflows.

## 1. What SPT-Telemetry v2.0 Is (Mental Model From Scratch)

`SPT-Telemetry` v2.0 is a universal diagnostics, crash forensics, GPU/shader profiling, and A/B benchmarking toolkit for **Single Player Tarkov (SPT) 4.1.x** (`4.1.7` tested, EFT `0.16.9.40743`, Unity `2022.3.43f1`, Mono BDWGC, BepInEx `5.4.23.5`). It requires **zero third-party mod cooperation**: every signal comes directly from Unity, Mono, the base game, Harmony, BepInEx, D3D11, and OS ground truth.

It consists of four binaries built around one shared C# analysis library (`Shared/Telemetry.Shared.csproj`, compiled to both `netstandard2.1` and `net10.0`):

1. **`BepInEx/patchers/ODT-Telemetry.Preloader.dll`** (Early-Boot Preloader): Loads before any BepInEx plugin initializes, loads `OdtHangWatch.dll`, opens the 64 KB file-backed memory-mapped `blackbox.bin` flight recorder, and records every plugin load (`Loading [Name Version]`) so even early-boot and Wine/Proton startup crashes produce actionable crash reports.
2. **`BepInEx/plugins/ODT-Telemetry/ODT-Telemetry.dll` + `ODT-Telemetry.Shared.dll`**: The in-game plugin. Runs a zero-allocation 70-column frame flight recorder (`RingRecorder`, 36,000 frames / ~5 min), a 1-hour 10-second `SessionHeartbeatRing` (~30 KB), 11 pluggable diagnostic domains, 4 time-boxed active profilers/runners, a privacy-scrubbing `F10` bundler (which generates both `SUMMARY.md` and self-contained offline `REPORT.html`), and an opt-in loopback HTTP control plane (`127.0.0.1:7777`).
3. **`BepInEx/plugins/ODT-Telemetry/OdtHangWatch.dll` & `OdtAllocProf.dll`** (Native C Win32 helpers): `OdtHangWatch.dll` runs the off-thread freeze/hitch/low-FPS-burst sampler, the `SetUnhandledExceptionFilter` crash handler (strictly never VEH or VCH, so Mono's normal handled `NullReferenceException`s stay untouched), the `blackbox.bin` mmap ring, and the 4-frame non-stalling D3D11 GPU timestamp + `ID3D11DeviceContext` vtable profiler. `OdtAllocProf.dll` provides time-boxed Mono BDWGC live allocation profiling (`MB/s` by type and stack) with 0% idle overhead when detached.
4. **`telem.exe`** (Self-Contained NativeAOT `win-x64` CLI): Runs natively with **zero Python, zero .NET runtime, and zero DuckDB required** (copied automatically to the repo/workspace root on every NativeAOT publish). Works in two modes:
   - **Offline forensics** (no game running, no admin needed): Reads player `.zip` archives, extracted capture directories, raw-log-only folders/zips, `CrashReport-*.zip`, `crash_raw.json`, bare capture names, or `latest[~N]` aliases directly without mandatory extraction. Dropping any `.zip`, folder, or `crash_raw.json` onto `telem.exe` in Windows Explorer generates and opens `REPORT.html` immediately.
   - **Live control plane** (game running with F12 toggles enabled): Connects to `http://127.0.0.1:7777` for live multi-domain snapshots, batched C#/Unity runtime inspection, control actions, GPU/shader probes, surgical Harmony probes, Mono allocation profiling, bracketed A/B benchmarks, multi-raid soak tests, and optional elevated WPR ETW + PresentMon captures.

## 2. Cold-Start Bootstrap (Always Run First)

Always run `doctor --json` before guessing whether the game is alive, which optional tools exist, or whether your shell is elevated:

```powershell
.\telem.exe doctor --json
```

Read these fields from `doctor --json`:

- `control_plane.reachable`, `control_plane.version`, `control_plane.remote_control_enabled`: Whether `EscapeFromTarkov.exe` is running with `Enable HTTP Control Plane` (`:7777`) and `Enable Remote Control` turned on in BepInEx `F12` (both default to `false` for 24/7 player safety and toggle live without restarting).
- `is_admin`: Only `--wpr` and `--presentmon` require an Administrator PowerShell. Every offline command, every live read/snapshot, and `inspect`, `action`, `gpuprobe`, `probe`, `alloc`, `bench`, `smoke`, and frametime-only `capture` run in a **normal non-elevated shell**.
- `tools.duckdb.found`, `tools.wpr.found`, `tools.xperf.found`, `tools.presentmon.found`: All four external tools are **strictly optional** in v2.0 (`duckdb.exe` is only needed for ad-hoc `telem sql`; `wpr`/`xperf`/`PresentMon` are only needed for `--wpr` / `--presentmon`, `telem waits`, and `telem butterfly`).
- `spt_root`, `captures_dir`, `symbols_path`: Auto-resolved from `TELEM_SPT_PATH` / `SPT_PATH`, parent directory detection, or `C:\Games\SPT` (with `TELEM_SYMBOLS_PATH` defaulting to `srv*C:\symbols`).

### Built-In On-Demand CLI Help Topics

Never guess flags, domain names, action payloads, or mutator syntax. `telem.exe` embeds complete reference docs offline:

```powershell
.\telem.exe --help              # Overview of all offline & live commands + target resolution
.\telem.exe help <command>      # Detailed usage, flags, and examples (or: telem <cmd> --help)
.\telem.exe help domains        # In-depth guide to all 15 snapshot domains, params, and anomalies
.\telem.exe help actions        # All 19 live actions with exact JSON bodies & PS 5.1 examples
.\telem.exe help mutators       # All mutator namespaces + ExperimentSpec & ProbeSpec JSON schemas
.\telem.exe help env            # Environment variables, safe F12 defaults, elevation, PS 5.1 rules
```

## 3. Hard Operational Rules & Safety Guardrails

1. **Windows PowerShell 5.1 quote stripping**: Windows PowerShell 5.1 strips unescaped `"` passed to native `.exe` arguments. Whenever passing JSON bodies to `action`, `bench`, or `probe`, ALWAYS pipe via stdin (`@' {...} '@ | .\telem.exe action <domain>/<verb> --file -`) or pass `--file body.json`. Never rely on inline double-quoted `--json '{"k":"v"}'` in PS 5.1.
2. **Never run `xperf` without `-quiet`**: Unquiet `xperf` writes directly to `CONOUT$` and corrupts interactive terminals. `telem.exe` always enforces `-quiet` and strictly offline `_NT_SYMBOL_PATH` (`srv*C:\symbols`, no `https://` upstream) automatically.
3. **Never kill a running game or server**: Never stop `EscapeFromTarkov.exe` or `SPT.Server.exe` unless you started it. When building `Client/` while EFT is running, always pass `-p:SptDeploy=false`.
4. **Never permanently mutate user configs**: `core/set_config` defaults to `"persist": false`. `BenchRunner` disables `SaveOnConfigSet` during sweeps and restores every mutated config, weather, camera, and bot state automatically on finish, abort, or disconnect.
5. **Control confounds in A/B benchmarks & shader profiling**:
   - Check `GPU_CLOCK_CONFOUND` / `GPU_CLOCK_DRIFT` warnings (>8% median GPU clock drift) before trusting small GPU timing deltas.
   - Lock clear sun (`"lock_weather": true`, `"weather": {"cloud_density": -1.0, "fog": 0.0, "rain": 0.0, "hour": 12.0}`) for any rendering/lighting/shadow test because EFT disables sun shadows whenever `cloud_density >= 0.4`.
   - Use `"camera_pan"` for temporal shaders (`XeGTAO + NRD`, TAA, DLSS, FSR) so temporal history buffers are exercised realistically, and `"capture_screenshots": true` for paired visual QA across phases.
   - Always run `.\telem.exe bench --validate <preset>` against the live game before running a sweep to confirm every `bepinex:` mutator key still exists.
6. **Privacy guarantee**: `PrivacyScrubber` automatically redacts Windows/Linux/Wine usernames, install paths, machine names, profile IDs/nicknames, session tokens, sensitive config values, and non-loopback server URLs/IPs across every artifact inside `.zip` archives (`SUMMARY.md`, `REPORT.html`, `configs.json`, `crash_raw.json`, and all logs).
7. **24/7 safe defaults**: `Enable HTTP Control Plane`, `Enable Remote Control`, `Auto Save Freeze Dumps To Disk`, and `Enable Post-Raid Static Leak Scan` all default to `false` in BepInEx `F12`.

## 4. What Lives Inside Every Capture / Replay `.zip`

Every `F10` replay `.zip`, `telem capture`, `CrashReport-*.zip`, or `telem harvest` folder uses one unified layout (`CaptureHandle` reads directories, `.zip` archives, raw-log bundles, bare names, and `latest[~N]` seamlessly, auto-stripping UTF-8 BOMs and unwrapping HTTP envelopes):

- **`SUMMARY.md`**: Concise inverted-pyramid plain-English diagnostic summary (Findings, Session Delta, Hardware/Config, Frametime & Signal Anomalies, Memory/VRAM/Pools, Subsystem Suspects, Top Real Errors, Freeze/Hitch Watchdog, Crash Summary).
- **`REPORT.html`**: Single-file self-contained dark-mode interactive dashboard (zero CDN/network calls, symptom filter, SVG frametime + 1-hour session heartbeat charts, searchable full configs, Harmony overlap browser, Discord/GitHub copy box).
- **`frames.csv`**: 70-column QPC-aligned per-frame table (`qpc_ticks`, `frame`, `time_s`, `phase_idx`, `is_settle`, `dt_ms`, `main_thread_ms`, `render_thread_ms`, `draw_calls`, `setpass`, `shadow_casters`, `batches`, `skinned_meshes`, `cam_count`, `main_*/optic_*/other_cams_ms`, `stage_early/fixed/update/prelate/postlate/present_wait_ms`, `gc_gen0_delta`, `mono_heap_mb`, `gc_mode`, `is_scoped`, `cam_turn_deg`, `clouds`, `bots_alive/active/combat/visible/dormant`, `ragdolls_active`, `animators_active`, `distant_shadow_rem`, `vram_local/nonlocal/budget_mb`, `gpu_util_pct/clock_mhz/temp_c/throttle_mask`, `physics_bodies`, `physics_sim_active`, `first_chance_exc_rate`).
- **`session_heartbeat.csv`**: 17-column, 1-hour 10-second rolling session log (360 rows, ~30 KB) capturing slow multi-raid FPS/RAM/VRAM/AssetBundle/pool/mip/bot/physics/error degradation even if it started 30 minutes before pressing `F10`.
- **`events.jsonl`**: QPC-stamped discrete events (config changes via `ConfigFile.SettingChanged`, raid transitions, watchdog alerts, custom ETW markers).
- **`status.json`**: Hardware, OS/Wine/Proton, CPU affinity mask & active cores, EFT graphics/game settings, display resolution, FPS cap, client/server mod counts, and `SessionDeltaSummary` ("What Changed Since Last Clean Session" from `session_history.jsonl`).
- **`snapshots/*.json`**: Live snapshots of all diagnostic domains (`mods`, `configs`, `player_state`, `shadows`, `scene`, `mipstreaming`, `culling`, `memory`, `bots`, `harmony`, `leaks`, `errors`, `hangs`, `session_raids`, `ui`, plus optional `gpuprobe.json`).
- **`logs/`**: Head+tail spam-collapsed `LogOutput.log`, `Player.log`, `Player-prev.log` (checked for prior-session crashes), nested `logs/eft/log_*/*`, and sibling SPT server `logs/server/spt*.log`.
- **`crash_raw.json`** (on hard crashes): Native crash dump written directly from Win32 `OdtHangWatch.dll` (exception code, fault address, registers, unwound stack, loaded modules with PDB GUIDs, 64 bytes around `RIP`, `D3D11 DeviceRemovedReason`, and last `blackbox.bin` breadcrumbs).
- **Optional deep streams**: `trace.etl` + `etw_butterfly.json` + `etw_samples.csv` (from `--wpr`, lean `ODT_EFT_CPU` by default or opt-in `--wpr-profile deep` = `ODT_EFT_DEEP` adding DiskIO/FileIO/HardFaults/VirtualAllocation/CPU Frequency & Power for ETWAnalyzer/WPA), `presentmon.csv` (from `--presentmon`), `capture.duckdb` (legacy/optional), and paired per-phase PNG screenshots (from `bench` with `"capture_screenshots": true`).

## 5. All 15 Snapshot Domains Explained In Depth

Read any domain live (`telem snap <domain> [--param k=v]`) or offline (`telem snap <domain> --from <cap> [--summary]`). Multiple comma-separated domains can be queried in one call (`telem snap mods,errors,memory,mipstreaming --summary`).

### Domain 1: `mods` (`CoreDomain`)
- **Query params**: *(none)*
- **What it captures**: Complete inventory of loaded BepInEx plugins (`guid`, `name`, `assembly_name`, `version`, `product_version`, `file_version`, `location`, `config_count`, `has_instance`, `enabled`), `BepInEx/patchers` DLLs, extra unindexed plugin DLLs, root graphics proxy DLLs, **`native_hooks`** (root proxy DLLs + injected overlays detected in loaded process modules such as ReShade, RTSS, Discord Overlay, SpecialK, OBS), and **`install_hygiene`** checks (OneDrive sync folder, Program Files permissions, non-ASCII install path, duplicate plugin DLLs, low free disk space).
- **When to use**: First step in any mod-conflict or crash triage to see exact versions, hidden overlays/proxies, and install hazards.
- **Key anomalies**: `DUPLICATE_PLUGIN_DLL`, `INSTALL_HYGIENE_*`.

### Domain 2: `configs` (`CoreDomain`)
- **Query params**: `guid=<substr>`, `section=<substr>`, `changed_only=true`
- **What it captures**: Every BepInEx `ConfigEntry` across all loaded plugins (`guid`, `plugin_name`, `section`, `key`, `value`, `default_value`, `is_default`).
- **When to use**: Discovering exact `bepinex:<guid>:<section>:<key>` mutator targets before running A/B benchmarks, checking which settings a player modified from defaults (`telem configs <cap> --changed-only`), or diffing configs between two sessions (`telem diff A B --only configs`).

### Domain 3: `player_state` (`CoreDomain` / `ReplaySnapshotBundler`)
- **Query params**: *(none)*
- **What it captures**: Live player posture, movement state, active weapon and optic/ADS state, indoor flag, health/hydration/energy, and world coordinates (`x`, `y`, `z`, `yaw`, `pitch`).
- **When to use**: Correlating location/indoors/ADS state with culling, shadow, or scope-in regressions.

### Domain 4: `shadows` (`RenderShadowsDomain`)
- **Query params**: `fast=true` (skips full caster census), `include_inactive_lights=true`
- **What it captures**: Active sun/moon `Light` properties (`shadows`, `shadowResolution`, `intensity`), Unity `QualitySettings` (`shadows`, `shadowCascades`, `shadowDistance`, `shadowResolution`), `TOD_Sky` cloud density and overcast cutoff (`cloud_density >= 0.4` disables sun shadows in EFT!), `DistantShadow` state, and 32-layer shadow caster census with `by_distance` buckets and `top_shaders`.
- **When to use**: Diagnosing outdoor CPU/GPU draw-call bottlenecks, checking whether clouds disabled sun shadows during a test, or measuring `DistantShadow` and SpeedTree caster counts.

### Domain 5: `scene` (`RenderShadowsDomain`)
- **Query params**: `fast=true`
- **What it captures**: Active Unity `Camera` inventory (`name`, `enabled`, `depth`, `renderingPath`, `cullingMask`, `farClipPlane`, `owner_mod_guid`, and **`temporal_state`** tracking jitter, depth/motion-vector modes, SSAA, DLSS, FSR, TAA flags), `mod_gpu_footprint`, O(1) culling summary, post-processing layers, reflection probes, and `RenderTexture` census with duplicate-RT grouping (`duplicate_groups`).
- **When to use**: Debugging PiP scope / optic cameras, verifying `temporal_state` for shader mods (`XeGTAO` / `NRD` / TAA / DLSS), or catching RenderTexture leaks across raids.
- **Key anomalies**: `DUPLICATE_RENDER_TEXTURES`.

### Domain 6: `mipstreaming` (`MipStreamingDomain`)
- **Query params**: `top=<N>`, `include_all_1p=true`, `fast=true`
- **What it captures**: Unity `QualitySettings.streamingMipmapsActive` budget, desired/current texture VRAM, DXGI VRAM, a **120-slot 2 Hz rolling mip upload ring** (`upload_rate_10s_per_sec`, `upload_rate_60s_per_sec` so brief spikes are separated from continuous upload churn), `dormant_nonstream_mb`, `budget_minus_desired_mb`, EngineFixes adaptive headroom fields, first-person weapon mip sharpness, GPU-driven streaming census, and `TextureQuadTree` bounds/worker status.
- **When to use**: Diagnosing blurry weapons/textures, mip upload stutter churn, VRAM oversubscription, or non-streaming textures starving the Unity mip budget.
- **Key anomalies**: `DESIRED_EXCEEDS_BUDGET`, `BUDGET_STARVED_BY_NON_STREAMING`, `HIGH_UPLOAD_CHURN`, `LOW_STREAMING_HEADROOM`, `DISCARD_UNUSED_MIPS_ON`, `FIRST_PERSON_WEAPON_BLURRED`, `MAIN_CAMERA_UPSCALER_BIAS_MISSING`, `OPTIC_CAMERA_OVERBIASED`, `VRAM_OVERSUBSCRIBED`, `SDMODE_GLOBAL_MIP_LIMIT_STUCK`, `UPLOAD_BUFFER_LEAKED`, `GPU_DRIVEN_STREAMING_BLIND`, `QUADTREE_WORKER_DEAD`, `QUADTREE_INVALID_BOUNDS`, `NATIVE_DISTSQ_PATCH_INACTIVE`.

### Domain 7: `culling` (`CullingDiagDomain`)
- **Query params**: `top=<N>`, `fast=true`
- **What it captures**: PerfectCulling active cell, groups, and snap rays (read strictly via non-blocking locks so it never stalls worker threads), `ScreenDistanceSwitcher` proxy integrity, `LODGroup` and `GPUInstancer` LOD bias parity, EngineFixes culling status, and **`disabler_culling_audit`** comparing `DisablerCullingObject` indoor/lock state against camera position.
- **When to use**: Diagnosing invisible geometry, sudden indoor/outdoor pop-in, LOD bias desyncs, or excessive unculled draw calls.
- **Key anomalies**: `DISABLER_CULLING_LOCKED_MISMATCH`, `PERFECT_CULLING_ACTIVE_CELL_NULL`, `PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED`, `PERFECT_CULLING_LOD_BIAS_DESYNC`, `GPU_INSTANCER_LOD_BIAS_DESYNC`, `SCREEN_SWITCHER_MISSING_PROXY`.

### Domain 8: `memory` (`MemoryDiagDomain`)
- **Query params**: `top=<N>`
- **What it captures**: Win32 private bytes / working set / commit charge & limit, Mono heap & GC mode (`GarbageCollector.GCMode`) + `RaidGcController`, DXGI local VRAM / budget / non-local system-RAM spillover, loaded `AssetBundle` total & top path prefixes, EFT `ObjectsFactory` pools + `DependencyGraph` (`total_pools`, `stale_cross_raid_total`, `zombie_total`), `PhysicsExtensions` live simulation + active `Cloth` count, `EnvironmentManagerBase` trigger groups, optional `mod_contributors`, and `EngineFixes` health (`loaded`, `version`, `active_cave_count`, `failed_toggles`, `disabled_all`).
- **When to use**: Investigating multi-raid RAM growth, VRAM spillover into system RAM, stale/zombie asset pools, leaked cloth/physics simulation, GC mode conflicts, or checking whether EngineFixes failed any native toggle.
- **Key anomalies**: `VRAM_SPILLOVER_HIGH`, `ASSET_BUNDLES_HIGH`, `OBJECTSFACTORY_STALE_CROSS_RAID_POOLS`, `OBJECTSFACTORY_ZOMBIE_POOLS`, `PLAYER_ZOMBIE_POOL_LEAKED`, `POOLED_PREFAB_LIVE_PHYSICS`, `PHYSICS_SIMULATE_ACTIVE_NO_RAGDOLLS`, `ZOMBIE_ENVIRONMENT_TRIGGER_GROUP`, `GC_MODE_ENABLED_WITH_PAUSE_RAID_GC`, `ENGINEFIXES_FAILED_TOGGLES`.

### Domain 9: `bots` (`BotsDomain`)
- **Query params**: *(none)*
- **What it captures**: Active bot count and spawner queue, per-bot brain/layer/animator status, ORBIT dormancy count (`bots_dormant` via cached delegate), **`active_ragdolls`** (detecting spinning ragdolls and floating weapons via velocity/angular velocity heuristics), **`recent_deaths`** (`OnPlayerDeadStatic` ring), SAIN `LookSensor.HeadPoint` staleness check (detecting dead SAIN vision coroutines), and FIKA `ObservedPlayerView` fallback when running headless/co-op.
- **When to use**: Diagnosing bot CPU drops, frozen/blind SAIN bots, ORBIT dormancy behavior, or spinning ragdoll / physics-wake bugs (e.g., `HollywoodFX` vs `RagdollKinetics`).
- **Key anomalies**: `ANOMALY_SPINNING_RAGDOLL_OR_FLOATING_WEAPON`, `SAIN_VISION_COROUTINE_DEAD`.

### Domain 10: `harmony` (`HarmonyAuditDomain`)
- **Query params**: `collisions_only=true`, `all=true`, `include_targets=true`
- **What it captures**: Every active Harmony patch in the process: same-method multi-mod collisions (prefixes, postfixes, transpilers, finalizers, IL manipulators, resolved friendly mod names, and risk flags like prefix short-circuiting or stacked transpilers), full `all_targets` map, `same_type_overlaps`, **18-subsystem Suspects matrix** (Audio, Backend/Network/Sync, Bot AI/Vision/Aim, Camera/Shaders/Shadows, Culling/LOD, Health/Damage/Stamina, Hideout, Input/Controls, Inventory/Items/Traders, Physics/Colliders, Player/Hands/Weapons, Quests/Profile/Skills, Ragdoll/Corpse/Death, Raid Lifecycle/Pools/Loading, Settings/Config, Textures/MipStreaming, UI/Menus, World/Doors/Exfils/Airdrops, plus `Other`) with cached IL API-touch scanning, Mono `gshared` closed-generic hazards, async-method transpilers, and BepInEx Chainloader dependency errors.
- **When to use**: Narrowing a bug across 200+ mods down to the exact 2-5 mods touching the affected engine subsystem, or spotting incompatible Harmony patch stacks.

### Domain 11: `leaks` (`LeakWatchdogDomain`)
- **Query params**: `now=true` (trigger on-demand scan), `resources=true` (include Unity resource deltas), `include_uninitialized=true`
- **What it captures**: Post-raid static-reference leak scan. Phase 0 runs an **uncapped targeted pre-pass** specifically scanning for high-risk crash singletons (such as `ServerAirDrop` static references that cause BDWGC union-type crashes on the next raid); Phases 1-2 walk loaded plugin static fields under per-assembly node budgets to catch retained `Player`, `BotOwner`, `GameWorld`, or raid objects. Auto-scan on raid exit is **off by default** (`Enable Post-Raid Static Leak Scan = false`) for zero post-raid stutter; invoke on demand ~10 seconds after returning to `MainMenu` with `telem snap leaks --param now=true --param resources=true`.
- **Key anomalies**: `UNION_CRASH_HAZARD_SERVER_AIRDROP`, `LEAK_SCAN_TRUNCATED`.

### Domain 12: `errors` (`LeakWatchdogDomain`)
- **Query params**: *(none)*
- **What it captures**: Deduplicated Unity, BepInEx, and multiline-deduped EFT NLog exceptions. Crucially separates depth <= 1 **`throwing_frame_patchers`** (mods directly inside the throwing frame) from depth >= 2 **`ancestor_dmd_patchers`** (mods that merely wrapped an outer caller in a Harmony DMD trampoline, avoiding false blame!), truncates huge stacks head-10/tail-6 so messages never hide root frames, flags **`COROUTINE_KILLED`** errors (with exact `coroutine_method`), tags `is_noise` vs real errors, and tracks `FirstChanceException` rate/samples, `UnobservedTaskException`, `GCMode` flips, and `PlayerLoop` replacements.
- **When to use**: Every bug report or broken mod investigation; offline query via `telem errors <cap> --exclude-noise --dedupe`.

### Domain 13: `hangs` (`Plugin` / `HangWatchdog`)
- **Query params**: *(none)*
- **What it captures**: Native `OdtHangWatch.dll` watchdog events: hitches (`>= 250 ms`), gameplay freezes (`>= 2,000 ms`), loading/menu transition stalls (separated cleanly from gameplay freezes), and sustained low-FPS bursts (`>= 50 ms` for `>= 3 s`), each with live-resolved Mono JIT + native stacks, per-mod CPU attribution (`mod_cpu_summary`), and `blackbox.bin` crash watchdog status.
- **When to use**: Identifying which native C++ function or managed mod froze or hitched the main thread without needing WPR ETW.

### Domain 14: `session_raids` (`Plugin` / `SessionRaidLedger`)
- **Query params**: *(none)*
- **What it captures**: Cross-raid progression table for the current game session: `raid_index`, `map`, `duration_sec`, `load_sec`, `exfil_unload_sec`, `end_private_mb`, `end_mono_heap_mb`, `end_non_streaming_mb`, `end_bundle_count`, `end_pools_count`, `end_dont_destroy_pools_count`, `end_dxgi_local_mb`, `end_dxgi_nonlocal_mb`, and `mip_uploads_delta`.
- **When to use**: Proving cross-raid memory/bundle/pool/VRAM leaks over 2+ raids.

### Domain 15: `ui` (`UiDiagDomain`)
- **Query params**: *(none)*
- **What it captures**: Root Unity `Canvas` inventory (with `owner_mod_guid` attribution), `Canvas.willRenderCanvases` subscribers, and results of the latest time-boxed `ui/capture` action (`rect_transform_setters.redundant_pct` and top `LayoutRebuilder.MarkLayoutForRebuild` callers).
- **When to use**: Hunting Main Menu, Inventory, Hideout, or HUD layout-rebuild stutters.

## 6. All 19 Live Actions, Batched `inspect`, Mutators & 4 Time-Boxed Runners

All live actions require `Enable HTTP Control Plane` + `Enable Remote Control` in BepInEx `F12` and are invoked via `telem action <domain>/<verb> --file -` (piping JSON via stdin in PowerShell 5.1).

| Action | JSON Payload | Purpose |
|---|---|---|
| `core/set_config` | `{"guid":"...","section":"...","key":"...","value":true,"persist":false}` | Edit any BepInEx `ConfigEntry` live (default `persist: false`) |
| `core/inspect` | `{"op":"find_objects"\|"get_member"\|"set_member", ...}` or `{"queries":[...]}` | Live Unity/C# runtime object & member inspection (up to 64 batched queries; shortcut CLI: `telem inspect`) |
| `core/screenshot` | `{"path":"C:\\Temp\\shot.png","super_size":1}` | Capture viewport PNG |
| `core/modprofiler` | `{"headless":true}` | Toggle ModProfiler headless mode if installed |
| `weather/set` | `{"cloud_density":-1.0,"fog":0.0,"rain":0.0,"wind_magnitude":0.0,"hour":12.0}` | Override EFT weather immediately |
| `weather/lock` | `{"locked":true}` | Lock/unlock weather against dynamic drift |
| `raid/pose` | `{"save":"spot1"}` / `{"load":"spot1"}` / `{"action":"list"}` / `{"action":"delete","name":"spot1"}` | Save/load deterministic player camera & world pose |
| `raid/freeze_cam` | `{"enabled":true}` | Freeze/unfreeze camera movement and rotation |
| `raid/ads` | `{"aiming":true,"aim_index":0}` | Toggle ADS / optic aiming state |
| `menu/state` | `{}` | Query current menu/raid/Hideout screen state |
| `menu/start_raid` | `{"location":"factory4_day","bot_amount":"AsOnline","difficulty":"AsOnline","side":"Pmc","time":"CURR","bosses":true,"allow_locked":false}` | Start offline raid from MainMenu OR HideoutGame (unloads Hideout safely) |
| `menu/leave_raid` | `{"exit_status":"Left"}` | Cleanly exit raid back to MainMenu |
| `bots/pause_ai` | `{"paused":true}` | Pause/resume bot AI ticks without despawning bots |
| `bots/clear` | `{}` | Despawn active bots |
| `bots/spawn` | `{"count":5,"role":"assault","difficulty":"normal"}` | Spawn bots in active raid |
| `watchdogs/clear_errors` | `{}` | Reset accumulated error buckets |
| `ui/capture` | `{"duration_sec":2.0}` | Time-boxed UI layout rebuild & redundant RectTransform setter capture (read via `snap ui`) |
| `debug/hang` | `{"ms":2500,"mode":"managed"}` | Inject synthetic main-thread stall to verify hang watchdog |
| `debug/burst` | `{"samples":20,"interval_ms":30}` | Trigger on-demand OdtHangWatch stack-sampling burst |

### Hardened `LiveInspector` (`telem inspect` / `core/inspect`)
- Supports `find_objects` (`type`, `name_contains`, `include_inactive`, `scene`, `max_results`), `get_member` (`type`, `member`, `include_non_public`, `max_items`, `instance_id`, `scene`), `set_member`, and batched `queries[]` (up to 64 per request with independent `{ ok, result, error, suggestions }`).
- Handles nested chains and bracket indexing (`Enemies[0].Name`, `Pools["key"].Count`), distinguishes Unity fake-null (`<destroyed Type>`) from true `null`, and returns fuzzy member-name `suggestions` on typos.

### Mutator Namespaces (for `BenchRunner` Phases)
- `bepinex:<guid>:<section>:<key>` (any loaded BepInEx plugin config; validate live with `telem bench --validate`)
- `unity:QualitySettings.<prop>` (`shadowCascades`, `shadowDistance`, `shadowResolution`, `shadows`, `lodBias`, `maximumLODLevel`, `pixelLightCount`, `vSyncCount`)
- `eft:SunLight.<prop>` (`shadows`, `shadowResolution`, `intensity`)
- `eft:DistantShadow.enabled` (`bool`)
- `eft:Weather.CloudDensity` / `Fog` / `Rain` / `WindMagnitude` / `Hour`
- `eft:Bots.PauseAI` (`bool`)

### Four Time-Boxed Active Profilers / Runners (Zero Idle Overhead)
1. **`GpuProbeRunner` (`telem gpuprobe`)**: 4-frame non-stalling D3D11 GPU timestamp ring (`D3D11_QUERY_TIMESTAMP` + disjoint check) + RenderThread QPC timing + optional `ID3D11DeviceContext` vtable counters (`Dispatch`, `DispatchIndirect`, `Draw*`, `Map`, `UpdateSubresource`, `CopyResource`, `CopySubresourceRegion`, UAV read-after-write hazards) + managed `ComputeBuffer` Harmony caller attribution (`SetData`/`GetData`/`DispatchCompute`). Built specifically for shader & post-FX work (`XeGTAO`, temporal `NRD`, TAA, volumetrics, custom `CommandBuffer`s). Mutually exclusive with active benchmarks and surgical probes.
2. **`SurgicalProbeRunner` (`telem probe`)**: Time-boxed Harmony prefix/finalizer timers with Mono `gshared` closed-generic collision guards and automatic unpatch on finish. Ships 4 built-in presets (`mods`, `bot_update`, `physics_casts`, `shadow_hooks`) plus custom `ProbeSpec` JSON (`--file`).
3. **`AllocProfilerRunner` (`telem alloc`)**: Time-boxed native Mono BDWGC allocation profiler (`OdtAllocProf.dll`) measuring exact live `MB/s` by managed type and stack, completely detaching its hooks on finish.
4. **`BenchRunner` (`telem bench`)**: Flanking-baseline interleaved A/B sweeps (`Base_0 -> Test_0 -> Base_1`), supporting `camera_pan`, paired per-phase `capture_screenshots`, `lock_weather`, `freeze_cam`, GPU clock-drift confound detection, and guaranteed rollback. Built-in presets: `sun_shadows.json`, `enginefixes_ab.json`, `derp_scoped.json`, `bots_pause_ab.json`, `mipstreaming_ab.json`, `smoothie_odt.json`.

## 7. Built-In Universal Detectors & Diagnostic Decision Tree

Every `telem report`, `telem triage`, and `F10` bundle automatically runs:
- **`SignalAnalyzer`**: Continuous periodic frametime wave detection (`PERIODIC_FRAMETIME_WAVE_*`, e.g., catching a ~203 ms / 4.9 Hz oscillation), sustained regime step-change detection (`STAGE_REGIME_STEP_CHANGE`, >= 2 s shifts), periodic micro-stutter chains, top-5 spike attribution, and unscoped single-camera draw-call-matched covariate comparison (`telem diff`).
- **`KnownIssuesEngine` + `known_issues.json`**: Declarative version/config-aware conflict rules (`CONFLICT_SMOOTHIE_ENGINEFIXES`, `CONFLICT_ENGINEFIXES_MEMORY_OVERLAP`, `CONFLICT_HOLLYWOODFX_RAGDOLLKINETICS_RAGDOLL`, `CONFLICT_HOLLYWOODFX_RAGDOLLKINETICS_GORE`, `CONFLICT_BRIGHTER_INTERIORS_FRAME_ALLOCS`, `HAZARD_PROFILER_ACTIVE`, `CONFLICT_F10_REALSOUNDSIMULATION`, `HAZARD_SVM_SERVER_MOD`) plus universal hardware/error/Harmony rules (`HAZARD_LOW_CORE_AFFINITY`, `ADVISORY_AUTOMATIC_RAM_CLEANER`, `ENGINEFIXES_DISABLED_ALL`, `COROUTINE_KILLED_*`, `D3D11_SHADER_OR_DEVICE_ERROR`, `MOD_INTEROP_PATCH_FAILED`, `CONFLICT_F10_HOTKEY`, `HARMONY_SUBSYSTEM_CONTESTED`).

### Quick Decision Tree ("User Reports X -> Run Y")

| Symptom / Task | First Commands to Run |
|---|---|
| Player sent a `.zip` or folder of `.zip`s | `telem report <zip> --html` (or `telem triage <dir> --html`), then inspect Findings, Session Delta, Subsystem Suspects, and Top Real Errors |
| Hard crash, early-boot crash, or Wine/Proton crash | `telem crash <CrashReport.zip\|crash_raw.json> --symbols srv*C:\symbols --html` + `telem logs <zip> --file Player-prev --grep "Crash\|Violation\|mono_"` |
| Stutters, hitches, or periodic waves | `telem explain <cap> --top 5` -> `telem timeline <cap> --last-sec 20` -> if ETW present: `telem waits <cap> --tid main` and `telem butterfly <cap>` |
| 200+ mod conflict / broken gameplay feature | `telem harmony <cap> --subsystems` -> `telem harmony <cap> --collisions-only` -> `telem errors <cap> --exclude-noise --dedupe` -> `telem configs <cap> --changed-only` |
| Shader / post-FX / `ComputeBuffer` perf (`XeGTAO`, `NRD`, TAA) | Live: `telem gpuprobe --duration 4 --camera "FPS Camera"` + `telem snap scene` (`temporal_state` & duplicate RTs) + `bench` with `camera_pan` & `capture_screenshots` |
| Slow multi-raid RAM, VRAM, pool, or texture degradation | `telem snap memory,mipstreaming,session_raids --from <cap> --summary` + `telem sql <cap> "SELECT * FROM session_heartbeat"` + live post-raid `telem snap leaks --param now=true --param resources=true` |
| Bot AI CPU lag, frozen SAIN bots, spinning ragdolls | `telem snap bots --from <cap>` -> live `telem bench --preset bots_pause_ab.json` -> `telem probe bot_update --duration 5` -> `telem probe physics_casts --duration 5` |
| Main Menu / Inventory / HUD stutter | Live: `@' {"duration_sec":2.0} '@ \| telem action ui/capture --file -`, wait 2.5 s, then `telem snap ui` |
| Before/after mod optimization proof | `telem bench --validate <preset>` -> `telem bench --preset <preset>` (or `--file spec.json`) -> `telem diff latest~1 latest` |

## 8. Building & Testing SPT-Telemetry From Source (Contributors Only)

```powershell
# Build Preloader and Client plugin (ALWAYS pass -p:SptDeploy=false while EFT is running!)
dotnet build Preloader\Telemetry.Preloader.csproj -c Debug -p:SptDeploy=false
dotnet build Client\Telemetry.Client.csproj -c Debug -p:SptDeploy=false

# Publish self-contained NativeAOT telem.exe (requires MSVC linker via VS devshell; auto-copies to root)
devshell; dotnet publish Host\Telem.Cli.csproj -c Release -r win-x64

# Rebuild native DLLs (OdtAllocProf.dll + OdtHangWatch.dll) via MSYS2 UCRT64 gcc
# Enforces -O2 -Wall -Wextra -Werror and verifies zero msvcrt.dll imports
& 'C:\Program Files\Git\bin\bash.exe' Native/build.sh

# Run full offline C# + Shared + Host + PrivacyScrubber + NativeAOT golden-zip test suite (35 checks)
dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj

# Package release ZIP -> dist/SPT-Telemetry-<version>.zip
devshell; pwsh -NoProfile -File tools\package.ps1
```

Additional deep references inside this repo: [`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md), [`docs/HTTP_API.md`](docs/HTTP_API.md), [`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md), [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md), and [`docs/WORKFLOWS.md`](docs/WORKFLOWS.md).
